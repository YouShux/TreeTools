using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using OmenTools;
using OmenTools.Dalamud;

namespace TreeTools.Automation.Combat;

public sealed class BossModControlLease
{
    public const string REBORN_IPC_PREFIX = "BossModReborn.";
    public const string LEGACY_IPC_PREFIX = "BossMod.";

    private ICallGateSubscriber<bool, bool>?                       pauseMovementReborn;
    private ICallGateSubscriber<bool, bool>?                       pauseMovementLegacy;
    private ICallGateSubscriber<bool>?                             isMovementPausedReborn;
    private ICallGateSubscriber<List<string>, bool, List<string>>? configurationReborn;
    private ICallGateSubscriber<List<string>, bool, List<string>>? configurationLegacy;
    private ICallGateSubscriber<string?, string?>?                 configGetReborn;
    private ICallGateSubscriber<string?, string?, string?, bool>?  configSetTemporaryReborn;
    private ICallGateSubscriber<string?, string?, bool>?           configClearTemporarySettingReborn;
    private ICallGateSubscriber<bool>?                             planIsSuspendedReborn;
    private ICallGateSubscriber<string>?                           planGetSuspendReasonReborn;
    private ICallGateSubscriber<bool, bool>?                       planSetSuspendedReborn;
    private ICallGateSubscriber<string, string?>?                  getPreset;
    private ICallGateSubscriber<string, bool, bool>?               createPreset;
    private ICallGateSubscriber<string, bool>?                     deletePreset;
    private ICallGateSubscriber<string?>?                          getActivePreset;
    private ICallGateSubscriber<string, bool>?                     setActivePreset;
    private ICallGateSubscriber<bool>?                             clearActivePreset;
    private ICallGateSubscriber<bool>?                             getForceDisabled;
    private ICallGateSubscriber<bool>?                             setForceDisabled;
    private ICallGateSubscriber<List<string>>?                     getActivePresets;
    private ICallGateSubscriber<List<string>, bool>?               setActivePresets;
    private ICallGateSubscriber<bool>?                             hasQueuedActionsReborn;
    private ICallGateSubscriber<bool>?                             hasQueuedActionsLegacy;

    private List<string>? previousPresetNames;

    public static bool HasRebornIPC(IDalamudPluginInterface pluginInterface) =>
        pluginInterface.GetIpcSubscriber<(int, int)>($"{REBORN_IPC_PREFIX}ApiVersion").HasFunction ||
        pluginInterface.GetIpcSubscriber<bool, bool>($"{REBORN_IPC_PREFIX}AI.PauseMovement").HasFunction ||
        pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>($"{REBORN_IPC_PREFIX}Configuration").HasFunction;

    public static bool HasLegacyIPC(IDalamudPluginInterface pluginInterface) =>
        pluginInterface.GetIpcSubscriber<bool, bool>($"{LEGACY_IPC_PREFIX}AI.PauseMovement").HasFunction ||
        pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>($"{LEGACY_IPC_PREFIX}Configuration").HasFunction;

    public static string GetActiveIPCPrefix(IDalamudPluginInterface pluginInterface) =>
        HasRebornIPC(pluginInterface)
            ? REBORN_IPC_PREFIX
            : HasLegacyIPC(pluginInterface)
                ? LEGACY_IPC_PREFIX
                : REBORN_IPC_PREFIX;

    internal static ICallGateSubscriber<TRet> ResolveFunc<TRet>
    (
        ref ICallGateSubscriber<TRet>? reborn,
        ref ICallGateSubscriber<TRet>? legacy,
        string                         suffix
    )
    {
        var pi = DService.Instance().PI;
        reborn ??= pi.GetIpcSubscriber<TRet>(REBORN_IPC_PREFIX + suffix);
        if (reborn.HasFunction)
            return reborn;

        legacy ??= pi.GetIpcSubscriber<TRet>(LEGACY_IPC_PREFIX + suffix);
        return legacy.HasFunction ? legacy : reborn;
    }

