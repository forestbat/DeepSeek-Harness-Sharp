using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Dsh.NtfsOffline;

/// <summary>Adapts an incremental directory-index build callback to an async stream with backpressure-free publication.</summary>
internal static class DirectoryIndexStreaming
{
    internal static IAsyncEnumerable<IndexedDirectory> Run(
        Func<Action<string, IReadOnlyList<DirectoryIndexEntry>>, CancellationToken, IDirectoryIndex> build,
        CancellationToken cancellationToken = default)
    {
        var (directories, completion) = RunWithResult(build, cancellationToken);
        _ = completion.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return directories;
    }

    internal static (IAsyncEnumerable<IndexedDirectory> Directories, Task<IDirectoryIndex> Completion) RunWithResult(
        Func<Action<string, IReadOnlyList<DirectoryIndexEntry>>, CancellationToken, IDirectoryIndex> build,
        CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<IndexedDirectory>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        var completion = new TaskCompletionSource<IDirectoryIndex>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() =>
        {
            try
            {
                var index = build(
                    (relative, entries) => channel.Writer.TryWrite(new IndexedDirectory(relative, entries)),
                    cancellationToken);
                channel.Writer.TryComplete();
                completion.TrySetResult(index);
            }
            catch (OperationCanceledException)
            {
                channel.Writer.TryComplete();
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception error)
            {
                channel.Writer.TryComplete(error);
                completion.TrySetException(error);
            }
        }, CancellationToken.None);
        return (Read(channel.Reader, cancellationToken), completion.Task);
    }

    private static async IAsyncEnumerable<IndexedDirectory> Read(ChannelReader<IndexedDirectory> reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var directory in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return directory;
    }
}
