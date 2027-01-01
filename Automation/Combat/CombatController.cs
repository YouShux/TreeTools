using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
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
    private long nextBossModAIRequestTick;
    private bool preBossModAICaptured;
    private bool previousBossModAIEnabled;
    private int? previousBossModMasterSlot;
    private ulong previousBossModFollowedID;

    private readonly BossModControlLease bossModLease = new();
    private ICallGateSubscriber<int>? forbiddenZonesReborn;
    private ICallGateSubscriber<int>? forbiddenZonesLegacy;
    private ICallGateSubscriber<Vector3, Vector3, bool>? dashSafetyReborn;
    private ICallGateSubscriber<Vector3, Vector3, bool>? dashSafetyLegacy;

    private string? rotationPresetName;
    private string? transformationPresetName;
    private bool previousForbidActions;
    private bool forbidActionsApplied;
    private long forbidActionsAppliedAt;
    private bool outputCaptured;
    private bool usesLegacyOutputPresets;
    private bool transformationActive;
    private bool outputDrainPending;
    private bool rotationPresetCreated;
    private bool transformationPresetCreated;
    private bool outputPresetsVerified;
    private bool outputClearedByAI;
    private bool promeTargetSelectorEnabled;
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
            if (PrepareOutput() &&
                (!usesLegacyOutputPresets || (rotationPresetName is { } name && bossModLease.TrySetActivePreset(name))) &&
                SetMovementPaused(false) &&
                UpdateOutputTransition(outputDrainPending && bossModLease.HasQueuedActions()))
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
                if (!UpdateOutputTransition(outputDrainPending && bossModLease.HasQueuedActions()))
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
            else if (!bossModLease.ValidateMovementOwnership())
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

    private bool StartCombat(ulong targetID, bool allowRunningPromeRotation = false)
    {
        if (!HasBossMod()) return false;
        if (transformationActive) return true;
        if (!StartRotationCore(targetID, null, allowRunningPromeRotation)) return false;
        StartBossMod();
        return bossModStarted;
    }

    public bool StartRotation(ulong targetID = 0, CombatRotationProvider? requested = null) =>
        StartRotationCore(targetID, requested, allowRunningPromeRotation: false);

    private bool StartRotationCore(ulong targetID, CombatRotationProvider? requested, bool allowRunningPromeRotation)
    {
        var loaded = GetLoadedRotation(DService.Instance().PI.InstalledPlugins, out _);
        var provider = requested ?? rotation ?? outputRotation ?? loaded;
        if (provider is null || provider != loaded || rotation is { } active && active != provider ||
            GetRotationProviderFailure(provider.Value) is not null) return false;

        switch (provider)
        {
            case CombatRotationProvider.PromeRotation:
                if (TryReadPromeRotationRunning(out var running) && running)
                {
                    if (rotation == provider) return true;
                    if (!outputCaptured || allowRunningPromeRotation)
                    {
                        rotation = provider;
                        EnablePromeRotationCombatCommands();
                        return true;
                    }
                }
                if (rotation == null && GetRotationStartFailure(provider, allowRunningPromeRotation) is not null) return false;
                rotation = provider;
                if (!TryInvokePromeRotation("PromeRotation.IPC.Start") ||
                    !TryReadPromeRotationRunning(out running) || !running) return false;
                EnablePromeRotationCombatCommands();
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

    public static string? GetRotationStartFailure(CombatRotationProvider? provider) =>
        GetRotationStartFailure(provider, allowRunningPromeRotation: false);

    private static string? GetRotationStartFailure(CombatRotationProvider? provider, bool allowRunningPromeRotation)
    {
        var loaded = GetLoadedRotation(DService.Instance().PI.InstalledPlugins, out var conflict);
        if (conflict) return "rotation_conflict";
        if (loaded is null) return "rotation_unavailable";
        if (loaded != provider) return "rotation_provider_changed";
        if (!TryReadPromeRotationRunningIfLoaded(out var promeRunning))
            return "rotation_ipc_unavailable:PromeRotation.IPC.IsRunning";
        if (promeRunning && !allowRunningPromeRotation && IsPromeRotationOutputActive()) return "rotation_output_active";
        if (!TryReadRsrRunning(out var rsrRunning)) return $"rotation_ipc_unavailable:{RSR_ACTIVE}";
        return rsrRunning ? "rotation_output_active" : null;
    }

    // PromeRotation.IPC.IsRunning 仅表示 ACR 总开关开启；实际输出需处于战斗中或选中战斗中敌对目标。
    private static bool IsPromeRotationOutputActive() =>
        DService.Instance().Condition[ConditionFlag.InCombat] ||
        TargetManager.Target is IBattleNPC { IsTargetable: true, IsDead: false, CurrentHp: > 0 } target &&
        target.StatusFlags.HasFlag(StatusFlags.InCombat);

    private void CaptureBossModAIStateIfNeeded()
    {
        if (bossModStarted || preBossModAICaptured || !PluginDependencies.IsBossModRebornEnabled())
            return;

        var pluginInterface = DService.Instance().PI;
        var aiIsEnabled = pluginInterface.GetIpcSubscriber<bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.IsEnabled");
        if (aiIsEnabled.HasFunction)
        {
            var aiGetFollowedID = pluginInterface.GetIpcSubscriber<ulong>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.GetFollowedID");
            var alreadyEnabled = aiIsEnabled.InvokeFunc();
            previousBossModAIEnabled = alreadyEnabled;
            previousBossModFollowedID = alreadyEnabled && aiGetFollowedID.HasFunction
                ? aiGetFollowedID.InvokeFunc() : 0ul;
            previousBossModMasterSlot = null;
            preBossModAICaptured = true;
            return;
        }

        if (!TryReadBossModAIManager(out var manager, out var behaviour, out var masterSlot))
            return;
        var legacyEnabled = behaviour!.GetValue(manager) is not null;
        previousBossModAIEnabled = legacyEnabled;
        previousBossModMasterSlot = legacyEnabled && masterSlot is not null
            ? (int?)masterSlot.GetValue(manager) : null;
        previousBossModFollowedID = 0;
        preBossModAICaptured = true;
    }

    private void StartBossMod(bool keepBossModAI = false)
    {
        if (!PluginDependencies.IsBossModRebornEnabled())
            return;

        var pluginInterface = DService.Instance().PI;
        var aiIsEnabled = pluginInterface.GetIpcSubscriber<bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.IsEnabled");
        var aiSetEnabled = pluginInterface.GetIpcSubscriber<bool, bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.SetEnabled");
        if (aiIsEnabled.HasFunction && aiSetEnabled.HasFunction)
        {
            var aiGetFollowedID = pluginInterface.GetIpcSubscriber<ulong>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.GetFollowedID");
            var aiFollow = pluginInterface.GetIpcSubscriber<ulong, bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.Follow");
            var currentlyEnabledV2 = aiIsEnabled.InvokeFunc();
            if (!bossModStarted)
            {
                if (preBossModAICaptured)
                {
                    previousBossModAIEnabled |= keepBossModAI;
                    preBossModAICaptured = false;
                }
                else
                {
                    previousBossModAIEnabled = currentlyEnabledV2 || keepBossModAI;
                    previousBossModFollowedID = currentlyEnabledV2 && aiGetFollowedID.HasFunction
                        ? aiGetFollowedID.InvokeFunc() : 0ul;
                    previousBossModMasterSlot = null;
                }
            }

            var localPlayerID = (ulong)(DService.Instance().ObjectTable.LocalPlayer?.EntityID ?? 0u);
            var needFollowSelf = localPlayerID != 0 && aiFollow.HasFunction &&
                                 (!currentlyEnabledV2 || (aiGetFollowedID.HasFunction && aiGetFollowedID.InvokeFunc() != localPlayerID));
            if (needFollowSelf)
            {
                if (!aiFollow.InvokeFunc(localPlayerID) && !currentlyEnabledV2)
                    aiSetEnabled.InvokeFunc(true);
            }
            else if (!currentlyEnabledV2)
            {
                aiSetEnabled.InvokeFunc(true);
            }

            bossModStarted = true;
            return;
        }

        var hasManager = TryReadBossModAIManager(out var manager, out var behaviour, out var masterSlot);
        var currentlyEnabled = hasManager && behaviour!.GetValue(manager) is not null;
        if (!bossModStarted)
        {
            if (preBossModAICaptured)
            {
                previousBossModAIEnabled |= keepBossModAI;
                preBossModAICaptured = false;
            }
            else
            {
                previousBossModAIEnabled = currentlyEnabled || keepBossModAI;
                previousBossModMasterSlot = currentlyEnabled && masterSlot is not null
                    ? (int?)masterSlot.GetValue(manager) : null;
                previousBossModFollowedID = 0;
            }
        }

        if (!currentlyEnabled)
        {
            var now = Environment.TickCount64;
            if (!bossModStarted || now >= nextBossModAIRequestTick)
            {
                var outputPreset = outputCaptured && usesLegacyOutputPresets ? bossModLease.GetActivePreset() : null;
                outputClearedByAI = outputCaptured && usesLegacyOutputPresets && outputPreset is not null &&
                                    (outputPreset == rotationPresetName || outputPreset == transformationPresetName);
                SendPluginCommand("/bmrai on");
                nextBossModAIRequestTick = now + 500;
                if (outputCaptured && usesLegacyOutputPresets && outputPreset is not null &&
                    (outputPreset == rotationPresetName || outputPreset == transformationPresetName) &&
                    !bossModLease.TrySetActivePreset(outputPreset))
                    throw new InvalidOperationException("BossMod cleared the automation output preset during AI startup.");
                outputClearedByAI = false;
            }
        }

        if (hasManager && masterSlot is not null && (int?)masterSlot.GetValue(manager) != 0)
            masterSlot.SetValue(manager, 0);
        bossModStarted = true;
    }

    public void Stop()
    {
        IsWaitingForTarget = false;
        var ownedOutputBeforeStop = outputClearedByAI;
        if (outputCaptured && usesLegacyOutputPresets)
        {
            try
            {
                var current = bossModLease.GetActivePreset();
                ownedOutputBeforeStop |= current is not null &&
                                         (current == rotationPresetName || current == transformationPresetName);
            }
            catch (Exception ex)
            {
                DLog.Debug("Failed to read active BossMod preset", ex);
            }
        }
        bossModLease.RestoreMovement();
        if (IsActive)
        {
            AutoAttackCommand.Disable();
        }

        var rotationStopped = StopRotation();
        var shouldDisableBossModAI = (bossModStarted || preBossModAICaptured) && !previousBossModAIEnabled;

        if (bossModStarted)
        {
            if (IsPluginEnabled(BossModIPC.REBORN_INTERNAL_NAME))
            {
                var pluginInterface = DService.Instance().PI;
                var aiIsEnabled = pluginInterface.GetIpcSubscriber<bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.IsEnabled");
                var aiSetEnabled = pluginInterface.GetIpcSubscriber<bool, bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.SetEnabled");
                if (aiIsEnabled.HasFunction && aiSetEnabled.HasFunction)
                {
                    if (previousBossModAIEnabled)
                    {
                        var aiGetFollowedID = pluginInterface.GetIpcSubscriber<ulong>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.GetFollowedID");
                        var aiFollow = pluginInterface.GetIpcSubscriber<ulong, bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.Follow");
                        if (previousBossModFollowedID != 0 && aiIsEnabled.InvokeFunc() &&
                            aiGetFollowedID.HasFunction && aiFollow.HasFunction &&
                            aiGetFollowedID.InvokeFunc() != previousBossModFollowedID)
                            aiFollow.InvokeFunc(previousBossModFollowedID);
                    }
                    else if (aiIsEnabled.InvokeFunc())
                    {
                        aiSetEnabled.InvokeFunc(false);
                    }
                }
                else if (previousBossModAIEnabled)
                {
                    if (previousBossModMasterSlot is { } savedSlot && savedSlot != 0 &&
                        TryReadBossModAIManager(out var manager, out var behaviour, out var masterSlot) &&
                        behaviour!.GetValue(manager) is not null)
                        masterSlot?.SetValue(manager, savedSlot);
                }
                else
                {
                    SendPluginCommand("/bmrai off");
                }
            }
            bossModStarted = false;
            nextBossModAIRequestTick = 0;
            previousBossModAIEnabled = false;
            previousBossModMasterSlot = null;
            previousBossModFollowedID = 0;
        }
        preBossModAICaptured = false;
        RestoreOutput(ownedOutputBeforeStop);
        // BMR 7.5.8.16+ 的 Presets.SetActive 会以 toggleAutomovement=true 自动开启 AI；还原旧预设后确保关回。
        if (shouldDisableBossModAI && IsPluginEnabled(BossModIPC.REBORN_INTERNAL_NAME) &&
            TryReadBossModAIEnabled(out var stillEnabled) && stillEnabled)
        {
            var aiSetEnabled = DService.Instance().PI.GetIpcSubscriber<bool, bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.SetEnabled");
            if (aiSetEnabled.HasFunction)
                aiSetEnabled.InvokeFunc(false);
            else
                SendPluginCommand("/bmrai off");
        }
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
                DisablePromeRotationCombatCommands();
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
            if (!PrepareOutput(allowRunningPromeRotation: true) ||
                (usesLegacyOutputPresets && (rotationPresetName is not { } name || !bossModLease.TrySetActivePreset(name))) ||
                !SetMovementPaused(false)) return false;
            transformationActive = false;
            if (!UpdateOutputTransition(outputDrainPending && bossModLease.HasQueuedActions())) return false;
            if (IsOutputTransitionPending)
            {
                if (!StopRotation()) return false;
                StartBossMod();
                return true;
            }
            outputDrainPending = false;
            return StartCombat(targetID, allowRunningPromeRotation: true);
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
            if (!PrepareOutput() || !SetMovementPaused(false))
                return false;
            if (usesLegacyOutputPresets && (rotationPresetName is null || transformationPresetName is null))
                return false;
            if (!usesLegacyOutputPresets && transformed)
                return false;
            var usedAEAssist = rotation == CombatRotationProvider.AEAssist;
            if (!StopRotation() || usedAEAssist) return false;
            AutoAttackCommand.Disable();
            // 变身期间由 BossMod 接管输出；须确保 PromeRotation 总开关也已关闭，避免进战后同时出手。
            if (SelectedRotation == CombatRotationProvider.PromeRotation &&
                (!TryReadPromeRotationRunning(out var promeRunning) ||
                 promeRunning && (!TryInvokePromeRotation("PromeRotation.IPC.Stop") ||
                                  !TryReadPromeRotationRunning(out promeRunning) || promeRunning)))
                return false;
            if (!CanStartRotation(SelectedRotation)) return false;
            if (!transformed || !transformationActive)
            {
                if ((usesLegacyOutputPresets && !bossModLease.TrySetActivePreset(rotationPresetName!)) ||
                    !UpdateOutputTransition(bossModLease.HasQueuedActions())) return false;
                transformationActive = false;
                if (IsOutputTransitionPending)
                {
                    StartBossMod();
                    return true;
                }
            }
            if (transformed && (!EnsureTransformationPreset() || !bossModLease.TrySetActivePreset(transformationPresetName!))) return false;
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
            if (!ValidateOutput()) return false;
            if (usesLegacyOutputPresets && (rotationPresetName is not { } name || !bossModLease.TrySetActivePreset(name))) return false;
            transformationActive = false;
            outputDrainPending = true;
            return UpdateOutputTransition(bossModLease.HasQueuedActions());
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

    private bool PrepareOutput(bool allowRunningPromeRotation = false)
    {
        if (outputCaptured) return ValidateOutput();
        if (!HasBossMod()) return false;
        var provider = SelectedRotation;
        if (rotation == null && GetRotationStartFailure(provider, allowRunningPromeRotation) is not null) return false;
        if (!bossModLease.HasOutputControlIPCs ||
            !bossModLease.TryReadActionsForbidden(out previousForbidActions))
            return false;

        if (bossModLease.UsesRebornIPCV2)
        {
            CaptureBossModAIStateIfNeeded();
            usesLegacyOutputPresets = false;
            outputRotation = provider;
            outputCaptured = true;
            forbidActionsApplied = bossModLease.TryWriteActionsForbidden(true);
            forbidActionsAppliedAt = forbidActionsApplied ? Environment.TickCount64 : 0;
            if (!forbidActionsApplied || !bossModLease.TrySuspendPlan())
            {
                RestoreOutput();
                return false;
            }

            outputDrainPending = true;
            return true;
        }

        if (!bossModLease.TryCapturePresets(requireFullPresetManagement: true))
            return false;

        // Presets.SetActive 在 BMR 7.5.8.16+ 会顺带开启 AI，须在其前快照原始 AI 开关状态。
        CaptureBossModAIStateIfNeeded();
        var suffix = Guid.NewGuid().ToString("N");
        rotationPresetName = $"OmniAutoDeepDungeon.Rotation.{suffix}";
        transformationPresetName = $"OmniAutoDeepDungeon.Transformation.{suffix}";
        usesLegacyOutputPresets = true;
        outputRotation = provider;
        outputCaptured = true;
        var created = bossModLease.CreatePreset(CreateOutputPreset(rotationPresetName, false).ToString(Formatting.None), false);
        rotationPresetCreated = created;
        if (!created || !MatchesOutputPreset(rotationPresetName, false))
        {
            RestoreOutput();
            return false;
        }
        outputPresetsVerified = true;
        forbidActionsApplied = bossModLease.TryWriteActionsForbidden(true);
        forbidActionsAppliedAt = forbidActionsApplied ? Environment.TickCount64 : 0;
        if (!forbidActionsApplied ||
            !bossModLease.TrySetActivePreset(rotationPresetName))
        {
            RestoreOutput();
            return false;
        }
        outputDrainPending = true;
        return true;
    }

    private bool EnsureTransformationPreset()
    {
        if (transformationPresetCreated)
            return MatchesOutputPreset(transformationPresetName, true);
        if (transformationPresetName is null)
            return false;
        if (!bossModLease.CreatePreset(CreateOutputPreset(transformationPresetName, true).ToString(Formatting.None), false))
            return false;
        if (!MatchesOutputPreset(transformationPresetName, true))
        {
            bossModLease.DeletePreset(transformationPresetName);
            return false;
        }
        transformationPresetCreated = true;
        return true;
    }

    private bool ValidateOutput()
    {
        if (!HasBossMod() || !bossModLease.TryReadActionsForbidden(out var forbidden) || !forbidden) return false;
        if (!usesLegacyOutputPresets)
        {
            if (!bossModLease.TryReadPlanSuspended(out var suspended))
                return false;
            if (!suspended)
            {
                if (DService.Instance().Condition[ConditionFlag.InCombat])
                    return false;
                if (!bossModLease.TrySuspendPlan())
                    return false;
            }

            return true;
        }

        if (!bossModLease.TryGetActivePreset(out var current)) return false;
        var matchesTransform = transformationPresetCreated && current == transformationPresetName;
        if (current != rotationPresetName && !matchesTransform)
        {
            var expected = transformationActive ? transformationPresetName : rotationPresetName;
            if (!previousBossModAIEnabled || previousForbidActions || expected is null ||
                Environment.TickCount64 - forbidActionsAppliedAt > 1_000 || !bossModLease.TrySetActivePreset(expected))
                return false;
            current = expected;
            matchesTransform = transformationPresetCreated && current == transformationPresetName;
        }
        if (bossModLease.HasPresetSnapshotList)
        {
            if (!bossModLease.TryGetActivePresets(out var names) || names is not { Count: 1 } || names[0] != current)
                return false;
        }
        return MatchesOutputPreset(current, matchesTransform);
    }

    private bool MatchesOutputPreset(string? name, bool transform)
    {
        if (string.IsNullOrEmpty(name) || bossModLease.GetPreset(name) is not { } json) return false;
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
            if (usesLegacyOutputPresets)
            {
                List<string> ownedNames = [];
                if (rotationPresetName is not null) ownedNames.Add(rotationPresetName);
                if (transformationPresetName is not null) ownedNames.Add(transformationPresetName);
                bossModLease.RestorePresets(ownedNames, allowClearedPreset);
            }
            else
            {
                bossModLease.RestorePlanSuspended();
            }

            if (!canRestore)
                return;

            if (forbidActionsApplied)
                bossModLease.TryRestoreActionsForbidden(previousForbidActions);
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to restore BossMod output state", ex);
        }
        finally
        {
            if (canRestore && usesLegacyOutputPresets)
            {
                DeleteOutputPreset(rotationPresetName, false, rotationPresetCreated);
                DeleteOutputPreset(transformationPresetName, true, transformationPresetCreated);
            }
            outputCaptured = false;
            usesLegacyOutputPresets = false;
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
            rotationPresetName = null;
            transformationPresetName = null;
            if (!bossModStarted)
                preBossModAICaptured = false;
        }
    }

    private void DeleteOutputPreset(string? name, bool transform, bool created)
    {
        if (name is null || !created) return;
        try
        {
            if (bossModLease.GetPreset(name) == null) return;
            if (!outputPresetsVerified || MatchesOutputPreset(name, transform))
                bossModLease.DeletePreset(name);
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to delete temporary BossMod output preset", ex);
        }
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
            if (TargetManager.Target is not { } confirmed || confirmed.GameObjectID != targetID) return false;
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
        const string AUTO_DUTY = "RotationSolverReborn.AutodutyChangeOperatingModeWithOverrides";
        const string MODE = "RotationSolverReborn.ChangeOperatingModeWithOverrides";
        if (!pi.GetIpcSubscriber<byte, int, byte, byte, byte, byte, object>(AUTO_DUTY).HasAction)
            return $"rotation_ipc_unavailable:{AUTO_DUTY}";
        if (!pi.GetIpcSubscriber<byte, byte, byte, byte, byte, object>(MODE).HasAction)
            return $"rotation_ipc_unavailable:{MODE}";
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
        var commands = DService.Instance().Command.Commands;
        if (!commands.ContainsKey("/aestop")) return "aeassist_command_unavailable:/aestop";
        if (!commands.ContainsKey("/aeTargetSelector")) return "aeassist_command_unavailable:/aeTargetSelector";
        if (!commands.ContainsKey("/aepull")) return "aeassist_command_unavailable:/aepull";
        return null;
    }

    public static bool TryReadBossModAIEnabled(out bool enabled)
    {
        enabled = false;
        if (!IsPluginEnabled(BossModIPC.REBORN_INTERNAL_NAME)) return true;
        try
        {
            var subscriber = DService.Instance().PI.GetIpcSubscriber<bool>($"{BossModControlLease.REBORN_IPC_PREFIX}AI.IsEnabled");
            if (subscriber.HasFunction)
            {
                enabled = subscriber.InvokeFunc();
                return true;
            }
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to read BossMod AI enabled state via IPC", ex);
            return false;
        }
        if (!TryReadBossModAIManager(out var manager, out var behaviour, out _))
            return false;
        enabled = behaviour!.GetValue(manager) is not null;
        return true;
    }

    private static void SendPluginCommand(string command)
    {
        if (!DService.Instance().Command.ProcessCommand(command))
            ChatManager.Instance().SendMessage(command);
    }

    private void EnablePromeRotationCombatCommands()
    {
        if (SupportsPromeTargetSelector())
        {
            // 智能模式会尊重外部显式选中的狩猎/任务目标，同时在目标失效或无目标时自动补选最近已进战敌人。
            SendPluginCommand("/pr target smart");
            SendPluginCommand("/pr target closest");
            promeTargetSelectorEnabled = true;
        }
        SendPluginCommand("/pr autopull on");
    }

    private void DisablePromeRotationCombatCommands()
    {
        var enabled = IsPluginEnabled(PROME_ROTATION_PLUGIN);
        if (enabled)
        {
            SendPluginCommand("/pr autopull off");
            if (promeTargetSelectorEnabled && SupportsPromeTargetSelector())
                SendPluginCommand("/pr target off");
        }
        promeTargetSelectorEnabled = false;
    }

    private static bool SupportsPromeTargetSelector() =>
        DService.Instance().Command.Commands.ContainsKey("/pr") &&
        DService.Instance().PI.InstalledPlugins.Any(
            plugin => plugin.InternalName == PROME_ROTATION_PLUGIN &&
                      plugin.IsLoaded &&
                      plugin.Version >= PromeTargetSelectorMinVersion);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo?> BossModAiFields = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Assembly, FieldInfo?> BossModInstanceFields = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, (FieldInfo? Behaviour, FieldInfo? MasterSlot)> BossModManagerFields = new();

    private static bool TryReadBossModAIManager(out object? manager, out FieldInfo? behaviour, out FieldInfo? masterSlot)
    {
        manager    = null;
        behaviour  = null;
        masterSlot = null;
        // Reborn 的开关是当前 AI 行为，不是持久配置项；不同分支的 /bmrai 委托可能落在 AIManager、AICommands 或 Plugin 闭包上。
        if (!DService.Instance().Command.Commands.TryGetValue("/bmrai", out var command))
            return false;
        var target = command.Handler.Target;
        if (target?.GetType() is { FullName: "BossMod.AI.AICommands" or "BossMod.Plugin" } ownerType)
        {
            var aiField = BossModAiFields.GetOrAdd(
                ownerType,
                static type => type.GetField("_ai", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
            target = aiField?.GetValue(target);
        }
        if (target?.GetType().FullName != "BossMod.AI.AIManager")
        {
            var assembly = command.Handler.Target?.GetType().Assembly ?? command.Handler.Method.DeclaringType?.Assembly;
            if (assembly is not null)
            {
                var instanceField = BossModInstanceFields.GetOrAdd(
                    assembly,
                    static asm => asm.GetType("BossMod.AI.AIManager")
                        ?.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));
                target = instanceField?.GetValue(null);
            }
        }
        if (target is null || target.GetType() is not { FullName: "BossMod.AI.AIManager" } managerType)
            return false;
        var fields = BossModManagerFields.GetOrAdd(managerType, static type =>
        {
            var beh = type.GetField("Beh");
            if (beh?.FieldType.FullName != "BossMod.AI.AIBehaviour")
                beh = null;
            var slot = type.GetField("MasterSlot");
            if (slot?.FieldType != typeof(int))
                slot = null;
            return (beh, slot);
        });
        if (fields.Behaviour is null)
            return false;
        manager    = target;
        behaviour  = fields.Behaviour;
        masterSlot = fields.MasterSlot;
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
            var prefix = BossModControlLease.GetActiveIPCPrefix(pluginInterface);
            if (prefix == BossModControlLease.REBORN_IPC_PREFIX)
            {
                if (!pluginInterface.GetIpcSubscriber<bool>($"{prefix}Rotation.ActionQueue.HasEntries").HasFunction)
                    return $"bossmod_ipc_unavailable:{prefix}Rotation.ActionQueue.HasEntries";
                if (!pluginInterface.GetIpcSubscriber<bool>($"{prefix}Plan.IsSuspended").HasFunction)
                    return $"bossmod_ipc_unavailable:{prefix}Plan.IsSuspended";
                if (!pluginInterface.GetIpcSubscriber<bool, bool>($"{prefix}Plan.SetSuspended").HasFunction)
                    return $"bossmod_ipc_unavailable:{prefix}Plan.SetSuspended";
                var configGet = pluginInterface.GetIpcSubscriber<string?, string?>($"{prefix}Config.Get");
                if (!configGet.HasFunction)
                    return $"bossmod_ipc_unavailable:{prefix}Config.Get";
                if (!pluginInterface.GetIpcSubscriber<string?, string?, string?, bool>($"{prefix}Config.SetTemporary").HasFunction)
                    return $"bossmod_ipc_unavailable:{prefix}Config.SetTemporary";
                if (!pluginInterface.GetIpcSubscriber<string?, string?, bool>($"{prefix}Config.ClearTemporarySetting").HasFunction)
                    return $"bossmod_ipc_unavailable:{prefix}Config.ClearTemporarySetting";
                return CanReadRebornAIFlag(configGet, "AllowActions") || CanReadRebornAIFlag(configGet, "ForbidActions")
                    ? null : $"bossmod_ipc_unavailable:{prefix}Config.Get";
            }

            var config = pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>($"{prefix}Configuration");
            var forceDisabled = pluginInterface.GetIpcSubscriber<bool>($"{prefix}Presets.GetForceDisabled");
            var activePresets = pluginInterface.GetIpcSubscriber<List<string>>($"{prefix}Presets.GetActiveList");
            var changePresets = pluginInterface.GetIpcSubscriber<List<string>, bool>($"{prefix}Presets.SetActiveList");
            if (!pluginInterface.GetIpcSubscriber<string, string?>($"{prefix}Presets.Get").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Presets.Get";
            if (!pluginInterface.GetIpcSubscriber<string, bool, bool>($"{prefix}Presets.Create").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Presets.Create";
            if (!pluginInterface.GetIpcSubscriber<string, bool>($"{prefix}Presets.Delete").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Presets.Delete";
            if (!pluginInterface.GetIpcSubscriber<string?>($"{prefix}Presets.GetActive").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Presets.GetActive";
            if (!pluginInterface.GetIpcSubscriber<string, bool>($"{prefix}Presets.SetActive").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Presets.SetActive";
            if (!pluginInterface.GetIpcSubscriber<bool>($"{prefix}Presets.ClearActive").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Presets.ClearActive";
            if (!pluginInterface.GetIpcSubscriber<bool>($"{prefix}Rotation.ActionQueue.HasEntries").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Rotation.ActionQueue.HasEntries";
            if (!forceDisabled.HasFunction) return $"bossmod_ipc_unavailable:{prefix}Presets.GetForceDisabled";
            if (!config.HasFunction) return $"bossmod_ipc_unavailable:{prefix}Configuration";
            if (activePresets.HasFunction != changePresets.HasFunction)
                return activePresets.HasFunction ? $"bossmod_ipc_unavailable:{prefix}Presets.SetActiveList"
                    : $"bossmod_ipc_unavailable:{prefix}Presets.GetActiveList";
            return CanReadAIFlag(config, "AllowActions") || CanReadAIFlag(config, "ForbidActions")
                ? null : $"bossmod_ipc_unavailable:{prefix}Configuration";
        }
        catch
        {
            return "bossmod_probe_failed";
        }
    }

    private static bool CanReadRebornAIFlag(ICallGateSubscriber<string?, string?> configGet, string fieldName)
    {
        var value = configGet.InvokeFunc($"ai.{fieldName}");
        return value is not null && bool.TryParse(value, out _);
    }

    private static bool CanReadAIFlag(ICallGateSubscriber<List<string>, bool, List<string>> config, string fieldName)
    {
        var values = config.InvokeFunc(["AIConfig", fieldName], false);
        return values is { Count: 1 } && bool.TryParse(values[0], out _);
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
            var prefix = BossModControlLease.GetActiveIPCPrefix(pluginInterface);
            if (!pluginInterface.GetIpcSubscriber<bool, bool>($"{prefix}AI.PauseMovement").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}AI.PauseMovement";
            if (!pluginInterface.GetIpcSubscriber<List<string>, bool, List<string>>($"{prefix}Configuration").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Configuration";
            if (!pluginInterface.GetIpcSubscriber<int>($"{prefix}Hints.ForbiddenZonesCount").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Hints.ForbiddenZonesCount";
            if (!pluginInterface.GetIpcSubscriber<Vector3, Vector3, bool>($"{prefix}Hints.IsDashSafe").HasFunction)
                return $"bossmod_ipc_unavailable:{prefix}Hints.IsDashSafe";
            return null;
        }
        catch
        {
            return "bossmod_probe_failed";
        }
    }

    public static string? GetActiveModuleIPCFailure()
    {
        try
        {
            var pluginInterface = DService.Instance().PI;
            var prefix = BossModControlLease.GetActiveIPCPrefix(pluginInterface);
            return pluginInterface.GetIpcSubscriber<bool>($"{prefix}HasActiveModule").HasFunction
                ? null : $"bossmod_ipc_unavailable:{prefix}HasActiveModule";
        }
        catch
        {
            return "bossmod_probe_failed";
        }
    }

    public static bool TryHasModuleByDataID(uint dataID, out bool hasModule)
    {
        hasModule = false;
        try
        {
            var pluginInterface = DService.Instance().PI;
            var prefix = BossModControlLease.GetActiveIPCPrefix(pluginInterface);
            var subscriber = pluginInterface.GetIpcSubscriber<uint, bool>($"{prefix}HasModuleByDataId");
            if (!subscriber.HasFunction)
                return false;

            hasModule = subscriber.InvokeFunc(dataID);
            return true;
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to query BossMod module registration", ex);
            return false;
        }
    }

    public static bool TryHasActiveModule(out bool hasActiveModule)
    {
        hasActiveModule = false;
        try
        {
            var pluginInterface = DService.Instance().PI;
            var prefix = BossModControlLease.GetActiveIPCPrefix(pluginInterface);
            var subscriber = pluginInterface.GetIpcSubscriber<bool>($"{prefix}HasActiveModule");
            if (!subscriber.HasFunction)
                return false;

            hasActiveModule = subscriber.InvokeFunc();
            return true;
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to query BossMod active module state", ex);
            return false;
        }
    }

    public static bool TryReadForbiddenZonesCount(out int count)
    {
        count = 0;
        try
        {
            var pluginInterface = DService.Instance().PI;
            var prefix = BossModControlLease.GetActiveIPCPrefix(pluginInterface);
            var subscriber = pluginInterface.GetIpcSubscriber<int>($"{prefix}Hints.ForbiddenZonesCount");
            if (!subscriber.HasFunction)
                return false;

            count = subscriber.InvokeFunc();
            return count >= 0;
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to read BossMod forbidden zones count", ex);
            return false;
        }
    }

    public bool SetMovementPaused(bool paused)
    {
        if (!HasBossMod())
            return false;

        try
        {
            return bossModLease.TrySetMovementPaused(paused, captureOnlyOnChange: true, validateOwnership: true);
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetForbiddenZonesCount(out int count)
    {
        count = 0;
        if (!HasBossMod())
            return false;

        try
        {
            var subscriber = BossModControlLease.ResolveFunc(ref forbiddenZonesReborn, ref forbiddenZonesLegacy, "Hints.ForbiddenZonesCount");
            if (!subscriber.HasFunction)
                return false;

            count = subscriber.InvokeFunc();
            return count >= 0;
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
            var forbiddenZonesSubscriber = BossModControlLease.ResolveFunc(ref forbiddenZonesReborn, ref forbiddenZonesLegacy, "Hints.ForbiddenZonesCount");
            if (!forbiddenZonesSubscriber.HasFunction)
                return false;

            var count = forbiddenZonesSubscriber.InvokeFunc();
            if (count < 0)
                return false;
            danger = false;
            if (count > 0)
            {
                if (DService.Instance().ObjectTable.LocalPlayer is not { } player || !IsFinite(player.Position))
                    return false;
                var dashSafetySubscriber = BossModControlLease.ResolveFunc(ref dashSafetyReborn, ref dashSafetyLegacy, "Hints.IsDashSafe");
                if (!dashSafetySubscriber.HasFunction) return false;
                danger = !dashSafetySubscriber.InvokeFunc(player.Position, player.Position);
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
            var forbiddenZonesSubscriber = BossModControlLease.ResolveFunc(ref forbiddenZonesReborn, ref forbiddenZonesLegacy, "Hints.ForbiddenZonesCount");
            if (!forbiddenZonesSubscriber.HasFunction) return false;
            var count = forbiddenZonesSubscriber.InvokeFunc();
            if (count < 0) return false;
            if (count == 0 && !isDash)
            {
                safe = true;
                return true;
            }
            var dashSafetySubscriber = BossModControlLease.ResolveFunc(ref dashSafetyReborn, ref dashSafetyLegacy, "Hints.IsDashSafe");
            if (!dashSafetySubscriber.HasFunction)
                return false;

            safe = dashSafetySubscriber.InvokeFunc(from, to);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsFinite(Vector3 position) =>
        float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);

    private static bool IsPluginEnabled(string internalName) =>
        DService.Instance().PI.InstalledPlugins.Any(
            plugin => plugin.InternalName == internalName && plugin.IsLoaded);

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

    private static readonly Version PromeTargetSelectorMinVersion = new(1, 5, 12, 1);

    private const string RSR_MODE = "RotationSolverReborn.ChangeOperatingMode";

    private const string RSR_ADD_PRIORITY = "RotationSolverReborn.AddPriorityNameID";

    private const string RSR_REMOVE_PRIORITY = "RotationSolverReborn.RemovePriorityNameID";

    // RotationSolverReborn 公开 IPC 的 StateCommandType 协议值。
    private const byte RSR_OFF = 0;

    private const byte RSR_MANUAL = 3;

    private const string RSR_ACTIVE = "RotationSolverReborn.AutorotationActive";

    #endregion
}
