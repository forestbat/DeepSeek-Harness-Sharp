using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence.Database;

namespace Dsh.Tests;

/**
 * 诊断: 宿主报告的日志字节数(投影缓存清单里的 logLength)在真实库上会不会变小。
 *
 * 缓存命中判据里有一条是"清单记的字节数不得大于现在这个字节数"; 若后台换帧(把碎帧合并成粗帧)
 * 会让这份日志的字节数变小, 那这条判据就会在一份没有回退的日志上把缓存判死。
 */
[Collection("Bench")]
[Trait("Category", "Bench")]
public sealed class SessionLogStampBenchTests
{
    [Fact(Explicit = true)]
    public async Task ReframingTheStoredLog_ReportsWhetherTheLogByteLengthCanShrink()
    {
        var source = Environment.GetEnvironmentVariable("DSH_DB_PATH")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions.db");
        var directory = Path.Combine(TempTree.RepositoryRoot, "artifacts", $"db-stamp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "sessions.db");
        File.Copy(source, database, overwrite: true);
        foreach (var suffix in new[] { "-log", "-wal", "-shm" })
        {
            if (File.Exists(source + suffix))
                File.Copy(source + suffix, database + suffix, overwrite: true);
        }
        try
        {
            using var persistence = new DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
            var ids = (Environment.GetEnvironmentVariable("DSH_DB_SESSIONS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(SessionId.Create).ToList();
            if (ids.Count == 0)
                ids = [.. persistence.List().OrderByDescending(snapshot => snapshot.EventCount ?? 0).Select(snapshot => snapshot.Header.Id).Take(4)];
            foreach (var id in ids)
            {
                var before = persistence.Stat(id);
                var needs = persistence.NeedsReframe(id);
                Console.WriteLine($"{id.Value}: size={before?.SizeBytes} revision={before?.Revision} events={before?.EventCount} needsReframe={needs}");
                if (!needs)
                    continue;
                var compacted = persistence.TryReframeStoredLog(id);
                var after = persistence.Stat(id);
                Console.WriteLine($"  reframed={compacted} size={after?.SizeBytes} revision={after?.Revision} events={after?.EventCount} "
                    + $"manifestLogLength={ManifestLogLength(id.Value)}");
                Console.Out.Flush();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string ManifestLogLength(string sessionId)
    {
        var manifest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dsh", "cache", "projection-cache", MachineSpec.LocalName, sessionId, "manifest.json");
        return File.Exists(manifest)
            ? System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest)).RootElement.GetProperty("logLength").ToString()
            : "(no cache)";
    }
}
