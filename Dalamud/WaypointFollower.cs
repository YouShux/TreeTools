using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using OmenTools;
using OmenTools.Dalamud;
using OmenTools.Interop.Game;
using OmenTools.OmenService;

namespace TreeTools.Dalamud;

/// <summary>
///     基于 OmenTools <see cref="MovementInputController" /> 的轻量路径点与单点底盘移动器，
///     用于承接绕过 Navex 网格重算的自定义折线、穿门与战斗走位。
/// </summary>
public static class WaypointFollower
{
    private const float DEFAULT_TOLERANCE = 0.5f;
    private const float MIN_FINAL_TOLERANCE = 0.1f;
    private const float MIN_INTERMEDIATE_TOLERANCE = 0.35f;
    private const float GROUND_HEIGHT_TOLERANCE = 3.0f;
    private const float FINAL_GROUND_HEIGHT_TOLERANCE = 4.0f;

    private static readonly Lock SyncRoot = new();

    private static MovementInputController? controller;
    private static List<Vector3>            waypoints = [];
    private static int                      currentIndex;
    private static bool                     isFlying;
    private static float                    tolerance = DEFAULT_TOLERANCE;
    private static bool                     isPaused;
    private static uint                     territoryID;
    private static bool                     isRunning;
    private static bool                     updateHooked;

    public static bool IsRunning
    {
        get
        {
            lock (SyncRoot)
                return isRunning && currentIndex < waypoints.Count;
        }
    }

    public static bool IsPaused
    {
        get
        {
            lock (SyncRoot)
                return isPaused;
        }
    }

    public static float Tolerance
    {
        get
        {
            lock (SyncRoot)
                return tolerance;
        }
        set
        {
            if (!float.IsFinite(value) || value <= 0f)
                return;

            lock (SyncRoot)
                tolerance = value;
        }
    }

    public static int RemainingCount
    {
        get
        {
            lock (SyncRoot)
                return isRunning ? Math.Max(0, waypoints.Count - currentIndex) : 0;
        }
    }

    public static List<Vector3> GetRemainingWaypoints()
    {
        lock (SyncRoot)
        {
            if (!isRunning || currentIndex >= waypoints.Count)
                return [];

            var remaining = new List<Vector3>(waypoints.Count - currentIndex);
            for (var index = currentIndex; index < waypoints.Count; index++)
                remaining.Add(waypoints[index]);
            return remaining;
        }
    }

    public static bool Follow
    (
        IReadOnlyList<Vector3> path,
        bool                   fly,
        float                  arrivalTolerance = DEFAULT_TOLERANCE
    )
    {
        if (path.Count == 0 || !float.IsFinite(arrivalTolerance) || arrivalTolerance <= 0f)
            return false;

        var filtered = new List<Vector3>(path.Count);
        for (var index = 0; index < path.Count; index++)
        {
            var point = path[index];
            if (float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z))
                filtered.Add(point);
        }

        if (filtered.Count == 0)
            return false;

        // 启动自研路径跟随时先停止 Navex 移动执行器，避免双控制器抢占角色输入。
        NavexIPC.Stop();

        var needHookUpdate = false;
        lock (SyncRoot)
        {
            controller   ??= new MovementInputController();
            waypoints    =   filtered;
            currentIndex =   0;
            isFlying     =   fly;
            tolerance    =   arrivalTolerance;
            territoryID  =   GameState.TerritoryType;
            isRunning    =   true;

            if (!isPaused)
            {
                controller.DesiredPosition = waypoints[0];
                controller.Precision       = MathF.Min(MathF.Max(arrivalTolerance, MIN_FINAL_TOLERANCE) * 0.5f, 0.1f);
                controller.IsAutoMove      = true;
                controller.Enabled         = true;
            }
            else
                controller.Enabled = false;

            if (!updateHooked)
            {
                updateHooked   = true;
                needHookUpdate = true;
            }
        }

        if (needHookUpdate)
            DService.Instance().Framework.Update += OnFrameworkUpdate;

