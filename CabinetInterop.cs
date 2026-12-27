using FFXIVClientStructs.FFXIV.Client.Game.UI;
using OmenTools.Info.Game.Enums;
using OmenTools.OmenService;
using ExpandedCabinet = FFXIVClientStructs.Expansion.FFXIV.Client.Game.UI.Cabinet;
using NativeCabinet = FFXIVClientStructs.FFXIV.Client.Game.UI.Cabinet;

namespace TreeTools;

/// <summary>封装基础（0..1047）与扩展（1048..5047）两段收藏柜的状态判定与数据请求。</summary>
public static unsafe class CabinetInterop
{
    public const uint BaseCabinetRowCount = 1048;

    private const NativeCabinet.CabinetState ADDITIONAL_ITEMS_UNAVAILABLE_STATE = (NativeCabinet.CabinetState)3;

    public static ExpandedCabinet* GetCabinet()
    {
        var uiState = UIState.Instance();
        return uiState is null ? null : (ExpandedCabinet*)&uiState->Cabinet;
    }

    public static bool IsBaseLoaded(ExpandedCabinet* cabinet) =>
        cabinet is not null && cabinet->State == NativeCabinet.CabinetState.Loaded;

    public static bool IsAdditionalLoaded(ExpandedCabinet* cabinet) =>
        cabinet is not null && cabinet->AdditionalItemsState == NativeCabinet.CabinetState.Loaded;

    public static bool IsAdditionalResolved(ExpandedCabinet* cabinet) =>
        cabinet is not null &&
        cabinet->AdditionalItemsState is NativeCabinet.CabinetState.Loaded or ADDITIONAL_ITEMS_UNAVAILABLE_STATE;

    public static bool IsFullyLoaded(ExpandedCabinet* cabinet) =>
        IsBaseLoaded(cabinet) && IsAdditionalLoaded(cabinet);

    public static bool IsRequestResolved(ExpandedCabinet* cabinet) =>
        IsBaseLoaded(cabinet) && IsAdditionalResolved(cabinet);

    public static bool IsRowLoaded
    (
        ExpandedCabinet* cabinet,
        uint             cabinetRowID
    ) =>
        cabinetRowID < BaseCabinetRowCount
            ? IsBaseLoaded(cabinet)
            : IsAdditionalLoaded(cabinet);

    public static bool RequestAll
    (
        ExpandedCabinet* cabinet,
        bool             force = false
    )
    {
        if (cabinet is null)
            return false;

        var requested = false;
        if (force
                ? cabinet->State != NativeCabinet.CabinetState.Requested
                : cabinet->State == NativeCabinet.CabinetState.Invalid)
        {
            RequestBase(cabinet);
            requested = true;
        }

        if (force
                ? cabinet->AdditionalItemsState != NativeCabinet.CabinetState.Requested
                : cabinet->AdditionalItemsState == NativeCabinet.CabinetState.Invalid)
        {
            RequestAdditional(cabinet);
            requested = true;
        }

        return requested;
    }

    public static bool RequestUnloaded(ExpandedCabinet* cabinet)
    {
        if (cabinet is null)
            return false;

        var requested = false;
        if (cabinet->State is not (NativeCabinet.CabinetState.Loaded or NativeCabinet.CabinetState.Requested))
        {
            RequestBase(cabinet);
            requested = true;
        }

        if (cabinet->AdditionalItemsState is not (NativeCabinet.CabinetState.Loaded or NativeCabinet.CabinetState.Requested))
        {
            RequestAdditional(cabinet);
            requested = true;
        }

        return requested;
    }

    private static void RequestBase(ExpandedCabinet* cabinet)
    {
        if (ExpandedCabinet.Addresses.RequestBaseItems.Value != 0)
        {
            cabinet->RequestBaseItems();
            return;
        }

        cabinet->State = NativeCabinet.CabinetState.Requested;
        ExecuteCommandManager.Instance().ExecuteCommand(ExecuteCommandFlag.RequestCabinet);
    }

    private static void RequestAdditional(ExpandedCabinet* cabinet)
    {
        if (ExpandedCabinet.Addresses.RequestAdditionalItems.Value != 0)
        {
            cabinet->RequestAdditionalItems();
            return;
        }

        // 上游将命令 427 误命名为 FinishCabinetRequest，实际为客户端 RequestAdditionalItems 请求。
        cabinet->AdditionalItemsState = NativeCabinet.CabinetState.Requested;
        ExecuteCommandManager.Instance().ExecuteCommand(ExecuteCommandFlag.FinishCabinetRequest);
    }
}
