using System.Numerics;
using OmenTools;
using OmenTools.Dalamud;

namespace TreeTools.Dalamud;

/// <summary>
///     OmniToolbox 统一寻路门面：基于 <see cref="NavexIPC" /> 承担算路/空间查询/计划生命周期管理，
///     并结合 <see cref="WaypointFollower" /> 承接自定义路径点与单点直行跟随。
/// </summary>
public static class NavexNavigation
{
    public const string INTERNAL_NAME = NavexIPC.INTERNAL_NAME;

    private const int PLAN_POLL_INTERVAL_MS = 16;

    private static readonly Lock          SyncRoot            = new();
    private static readonly HashSet<ulong> PendingQueryPlans   = [];
    private static ulong                   activeMovePlanID;
    private static bool                    movementAllowed     = true;
    private static float                   pathfindTolerance   = 0.5f;

    public static bool IsPluginEnabled() =>
        NavexIPC.IsPluginEnabled();

    public static bool IsNavReady =>
        NavexIPC.IsReady;

    public static bool IsNavBuilding =>
        NavexIPC.IsBuilding;

    public static bool IsGroundReady =>
        NavexIPC.IsGroundReady;

    public static bool IsFlightReady =>
        NavexIPC.IsFlightReady;

    public static bool IsFlightSupported =>
        NavexIPC.IsFlightSupported;

    public static float GroundProgress =>
        NavexIPC.GroundProgress;

    public static float FlightProgress =>
        NavexIPC.FlightProgress;

    public static bool IsReadyFor(bool requireFlight)
    {
        if (NavexIPC.IsReady)
            return true;

        if (!requireFlight || !NavexIPC.IsFlightSupported)
            return NavexIPC.IsGroundReady;

        return NavexIPC.IsFlightReady;
    }

    public static bool ReloadNav() =>
        NavexIPC.Reload();

    public static bool IsCustomPathRunning =>
        WaypointFollower.IsRunning;

    public static bool IsPathfindRunning
    {
        get
        {
            if (WaypointFollower.IsRunning)
                return true;

            var state = GetActiveMoveState();
            return state is NavexIPC.PlanState.Moving or NavexIPC.PlanState.Paused;
        }
    }

    public static bool IsPathfindInProgress =>
        GetActiveMoveState() == NavexIPC.PlanState.Planning;

    public static bool IsNavPathfindInProgress
    {
        get
        {
            lock (SyncRoot)
            {
                if (PendingQueryPlans.Count > 0)
                    return true;
            }

            return IsPathfindInProgress;
        }
    }

    public static int PathWayPointCount =>
        WaypointFollower.IsRunning
            ? WaypointFollower.RemainingCount
            : GetActiveMovePlanInfo().Waypoints.Count;

    public static List<Vector3> PathfindWayPoints =>
        WaypointFollower.IsRunning
            ? WaypointFollower.GetRemainingWaypoints()
            : GetActiveMovePlanInfo().Waypoints;

    public static bool IsPathfindMovementAllowed
    {
        get
        {
            lock (SyncRoot)
                return movementAllowed;
        }
        set
        {
            lock (SyncRoot)
                movementAllowed = value;

            WaypointFollower.SetPaused(!value);
            if (NavexIPC.CurrentPlanID != 0UL)
                NavexIPC.SetPaused(!value);
        }
    }

    public static float PathfindTolerance
    {
        get
        {
            lock (SyncRoot)
                return pathfindTolerance;
        }
        set
        {
            if (!float.IsFinite(value) || value < 0f)
                return;

            lock (SyncRoot)
                pathfindTolerance = value;

            if (value > 0f)
                WaypointFollower.Tolerance = value;
        }
    }

    public static Vector3? QueryNearestPointOnMesh
    (
        Vector3 pos,
        float   halfExtentXZ = 2048f,
        float   halfExtentY  = 2048f
    ) =>
        NavexIPC.QueryGroundNearestPoint(pos, halfExtentXZ, halfExtentY);

