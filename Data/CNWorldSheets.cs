using OmenTools.Info.Lumina;
using OmenTools.Info.Lumina.ExtraSheets;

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
                return worlds ??= Sheets.Worlds
                    .Where(static x => x.Key is > 1000 and < 2000 &&
                                       x.Value.DataCenter.RowId != 0 &&
                                       x.Value.Region == 2 &&
                                       x.Value.DataCenter.Value.Region.RowId == 5 &&
                                       x.Value.UserType == 101 &&
                                       x.Key != 1200)
                    .ToDictionary(static x => x.Key, static x => x.Value);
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