    internal static ICallGateSubscriber<T1, T2, TRet> ResolveFunc<T1, T2, TRet>
    (
        ref ICallGateSubscriber<T1, T2, TRet>? reborn,
        ref ICallGateSubscriber<T1, T2, TRet>? legacy,
        string                                 suffix
    )
    {
        var pi = DService.Instance().PI;
        reborn ??= pi.GetIpcSubscriber<T1, T2, TRet>(REBORN_IPC_PREFIX + suffix);
        if (reborn.HasFunction)
            return reborn;

        legacy ??= pi.GetIpcSubscriber<T1, T2, TRet>(LEGACY_IPC_PREFIX + suffix);
        return legacy.HasFunction ? legacy : reborn;
    }

    public bool UsesRebornIPCV2 =>
        HasRebornIPC(DService.Instance().PI);

    public bool IsMovementControlAvailable =>
        (PauseMovementRebornSubscriber.HasFunction && ConfigurationRebornSubscriber.HasFunction) ||
        (PauseMovementLegacySubscriber.HasFunction && ConfigurationLegacySubscriber.HasFunction);

    public bool IsMovementCaptured { get; private set; }

    public bool PreviousMovementPaused { get; private set; }

    public bool AppliedMovementPaused { get; private set; }

    public bool IsPlanSuspendedCaptured { get; private set; }

    public bool PreviousPlanSuspended { get; private set; }

    public bool IsPresetCaptured { get; private set; }

    public bool PreviousForceDisabled { get; private set; }

    public string? PreviousPresetName { get; private set; }

    public IReadOnlyList<string>? PreviousPresetNames => previousPresetNames;

    public bool HasPresetSnapshotList => previousPresetNames is not null;

    public bool HasActivePresetListIPCs =>
        GetActivePresetsSubscriber.HasFunction && SetActivePresetsSubscriber.HasFunction;

    public bool HasPlanSuspensionIPCs =>
        PlanIsSuspendedRebornSubscriber.HasFunction && PlanSetSuspendedRebornSubscriber.HasFunction;

    public bool HasLegacyPresetIPCs =>
        GetPresetSubscriber.HasFunction &&
        CreatePresetSubscriber.HasFunction &&
        DeletePresetSubscriber.HasFunction &&
        GetActivePresetSubscriber.HasFunction &&
        SetActivePresetSubscriber.HasFunction &&
        ClearActivePresetSubscriber.HasFunction &&
        GetForceDisabledSubscriber.HasFunction &&
        HasQueuedActionsLegacySubscriber.HasFunction &&
        GetActivePresetsSubscriber.HasFunction == SetActivePresetsSubscriber.HasFunction;

    public bool HasOutputControlIPCs =>
        UsesRebornIPCV2
            ? HasQueuedActionsRebornSubscriber.HasFunction &&
              HasPlanSuspensionIPCs &&
              ConfigGetRebornSubscriber.HasFunction &&
              ConfigSetTemporaryRebornSubscriber.HasFunction &&
              ConfigClearTemporarySettingRebornSubscriber.HasFunction
            : HasLegacyPresetIPCs;

    // 保留旧属性名以兼容尚未重新发布的云模块。
    public bool HasPresetManagementIPCs => HasOutputControlIPCs;

    public bool TryReadAIFlag
    (
        string   fieldName,
        out bool value
    )
    {
        value = false;
        var configGet = ConfigGetRebornSubscriber;
        if (configGet.HasFunction)
        {
            var raw = configGet.InvokeFunc($"ai.{fieldName}");
            return raw is not null && bool.TryParse(raw, out value);
        }

        var subscriber = ConfigurationSubscriber;
        if (!subscriber.HasFunction)
            return false;

        var values = subscriber.InvokeFunc(["AIConfig", fieldName], false);
        return values is { Count: 1 } && bool.TryParse(values[0], out value);
    }

