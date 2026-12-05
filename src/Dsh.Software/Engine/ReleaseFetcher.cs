using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Storage;

namespace Dsh.Software.Engine;

public sealed record ReleaseAssetInfo(string Name, string DownloadUrl, string? Digest = null);

/** Fetches GitHub release archives/binaries, verifies SHA-256 digests, extracts binaries, and places them atomically. */
public static class ReleaseFetcher
{
    public static async Task<IReadOnlyList<string>> FetchAndInstallAsync(
        string repo,
        IReadOnlyList<string> assetGlobs,
        IReadOnlyList<string> binNames,
        string destinationDir,
        string workingTempDir,
        SoftwareFacts facts,
        ISoftwareCommandRunner runner,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);
        if (assetGlobs.Count == 0)
            throw new InvalidOperationException($"github-release for '{repo}' has no matching asset glob for {facts.VariantKey}.");

        var apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        var response = await runner.HttpGetAsync(apiUrl, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is < 200 or >= 300)
            throw new HttpRequestException($"GitHub release lookup for '{repo}' returned HTTP {response.StatusCode}.");

        var assets = ParseAssets(response.Body);
        var selected = SelectAsset(assets, assetGlobs)
            ?? throw new InvalidOperationException($"No asset matching [{string.Join(", ", assetGlobs)}] in latest release of '{repo}'.");

        log?.Invoke($"fetching {selected.Name} from {repo}");
        var download = await runner.HttpDownloadToTempAsync(selected.DownloadUrl, workingTempDir, cancellationToken).ConfigureAwait(false);
        try
        {
            var actualHash = ComputeSha256Hex(download.TempFilePath);
            var expectedHash = await ResolveExpectedSha256Async(selected, assets, runner, cancellationToken).ConfigureAwait(false);
            if (expectedHash is not null)
            {
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"SHA-256 mismatch for {selected.Name}: expected {expectedHash}, got {actualHash}.");
                log?.Invoke($"verified sha256 {actualHash[..12]}...");
            }
            else
            {
                log?.Invoke($"notice: no checksum published for {selected.Name}");
            }

