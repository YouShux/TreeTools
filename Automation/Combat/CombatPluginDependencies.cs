using Dalamud.Plugin;
using OmenTools;
using OmenTools.Dalamud;

namespace TreeTools.Automation.Combat;

public static class CombatPluginDependencies
{
    public const string AE_ASSIST_PLUGIN = "AEAssistV3";
    public const string PROME_ROTATION_PLUGIN = "PromeRotation";
    public const string RSR_PLUGIN = "RotationSolver";

    public static CombatRotationProvider? GetRotationProvider(string internalName) => internalName switch
    {
        AE_ASSIST_PLUGIN => CombatRotationProvider.AEAssist,
        PROME_ROTATION_PLUGIN => CombatRotationProvider.PromeRotation,
        RSR_PLUGIN => CombatRotationProvider.RotationSolverReborn,
        _ => null
    };

    public static CombatRotationProvider? GetLoadedRotation(IEnumerable<IExposedPlugin> plugins, out bool conflict)
    {
        conflict = false;
        CombatRotationProvider? loaded = null;
        foreach (var plugin in plugins)
        {
            if (!plugin.IsLoaded || GetRotationProvider(plugin.InternalName) is not { } provider)
                continue;
            if (loaded is { } previous && previous != provider)
            {
                conflict = true;
                return null;
            }
            loaded = provider;
        }
        return loaded;
    }

    public static bool IsOriginalBossModEnabled(IEnumerable<IExposedPlugin> plugins) =>
        plugins.Any(static plugin => plugin.IsLoaded &&
            string.Equals(plugin.InternalName, BossModIPC.INTERNAL_NAME, StringComparison.OrdinalIgnoreCase));

    public static bool IsBossModRebornEnabled(IEnumerable<IExposedPlugin> plugins)
    {
        var rebornEnabled = false;
        foreach (var plugin in plugins)
        {
            if (!plugin.IsLoaded)
                continue;
            if (string.Equals(plugin.InternalName, BossModIPC.INTERNAL_NAME, StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.Equals(plugin.InternalName, BossModIPC.REBORN_INTERNAL_NAME, StringComparison.OrdinalIgnoreCase))
                rebornEnabled = true;
        }
        return rebornEnabled;
    }

    public static bool IsBossModRebornEnabled() =>
        IsBossModRebornEnabled(DService.Instance().PI.InstalledPlugins);
}