    public static Vector3? QueryNearestPointInVoxel
    (
        Vector3 point,
        float   halfExtentXZ = 2048f,
        float   halfExtentY  = 2048f
    ) =>
        NavexIPC.QueryFlightNearestPoint(point, halfExtentXZ, halfExtentY);

    public static bool QueryIsPointOnMesh
    (
        Vector3 pos,
        float   halfExtentY      = 2048f,
        bool    allowUnreachable = true
    ) =>
        NavexIPC.QueryGroundContains(pos, halfExtentY);

    public static Vector3? QueryNearestPointReachable
    (
        Vector3 pos,
        float   halfExtentXZ = 2048f,
        float   halfExtentY  = 2048f
    )
    {
        var nearest = NavexIPC.QueryGroundNearestPoint(pos, halfExtentXZ, halfExtentY);
        if (nearest is not { } candidate)
            return null;

        // 角色位于地面网格时校验拓扑连通；游泳或悬空场景（如岸边脱困探测）直接返回最近地面点。
        var player = DService.Instance().ObjectTable.LocalPlayer;
        if (player is not null &&
            NavexIPC.QueryGroundContains(player.Position, 3f) &&
            !NavexIPC.QueryGroundIsConnected(player.Position, candidate))
            return null;

        return candidate;
    }

    public static Vector3? QueryPointOnFloor
    (
        Vector3 pos,
        bool    allowUnlandable,
        float   halfExtentXZ
    )
    {
        var maxDistSq = halfExtentXZ * halfExtentXZ;
        if (NavexIPC.QueryGroundNearestPoint(pos, halfExtentXZ, 2048f) is { } ground &&
            PlanarDistanceSquared(ground, pos) <= maxDistSq)
            return ground;

        if (NavexIPC.QueryResolveWorldXZ(new(pos.X, pos.Z)) is { } resolved &&
            PlanarDistanceSquared(resolved, pos) <= maxDistSq)
            return resolved;

        return null;
    }

    public static Vector3? QueryFlagToPoint() =>
        NavexIPC.QueryResolveFlag();

    public static void PathfindWithPath
    (
        IReadOnlyList<Vector3> waypoints,
        bool                   fly
    ) =>
        PathfindWithPath(waypoints, fly, PathfindTolerance > 0f ? PathfindTolerance : 0.5f);

    public static void PathfindWithPath
    (
        IReadOnlyList<Vector3> waypoints,
        bool                   fly,
        float                  tolerance
    )
    {
        ReleaseTrackedMovePlan(stopNavex: true);
        WaypointFollower.Follow(waypoints, fly, tolerance);
    }

    public static bool PathfindAndMoveTo
    (
        Vector3 pos,
        bool    fly
    ) =>
        StartNavexMove(pos, fly, 0f);

    public static bool PathfindAndMoveToClosely
    (
        Vector3 pos,
        bool    fly,
        float   range
    ) =>
        StartNavexMove(pos, fly, range);

    public static bool CreateMovePlan
    (
        Vector3 from,
        Vector3 to,
        bool    fly,
        float   range
    )
    {
        WaypointFollower.Stop();
        ReleaseTrackedMovePlan(stopNavex: false);

        var mode = fly ? NavexIPC.PlanMode.Hybrid : NavexIPC.PlanMode.Ground;
        var planID = NavexIPC.CreatePlan(from, to, mode, MathF.Max(0f, range));
        if (planID == 0UL)
            return false;

        lock (SyncRoot)
            activeMovePlanID = planID;

        return true;
    }

    public static bool ExecuteActiveMovePlan()
    {
        ulong trackedID;
        lock (SyncRoot)
            trackedID = activeMovePlanID;

        return trackedID != 0UL && NavexIPC.ExecutePlan(trackedID);
    }

