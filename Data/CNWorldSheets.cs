using OmenTools.Info.Lumina.ExtraSheets;
using OmenWorlds = OmenTools.Info.Game.Data.Worlds;

namespace TreeTools.Data;

/// <summary>提供国服有效服务器表视图，并在宿主卸载时清理缓存。</summary>
public static class CNWorldSheets
{
    private static readonly object                      SyncRoot = new();
    private static          Dictionary<uint, WorldTemp>? worlds;

    /// <summary>获取国服有效服务器映射（已排除测试服与亚马乌罗提）。</summary>
    public static Dictionary<uint, WorldTemp> Worlds
    {
        get
        {
            lock (SyncRoot)
            {
                return worlds ??= OmenWorlds.GetPlayableWorlds()
                    .Where(static x => x.Region == 2 &&
                                       x.DataCenter.Value.Region.RowId == 5 &&
                                       x.UserType == 101)
                    .ToDictionary(static x => x.RowId, static x => x);
            }
        }
    }

    internal static void Clear()
    {
        lock (SyncRoot)
        {
            worlds?.Clear();
            worlds = null;
        }
    }
}