            return InstallFromDownloadedFile(download.TempFilePath, selected.Name, binNames, destinationDir, facts.Os);
        }
        finally
        {
            if (File.Exists(download.TempFilePath))
                File.Delete(download.TempFilePath);
        }
    }

    public static IReadOnlyList<ReleaseAssetInfo> ParseAssets(string releaseJson)
    {
        using var doc = JsonDocument.Parse(releaseJson);
        if (!doc.RootElement.TryGetProperty("assets", out var array) || array.ValueKind != JsonValueKind.Array)
            return [];

        List<ReleaseAssetInfo> assets = [];
        foreach (var element in array.EnumerateArray())
        {
            var name = element.TryGetProperty("name", out var n) ? n.GetString() : null;
            var url = element.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            var digest = element.TryGetProperty("digest", out var d) ? d.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url))
                assets.Add(new ReleaseAssetInfo(name, url, digest));
        }
        return assets;
    }

    public static ReleaseAssetInfo? SelectAsset(IReadOnlyList<ReleaseAssetInfo> assets, IReadOnlyList<string> globs)
    {
        foreach (var glob in globs)
        {
            var match = assets.FirstOrDefault(asset => GlobMatches(glob, asset.Name));
            if (match is not null)
                return match;
        }
        return null;
    }

    public static bool GlobMatches(string pattern, string text)
    {
        int pi = 0, ti = 0, star = -1, match = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || pattern[pi] == text[ti]))
            {
                pi++;
                ti++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                star = pi++;
                match = ti;
            }
            else if (star >= 0)
            {
                pi = star + 1;
                ti = ++match;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*')
            pi++;
        return pi == pattern.Length;
    }

    public static IReadOnlyList<string> InstallFromDownloadedFile(
        string archivePath,
        string assetName,
        IReadOnlyList<string> binNames,
        string destinationDir,
        string os)
    {
        var expandedDest = Path.GetFullPath(destinationDir);
        Directory.CreateDirectory(expandedDest);
        var lower = assetName.ToLowerInvariant();
        if (lower.EndsWith(".tar.xz", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.bz2", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.zst", StringComparison.Ordinal) ||
            lower.EndsWith(".7z", StringComparison.Ordinal) ||
            lower.EndsWith(".deb", StringComparison.Ordinal) ||
            lower.EndsWith(".rpm", StringComparison.Ordinal))
        {
            throw new NotSupportedException($"Unsupported archive format for '{assetName}'.");
        }

        List<string> installed = [];
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            Dictionary<string, (int Depth, byte[] Data)> best = new(StringComparer.OrdinalIgnoreCase);
            using var file = File.OpenRead(archivePath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    continue;
                TryRecordMatchingEntry(entry.Name, binNames, os, () => ReadAllBytes(entry.DataStream), best);
            }
            WriteMatchedBinaries(best, binNames, os, expandedDest, installed);
            return installed;
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal))
        {
            Dictionary<string, (int Depth, byte[] Data)> best = new(StringComparer.OrdinalIgnoreCase);
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var entry in archive.Entries)
            {
                if (entry.Length == 0 && entry.FullName.EndsWith('/'))
                    continue;
                TryRecordMatchingEntry(entry.FullName, binNames, os, () =>
                {
                    using var stream = entry.Open();
                    return ReadAllBytes(stream);
                }, best);
            }
            WriteMatchedBinaries(best, binNames, os, expandedDest, installed);
            return installed;
        }

        // Bare binary asset
        var primary = binNames.Count > 0 ? binNames[0] : Path.GetFileNameWithoutExtension(assetName);
        var fileName = NormalizeTargetBinaryName(primary, os);
        var targetPath = Path.Combine(expandedDest, fileName);
        PlaceBinary(targetPath, File.ReadAllBytes(archivePath), os);
        installed.Add(targetPath);
        return installed;
    }

    private static async Task<string?> ResolveExpectedSha256Async(
        ReleaseAssetInfo selected,
        IReadOnlyList<ReleaseAssetInfo> assets,
        ISoftwareCommandRunner runner,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(selected.Digest) &&
            selected.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            return selected.Digest["sha256:".Length..].Trim();
        }

        var checksumAsset = FindChecksumAsset(selected.Name, assets);
        if (checksumAsset is null)
            return null;

        var res = await runner.HttpGetAsync(checksumAsset.DownloadUrl, cancellationToken).ConfigureAwait(false);
        if (res.StatusCode is < 200 or >= 300)
            throw new IOException($"Failed to fetch checksum file '{checksumAsset.Name}' (HTTP {res.StatusCode}).");

        return ParseSha256FromChecksumText(res.Body, selected.Name)
            ?? throw new IOException($"Checksum file '{checksumAsset.Name}' did not contain an entry for '{selected.Name}'.");
    }

    public static string? ParseSha256FromChecksumText(string text, string assetName)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 && lines.Length == 1 && IsSha256Hex(parts[0]))
                return parts[0];
            if (parts.Length >= 2 && IsSha256Hex(parts[0]))
            {
                var file = parts[^1].TrimStart('*');
                if (string.Equals(Path.GetFileName(file), assetName, StringComparison.Ordinal))
                    return parts[0];
            }
        }
        return null;
    }

    private static ReleaseAssetInfo? FindChecksumAsset(string assetName, IReadOnlyList<ReleaseAssetInfo> assets)
    {
        var candidates = assets.Where(a =>
            !a.Name.EndsWith(".sig", StringComparison.OrdinalIgnoreCase) &&
            !a.Name.EndsWith(".asc", StringComparison.OrdinalIgnoreCase) &&
            !a.Name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)).ToList();

        return candidates.FirstOrDefault(a =>
                   string.Equals(a.Name, $"{assetName}.sha256", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a.Name, $"{assetName}.sha256sum", StringComparison.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault(a =>
                   a.Name.Contains("checksums", StringComparison.OrdinalIgnoreCase) ||
                   a.Name.Contains("sha256sums", StringComparison.OrdinalIgnoreCase));
    }

    private static void TryRecordMatchingEntry(
        string entryPath,
        IReadOnlyList<string> binNames,
        string os,
        Func<byte[]> readData,
        Dictionary<string, (int Depth, byte[] Data)> best)
    {
        var normalized = entryPath.Replace('\\', '/').TrimStart('.', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return;
        var fileName = segments[^1];
        foreach (var bin in binNames)
        {
            var matches = os == "windows"
                ? string.Equals(fileName, $"{bin}.exe", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(fileName, bin, StringComparison.OrdinalIgnoreCase)
                : string.Equals(fileName, bin, StringComparison.Ordinal);
            if (!matches)
                continue;
            var depth = segments.Length;
            if (!best.TryGetValue(bin, out var existing) || depth < existing.Depth)
                best[bin] = (depth, readData());
        }
    }

    private static void WriteMatchedBinaries(
        Dictionary<string, (int Depth, byte[] Data)> best,
        IReadOnlyList<string> binNames,
        string os,
        string destinationDir,
        List<string> installed)
    {
        foreach (var bin in binNames)
        {
            if (!best.TryGetValue(bin, out var entry))
                throw new FileNotFoundException($"Binary '{bin}' was not found inside the downloaded archive.");
            var targetPath = Path.Combine(destinationDir, NormalizeTargetBinaryName(bin, os));
            PlaceBinary(targetPath, entry.Data, os);
            installed.Add(targetPath);
        }
    }

    private static void PlaceBinary(string targetPath, byte[] bytes, string os)
    {
        var mode = os == "windows"
            ? (UnixFileMode?)null
            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
              UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
              UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        SoftwareFs.AtomicWriteBytes(targetPath, bytes, mode);
    }

    private static string NormalizeTargetBinaryName(string bin, string os)
        => os == "windows" && !bin.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? $"{bin}.exe" : bin;

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static byte[] ReadAllBytes(Stream? stream)
    {
        if (stream is null)
            return [];
        using MemoryStream ms = new();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static bool IsSha256Hex(string value)
        => value.Length == 64 && value.All(char.IsAsciiHexDigit);
}
