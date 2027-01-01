using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace Dsh.Tests;

/** Runs projected-workspace operations in a separate process so ProjFS delivers notifications to the provider. */
internal static class ProjFsWorkspaceConsumer
{
    internal const string Argument = "--projfs-workspace-consumer";

    internal static async Task<int> RunAsync(string[] arguments)
    {
        try
        {
            switch (arguments[1])
            {
                case "mixed":
                    await MixedAsync(arguments[2], arguments[3]);
                    break;
                case "write":
                    await File.WriteAllTextAsync(Path.Combine(arguments[2], arguments[3]), arguments[4]);
                    break;
                case "delete":
                    File.Delete(Path.Combine(arguments[2], arguments[3]));
                    break;
                case "denied":
                    await DeniedAsync(arguments[2], arguments[3]);
                    break;
                default:
                    throw new ArgumentException($"unknown ProjFS consumer mode: {arguments[1]}");
            }
            await Console.Out.WriteLineAsync("consumer=ok");
            return 0;
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync($"consumer error: {error}");
            return 1;
        }
    }

    private static async Task MixedAsync(string view, string real)
    {
        var existingReal = Path.Combine(real, ".appinfo");
        var existingView = Path.Combine(view, ".appinfo");
        Check(await File.ReadAllTextAsync(existingReal) == await File.ReadAllTextAsync(existingView),
            "existing file content mismatch");
        using (var mapped = MemoryMappedFile.CreateFromFile(existingView, FileMode.Open, null, 0,
                   MemoryMappedFileAccess.Read))
        using (var accessor = mapped.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
        {
            var mappedBytes = new byte[new FileInfo(existingReal).Length];
            accessor.ReadArray(0, mappedBytes, 0, mappedBytes.Length);
            Check((await File.ReadAllBytesAsync(existingReal)).AsSpan().SequenceEqual(mappedBytes),
                "memory mapped content mismatch");
        }

        var probeReal = Path.Combine(real, "dsh-projfs-semantic-probe.txt");
        var probeView = Path.Combine(view, "dsh-projfs-semantic-probe.txt");
        var renamedReal = Path.Combine(real, "dsh-projfs-semantic-renamed.txt");
        var renamedView = Path.Combine(view, "dsh-projfs-semantic-renamed.txt");
        var hardlinkView = Path.Combine(view, "dsh-projfs-semantic-hardlink.txt");
        await File.WriteAllTextAsync(probeView, "view-first");
        Check(await File.ReadAllTextAsync(probeReal) == "view-first", "new file did not reach real backing");
        await File.WriteAllTextAsync(probeReal, "external-modified-content");
        Check(await WaitTextAsync(probeView, "external-modified-content"),
            "external modification was not visible through view");
        Check(new FileInfo(probeView).Length == new FileInfo(probeReal).Length,
            "external length change was not visible through view");
        File.Move(probeView, renamedView, overwrite: true);
        Check(!File.Exists(probeReal), "rename left old backing file");
        Check(await File.ReadAllTextAsync(renamedReal) == "external-modified-content",
            "rename did not move backing content");
        File.Delete(renamedView);
        Check(!File.Exists(renamedReal), "delete left backing file");

        await File.WriteAllTextAsync(probeView, "ads-main");
        await File.WriteAllTextAsync(probeView + ":meta", "ads-stream");
        Check(await File.ReadAllTextAsync(probeView) == "ads-main", "main stream mismatch");
        Check(await File.ReadAllTextAsync(probeView + ":meta") == "ads-stream", "view stream mismatch");
        Check(await File.ReadAllTextAsync(probeReal) == "ads-main", "real main stream mismatch");
        Check(!File.Exists(probeReal + ":meta"), "ProjFS does not notify alternate data streams, so backing must not pretend to own it");

        using (var locked = new FileStream(probeView, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = false;
            try
            {
                await using var second = new FileStream(probeView, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            catch (IOException)
            {
                blocked = true;
            }
            Check(blocked, "exclusive lock did not block a second writer");
            locked.SetLength(0);
            await locked.WriteAsync("locked"u8.ToArray());
        }
        Check(await File.ReadAllTextAsync(probeReal) == "locked", "locked write did not reach backing");

        var concurrent = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
        {
            var name = $"dsh-projfs-concurrent-{index}.txt";
            var path = Path.Combine(view, name);
            await File.WriteAllTextAsync(path, $"content-{index}");
            Check(await File.ReadAllTextAsync(Path.Combine(real, name)) == $"content-{index}",
                $"concurrent file {index} mismatch");
            File.Delete(path);
            Check(!File.Exists(Path.Combine(real, name)), $"concurrent file {index} delete mismatch");
        })).ToArray();
        await Task.WhenAll(concurrent);

        Check(!CreateHardLinkW(hardlinkView, probeView, IntPtr.Zero), "hardlink was not rejected");
        Check(!File.Exists(hardlinkView), "rejected hardlink left view entry");
        Check(!File.Exists(Path.Combine(real, "dsh-projfs-semantic-hardlink.txt")), "rejected hardlink left backing entry");
        Check(!File.Exists(Path.Combine(view, ".port")), "reparse point was projected into view");
        Check(!Directory.EnumerateFileSystemEntries(view).Select(Path.GetFileName)
                .Contains(".port", StringComparer.OrdinalIgnoreCase),
            "reparse point appeared in view enumeration");
        File.Delete(probeView);
        Check(!File.Exists(probeReal), "probe delete left backing file");
    }

    private static async Task DeniedAsync(string view, string relative)
    {
        var path = Path.Combine(view, relative);
        try
        {
            await File.WriteAllTextAsync(path, "denied");
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            Check(!File.Exists(path), "denied write left a view entry");
            return;
        }
        for (var attempt = 0; attempt < 100 && File.Exists(path); attempt++)
            await Task.Delay(10);
        Check(!File.Exists(path), "denied write left a view entry");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task<bool> WaitTextAsync(string path, string expected)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            try
            {
                if (await File.ReadAllTextAsync(path) == expected)
                    return true;
            }
            catch (IOException)
            {
            }
            await Task.Delay(10);
        }
        return false;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
}