    public bool TryWriteAIFlag
    (
        string fieldName,
        bool   value
    )
    {
        var setTemporary = ConfigSetTemporaryRebornSubscriber;
        if (setTemporary.HasFunction)
        {
            return setTemporary.InvokeFunc(TemporaryConfigOwner, $"ai.{fieldName}", value ? "true" : "false") &&
                   TryReadAIFlag(fieldName, out var appliedV2) && appliedV2 == value;
        }

        var subscriber = ConfigurationSubscriber;
        if (!subscriber.HasFunction)
            return false;

        var response = subscriber.InvokeFunc(["AIConfig", fieldName, value.ToString()], false);
        return response is { Count: 0 } && TryReadAIFlag(fieldName, out var applied) && applied == value;
    }

    public bool TryReadMovementPaused(out bool paused)
    {
        var subscriber = IsMovementPausedRebornSubscriber;
        if (subscriber.HasFunction)
        {
            paused = subscriber.InvokeFunc();
            return true;
        }

        return TryReadAIFlag("ForbidMovement", out paused);
    }

    public bool TryReadActionsForbidden(out bool forbidden)
    {
        // BMR 7.5.8.16+ 将 AIConfig.ForbidActions 改为反向语义的 AllowActions，优先探测新字段并兼容旧版。
        if (TryReadAIFlag("AllowActions", out var allowed))
        {
            forbidden = !allowed;
            return true;
        }

        return TryReadAIFlag("ForbidActions", out forbidden);
    }

    public bool TryWriteActionsForbidden(bool forbidden)
    {
        if (TryReadAIFlag("AllowActions", out _))
            return TryWriteAIFlag("AllowActions", !forbidden);

        return TryWriteAIFlag("ForbidActions", forbidden);
    }

    public bool TryRestoreActionsForbidden(bool previousForbidden)
    {
        var clearTemporary = ConfigClearTemporarySettingRebornSubscriber;
        if (clearTemporary.HasFunction)
        {
            if (TryReadActionsForbidden(out var currentForbidden) && currentForbidden)
                clearTemporary.InvokeFunc(TemporaryConfigOwner, "ai.AllowActions");
            return true;
        }

        if (TryReadActionsForbidden(out var current) && current)
            return TryWriteActionsForbidden(previousForbidden);

        return true;
    }

    public bool TryReadPlanSuspended(out bool suspended)
    {
        var subscriber = PlanIsSuspendedRebornSubscriber;
        if (!subscriber.HasFunction)
        {
            suspended = false;
            return false;
        }

        suspended = subscriber.InvokeFunc();
        return true;
    }

    public bool TrySuspendPlan()
    {
        if (!HasPlanSuspensionIPCs || !TryReadPlanSuspended(out var current))
            return false;

        if (!IsPlanSuspendedCaptured)
        {
            PreviousPlanSuspended = current;
            IsPlanSuspendedCaptured = true;
        }

        if (current)
            return true;

        PlanSetSuspendedRebornSubscriber.InvokeFunc(true);
        return TryReadPlanSuspended(out var applied) && applied;
    }

    public void RestorePlanSuspended()
    {
        if (!IsPlanSuspendedCaptured)
            return;

        try
        {
            if (PreviousPlanSuspended ||
                !CombatPluginDependencies.IsBossModRebornEnabled() ||
                !HasPlanSuspensionIPCs ||
                !TryReadPlanSuspended(out var current) || !current)
                return;

            var reasonSubscriber = PlanGetSuspendReasonRebornSubscriber;
            if (!reasonSubscriber.HasFunction ||
                reasonSubscriber.InvokeFunc() is not { Length: > 0 } reason ||
                reason.StartsWith("Suspended by ", StringComparison.Ordinal))
            {
                PlanSetSuspendedRebornSubscriber.InvokeFunc(false);
            }
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to restore BossMod plan suspension state", ex);
        }
        finally
        {
            IsPlanSuspendedCaptured = false;
            PreviousPlanSuspended = false;
        }
    }

