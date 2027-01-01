using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Text.ReadOnly;
using TreeTools.Lifecycle;

namespace TreeTools.Tooltips.Adapters;

internal sealed unsafe class ItemTooltipAdapter
(
    IAddonLifecycle                                    addonLifecycle,
    IFramework                                         framework,
    TooltipHandlerRegistry<Action<ItemTooltipContext>> itemRegistry,
    char                                               inlineSpace
) : IDisposable
{
    private readonly AddonEventRegistry       addonEvents          = new(addonLifecycle);
    private readonly ItemTooltipLayoutOptions pendingLayoutOptions = new();
    private TooltipFrameMaskGuard             frameGuard;
    private uint                              pendingLayoutFrame;
    private bool                              hasPendingLayoutFrame;
    private ItemTooltipSnapshot?              lastSnapshot;
    private TooltipItemGroupFlags             lastOriginalFlags;
    private ReadOnlySeString[]?               lastOriginalTexts;
    private bool                              disposed;

    public void Initialize()
    {
        addonEvents.Register(AddonEvent.PreRequestedUpdate,  ITEM_DETAIL_ADDON_NAME, OnPreRequestedUpdate);
        addonEvents.Register(AddonEvent.PostRequestedUpdate, ITEM_DETAIL_ADDON_NAME, OnPostRequestedUpdate);
        addonEvents.Register(AddonEvent.PreHide,             ITEM_DETAIL_ADDON_NAME, OnPreHide);
    }

    public void TriggerUpdate() =>
        framework.RunOnFrameworkThread(static () =>
        {
            var stage = AtkStage.Instance();
            var unitManager = stage == null ? null : stage->RaptureAtkUnitManager;
            var addon = unitManager == null ? null : unitManager->GetAddonByName(ITEM_DETAIL_ADDON_NAME);
            if (addon == null || !addon->IsVisible || !addon->IsFullyLoaded())
                return;

            var agent = AgentItemDetail.Instance();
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
        pendingLayoutOptions.Clear();
        hasPendingLayoutFrame = false;
        lastSnapshot          = null;
        lastOriginalTexts     = null;
        lastOriginalFlags     = TooltipItemGroupFlags.None;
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

        var stringArrayData = stage->GetStringArrayData(StringArrayType.ItemDetail);
        var numberArrayData = stage->GetNumberArrayData(NumberArrayType.ItemDetail);
        if (stringArrayData == null ||
            stringArrayData->StringArray == null ||
            numberArrayData == null ||
            numberArrayData->IntArray == null ||
            numberArrayData->Size <= GROUP_FLAGS_INDEX)
            return;

        var updateMask = numberArrayData->IntArray[UPDATE_MASK_INDEX];
        if (!frameGuard.TryAcquire(
                updateMask,
                RELEVANT_UPDATE_MASK,
                UPDATE_MASK_FULL,
                out var currentFrame,
                out var hasCurrentFrame))
            return;

        if ((updateMask & UPDATE_MASK_FULL) != 0)
        {
            HandleFullUpdate(numberArrayData, stringArrayData, currentFrame, hasCurrentFrame);
            return;
        }

        if ((updateMask & UPDATE_MASK_QUANTITY) != 0)
            HandleQuantityUpdate(stringArrayData);
    }

    private void HandleFullUpdate
    (
        NumberArrayData* numberArrayData,
        StringArrayData* stringArrayData,
        uint             currentFrame,
        bool             hasCurrentFrame
    )
    {
        var agent = AgentItemDetail.Instance();
        if (agent == null)
            return;

        var snapshot = CreateSnapshot(agent);
        pendingLayoutOptions.Clear();
        hasPendingLayoutFrame = false;

        var handlers = itemRegistry.Snapshot();
        if (handlers.IsEmpty)
        {
            lastSnapshot      = snapshot;
            lastOriginalTexts = null;
            return;
        }

        var originalFlags = (TooltipItemGroupFlags)numberArrayData->IntArray[GROUP_FLAGS_INDEX];
        var textArray     = stringArrayData->StringArray;
        var slotCount     = Math.Min(stringArrayData->Size, STRING_ARRAY_LENGTH);
        var originalTexts = new ReadOnlySeString[STRING_ARRAY_LENGTH];

        for (var i = 0; i < slotCount; i++)
        {
            if (!IsItemTooltipTextSet(originalFlags, (TooltipItemField)i) || !textArray[i].HasValue)
            {
                originalTexts[i] = new();
                continue;
            }

            originalTexts[i] = new(new CStringPointer(textArray[i].Value).AsSpan());
        }

        lastSnapshot      = snapshot;
        lastOriginalFlags = originalFlags;
        lastOriginalTexts = originalTexts;

        var context = new ItemTooltipContext(snapshot, originalFlags, originalTexts, inlineSpace);
        foreach (var handler in handlers)
            handler(context);

        ApplyFullModifications(context, numberArrayData, stringArrayData, originalFlags, originalTexts, slotCount);

        if (context.LayoutOptions.HasAny)
        {
            pendingLayoutOptions.CopyFrom(context.LayoutOptions);
            pendingLayoutFrame    = currentFrame;
            hasPendingLayoutFrame = hasCurrentFrame;
        }
    }

    private void HandleQuantityUpdate(StringArrayData* stringArrayData)
    {
        const int QUANTITY_INDEX = (int)TooltipItemField.OwnedCount;
        if (lastSnapshot == null || lastOriginalTexts == null || stringArrayData->Size <= QUANTITY_INDEX)
            return;

        var handlers = itemRegistry.Snapshot();
        if (handlers.IsEmpty)
            return;

        var textArray = stringArrayData->StringArray;
        lastOriginalTexts[QUANTITY_INDEX] = textArray[QUANTITY_INDEX].HasValue ?
            new(new CStringPointer(textArray[QUANTITY_INDEX].Value).AsSpan()) :
            new();

        var context = new ItemTooltipContext(lastSnapshot, lastOriginalFlags, lastOriginalTexts, inlineSpace);
        foreach (var handler in handlers)
            handler(context);

        if (!context.Editors.TryGetValue(TooltipItemField.OwnedCount, out var editor) || !editor.IsModified)
            return;

        using var rented = new RentedSeStringBuilder();
        editor.Build(rented.Builder);
        stringArrayData->SetValue(QUANTITY_INDEX, rented.Builder.GetViewAsSpan(), suppressUpdates: true);
    }

    private static void ApplyFullModifications
    (
        ItemTooltipContext    context,
        NumberArrayData*      numberArrayData,
        StringArrayData*      stringArrayData,
        TooltipItemGroupFlags originalFlags,
        ReadOnlySeString[]    originalTexts,
        int                   slotCount
    )
    {
        var nonEmptyFlags = TooltipItemGroupFlags.None;
        var emptiedFlags  = TooltipItemGroupFlags.None;

        foreach (var (field, editor) in context.Editors)
        {
            if (!editor.IsModified)
                continue;

            var index = (int)field;
            if ((uint)index >= (uint)slotCount)
                continue;

            using var rented = new RentedSeStringBuilder();
            editor.Build(rented.Builder);
            var span = rented.Builder.GetViewAsSpan();

            stringArrayData->SetValue(index, span, suppressUpdates: true);

            var groupFlag = ResolveItemTooltipGroupFlag(field);
            if (groupFlag == TooltipItemGroupFlags.None)
                continue;

            if (span.Length > 0)
                nonEmptyFlags |= groupFlag;
            else if (!originalTexts[index].IsEmpty)
                emptiedFlags |= groupFlag;
        }

        var finalFlags = originalFlags | nonEmptyFlags;
        finalFlags &= ~(emptiedFlags & ~nonEmptyFlags);

        if ((nonEmptyFlags & LAYOUT_DEPENDENT_GROUPS) != 0 &&
            (finalFlags & LAYOUT_BRANCH_FLAGS) == 0)
            finalFlags |= TooltipItemGroupFlags.StandardItemLayout;

        finalFlags |= context.SetGroupFlags;
        finalFlags &= ~context.ClearGroupFlags;

        numberArrayData->IntArray[GROUP_FLAGS_INDEX] = (int)finalFlags;
    }

    private void OnPostRequestedUpdate
    (
        AddonEvent type,
        AddonArgs  args
    )
    {
        if (!pendingLayoutOptions.HasAny)
            return;

        var agentModule = AgentModule.Instance();
        if (hasPendingLayoutFrame && agentModule != null && agentModule->FrameCounter != pendingLayoutFrame)
        {
            pendingLayoutOptions.Clear();
            hasPendingLayoutFrame = false;
            return;
        }

        var addon = (AddonItemDetail*)args.Addon.Address;
        var unit  = (AtkUnitBase*)addon;
        if (unit == null || !unit->IsVisible || !unit->IsFullyLoaded())
            return;

        foreach (var field in pendingLayoutOptions.DisabledEllipsisFields)
        {
            var textNode = ResolveTextNode(addon, field);
            if (textNode == null)
                continue;

            textNode->TextFlags &= ~TextFlags.Ellipsis;
        }

        var needsRelayout = false;
        foreach (var (field, maxWidth) in pendingLayoutOptions.MultiLineWrapFields)
        {
            if (ApplyMultiLineWrap(addon, field, maxWidth ?? DEFAULT_TOOLTIP_TEXT_WIDTH))
                needsRelayout = true;
        }

        if (!hasPendingLayoutFrame || agentModule == null)
        {
            pendingLayoutOptions.Clear();
            hasPendingLayoutFrame = false;
        }

        if (!needsRelayout)
            return;

        var stage = AtkStage.Instance();
        if (stage == null)
            return;

        addon->UpdateGroupPositions(
            stage->GetNumberArrayData(NumberArrayType.ItemDetail),
            stage->GetStringArrayData(StringArrayType.ItemDetail));
    }

    private void OnPreHide
    (
        AddonEvent type,
        AddonArgs  args
    )
    {
        frameGuard.Reset();
        pendingLayoutOptions.Clear();
        hasPendingLayoutFrame = false;
        lastSnapshot          = null;
        lastOriginalTexts     = null;
    }

    private static bool ApplyMultiLineWrap
    (
        AddonItemDetail* addon,
        TooltipItemField field,
        ushort           maxWidth
    )
    {
        switch (field)
        {
            case TooltipItemField.GearAbilityInfo:
            {
                if (addon->CraftingAndRepairsGroup == null || !addon->CraftingAndRepairsGroup->IsVisible() || addon->MaterializeText == null)
                    return false;

                var node           = addon->MaterializeText;
                var previousHeight = node->Height;

                ConfigureWrapNode(node, maxWidth);

                ushort width;
                ushort height;
                node->GetTextDrawSize(&width, &height);

                node->SetHeight(height);
                addon->CraftingAndRepairsGroup->SetHeight((ushort)(node->Y + node->Height));
                return height != previousHeight;
            }

            case TooltipItemField.Description:
            {
                if (addon->DescriptionGroup == null || !addon->DescriptionGroup->IsVisible() || addon->DescriptionText == null)
                    return false;

                var node           = addon->DescriptionText;
                var previousHeight = node->Height;

                ConfigureWrapNode(node, maxWidth);

                ushort width;
                ushort height;
                node->GetTextDrawSize(&width, &height);

                node->SetHeight(height);
                addon->DescriptionGroup->SetHeight((ushort)(node->Y + node->Height));
                return height != previousHeight;
            }

            default:
                return false;
        }
    }

    private static void ConfigureWrapNode
    (
        AtkTextNode* node,
        ushort       maxWidth
    )
    {
        node->Width       = maxWidth;
        node->TextFlags  |= TextFlags.MultiLine | TextFlags.WordWrap;
        node->LineSpacing = Math.Max(node->FontSize, MIN_LINE_SPACING);
        var currentText = node->NodeText.AsSpan();
        if (currentText.IsEmpty)
        {
            return;
        }

        // ApplyTextFlow 会先清空 NodeText 再读取 OriginalTextPointer；必须使用独立 null 结尾缓冲，避免自别名清空正文。
        var flowBuffer = new byte[currentText.Length + 1];
        currentText.CopyTo(flowBuffer);
        fixed (byte* flowPointer = flowBuffer)
        {
            node->OriginalTextPointer = flowPointer;
            node->ApplyTextFlow();
            node->OriginalTextPointer = node->NodeText.StringPtr;
        }
    }

    private static AtkTextNode* ResolveTextNode
    (
        AddonItemDetail* addon,
        TooltipItemField field
    ) =>
        field switch
        {
            TooltipItemField.Name            => addon->ItemNameText,
            TooltipItemField.UICategory      => addon->CategoryText,
            TooltipItemField.Cooldown        => addon->CooldownText,
            TooltipItemField.Description     => addon->DescriptionText,
            TooltipItemField.OwnedCount      => addon->QuantityText,
            TooltipItemField.EffectTitle     => addon->EffectsTitle,
            TooltipItemField.Effect          => addon->EffectsDescription,
            TooltipItemField.SellInfo        => addon->MarketableText,
            TooltipItemField.CrafterName     => addon->CrafterNameText,
            TooltipItemField.ItemLevel       => addon->ItemLevelText,
            TooltipItemField.GearAbilityInfo => addon->MaterializeText,
            TooltipItemField.ShopInfo        => addon->ShopSellingPriceText,
            _                                => null
        };

    private static ItemTooltipSnapshot CreateSnapshot(AgentItemDetail* agent)
    {
        var rawItemID = agent->ItemId;
        var (itemID, itemKind) = ResolveItemInfo(rawItemID);

        return new(
            itemID,
            rawItemID,
            itemKind,
            agent->DetailKind,
            agent->TypeOrId,
            agent->Index,
            agent->BuyQuantity,
            agent->ItemCanBeHq);
    }

    private static (uint ID, ItemKind Kind) ResolveItemInfo(uint rawItemID) =>
        rawItemID switch
        {
            > 200_0000 => (rawItemID, ItemKind.EventItem),
            > 100_0000 => (rawItemID % 100_0000, ItemKind.Hq),
            > 50_0000  => (rawItemID % 50_0000, ItemKind.Collectible),
            _          => (rawItemID, ItemKind.Normal)
        };

    private static bool IsItemTooltipTextSet
    (
        TooltipItemGroupFlags flags,
        TooltipItemField      target
    )
    {
        var isStandardLayout = (flags & TooltipItemGroupFlags.StandardItemLayout) != 0;

        return target switch
        {
            TooltipItemField.Name
                or TooltipItemField.GlamourName
                or TooltipItemField.UICategory
                or TooltipItemField.Cooldown
                or TooltipItemField.OwnedCount
                or TooltipItemField.ControlHelp => true,

            TooltipItemField.MainParam0Name
                or TooltipItemField.MainParam1Name
                or TooltipItemField.MainParam2Name
                or TooltipItemField.MainParam0Value
                or TooltipItemField.MainParam1Value
                or TooltipItemField.MainParam2Value
                or TooltipItemField.MainParam0OffsetValue
                or TooltipItemField.MainParam1OffsetValue
                or TooltipItemField.MainParam2OffsetValue => isStandardLayout,

            TooltipItemField.CrafterName => (flags & TooltipItemGroupFlags.CrafterName) != 0,
            TooltipItemField.Description => (flags & TooltipItemGroupFlags.Description) != 0,
            TooltipItemField.SellInfo    => (flags & TooltipItemGroupFlags.Marketable) != 0,
            TooltipItemField.ShopInfo    => (flags & TooltipItemGroupFlags.ShopSellingPrice) != 0,

            TooltipItemField.ClassJobCategory
                or TooltipItemField.ClassJobLevel
                or TooltipItemField.ItemLevel => (flags & TooltipItemGroupFlags.EquipRestriction) != 0,

            TooltipItemField.EffectTitle
                or TooltipItemField.Effect => (flags & TooltipItemGroupFlags.Effects) != 0,

            TooltipItemField.AttachMateriaTitle
                or TooltipItemField.AttachableGearCategory
                or TooltipItemField.AttachableGearContent => (flags & TooltipItemGroupFlags.Fledgling) != 0,

            TooltipItemField.SpecialTitle
                or TooltipItemField.SpecialParam0
                or TooltipItemField.SpecialParam1
                or TooltipItemField.SpecialParam2
                or TooltipItemField.SpecialParam3
                or TooltipItemField.SpecialParam4 => (flags & TooltipItemGroupFlags.Bonuses) != 0,

            TooltipItemField.MateriaTitle
                or TooltipItemField.AttachedMateria0
                or TooltipItemField.AttachedMateria1
                or TooltipItemField.AttachedMateria2
                or TooltipItemField.AttachedMateria3
                or TooltipItemField.AttachedMateria4
                or TooltipItemField.AttachedMateria0Param
                or TooltipItemField.AttachedMateria1Param
                or TooltipItemField.AttachedMateria2Param
                or TooltipItemField.AttachedMateria3Param
                or TooltipItemField.AttachedMateria4Param => (flags & TooltipItemGroupFlags.Materia) != 0,

            TooltipItemField.DurabilityValue
                or TooltipItemField.SpiritbondCategory
                or TooltipItemField.SpiritbondValue
                or TooltipItemField.RepairInfo
                or TooltipItemField.RepairMaterial
                or TooltipItemField.QuickRepairCost
                or TooltipItemField.AttachMateriaInfo
                or TooltipItemField.GearAbilityInfo => (flags & (TooltipItemGroupFlags.CraftingAndRepairs | TooltipItemGroupFlags.GearBody)) != 0,

            _ => false
        };
    }

    private static TooltipItemGroupFlags ResolveItemTooltipGroupFlag(TooltipItemField target) =>
        target switch
        {
            TooltipItemField.CrafterName => TooltipItemGroupFlags.CrafterName,
            TooltipItemField.Description => TooltipItemGroupFlags.Description,
            TooltipItemField.SellInfo    => TooltipItemGroupFlags.Marketable,
            TooltipItemField.ShopInfo    => TooltipItemGroupFlags.ShopSellingPrice,

            TooltipItemField.ClassJobCategory
                or TooltipItemField.ClassJobLevel
                or TooltipItemField.ItemLevel => TooltipItemGroupFlags.EquipRestriction,

            TooltipItemField.EffectTitle
                or TooltipItemField.Effect => TooltipItemGroupFlags.Effects,

            TooltipItemField.AttachMateriaTitle
                or TooltipItemField.AttachableGearCategory
                or TooltipItemField.AttachableGearContent => TooltipItemGroupFlags.Fledgling,

            TooltipItemField.SpecialTitle
                or TooltipItemField.SpecialParam0
                or TooltipItemField.SpecialParam1
                or TooltipItemField.SpecialParam2
                or TooltipItemField.SpecialParam3
                or TooltipItemField.SpecialParam4 => TooltipItemGroupFlags.Bonuses,

            TooltipItemField.MateriaTitle
                or TooltipItemField.AttachedMateria0
                or TooltipItemField.AttachedMateria1
                or TooltipItemField.AttachedMateria2
                or TooltipItemField.AttachedMateria3
                or TooltipItemField.AttachedMateria4
                or TooltipItemField.AttachedMateria0Param
                or TooltipItemField.AttachedMateria1Param
                or TooltipItemField.AttachedMateria2Param
                or TooltipItemField.AttachedMateria3Param
                or TooltipItemField.AttachedMateria4Param => TooltipItemGroupFlags.Materia,

            TooltipItemField.DurabilityValue
                or TooltipItemField.SpiritbondCategory
                or TooltipItemField.SpiritbondValue
                or TooltipItemField.RepairInfo
                or TooltipItemField.RepairMaterial
                or TooltipItemField.QuickRepairCost
                or TooltipItemField.AttachMateriaInfo
                or TooltipItemField.GearAbilityInfo => TooltipItemGroupFlags.CraftingAndRepairs,

            _ => TooltipItemGroupFlags.None
        };

    #region 常量

    private const string ITEM_DETAIL_ADDON_NAME     = "ItemDetail";
    private const int    STRING_ARRAY_LENGTH        = 65;
    private const int    UPDATE_MASK_INDEX          = 3;
    private const int    GROUP_FLAGS_INDEX          = 5;
    private const int    UPDATE_MASK_FULL           = 1 << 0;
    private const int    UPDATE_MASK_QUANTITY       = 1 << 1;
    private const int    RELEVANT_UPDATE_MASK       = UPDATE_MASK_FULL | UPDATE_MASK_QUANTITY;
    private const ushort DEFAULT_TOOLTIP_TEXT_WIDTH = 350;
    private const byte   MIN_LINE_SPACING           = 14;

    private const TooltipItemGroupFlags LAYOUT_BRANCH_FLAGS =
        TooltipItemGroupFlags.StandardItemLayout | TooltipItemGroupFlags.GearBody;

    private const TooltipItemGroupFlags LAYOUT_DEPENDENT_GROUPS =
        TooltipItemGroupFlags.Description        |
        TooltipItemGroupFlags.Bonuses            |
        TooltipItemGroupFlags.Effects            |
        TooltipItemGroupFlags.Materia            |
        TooltipItemGroupFlags.Fledgling          |
        TooltipItemGroupFlags.CraftingAndRepairs |
        TooltipItemGroupFlags.EquipRestriction;

    #endregion
}
