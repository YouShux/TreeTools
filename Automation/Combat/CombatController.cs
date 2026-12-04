using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OmenTools;
using OmenTools.Dalamud;
using OmenTools.Dalamud.Services.Game.Object.Abstractions.ObjectKinds;
using OmenTools.Extensions;
using OmenTools.Interop.Game.ExecuteCommand.Implementations;
using OmenTools.OmenService;
using System.Numerics;
using System.Reflection;
using static TreeTools.Automation.Combat.CombatPluginDependencies;
using PluginDependencies = TreeTools.Automation.Combat.CombatPluginDependencies;

namespace TreeTools.Automation.Combat;

public sealed class CombatController
{
    private CombatRotationProvider? rotation;
    private CombatRotationProvider? outputRotation;
    private uint rsrPriorityNameID;
    private ulong rsrTargetID;
    private bool bossModStarted;
    private bool previousBossModAIEnabled;
    private int? previousBossModMasterSlot;

    private ICallGateSubscriber<bool, bool>? pauseMovement;
    private ICallGateSubscriber<List<string>, bool, List<string>>? configuration;
    private ICallGateSubscriber<int>? forbiddenZones;
    private ICallGateSubscriber<Vector3, Vector3, bool>? dashSafety;
    private bool movementCaptured;
    private bool previousMovementPaused;
    private bool appliedMovementPaused;

    private ICallGateSubscriber<string, string?>? getPreset;
    private ICallGateSubscriber<string, bool, bool>? createPreset;
    private ICallGateSubscriber<string, bool>? deletePreset;
    private ICallGateSubscriber<string?>? getActivePreset;
    private ICallGateSubscriber<string, bool>? setActivePreset;
    private ICallGateSubscriber<bool>? clearActivePreset;
    private ICallGateSubscriber<bool>? getForceDisabled;
    private ICallGateSubscriber<bool>? setForceDisabled;
    private ICallGateSubscriber<List<string>>? getActivePresets;
    private ICallGateSubscriber<List<string>, bool>? setActivePresets;
    private ICallGateSubscriber<bool>? hasQueuedActions;
    private string? rotationPresetName;
    private string? transformationPresetName;
    private string? previousPresetName;
    private List<string>? previousPresetNames;
    private bool previousForceDisabled;
    private bool previousForbidActions;
    private bool forbidActionsApplied;
    private long forbidActionsAppliedAt;
    private bool outputCaptured;
    private bool transformationActive;
    private bool outputDrainPending;
    private bool rotationPresetCreated;
    private bool transformationPresetCreated;
    private bool outputPresetsVerified;
    private bool outputClearedByAI;
    private long outputTransitionStarted;

    public bool IsActive => rotation != null || bossModStarted;

    private CombatRotationProvider? SelectedRotation =>
        rotation ?? outputRotation ?? GetLoadedRotation(DService.Instance().PI.InstalledPlugins, out _);

    public bool UsesRsr => SelectedRotation == CombatRotationProvider.RotationSolverReborn;

    public bool IsTransformationActive => transformationActive;

    public string? RotationProvider => rotation?.ToString();

    public bool IsOutputTransitionPending { get; private set; }
    public bool IsPrepared => outputCaptured && bossModStarted;
    public bool IsOutputActive => rotation is not null;
    public bool IsWaitingForTarget { get; private set; }

    public static bool ValidateDependencies(CombatRotationProvider provider, out string error)
    {
        error = GetRotationDependencyFailure(out var loaded) ?? GetBossModFailure() ??
                GetDeepDungeonOutputFailure() ?? string.Empty;
        if (error.Length > 0) return false;
        if (loaded == provider) return true;
        error = "rotation_provider_changed";
        return false;
    }

    public bool Prepare(CombatRotationProvider provider, out string error, bool keepBossModAI = false)
    {
        if (!ValidateDependencies(provider, out error)) return false;
        if ((rotation ?? outputRotation) is { } current && current != provider)
        {
            error = "rotation_provider_changed";
            return false;
        }
        if (!IsActive && GetRotationStartFailure(provider) is { } failure)
        {
            error = failure;
            return false;
        }
        if (!bossModStarted && !TryReadBossModAIEnabled(out _))
        {
            error = "bossmod_ai_state_unavailable";
            return false;
        }

        outputRotation = provider;
        try
        {
            if (PrepareOutput() && rotationPresetName is { } name && SetOutputPreset(name) &&
                SetMovementPaused(false) &&
                UpdateOutputTransition(outputDrainPending && (hasQueuedActions?.InvokeFunc() ?? true)))
            {
                StartBossMod(keepBossModAI);
                IsWaitingForTarget = provider == CombatRotationProvider.RotationSolverReborn && rotation is null;
                return bossModStarted;
            }
            error = "combat_prepare_unconfirmed";
        }
        catch (Exception)
        {
            error = "combat_start_failed";
        }
        try { Stop(); }
        catch (Exception)
        {
            error = "combat_cleanup_unconfirmed";
        }
        return false;
    }