        return true;
    }

    public static void SetPaused(bool paused)
    {
        lock (SyncRoot)
        {
            isPaused = paused;
            if (controller is not null)
            {
                if (paused || !isRunning || currentIndex >= waypoints.Count)
                    controller.Enabled = false;
                else
                {
                    controller.DesiredPosition = waypoints[currentIndex];
                    controller.IsAutoMove      = true;
                    controller.Enabled         = true;
                }
            }
        }
    }

    public static void Stop()
    {
        var needUnhook = false;
        lock (SyncRoot)
        {
            isRunning    = false;
            currentIndex = 0;
            waypoints.Clear();
            if (controller is not null)
                controller.Enabled = false;
            if (updateHooked)
            {
                updateHooked = false;
                needUnhook   = true;
            }
        }

        if (needUnhook)
            DService.Instance().Framework.Update -= OnFrameworkUpdate;
    }

    public static void Shutdown()
    {
        Stop();
        MovementInputController? toDispose;
        lock (SyncRoot)
        {
            toDispose  = controller;
            controller = null;
            isPaused   = false;
            tolerance  = DEFAULT_TOLERANCE;
        }

        toDispose?.Dispose();
    }

    private static void OnFrameworkUpdate(IFramework framework)
    {
        var services = DService.Instance();
        var player = services.ObjectTable.LocalPlayer;
        var condition = services.Condition;
        if (player is null ||
            condition[ConditionFlag.BetweenAreas] ||
            condition[ConditionFlag.BetweenAreas51] ||
            condition[ConditionFlag.OccupiedInCutSceneEvent] ||
            condition[ConditionFlag.Unconscious])
        {
            Stop();
            return;
        }

        var currentTerritory = GameState.TerritoryType;
        var position = player.Position;
        var inAirOrWater = condition[ConditionFlag.InFlight] || condition[ConditionFlag.Diving];

        lock (SyncRoot)
        {
            if (!isRunning || currentIndex >= waypoints.Count || currentTerritory != territoryID)
            {
                StopLockedOnFrame();
                return;
            }

            if (isPaused)
            {
                if (controller is not null)
                    controller.Enabled = false;
                return;
            }

            var use3D = isFlying || inAirOrWater;
            while (currentIndex < waypoints.Count)
            {
                var target = waypoints[currentIndex];
                var isLast = currentIndex == waypoints.Count - 1;
                var reachRadius = isLast
                    ? MathF.Max(tolerance, MIN_FINAL_TOLERANCE)
                    : MathF.Max(tolerance, MIN_INTERMEDIATE_TOLERANCE);

                if (!HasReachedWaypoint(position, target, reachRadius, use3D, isLast))
                    break;

                currentIndex++;
            }

            if (currentIndex >= waypoints.Count)
            {
                StopLockedOnFrame();
                return;
            }

            var next = waypoints[currentIndex];
            var activePrecision = MathF.Min(MathF.Max(tolerance, MIN_FINAL_TOLERANCE) * 0.5f, 0.1f);
            if (controller is not null)
            {
                controller.DesiredPosition = next;
                controller.Precision       = activePrecision;
                controller.IsAutoMove      = true;
                controller.Enabled         = true;
            }
        }
    }

    private static void StopLockedOnFrame()
    {
        isRunning    = false;
        currentIndex = 0;
        waypoints.Clear();
        if (controller is not null)
            controller.Enabled = false;
        if (updateHooked)
        {
            updateHooked                         =  false;
            DService.Instance().Framework.Update -= OnFrameworkUpdate;
        }
    }

    private static bool HasReachedWaypoint
    (
        Vector3 playerPosition,
        Vector3 target,
        float   reachRadius,
        bool    use3D,
        bool    isLast
    )
    {
        if (use3D)
            return Vector3.DistanceSquared(playerPosition, target) <= reachRadius * reachRadius;

        var dx = playerPosition.X - target.X;
        var dz = playerPosition.Z - target.Z;
        if (dx * dx + dz * dz > reachRadius * reachRadius)
            return false;

        var maxHeightDiff = isLast ? FINAL_GROUND_HEIGHT_TOLERANCE : GROUND_HEIGHT_TOLERANCE;
        return MathF.Abs(playerPosition.Y - target.Y) <= maxHeightDiff;
    }
}
