namespace TreeTools.Tooltips;

public static class TooltipPriority
{
    public const int EARLY  = -100;
    public const int NORMAL = 0;
    public const int LATE   = 100;
}

public enum TooltipSeparator
{
    None,
    InlineSpace,
    NewLine,
    Paragraph
}

public enum TooltipActionField : byte
{
    Name             = 0,
    Category         = 1,
    Cooldown         = 2,
    Distance         = 3,
    DistanceValue    = 4,
    Range            = 5,
    RangeValue       = 6,
    MPCost           = 7,
    MPCostValue      = 8,
    RecastTime       = 9,
    RecastTimeValue  = 10,
    CastTime         = 11,
    CastTimeValue    = 12,
    Description      = 13,
    Level            = 14,
    ClassJobCategory = 15
}

public enum TooltipItemField : byte
{
    Name                   = 0,
    GlamourName            = 1,
    UICategory             = 2,
    Cooldown               = 3,
    MainParam0Name         = 4,
    MainParam1Name         = 5,
    MainParam2Name         = 6,
    MainParam0Value        = 7,
    MainParam1Value        = 8,
    MainParam2Value        = 9,
    MainParam0OffsetValue  = 10,
    MainParam1OffsetValue  = 11,
    MainParam2OffsetValue  = 12,
    Description            = 13,
    OwnedCount             = 14,
    EffectTitle            = 15,
    Effect                 = 16,
    AttachMateriaTitle     = 17,
    AttachableGearCategory = 18,
    AttachableGearContent  = 19,
    ClassJobCategory       = 22,
    ClassJobLevel          = 23,
    SellInfo               = 25,
    CrafterName            = 26,
    ItemLevel              = 27,
    DurabilityValue        = 28,
    SpiritbondCategory     = 29,
    SpiritbondValue        = 30,
    RepairInfo             = 31,
    RepairMaterial         = 32,
    QuickRepairCost        = 33,
    AttachMateriaInfo      = 34,
    GearAbilityInfo        = 35,
    SpecialTitle           = 36,
    SpecialParam0          = 37,
    SpecialParam1          = 38,
    SpecialParam2          = 39,
    SpecialParam3          = 40,
    SpecialParam4          = 41,
    MateriaTitle           = 52,
    AttachedMateria0       = 53,
    AttachedMateria1       = 54,
    AttachedMateria2       = 55,
    AttachedMateria3       = 56,
    AttachedMateria4       = 57,
    AttachedMateria0Param  = 58,
    AttachedMateria1Param  = 59,
    AttachedMateria2Param  = 60,
    AttachedMateria3Param  = 61,
    AttachedMateria4Param  = 62,
    ShopInfo               = 63,
    ControlHelp            = 64
}

[Flags]
public enum TooltipItemGroupFlags
{
    None               = 0,
    CrafterName        = 1 << 0,
    Description        = 1 << 1,
    Marketable         = 1 << 2,
    GearBody           = 1 << 3,
    Bonuses            = 1 << 4,
    Materia            = 1 << 5,
    CraftingAndRepairs = 1 << 6,
    StandardItemLayout = 1 << 7,
    Effects            = 1 << 8,
    Fledgling          = 1 << 9,
    EquipRestriction   = 1 << 15,
    ShopSellingPrice   = 1 << 19,
    Collected          = 1 << 21
}