    public bool TryCaptureMovement()
    {
        if (IsMovementCaptured)
            return true;

        if (!TryReadMovementPaused(out var current))
            return false;

        PreviousMovementPaused = current;
        AppliedMovementPaused  = current;
        IsMovementCaptured     = true;
        return true;
    }

    public bool TrySetMovementPaused
    (
        bool paused,
        bool captureOnlyOnChange = false,
        bool validateOwnership   = false
    )
    {
        if (!IsMovementControlAvailable || !TryReadMovementPaused(out var current))
            return false;

        if (validateOwnership && IsMovementCaptured && current != AppliedMovementPaused)
        {
            IsMovementCaptured = false;
            return false;
        }

        if (!captureOnlyOnChange && !IsMovementCaptured)
        {
            PreviousMovementPaused = current;
            AppliedMovementPaused  = current;
            IsMovementCaptured     = true;
        }

        if (current == paused)
        {
            if (IsMovementCaptured)
                AppliedMovementPaused = paused;
            return true;
        }

        if (PauseMovementRebornSubscriber.HasFunction)
        {
            if (paused)
            {
                PauseMovementRebornSubscriber.InvokeFunc(true);
            }
            else
            {
                // BMR 7.5.8.40+ 的 AI.PauseMovement(false) 仅清除当前插件的临时覆写；若用户原始配置为暂停，需写入临时 false 覆写。
                PauseMovementRebornSubscriber.InvokeFunc(false);
                if (TryReadMovementPaused(out var afterClear) && afterClear)
                {
                    var response = ConfigurationRebornSubscriber.InvokeFunc(["AIConfig", "ForbidMovement", "False"], false);
                    if (response is not { Count: 0 })
                        return false;
                }
            }

            if (!TryReadMovementPaused(out var applied) || applied != paused)
                return false;
        }
        else
        {
            PauseMovementLegacySubscriber.InvokeFunc(paused);
        }

        if (!IsMovementCaptured)
        {
            PreviousMovementPaused = current;
            IsMovementCaptured     = true;
        }

        AppliedMovementPaused = paused;
        return true;
    }

    public bool ValidateMovementOwnership() =>
        !IsMovementCaptured ||
        (TryReadMovementPaused(out var paused) && paused == AppliedMovementPaused);

    public void RestoreMovement(bool onlyIfOwned = true)
    {
        if (!IsMovementCaptured)
            return;

        try
        {
            if (!CombatPluginDependencies.IsBossModRebornEnabled() ||
                !IsMovementControlAvailable ||
                !TryReadMovementPaused(out var current))
                return;

            if (PauseMovementRebornSubscriber.HasFunction)
            {
                if (!onlyIfOwned || current == AppliedMovementPaused)
                    PauseMovementRebornSubscriber.InvokeFunc(false);
            }
            else if (onlyIfOwned ? current == AppliedMovementPaused : current != PreviousMovementPaused)
            {
                PauseMovementLegacySubscriber.InvokeFunc(PreviousMovementPaused);
            }
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to restore BossMod movement pause state", ex);
        }
        finally
        {
            IsMovementCaptured = false;
        }
    }

    public bool TryCapturePresets
    (
        bool requireFullPresetManagement = false,
        bool captureActiveList           = true
    )
    {
        if (IsPresetCaptured)
            return true;

        if (requireFullPresetManagement)
        {
            if (!HasLegacyPresetIPCs)
                return false;
        }
        else if (!GetActivePresetSubscriber.HasFunction ||
                 !SetActivePresetSubscriber.HasFunction ||
                 !ClearActivePresetSubscriber.HasFunction ||
                 !GetForceDisabledSubscriber.HasFunction)
        {
            return false;
        }

        PreviousForceDisabled = GetForceDisabledSubscriber.InvokeFunc();
        PreviousPresetName    = PreviousForceDisabled ? null : GetActivePresetSubscriber.InvokeFunc();
        previousPresetNames   = captureActiveList && !PreviousForceDisabled && HasActivePresetListIPCs
            ? GetActivePresetsSubscriber.InvokeFunc().ToList()
            : null;
        IsPresetCaptured = true;
        return true;
    }

