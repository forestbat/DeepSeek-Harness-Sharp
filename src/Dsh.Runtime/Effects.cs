namespace Dsh.Runtime;

public sealed class EffectHandle
{
    private Func<Task>? _dispose;
    private bool _active = true;

    public string Label { get; }
    public bool IsActive => _active;

    internal EffectHandle(string label, Func<Task> dispose)
    {
        Label = label;
        _dispose = dispose;
    }

    public async Task DisposeAsync()
    {
        if (!_active) return;
        _active = false;
        var dispose = _dispose;
        _dispose = null;
        if (dispose is not null)
            await dispose().ConfigureAwait(false);
    }

    public void Dispose() => _ = Observe(DisposeAsync());

    private static async Task Observe(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // dispose 失败不应成为未处理异常
        }
    }
}

internal sealed class EffectScope
{
    private readonly List<EffectHandle> _effects = [];
    private readonly Lock _sync = new();
    private Task? _disposal;

    public void Add(EffectHandle handle)
    {
        lock (_sync)
            _effects.Add(handle);
    }

    /**
     * 同一批效应只释放一次: 并发的第二个调用方等第一次释放做完, 而不是看到空表就提前返回。
     * 停用插件与调度器因依赖变化触发的重建会同时走到这里, 先返回的一方会以为句柄已经还回去了。
     */
    public Task DisposeAllAsync(Action<Exception>? onError = null)
    {
        lock (_sync)
        {
            if (_disposal is { IsCompleted: false })
                return _disposal;
            var items = new List<EffectHandle>(_effects);
            _effects.Clear();
            items.Reverse();
            _disposal = DisposeAllCoreAsync(items, onError);
            return _disposal;
        }
    }

    private static async Task DisposeAllCoreAsync(List<EffectHandle> items, Action<Exception>? onError)
    {
        foreach (var item in items)
        {
            try
            {
                await item.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                onError?.Invoke(error);
            }
        }
    }

    internal static EffectHandle Normalize(object? result, string label)
    {
        return result switch
        {
            null => new EffectHandle(label, () => Task.CompletedTask),
            EffectHandle handle => handle,
            Action action => new EffectHandle(label, () =>
            {
                action();
                return Task.CompletedTask;
            }),
            Func<Task> asyncDispose => new EffectHandle(label, asyncDispose),
            IAsyncDisposable asyncDisposable => new EffectHandle(label, new RawAsyncDisposable(asyncDisposable).DisposeAsync),
            IDisposable disposable => new EffectHandle(label, new RawDisposable(disposable).DisposeAsync),
            IEnumerable<object?> items => new EffectHandle(label, () => DisposeMany(items, label)),
            _ => throw new RuntimeException("INVALID_EFFECT", $"invalid effect result from {label}: {result.GetType().Name}"),
        };
    }

    /** 包一层宿主类型:Dispose 时立即丢弃对插件对象的引用,避免协作式卸载时插件程序集被滞后引用。 */
    private sealed class RawAsyncDisposable(IAsyncDisposable target)
    {
        private IAsyncDisposable? _target = target;

        public Task DisposeAsync()
        {
            var current = _target;
            _target = null;
            return current is null ? Task.CompletedTask : current.DisposeAsync().AsTask();
        }
    }

    /** 包一层宿主类型:Dispose 时立即丢弃对插件对象的引用,避免协作式卸载时插件程序集被滞后引用。 */
    private sealed class RawDisposable(IDisposable target) : IDisposable
    {
        private IDisposable? _target = target;

        public void Dispose()
        {
            var current = _target;
            _target = null;
            current?.Dispose();
        }

        public Task DisposeAsync()
        {
            Dispose();
            return Task.CompletedTask;
        }
    }

    private static async Task DisposeMany(IEnumerable<object?> items, string label)
    {
        foreach (var item in items)
        {
            await Normalize(item, label).DisposeAsync().ConfigureAwait(false);
        }
    }
}