    public bool UpdateTarget(ulong targetID, out string error)
    {
        error = string.Empty;
        if (!IsPrepared || outputRotation is not { } provider)
        {
            error = "combat_not_prepared";
            return false;
        }
        if (!TryValidateControl(out error)) return false;
        try
        {
            var waitingForRsrTarget = provider == CombatRotationProvider.RotationSolverReborn &&
                (targetID == 0 || DService.Instance().ObjectTable.SearchByID(targetID) is not IBattleNPC
                    { IsTargetable: true, IsDead: false, CurrentHp: > 0, NameID: > 0 });
            if (waitingForRsrTarget)
            {
                if (!StopRotation())
                {
                    error = "rotation_stop_unconfirmed";
                    return false;
                }
                IsWaitingForTarget = true;
                if (!UpdateOutputTransition(outputDrainPending && (hasQueuedActions?.InvokeFunc() ?? true)))
                {
                    error = "combat_output_transition_timeout";
                    return false;
                }
                return true;
            }
            IsWaitingForTarget = false;
            if (BeginRotationCombat(targetID)) return true;
            error = "combat_start_unconfirmed";
            return false;
        }
        catch (Exception)
        {
            error = "combat_target_update_failed";
            return false;
        }
    }

    public bool TryStart(CombatRotationProvider provider, out string error, ulong targetID = 0)
    {
        if (!Prepare(provider, out error)) return false;
        if (targetID == 0 && TargetManager.Target is IBattleNPC
            { IsTargetable: true, IsDead: false, CurrentHp: > 0 } target)
            targetID = target.GameObjectID;
        return UpdateTarget(targetID, out error);
    }

    public bool TryValidateControl(out string error)
    {
        error = GetRotationDependencyFailure(out var loaded) ?? GetBossModFailure() ?? string.Empty;
        if (error.Length > 0) return false;
        if (outputRotation is { } expected && loaded != expected)
        {
            error = "rotation_provider_changed";
            return false;
        }
        try
        {
            if (outputCaptured && !ValidateOutput())
                error = "combat_output_ownership_changed";
            else if (movementCaptured &&
                     (!TryReadMovementPaused(out var paused) || paused != appliedMovementPaused))
                error = "combat_movement_ownership_changed";
            else if (bossModStarted && (!TryReadBossModAIEnabled(out var enabled) || !enabled))
                error = "bossmod_ai_ownership_changed";
            else if (rotation == CombatRotationProvider.PromeRotation &&
                     (!TryReadPromeRotationRunning(out var running) || !running))
                error = "rotation_output_ownership_changed";
            else if (rotation == CombatRotationProvider.RotationSolverReborn &&
                     (!TryReadRsrRunning(out var rsrRunning) || !rsrRunning &&
                         DService.Instance().ObjectTable.SearchByID(rsrTargetID) is IBattleNPC
                             { IsTargetable: true, IsDead: false, CurrentHp: > 0 }))
                error = "rotation_output_ownership_changed";
        }
        catch
        {
            error = "combat_ownership_probe_failed";
        }
        return error.Length == 0;
    }

    public bool Start(ulong targetID = 0) =>
        UsesRsr ? BeginRotationCombat(targetID) : StartCombat(targetID);

    private bool StartCombat(ulong targetID)
    {
        if (!HasBossMod()) return false;
        if (transformationActive) return true;
        if (!StartRotation(targetID)) return false;
        StartBossMod();
        return bossModStarted;
    }

    public bool StartRotation(ulong targetID = 0, CombatRotationProvider? requested = null)
    {
        var loaded = GetLoadedRotation(DService.Instance().PI.InstalledPlugins, out _);
        var provider = requested ?? rotation ?? outputRotation ?? loaded;
        if (provider is null || provider != loaded || rotation is { } active && active != provider ||
            GetRotationProviderFailure(provider.Value) is not null) return false;

        switch (provider)
        {
            case CombatRotationProvider.PromeRotation:
                if (rotation == provider && TryReadPromeRotationRunning(out var running) && running) return true;
                if (rotation == null && !CanStartRotation(provider)) return false;
                rotation = provider;
                if (!TryInvokePromeRotation("PromeRotation.IPC.Start") ||
                    !TryReadPromeRotationRunning(out running) || !running) return false;
                ChatManager.Instance().SendMessage("/pr autopull on");
                return true;

            case CombatRotationProvider.AEAssist:
                if (rotation == provider) return true;
                if (!CanStartRotation(provider)) return false;
                rotation = provider;
                ChatManager.Instance().SendMessage("/aestop off");
                ChatManager.Instance().SendMessage("/aeTargetSelector on");
                ChatManager.Instance().SendMessage("/aepull on");
                return true;

            case CombatRotationProvider.RotationSolverReborn:
                return StartRsr(targetID);

            default:
                return false;
        }
    }

    public static bool CanStartRotation(CombatRotationProvider? provider) => GetRotationStartFailure(provider) is null;

    public static string? GetRotationStartFailure(CombatRotationProvider? provider)
    {
        var loaded = GetLoadedRotation(DService.Instance().PI.InstalledPlugins, out var conflict);
        if (conflict) return "rotation_conflict";
        if (loaded is null) return "rotation_unavailable";
        if (loaded != provider) return "rotation_provider_changed";
        if (!TryReadPromeRotationRunningIfLoaded(out var promeRunning))
            return "rotation_ipc_unavailable:PromeRotation.IPC.IsRunning";
        if (promeRunning) return "rotation_output_active";
        if (!TryReadRsrRunning(out var rsrRunning)) return $"rotation_ipc_unavailable:{RSR_ACTIVE}";
        return rsrRunning ? "rotation_output_active" : null;
    }