    public bool TrySetActivePreset(string name)
    {
        if (!GetActivePresetSubscriber.HasFunction || !SetActivePresetSubscriber.HasFunction)
            return false;

        if (GetActivePresetSubscriber.InvokeFunc() == name)
            return true;

        if (previousPresetNames is not null)
        {
            if (!HasActivePresetListIPCs || !SetActivePresetsSubscriber.InvokeFunc([name]))
                return false;

            var names = GetActivePresetsSubscriber.InvokeFunc();
            return names is { Count: 1 } && names[0] == name && GetActivePresetSubscriber.InvokeFunc() == name;
        }

        return SetActivePresetSubscriber.InvokeFunc(name) && GetActivePresetSubscriber.InvokeFunc() == name;
    }

    public void RestorePresets
    (
        IReadOnlyCollection<string> ownedPresetNames,
        bool                        allowClearedPreset       = false,
        bool                        removeOwnedFromMixedList = false
    )
    {
        if (!IsPresetCaptured)
            return;

        try
        {
            if (!CombatPluginDependencies.IsBossModRebornEnabled())
                return;

            if (removeOwnedFromMixedList && previousPresetNames is not null && HasActivePresetListIPCs)
            {
                var currentList = GetActivePresetsSubscriber.InvokeFunc();
                if (currentList.Count == 1 && ownedPresetNames.Contains(currentList[0]))
                {
                    if (PreviousForceDisabled && SetForceDisabledSubscriber.HasFunction)
                        SetForceDisabledSubscriber.InvokeFunc();
                    else
                        SetActivePresetsSubscriber.InvokeFunc(previousPresetNames);
                }
                else if (currentList.RemoveAll(ownedPresetNames.Contains) > 0)
                {
                    SetActivePresetsSubscriber.InvokeFunc(currentList);
                }

                return;
            }

            var current = GetActivePresetSubscriber.HasFunction ? GetActivePresetSubscriber.InvokeFunc() : null;
            if ((current is not null && ownedPresetNames.Contains(current)) || (allowClearedPreset && current is null))
            {
                if (PreviousForceDisabled && SetForceDisabledSubscriber.HasFunction)
                    SetForceDisabledSubscriber.InvokeFunc();
                else if (previousPresetNames is not null && HasActivePresetListIPCs)
                    SetActivePresetsSubscriber.InvokeFunc(previousPresetNames);
                else if (PreviousPresetName is { Length: > 0 } && SetActivePresetSubscriber.HasFunction)
                    SetActivePresetSubscriber.InvokeFunc(PreviousPresetName);
                else if (ClearActivePresetSubscriber.HasFunction)
                    ClearActivePresetSubscriber.InvokeFunc();
            }
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to restore BossMod preset state", ex);
        }
        finally
        {
            IsPresetCaptured      = false;
            PreviousForceDisabled = false;
            PreviousPresetName    = null;
            previousPresetNames   = null;
        }
    }

    public string? GetPreset(string name) =>
        GetPresetSubscriber.HasFunction ? GetPresetSubscriber.InvokeFunc(name) : null;

    public bool CreatePreset
    (
        string presetJSON,
        bool   overwrite
    ) =>
        CreatePresetSubscriber.HasFunction && CreatePresetSubscriber.InvokeFunc(presetJSON, overwrite);

    public bool DeletePreset(string name) =>
        DeletePresetSubscriber.HasFunction && DeletePresetSubscriber.InvokeFunc(name);

