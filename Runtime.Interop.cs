using System.Buffers.Binary;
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
using Iced.Intel;
using OmenTools;
using Reloaded.Hooks.Definitions;
using HookBackend = Dalamud.Plugin.Services.IGameInteropProvider.HookBackend;

namespace TreeTools;

internal class PluginInterfaceAdapter : DispatchProxy
{
    private static readonly Type            HookManagerType       =
        typeof(IGameInteropProvider).Assembly.GetType("Dalamud.Hooking.Internal.HookManager", true)
        ?? throw new TypeLoadException("Dalamud HookManager is unavailable.");
    private static readonly MethodInfo      FollowJump            =
        HookManagerType.GetMethod("FollowJmp", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException("Dalamud.Hooking.Internal.HookManager", "FollowJmp");
    private static readonly PropertyInfo    HookSyncRootProp      =
        HookManagerType.GetProperty("HookEnableSyncRoot", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMemberException("Dalamud.Hooking.Internal.HookManager", "HookEnableSyncRoot");
    private static readonly MethodInfo      RegisterUnhooker      =
        HookManagerType.GetMethod("RegisterUnhooker", BindingFlags.Static | BindingFlags.Public, null, [typeof(nint)], null)
        ?? throw new MissingMethodException("Dalamud.Hooking.Internal.HookManager", "RegisterUnhooker");
    private static readonly PropertyInfo    UnhookersProp         =
        HookManagerType.GetProperty("Unhookers", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMemberException("Dalamud.Hooking.Internal.HookManager", "Unhookers");
    private static readonly PropertyInfo    TrackedHooksProp      =
        HookManagerType.GetProperty("TrackedHooks", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingMemberException("Dalamud.Hooking.Internal.HookManager", "TrackedHooks");
    private static readonly ConstructorInfo HookInfoCtor          =
        (typeof(IGameInteropProvider).Assembly.GetType("Dalamud.Hooking.Internal.HookInfo", true)
         ?? throw new TypeLoadException("Dalamud HookInfo is unavailable."))
        .GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [typeof(IDalamudHook), typeof(Delegate), typeof(Assembly)], null)
        ?? throw new MissingMethodException("Dalamud.Hooking.Internal.HookInfo", ".ctor");
    private static readonly MethodInfo      TrimAfterHook         =
        RegisterUnhooker.ReturnType.GetMethod("TrimAfterHook", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null)
        ?? throw new MissingMethodException(RegisterUnhooker.ReturnType.FullName, "TrimAfterHook");
    private static readonly Type            ReloadedHookType      =
        typeof(IGameInteropProvider).Assembly.GetType("Dalamud.Hooking.Internal.ReloadedHook`1", true)
        ?? throw new TypeLoadException("Dalamud ReloadedHook backend is unavailable.");
    private static readonly FieldInfo       OpenHookAddrField     =
        typeof(Hook<>).GetField("address", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(Hook<>).FullName, "address");
    private static readonly FieldInfo       OpenHookIDField       =
        typeof(Hook<>).GetField("<HookId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(Hook<>).FullName, "<HookId>k__BackingField");
    private static readonly FieldInfo       OpenReloadedImplField =
        ReloadedHookType.GetField("hookImpl", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(ReloadedHookType.FullName, "hookImpl");
    private static readonly PropertyInfo    HookProperty          = typeof(DService).GetProperty(nameof(DService.Hook))
        ?? throw new MissingMemberException(typeof(DService).FullName, nameof(DService.Hook));
    private IDalamudPluginInterface         source                = null!;
    private InteropProvider                 interopProvider       = null!;

    public static IDalamudPluginInterface Create(IDalamudPluginInterface source)
    {
        if (HookProperty.GetSetMethod(true) is null ||
            FollowJump.ReturnType != typeof(nint) || FollowJump.GetParameters() is not [{ ParameterType: var parameterType }] ||
            parameterType != typeof(nint) ||
            HookSyncRootProp.GetValue(null) is not Lock hookSyncRoot ||
            UnhookersProp.GetValue(null) is not IDictionary unhookers ||
            TrackedHooksProp.GetValue(null) is not IDictionary trackedHooks ||
            OpenHookAddrField.FieldType != typeof(nint) ||
            OpenHookIDField.FieldType != typeof(Guid) ||
            !OpenReloadedImplField.FieldType.IsGenericType ||
            OpenReloadedImplField.FieldType.GetGenericTypeDefinition() != typeof(IHook<>))
            throw new MissingMethodException("The fixed interop provider contract is unavailable.");
        var proxy = Create<IDalamudPluginInterface, PluginInterfaceAdapter>();
        var instance = (PluginInterfaceAdapter)(object)proxy;
        instance.source          = source;
        instance.interopProvider = new InteropProvider(
            source.GetService(typeof(IGameInteropProvider)) as IGameInteropProvider
            ?? throw new InvalidOperationException("Game interop service is unavailable."),
            source.GetService(typeof(ISigScanner)) as ISigScanner
            ?? throw new InvalidOperationException("Signature scanner service is unavailable."),
            hookSyncRoot,
            unhookers,
            trackedHooks);
        return proxy;
    }

    public static void DisposeHooks(IDalamudPluginInterface pluginInterface)
    {
        if ((object)pluginInterface is PluginInterfaceAdapter adapter)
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

    private static unsafe bool TryWriteCodeBytes
    (
        nint               target,
        ReadOnlySpan<byte> newBytes,
        ReadOnlySpan<byte> expectedCurrent
    )
    {
        var len = newBytes.Length;
        if (target == 0 || len == 0 || expectedCurrent.Length != len)
            return false;

        var aligned = (nint)(target & ~7L);
        var offset = (int)(target - aligned);
        if (offset + len <= 8)
        {
            if (!VirtualProtect(aligned, 8, PAGE_EXECUTE_READWRITE, out var oldProtect))
                return false;

            try
            {
                var qwordPtr = (long*)aligned;
                while (true)
                {
                    var before = Volatile.Read(ref *qwordPtr);
                    var after = before;
                    for (var i = 0; i < len; i++)
                    {
                        var shift = (offset + i) * 8;
                        if ((byte)(before >> shift) != expectedCurrent[i])
                            return false;
                        after = (after & ~(0xFFL << shift)) | ((long)newBytes[i] << shift);
                    }

                    if (Interlocked.CompareExchange(ref *qwordPtr, after, before) == before)
                        break;
                }

                FlushInstructionCache(GetCurrentProcess(), target, (nuint)len);
                return true;
            }
            finally
            {
                VirtualProtect(aligned, 8, oldProtect, out _);
            }
        }

        if (!VirtualProtect(target, (nuint)len, PAGE_EXECUTE_READWRITE, out var prevProtect))
            return false;

        try
        {
            var current = new ReadOnlySpan<byte>((void*)target, len);
            if (!current.SequenceEqual(expectedCurrent))
                return false;

            newBytes.CopyTo(new Span<byte>((void*)target, len));
            FlushInstructionCache(GetCurrentProcess(), target, (nuint)len);
            return true;
        }
        finally
        {
            VirtualProtect(target, (nuint)len, prevProtect, out _);
        }
    }

    private sealed unsafe class InteropProvider
    (
        IGameInteropProvider source,
        ISigScanner          scanner,
        Lock                 hookSyncRoot,
        IDictionary          unhookers,
        IDictionary          trackedHooks
    ) : IGameInteropProvider, IDisposable
    {
        private readonly List<WeakReference<IDalamudHook>> orderedHooks = [];
        private readonly Dictionary<nint, NearHookChain>   chains       = [];
        private readonly List<NearHookChain>               chainOrder   = [];
        private readonly List<ChildStubSlab>               childSlabs   = [];
        private readonly List<NearInlineSlab>              inlineSlabs  = [];
        private          bool                              preferNearHook;
        private          bool                              disposed;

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
                        chain.Release();
                    }
                    catch (Exception exception)
                    {
                        (errors ??= []).Add(exception);
                    }
                }
                chainOrder.Clear();
                chains.Clear();

                // 仅释放从未暴露给实时执行流的闲置页；已暴露页保持纯原生直通（零托管引用）以避免工作线程卸载竞态悬空执行。
                foreach (var slab in childSlabs)
                {
                    if (!slab.Exposed)
                        slab.Release();
                }
                childSlabs.Clear();

                foreach (var slab in inlineSlabs)
                {
                    if (!slab.Exposed)
                        slab.Release();
                }
                inlineSlabs.Clear();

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
        ) where T : Delegate
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (backend == HookBackend.Automatic && Volatile.Read(ref preferNearHook))
                return CreateNearHook(ResolveSymbolAddress(moduleName, exportName), detour);

            try
            {
                return source.HookFromSymbol(moduleName, exportName, detour, backend);
            }
            catch (Exception exception) when (backend == HookBackend.Automatic &&
                                               IsReloadedBufferAllocationFailure(exception))
            {
                Volatile.Write(ref preferNearHook, true);
                return CreateNearHook(ResolveSymbolAddress(moduleName, exportName), detour);
            }
        }

        public Hook<T> HookFromAddress<T>
        (
            nint        procAddress,
            T           detour,
            HookBackend backend = HookBackend.Automatic
        ) where T : Delegate
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (backend == HookBackend.Automatic && Volatile.Read(ref preferNearHook))
                return CreateNearHook(procAddress, detour);

            try
            {
                return source.HookFromAddress(procAddress, detour, backend);
            }
            catch (Exception exception) when (backend == HookBackend.Automatic &&
                                               IsReloadedBufferAllocationFailure(exception))
            {
                Volatile.Write(ref preferNearHook, true);
                return CreateNearHook(procAddress, detour);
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

        private Hook<T> CreateNearHook<T>
        (
            nint procAddress,
            T    detour
        ) where T : Delegate
        {
            ArgumentNullException.ThrowIfNull(detour);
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
                    var childSlot = AllocateChildSlot();
                    var nextTarget = chain.CurrentHeadTarget;
                    Volatile.Write(ref *(nint*)childSlot.TargetCell, nextTarget);

                    var hookImpl = new NearSlotHookImpl<T>(childSlot.TargetCell, nextTarget, detour);
                    var hook = ReloadedHookFactory<T>.Create(resolvedAddress, hookImpl, detour, owner, trackedHooks);
                    childSlot.Slab.MarkExposed();
                    chain.AddChild(childSlot);
                    orderedHooks.Add(new(hook));
                    return hook;
                }
                catch
                {
                    if (createdChain)
                    {
                        chains.Remove(resolvedAddress);
                        chainOrder.Remove(chain);
                        chain.Release();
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

        private static nint ResolveSymbolAddress
        (
            string moduleName,
            string exportName
        )
        {
            var module = GetModuleHandleW(moduleName);
            if (module == 0)
                throw new InvalidOperationException($"Could not get a handle to module {moduleName}");
            var proc = GetProcAddress(module, exportName);
            if (proc == 0)
                throw new InvalidOperationException($"Could not get the address of {moduleName}::{exportName}");
            return proc;
        }

        private static bool IsReloadedBufferAllocationFailure(Exception exception)
        {
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (string.Equals(current.GetType().FullName, "Reloaded.Memory.Buffers.BufferAllocationException", StringComparison.Ordinal) ||
                    current.Message.StartsWith("Unable to find memory location to fit ", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private NearHookChain CreateChain(nint resolvedAddress)
        {
            // 目标入口已是 Reloaded.Hooks 的 7 字节绝对间接跳转（FF 24 25 <disp32>）时，直接原子改写其 8 字节指针槽。
            if (TryReadReloadedIndirectCell(resolvedAddress, out var cellAddress, out var previousTarget))
            {
                var entrySlot = AllocateChildSlot();
                Volatile.Write(ref *(nint*)entrySlot.TargetCell, previousTarget);
                if (Interlocked.CompareExchange(ref *(nint*)cellAddress, entrySlot.CodeAddress, previousTarget) == previousTarget)
                {
                    entrySlot.Slab.MarkExposed();
                    return NearHookChain.CreateIndirect(resolvedAddress, cellAddress, previousTarget, entrySlot);
                }
            }

            // 首次挂接新函数或非 Reloaded 入口时，在目标 +-1.75GB 内分配纯指令 128 字节对齐跳板页（零内联数据指针），
            // 避免任何 SafetyHook 跳板混入，确保后续 Reloaded.Hooks FunctionPatcher 扫描零错位。
            DecodePrologue(resolvedAddress, out var instructions, out var prologueLen);
            var inlineSlot = AllocateNearInlineSlot(resolvedAddress, prologueLen);
            var relayAddress = inlineSlot.CodeAddress;
            var entryTargetCell = inlineSlot.TargetCell;
            var baseTrampoline = relayAddress + INLINE_TRAMPOLINE_OFFSET;

            var relocated = RelocatePrologue(instructions, baseTrampoline);
            var returnJumpOffset = INLINE_TRAMPOLINE_OFFSET + relocated.Length;
            if (returnJumpOffset + REL32_JUMP_LENGTH > INLINE_SLOT_SIZE)
                throw new InvalidOperationException($"Relocated prologue at 0x{resolvedAddress:X} exceeded {INLINE_SLOT_SIZE} bytes.");

            var slotCode = new byte[INLINE_SLOT_SIZE];
            slotCode.AsSpan().Fill(0x90);

            // +0x00：FF 25 <disp32>（jmp qword ptr [rip + disp32]）直读独立数据页槽位，不破坏任何寄存器。
            var cellDisp = checked((int)(entryTargetCell - (relayAddress + RIP_JMP_LENGTH)));
            slotCode[0] = 0xFF;
            slotCode[1] = 0x25;
            BinaryPrimitives.WriteInt32LittleEndian(slotCode.AsSpan(2, 4), cellDisp);

            // +0x10：重定位后的原始序言 + E9 rel32 回跳到 resolvedAddress + prologueLen。
            relocated.CopyTo(slotCode.AsSpan(INLINE_TRAMPOLINE_OFFSET));
            var returnTarget = resolvedAddress + prologueLen;
            var returnSite = baseTrampoline + relocated.Length;
            var returnRel = checked((int)(returnTarget - (returnSite + REL32_JUMP_LENGTH)));
            slotCode[returnJumpOffset] = 0xE9;
            BinaryPrimitives.WriteInt32LittleEndian(slotCode.AsSpan(returnJumpOffset + 1, 4), returnRel);

            Volatile.Write(ref *(nint*)entryTargetCell, baseTrampoline);
            inlineSlot.Slab.WriteSlot(inlineSlot.SlotIndex, slotCode);

            var originalBytes = new ReadOnlySpan<byte>((void*)resolvedAddress, prologueLen).ToArray();
            var patchedBytes = new byte[prologueLen];
            patchedBytes.AsSpan().Fill(0x90);
            var entryRel = checked((int)(relayAddress - (resolvedAddress + REL32_JUMP_LENGTH)));
            patchedBytes[0] = 0xE9;
            BinaryPrimitives.WriteInt32LittleEndian(patchedBytes.AsSpan(1, 4), entryRel);

            var unhooker = RegisterUnhooker.Invoke(null, [resolvedAddress])
                ?? throw new InvalidOperationException($"Failed to register unhooker for 0x{resolvedAddress:X}.");

            if (!TryWriteCodeBytes(resolvedAddress, patchedBytes, originalBytes))
                throw new InvalidOperationException($"Failed to patch function entry at 0x{resolvedAddress:X}.");

            TrimAfterHook.Invoke(unhooker, null);
            inlineSlot.Slab.MarkExposed();
            return NearHookChain.CreateInline(resolvedAddress, entryTargetCell, baseTrampoline, originalBytes, patchedBytes);
        }

        private bool TryReadReloadedIndirectCell
        (
            nint     resolvedAddress,
            out nint cellAddress,
            out nint previousTarget
        )
        {
            cellAddress    = 0;
            previousTarget = 0;

            if (!unhookers.Contains(resolvedAddress) ||
                !TryQueryCommittedMemory(resolvedAddress, RELOADED_ABS_JMP_LENGTH, out var codeProtect) ||
                (codeProtect & READABLE_PROTECT_MASK) == 0)
                return false;

            var code = (byte*)resolvedAddress;
            if (code[0] != 0xFF || code[1] != 0x24 || code[2] != 0x25)
                return false;

            var disp32 = *(uint*)(code + 3);
            if (disp32 < MIN_USER_ADDRESS || disp32 > MAX_POSITIVE_DISP32)
                return false;

            var candidateCell = (nint)disp32;
            if (!TryQueryCommittedMemory(candidateCell, (nuint)nint.Size, out var cellProtect) ||
                (cellProtect & WRITABLE_PROTECT_MASK) == 0)
                return false;

            var target = Volatile.Read(ref *(nint*)candidateCell);
            if ((nuint)target < MIN_USER_ADDRESS || (ulong)(nuint)target > MAX_USER_ADDRESS ||
                !TryQueryCommittedMemory(target, 1, out var targetProtect) ||
                (targetProtect & EXECUTABLE_PROTECT_MASK) == 0)
                return false;

            cellAddress    = candidateCell;
            previousTarget = target;
            return true;
        }

        private static void DecodePrologue
        (
            nint                resolvedAddress,
            out InstructionList instructions,
            out int             prologueLen
        )
        {
            if (!TryQueryCommittedMemory(resolvedAddress, REL32_JUMP_LENGTH, out var protect) ||
                (protect & READABLE_PROTECT_MASK) == 0)
                throw new InvalidOperationException($"Hook target 0x{resolvedAddress:X} is not readable.");

            var readableBytes = MAX_PROLOGUE_SCAN;
            while (readableBytes > REL32_JUMP_LENGTH &&
                   !TryQueryCommittedMemory(resolvedAddress, (nuint)readableBytes, out _))
                readableBytes--;

            var buffer = new byte[readableBytes];
            Marshal.Copy(resolvedAddress, buffer, 0, readableBytes);

            var reader = new ByteArrayCodeReader(buffer);
            var decoder = Decoder.Create(64, reader);
            decoder.IP = (ulong)resolvedAddress;

            instructions = new InstructionList();
            prologueLen  = 0;

            while (prologueLen < MIN_INLINE_HOOK_LENGTH)
            {
                if (prologueLen >= readableBytes)
                    throw new InvalidOperationException($"Not enough readable prologue bytes at 0x{resolvedAddress:X}.");

                decoder.Decode(out var instruction);
                if (instruction.IsInvalid || instruction.Length == 0 || prologueLen + instruction.Length > readableBytes)
                    throw new InvalidOperationException($"Failed to decode instruction at 0x{resolvedAddress + prologueLen:X}.");

                instructions.Add(instruction);
                prologueLen += instruction.Length;

                // 已有 >= 5 字节且遇终结指令（如 5 字节 E9 跳板或短叶函数 ret）或紧随 int3 填充时立即停步，
                // 避免越界覆盖函数体后的返回落点或填充区；常规函数取满 >= 7 字节以匹配 Reloaded.Hooks 长度。
                if (prologueLen >= REL32_JUMP_LENGTH && IsPrologueTerminator(instruction, buffer, prologueLen))
                    break;
            }
        }

        private static bool IsPrologueTerminator
        (
            in Instruction instruction,
            byte[]         buffer,
            int            nextOffset
        )
        {
            if (instruction.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or
                FlowControl.IndirectBranch or FlowControl.Exception or FlowControl.Interrupt)
                return true;
            return nextOffset < buffer.Length && buffer[nextOffset] == 0xCC;
        }

        private static byte[] RelocatePrologue
        (
            InstructionList instructions,
            nint            baseTrampoline
        )
        {
            var writer = new BufferCodeWriter(INLINE_SLOT_SIZE);
            var block = new InstructionBlock(writer, instructions, (ulong)baseTrampoline);
            if (!BlockEncoder.TryEncode(64, block, out var errorMessage, out _))
                throw new InvalidOperationException($"Failed to relocate prologue to 0x{baseTrampoline:X}: {errorMessage}");
            return writer.ToArray();
        }

        private static bool TryQueryCommittedMemory
        (
            nint     address,
            nuint    length,
            out uint protect
        )
        {
            protect = 0;
            if ((nuint)address < MIN_USER_ADDRESS || length == 0)
                return false;
            if (VirtualQuery(address, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
                return false;
            if (info.State != MEM_COMMIT || (info.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0)
                return false;

            var offset = (nuint)address - (nuint)info.BaseAddress;
            if (offset > info.RegionSize || length > info.RegionSize - offset)
                return false;

            protect = info.Protect;
            return true;
        }

        private ChildStubSlot AllocateChildSlot()
        {
            if (childSlabs.Count == 0 || !childSlabs[^1].TryAllocate(out var slot))
            {
                var slab = ChildStubSlab.Create();
                childSlabs.Add(slab);
                if (!slab.TryAllocate(out slot))
                    throw new InvalidOperationException("Fresh child stub slab failed to allocate a slot.");
            }
            return slot;
        }

        private NearInlineSlot AllocateNearInlineSlot
        (
            nint targetAddress,
            int  prologueLen
        )
        {
            for (var index = inlineSlabs.Count - 1; index >= 0; index--)
            {
                var existing = inlineSlabs[index];
                if (existing.IsWithinNearRange(targetAddress) &&
                    existing.IsWithinNearRange(targetAddress + prologueLen) &&
                    existing.TryAllocate(out var slot))
                    return slot;
            }

            var slab = NearInlineSlab.CreateNear(targetAddress);
            inlineSlabs.Add(slab);
            if (!slab.TryAllocate(out var allocated))
                throw new InvalidOperationException("Fresh near inline slab failed to allocate a slot.");
            return allocated;
        }
    }

    private sealed class BufferCodeWriter(int capacity) : CodeWriter
    {
        private readonly List<byte> bytes = new(capacity);

        public override void WriteByte(byte value) => bytes.Add(value);

        public byte[] ToArray() => bytes.ToArray();
    }

    private sealed unsafe class NearSlotHookImpl<T>
    (
        nint targetCell,
        nint originalTarget,
        T    detour
    ) : IHook<T> where T : Delegate
    {
        private readonly T    detour         = detour;
        private readonly nint detourPointer  = Marshal.GetFunctionPointerForDelegate(detour);
        private readonly T    original       = Marshal.GetDelegateForFunctionPointer<T>(originalTarget);
        private          bool enabled;

        public T OriginalFunction => original;
        public IReverseWrapper<T> ReverseWrapper => throw new NotSupportedException("NearSlotHookImpl does not expose a Reloaded ReverseWrapper.");
        public bool IsHookEnabled => Volatile.Read(ref enabled);
        public bool IsHookActivated => true;
        public nint OriginalFunctionAddress => originalTarget;
        public nint OriginalFunctionWrapperAddress => originalTarget;

        public IHook<T> Activate() => this;

        IHook IHook.Activate() => this;

        public void Enable()
        {
            Volatile.Write(ref *(nint*)targetCell, detourPointer);
            Volatile.Write(ref enabled, true);
        }

        public void Disable()
        {
            Volatile.Write(ref *(nint*)targetCell, originalTarget);
            Volatile.Write(ref enabled, false);
            GC.KeepAlive(detour);
        }
    }

    private static class ReloadedHookFactory<T> where T : Delegate
    {
        private static readonly Type      ConcreteType  = ReloadedHookType.MakeGenericType(typeof(T));
        private static readonly FieldInfo AddressField  =
            typeof(Hook<T>).GetField("address", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Hook<T>).FullName, "address");
        private static readonly FieldInfo HookIDField   =
            typeof(Hook<T>).GetField("<HookId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Hook<T>).FullName, "<HookId>k__BackingField");
        private static readonly FieldInfo HookImplField =
            ConcreteType.GetField("hookImpl", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(ConcreteType.FullName, "hookImpl");

        public static Hook<T> Create
        (
            nint        resolvedAddress,
            IHook<T>    impl,
            T           detour,
            Assembly    owner,
            IDictionary trackedHooks
        )
        {
            var hook = (Hook<T>)RuntimeHelpers.GetUninitializedObject(ConcreteType);
            var hookID = Guid.NewGuid();
            AddressField.SetValue(hook, resolvedAddress);
            HookIDField.SetValue(hook, hookID);
            HookImplField.SetValue(hook, impl);
            trackedHooks[hookID] = HookInfoCtor.Invoke([hook, detour, owner]);
            return hook;
        }
    }

    private sealed unsafe class NearHookChain
    {
        private readonly nint                targetAddress;
        private readonly nint                indirectCellAddress;
        private readonly nint                indirectEntryCodeAddress;
        private readonly nint                entryTargetCell;
        private readonly nint                baseTrampoline;
        private readonly byte[]              originalBytes;
        private readonly byte[]              patchedBytes;
        private readonly List<ChildStubSlot> children = [];
        private          nint                currentHeadTarget;

        private NearHookChain
        (
            nint   targetAddress,
            nint   indirectCellAddress,
            nint   indirectEntryCodeAddress,
            nint   entryTargetCell,
            nint   baseTrampoline,
            byte[] originalBytes,
            byte[] patchedBytes
        )
        {
            this.targetAddress            = targetAddress;
            this.indirectCellAddress      = indirectCellAddress;
            this.indirectEntryCodeAddress = indirectEntryCodeAddress;
            this.entryTargetCell          = entryTargetCell;
            this.baseTrampoline           = baseTrampoline;
            this.originalBytes            = originalBytes;
            this.patchedBytes             = patchedBytes;
            currentHeadTarget             = baseTrampoline;
        }

        public static NearHookChain CreateInline
        (
            nint   targetAddress,
            nint   entryTargetCell,
            nint   baseTrampoline,
            byte[] originalBytes,
            byte[] patchedBytes
        ) => new(targetAddress, 0, 0, entryTargetCell, baseTrampoline, originalBytes, patchedBytes);

        public static NearHookChain CreateIndirect
        (
            nint          targetAddress,
            nint          indirectCellAddress,
            nint          previousTarget,
            ChildStubSlot entrySlot
        ) => new(targetAddress, indirectCellAddress, entrySlot.CodeAddress, entrySlot.TargetCell, previousTarget, [], []);

        public nint CurrentHeadTarget => currentHeadTarget;

        public void AddChild(ChildStubSlot slot)
        {
            children.Add(slot);
            currentHeadTarget = slot.CodeAddress;
            Volatile.Write(ref *(nint*)entryTargetCell, slot.CodeAddress);
        }

        public void Release()
        {
            Volatile.Write(ref *(nint*)entryTargetCell, baseTrampoline);
            foreach (var child in children)
                Volatile.Write(ref *(nint*)child.TargetCell, baseTrampoline);

            if (indirectCellAddress != 0)
            {
                Interlocked.CompareExchange(ref *(nint*)indirectCellAddress, baseTrampoline, indirectEntryCodeAddress);
                return;
            }

            if (originalBytes.Length == 0 || patchedBytes.Length != originalBytes.Length)
                return;

            // 若外部插件在本链之后叠加了新的入口 Hook，跳过入口还原以免覆盖外部补丁；
            // entryTargetCell 已切回纯原生直通 baseTrampoline，无托管或程序集引用。
            TryWriteCodeBytes(targetAddress, originalBytes, patchedBytes);
        }
    }

    private sealed unsafe class ChildStubSlab
    {
        private nint baseAddress;
        private int  nextSlot;

        private ChildStubSlab(nint baseAddress) => this.baseAddress = baseAddress;

        public bool Exposed { get; private set; }

        public void MarkExposed() => Exposed = true;

        public static ChildStubSlab Create()
        {
            var memory = VirtualAlloc(0, SLAB_SIZE, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (memory == 0)
                throw new OutOfMemoryException("Failed to allocate child hook stub slab.");

            try
            {
                new Span<byte>((void*)memory, PAGE_SIZE).Fill(0x90);
                for (var index = 0; index < CHILD_SLOTS_PER_SLAB; index++)
                {
                    var codeAddr = memory + index * CHILD_SLOT_CODE_SIZE;
                    var targetCell = memory + PAGE_SIZE + index * nint.Size;
                    var codePtr = (byte*)codeAddr;
                    // FF 25 <disp32>：RIP 相对间接跳转至独立数据页槽位，不破坏任何寄存器且代码页无原始指针数据。
                    var disp = checked((int)(targetCell - (codeAddr + RIP_JMP_LENGTH)));
                    codePtr[0] = 0xFF;
                    codePtr[1] = 0x25;
                    BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(codePtr + 2, 4), disp);
                }

                if (!VirtualProtect(memory, PAGE_SIZE, PAGE_EXECUTE_READ, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                FlushInstructionCache(GetCurrentProcess(), memory, PAGE_SIZE);
                return new ChildStubSlab(memory);
            }
            catch
            {
                VirtualFree(memory, 0, MEM_RELEASE);
                throw;
            }
        }

        public bool TryAllocate(out ChildStubSlot slot)
        {
            if (nextSlot >= CHILD_SLOTS_PER_SLAB)
            {
                slot = default;
                return false;
            }

            var index = nextSlot++;
            slot = new(this, baseAddress + index * CHILD_SLOT_CODE_SIZE, baseAddress + PAGE_SIZE + index * nint.Size);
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

    private sealed unsafe class NearInlineSlab
    {
        private nint baseAddress;
        private int  nextSlot;

        private NearInlineSlab(nint baseAddress) => this.baseAddress = baseAddress;

        public bool Exposed { get; private set; }

        public void MarkExposed() => Exposed = true;

        public bool IsWithinNearRange(nint target)
        {
            if (baseAddress == 0)
                return false;
            var distance = Math.Abs((long)baseAddress - (long)target);
            return distance <= NEAR_SEARCH_LIMIT;
        }

        public static NearInlineSlab CreateNear(nint targetAddress)
        {
            var memory = TryReserveNear(targetAddress, SLAB_SIZE);
            if (memory == 0)
                throw new OutOfMemoryException($"Failed to allocate near inline slab within +-1.75GB of 0x{targetAddress:X}.");

            try
            {
                new Span<byte>((void*)memory, PAGE_SIZE).Fill(0x90);
                if (!VirtualProtect(memory, PAGE_SIZE, PAGE_EXECUTE_READ, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                FlushInstructionCache(GetCurrentProcess(), memory, PAGE_SIZE);
                return new NearInlineSlab(memory);
            }
            catch
            {
                VirtualFree(memory, 0, MEM_RELEASE);
                throw;
            }
        }

        public bool TryAllocate(out NearInlineSlot slot)
        {
            if (nextSlot >= INLINE_SLOTS_PER_SLAB)
            {
                slot = default;
                return false;
            }

            var index = nextSlot++;
            slot = new(this, index, baseAddress + index * INLINE_SLOT_SIZE, baseAddress + PAGE_SIZE + index * nint.Size);
            return true;
        }

        public void WriteSlot
        (
            int                slotIndex,
            ReadOnlySpan<byte> slotCode
        )
        {
            if (slotCode.Length != INLINE_SLOT_SIZE)
                throw new ArgumentOutOfRangeException(nameof(slotCode));

            var slotAddress = baseAddress + slotIndex * INLINE_SLOT_SIZE;
            if (!VirtualProtect(slotAddress, INLINE_SLOT_SIZE, PAGE_EXECUTE_READWRITE, out var oldProtect))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                slotCode.CopyTo(new Span<byte>((void*)slotAddress, INLINE_SLOT_SIZE));
                FlushInstructionCache(GetCurrentProcess(), slotAddress, INLINE_SLOT_SIZE);
            }
            finally
            {
                VirtualProtect(slotAddress, INLINE_SLOT_SIZE, oldProtect, out _);
            }
        }

        public void Release()
        {
            var memory = baseAddress;
            if (memory == 0)
                return;
            baseAddress = 0;
            VirtualFree(memory, 0, MEM_RELEASE);
        }

        private static nint TryReserveNear
        (
            nint  targetAddress,
            nuint size
        )
        {
            var target = (long)targetAddress;
            var minAddr = Math.Max((long)MIN_USER_ADDRESS, target - NEAR_SEARCH_LIMIT);
            var maxAddr = Math.Min((long)MAX_USER_ADDRESS - (long)size, target + NEAR_SEARCH_LIMIT - (long)size);

            var allocated = TryReserveFromRange(target, maxAddr, size);
            return allocated != 0 ? allocated : TryReserveFromRange(minAddr, target, size);
        }

        private static nint TryReserveFromRange
        (
            long  start,
            long  end,
            nuint size
        )
        {
            var cursor = AlignUp(start, ALLOC_GRANULARITY);
            var infoSize = (nuint)sizeof(MemoryBasicInformation);

            while (cursor + (long)size <= end)
            {
                if (VirtualQuery((nint)cursor, out var info, infoSize) == 0)
                    break;

                var regionEnd = (long)info.BaseAddress + (long)info.RegionSize;
                if (info.State == MEM_FREE)
                {
                    var alignedBase = AlignUp(Math.Max(cursor, (long)info.BaseAddress), ALLOC_GRANULARITY);
                    if (alignedBase + (long)size <= regionEnd && alignedBase + (long)size <= end)
                    {
                        var allocated = VirtualAlloc((nint)alignedBase, size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                        if (allocated != 0)
                            return allocated;
                    }
                }

                if (regionEnd <= cursor)
                    break;

                cursor = AlignUp(regionEnd, ALLOC_GRANULARITY);
            }

            return 0;
        }

        private static long AlignUp
        (
            long value,
            long alignment
        ) => (value + alignment - 1L) & ~(alignment - 1L);
    }

    private readonly record struct ChildStubSlot
    (
        ChildStubSlab Slab,
        nint          CodeAddress,
        nint          TargetCell
    );

    private readonly record struct NearInlineSlot
    (
        NearInlineSlab Slab,
        int            SlotIndex,
        nint           CodeAddress,
        nint           TargetCell
    );

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint   BaseAddress;
        public nint   AllocationBase;
        public uint   AllocationProtect;
        public ushort PartitionID;
        public ushort Reserved;
        public nuint  RegionSize;
        public uint   State;
        public uint   Protect;
        public uint   Type;
        public uint   Alignment2;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAlloc(nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQuery(nint lpAddress, out MemoryBasicInformation lpBuffer, nuint dwLength);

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

    private const int   PAGE_SIZE                = 4096;
    private const int   CHILD_SLOT_CODE_SIZE     = 16;
    private const int   CHILD_SLOTS_PER_SLAB     = PAGE_SIZE / CHILD_SLOT_CODE_SIZE;
    private const int   INLINE_SLOT_SIZE         = 128;
    private const int   INLINE_SLOTS_PER_SLAB    = PAGE_SIZE / INLINE_SLOT_SIZE;
    private const int   INLINE_TRAMPOLINE_OFFSET = 16;
    private const nuint SLAB_SIZE                = PAGE_SIZE * 2;
    private const int   REL32_JUMP_LENGTH        = 5;
    private const int   RIP_JMP_LENGTH           = 6;
    private const int   MIN_INLINE_HOOK_LENGTH   = 7;
    private const int   MAX_PROLOGUE_SCAN        = 32;
    private const nuint RELOADED_ABS_JMP_LENGTH  = 7;
    private const long  NEAR_SEARCH_LIMIT        = 0x70000000L;
    private const long  ALLOC_GRANULARITY        = 0x10000L;
    private const nuint MIN_USER_ADDRESS         = 0x10000;
    private const uint  MAX_POSITIVE_DISP32      = 0x7FFFFFFF;
    private const ulong MAX_USER_ADDRESS         = 0x7FFFFFFFFFFFUL;
    private const uint  MEM_COMMIT               = 0x1000;
    private const uint  MEM_RESERVE              = 0x2000;
    private const uint  MEM_RELEASE              = 0x8000;
    private const uint  MEM_FREE                 = 0x10000;
    private const uint  PAGE_NOACCESS            = 0x01;
    private const uint  PAGE_READONLY            = 0x02;
    private const uint  PAGE_READWRITE           = 0x04;
    private const uint  PAGE_WRITECOPY           = 0x08;
    private const uint  PAGE_EXECUTE             = 0x10;
    private const uint  PAGE_EXECUTE_READ        = 0x20;
    private const uint  PAGE_EXECUTE_READWRITE   = 0x40;
    private const uint  PAGE_EXECUTE_WRITECOPY   = 0x80;
    private const uint  PAGE_GUARD               = 0x100;
    private const uint  READABLE_PROTECT_MASK    = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    private const uint  WRITABLE_PROTECT_MASK    = PAGE_READWRITE | PAGE_EXECUTE_READWRITE;
    private const uint  EXECUTABLE_PROTECT_MASK  = PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;

    #endregion
}
