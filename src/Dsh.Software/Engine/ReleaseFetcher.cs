using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Storage;

namespace Dsh.Software.Engine;

public sealed record ReleaseAssetInfo(string Name, string DownloadUrl, string? Digest = null);

/** Downloads GitHub release assets, verifies SHA-256 checksums, and streams matching binaries directly to temp files. */
public static class ReleaseFetcher
{
    public static async Task<IReadOnlyList<string>> FetchAndInstallAsync(
        string repo,
        IReadOnlyList<string> assetGlobs,
        IReadOnlyList<string> binNames,
        string destinationDir,
        string tempDir,
        SoftwareFacts facts,
        ISoftwareCommandRunner runner,
        Action<string>? onLine,
        CancellationToken cancellationToken)
    {
        var apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        onLine?.Invoke($"[github-release] fetching metadata from {apiUrl}");
        var releaseResponse = await runner.HttpGetAsync(apiUrl, cancellationToken).ConfigureAwait(false);
        if (releaseResponse.StatusCode is < 200 or >= 300)
            throw new IOException($"GitHub release API returned HTTP {releaseResponse.StatusCode} for {repo}.");

        var (tagName, assets) = ParseReleaseResponse(releaseResponse.Body);
        var selected = SelectMatchingAsset(assets, assetGlobs)
            ?? throw new FileNotFoundException($"No release asset in '{repo}' ({tagName ?? "latest"}) matched: {string.Join(", ", assetGlobs)}.");

        var expectedSha = await ResolveExpectedSha256Async(selected, assets, runner, cancellationToken).ConfigureAwait(false);
        onLine?.Invoke($"[github-release] downloading {selected.Name} ({tagName ?? "latest"})");
        var download = await runner.HttpDownloadToTempAsync(selected.DownloadUrl, tempDir, cancellationToken).ConfigureAwait(false);

        try
        {
            if (expectedSha is not null)
            {
                var actualSha = ComputeSha256Hex(download.TempFilePath);
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"SHA-256 verification failed for '{selected.Name}': expected {expectedSha}, got {actualSha}.");
                onLine?.Invoke($"[github-release] sha256 verified ({expectedSha[..12]}...)");
            }
            else
            {
                onLine?.Invoke($"[github-release] no checksum published for '{selected.Name}'; relying on HTTPS transport integrity.");
            }

            return InstallFromDownloadedFile(download.TempFilePath, selected.Name, binNames, destinationDir, facts.Os);
        }
        finally
        {
            SoftwareFileWriter.TryDelete(download.TempFilePath);
        }
    }

    public static (string? TagName, IReadOnlyList<ReleaseAssetInfo> Assets) ParseReleaseResponse(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
            ? tagEl.GetString()
            : null;
        List<ReleaseAssetInfo> assets = [];
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() : null;
                var digest = asset.TryGetProperty("digest", out var digEl) ? digEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url))
                    assets.Add(new ReleaseAssetInfo(name, url, digest));
            }
        }
        return (tag, assets);
    }

    public static ReleaseAssetInfo? SelectMatchingAsset(IReadOnlyList<ReleaseAssetInfo> assets, IReadOnlyList<string> globs)
    {
        foreach (var glob in globs)
        {
            var hit = assets.FirstOrDefault(a => GlobMatch(glob, a.Name));
            if (hit is not null)
                return hit;
        }
        return null;
    }

    public static bool GlobMatch(string pattern, string text)
    {
        int pi = 0, ti = 0, starIdx = -1, matchIdx = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || pattern[pi] == text[ti]))
            {
                pi++;
                ti++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = ti;
            }
            else if (starIdx >= 0)
            {
                pi = starIdx + 1;
                ti = ++matchIdx;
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

        Dictionary<string, (int Depth, string TempPath)> best = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
            {
                using var file = File.OpenRead(archivePath);
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var tar = new TarReader(gzip);
                while (tar.GetNextEntry() is { } entry)
                {
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                        continue;
                    TryStageMatchingEntry(entry.Name, binNames, os, expandedDest, temp => CopyStreamToTempFile(entry.DataStream, temp), best);
                }
                return CommitMatchedBinaries(best, binNames, os, expandedDest);
            }

            if (lower.EndsWith(".zip", StringComparison.Ordinal))
            {
                using var archive = ZipFile.OpenRead(archivePath);
                foreach (var entry in archive.Entries)
                {
                    if (entry.Length == 0 && entry.FullName.EndsWith('/'))
                        continue;
                    TryStageMatchingEntry(entry.FullName, binNames, os, expandedDest, temp =>
                    {
                        using var stream = entry.Open();
                        CopyStreamToTempFile(stream, temp);
                    }, best);
                }
                return CommitMatchedBinaries(best, binNames, os, expandedDest);
            }

            var primary = binNames.Count > 0 ? binNames[0] : Path.GetFileNameWithoutExtension(assetName);
            var targetPath = Path.Combine(expandedDest, NormalizeTargetBinaryName(primary, os));
            var staged = Path.Combine(expandedDest, $".extract-{Guid.NewGuid():N}.tmp");
            best[primary] = (0, staged);
            using (var source = File.OpenRead(archivePath))
                CopyStreamToTempFile(source, staged);
            SoftwareFileWriter.CommitTempFile(staged, targetPath, ExecutableMode(os));
            best.Remove(primary);
            return [targetPath];
        }
        finally
        {
            foreach (var (_, item) in best)
                SoftwareFileWriter.TryDelete(item.TempPath);
        }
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

    private static void TryStageMatchingEntry(
        string entryPath,
        IReadOnlyList<string> binNames,
        string os,
        string destinationDir,
        Action<string> copyEntry,
        Dictionary<string, (int Depth, string TempPath)> best)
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
            if (best.TryGetValue(bin, out var existing) && depth >= existing.Depth)
                continue;

            var stagedPath = Path.Combine(destinationDir, $".extract-{bin}-{Guid.NewGuid():N}.tmp");
            copyEntry(stagedPath);
            if (existing.TempPath is not null)
                SoftwareFileWriter.TryDelete(existing.TempPath);
            best[bin] = (depth, stagedPath);
        }
    }

    private static List<string> CommitMatchedBinaries(
        Dictionary<string, (int Depth, string TempPath)> best,
        IReadOnlyList<string> binNames,
        string os,
        string destinationDir)
    {
        List<string> installed = new(binNames.Count);
        var mode = ExecutableMode(os);
        foreach (var bin in binNames)
        {
            if (!best.TryGetValue(bin, out var staged))
                throw new FileNotFoundException($"Binary '{bin}' was not found inside the downloaded archive.");
            var targetPath = Path.Combine(destinationDir, NormalizeTargetBinaryName(bin, os));
            SoftwareFileWriter.CommitTempFile(staged.TempPath, targetPath, mode);
            best.Remove(bin);
            installed.Add(targetPath);
        }
        return installed;
    }

    private static void CopyStreamToTempFile(Stream source, string tempPath)
    {
        using var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
        target.Flush(flushToDisk: true);
    }

    private static UnixFileMode? ExecutableMode(string os) => os == "windows"
        ? null
        : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
          UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
          UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static string NormalizeTargetBinaryName(string bin, string os)
        => os == "windows" && !bin.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? $"{bin}.exe" : bin;

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static bool IsSha256Hex(string value)
        => value.Length == 64 && value.All(char.IsAsciiHexDigit);
}
