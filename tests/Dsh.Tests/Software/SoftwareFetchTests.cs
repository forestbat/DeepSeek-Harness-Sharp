using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dsh.Agent;
using Dsh.Runtime;
using Dsh.Software.Engine;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Storage;

namespace Dsh.Tests;

/** Tests streaming archive extraction, checksum verification, state store recovery, and permission-preserving file writes. */
public sealed class SoftwareFetchTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("software-fetch");

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public void OwnerOnlyStorage_PreservesExistingPermissionsOnAtomicTextUpdate()
    {
        var target = Path.Combine(_root, "sample.conf");
        OwnerOnlyStorage.WriteAtomicText(
            target,
            "first=1\n",
            OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);

        if (!OperatingSystem.IsWindows())
        {
            var initialMode = File.GetUnixFileMode(target);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, initialMode);
        }

        OwnerOnlyStorage.WriteAtomicText(target, "second=2\n");
        Assert.Equal("second=2\n", File.ReadAllText(target));

        if (!OperatingSystem.IsWindows())
        {
            var updatedMode = File.GetUnixFileMode(target);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, updatedMode);
        }
    }

    [Fact]
    public void ReleaseFetcher_MatchesAssetsCaseInsensitively_AndStateStorePrunesByTimestamp()
    {
        var matched = ReleaseFetcher.SelectMatchingAsset(
            [new ReleaseAssetInfo("Lazygit_1.0_Linux_x86_64.tar.gz", "https://example.invalid/lazygit.tar.gz")],
            ["lazygit_*_linux_x86_64.tar.gz"]);
        Assert.NotNull(matched);

        var store = new SoftwareStateStore(Path.Combine(_root, "prune-state"));
        for (var i = 0; i < 21; i++)
        {
            var id = i == 0 ? "zzzz-oldest" : i == 20 ? "0000-newest" : $"run-{i:D2}-{Guid.NewGuid():N}";
            store.SaveRun(new RunRecord(id, 1_000 + i, 1_000 + i, [], new Dictionary<string, UnitRecord>(StringComparer.Ordinal)));
        }
        store.PruneRuns();
        Assert.False(Directory.Exists(Path.Combine(store.LogsDir, "zzzz-oldest")));
        Assert.True(Directory.Exists(Path.Combine(store.LogsDir, "0000-newest")));
    }

    [Fact]
    public void SoftwareStateStore_BoundsCorruptStateBackupsAndSeparatesCacheDir()
    {
        var stateDir = Path.Combine(_root, "state");
        var cacheDir = Path.Combine(_root, "cache");
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(Path.Combine(stateDir, "state.json.broken-20260101000000"), "{legacy");

        var store = new SoftwareStateStore(stateDir, cacheDir);
        Assert.Equal(Path.Combine(cacheDir, "latest.json"), store.LatestFilePath);

        File.WriteAllText(store.StateFilePath, "{corrupt-1");
        _ = store.LoadState();
        File.WriteAllText(store.StateFilePath, "{corrupt-2");
        _ = store.LoadState();

        var backups = Directory.GetFiles(stateDir, "state.json.broken*");
        var single = Assert.Single(backups);
        Assert.Equal(Path.Combine(stateDir, "state.json.broken"), single);
        Assert.Equal("{corrupt-2", File.ReadAllText(single));
    }

    [Fact]
    public async Task ReleaseFetcher_VerifiesSha256AndStreamsShallowestTarGzAndZip()
    {
        var largePayload = new byte[128 * 1024];
        Random.Shared.NextBytes(largePayload);
        var tarPayload = CreateTarGz("nested/deep/demo", "ignore-me"u8.ToArray(), "demo-v1/demo", largePayload);
        var tarHash = Convert.ToHexStringLower(SHA256.HashData(tarPayload));
        var zipPayload = CreateZip("win/demo.exe", "windows-binary"u8.ToArray());
        var zipHash = Convert.ToHexStringLower(SHA256.HashData(zipPayload));

        var apiJson = $$"""
            {
              "tag_name": "v1.0.0",
              "assets": [
                {
                  "name": "demo-linux-x86_64.tar.gz",
                  "browser_download_url": "https://example.invalid/demo-linux-x86_64.tar.gz",
                  "digest": "sha256:{{tarHash}}"
                },
                {
                  "name": "demo-windows-x86_64.zip",
                  "browser_download_url": "https://example.invalid/demo-windows-x86_64.zip",
                  "digest": "sha256:{{zipHash}}"
                },
                {
                  "name": "demo-bad-x86_64.tar.gz",
                  "browser_download_url": "https://example.invalid/demo-bad-x86_64.tar.gz",
                  "digest": "sha256:{{new string('0', 64)}}"
                }
              ]
            }
            """;

        var runner = new FakeHttpRunner(new Dictionary<string, (int Code, byte[] Body)>(StringComparer.Ordinal)
        {
            ["https://api.github.com/repos/org/demo/releases/latest"] = (200, Encoding.UTF8.GetBytes(apiJson)),
            ["https://example.invalid/demo-linux-x86_64.tar.gz"] = (200, tarPayload),
            ["https://example.invalid/demo-windows-x86_64.zip"] = (200, zipPayload),
            ["https://example.invalid/demo-bad-x86_64.tar.gz"] = (200, tarPayload),
        });

        var linuxFacts = new SoftwareFacts("linux", "x86_64", "u", _root, _root, _root, ["bash"]);
        var linuxBinDir = Path.Combine(_root, "linux-bin");
        var installedLinux = await ReleaseFetcher.FetchAndInstallAsync(
            "org/demo", ["demo-linux-*.tar.gz"], ["demo"], linuxBinDir, Path.Combine(_root, "tmp"), linuxFacts, runner, null, TestContext.Current.CancellationToken);
        var placedLinux = Assert.Single(installedLinux);
        Assert.Equal(largePayload, File.ReadAllBytes(placedLinux));
        Assert.Empty(Directory.GetFiles(linuxBinDir, ".extract-*"));

        var winFacts = linuxFacts with { Os = "windows" };
        var winBinDir = Path.Combine(_root, "win-bin");
        var installedWin = await ReleaseFetcher.FetchAndInstallAsync(
            "org/demo", ["demo-windows-*.zip"], ["demo"], winBinDir, Path.Combine(_root, "tmp"), winFacts, runner, null, TestContext.Current.CancellationToken);
        var placedWin = Assert.Single(installedWin);
        Assert.EndsWith("demo.exe", placedWin, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("windows-binary", File.ReadAllText(placedWin));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseFetcher.FetchAndInstallAsync("org/demo", ["demo-bad-*.tar.gz"], ["demo"], linuxBinDir, Path.Combine(_root, "tmp"), linuxFacts, runner, null, TestContext.Current.CancellationToken));
    }

    private static byte[] CreateTarGz(string path1, byte[] data1, string path2, byte[] data2)
    {
        using MemoryStream ms = new();
        using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        {
            WriteTarEntry(tar, path1, data1);
            WriteTarEntry(tar, path2, data2);
        }
        return ms.ToArray();
    }

    private static void WriteTarEntry(TarWriter tar, string name, byte[] data)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(data),
        };
        tar.WriteEntry(entry);
    }

    private static byte[] CreateZip(string name, byte[] data)
    {
        using MemoryStream ms = new();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(name);
            using var s = entry.Open();
            s.Write(data);
        }
        return ms.ToArray();
    }

    private sealed class FakeHttpRunner(IReadOnlyDictionary<string, (int Code, byte[] Body)> responses) : ISoftwareCommandRunner
    {
        public int RecommendedConcurrency(int requestedJobs) => requestedJobs;
        public Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(new CommandOutput(0, "", ""));
        public Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken, ToolRunContext? runContext = null)
            => Task.FromResult(0);
        public Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken)
        {
            if (!responses.TryGetValue(url, out var r))
                return Task.FromResult(new HttpQueryResult((int)HttpStatusCode.NotFound, ""));
            return Task.FromResult(new HttpQueryResult(r.Code, Encoding.UTF8.GetString(r.Body)));
        }
        public async Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(targetDirectory);
            var (_, body) = responses[url];
            var path = Path.Combine(targetDirectory, $"{Guid.NewGuid():N}.bin");
            await File.WriteAllBytesAsync(path, body, cancellationToken);
            return new HttpDownloadResult(path, body.Length);
        }
    }
}