    public bool TryGetActivePreset(out string? name)
    {
        var subscriber = GetActivePresetSubscriber;
        if (!subscriber.HasFunction)
        {
            name = null;
            return false;
        }

        name = subscriber.InvokeFunc();
        return true;
    }

    public string? GetActivePreset() =>
        TryGetActivePreset(out var name) ? name : null;

    public bool TryGetActivePresets(out List<string> names)
    {
        var subscriber = GetActivePresetsSubscriber;
        if (!subscriber.HasFunction)
        {
            names = [];
            return false;
        }

        names = subscriber.InvokeFunc();
        return true;
    }

    public bool GetIsForceDisabled() =>
        GetForceDisabledSubscriber.HasFunction && GetForceDisabledSubscriber.InvokeFunc();

    public bool HasQueuedActions(bool defaultIfUnavailable = true) =>
        HasQueuedActionsSubscriber.HasFunction ? HasQueuedActionsSubscriber.InvokeFunc() : defaultIfUnavailable;

    private static string TemporaryConfigOwner =>
        DService.Instance().PI.InternalName is { Length: > 0 } name ? name : "OmniToolbox";

    private ICallGateSubscriber<bool, bool> PauseMovementRebornSubscriber =>
        pauseMovementReborn ??= DService.Instance().PI.GetIpcSubscriber<bool, bool>($"{REBORN_IPC_PREFIX}AI.PauseMovement");

    private ICallGateSubscriber<bool, bool> PauseMovementLegacySubscriber =>
        pauseMovementLegacy ??= DService.Instance().PI.GetIpcSubscriber<bool, bool>($"{LEGACY_IPC_PREFIX}AI.PauseMovement");

    private ICallGateSubscriber<bool> IsMovementPausedRebornSubscriber =>
        isMovementPausedReborn ??= DService.Instance().PI.GetIpcSubscriber<bool>($"{REBORN_IPC_PREFIX}AI.IsMovementPaused");

    private ICallGateSubscriber<List<string>, bool, List<string>> ConfigurationRebornSubscriber =>
        configurationReborn ??= DService.Instance().PI.GetIpcSubscriber<List<string>, bool, List<string>>($"{REBORN_IPC_PREFIX}Configuration");

    private ICallGateSubscriber<List<string>, bool, List<string>> ConfigurationLegacySubscriber =>
        configurationLegacy ??= DService.Instance().PI.GetIpcSubscriber<List<string>, bool, List<string>>($"{LEGACY_IPC_PREFIX}Configuration");

    private ICallGateSubscriber<List<string>, bool, List<string>> ConfigurationSubscriber =>
        ResolveFunc(ref configurationReborn, ref configurationLegacy, "Configuration");

    private ICallGateSubscriber<string?, string?> ConfigGetRebornSubscriber =>
        configGetReborn ??= DService.Instance().PI.GetIpcSubscriber<string?, string?>($"{REBORN_IPC_PREFIX}Config.Get");

    private ICallGateSubscriber<string?, string?, string?, bool> ConfigSetTemporaryRebornSubscriber =>
        configSetTemporaryReborn ??= DService.Instance().PI.GetIpcSubscriber<string?, string?, string?, bool>($"{REBORN_IPC_PREFIX}Config.SetTemporary");

    private ICallGateSubscriber<string?, string?, bool> ConfigClearTemporarySettingRebornSubscriber =>
        configClearTemporarySettingReborn ??= DService.Instance().PI.GetIpcSubscriber<string?, string?, bool>($"{REBORN_IPC_PREFIX}Config.ClearTemporarySetting");

    private ICallGateSubscriber<bool> PlanIsSuspendedRebornSubscriber =>
        planIsSuspendedReborn ??= DService.Instance().PI.GetIpcSubscriber<bool>($"{REBORN_IPC_PREFIX}Plan.IsSuspended");

