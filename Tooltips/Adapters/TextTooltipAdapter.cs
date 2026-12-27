using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;

namespace TreeTools.Tooltips.Adapters;

internal sealed unsafe class TextTooltipAdapter
(
    IGameInteropProvider                               interopProvider,
    IPluginLog                                         pluginLog,
    TooltipHandlerRegistry<Action<TextTooltipContext>> registry,
    char                                               inlineSpace
) : IDisposable
{
    private delegate void ShowTooltipDelegate
    (
        AtkTooltipManager*                manager,
        AtkTooltipType                    type,
        ushort                            parentID,
        AtkResNode*                       targetNode,
        AtkTooltipManager.AtkTooltipArgs* tooltipArgs,
        nint                              unkDelegate,
        byte                              unk7,
        byte                              unk8
    );

    private Hook<ShowTooltipDelegate>? showTooltipHook;
    private bool                       disposed;

    public void Initialize()
    {
        var address = AtkTooltipManager.Addresses.ShowTooltip.Value;
        if (address == 0)
        {
            pluginLog.Warning("[TreeTools] AtkTooltipManager.ShowTooltip address is unavailable; text tooltip hooks disabled.");
            return;
        }

        showTooltipHook = interopProvider.HookFromAddress<ShowTooltipDelegate>(address, ShowTooltipDetour);
        registry.AvailabilityChanged += SyncHookState;
        SyncHookState(registry.HasHandlers);
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        registry.AvailabilityChanged -= SyncHookState;
        showTooltipHook?.Dispose();
        showTooltipHook = null;
    }

    private void SyncHookState(bool hasHandlers)
    {
        if (disposed || showTooltipHook is not { } hook)
            return;

        if (hasHandlers)
        {
            if (!hook.IsEnabled)
                hook.Enable();
        }
        else if (hook.IsEnabled)
        {
            hook.Disable();
        }
    }

    private void ShowTooltipDetour
    (
        AtkTooltipManager*                manager,
        AtkTooltipType                    type,
        ushort                            parentID,
        AtkResNode*                       targetNode,
        AtkTooltipManager.AtkTooltipArgs* tooltipArgs,
        nint                              unkDelegate,
        byte                              unk7,
        byte                              unk8
    )
    {
        var handlers = registry.Snapshot();
        if (handlers.IsEmpty ||
            type != AtkTooltipType.Text ||
            tooltipArgs == null ||
            !tooltipArgs->TextArgs.Text.HasValue)
        {
            showTooltipHook!.Original(manager, type, parentID, targetNode, tooltipArgs, unkDelegate, unk7, unk8);
            return;
        }

        var stage = AtkStage.Instance();
        var unitManager = stage == null ? null : stage->RaptureAtkUnitManager;
        var parentAddon = unitManager == null ? null : unitManager->GetAddonById(parentID);
        var parentAddonName = parentAddon != null ?
            parentAddon->NameString :
            string.Empty;

        var originalText = new ReadOnlySeString(tooltipArgs->TextArgs.Text.AsSpan());
        var context = new TextTooltipContext(
            parentID,
            parentAddonName,
            targetNode,
            tooltipArgs->TextArgs.AtkArrayType,
            originalText,
            inlineSpace);

        foreach (var handler in handlers)
            handler(context);

        if (!context.Text.IsModified)
        {
            showTooltipHook!.Original(manager, type, parentID, targetNode, tooltipArgs, unkDelegate, unk7, unk8);
            return;
        }

        var       modified = context.Text.BuildReadOnlySeString();
        using var utf8     = new Utf8String(modified.AsSpan());

        var copiedArgs = *tooltipArgs;
        copiedArgs.TextArgs.Text = utf8.StringPtr;

        showTooltipHook!.Original(manager, type, parentID, targetNode, &copiedArgs, unkDelegate, unk7, unk8);
    }
}
