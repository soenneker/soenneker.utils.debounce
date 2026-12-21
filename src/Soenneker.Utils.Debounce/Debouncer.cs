using System;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Debounce.Abstract;

namespace Soenneker.Utils.Debounce;

/// <inheritdoc cref="IDebouncer"/>
public sealed class Debouncer : IDebouncer
{
    // The private timer is never replaced or exposed, so it also guards scheduling state.
    private readonly Timer _timer;

    private Delegate? _pendingAction;
    private CancellationToken _pendingToken;
    private int _runningCount;
    private TaskCompletionSource? _idleCompletion;
    private bool _disposed;
    private bool _lastScheduleWasFinite;

    private static readonly TimerCallback _tickCb = static s => _ = ((Debouncer) s!).Tick().Preserve();

    public Debouncer()
    {
        _timer = new Timer(_tickCb, this, Timeout.Infinite, Timeout.Infinite);
    }

    public void Debounce(int delayMs, Func<CancellationToken, Task> action, bool runLeading = false, CancellationToken cancellationToken = default)
        => Schedule(delayMs, action, runLeading, cancellationToken);

    public void Debounce(int delayMs, Action<CancellationToken> action, bool runLeading = false, CancellationToken cancellationToken = default)
        => Schedule(delayMs, action, runLeading, cancellationToken);

    public void Debounce(int delayMs, Action action, bool runLeading = false, CancellationToken cancellationToken = default)
        => Schedule(delayMs, action, runLeading, cancellationToken);

    private void Schedule(int delayMs, Delegate action, bool runLeading, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (delayMs < Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(delayMs));

        bool runNow;

        lock (_timer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool hadPending = _pendingAction is not null;
            _pendingAction = action;
            _pendingToken = cancellationToken;
            // A finite delay must always restart the countdown, even for the same duration.
            if (delayMs != Timeout.Infinite || _lastScheduleWasFinite)
            {
                _timer.Change(delayMs, Timeout.Infinite);
                _lastScheduleWasFinite = delayMs != Timeout.Infinite;
            }

            runNow = !hadPending && runLeading && _runningCount == 0;
            if (runNow)
                ReserveExecution();
        }

        if (runNow)
            _ = Execute(action, cancellationToken).Preserve();
    }

    private ValueTask Tick()
    {
        Delegate? action;
        CancellationToken token;
        bool run;

        lock (_timer)
        {
            action = _pendingAction;
            token = _pendingToken;
            _pendingAction = null;
            _pendingToken = default;

            run = !_disposed && action is not null && !token.IsCancellationRequested;
            if (run)
                ReserveExecution();
        }

        return run ? Execute(action!, token) : ValueTask.CompletedTask;
    }

    private async ValueTask Execute(Delegate action, CancellationToken outerCt)
    {
        try
        {
            // Dispatch only the winning callback, without wrapping every scheduled action.
            if (action is Action sync)
                sync();
            else if (action is Action<CancellationToken> cancellable)
                cancellable(outerCt);
            else
                await ((Func<CancellationToken, Task>)action)(outerCt).NoSync();
        }
        catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
        {
            /* expected – caller cancelled */
        }
        finally
        {
            CompleteExecution();
        }
    }

    private void ReserveExecution()
    {
        _runningCount++;
    }

    private void CompleteExecution()
    {
        TaskCompletionSource? completion = null;

        lock (_timer)
        {
            if (--_runningCount == 0)
            {
                completion = _idleCompletion;
                _idleCompletion = null;
            }
        }

        completion?.TrySetResult();
    }

    private Task? MarkDisposedAndGetRunningTask()
    {
        lock (_timer)
        {
            _disposed = true;
            _pendingAction = null;
            _pendingToken = default;
            if (_runningCount == 0)
                return null;

            return (_idleCompletion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    /// <summary>
    /// Releases resources used by the current instance.
    /// </summary>
    public void Dispose()
    {
        Task? runningTask = MarkDisposedAndGetRunningTask();
        _timer.Dispose();

        if (runningTask is not null)
        {
            try
            {
                runningTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                /* ignore – normal on dispose */
            }
        }
    }

    /// <summary>
    /// Asynchronously releases resources used by the current instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DisposeAsync()
    {
        Task? runningTask = MarkDisposedAndGetRunningTask();
        await _timer.DisposeAsync().NoSync();

        if (runningTask is not null)
        {
            try
            {
                await runningTask.NoSync();
            }
            catch (OperationCanceledException)
            {
                /* ignore – normal on dispose */
            }
        }
    }
}
