using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Text.ReadOnly;
using TreeTools.Lifecycle;
using ExpandedAgentActionDetail = FFXIVClientStructs.Expansion.FFXIV.Client.UI.Agent.AgentActionDetail;

namespace TreeTools.Tooltips.Adapters;

internal sealed unsafe class ActionTooltipAdapter
(
    IAddonLifecycle                                      addonLifecycle,
    IFramework                                           framework,
    TooltipHandlerRegistry<Action<ActionTooltipContext>> actionRegistry,
    char                                                 inlineSpace
) : IDisposable
{
    private readonly AddonEventRegistry addonEvents = new(addonLifecycle);
    private TooltipFrameMaskGuard       frameGuard;
    private bool                        disposed;

    public void Initialize()
    {
        addonEvents.Register(AddonEvent.PreRequestedUpdate, ACTION_DETAIL_ADDON_NAME, OnPreRequestedUpdate);
        addonEvents.Register(AddonEvent.PreHide,            ACTION_DETAIL_ADDON_NAME, OnPreHide);
    }

    public void TriggerUpdate() =>
        framework.RunOnFrameworkThread(static () =>
        {
            var stage = AtkStage.Instance();
            var unitManager = stage == null ? null : stage->RaptureAtkUnitManager;
            var addon = unitManager == null ? null : unitManager->GetAddonByName(ACTION_DETAIL_ADDON_NAME);
            if (addon == null || !addon->IsVisible || !addon->IsFullyLoaded())
                return;

            var agent = (ExpandedAgentActionDetail*)AgentActionDetail.Instance();
            if (agent != null)
                agent->IsDirty = true;
        });

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        addonEvents.Dispose();
        frameGuard.Reset();
    }

    private void OnPreRequestedUpdate
    (
        AddonEvent type,
        AddonArgs  args
    )
    {
        var stage = AtkStage.Instance();
        if (stage == null)
            return;

        var numberArrayData = stage->GetNumberArrayData(NumberArrayType.ActionDetail);
        var stringArrayData = stage->GetStringArrayData(StringArrayType.ActionDetail);
        if (numberArrayData == null ||
            numberArrayData->IntArray == null ||
            numberArrayData->Size <= UPDATE_MASK_INDEX ||
            stringArrayData == null ||
            stringArrayData->StringArray == null)
            return;

        if (!frameGuard.TryAcquire(
                numberArrayData->IntArray[UPDATE_MASK_INDEX],
                UPDATE_MASK_FULL,
                UPDATE_MASK_FULL,
                out _,
                out _))
            return;

        var handlers = actionRegistry.Snapshot();
        if (handlers.IsEmpty)
            return;

        var agent = AgentActionDetail.Instance();
        if (agent == null)
            return;

        var snapshot = new ActionTooltipSnapshot(
            agent->ActionKind,
            agent->ActionId,
            agent->OriginalId,
            agent->AdjustedId,
            agent->IsLovmActionDetail);

        var textArray     = stringArrayData->StringArray;
        var slotCount     = Math.Min(stringArrayData->Size, STRING_ARRAY_LENGTH);
        var originalTexts = new ReadOnlySeString[STRING_ARRAY_LENGTH];

        for (var i = 0; i < slotCount; i++)
        {
            originalTexts[i] = textArray[i].HasValue ?
                new(new CStringPointer(textArray[i].Value).AsSpan()) :
                new();
        }

        var context = new ActionTooltipContext(snapshot, originalTexts, inlineSpace);
        foreach (var handler in handlers)
            handler(context);

        foreach (var (field, editor) in context.Editors)
        {
            if (!editor.IsModified)
                continue;

            var index = (int)field;
            if ((uint)index >= (uint)slotCount)
                continue;

            using var rented = new RentedSeStringBuilder();
            editor.Build(rented.Builder);
            stringArrayData->SetValue(index, rented.Builder.GetViewAsSpan(), suppressUpdates: true);
        }
    }

    private void OnPreHide
    (
        AddonEvent type,
        AddonArgs  args
    ) =>
        frameGuard.Reset();

    #region 常量

    private const string ACTION_DETAIL_ADDON_NAME = "ActionDetail";
    private const int    STRING_ARRAY_LENGTH      = 16;
    private const int    UPDATE_MASK_INDEX        = 7;
    private const int    UPDATE_MASK_FULL         = 1 << 0;

    #endregion
}