    public static Task<List<Vector3>>? PathfindCancelable
    (
        Vector3           from,
        Vector3           to,
        bool              fly,
        CancellationToken cancellationToken
    )
    {
        if (!NavexIPC.IsPluginEnabled() || !NavexIPC.IsReady)
            return null;

        // 巡航空中探测需要纯体素路线，不附加接地段，因此 fly=true 显式使用 PlanMode.Flight。
        var mode = fly ? NavexIPC.PlanMode.Flight : NavexIPC.PlanMode.Ground;
        var planID = NavexIPC.CreatePlan(from, to, mode, 0f);
        if (planID == 0UL)
            return null;

        lock (SyncRoot)
            PendingQueryPlans.Add(planID);

        return WaitForPlanAsync(planID, cancellationToken);
    }

    public static void StopPathfind()
    {
        WaypointFollower.Stop();
        ReleaseTrackedMovePlan(stopNavex: true);
    }

    public static void CancelAllQueries()
    {
        ulong[] pending;
        lock (SyncRoot)
        {
            pending = [.. PendingQueryPlans];
            PendingQueryPlans.Clear();
        }

        foreach (var planID in pending)
        {
            NavexIPC.CancelPlan(planID);
            NavexIPC.ReleasePlan(planID);
        }

        ulong currentMove;
        lock (SyncRoot)
            currentMove = activeMovePlanID;

        if (currentMove != 0UL &&
            NavexIPC.GetPlanInfo(currentMove).State == NavexIPC.PlanState.Planning)
            ReleaseTrackedMovePlan(stopNavex: true);
    }

    public static void Shutdown()
    {
        CancelAllQueries();
        StopPathfind();
        WaypointFollower.Shutdown();
        lock (SyncRoot)
        {
            movementAllowed   = true;
            pathfindTolerance = 0.5f;
        }
    }

    private static bool StartNavexMove
    (
        Vector3 destination,
        bool    fly,
        float   tolerance
    )
    {
        WaypointFollower.Stop();
        ReleaseTrackedMovePlan(stopNavex: false);

        // fly=true 采用 Hybrid 让 Navex 统一处理地面起飞、飞行、潜水与降落；fly=false 严格限制地面网格。
        var mode = fly ? NavexIPC.PlanMode.Hybrid : NavexIPC.PlanMode.Ground;
        var planID = NavexIPC.MoveTo(destination, mode, MathF.Max(0f, tolerance));
        if (planID == 0UL)
            return false;

        bool paused;
        lock (SyncRoot)
        {
            activeMovePlanID = planID;
            paused           = !movementAllowed;
        }

        if (paused)
            NavexIPC.SetPaused(true);

        return true;
    }

    private static async Task<List<Vector3>> WaitForPlanAsync
    (
        ulong             planID,
        CancellationToken cancellationToken
    )
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var info = NavexIPC.GetPlanInfo(planID);
                if (info.State != NavexIPC.PlanState.Planning)
                {
                    return info.State is NavexIPC.PlanState.Ready or NavexIPC.PlanState.Arrived
                        ? info.Waypoints
                        : [];
                }

                await Task.Delay(PLAN_POLL_INTERVAL_MS, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            NavexIPC.CancelPlan(planID);
            throw;
        }
        finally
        {
            lock (SyncRoot)
                PendingQueryPlans.Remove(planID);

            NavexIPC.ReleasePlan(planID);
        }
    }

    private static NavexIPC.PlanState GetActiveMoveState() =>
        GetActiveMovePlanInfo().State;

    public static NavexIPC.PlanInfo GetActiveMovePlanInfo()
    {
        var currentID = NavexIPC.CurrentPlanID;
        ulong trackedID;
        lock (SyncRoot)
            trackedID = activeMovePlanID;

        var queryID = currentID != 0UL ? currentID : trackedID;
        if (queryID == 0UL)
            return NavexIPC.PlanInfo.Invalid;

        var info = NavexIPC.GetPlanInfo(queryID);
        if (currentID == 0UL && trackedID != 0UL && IsTerminalState(info.State))
            ReleaseFinishedTrackedPlan(trackedID);

        return info;
    }

    private static void ReleaseFinishedTrackedPlan(ulong planID)
    {
        var shouldRelease = false;
        lock (SyncRoot)
        {
            if (activeMovePlanID == planID)
            {
                activeMovePlanID = 0UL;
                shouldRelease    = true;
            }
        }

        if (shouldRelease)
            NavexIPC.ReleasePlan(planID);
    }

    private static void ReleaseTrackedMovePlan(bool stopNavex)
    {
        ulong previousID;
        lock (SyncRoot)
        {
            previousID       = activeMovePlanID;
            activeMovePlanID = 0UL;
        }

        if (stopNavex)
            NavexIPC.Stop();

        if (previousID != 0UL)
        {
            NavexIPC.CancelPlan(previousID);
            NavexIPC.ReleasePlan(previousID);
        }
    }

    private static bool IsTerminalState(NavexIPC.PlanState state) =>
        state is NavexIPC.PlanState.Invalid or
            NavexIPC.PlanState.Arrived or
            NavexIPC.PlanState.Canceled or
            NavexIPC.PlanState.UserCanceled or
            NavexIPC.PlanState.PlanFailed or
            NavexIPC.PlanState.StuckAborted;

    private static float PlanarDistanceSquared(Vector3 left, Vector3 right)
    {
        var dx = left.X - right.X;
        var dz = left.Z - right.Z;
        return dx * dx + dz * dz;
    }
}

