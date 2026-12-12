using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Enums;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;

namespace TreeTools.Tooltips;

public sealed record ItemTooltipSnapshot
(
    uint       ItemID,
    uint       RawItemID,
    ItemKind   ItemKind,
    DetailKind DetailKind,
    uint       TypeOrID,
    uint       SlotIndex,
    int        BuyQuantity,
    bool       CanBeHQ
);

public sealed class ItemTooltipContext
{
    private readonly ReadOnlySeString[]                               originalTexts;
    private readonly char                                             inlineSpace;
    private readonly Dictionary<TooltipItemField, TooltipFieldEditor> editors = [];

    internal ItemTooltipContext
    (
        ItemTooltipSnapshot   snapshot,
        TooltipItemGroupFlags originalFlags,
        ReadOnlySeString[]    originalTexts,
        char                  inlineSpace
    )
    {
        Snapshot           = snapshot;
        OriginalFlags      = originalFlags;
        this.originalTexts = originalTexts;
        this.inlineSpace   = inlineSpace;
    }

    public ItemTooltipSnapshot Snapshot { get; }

    public uint ItemID => Snapshot.ItemID;

    public uint RawItemID => Snapshot.RawItemID;

    public ItemKind ItemKind => Snapshot.ItemKind;

    public DetailKind DetailKind => Snapshot.DetailKind;

    public uint TypeOrID => Snapshot.TypeOrID;

    public uint SlotIndex => Snapshot.SlotIndex;

    public int BuyQuantity => Snapshot.BuyQuantity;

    public bool CanBeHQ => Snapshot.CanBeHQ;

    public TooltipItemGroupFlags OriginalFlags { get; }

    public TooltipItemGroupFlags CurrentFlags => (OriginalFlags | SetGroupFlags) & ~ClearGroupFlags;

    internal TooltipItemGroupFlags SetGroupFlags { get; private set; }

    internal TooltipItemGroupFlags ClearGroupFlags { get; private set; }

    internal ItemTooltipLayoutOptions LayoutOptions { get; } = new();

    internal IReadOnlyDictionary<TooltipItemField, TooltipFieldEditor> Editors => editors;

    public ReadOnlySeString GetOriginalText(TooltipItemField target)
    {
        var index = (int)target;
        return (uint)index < (uint)originalTexts.Length ?
            originalTexts[index] :
            new();
    }

    public TooltipFieldEditor Field(TooltipItemField target)
    {
        if (editors.TryGetValue(target, out var editor))
            return editor;

        editor          = new(GetOriginalText(target), inlineSpace);
        editors[target] = editor;
        return editor;
    }

    public bool HasFlag(TooltipItemGroupFlags flag) =>
        (CurrentFlags & flag) == flag;

    public void SetFlag
    (
        TooltipItemGroupFlags flags,
        bool                  enabled = true
    )
    {
        if (enabled)
        {
            SetGroupFlags   |= flags;
            ClearGroupFlags &= ~flags;
        }
        else
        {
            ClearGroupFlags |= flags;
            SetGroupFlags   &= ~flags;
        }
    }

    public void ClearFlag(TooltipItemGroupFlags flags) =>
        SetFlag(flags, false);

    public void DisableEllipsis(TooltipItemField target) =>
        LayoutOptions.DisabledEllipsisFields.Add(target);

    public void EnableMultiLineWrap
    (
        TooltipItemField target,
        ushort?          maxWidth = null
    ) =>
        LayoutOptions.MultiLineWrapFields[target] = maxWidth;
}

public sealed record ActionTooltipSnapshot
(
    DetailKind ActionKind,
    uint       ActionID,
    uint       OriginalID,
    uint       AdjustedID,
    bool       IsLovmActionDetail
);

public sealed class ActionTooltipContext
{
    private readonly ReadOnlySeString[]                                 originalTexts;
    private readonly char                                               inlineSpace;
    private readonly Dictionary<TooltipActionField, TooltipFieldEditor> editors = [];

    internal ActionTooltipContext
    (
        ActionTooltipSnapshot snapshot,
        ReadOnlySeString[]    originalTexts,
        char                  inlineSpace
    )
    {
        Snapshot           = snapshot;
        this.originalTexts = originalTexts;
        this.inlineSpace   = inlineSpace;
    }

    public ActionTooltipSnapshot Snapshot { get; }

    public DetailKind ActionKind => Snapshot.ActionKind;

    public uint ActionID => Snapshot.ActionID;

    public uint OriginalID => Snapshot.OriginalID;

    public uint AdjustedID => Snapshot.AdjustedID;

    public bool IsLovmActionDetail => Snapshot.IsLovmActionDetail;

    internal IReadOnlyDictionary<TooltipActionField, TooltipFieldEditor> Editors => editors;

    public ReadOnlySeString GetOriginalText(TooltipActionField target)
    {
        var index = (int)target;
        return (uint)index < (uint)originalTexts.Length ?
            originalTexts[index] :
            new();
    }

    public TooltipFieldEditor Field(TooltipActionField target)
    {
        if (editors.TryGetValue(target, out var editor))
            return editor;

        editor          = new(GetOriginalText(target), inlineSpace);
        editors[target] = editor;
        return editor;
    }
}

public sealed class StatusTooltipContext
{
    internal StatusTooltipContext
    (
        uint             statusID,
        uint             param,
        ReadOnlySeString originalText,
        char             inlineSpace
    )
    {
        StatusID = statusID;
        Param    = param;
        Text     = new(originalText, inlineSpace);
    }

    public uint StatusID { get; }

    public uint Param { get; }

    public TooltipFieldEditor Text { get; }
}

public sealed unsafe class TextTooltipContext
{
    internal TextTooltipContext
    (
        ushort           parentAddonID,
        string           parentAddonName,
        AtkResNode*      targetNode,
        uint             atkArrayType,
        ReadOnlySeString originalText,
        char             inlineSpace
    )
    {
        ParentAddonID   = parentAddonID;
        ParentAddonName = parentAddonName;
        TargetNode      = targetNode;
        AtkArrayType    = atkArrayType;
        Text            = new(originalText, inlineSpace);
    }

    public ushort ParentAddonID { get; }

    public string ParentAddonName { get; }

    public AtkResNode* TargetNode { get; }

    public uint AtkArrayType { get; }

    public TooltipFieldEditor Text { get; }
}

internal sealed class ItemTooltipLayoutOptions
{
    public HashSet<TooltipItemField> DisabledEllipsisFields { get; } = [];

    public Dictionary<TooltipItemField, ushort?> MultiLineWrapFields { get; } = [];

    public bool HasAny =>
        DisabledEllipsisFields.Count > 0 || MultiLineWrapFields.Count > 0;

    public void Clear()
    {
        DisabledEllipsisFields.Clear();
        MultiLineWrapFields.Clear();
    }

    public void CopyFrom(ItemTooltipLayoutOptions source)
    {
        Clear();

        foreach (var field in source.DisabledEllipsisFields)
            DisabledEllipsisFields.Add(field);

        foreach (var (field, maxWidth) in source.MultiLineWrapFields)
            MultiLineWrapFields[field] = maxWidth;
    }
}
