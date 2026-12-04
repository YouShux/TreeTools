using System.Collections.Frozen;
using Lumina.Excel.Sheets;
using OmenTools.Info.Game.ItemSource.Models;
using OmenTools.Interop.Game.Lumina;

namespace TreeTools.Data;

/// <summary>SpecialShop 单条兑换的获得数量与解锁条件。</summary>
public readonly record struct SpecialShopUnlock
(
    uint ReceiveCount,
    uint QuestID,
    uint ShopQuestID,
    uint AchievementID
)
{
    public bool HasCondition => QuestID != 0 || ShopQuestID != 0 || AchievementID != 0;
}

/// <summary>
///     OmenTools 商店来源只保留 NPC 与价格；本索引按“获得物品 + 价格序列”回查 SpecialShop 条目，补齐解锁条件。
///     OmenTools 会把部分货币（神典石、军票等）换成显示用 ItemID，这些位置只比较数量。
/// </summary>
public static class SpecialShopUnlockIndex
{
    private static readonly Lock Gate = new();
    private static Task<FrozenDictionary<EntryKey, Candidate[]>>? buildTask;

    public static bool IsReady => buildTask is { IsCompletedSuccessfully: true };

    public static Task EnsureBuilt()
    {
        lock (Gate)
            return buildTask ??= Task.Run(Build);
    }

    /// <summary>多个商店价格相同但条件不同时返回 false，不猜测。</summary>
    public static bool TryFind
    (
        uint                            receiveItemID,
        IReadOnlyList<ShopItemCostInfo> costs,
        out SpecialShopUnlock           unlock
    )
    {
        unlock = default;
        if (EnsureBuilt() is not Task<FrozenDictionary<EntryKey, Candidate[]>> { IsCompletedSuccessfully: true } task ||
            costs.Count is 0 or > MAX_COSTS)
            return false;

        Span<uint> amounts = stackalloc uint[MAX_COSTS];
        for (var index = 0; index < costs.Count; index++)
        {
            if (costs[index].Collectablity is not null)
                return false;
            amounts[index] = costs[index].Cost;
        }

        if (!task.Result.TryGetValue(new(receiveItemID, costs.Count, amounts[0], amounts[1], amounts[2]), out var candidates))
            return false;

        var found = false;
        foreach (var candidate in candidates)
        {
            if (!candidate.Matches(costs))
                continue;
            if (found && candidate.Unlock != unlock)
            {
                unlock = default;
                return false;
            }

            unlock = candidate.Unlock;
            found  = true;
        }

        return found;
    }

    private static FrozenDictionary<EntryKey, Candidate[]> Build()
    {
        var entries = new Dictionary<EntryKey, List<Candidate>>();
        Span<uint> amounts = stackalloc uint[MAX_COSTS];
        Span<uint> items = stackalloc uint[MAX_COSTS];
        foreach (var shop in LuminaGetter.Get<SpecialShop>())
        {
            foreach (var entry in shop.Item)
            {
                // 与 OmenTools 的价格列表保持同一过滤口径，确保数量序列一致。
                var count = 0;
                foreach (var cost in entry.ItemCosts)
                {
                    if (count == MAX_COSTS)
                        break;
                    if (!cost.ItemCost.IsValid || cost.ItemCost.Value.Name.IsEmpty)
                        continue;

                    var rawItemID = cost.ItemCost.RowId;
                    amounts[count] = cost.CurrencyCost;
                    items[count]   = rawItemID >= 8 && cost.CostType is not (2 or 3) ? rawItemID : 0;
                    count++;
                }

                if (count == 0)
                    continue;

                for (var index = count; index < MAX_COSTS; index++)
                    amounts[index] = items[index] = 0;

                foreach (var receive in entry.ReceiveItems)
                {
                    if (receive.Item.RowId == 0)
                        continue;

                    var key = new EntryKey(receive.Item.RowId, count, amounts[0], amounts[1], amounts[2]);
                    if (!entries.TryGetValue(key, out var candidates))
                        entries.Add(key, candidates = []);
                    candidates.Add(new(items[0], items[1], items[2],
                        new(receive.ReceiveCount, entry.Quest.RowId, shop.Quest.RowId, entry.AchievementUnlock.RowId)));
                }
            }
        }

        return entries.ToFrozenDictionary(static pair => pair.Key, static pair => pair.Value.ToArray());
    }

    private readonly record struct EntryKey(uint ReceiveItemID, int Count, uint Cost0, uint Cost1, uint Cost2);

    private readonly record struct Candidate(uint Item0, uint Item1, uint Item2, SpecialShopUnlock Unlock)
    {
        internal bool Matches(IReadOnlyList<ShopItemCostInfo> costs) =>
            Match(Item0, costs, 0) && Match(Item1, costs, 1) && Match(Item2, costs, 2);

        private static bool Match(uint itemID, IReadOnlyList<ShopItemCostInfo> costs, int index) =>
            itemID == 0 || index >= costs.Count || costs[index].ItemID == itemID;
    }

    private const int MAX_COSTS = 3;
}
