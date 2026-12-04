using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using OmenTools;
using HookBackend = Dalamud.Plugin.Services.IGameInteropProvider.HookBackend;

namespace TreeTools;

internal class PluginInterfaceAdapter : DispatchProxy
{
    private static readonly Type         HookManagerType    =
        typeof(IGameInteropProvider).Assembly.GetType("Dalamud.Hooking.Internal.HookManager", true)
        ?? throw new TypeLoadException("Dalamud HookManager is unavailable.");
    private static readonly MethodInfo   FollowJump         =
        HookManagerType.GetMethod("FollowJmp", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException("Dalamud.Hooking.Internal.HookManager", "FollowJmp");
    private static readonly PropertyInfo HookSyncRootProp   =
        HookManagerType.GetProperty("HookEnableSyncRoot", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMemberException("Dalamud.Hooking.Internal.HookManager", "HookEnableSyncRoot");
    private static readonly MethodInfo   RegisterUnhooker   =
        HookManagerType.GetMethod("RegisterUnhooker", BindingFlags.Static | BindingFlags.Public, null, [typeof(nint)], null)
        ?? throw new MissingMethodException("Dalamud.Hooking.Internal.HookManager", "RegisterUnhooker");
    private static readonly PropertyInfo UnhookersProp      =
        HookManagerType.GetProperty("Unhookers", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMemberException("Dalamud.Hooking.Internal.HookManager", "Unhookers");
    private static readonly MethodInfo   TrimAfterHook      =
        RegisterUnhooker.ReturnType.GetMethod("TrimAfterHook", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null)
        ?? throw new MissingMethodException(RegisterUnhooker.ReturnType.FullName, "TrimAfterHook");
    private static readonly Type         SafetyHookType     =
        typeof(IGameInteropProvider).Assembly.GetType("Dalamud.Hooking.Internal.SafetyHookHook`1", true)
        ?? throw new TypeLoadException("Dalamud SafetyHook backend is unavailable.");
    private static readonly FieldInfo    OpenHookAddrField  =
        typeof(Hook<>).GetField("address", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(Hook<>).FullName, "address");
    private static readonly PropertyInfo HookProperty       = typeof(DService).GetProperty(nameof(DService.Hook))
        ?? throw new MissingMemberException(typeof(DService).FullName, nameof(DService.Hook));
    private IDalamudPluginInterface      source             = null!;
    private InteropProvider              interopProvider    = null!;

    public static IDalamudPluginInterface Create(IDalamudPluginInterface source)
    {
        if (HookProperty.GetSetMethod(true) is null ||
            FollowJump.ReturnType != typeof(nint) || FollowJump.GetParameters() is not [{ ParameterType: var parameterType }] ||
            parameterType != typeof(nint) ||
            HookSyncRootProp.GetValue(null) is not Lock hookSyncRoot ||
            UnhookersProp.GetValue(null) is not IDictionary unhookers ||
            OpenHookAddrField.FieldType != typeof(nint) ||
            !SafetyHookType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Any(static constructor =>
                constructor.GetParameters() is [{ ParameterType: var addressType }, _, { ParameterType: var ownerType }] &&
                addressType == typeof(nint) && ownerType == typeof(Assembly)))
            throw new MissingMethodException("The fixed interop provider contract is unavailable.");
        var proxy = Create<IDalamudPluginInterface, PluginInterfaceAdapter>();
        var instance = (PluginInterfaceAdapter)proxy;
        instance.source          = source;
        instance.interopProvider = new InteropProvider(
            source.GetService(typeof(IGameInteropProvider)) as IGameInteropProvider
            ?? throw new InvalidOperationException("Game interop service is unavailable."),
            source.GetService(typeof(ISigScanner)) as ISigScanner
            ?? throw new InvalidOperationException("Signature scanner service is unavailable."),
            hookSyncRoot,
            unhookers);
        return proxy;
    }

    public static void DisposeHooks(IDalamudPluginInterface pluginInterface)
    {
        if (pluginInterface is PluginInterfaceAdapter adapter)
            adapter.interopProvider.Dispose();
    }

    protected override object? Invoke
    (
        MethodInfo? method,
        object?[]?  args
    )
    {
        if (method is null) throw new ArgumentNullException(nameof(method));
        if (method.Name == nameof(IDalamudPluginInterface.GetService) && args is [Type serviceType] &&
            serviceType == typeof(IGameInteropProvider)) return interopProvider;
        try
        {
            var result = method.Invoke(source, args);
            if (method.Name == nameof(IDalamudPluginInterface.Inject) && result is true && args is [DService service, ..])
            {
                HookProperty.SetValue(service, interopProvider);
            }

            return result;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private sealed unsafe class InteropProvider
    (
        IGameInteropProvider source,
        ISigScanner          scanner,
        Lock                 hookSyncRoot,
        IDictionary          unhookers
    ) : IGameInteropProvider, IDisposable
    {
        private readonly List<WeakReference<IDalamudHook>> orderedHooks = [];
        private readonly Dictionary<nint, SafetyHookChain> chains       = [];
        private readonly List<SafetyHookChain>             chainOrder   = [];
        private readonly List<SafetyHookStubSlab>          slabs        = [];
        private bool                                       disposed;

        public void Dispose()
        {
            using (hookSyncRoot.EnterScope())
            {
                if (disposed)
                    return;
                disposed = true;
                List<Exception>? errors = null;
                for (var index = orderedHooks.Count - 1; index >= 0; index--)
                {
                    if (!orderedHooks[index].TryGetTarget(out var hook) || hook.IsDisposed)
                        continue;
                    try
                    {
                        hook.Dispose();
                    }
                    catch (Exception exception)
                    {
                        (errors ??= []).Add(exception);
                    }
                }
                orderedHooks.Clear();

                for (var index = chainOrder.Count - 1; index >= 0; index--)
                {
                    var chain = chainOrder[index];
                    try
                    {
                        chain.Release(unhookers);
                    }
                    catch (Exception exception)
                    {
                        chain.RetainSlabs();
                        (errors ??= []).Add(exception);
                    }
                }
                chainOrder.Clear();
                chains.Clear();

                foreach (var slab in slabs)
                {
                    if (!slab.Retained)
                        slab.Release();
                }
                slabs.Clear();

                if (errors is not null)
                    throw new AggregateException("Interop hooks failed to stop.", errors);
            }
        }

        public void InitializeFromAttributes(object self) => source.InitializeFromAttributes(self);

        public Hook<T> HookFromFunctionPointerVariable<T>
        (
            nint address,
            T    detour
        ) where T : Delegate =>
            source.HookFromFunctionPointerVariable(address, detour);

        public Hook<T> HookFromImport<T>
        (
            ProcessModule? module,
            string         moduleName,
            string         functionName,
            uint           hintOrOrdinal,
            T              detour
        )
            where T : Delegate => source.HookFromImport(module, moduleName, functionName, hintOrOrdinal, detour);

        public Hook<T> HookFromSymbol<T>
        (
            string      moduleName,
            string      exportName,
            T           detour,
            HookBackend backend = HookBackend.Automatic
        )
            where T : Delegate => source.HookFromSymbol(moduleName, exportName, detour, backend);

        public Hook<T> HookFromAddress<T>
        (
            nint        procAddress,
            T           detour,
            HookBackend backend = HookBackend.Automatic
        ) where T : Delegate
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (backend == HookBackend.Automatic &&
                AppContext.TryGetSwitch(SAFETY_HOOK_SWITCH, out var preferSafetyHook) && preferSafetyHook)
                return CreateSafetyHook(procAddress, detour);

            try
            {
                return source.HookFromAddress(procAddress, detour, backend);
            }
            catch (Exception exception) when (backend == HookBackend.Automatic &&
                                               exception.Message.StartsWith("Unable to find memory location to fit MemoryBuffer", StringComparison.Ordinal))
            {
                AppContext.SetSwitch(SAFETY_HOOK_SWITCH, true);
                return CreateSafetyHook(procAddress, detour);
            }
        }

        public Hook<T> HookFromAddress<T>
        (
            nuint       procAddress,
            T           detour,
            HookBackend backend = HookBackend.Automatic
        ) where T : Delegate =>
            HookFromAddress((nint)procAddress, detour, backend);

        public Hook<T> HookFromAddress<T>
        (
            void*       procAddress,
            T           detour,
            HookBackend backend = HookBackend.Automatic
        ) where T : Delegate =>
            HookFromAddress((nint)procAddress, detour, backend);

        public Hook<T> HookFromSignature<T>
        (
            string      signature,
            T           detour,
            HookBackend backend = HookBackend.Automatic
        ) where T : Delegate =>
            HookFromAddress(scanner.ScanText(signature), detour, backend);

        private Hook<T> CreateSafetyHook<T>
        (
            nint procAddress,
            T    detour
        ) where T : Delegate
        {
            var safetyHook = SafetyHookType.MakeGenericType(typeof(T));
            var owner = detour.Method.Module.Assembly;
            if (AssemblyLoadContext.GetLoadContext(owner) is null)
                throw new InvalidOperationException("The hook owner load context is unavailable.");

            using (hookSyncRoot.EnterScope())
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var resolvedAddress = ResolveTargetAddress(procAddress);
                var createdChain = false;
                if (!chains.TryGetValue(resolvedAddress, out var chain))
                {
                    chain = CreateChain(resolvedAddress);
                    chains.Add(resolvedAddress, chain);
                    chainOrder.Add(chain);
                    createdChain = true;
                }

                try
                {
                    // 为每个逻辑 Hook 分配独立跳转槽，避免多个 SafetyHook 叠在同一原生函数入口导致乱序释放破坏现场。
                    var childSlot = AllocateSlot();
                    var nextTarget = chain.CompactAndGetHeadTarget();
                    Volatile.Write(ref *(nint*)childSlot.TargetCell, nextTarget);

                    Hook<T> hook;
                    try
                    {
                        hook = Activator.CreateInstance(safetyHook, BindingFlags.Instance | BindingFlags.NonPublic,
                                   null, [childSlot.CodeAddress, detour, owner], null) as Hook<T>
                               ?? throw new InvalidOperationException("SafetyHook initialization failed.");
                    }
                    catch (TargetInvocationException invocationException) when (invocationException.InnerException is not null)
                    {
                        ExceptionDispatchInfo.Capture(invocationException.InnerException).Throw();
                        throw;
                    }

                    try
                    {
                        HookAddressField<T>.Set(hook, resolvedAddress);
                        chain.AddChild(hook, childSlot);
                        orderedHooks.Add(new(hook));
                        Volatile.Write(ref *(nint*)chain.EntrySlot.TargetCell, childSlot.CodeAddress);
                    }
                    catch
                    {
                        hook.Dispose();
                        unhookers.Remove(childSlot.CodeAddress);
                        throw;
                    }

                    return hook;
                }
                catch
                {
                    if (createdChain)
                    {
                        chains.Remove(resolvedAddress);
                        chainOrder.Remove(chain);
                        chain.Release(unhookers);
                    }
                    throw;
                }
            }
        }

        private static nint ResolveTargetAddress(nint procAddress)
        {
            try
            {
                return FollowJump.Invoke(null, [procAddress]) is nint address
                    ? address
                    : throw new InvalidOperationException($"Failed to resolve hook target 0x{procAddress:X}.");
            }
            catch (TargetInvocationException invocationException) when (invocationException.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(invocationException.InnerException).Throw();
                throw;
            }
        }

        private SafetyHookChain CreateChain(nint resolvedAddress)
        {
            var entrySlot = AllocateSlot();
            var unhooker = RegisterUnhooker.Invoke(null, [resolvedAddress])
                ?? throw new InvalidOperationException($"Failed to register unhooker for 0x{resolvedAddress:X}.");

            var handle = BootSafetyHookInlineCreate(resolvedAddress, entrySlot.CodeAddress, out var createError);
            if (handle == 0)
                throw new InvalidOperationException($"无法在 0x{resolvedAddress:X} 创建 SafetyHook Hook: {createError.Describe()}");

            var baseTrampoline = BootSafetyHookInlineGetTrampoline(handle);
            if (baseTrampoline == 0)
            {
                BootSafetyHookInlineDestroy(handle);
                throw new InvalidOperationException($"无法获取位于 0x{resolvedAddress:X} 的 SafetyHook 跳板地址。");
            }

            Volatile.Write(ref *(nint*)entrySlot.TargetCell, baseTrampoline);
            var beforeBytes = new byte[PATCH_SCAN_LENGTH];
            Marshal.Copy(resolvedAddress, beforeBytes, 0, beforeBytes.Length);

            if (BootSafetyHookInlineEnable(handle, out var enableError) == 0)
            {
                BootSafetyHookInlineDestroy(handle);
                throw new InvalidOperationException($"无法启用位于 0x{resolvedAddress:X} 的 SafetyHook Hook: {enableError.Describe()}");
            }

            TrimAfterHook.Invoke(unhooker, null);
            var afterBytes = new byte[PATCH_SCAN_LENGTH];
            Marshal.Copy(resolvedAddress, afterBytes, 0, afterBytes.Length);
            var patchLength = 0;
            for (var index = PATCH_SCAN_LENGTH - 1; index >= 0; index--)
            {
                if (beforeBytes[index] != afterBytes[index])
                {
                    patchLength = index + 1;
                    break;
                }
            }
            if (patchLength < MIN_PATCH_LENGTH)
                patchLength = MIN_PATCH_LENGTH;

            return new SafetyHookChain(resolvedAddress, handle, baseTrampoline, entrySlot, afterBytes[..patchLength]);
        }

        private StubSlot AllocateSlot()
        {
            if (slabs.Count == 0 || !slabs[^1].TryAllocate(out var slot))
            {
                var slab = SafetyHookStubSlab.Create();
                slabs.Add(slab);
                if (!slab.TryAllocate(out slot))
                    throw new InvalidOperationException("Fresh SafetyHook stub slab failed to allocate a slot.");
            }
            return slot;
        }
    }

    private static class HookAddressField<T> where T : Delegate
    {
        private static readonly FieldInfo Field =
            typeof(Hook<T>).GetField("address", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Hook<T>).FullName, "address");

        public static void Set
        (
            Hook<T> hook,
            nint    address
        ) => Field.SetValue(hook, address);
    }

    private sealed unsafe class SafetyHookChain
    (
        nint     targetAddress,
        nint     masterHandle,
        nint     baseTrampoline,
        StubSlot entrySlot,
        byte[]   patchedBytes
    )
    {
        private readonly List<ChildEntry> children = [];
        private nint                      handle   = masterHandle;

        public nint TargetAddress => targetAddress;
        public nint BaseTrampoline => baseTrampoline;
        public StubSlot EntrySlot => entrySlot;

        public nint CompactAndGetHeadTarget()
        {
            var previousLive = baseTrampoline;
            foreach (var child in children)
            {
                Volatile.Write(ref *(nint*)child.Slot.TargetCell, previousLive);
                if (child.Hook.TryGetTarget(out var hook) && !hook.IsDisposed)
                    previousLive = child.Slot.CodeAddress;
            }
            return previousLive;
        }

        public void AddChild
        (
            IDalamudHook hook,
            StubSlot     slot
        ) => children.Add(new(new(hook), slot));

        public void RetainSlabs()
        {
            entrySlot.Slab.Retained = true;
            foreach (var child in children)
                child.Slot.Slab.Retained = true;
        }

        public void Release(IDictionary unhookers)
        {
            Volatile.Write(ref *(nint*)entrySlot.TargetCell, baseTrampoline);
            foreach (var child in children)
                Volatile.Write(ref *(nint*)child.Slot.TargetCell, baseTrampoline);

            var currentHandle = handle;
            if (currentHandle == 0)
                return;

            // 若外部插件在本链之后叠加了新的入口 Hook，跳过 Destroy 以免覆盖外部补丁或释放其依赖的跳板；
            // 入口槽已切换为纯原生直通 baseTrampoline，不持有任何托管或程序集上下文引用。
            if (!MatchesPatchedBytes())
            {
                RetainSlabs();
                handle = 0;
                return;
            }

            handle = 0;
            BootSafetyHookInlineDestroy(currentHandle);
            foreach (var child in children)
                unhookers.Remove(child.Slot.CodeAddress);
        }

        private bool MatchesPatchedBytes() =>
            new ReadOnlySpan<byte>((void*)targetAddress, patchedBytes.Length).SequenceEqual(patchedBytes);

        private readonly record struct ChildEntry
        (
            WeakReference<IDalamudHook> Hook,
            StubSlot                    Slot
        );
    }

    private sealed unsafe class SafetyHookStubSlab
    {
        private nint baseAddress;
        private int  nextSlot;

        private SafetyHookStubSlab(nint baseAddress) => this.baseAddress = baseAddress;

        public bool Retained { get; set; }

        public static SafetyHookStubSlab Create()
        {
            var memory = VirtualAlloc(0, SLAB_SIZE, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (memory == 0)
                throw new OutOfMemoryException("Failed to allocate SafetyHook stub slab.");

            try
            {
                for (var index = 0; index < SLOTS_PER_SLAB; index++)
                {
                    var codePtr = (byte*)(memory + index * SLOT_CODE_SIZE);
                    var targetCell = memory + PAGE_SIZE + index * nint.Size;
                    // mov rax, &targetCell (10B) + mov rax, [rax] (3B) + nop (1B) = 14B 非 RIP 相对指令，满足近/远跳板长度要求。
                    codePtr[0]            = 0x48;
                    codePtr[1]            = 0xB8;
                    *(nint*)(codePtr + 2) = targetCell;
                    codePtr[10]           = 0x48;
                    codePtr[11]           = 0x8B;
                    codePtr[12]           = 0x00;
                    codePtr[13]           = 0x90;
                    codePtr[14]           = 0xFF;
                    codePtr[15]           = 0xE0;
                }

                if (!VirtualProtect(memory, PAGE_SIZE, PAGE_EXECUTE_READ, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                FlushInstructionCache(GetCurrentProcess(), memory, PAGE_SIZE);
                return new SafetyHookStubSlab(memory);
            }
            catch
            {
                VirtualFree(memory, 0, MEM_RELEASE);
                throw;
            }
        }

        public bool TryAllocate(out StubSlot slot)
        {
            if (nextSlot >= SLOTS_PER_SLAB)
            {
                slot = default;
                return false;
            }

            var index = nextSlot++;
            slot = new(this, baseAddress + index * SLOT_CODE_SIZE, baseAddress + PAGE_SIZE + index * nint.Size);
            return true;
        }

        public void Release()
        {
            var memory = baseAddress;
            if (memory == 0)
                return;
            baseAddress = 0;
            VirtualFree(memory, 0, MEM_RELEASE);
        }
    }

    private readonly record struct StubSlot
    (
        SafetyHookStubSlab Slab,
        nint               CodeAddress,
        nint               TargetCell
    );

    [StructLayout(LayoutKind.Sequential)]
    private struct SafetyHookError
    {
        public int  Type;
        public int  AllocatorError;
        public nint IP;

        public readonly string Describe() => Type switch
        {
            1 => $"BadAllocation (分配器错误 {AllocatorError})",
            0 or 100 or 101 => $"ErrorType({Type})",
            _ => $"ErrorType({Type}) (位于 0x{IP:X})"
        };
    }

    [DllImport("Dalamud.Boot.dll", EntryPoint = "BootSafetyHookInlineCreate", ExactSpelling = true)]
    private static extern nint BootSafetyHookInlineCreate(nint target, nint destination, out SafetyHookError error);

    [DllImport("Dalamud.Boot.dll", EntryPoint = "BootSafetyHookInlineDestroy", ExactSpelling = true)]
    private static extern void BootSafetyHookInlineDestroy(nint handle);

    [DllImport("Dalamud.Boot.dll", EntryPoint = "BootSafetyHookInlineEnable", ExactSpelling = true)]
    private static extern int BootSafetyHookInlineEnable(nint handle, out SafetyHookError error);

    [DllImport("Dalamud.Boot.dll", EntryPoint = "BootSafetyHookInlineGetTrampoline", ExactSpelling = true)]
    private static extern nint BootSafetyHookInlineGetTrampoline(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAlloc(nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(nint lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(nint lpAddress, nuint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushInstructionCache(nint hProcess, nint lpBaseAddress, nuint dwSize);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    #region 常量

    private const string SAFETY_HOOK_SWITCH = "TreeTools.PreferSafetyHook";
    private const int    PAGE_SIZE          = 4096;
    private const int    SLOT_CODE_SIZE     = 16;
    private const int    SLOTS_PER_SLAB     = PAGE_SIZE / SLOT_CODE_SIZE;
    private const nuint  SLAB_SIZE          = PAGE_SIZE * 2;
    private const int    PATCH_SCAN_LENGTH  = 32;
    private const int    MIN_PATCH_LENGTH   = 5;
    private const uint   MEM_COMMIT         = 0x1000;
    private const uint   MEM_RESERVE        = 0x2000;
    private const uint   MEM_RELEASE        = 0x8000;
    private const uint   PAGE_READWRITE     = 0x04;
    private const uint   PAGE_EXECUTE_READ  = 0x20;

    #endregion
}
