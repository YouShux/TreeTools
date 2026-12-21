using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using OmenTools;
using OmenTools.Extensions;
using OmenTools.Info.Lumina;
using OmenTools.Interop.Game;
using OmenTools.Interop.Game.Lumina;
using OmenTools.Interop.Game.Models;
using OmenTools.OmenService;
using OmenTools.OmenService.Abstractions;
using OmenTools.Threading;
using TreeTools.Data;
using TreeTools.Threading;
using IObjectTable = OmenTools.Dalamud.Services.Game.Object.Abstractions.IObjectTable;
using IAetheryteList = OmenTools.Dalamud.Services.Game.UI.Abstractions.IAetheryteList;
using OmenTaskHelper = OmenTools.Threading.TaskHelper.TaskHelper;
using TreeTooltipManager = TreeTools.Tooltips.TooltipManager;

namespace TreeTools;

public sealed partial class Runtime : IAsyncDisposable
{
    private static readonly object     CurrentLock       = new();
    private static Runtime?            current;
    private static readonly MethodInfo RegisterServices  = typeof(DService).GetMethod("InitializeServices", MEMBER_FLAGS)
        ?? throw new MissingMethodException(typeof(DService).FullName, "InitializeServices");
    private static readonly MethodInfo PreloadServices   = typeof(DService).GetMethod("PreloadServiceResources", MEMBER_FLAGS)
        ?? throw new MissingMethodException(typeof(DService).FullName, "PreloadServiceResources");
    private static readonly MethodInfo ResetServices     = typeof(DService).GetMethod("ResetServiceState", MEMBER_FLAGS)
        ?? throw new MissingMethodException(typeof(DService).FullName, "ResetServiceState");
    private static readonly Action     ClearCompSigCache = typeof(CompSig).GetMethod("ClearCache", BindingFlags.Static | BindingFlags.NonPublic)
        ?.CreateDelegate<Action>()
        ?? throw new MissingMethodException(typeof(CompSig).FullName, "ClearCache");
    private static readonly Action     ClearLuminaSearchCache = (typeof(DService).Assembly.GetType("OmenTools.Interop.Game.Lumina.Searcher.LuminaSearchIndexCache")
            ?? throw new TypeLoadException("OmenTools.Interop.Game.Lumina.Searcher.LuminaSearchIndexCache"))
        .GetMethod("Clear", BindingFlags.Static | BindingFlags.NonPublic)
        ?.CreateDelegate<Action>()
        ?? throw new MissingMethodException("OmenTools.Interop.Game.Lumina.Searcher.LuminaSearchIndexCache", "Clear");
    private static readonly FieldInfo  CachedICUArgsField = typeof(StringFormatExtension).GetField("cachedICUArgs", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(StringFormatExtension).FullName, "cachedICUArgs");
    private static readonly FieldInfo  ULDFileCacheField = typeof(AtkUldPartExtension).GetField("FileExistsCache", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(AtkUldPartExtension).FullName, "FileExistsCache");
    private static readonly FieldInfo  ULDThemePathField = typeof(AtkUldPartExtension).GetField("ThemeTexturePaths", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(AtkUldPartExtension).FullName, "ThemeTexturePaths");
    private readonly DService          state             = DService.Instance();
    private readonly object            lifecycleLock     = new();
    private readonly Task              expansionStartup;
    private Task?                      serviceStartup;
    private Task?                      disposal;
    private TreeTooltipManager?        tooltipManager;
    private bool                       expansionPrepared;

    private Runtime(IDalamudPluginInterface source)
    {
        Framework = source.GetService(typeof(IFramework)) as IFramework
            ?? throw new InvalidOperationException("Framework service is unavailable.");
        PluginLog = source.GetService(typeof(IPluginLog)) as IPluginLog
            ?? throw new InvalidOperationException("Plugin log service is unavailable.");
        ValidateServiceContract();
        PluginInterface = PluginInterfaceAdapter.Create(source);
        if (DService.IsInitialized || DService.IsDisposed)
            throw new InvalidOperationException("Upstream services already belong to another lifecycle.");
        var scanner = source.GetService(typeof(ISigScanner)) as ISigScanner
            ?? throw new InvalidOperationException("Signature scanner is unavailable.");
        var moduleCopyPointer = scanner.SearchBase;
        lifetime.AddAsync(() => ReleaseAsync<Action>(
        [
            () =>
            {
                if (expansionPrepared)
                    UninitializeExpansion();
            }
        ], static action => action()));
        expansionStartup = scanner.IsCopy && moduleCopyPointer != 0 ? Task.Run(() =>
        {
            lifetime.CancellationToken.ThrowIfCancellationRequested();
            expansionPrepared = true;
            InitializeExpansion(moduleCopyPointer);
            lifetime.CancellationToken.ThrowIfCancellationRequested();
        }, lifetime.CancellationToken) : Task.CompletedTask;
        lifetime.Track(expansionStartup);
    }

    internal static Runtime Current
    {
        get
        {
            lock (CurrentLock)
                return current ?? throw new InvalidOperationException("TreeTools Runtime has not been prepared.");
        }
    }

