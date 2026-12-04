using System;
using System.Threading;
using System.Threading.Tasks;

namespace UnitySync.Common;

/// <summary>
/// Long file work (cache dedupe, texture compression) on a below-normal-priority thread, one run at a time, with a
/// progress count for the UI. A failure is logged and reported through <see cref="OnFailed"/>; unload cancels the run
/// and waits briefly for it.
/// </summary>
internal abstract class BackgroundJob : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private CancellationTokenSource? run;
    private Task? work;
    private int done;
    private volatile int total;
    private volatile string? error;

    /// <summary>Items handled so far in the current run, and how many there are.</summary>
    public int Done => Volatile.Read(ref done);

    public int Total => total;

    /// <summary>Why the last run failed, if it did.</summary>
    public string? Error => error;

    /// <summary>A run is in progress.</summary>
    public bool Busy => work is { IsCompleted: false };

    /// <summary>The current run was stopped by <see cref="Cancel"/> (not by unload).</summary>
    public bool Cancelled { get; private set; }

    /// <summary>Thread name, and the label in the log.</summary>
    protected abstract string Name { get; }

    /// <summary>Starts a run unless one is going. <paramref name="setup"/> runs first, on the caller's thread.</summary>
    protected bool Start(Action<CancellationToken> action, Action? setup = null)
    {
        lock (gate)
        {
            if (Busy)
                return false;
            done = 0;
            total = 0;
            error = null;
            Cancelled = false;
            setup?.Invoke();
            run?.Dispose();
            run = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            var token = run.Token;
            var tcs = new TaskCompletionSource();
            var thread = new Thread(() =>
            {
                try
                {
                    action(token);
                }
                catch (OperationCanceledException)
                {
                    Cancelled = !stopping.IsCancellationRequested;
                }
                catch (Exception ex)
                {
                    Plugin.Log.Error(ex, $"[UnitySync] {Name} failed");
                    error = ex.Message;
                    OnFailed();
                }
                tcs.TrySetResult();
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"UnitySync {Name}",
            };
            work = tcs.Task;
            thread.Start();
            return true;
        }
    }

    /// <summary>Stops the current run at its next check (work done so far stays done).</summary>
    public void Cancel() => run?.Cancel();

    protected void SetTotal(int value) => total = value;

    protected void Step() => Interlocked.Increment(ref done);

    /// <summary>Puts the job in its failed state (the message is in <see cref="Error"/>).</summary>
    protected abstract void OnFailed();

    /// <summary>Reports a failure found before or outside a run.</summary>
    protected void Fail(string message)
    {
        error = message;
        OnFailed();
    }

    public void Dispose()
    {
        stopping.Cancel();
        try
        {
            work?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // shutting down
        }
        run?.Dispose();
        stopping.Dispose();
    }
}