    private void StartBossMod(bool keepBossModAI = false)
    {
        if (!bossModStarted && PluginDependencies.IsBossModRebornEnabled())
        {
            var hasManager = TryReadBossModAIManager(out var manager, out var behaviour, out var masterSlot);
            var alreadyEnabled = hasManager && behaviour!.GetValue(manager) is not null;
            previousBossModAIEnabled = alreadyEnabled || keepBossModAI;
            previousBossModMasterSlot = alreadyEnabled && masterSlot is not null
                ? (int?)masterSlot.GetValue(manager) : null;
            if (!alreadyEnabled)
            {
                var outputPreset = outputCaptured && getActivePreset is { HasFunction: true }
                    ? getActivePreset.InvokeFunc() : null;
                outputClearedByAI = outputCaptured && outputPreset is not null &&
                                    (outputPreset == rotationPresetName || outputPreset == transformationPresetName);
                ChatManager.Instance().SendMessage("/bmrai on");
                if (outputCaptured && outputPreset is not null &&
                    (outputPreset == rotationPresetName || outputPreset == transformationPresetName) &&
                    !SetOutputPreset(outputPreset))
                    throw new InvalidOperationException("BossMod cleared the automation output preset during AI startup.");
                outputClearedByAI = false;
            }
            if (hasManager && masterSlot is not null && (int?)masterSlot.GetValue(manager) != 0)
                masterSlot.SetValue(manager, 0);
            bossModStarted = true;
        }
    }

    public void Stop()
    {
        IsWaitingForTarget = false;
        var ownedOutputBeforeStop = outputClearedByAI;
        if (outputCaptured)
        {
            try
            {
                var current = getActivePreset is { HasFunction: true } ? getActivePreset.InvokeFunc() : null;
                ownedOutputBeforeStop |= current is not null &&
                                         (current == rotationPresetName || current == transformationPresetName);
            }
            catch (Exception)
            {
            }
        }
        RestoreMovement();
        if (IsActive)
        {
            AutoAttackCommand.Disable();
        }

        var rotationStopped = StopRotation();

        if (bossModStarted)
        {
            if (IsPluginEnabled(BossModIPC.REBORN_INTERNAL_NAME))
            {
                if (previousBossModAIEnabled)
                {
                    if (previousBossModMasterSlot is { } savedSlot && savedSlot != 0 &&
                        TryReadBossModAIManager(out var manager, out var behaviour, out var masterSlot) &&
                        behaviour!.GetValue(manager) is not null)
                        masterSlot?.SetValue(manager, savedSlot);
                }
                else
                {
                    ChatManager.Instance().SendMessage("/bmrai off");
                }
            }
            bossModStarted = false;
            previousBossModAIEnabled = false;
            previousBossModMasterSlot = null;
        }
        RestoreOutput(ownedOutputBeforeStop);
        if (!rotationStopped)
            throw new InvalidOperationException("The selected rotation plugin did not confirm that automation output stopped.");
    }

    private bool StopRotation()
    {
        switch (rotation)
        {
            case CombatRotationProvider.PromeRotation:
                if (IsPluginEnabled(PROME_ROTATION_PLUGIN) &&
                    (!TryInvokePromeRotation("PromeRotation.IPC.Stop") ||
                     !TryReadPromeRotationRunning(out var running) || running)) return false;
                if (IsPluginEnabled(PROME_ROTATION_PLUGIN))
                    ChatManager.Instance().SendMessage("/pr autopull off");
                break;

            case CombatRotationProvider.AEAssist:
                if (IsPluginEnabled(AE_ASSIST_PLUGIN))
                {
                    ChatManager.Instance().SendMessage("/aepull off");
                    ChatManager.Instance().SendMessage("/aeTargetSelector off");
                    ChatManager.Instance().SendMessage("/aestop on");
                }
                break;

            case CombatRotationProvider.RotationSolverReborn:
                if (!StopRsr()) return false;
                break;
        }

        rotation = null;
        return true;
    }

    public bool BeginRotationCombat(ulong targetID = 0)
    {
        try
        {
            if (!PrepareOutput() || rotationPresetName is not { } name || !SetOutputPreset(name) ||
                !SetMovementPaused(false)) return false;
            transformationActive = false;
            if (!UpdateOutputTransition(outputDrainPending && (hasQueuedActions?.InvokeFunc() ?? true))) return false;
            if (IsOutputTransitionPending)
            {
                if (!StopRotation()) return false;
                StartBossMod();
                return true;
            }
            outputDrainPending = false;
            return StartCombat(targetID);
        }
        catch
        {
            return false;
        }
    }

