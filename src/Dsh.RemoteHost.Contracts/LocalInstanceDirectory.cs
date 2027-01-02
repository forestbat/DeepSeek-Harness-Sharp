using System.Diagnostics;
using System.Text.Json;
using Dsh.Core;
using Dsh.Transport;

namespace Dsh.RemoteHost;

/**
 * Tracks live local dsharp host instances in an owner-only directory so sibling hosts across different homes discover one another.
 * Authentication stays bound to each instance's existing LocalEndpointToken file.
 */
public static class LocalInstanceDirectory
{
    public static string DefaultRoot()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(baseDir, "dsh", "instances");
    }

    public static IDisposable Register(
        string homePath,
        string endpointPath,
        string? label = null,
        string? directory = null,
        int? pid = null)
    {
        var root = directory ?? DefaultRoot();
        OwnerOnlyFiles.EnsureDirectory(root);
        var processId = pid ?? Environment.ProcessId;
        var instanceId = $"host-{processId}-{Guid.NewGuid():N}"[..24];
        var record = new LocalHostInstanceRecord(
            instanceId,
            processId,
            Path.GetFullPath(homePath),
            Path.GetFullPath(endpointPath),
            label,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var filePath = Path.Combine(root, $"{instanceId}.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, DshCoreJsonContext.Default.LocalHostInstanceRecord);
        OwnerOnlyFiles.WriteAtomic(filePath, bytes);
        return new RegistrationHandle(filePath);
    }

    public static IReadOnlyList<LocalHostInstanceRecord> ListLive(string? directory = null, bool pruneDead = true)
    {
        var root = directory ?? DefaultRoot();
        if (!Directory.Exists(root))
            return [];
        var live = new List<LocalHostInstanceRecord>();
        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            LocalHostInstanceRecord? record = null;
            try
            {
                record = JsonSerializer.Deserialize(File.ReadAllBytes(file), DshCoreJsonContext.Default.LocalHostInstanceRecord);
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                TryDelete(file, pruneDead);
                continue;
            }
            if (record is null || !IsRecordAlive(record))
            {
                TryDelete(file, pruneDead);
                continue;
            }
            live.Add(record);
        }
        return [.. live.OrderBy(item => item.StartedAt).ThenBy(item => item.InstanceId, StringComparer.Ordinal)];
    }

    private static bool IsRecordAlive(LocalHostInstanceRecord record)
    {
        if (record.Pid <= 0 || string.IsNullOrWhiteSpace(record.EndpointPath))
            return false;
        if (!File.Exists(record.EndpointPath))
            return false;
        try
        {
            using var process = Process.GetProcessById(record.Pid);
            return !process.HasExited;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void TryDelete(string file, bool pruneDead)
    {
        if (!pruneDead)
            return;
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
        }
    }

    private sealed class RegistrationHandle(string filePath) : IDisposable
    {
        public void Dispose() => TryDelete(filePath, pruneDead: true);
    }
}