    internal IFramework Framework { get; }
    internal IPluginLog PluginLog { get; }

    internal TreeTooltipManager TooltipManager => Volatile.Read(ref tooltipManager)
        ?? throw new InvalidOperationException("TreeTools TooltipManager has not been initialized.");

    public IDalamudPluginInterface PluginInterface { get; }

    /// <summary>准备宿主运行上下文；同一程序集上下文只允许一个活动宿主。</summary>
    public static Runtime Prepare(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        lock (CurrentLock)
        {
            if (current is not null)
                throw new InvalidOperationException("TreeTools already belongs to an active host.");
            var runtime = new Runtime(pluginInterface);
            TaskHelper.BeginHostLifetime();
            Volatile.Write(ref current, runtime);
            return runtime;
        }
    }

    /// <summary>按上游依赖顺序启动服务；排除策略由宿主提供。</summary>
    public Task StartServicesAsync
    (
        IEnumerable<Type> excludedServices,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(excludedServices);
        lock (lifecycleLock)
        {
            if (disposal is not null || servicesStopping is not null || TaskHelper.IsHostStopping)
                throw new InvalidOperationException("TreeTools Runtime is stopping.");
            if (serviceStartup is not null)
                throw new InvalidOperationException("Services have already entered their lifecycle.");
            return serviceStartup = StartCoreAsync(excludedServices.ToArray(), cancellationToken);
        }
    }

    /// <summary>关闭新的任务队列创建入口；现有任务由各自作用域及退出链停止。</summary>
    public void BeginShutdown() => TaskHelper.CloseHostLifetime();

    private async Task StartCoreAsync
    (
        Type[]            excludedServices,
        CancellationToken cancellationToken
    )
    {
        await expansionStartup.WaitAsync(cancellationToken).ConfigureAwait(false);
        var serviceOrder = await Threading.FrameworkWorkScheduler.RunAsync(() =>
        {
            PrepareServices(excludedServices, cancellationToken);
            return Get<List<OmenServiceBase>>("ServiceOrder");
        }, cancellationToken).ConfigureAwait(false);
        await Task.Run(() => Invoke(PreloadServices, state, cancellationToken), cancellationToken).ConfigureAwait(false);
        await StartServicesAsync(serviceOrder, cancellationToken).ConfigureAwait(false);
        _ = await Threading.FrameworkWorkScheduler.RunAsync(() =>
        {
            var manager = new TreeTooltipManager(
                PluginInterface.GetService(typeof(IAddonLifecycle)) as IAddonLifecycle
                    ?? throw new InvalidOperationException("Addon lifecycle service is unavailable."),
                PluginInterface.GetService(typeof(IGameInteropProvider)) as IGameInteropProvider
                    ?? throw new InvalidOperationException("Game interop service is unavailable."),
                Framework,
                PluginLog);
            lifetime.AddAsync(() => ReleaseAsync<Action>(
            [
                () =>
                {
                    Volatile.Write(ref tooltipManager, null);
                    manager.Dispose();
                }
            ], static action => action()));
            manager.Initialize();
            Volatile.Write(ref tooltipManager, manager);
            var fontAtlas = UI.Fonts.Initialize(PluginInterface.UiBuilder, lifetime);
            try
            {
                RegisterFontAtlasDisposal(lifetime, fontAtlas);
            }
            catch
            {
                UI.Fonts.Shutdown();
                fontAtlas.Dispose();
                throw;
            }
            return manager;
        }, cancellationToken).ConfigureAwait(false);
        Set(nameof(DService.IsInitialized), true);
    }

    private static void RegisterFontAtlasDisposal
    (
        Lifecycle.FeatureLifetime                            lifetime,
        global::Dalamud.Interface.ManagedFontAtlas.IFontAtlas fontAtlas
    ) =>
        lifetime.AddAsync(() => ReleaseAsync<Action>(
        [
            UI.Fonts.Shutdown,
            fontAtlas.Dispose
        ], static action => action()));

