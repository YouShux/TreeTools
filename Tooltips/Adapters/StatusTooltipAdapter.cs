using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using InteropGenerator.Runtime;
using Lumina.Text.ReadOnly;
using ExpandedAgentHUD = FFXIVClientStructs.Expansion.FFXIV.Client.UI.Agent.AgentHUD;

namespace TreeTools.Tooltips.Adapters;

internal sealed unsafe class StatusTooltipAdapter
(
    IGameInteropProvider                                 interopProvider,
    IPluginLog                                           pluginLog,
    TooltipHandlerRegistry<Action<StatusTooltipContext>> registry,
    char                                                 inlineSpace
) : IDisposable
{
    private Hook<ExpandedAgentHUD.Delegates.GetStatusTooltipText>? getStatusTooltipTextHook;
    private bool                                                   disposed;

    public void Initialize()
    {
        var address = ExpandedAgentHUD.Addresses.GetStatusTooltipText.Value;
        if (address == 0)
        {
            pluginLog.Warning("[TreeTools] AgentHUD.GetStatusTooltipText address is unavailable; status tooltip hooks disabled.");
            return;
        }

        getStatusTooltipTextHook = interopProvider.HookFromAddress<ExpandedAgentHUD.Delegates.GetStatusTooltipText>(
            address,
            GetStatusTooltipTextDetour);
        getStatusTooltipTextHook.Enable();
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        getStatusTooltipTextHook?.Dispose();
        getStatusTooltipTextHook = null;
    }

    private CStringPointer GetStatusTooltipTextDetour
    (
        ExpandedAgentHUD* agent,
        Utf8String*       output,
        uint              statusID,
        uint              param
    )
    {
        var originalPointer = getStatusTooltipTextHook!.Original(agent, output, statusID, param);

        var handlers = registry.Snapshot();
        if (handlers.IsEmpty || statusID == 0 || statusID == uint.MaxValue || !originalPointer.HasValue || output == null)
            return originalPointer;

        var originalText = new ReadOnlySeString(originalPointer.AsSpan());
        if (originalText.IsEmpty)
            return originalPointer;

        var context = new StatusTooltipContext(statusID, param, originalText, inlineSpace);
        foreach (var handler in handlers)
            handler(context);

        if (!context.Text.IsModified)
            return originalPointer;

        var       modified = context.Text.BuildReadOnlySeString();
        using var utf8     = new Utf8String(modified.AsSpan());
        output->Copy(&utf8);
        return output->StringPtr;
    }
}
