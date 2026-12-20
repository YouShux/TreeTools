namespace TreeTools.Threading;

public partial class TaskHelper
{
    #region 同步

    /// <summary>将任务封装对象加入队列。</summary>
    public void Enqueue
    (
        TaskHelperTask task,
        int            weight = 0
    )
    {
        ArgumentNullException.ThrowIfNull(task);
        EnqueueCore(() => task, weight);
    }

    /// <summary>将同步任务加入队列，返回 true 表示完成、false 表示下一帧重试；timeoutMS 小于等于 0 时不超时。</summary>
    public void Enqueue
    (
        Func<bool>          task,
        string?             name               = null,
        int                 timeoutMS          = 0,
        TaskAbortBehaviour? timeoutBehaviour   = null,
        TaskAbortBehaviour? exceptionBehaviour = null,
        Action?             timeoutAction      = null,
        Action?             exceptionAction    = null,
        int                 weight             = 0
    )
    {
        EnqueueCore(() => new(task, name, timeoutMS, timeoutBehaviour, exceptionBehaviour, timeoutAction, exceptionAction), weight);
    }

    /// <summary>将一次性同步操作加入队列；timeoutMS 小于等于 0 时不超时。</summary>
    public void Enqueue
    (
        Action              task,
        string?             name               = null,
        int                 timeoutMS          = 0,
        TaskAbortBehaviour? timeoutBehaviour   = null,
        TaskAbortBehaviour? exceptionBehaviour = null,
        Action?             timeoutAction      = null,
        Action?             exceptionAction    = null,
        int                 weight             = 0
    ) =>
        Enqueue
        (
            () =>
            {
                task();
                return true;
            },
            name,
            timeoutMS,
            timeoutBehaviour,
            exceptionBehaviour,
            timeoutAction,
            exceptionAction,
            weight
        );

    /// <summary>将可能返回 null 的同步任务加入队列，true 完成、null/false 重试；timeoutMS 小于等于 0 时不超时。</summary>
    public void Enqueue
    (
        Func<bool?>         task,
        string?             name               = null,
        int                 timeoutMS          = 0,
        TaskAbortBehaviour? timeoutBehaviour   = null,
        TaskAbortBehaviour? exceptionBehaviour = null,
        Action?             timeoutAction      = null,
        Action?             exceptionAction    = null,
        int                 weight             = 0
    ) =>
        Enqueue(() => task() ?? false, name, timeoutMS, timeoutBehaviour, exceptionBehaviour, timeoutAction, exceptionAction, weight);

    #endregion

    #region 异步

    /// <summary>将异步任务加入队列，返回 true 完成、false 下一帧重试；timeoutMS 小于等于 0 时不超时。</summary>
    public void EnqueueAsync
    (
        Func<CancellationToken, Task<bool>> asyncTask,
        string?                             name               = null,
        int                                 timeoutMS          = 0,
        TaskAbortBehaviour?                 timeoutBehaviour   = null,
        TaskAbortBehaviour?                 exceptionBehaviour = null,
        Action?                             timeoutAction      = null,
        Action?                             exceptionAction    = null,
        int                                 weight             = 0
    )
    {
        EnqueueCore(() => new(asyncTask, name, timeoutMS, timeoutBehaviour, exceptionBehaviour, timeoutAction, exceptionAction), weight);
    }

    /// <summary>将不返回结果的异步任务加入队列；timeoutMS 小于等于 0 时不超时。</summary>
    public void EnqueueAsync
    (
        Func<CancellationToken, Task> asyncTask,
        string?                       name               = null,
        int                           timeoutMS          = 0,
        TaskAbortBehaviour?           timeoutBehaviour   = null,
        TaskAbortBehaviour?           exceptionBehaviour = null,
        Action?                       timeoutAction      = null,
        Action?                       exceptionAction    = null,
        int                           weight             = 0
    ) =>
        EnqueueAsync
        (
            async ct =>
            {
                await asyncTask(ct);
                return true;
            },
            name,
            timeoutMS,
            timeoutBehaviour,
            exceptionBehaviour,
            timeoutAction,
            exceptionAction,
            weight
        );

    /// <summary>将可能返回 null 的异步任务加入队列，true 完成、null/false 重试；timeoutMS 小于等于 0 时不超时。</summary>
    public void EnqueueAsync
    (
        Func<CancellationToken, Task<bool?>> asyncTask,
        string?                              name               = null,
        int                                  timeoutMS          = 0,
        TaskAbortBehaviour?                  timeoutBehaviour   = null,
        TaskAbortBehaviour?                  exceptionBehaviour = null,
        Action?                              timeoutAction      = null,
        Action?                              exceptionAction    = null,
        int                                  weight             = 0
    ) =>
        EnqueueAsync(async ct => await asyncTask(ct) ?? false, name, timeoutMS, timeoutBehaviour, exceptionBehaviour, timeoutAction, exceptionAction, weight);

    /// <summary>将不接受 CancellationToken 的异步任务加入队列，true 完成、false 下一帧重试；timeoutMS 小于等于 0 时不超时。</summary>
    public void EnqueueAsync
    (
        Func<Task<bool>>    asyncTask,
        string?             name               = null,
        int                 timeoutMS          = 0,
        TaskAbortBehaviour? timeoutBehaviour   = null,
        TaskAbortBehaviour? exceptionBehaviour = null,
        Action?             timeoutAction      = null,
        Action?             exceptionAction    = null,
        int                 weight             = 0
    ) =>
        EnqueueAsync(_ => asyncTask(), name, timeoutMS, timeoutBehaviour, exceptionBehaviour, timeoutAction, exceptionAction, weight);

    /// <summary>将不接受 CancellationToken 且不返回结果的异步任务加入队列；timeoutMS 小于等于 0 时不超时。</summary>
    public void EnqueueAsync
    (
        Func<Task>          asyncTask,
        string?             name               = null,
        int                 timeoutMS          = 0,
        TaskAbortBehaviour? timeoutBehaviour   = null,
        TaskAbortBehaviour? exceptionBehaviour = null,
        Action?             timeoutAction      = null,
        Action?             exceptionAction    = null,
        int                 weight             = 0
    ) =>
        EnqueueAsync
        (
            async _ =>
            {
                await asyncTask();
                return true;
            },
            name,
            timeoutMS,
            timeoutBehaviour,
            exceptionBehaviour,
            timeoutAction,
            exceptionAction,
            weight
        );

    #endregion

    /// <summary>延迟执行下一个任务。</summary>
    public void DelayNext
    (
        int     delayMS,
        string? uniqueName = null,
        int     weight = 0
    )
    {
        if (delayMS <= 0) return;

        EnqueueAsync
        (
            async ct => await Task.Delay(delayMS, ct).ConfigureAwait(false),
            $"{uniqueName} (延迟 {delayMS} 毫秒)",
            weight: weight
        );
    }

    /// <summary>随机延迟执行下一个任务。</summary>
    public void DelayNext
    (
        int     minDelayMS,
        int     maxDelayMS,
        string? uniqueName = null,
        int     weight = 0
    )
    {
        if (maxDelayMS < minDelayMS)
            throw new ArgumentOutOfRangeException(nameof(maxDelayMS));

        DelayNext((int)Random.Shared.NextInt64(minDelayMS, (long)maxDelayMS + 1), uniqueName, weight);
    }
}
