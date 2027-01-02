using Dsh.Core;
using Dsh.Runtime;
using Dsh.Agent;
using Dsh.Safety;

namespace Dsh.Memory;

/** 文件后端:项目记忆存在一个 markdown 文件里(默认 项目根/.dsh-memory.md)。 */
public sealed class FileMemoryStore(string path) : IMemoryStore
{
    private (long Length, DateTime LastWriteUtc, string Text)? _cached;

    public string Description => path;

    /**
     * 文件没变(长度与修改时间都相同)就复用上次读到的文本: 注入索引每一步都会读一次整份记忆。
     * 带 ToolRunContext 的读取仍然每次先过文件读授权, 授权之后才复用缓存。
     */
    public async Task<string?> GetAsync(CancellationToken cancellationToken = default, ToolRunContext? run = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new FileInfo(path);
        if (run is null && !info.Exists)
        {
            _cached = null;
            return null;
        }
        if (_cached is { } cached && info.Exists && cached.Length == info.Length && cached.LastWriteUtc == info.LastWriteTimeUtc)
        {
            if (run is not null)
                await SafetyFileAccess.AuthorizeAsync(path, "read", run, cancellationToken).ConfigureAwait(false);
            return cached.Text;
        }
        var text = await ReadAsync(cancellationToken, run).ConfigureAwait(false);
        _cached = text is null ? null : (info.Length, info.LastWriteTimeUtc, text);
        return text;
    }

    private async Task<string?> ReadAsync(CancellationToken cancellationToken, ToolRunContext? run)
    {
        if (run is not null)
        {
            try
            {
                return await SafetyFileAccess.ReadTextAsync(path, run, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (PathAbsence.IsAbsent(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                run.Signal.ThrowIfCancellationRequested();
                return null;
            }
        }
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (PathAbsence.IsAbsent(error))
        {
            return null;
        }
    }

    public async Task SetAsync(string text, CancellationToken cancellationToken = default, ToolRunContext? run = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _cached = null;
        if (run is not null)
        {
            await SettingsMutation.WriteTextAsync(path, null, text, run, signal: cancellationToken).ConfigureAwait(false);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = $"{path}.tmp";
        await File.WriteAllTextAsync(temporary, text, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(temporary, path, overwrite: true);
    }
}
