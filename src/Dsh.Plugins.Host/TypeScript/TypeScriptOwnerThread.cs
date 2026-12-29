#pragma warning disable SHARPTS_HOSTING001

using System.Collections.Concurrent;
using Dsh.Runtime;
using SharpTS.Hosting;

namespace Dsh.Plugins;

/** One dedicated owner thread per TypeScript plugin runtime, matching SharpTS hosted thread affinity. */
internal sealed class TypeScriptOwnerThread : ISharpTSHostDispatcher, IDisposable
{
    private readonly BlockingCollection<Action> _queue = [];
    private readonly Thread _thread;
    private readonly Action<Exception> _reportFailure;
    private int _ownerThreadId;
    private int _disposed;
    private int _started;

    public TypeScriptOwnerThread(string name, Action<Exception> reportFailure)
    {
        _reportFailure = reportFailure;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = name,
        };
    }

    public void Start()
    {
        Interlocked.Exchange(ref _started, 1);
        _thread.Start();
    }

    private void Run()
    {
        _ownerThreadId = Environment.CurrentManagedThreadId;
        try
        {
            foreach (var action in _queue.GetConsumingEnumerable())
            {
                try
                {
                    action();
                }
                catch (Exception error)
                {
                    _reportFailure(error);
                }
            }
        }
        finally
        {
            Dsh.Plugins.TypeScript.Contracts.HostBridge.Unbind();
        }
    }

    public bool CheckAccess() => Environment.CurrentManagedThreadId == _ownerThreadId;

    public void Post(Action hostTurn)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            _queue.Add(hostTurn);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public ISharpTSScheduledWork Schedule(TimeSpan delay, Action hostTurn)
    {
        var work = new ScheduledWork();
        work.Timer = new Timer(_ =>
        {
            if (!work.Cancelled)
                Post(hostTurn);
        }, null, delay < TimeSpan.Zero ? TimeSpan.Zero : delay, Timeout.InfiniteTimeSpan);
        return work;
    }

    public async Task<T> InvokeAsync<T>(Func<T> callback, CancellationToken cancellationToken)
    {
        if (CheckAccess())
            return callback();
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(TypeScriptOwnerThread));
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        Post(() =>
        {
            if (completion.Task.IsCompleted)
                return;
            try
            {
                completion.TrySetResult(callback());
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        });
        return await completion.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _queue.CompleteAdding();
        if (Volatile.Read(ref _started) != 0 && !CheckAccess())
            _thread.Join(PluginScheduler.DefaultUnloadTimeout);
    }

    private sealed class ScheduledWork : ISharpTSScheduledWork
    {
        public Timer? Timer;
        public volatile bool Cancelled;

        public void Cancel()
        {
            Cancelled = true;
            Timer?.Dispose();
        }

        public void Dispose() => Cancel();
    }
}