    public bool BeginTransformation(bool transformed = false)
    {
        try
        {
            if (!PrepareOutput() || rotationPresetName is not { } idleName ||
                transformationPresetName is not { } name || !SetMovementPaused(false))
                return false;
            var usedAEAssist = rotation == CombatRotationProvider.AEAssist;
            if (!StopRotation() || usedAEAssist) return false;
            AutoAttackCommand.Disable();
            if (!CanStartRotation(SelectedRotation)) return false;
            if (!transformed || !transformationActive)
            {
                if (!SetOutputPreset(idleName) ||
                    !UpdateOutputTransition(hasQueuedActions?.InvokeFunc() ?? true)) return false;
                transformationActive = false;
                if (IsOutputTransitionPending)
                {
                    StartBossMod();
                    return true;
                }
            }
            if (transformed && !SetOutputPreset(name)) return false;
            transformationActive = transformed;
            outputDrainPending = false;
            StartBossMod();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool EndTransformation()
    {
        if (!outputCaptured) return true;
        try
        {
            if (!ValidateOutput() || rotationPresetName is not { } name || !SetOutputPreset(name)) return false;
            transformationActive = false;
            outputDrainPending = true;
            return UpdateOutputTransition(hasQueuedActions?.InvokeFunc() ?? true);
        }
        catch
        {
            return false;
        }
    }

    public bool PauseCombat()
    {
        if (!outputCaptured)
        {
            Stop();
            return true;
        }
        if (!StopRotation()) return false;
        AutoAttackCommand.Disable();
        return EndTransformation();
    }

    private bool UpdateOutputTransition(bool pending)
    {
        IsOutputTransitionPending = pending;
        if (!pending)
        {
            outputTransitionStarted = 0;
            return true;
        }
        var now = Environment.TickCount64;
        if (outputTransitionStarted == 0) outputTransitionStarted = now;
        return now - outputTransitionStarted <= 10_000;
    }

    private bool PrepareOutput()
    {
        if (outputCaptured) return ValidateOutput();
        if (!HasBossMod()) return false;
        var provider = SelectedRotation;
        if (rotation == null && !CanStartRotation(provider)) return false;
        var pluginInterface = DService.Instance().PI;
        getPreset ??= pluginInterface.GetIpcSubscriber<string, string?>("BossMod.Presets.Get");
        createPreset ??= pluginInterface.GetIpcSubscriber<string, bool, bool>("BossMod.Presets.Create");
        deletePreset ??= pluginInterface.GetIpcSubscriber<string, bool>("BossMod.Presets.Delete");
        getActivePreset ??= pluginInterface.GetIpcSubscriber<string?>("BossMod.Presets.GetActive");
        setActivePreset ??= pluginInterface.GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive");
        clearActivePreset ??= pluginInterface.GetIpcSubscriber<bool>("BossMod.Presets.ClearActive");
        getForceDisabled ??= pluginInterface.GetIpcSubscriber<bool>("BossMod.Presets.GetForceDisabled");
        setForceDisabled ??= pluginInterface.GetIpcSubscriber<bool>("BossMod.Presets.SetForceDisabled");
        getActivePresets ??= pluginInterface.GetIpcSubscriber<List<string>>("BossMod.Presets.GetActiveList");
        setActivePresets ??= pluginInterface.GetIpcSubscriber<List<string>, bool>("BossMod.Presets.SetActiveList");
        hasQueuedActions ??= pluginInterface.GetIpcSubscriber<bool>("BossMod.Rotation.ActionQueue.HasEntries");
        if (!getPreset.HasFunction || !createPreset.HasFunction || !deletePreset.HasFunction ||
            !getActivePreset.HasFunction || !setActivePreset.HasFunction || !clearActivePreset.HasFunction ||
            !getForceDisabled.HasFunction || !hasQueuedActions.HasFunction ||
            getActivePresets.HasFunction != setActivePresets.HasFunction ||
            !TryReadAIFlag("ForbidActions", out previousForbidActions)) return false;

        previousForceDisabled = getForceDisabled.InvokeFunc();
        previousPresetName = previousForceDisabled ? null : getActivePreset.InvokeFunc();
        previousPresetNames = !previousForceDisabled && getActivePresets.HasFunction
            ? getActivePresets.InvokeFunc().ToList() : null;
        var suffix = Guid.NewGuid().ToString("N");
        rotationPresetName = $"OmniAutoDeepDungeon.Rotation.{suffix}";
        transformationPresetName = $"OmniAutoDeepDungeon.Transformation.{suffix}";
        outputRotation = provider;
        outputCaptured = true;
        foreach (var (name, transform) in new[] { (rotationPresetName, false), (transformationPresetName, true) })
        {
            var created = createPreset.InvokeFunc(CreateOutputPreset(name, transform).ToString(Formatting.None), false);
            if (transform) transformationPresetCreated = created;
            else rotationPresetCreated = created;
            if (!created || !MatchesOutputPreset(name, transform))
            {
                RestoreOutput();
                return false;
            }
        }
        outputPresetsVerified = true;
        configuration ??= pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration");
        var response = configuration.InvokeFunc(["AIConfig", "ForbidActions", bool.TrueString], false);
        forbidActionsApplied = response is { Count: 0 } &&
                               TryReadAIFlag("ForbidActions", out var applied) && applied;
        forbidActionsAppliedAt = forbidActionsApplied ? Environment.TickCount64 : 0;
        if (!forbidActionsApplied ||
            !SetOutputPreset(rotationPresetName))
        {
            RestoreOutput();
            return false;
        }
        outputDrainPending = true;
        return true;
    }

    private bool ValidateOutput()
    {
        if (!HasBossMod() || getActivePreset is not { HasFunction: true } ||
            !TryReadAIFlag("ForbidActions", out var forbidden) || !forbidden) return false;
        var current = getActivePreset.InvokeFunc();
        if (current != rotationPresetName && current != transformationPresetName)
        {
            var expected = transformationActive ? transformationPresetName : rotationPresetName;
            if (!previousBossModAIEnabled || previousForbidActions || expected is null ||
                Environment.TickCount64 - forbidActionsAppliedAt > 1_000 || !SetOutputPreset(expected))
                return false;
            current = expected;
        }
        if (previousPresetNames is not null)
        {
            if (getActivePresets is not { HasFunction: true }) return false;
            var names = getActivePresets.InvokeFunc();
            if (names is not { Count: 1 } || names[0] != current) return false;
        }
        return MatchesOutputPreset(current, current == transformationPresetName);
    }

    private bool SetOutputPreset(string name)
    {
        if (getActivePreset is not { HasFunction: true } || setActivePreset is not { HasFunction: true })
            return false;
        if (getActivePreset.InvokeFunc() == name) return true;
        if (previousPresetNames is not null)
        {
            if (setActivePresets is not { HasFunction: true } || getActivePresets is not { HasFunction: true } ||
                !setActivePresets.InvokeFunc([name])) return false;
            var names = getActivePresets.InvokeFunc();
            return names is { Count: 1 } && names[0] == name && getActivePreset.InvokeFunc() == name;
        }
        return setActivePreset.InvokeFunc(name) && getActivePreset.InvokeFunc() == name;
    }

    private bool MatchesOutputPreset(string? name, bool transform)
    {
        if (string.IsNullOrEmpty(name) || getPreset is not { HasFunction: true } ||
            getPreset.InvokeFunc(name) is not { } json) return false;
        var preset = JObject.Parse(json);
        return preset.Value<string>("Name") == name &&
               JToken.DeepEquals(preset["Modules"], CreateOutputPreset(name, transform)["Modules"]);
    }

    private static JObject CreateOutputPreset(string name, bool transform) => new()
    {
        ["Name"] = name,
        ["Modules"] = transform ? new JObject
        {
            ["BossMod.Autorotation.xan.DeepDungeonAI"] = new JArray(
                new JObject { ["Track"] = "Potion", ["Option"] = "Disabled" },
                new JObject { ["Track"] = "Kite enemies", ["Option"] = "Disabled" })
        } : new JObject()
    };

    private void RestoreOutput(bool allowClearedPreset = false)
    {
        if (!outputCaptured) return;
        var canRestore = false;
        try
        {
            canRestore = PluginDependencies.IsBossModRebornEnabled();
            if (!canRestore)
                return;

            var current = getActivePreset is { HasFunction: true } ? getActivePreset.InvokeFunc() : null;
            if (current == rotationPresetName || current == transformationPresetName || (allowClearedPreset && current == null))
            {
                if (previousForceDisabled && setForceDisabled is { HasFunction: true })
                    setForceDisabled.InvokeFunc();
                else if (previousPresetNames is not null && setActivePresets is { HasFunction: true } &&
                         getActivePresets is { HasFunction: true })
                    setActivePresets.InvokeFunc(previousPresetNames);
                else if (previousPresetName is { Length: > 0 } && setActivePreset is { HasFunction: true })
                    setActivePreset.InvokeFunc(previousPresetName);
                else if (clearActivePreset is { HasFunction: true })
                    clearActivePreset.InvokeFunc();
            }
            if (forbidActionsApplied && TryReadAIFlag("ForbidActions", out var currentForbidden) && currentForbidden &&
                configuration is { HasFunction: true })
            {
                configuration.InvokeFunc(["AIConfig", "ForbidActions", previousForbidActions.ToString()], false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            if (canRestore)
            {
                DeleteOutputPreset(rotationPresetName, false, rotationPresetCreated);
                DeleteOutputPreset(transformationPresetName, true, transformationPresetCreated);
            }
            outputCaptured = false;
            outputRotation = null;
            transformationActive = false;
            IsOutputTransitionPending = false;
            outputTransitionStarted = 0;
            outputDrainPending = false;
            rotationPresetCreated = false;
            transformationPresetCreated = false;
            outputPresetsVerified = false;
            outputClearedByAI = false;
            forbidActionsApplied = false;
            forbidActionsAppliedAt = 0;
            previousPresetName = null;
            previousPresetNames = null;
            previousForceDisabled = false;
            rotationPresetName = null;
            transformationPresetName = null;
        }
    }

    private void DeleteOutputPreset(string? name, bool transform, bool created)
    {
        if (name is null || !created) return;
        try
        {
            if (getPreset is not { HasFunction: true } || deletePreset is not { HasFunction: true }) return;
            if (getPreset.InvokeFunc(name) == null) return;
            if (!outputPresetsVerified || MatchesOutputPreset(name, transform))
                deletePreset.InvokeFunc(name);
        }
        catch (Exception)
        {
        }
    }

    private bool TryReadAIFlag(string fieldName, out bool value)
    {
        value = false;
        configuration ??= DService.Instance().PI.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration");
        if (!configuration.HasFunction) return false;
        var values = configuration.InvokeFunc(["AIConfig", fieldName], false);
        return values is { Count: 1 } && bool.TryParse(values[0], out value);
    }

    public string? GetRotationStartFailure() => GetRotationStartFailure(SelectedRotation);

    public static string? GetRotationDependencyFailure(out CombatRotationProvider? provider)
    {
        provider = GetLoadedRotation(DService.Instance().PI.InstalledPlugins, out var conflict);
        if (conflict) return "rotation_conflict";
        return provider is { } loaded ? GetRotationProviderFailure(loaded) : "rotation_unavailable";
    }

    private static string? GetRotationProviderFailure(CombatRotationProvider provider) => provider switch
    {
        CombatRotationProvider.PromeRotation => GetPromeRotationFailure(),
        CombatRotationProvider.AEAssist => GetAEAssistFailure(),
        CombatRotationProvider.RotationSolverReborn => GetRsrFailure(),
        _ => "rotation_unavailable"
    };

    private bool StartRsr(ulong targetID)
    {
        var services = DService.Instance();
        if (targetID == 0 || services.Condition.IsBetweenAreas || services.Condition.IsOccupiedInEvent ||
            services.Condition[ConditionFlag.Unconscious] || GameState.IsInPVPArea ||
            services.ObjectTable.SearchByID(targetID) is not IBattleNPC { IsTargetable: true, IsDead: false, CurrentHp: > 0, NameID: > 0 } target ||
            rotation == null && !CanStartRotation(CombatRotationProvider.RotationSolverReborn))
            return false;

        var pi = services.PI;
        if (rotation != null && (rsrTargetID != targetID || TargetManager.Target?.GameObjectID != targetID) &&
            (!StopRotation() || !CanStartRotation(CombatRotationProvider.RotationSolverReborn))) return false;

        if (TargetManager.Target?.GameObjectID != targetID)
        {
            TargetManager.Target = target;
            if (TargetManager.Target?.GameObjectID != targetID) return false;
        }

        rotation = CombatRotationProvider.RotationSolverReborn;
        rsrTargetID = targetID;
        if (rsrPriorityNameID != target.NameID)
        {
            if (rsrPriorityNameID != 0)
            {
                pi.GetIpcSubscriber<uint, object>(RSR_REMOVE_PRIORITY).InvokeAction(rsrPriorityNameID);
                rsrPriorityNameID = 0;
            }
            pi.GetIpcSubscriber<uint, object>(RSR_ADD_PRIORITY).InvokeAction(target.NameID);
            rsrPriorityNameID = target.NameID;
        }
        if (!TryReadRsrRunning(out var running)) return false;
        if (running) return true;
        pi.GetIpcSubscriber<byte, object>(RSR_MODE).InvokeAction(RSR_MANUAL);
        return TryReadRsrRunning(out running) && running;
    }

    private bool StopRsr()
    {
        try
        {
            if (IsPluginEnabled(RSR_PLUGIN))
            {
                var pi = DService.Instance().PI;
                pi.GetIpcSubscriber<byte, object>(RSR_MODE).InvokeAction(RSR_OFF);
                if (rsrPriorityNameID != 0)
                {
                    pi.GetIpcSubscriber<uint, object>(RSR_REMOVE_PRIORITY).InvokeAction(rsrPriorityNameID);
                    rsrPriorityNameID = 0;
                }
                if (!TryReadRsrRunning(out var active) || active) return false;
            }
            rsrPriorityNameID = 0;
            rsrTargetID = 0;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? GetRsrFailure()
    {
        if (!IsPluginEnabled(RSR_PLUGIN)) return "rsr_unavailable";
        var pi = DService.Instance().PI;
        if (!pi.GetIpcSubscriber<byte, object>(RSR_MODE).HasAction) return $"rotation_ipc_unavailable:{RSR_MODE}";
        if (!pi.GetIpcSubscriber<uint, object>(RSR_ADD_PRIORITY).HasAction) return $"rotation_ipc_unavailable:{RSR_ADD_PRIORITY}";
        if (!pi.GetIpcSubscriber<uint, object>(RSR_REMOVE_PRIORITY).HasAction) return $"rotation_ipc_unavailable:{RSR_REMOVE_PRIORITY}";
        if (!pi.GetIpcSubscriber<bool>(RSR_ACTIVE).HasFunction) return $"rotation_ipc_unavailable:{RSR_ACTIVE}";
        return null;
    }

    public static string? GetRsrDutyOverridesFailure()
    {
        var pi = DService.Instance().PI;
        const string autoDuty = "RotationSolverReborn.AutodutyChangeOperatingModeWithOverrides";
        const string mode = "RotationSolverReborn.ChangeOperatingModeWithOverrides";
        if (!pi.GetIpcSubscriber<byte, int, byte, byte, byte, byte, object>(autoDuty).HasAction)
            return $"rotation_ipc_unavailable:{autoDuty}";
        if (!pi.GetIpcSubscriber<byte, byte, byte, byte, byte, object>(mode).HasAction)
            return $"rotation_ipc_unavailable:{mode}";
        return null;
    }

    public static bool StopDelegatedRsr()
    {
        try
        {
            if (!TryReadRsrRunning(out var active)) return false;
            if (!active) return true;
            DService.Instance().PI.GetIpcSubscriber<byte, object>(RSR_MODE).InvokeAction(RSR_OFF);
            return TryReadRsrRunning(out active) && !active;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool TryReadRsrRunning(out bool running)
    {
        running = false;
        if (!IsPluginEnabled(RSR_PLUGIN)) return true;
        try
        {
            var subscriber = DService.Instance().PI.GetIpcSubscriber<bool>(RSR_ACTIVE);
            if (!subscriber.HasFunction) return false;
            running = subscriber.InvokeFunc();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? GetPromeRotationFailure()
    {
        if (!IsPluginEnabled(PROME_ROTATION_PLUGIN)) return "prome_unavailable";
        var name = "PromeRotation.IPC.Start";
        try
        {
            var pluginInterface = DService.Instance().PI;
            if (!pluginInterface.GetIpcSubscriber<bool>(name).HasFunction) return $"rotation_ipc_unavailable:{name}";
            name = "PromeRotation.IPC.Stop";
            if (!pluginInterface.GetIpcSubscriber<bool>(name).HasFunction) return $"rotation_ipc_unavailable:{name}";
            name = "PromeRotation.IPC.IsRunning";
            if (!pluginInterface.GetIpcSubscriber<bool>(name).HasFunction) return $"rotation_ipc_unavailable:{name}";
            name = "PromeRotation.IPC.GetCurrentAcrName";
            var currentACR = pluginInterface.GetIpcSubscriber<string>(name);
            if (!currentACR.HasFunction) return $"rotation_ipc_unavailable:{name}";
            return string.IsNullOrWhiteSpace(currentACR.InvokeFunc()) ? "prome_acr_unavailable" : null;
        }
        catch
        {
            return $"rotation_ipc_unavailable:{name}";
        }
    }

    private static string? GetAEAssistFailure()
    {
        if (!IsPluginEnabled(AE_ASSIST_PLUGIN)) return "aeassist_unavailable";
        try
        {
            var commands = DService.Instance().Command.Commands;
            if (!commands.ContainsKey("/aestop")) return "aeassist_command_unavailable:/aestop";
            if (!commands.ContainsKey("/aeTargetSelector")) return "aeassist_command_unavailable:/aeTargetSelector";
            if (!commands.ContainsKey("/aepull")) return "aeassist_command_unavailable:/aepull";
            return null;
        }
        catch
        {
            return "aeassist_probe_failed";
        }
    }

    public static bool TryReadBossModAIEnabled(out bool enabled)
    {
        enabled = false;
        if (!IsPluginEnabled(BossModIPC.REBORN_INTERNAL_NAME)) return true;
        if (!TryReadBossModAIManager(out var manager, out var behaviour, out _))
            return false;
        enabled = behaviour!.GetValue(manager) is not null;
        return true;
    }

    private static bool TryReadBossModAIManager(out object? manager, out FieldInfo? behaviour, out FieldInfo? masterSlot)
    {
        manager = null;
        behaviour = null;
        masterSlot = null;
        // Reborn 的开关是当前 AI 行为，不是持久配置项。
        if (!DService.Instance().Command.Commands.TryGetValue("/bmrai", out var command) ||
            command.Handler.Target is not { } target || target.GetType().FullName != "BossMod.AI.AIManager" ||
            target.GetType().GetField("Beh") is not { } behField ||
            behField.FieldType.FullName != "BossMod.AI.AIBehaviour")
            return false;
        manager = target;
        behaviour = behField;
        var slotField = target.GetType().GetField("MasterSlot");
        if (slotField?.FieldType == typeof(int))
            masterSlot = slotField;
        return true;
    }

    public static bool TryReadPromeRotationRunningIfLoaded(out bool running)
    {
        running = false;
        return !IsPluginEnabled(PROME_ROTATION_PLUGIN) || TryReadPromeRotationRunning(out running);
    }

    public string? GetDeepDungeonReadinessFailure()
    {
        if (GetRotationDependencyFailure(out var provider) is { } failure) return failure;
        var ownedProvider = rotation ?? outputRotation;
        if (ownedProvider is not null && provider != ownedProvider) return "rotation_provider_changed";
        return GetRotationStartFailure(provider) ?? GetBossModFailure() ?? GetDeepDungeonOutputFailure();
    }

    private static string? GetDeepDungeonOutputFailure()
    {
        try
        {
            var pluginInterface = DService.Instance().PI;
            var config = pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration");
            var forceDisabled = pluginInterface.GetIpcSubscriber<bool>("BossMod.Presets.GetForceDisabled");
            var activePresets = pluginInterface.GetIpcSubscriber<List<string>>("BossMod.Presets.GetActiveList");
            var changePresets = pluginInterface.GetIpcSubscriber<List<string>, bool>("BossMod.Presets.SetActiveList");
            if (!pluginInterface.GetIpcSubscriber<string, string?>("BossMod.Presets.Get").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Presets.Get";
            if (!pluginInterface.GetIpcSubscriber<string, bool, bool>("BossMod.Presets.Create").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Presets.Create";
            if (!pluginInterface.GetIpcSubscriber<string, bool>("BossMod.Presets.Delete").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Presets.Delete";
            if (!pluginInterface.GetIpcSubscriber<string?>("BossMod.Presets.GetActive").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Presets.GetActive";
            if (!pluginInterface.GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Presets.SetActive";
            if (!pluginInterface.GetIpcSubscriber<bool>("BossMod.Presets.ClearActive").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Presets.ClearActive";
            if (!pluginInterface.GetIpcSubscriber<bool>("BossMod.Rotation.ActionQueue.HasEntries").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Rotation.ActionQueue.HasEntries";
            if (!forceDisabled.HasFunction) return "bossmod_ipc_unavailable:BossMod.Presets.GetForceDisabled";
            if (!config.HasFunction) return "bossmod_ipc_unavailable:BossMod.Configuration";
            if (activePresets.HasFunction != changePresets.HasFunction)
                return activePresets.HasFunction ? "bossmod_ipc_unavailable:BossMod.Presets.SetActiveList"
                    : "bossmod_ipc_unavailable:BossMod.Presets.GetActiveList";
            var values = config.InvokeFunc(["AIConfig", "ForbidActions"], false);
            return values is { Count: 1 } && bool.TryParse(values[0], out _)
                ? null : "bossmod_ipc_unavailable:BossMod.Configuration";
        }
        catch
        {
            return "bossmod_probe_failed";
        }
    }

    public bool PrepareDeepDungeonOutput()
    {
        try
        {
            return PrepareOutput();
        }
        catch
        {
            return false;
        }
    }

    public static bool HasBossMod() => GetBossModFailure() is null;

    public static string? GetBossModFailure()
    {
        if (!PluginDependencies.IsBossModRebornEnabled())
            return PluginDependencies.IsOriginalBossModEnabled(DService.Instance().PI.InstalledPlugins)
                ? "bossmod_original_enabled" : "combat_unavailable";

        try
        {
            var pluginInterface = DService.Instance().PI;
            if (!pluginInterface.GetIpcSubscriber<bool, bool>("BossMod.AI.PauseMovement").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.AI.PauseMovement";
            if (!pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Configuration";
            if (!pluginInterface.GetIpcSubscriber<int>("BossMod.Hints.ForbiddenZonesCount").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Hints.ForbiddenZonesCount";
            if (!pluginInterface.GetIpcSubscriber<Vector3, Vector3, bool>("BossMod.Hints.IsDashSafe").HasFunction)
                return "bossmod_ipc_unavailable:BossMod.Hints.IsDashSafe";
            return null;
        }
        catch
        {
            return "bossmod_probe_failed";
        }
    }

    public bool SetMovementPaused(bool paused)
    {
        if (!HasBossMod())
            return false;

        try
        {
            pauseMovement ??= DService.Instance().PI.GetIpcSubscriber<bool, bool>("BossMod.AI.PauseMovement");
            if (!pauseMovement.HasFunction || !TryReadMovementPaused(out var current))
                return false;
            if (movementCaptured && current != appliedMovementPaused)
            {
                movementCaptured = false;
                return false;
            }
            if (current == paused)
                return true;

            pauseMovement.InvokeFunc(paused);
            if (!movementCaptured)
                previousMovementPaused = current;
            movementCaptured = true;
            appliedMovementPaused = paused;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetDanger(out bool danger)
    {
        danger = true;
        if (!HasBossMod())
            return false;

        try
        {
            forbiddenZones ??= DService.Instance().PI.GetIpcSubscriber<int>("BossMod.Hints.ForbiddenZonesCount");
            if (!forbiddenZones.HasFunction)
                return false;

            var count = forbiddenZones.InvokeFunc();
            if (count < 0)
                return false;
            danger = false;
            if (count > 0)
            {
                if (DService.Instance().ObjectTable.LocalPlayer is not { } player || !IsFinite(player.Position))
                    return false;
                dashSafety ??= DService.Instance().PI.GetIpcSubscriber<Vector3, Vector3, bool>("BossMod.Hints.IsDashSafe");
                if (!dashSafety.HasFunction) return false;
                danger = !dashSafety.InvokeFunc(player.Position, player.Position);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryCheckPosition(Vector3 from, Vector3 to, out bool safe, bool isDash = false)
    {
        safe = false;
        if (!IsFinite(from) || !IsFinite(to) || !HasBossMod())
            return false;

        try
        {
            forbiddenZones ??= DService.Instance().PI.GetIpcSubscriber<int>("BossMod.Hints.ForbiddenZonesCount");
            if (!forbiddenZones.HasFunction) return false;
            var count = forbiddenZones.InvokeFunc();
            if (count < 0) return false;
            if (count == 0 && !isDash)
            {
                safe = true;
                return true;
            }
            dashSafety ??= DService.Instance().PI.GetIpcSubscriber<Vector3, Vector3, bool>("BossMod.Hints.IsDashSafe");
            if (!dashSafety.HasFunction)
                return false;

            safe = dashSafety.InvokeFunc(from, to);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryReadMovementPaused(out bool paused)
    {
        paused = false;
        configuration ??= DService.Instance().PI.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration");
        if (!configuration.HasFunction)
            return false;

        var values = configuration.InvokeFunc(["AIConfig", "ForbidMovement"], false);
        return values is { Count: 1 } && bool.TryParse(values[0], out paused);
    }

    private void RestoreMovement()
    {
        if (!movementCaptured)
            return;

        try
        {
            if (!PluginDependencies.IsBossModRebornEnabled() || pauseMovement is not { HasFunction: true } ||
                !TryReadMovementPaused(out var current))
            {
                return;
            }
            if (current == appliedMovementPaused)
                pauseMovement.InvokeFunc(previousMovementPaused);
        }
        catch (Exception)
        {
        }
        finally
        {
            movementCaptured = false;
        }
    }

    private static bool IsFinite(Vector3 position) =>
        float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);

    private static bool IsPluginEnabled(string internalName)
    {
        try
        {
            return DService.Instance().PI.InstalledPlugins.Any(
                plugin => plugin.InternalName == internalName && plugin.IsLoaded);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryInvokePromeRotation(string ipcName)
    {
        try
        {
            return DService.Instance().PI.GetIpcSubscriber<bool>(ipcName).InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadPromeRotationRunning(out bool running)
    {
        running = false;
        try
        {
            var subscriber = DService.Instance().PI.GetIpcSubscriber<bool>("PromeRotation.IPC.IsRunning");
            if (!subscriber.HasFunction) return false;
            running = subscriber.InvokeFunc();
            return true;
        }
        catch
        {
            return false;
        }
    }

    #region 常量

    private const string RSR_MODE = "RotationSolverReborn.ChangeOperatingMode";

    private const string RSR_ADD_PRIORITY = "RotationSolverReborn.AddPriorityNameID";

    private const string RSR_REMOVE_PRIORITY = "RotationSolverReborn.RemovePriorityNameID";

    // RotationSolverReborn 公开 IPC 的 StateCommandType 协议值。
    private const byte RSR_OFF = 0;

    private const byte RSR_MANUAL = 3;

    private const string RSR_ACTIVE = "RotationSolverReborn.AutorotationActive";

    #endregion
}
