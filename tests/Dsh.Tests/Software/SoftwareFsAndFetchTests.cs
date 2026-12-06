using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dsh.Software;
using Dsh.Software.Engine;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;
using Dsh.Software.Storage;

namespace Dsh.Tests;

/** Tests native SoftwareFs mutations/rollbacks and ReleaseFetcher checksum/extraction verification. */
public sealed class SoftwareFsAndFetchTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("software-fs-fetch");

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public void SoftwareFs_HandlesBlockIniJsonYamlLineKeepAndPerKeyRestore()
    {
        var backups = Path.Combine(_root, "backups");
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var fs = new SoftwareFs(backups, home);

        // Block add & remove
        var rcPath = Path.Combine(home, ".zshrc");
        File.WriteAllText(rcPath, "export EXISTING=1\n");
        fs.Block(rcPath, "demo", "#", "alias ll='ls -la'");
        Assert.True(fs.CheckBlock(rcPath, "demo", "#", "alias ll='ls -la'"));
        fs.RemoveBlock(rcPath, "demo", "#");
        Assert.Equal("export EXISTING=1\n", File.ReadAllText(rcPath));

        // INI set & per-key restore
        var iniPath = Path.Combine(home, ".gitconfig");
        File.WriteAllText(iniPath, "[alias]\n\tst = status\n");
        fs.IniSet(iniPath, "alias", "lsd", "log --oneline");
        Assert.True(fs.CheckIniSet(iniPath, "alias", "lsd", "log --oneline"));
        fs.Restore(iniPath, "alias.lsd");
        Assert.False(fs.CheckIniSet(iniPath, "alias", "lsd", "log --oneline"));
        Assert.Contains("st = status", File.ReadAllText(iniPath), StringComparison.Ordinal);

        // JSON set & restore
        var jsonPath = Path.Combine(home, "config.json");
        File.WriteAllText(jsonPath, """{"keep":true,"section":{"flag":false}}""");
        fs.JsonSet(jsonPath, "section.flag", new CatalogBoolValue(true));
        Assert.True(fs.CheckJsonSet(jsonPath, "section.flag", new CatalogBoolValue(true)));
        Assert.True(fs.CheckJsonSet(jsonPath, "keep", new CatalogBoolValue(true)));
        fs.Restore(jsonPath, "section.flag");
        Assert.True(fs.CheckJsonSet(jsonPath, "section.flag", new CatalogBoolValue(false)));

        // YAML set & restore
        var yamlPath = Path.Combine(home, "config.yaml");
        File.WriteAllText(yamlPath, "section:\n  flag: false\n  keep: 42\n");
        fs.YamlSet(yamlPath, "section.flag", new CatalogBoolValue(true));
        Assert.True(fs.CheckYamlSet(yamlPath, "section.flag", new CatalogBoolValue(true)));
        Assert.True(fs.CheckYamlSet(yamlPath, "section.keep", new CatalogIntValue(42)));
        fs.Restore(yamlPath, "section.flag");
        Assert.True(fs.CheckYamlSet(yamlPath, "section.flag", new CatalogBoolValue(false)));

        // Line set & keep/whole restore
        var kdlPath = Path.Combine(home, "config.kdl");
        File.WriteAllText(kdlPath, "theme \"light\"\n");
        fs.Keep(kdlPath);
        File.WriteAllText(kdlPath, "theme \"dark\"\n");
        fs.Restore(kdlPath);
        Assert.Equal("theme \"light\"\n", File.ReadAllText(kdlPath));
    }

    [Fact]
    public async Task ReleaseFetcher_VerifiesSha256AndExtractsShallowestTarGzAndZip()
    {
        var tarPayload = CreateTarGz("nested/deep/demo", "ignore-me"u8.ToArray(), "demo-v1/demo", "real-binary-content"u8.ToArray());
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

        var linuxFacts = new SoftwareFacts("linux", "ubuntu", "Ubuntu", ["ubuntu"], "x86_64", PrivilegeKind.None, false, false, false, ["bash"], "h", "u", _root, true, _root, _root);
        var linuxBinDir = Path.Combine(_root, "linux-bin");
        var installedLinux = await ReleaseFetcher.FetchAndInstallAsync(
            "org/demo", ["demo-linux-*.tar.gz"], ["demo"], linuxBinDir, Path.Combine(_root, "tmp"), linuxFacts, runner, null, TestContext.Current.CancellationToken);
        var placedLinux = Assert.Single(installedLinux);
        Assert.Equal("real-binary-content", File.ReadAllText(placedLinux));

        var winFacts = linuxFacts with { Os = "windows", DistroId = "windows", DistroName = "Windows", Families = ["windows"] };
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
        public Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken)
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