    public ValueTask DisposeAsync()
    {
        lock (lifecycleLock)
            return new(disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        BeginShutdown();
        List<Exception> errors = [];
        try
        {
            await StopServicesAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }
        try
        {
            await Framework.RunOnFrameworkThread(() => PluginInterfaceAdapter.DisposeHooks(PluginInterface)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }
        finally
        {
            lock (CurrentLock)
                if (ReferenceEquals(current, this))
                    Volatile.Write(ref current, null);
        }
        if (errors.Count > 0)
            throw new AggregateException("Runtime cleanup failed.", errors);
    }

    private void PrepareServices
    (
        Type[]            excludedServices,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!PluginInterface.Inject(state))
            throw new InvalidOperationException("Upstream service injection failed.");
        Invoke(ResetServices, state);
        Set(nameof(DService.PI), PluginInterface);
        Set(nameof(DService.UIBuilder), PluginInterface.UiBuilder);

        lifetime.AddAsync(() => ReleaseAsync<Action>(
        [
            () => Set(nameof(DService.IsInitialized), false),
            () => Set(nameof(DService.IsDisposed), true)
        ], static action => action()));
        lifetime.AddAsync(() => ReleaseAsync(
        [
            () => Invoke(ResetServices, state),
            () => Throttler.Shared.Clear(),
            () => Set(nameof(DService.ObjectTable), null),
            () => Set(nameof(DService.AetheryteList), null),
            () => Get<Dictionary<Type, IOmenDalamudService>>("OmenDalamudServices").Clear(),
            ClearLuminaSearchCache,
            ULDPartResolver.ClearCache,
            () => CNWorldSheets.Clear(),
            LGBAssets.ResetCache,
            () => (ULDFileCacheField.GetValue(null) as System.Collections.IDictionary)?.Clear(),
            () => (ULDThemePathField.GetValue(null) as System.Collections.IDictionary)?.Clear(),
            ClearCompSigCache,
            () => (CachedICUArgsField.GetValue(null) as System.Collections.IDictionary)?.Clear(),
            AtkEventManager.DrainDeferredFreesNow
        ], static action => action()));
        lifetime.AddAsync(async () =>
        {
            var hooks = Get<ConditionalWeakTable<AssemblyLoadContext, ConcurrentDictionary<IDalamudHook, byte>>>("Hooks");
            try
            {
                await ReleaseAsync(hooks.SelectMany(static pair => pair.Value.Keys)
                    .Where(static hook => !hook.IsDisposed).ToArray(), static hook => hook.Dispose()).ConfigureAwait(false);
            }
            finally
            {
                // CWT.Clear 的旧容器会延迟释放依赖句柄；先断开已销毁 Hook 的委托与程序集引用。
                foreach (var group in hooks)
                    foreach (var hook in group.Value.Keys)
                        if (hook.IsDisposed) group.Value.TryRemove(hook, out _);
                hooks.Clear();
            }
        });
        lifetime.AddAsync(async () =>
        {
            var patches = Get<ConcurrentDictionary<MemoryPatch, byte>>("MemoryPatches");
            try
            {
                await ReleaseAsync(patches.Keys.ToArray(), static patch => patch.Dispose()).ConfigureAwait(false);
            }
            finally
            {
                patches.Clear();
            }
        });
        lifetime.AddAsync(async () =>
        {
            var helpers = Get<ConcurrentDictionary<OmenTaskHelper, byte>>("TaskHelpers");
            await ReleaseAsync(helpers.Keys.ToArray(), static helper => helper.Dispose()).ConfigureAwait(false);
        });

        Set(nameof(DService.ObjectTable), CreateWrapper("OmenTools.Dalamud.Services.Game.Object.ObjectTable"));
        Set(nameof(DService.AetheryteList), CreateWrapper("OmenTools.Dalamud.Services.Game.UI.AetheryteList"));
        var services = Get<Dictionary<Type, IOmenDalamudService>>("OmenDalamudServices");
        services[typeof(IObjectTable)]   = state.ObjectTable;
        services[typeof(IAetheryteList)] = state.AetheryteList;
        if (!expansionPrepared)
        {
            expansionPrepared = true;
            InitializeExpansion(state.SigScanner.SearchBase);
        }
        Invoke(RegisterServices, state, arguments: [excludedServices]);
    }

    private static void ValidateServiceContract()
    {
        foreach (var name in new[] { nameof(DService.IsInitialized), nameof(DService.IsDisposed), nameof(DService.PI),
                     nameof(DService.UIBuilder), nameof(DService.ObjectTable), nameof(DService.AetheryteList) })
            if (Property(name).GetSetMethod(true) is null)
                throw new MissingMethodException(typeof(DService).FullName, $"set_{name}");
        foreach (var name in new[] { "ServiceOrder", "Hooks", "MemoryPatches", "TaskHelpers", "OmenDalamudServices" })
            _ = Property(name);
        if (ServiceInitialized.GetSetMethod(true) is null || ServiceDisposed.GetSetMethod(true) is null)
            throw new MissingMethodException("Upstream service state setters are unavailable.");
        if (DataShareTags.FieldType != typeof(string[]) || DataShareTags.IsStatic || DataShareTags.IsInitOnly)
            throw new MissingFieldException(typeof(DataShareManager).FullName, "dataShareTags:string[]");
    }

    private static object CreateWrapper(string name) =>
        Activator.CreateInstance(typeof(DService).Assembly.GetType(name) ?? throw new TypeLoadException(name), true)
        ?? throw new InvalidOperationException($"Service wrapper {name} could not be constructed.");

    private T Get<T>(string name) => Property(name).GetValue(state) is T value
        ? value
        : throw new InvalidOperationException($"Service member {name} has an incompatible value.");

    private void Set
    (
        string  name,
        object? value
    ) => Property(name).SetValue(state, value);

    private static PropertyInfo Property(string name) => typeof(DService).GetProperty(name, MEMBER_FLAGS)
        ?? throw new MissingMemberException(typeof(DService).FullName, name);
}
