using Dalamud.Plugin.Services;
using Lumina.Data;
using TreeTools.Tooltips.Adapters;
using NativeFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TreeTools.Tooltips;

public sealed class TooltipManager : IDisposable
{
    private readonly TooltipHandlerRegistry<Action<ItemTooltipContext>>   itemRegistry   = new();
    private readonly TooltipHandlerRegistry<Action<ActionTooltipContext>> actionRegistry = new();
    private readonly TooltipHandlerRegistry<Action<StatusTooltipContext>> statusRegistry = new();
    private readonly TooltipHandlerRegistry<Action<TextTooltipContext>>   textRegistry   = new();
    private readonly ItemTooltipAdapter                                   itemAdapter;
    private readonly ActionTooltipAdapter                                 actionAdapter;
    private readonly StatusTooltipAdapter                                 statusAdapter;
    private readonly TextTooltipAdapter                                   textAdapter;
    private bool                                                          disposed;

    internal TooltipManager
    (
        IAddonLifecycle      addonLifecycle,
        IGameInteropProvider interopProvider,
        IFramework           framework,
        IPluginLog           pluginLog
    )
    {
        var inlineSpace = ResolveInlineSpace();
        itemAdapter   = new(addonLifecycle, framework, itemRegistry, inlineSpace);
        actionAdapter = new(addonLifecycle, framework, actionRegistry, inlineSpace);
        statusAdapter = new(interopProvider, pluginLog, statusRegistry, inlineSpace);
        textAdapter   = new(interopProvider, pluginLog, textRegistry, inlineSpace);
    }

    public static TooltipManager Instance() => Runtime.Current.TooltipManager;

    internal void Initialize()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            itemAdapter.Initialize();
            actionAdapter.Initialize();
            statusAdapter.Initialize();
            textAdapter.Initialize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void TriggerItemDetailUpdate() => itemAdapter.TriggerUpdate();

    public void TriggerActionDetailUpdate() => actionAdapter.TriggerUpdate();

    public void RegItem
    (
        Action<ItemTooltipContext> handler,
        int                        priority = TooltipPriority.NORMAL
    ) => itemRegistry.Register(handler, priority);

    public void UnregItem(Action<ItemTooltipContext> handler) =>
        itemRegistry.Unregister(handler);

    public void RegAction
    (
        Action<ActionTooltipContext> handler,
        int                          priority = TooltipPriority.NORMAL
    ) => actionRegistry.Register(handler, priority);

    public void UnregAction(Action<ActionTooltipContext> handler) =>
        actionRegistry.Unregister(handler);

    public void RegStatus
    (
        Action<StatusTooltipContext> handler,
        int                          priority = TooltipPriority.NORMAL
    ) => statusRegistry.Register(handler, priority);

    public void UnregStatus(Action<StatusTooltipContext> handler) =>
        statusRegistry.Unregister(handler);

    public void RegText
    (
        Action<TextTooltipContext> handler,
        int                        priority = TooltipPriority.NORMAL
    ) => textRegistry.Register(handler, priority);

    public void UnregText(Action<TextTooltipContext> handler) =>
        textRegistry.Unregister(handler);

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        List<Exception>? errors = null;
        DisposeAdapter(textAdapter, ref errors);
        DisposeAdapter(statusAdapter, ref errors);
        DisposeAdapter(actionAdapter, ref errors);
        DisposeAdapter(itemAdapter, ref errors);

        itemRegistry.Clear();
        actionRegistry.Clear();
        statusRegistry.Clear();
        textRegistry.Clear();

        if (errors is not null)
            throw new AggregateException("TooltipManager failed to dispose cleanly.", errors);
    }

    private static void DisposeAdapter
    (
        IDisposable          adapter,
        ref List<Exception>? errors
    )
    {
        try
        {
            adapter.Dispose();
        }
        catch (Exception ex)
        {
            (errors ??= []).Add(ex);
        }
    }

    private static unsafe char ResolveInlineSpace()
    {
        var nativeFramework = NativeFramework.Instance();
        if (nativeFramework == null)
            return ' ';

        return (Language)(nativeFramework->ClientLanguage + 1) is
            Language.ChineseSimplified or
            Language.ChineseTraditional or
            Language.TraditionalChinese or
            Language.Japanese or
            Language.Korean ?
            '　' :
            ' ';
    }
}
