using Dalamud.Plugin.Ipc;
using OmenTools;
using OmenTools.Dalamud;

namespace TreeTools.Automation.Combat;

public sealed class BossModControlLease
{
    private ICallGateSubscriber<bool, bool>?                       pauseMovement;
    private ICallGateSubscriber<List<string>, bool, List<string>>? configuration;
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
    private ICallGateSubscriber<bool>?                             hasQueuedActions;

    private List<string>? previousPresetNames;

    public bool IsMovementControlAvailable =>
        PauseMovementSubscriber.HasFunction && ConfigurationSubscriber.HasFunction;

    public bool IsMovementCaptured { get; private set; }

    public bool PreviousMovementPaused { get; private set; }

    public bool AppliedMovementPaused { get; private set; }

    public bool IsPresetCaptured { get; private set; }

    public bool PreviousForceDisabled { get; private set; }

    public string? PreviousPresetName { get; private set; }

    public IReadOnlyList<string>? PreviousPresetNames => previousPresetNames;

    public bool HasPresetSnapshotList => previousPresetNames is not null;

    public bool HasActivePresetListIPCs =>
        GetActivePresetsSubscriber.HasFunction && SetActivePresetsSubscriber.HasFunction;

    public bool HasPresetManagementIPCs =>
        GetPresetSubscriber.HasFunction &&
        CreatePresetSubscriber.HasFunction &&
        DeletePresetSubscriber.HasFunction &&
        GetActivePresetSubscriber.HasFunction &&
        SetActivePresetSubscriber.HasFunction &&
        ClearActivePresetSubscriber.HasFunction &&
        GetForceDisabledSubscriber.HasFunction &&
        HasQueuedActionsSubscriber.HasFunction &&
        GetActivePresetsSubscriber.HasFunction == SetActivePresetsSubscriber.HasFunction;

    public bool TryReadAIFlag
    (
        string   fieldName,
        out bool value
    )
    {
        value = false;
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
        var subscriber = ConfigurationSubscriber;
        if (!subscriber.HasFunction)
            return false;

        var response = subscriber.InvokeFunc(["AIConfig", fieldName, value.ToString()], false);
        return response is { Count: 0 } && TryReadAIFlag(fieldName, out var applied) && applied == value;
    }

    public bool TryReadMovementPaused(out bool paused) =>
        TryReadAIFlag("ForbidMovement", out paused);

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
        var subscriber = PauseMovementSubscriber;
        if (!subscriber.HasFunction || !TryReadMovementPaused(out var current))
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

        subscriber.InvokeFunc(paused);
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
                !PauseMovementSubscriber.HasFunction ||
                !TryReadMovementPaused(out var current))
                return;

            if (onlyIfOwned ? current == AppliedMovementPaused : current != PreviousMovementPaused)
                PauseMovementSubscriber.InvokeFunc(PreviousMovementPaused);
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
            if (!HasPresetManagementIPCs)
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

    private ICallGateSubscriber<bool, bool> PauseMovementSubscriber =>
        pauseMovement ??= DService.Instance().PI.GetIpcSubscriber<bool, bool>("BossMod.AI.PauseMovement");

    private ICallGateSubscriber<List<string>, bool, List<string>> ConfigurationSubscriber =>
        configuration ??= DService.Instance().PI.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration");

    private ICallGateSubscriber<string, string?> GetPresetSubscriber =>
        getPreset ??= DService.Instance().PI.GetIpcSubscriber<string, string?>("BossMod.Presets.Get");

    private ICallGateSubscriber<string, bool, bool> CreatePresetSubscriber =>
        createPreset ??= DService.Instance().PI.GetIpcSubscriber<string, bool, bool>("BossMod.Presets.Create");

    private ICallGateSubscriber<string, bool> DeletePresetSubscriber =>
        deletePreset ??= DService.Instance().PI.GetIpcSubscriber<string, bool>("BossMod.Presets.Delete");

    private ICallGateSubscriber<string?> GetActivePresetSubscriber =>
        getActivePreset ??= DService.Instance().PI.GetIpcSubscriber<string?>("BossMod.Presets.GetActive");

    private ICallGateSubscriber<string, bool> SetActivePresetSubscriber =>
        setActivePreset ??= DService.Instance().PI.GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive");

    private ICallGateSubscriber<bool> ClearActivePresetSubscriber =>
        clearActivePreset ??= DService.Instance().PI.GetIpcSubscriber<bool>("BossMod.Presets.ClearActive");

    private ICallGateSubscriber<bool> GetForceDisabledSubscriber =>
        getForceDisabled ??= DService.Instance().PI.GetIpcSubscriber<bool>("BossMod.Presets.GetForceDisabled");

    private ICallGateSubscriber<bool> SetForceDisabledSubscriber =>
        setForceDisabled ??= DService.Instance().PI.GetIpcSubscriber<bool>("BossMod.Presets.SetForceDisabled");

    private ICallGateSubscriber<List<string>> GetActivePresetsSubscriber =>
        getActivePresets ??= DService.Instance().PI.GetIpcSubscriber<List<string>>("BossMod.Presets.GetActiveList");

    private ICallGateSubscriber<List<string>, bool> SetActivePresetsSubscriber =>
        setActivePresets ??= DService.Instance().PI.GetIpcSubscriber<List<string>, bool>("BossMod.Presets.SetActiveList");

    private ICallGateSubscriber<bool> HasQueuedActionsSubscriber =>
        hasQueuedActions ??= DService.Instance().PI.GetIpcSubscriber<bool>("BossMod.Rotation.ActionQueue.HasEntries");
}
