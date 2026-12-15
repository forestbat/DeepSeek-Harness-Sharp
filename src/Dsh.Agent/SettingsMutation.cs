using Dsh.Boot;
using Dsh.Llm;
using System.Text;
using Dsh.Runtime;
using Dsh.Transport;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Safety;

namespace Dsh.Safety;

public readonly record struct SettingsMutationRequest(string Path, string Before, string After, ToolRunContext Context);

public static class SettingsMutation
{
    public const string ServiceName = "settingsMutations";
    private const int ReadBufferBytes = 4096;

    public static Func<SettingsMutationRequest, Func<string, CancellationToken, Task>, CancellationToken, Task> RequireCommit(ToolRunContext run)
        => (run.Agent?.Ctx ?? run.HostContext)?.Get<Func<SettingsMutationRequest, Func<string, CancellationToken, Task>, CancellationToken, Task>>(ServiceName, false)
            ?? throw new InvalidOperationException("Settings mutations require the active approval service.");

    public static async Task<string> ReadTextAsync(string path, CancellationToken signal)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: ReadBufferBytes, options: FileOptions.Asynchronous);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(signal).ConfigureAwait(false);
    }

    public static async Task WriteTextAsync(string path, string? before, string after, ToolRunContext run,
        FileMode mode = FileMode.Create, CancellationToken? signal = null)
    {
        using var fused = FusedSignal.Fuse(run.Signal, signal ?? default);
        var token = fused.Token;
        var context = run.Agent?.Ctx ?? run.HostContext;
        var active = (context?.GetProp("harnessOptions") as HarnessOptions)?.Home.SettingsFile;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var isSettings = active is not null && comparer.Equals(CanonicalFilePath.Canonicalize(path), CanonicalFilePath.Canonicalize(active));
        if (isSettings)
        {
            var commit = RequireCommit(run);
            if (before is null)
            {
                before = File.Exists(path)
                    ? await SafetyFileAccess.ReadTextAsync(path, run, token, settings: new SettingsApproval()).ConfigureAwait(false)
                    : "";
                if (mode == FileMode.Append) after = $"{before}{after}";
            }
            await commit(new(path, before, after, run),
                (temporary, cancellation) => WriteFileAsync(temporary, after, FileMode.Create, cancellation), token).ConfigureAwait(false);
        }
        else
        {
            await SafetyFileAccess.AuthorizeAsync(path, "write", run, token).ConfigureAwait(false);
            await WriteOrdinaryFileAsync(path, after, mode, token).ConfigureAwait(false);
            run.RecordFileChange(path);
        }
    }

    /** Returns true when path itself is a symlink or reparse point, including dangling links. */
    public static bool IsSymlink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.LinkTarget is not null
                || (info.Attributes != (FileAttributes)(-1) && (info.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /** Deletes an ordinary file after verifying it is not a symlink, protected settings file, or unauthorized path. */
    public static async Task DeleteFileAsync(string path, ToolRunContext run, CancellationToken? signal = null)
    {
        using var fused = FusedSignal.Fuse(run.Signal, signal ?? default);
        var token = fused.Token;
        if (IsSymlink(path))
            throw new HarnessException($"refusing to delete symlink: {path}", "PATCH_SYMLINK_SOURCE");
        if (IsActiveSettingsFile(path, run))
            throw new HarnessException($"refusing to delete protected settings file: {path}", "FS_PROTECTED");
        await SafetyFileAccess.AuthorizeAsync(path, "write", run, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (IsSymlink(path))
            throw new HarnessException($"refusing to delete symlink: {path}", "PATCH_SYMLINK_SOURCE");
        FilePathAccess.DemandOrdinaryFile(path, allowMissing: false);
        File.Delete(path);
        run.RecordFileChange(path);
    }

    /** Moves an ordinary file to a distinct destination with updated contents, rejecting symlinks and self-moves. */
    public static async Task MoveFileAsync(string sourcePath, string destinationPath, string? beforeSource, string afterDestination,
        ToolRunContext run, CancellationToken? signal = null)
    {
        using var fused = FusedSignal.Fuse(run.Signal, signal ?? default);
        var token = fused.Token;
        if (IsSymlink(sourcePath))
            throw new HarnessException($"refusing to move symlink source: {sourcePath}", "PATCH_SYMLINK_SOURCE");
        if (CanonicalFilePath.SameFile(sourcePath, destinationPath))
            throw new HarnessException($"source and destination refer to the same target: {destinationPath}", "FS_SAME_TARGET");
        if (IsSymlink(destinationPath))
            throw new HarnessException($"refusing to overwrite symlink destination: {destinationPath}", "PATCH_SYMLINK_SOURCE");
        if (IsActiveSettingsFile(sourcePath, run))
            throw new HarnessException($"refusing to move protected settings file: {sourcePath}", "FS_PROTECTED");

        FilePathAccess.DemandOrdinaryFile(sourcePath, allowMissing: false);
        FilePathAccess.DemandOrdinaryFile(destinationPath, allowMissing: true);
        await SafetyFileAccess.AuthorizeAsync(sourcePath, "write", run, token).ConfigureAwait(false);
        var beforeDestination = IsActiveSettingsFile(destinationPath, run) && File.Exists(destinationPath)
            ? await ReadTextAsync(destinationPath, token).ConfigureAwait(false)
            : null;
        await WriteTextAsync(destinationPath, beforeDestination, afterDestination, run, FileMode.Create, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (IsSymlink(sourcePath))
            throw new HarnessException($"refusing to delete symlink: {sourcePath}", "PATCH_SYMLINK_SOURCE");
        FilePathAccess.DemandOrdinaryFile(sourcePath, allowMissing: false);
        File.Delete(sourcePath);
        run.RecordFileChange(sourcePath);
    }

    private static bool IsActiveSettingsFile(string path, ToolRunContext run)
    {
        var context = run.Agent?.Ctx ?? run.HostContext;
        var active = (context?.GetProp("harnessOptions") as HarnessOptions)?.Home.SettingsFile;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return active is not null && comparer.Equals(CanonicalFilePath.Canonicalize(path), CanonicalFilePath.Canonicalize(active));
    }

    private static async Task WriteOrdinaryFileAsync(string path, string text, FileMode mode, CancellationToken signal)
    {
        if (mode is not (FileMode.Create or FileMode.CreateNew or FileMode.Open))
        {
            await WriteFileAsync(path, text, mode, signal).ConfigureAwait(false);
            return;
        }
        signal.ThrowIfCancellationRequested();
        FilePathAccess.DemandOrdinaryFile(path, allowMissing: mode != FileMode.Open);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            await using (var stream = OwnerOnlyFiles.Create(temporary))
            {
                ownsTemporary = true;
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                await writer.WriteAsync(text.AsMemory(), signal).ConfigureAwait(false);
                await writer.FlushAsync(signal).ConfigureAwait(false);
            }
            signal.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows() && mode == FileMode.Open)
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
            if (mode == FileMode.CreateNew)
                File.Move(temporary, path);
            else if (mode == FileMode.Open || File.Exists(path))
                File.Replace(temporary, path, destinationBackupFileName: null);
            else
                File.Move(temporary, path);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
                File.Delete(temporary);
        }
    }

    private static async Task WriteFileAsync(string path, string text, FileMode mode, CancellationToken signal)
    {
        signal.ThrowIfCancellationRequested();
        FilePathAccess.DemandOrdinaryFile(path, allowMissing: mode != FileMode.Open);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows()
            && mode is FileMode.Create or FileMode.CreateNew or FileMode.OpenOrCreate or FileMode.Append)
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(text.AsMemory(), signal).ConfigureAwait(false);
        await writer.FlushAsync(signal).ConfigureAwait(false);
        if (mode == FileMode.Open)
            stream.SetLength(stream.Position);
    }
}

