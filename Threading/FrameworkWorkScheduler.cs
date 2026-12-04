using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;

namespace TreeTools.Threading;

public static class FrameworkWorkScheduler
{
    private const double FRAME_BUDGET_MS = 8d;
    private static readonly AsyncLocal<FrameBudget?> PipelineBudget = new();

    /// <summary>按共享帧预算在框架线程构造单个对象，并等待构造实际完成。</summary>
    public static Task<T> RunAsync<T>
    (
        Func<T>           operation,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        var budget = PipelineBudget.Value;
        if (cancellationToken == default)
            cancellationToken = budget?.CancellationToken ?? default;
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        var framework = Runtime.Current.Framework;
        if (framework.IsInFrameworkUpdateThread && TaskScheduler.Current == framework.GetTaskFactory().Scheduler)
        {
            if (budget is null ||
                Stopwatch.GetElapsedTime(budget.GetStartedAt(framework.LastUpdateUTC.Ticks)).TotalMilliseconds < FRAME_BUDGET_MS)
            {
                try
                {
                    return Task.FromResult(operation());
                }
                catch (OperationCanceledException exception) when (exception.CancellationToken == cancellationToken)
                {
                    return Task.FromCanceled<T>(cancellationToken);
                }
                catch (Exception exception)
                {
                    return Task.FromException<T>(exception);
                }
            }

            return RunDelayedAsync(framework, operation, cancellationToken);
        }

        return framework.Run(operation, cancellationToken);
    }

    private static async Task<T> RunDelayedAsync<T>
    (
        IFramework        framework,
        Func<T>           operation,
        CancellationToken cancellationToken
    )
    {
        await framework.DelayTicks(1, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return operation();
    }

    /// <summary>按原顺序在框架线程执行工作项，约 4 毫秒后将剩余工作让到后续帧，并等待全部完成。</summary>
    public static Task RunAsync<T>
    (
        IReadOnlyList<T>  items,
        Action<T>         operation,
        CancellationToken cancellationToken = default
    ) => RunAsync(items, operation, null, cancellationToken);

    /// <summary>按约 4 毫秒预算分帧执行，并在每批结束后报告实际处理耗时；失败或取消也报告已执行批次。</summary>
    public static Task RunAsync<T>
    (
        IReadOnlyList<T>   items,
        Action<T>          operation,
        Action<TimeSpan>?  batchCompleted,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(operation);
        if (items.Count == 0)
            return Task.CompletedTask;

        var framework = Runtime.Current.Framework;
        var budget = PipelineBudget.Value;
        return RunAsync(async () =>
        {
            var index = 0;
            while (index < items.Count)
            {
                var startedAt = budget?.GetStartedAt(framework.LastUpdateUTC.Ticks) ?? Stopwatch.GetTimestamp();
                if (budget is not null && Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds >= FRAME_BUDGET_MS)
                {
                    await framework.DelayTicks(1, cancellationToken);
                    continue;
                }
                var batchStarted = batchCompleted is null ? 0 : Stopwatch.GetTimestamp();
                try
                {
                    do
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        operation(items[index++]);
                    }
                    while (index < items.Count && Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds < FRAME_BUDGET_MS);
                }
                finally
                {
                    batchCompleted?.Invoke(Stopwatch.GetElapsedTime(batchStarted));
                }
                if (index < items.Count)
                    await framework.DelayTicks(1, cancellationToken);
            }
        }, cancellationToken);
    }

    /// <summary>在框架线程依次完成各阶段，其数组工作跨阶段共用约 4 毫秒的每帧预算。</summary>
    public static Task RunPipelineAsync
    (
        IReadOnlyList<Func<Task>> stages,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(stages);
        return RunAsync(async () =>
        {
            var framework = Runtime.Current.Framework;
            var previous = PipelineBudget.Value;
            var budget = previous ?? new FrameBudget(cancellationToken);
            PipelineBudget.Value = budget;
            try
            {
                foreach (var stage in stages)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(budget.GetStartedAt(framework.LastUpdateUTC.Ticks)).TotalMilliseconds >= FRAME_BUDGET_MS)
                        await framework.DelayTicks(1, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    await stage();
                }
            }
            finally
            {
                PipelineBudget.Value = previous;
            }
        }, cancellationToken);
    }

    /// <summary>在框架线程按共享帧预算执行整个异步流水线，保持后续 await 在框架调度器上续行。</summary>
    public static Task<T> RunPipelineAsync<T>
    (
        Func<Task<T>>     operation,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);
        var framework = Runtime.Current.Framework;
        return framework.IsInFrameworkUpdateThread && TaskScheduler.Current == framework.GetTaskFactory().Scheduler
            ? ExecuteAsync()
            : framework.Run(ExecuteAsync, cancellationToken);

        async Task<T> ExecuteAsync()
        {
            var previous = PipelineBudget.Value;
            PipelineBudget.Value = previous ?? new FrameBudget(cancellationToken);
            try
            {
                return await operation();
            }
            finally
            {
                PipelineBudget.Value = previous;
            }
        }
    }

    internal static Task RunAsync(Func<Task> operation, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        var framework = Runtime.Current.Framework;
        return framework.IsInFrameworkUpdateThread && TaskScheduler.Current == framework.GetTaskFactory().Scheduler
            ? operation()
            : framework.Run(operation, cancellationToken);
    }

    /// <summary>在框架线程按整条流水线共用的 4 毫秒预算执行，每批开始前校验状态。</summary>
    internal static Task RunAsync
    (
        IEnumerable<Action> operations,
        Action beforeBatch,
        CancellationToken cancellationToken
    ) => RunAsync(async () =>
    {
        var framework = Runtime.Current.Framework;
        cancellationToken.ThrowIfCancellationRequested();
        using var iterator = operations.GetEnumerator();
        var hasNext = iterator.MoveNext();
        while (hasNext)
        {
            cancellationToken.ThrowIfCancellationRequested();
            beforeBatch();
            var startedAt = Stopwatch.GetTimestamp();
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                iterator.Current();
                hasNext = iterator.MoveNext();
            }
            while (hasNext && Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds < FRAME_BUDGET_MS);
            if (hasNext)
                await framework.DelayTicks(1, cancellationToken);
        }
    }, cancellationToken);

    private sealed class FrameBudget(CancellationToken cancellationToken)
    {
        private long frame;
        private long startedAt;

        internal CancellationToken CancellationToken { get; } = cancellationToken;

        internal long GetStartedAt(long currentFrame)
        {
            if (frame != currentFrame)
            {
                frame = currentFrame;
                startedAt = Stopwatch.GetTimestamp();
            }
            return startedAt;
        }
    }
}