public enum NavexReadyState
{
    Ready,
    Waiting,
    Unavailable
}

public struct NavexReadyWaiter
{
    private const long RELOAD_TRIGGER_DELAY_MS = 2_500;
    private const long IDLE_TIMEOUT_MS         = 15_000;
    private const long BUILDING_TIMEOUT_MS     = 180_000;

    private long waitStartedAt;
    private long idleStartedAt;
    private bool reloadAttempted;

    public void Reset()
    {
        waitStartedAt   = 0;
        idleStartedAt   = 0;
        reloadAttempted = false;
    }

    public NavexReadyState Poll(long nowMs, out float progress, bool requireFlight = false)
    {
        progress = -1f;
        if (!NavexNavigation.IsPluginEnabled())
        {
            Reset();
            return NavexReadyState.Unavailable;
        }

        var needFlight = requireFlight && NavexNavigation.IsFlightSupported;
        if (NavexNavigation.IsReadyFor(needFlight))
        {
            Reset();
            return NavexReadyState.Ready;
        }

        if (waitStartedAt == 0)
            waitStartedAt = nowMs;

        var gp = NavexNavigation.GroundProgress;
        var fp = NavexNavigation.FlightProgress;
        if (needFlight)
        {
            if (gp is >= 0f and <= 1f && fp is >= 0f and <= 1f)
                progress = (gp + fp) * 0.5f;
            else if (fp is >= 0f and <= 1f)
                progress = fp;
            else if (gp is >= 0f and <= 1f)
                progress = gp;
        }
        else if (gp is >= 0f and <= 1f)
        {
            progress = gp;
        }

        if (NavexNavigation.IsNavBuilding)
        {
            idleStartedAt = 0;
            return nowMs - waitStartedAt > BUILDING_TIMEOUT_MS
                ? NavexReadyState.Unavailable
                : NavexReadyState.Waiting;
        }

        // 地面已就绪但飞行网格未自动构建时，短暂等待后放行地面寻路，避免永远卡在加载提示。
        if (needFlight && NavexNavigation.IsGroundReady)
        {
            if (idleStartedAt == 0)
                idleStartedAt = nowMs;
            if (nowMs - idleStartedAt >= RELOAD_TRIGGER_DELAY_MS)
            {
                Reset();
                return NavexReadyState.Ready;
            }
            return NavexReadyState.Waiting;
        }

        if (idleStartedAt == 0)
            idleStartedAt = nowMs;

        var idleElapsed = nowMs - idleStartedAt;
        if (!reloadAttempted && idleElapsed >= RELOAD_TRIGGER_DELAY_MS)
        {
            reloadAttempted = true;
            NavexNavigation.ReloadNav();
            idleStartedAt = nowMs;
            return NavexReadyState.Waiting;
        }

        return idleElapsed >= IDLE_TIMEOUT_MS
            ? NavexReadyState.Unavailable
            : NavexReadyState.Waiting;
    }
}
