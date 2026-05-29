namespace Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

internal sealed class SingleThreadSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly object _gate = new();

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (_gate)
        {
            _queue.Enqueue((d, state));
            Monitor.Pulse(_gate);
        }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Environment.CurrentManagedThreadId == Environment.CurrentManagedThreadId)
        {
            d(state);
            return;
        }

        var mre = new ManualResetEventSlim(false);
        Exception? ex = null;
        Post(s =>
        {
            try { d(s); }
            catch (Exception e) { ex = e; }
            finally { mre.Set(); }
        }, state);
        mre.Wait();

        if (ex is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
    }

    public void Run(Func<Task> asyncMain)
    {
        var task = asyncMain();

        while (!task.IsCompleted)
        {
            (SendOrPostCallback Callback, object? State) item;
            lock (_gate)
            {
                while (_queue.Count == 0)
                {
                    Monitor.Wait(_gate, TimeSpan.FromMilliseconds(10));
                    if (task.IsCompleted) goto done;
                }
                item = _queue.Dequeue();
            }

            item.Callback(item.State);
        }

    done:
        while (true)
        {
            (SendOrPostCallback Callback, object? State) item;
            lock (_gate)
            {
                if (_queue.Count == 0) break;
                item = _queue.Dequeue();
            }
            item.Callback(item.State);
        }

        task.GetAwaiter().GetResult();
    }
}