    private ICallGateSubscriber<string> PlanGetSuspendReasonRebornSubscriber =>
        planGetSuspendReasonReborn ??= DService.Instance().PI.GetIpcSubscriber<string>($"{REBORN_IPC_PREFIX}Plan.GetSuspendReason");

    private ICallGateSubscriber<bool, bool> PlanSetSuspendedRebornSubscriber =>
        planSetSuspendedReborn ??= DService.Instance().PI.GetIpcSubscriber<bool, bool>($"{REBORN_IPC_PREFIX}Plan.SetSuspended");

    private ICallGateSubscriber<string, string?> GetPresetSubscriber =>
        getPreset ??= DService.Instance().PI.GetIpcSubscriber<string, string?>($"{LEGACY_IPC_PREFIX}Presets.Get");

    private ICallGateSubscriber<string, bool, bool> CreatePresetSubscriber =>
        createPreset ??= DService.Instance().PI.GetIpcSubscriber<string, bool, bool>($"{LEGACY_IPC_PREFIX}Presets.Create");

    private ICallGateSubscriber<string, bool> DeletePresetSubscriber =>
        deletePreset ??= DService.Instance().PI.GetIpcSubscriber<string, bool>($"{LEGACY_IPC_PREFIX}Presets.Delete");

    private ICallGateSubscriber<string?> GetActivePresetSubscriber =>
        getActivePreset ??= DService.Instance().PI.GetIpcSubscriber<string?>($"{LEGACY_IPC_PREFIX}Presets.GetActive");

    private ICallGateSubscriber<string, bool> SetActivePresetSubscriber =>
        setActivePreset ??= DService.Instance().PI.GetIpcSubscriber<string, bool>($"{LEGACY_IPC_PREFIX}Presets.SetActive");

    private ICallGateSubscriber<bool> ClearActivePresetSubscriber =>
        clearActivePreset ??= DService.Instance().PI.GetIpcSubscriber<bool>($"{LEGACY_IPC_PREFIX}Presets.ClearActive");

    private ICallGateSubscriber<bool> GetForceDisabledSubscriber =>
        getForceDisabled ??= DService.Instance().PI.GetIpcSubscriber<bool>($"{LEGACY_IPC_PREFIX}Presets.GetForceDisabled");

    private ICallGateSubscriber<bool> SetForceDisabledSubscriber =>
        setForceDisabled ??= DService.Instance().PI.GetIpcSubscriber<bool>($"{LEGACY_IPC_PREFIX}Presets.SetForceDisabled");

    private ICallGateSubscriber<List<string>> GetActivePresetsSubscriber =>
        getActivePresets ??= DService.Instance().PI.GetIpcSubscriber<List<string>>($"{LEGACY_IPC_PREFIX}Presets.GetActiveList");

    private ICallGateSubscriber<List<string>, bool> SetActivePresetsSubscriber =>
        setActivePresets ??= DService.Instance().PI.GetIpcSubscriber<List<string>, bool>($"{LEGACY_IPC_PREFIX}Presets.SetActiveList");

    private ICallGateSubscriber<bool> HasQueuedActionsRebornSubscriber =>
        hasQueuedActionsReborn ??= DService.Instance().PI.GetIpcSubscriber<bool>($"{REBORN_IPC_PREFIX}Rotation.ActionQueue.HasEntries");

    private ICallGateSubscriber<bool> HasQueuedActionsLegacySubscriber =>
        hasQueuedActionsLegacy ??= DService.Instance().PI.GetIpcSubscriber<bool>($"{LEGACY_IPC_PREFIX}Rotation.ActionQueue.HasEntries");

    private ICallGateSubscriber<bool> HasQueuedActionsSubscriber =>
        ResolveFunc(ref hasQueuedActionsReborn, ref hasQueuedActionsLegacy, "Rotation.ActionQueue.HasEntries");
}
