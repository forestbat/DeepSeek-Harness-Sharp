using System.Reflection;
using System.Security.Cryptography;

namespace Dsh.Plugins.TypeScript.Build;

/** Result of comparing a SharpTS compiler directory with the toolchain metadata generated at build time. */
public sealed record SharpTsToolchainCheck(
    string CompilerSlug,
    string CompilerSha256,
    string? HostingAbstractionsSha256,
    bool Verified)
{
    public static SharpTsToolchainCheck Inspect(string compilerPath)
    {
        var compiler = Path.GetFullPath(compilerPath);
        var compilerHash = SharpTsToolchain.Sha256(compiler);
        var companion = SharpTsToolchain.CompanionPath(compiler);
        var companionHash = File.Exists(companion) ? SharpTsToolchain.Sha256(companion) : null;
        return new SharpTsToolchainCheck(
            Path.GetFileName(compiler),
            compilerHash,
            companionHash,
            SharpTsToolchain.Matches(compilerHash, companionHash));
    }
}

/** Toolchain provenance embedded from the SharpTS NuGet package selected by fetch-sharpts-toolchain.ps1. */
public static class SharpTsToolchain
{
    public static string? Commit => Metadata("SharpTSCommit");
    public static string? Version => Metadata("SharpTSVersion");
    public static string? BuildSdk => Metadata("SharpTSBuildSdk");
    public static string? CompilerSha256 => Metadata("SharpTSCompilerSha256");
    public static string? HostingAbstractionsSha256 => Metadata("SharpTSHostingAbstractionsSha256");

    private static bool HasMetadata
        => CompilerSha256 is not null && HostingAbstractionsSha256 is not null;

    public static string CompanionPath(string compilerPath)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(compilerPath))!, "SharpTS.Hosting.Abstractions.dll");

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static bool Matches(string compilerHash, string? companionHash)
        => HasMetadata
            && string.Equals(compilerHash, CompilerSha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(companionHash, HostingAbstractionsSha256, StringComparison.OrdinalIgnoreCase);

    public static void RequireVerified(SharpTsToolchainCheck check)
    {
        if (check.Verified)
            return;
        if (!HasMetadata)
            throw new InvalidOperationException(
                "SharpTS compiler is not verified because this build has no SharpTS toolchain metadata. "
                + "Run scripts/fetch-sharpts-toolchain.ps1 to provision the latest SharpTS main NuGet package, "
                + "or pass --allow-unverified-compiler only to build against an explicitly untrusted compiler.");
        var identity = string.Join(", ", new[]
        {
            Commit is null ? null : $"commit {Commit}",
            Version is null ? null : $"version {Version}",
            BuildSdk is null ? null : $".NET SDK {BuildSdk}",
        }.Where(part => part is not null));
        throw new InvalidOperationException(
            $"SharpTS compiler is not the provisioned toolchain build ({identity}): "
            + $"expected SharpTS.dll SHA-256 {CompilerSha256}, got {check.CompilerSha256}; "
            + $"expected SharpTS.Hosting.Abstractions.dll SHA-256 {HostingAbstractionsSha256}, got {check.HostingAbstractionsSha256 ?? "missing"}. "
            + "Run scripts/fetch-sharpts-toolchain.ps1 to refresh the toolchain, or pass --allow-unverified-compiler only to build against an explicitly untrusted compiler.");
    }

    private static string? Metadata(string key)
        => typeof(SharpTsToolchain).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => string.Equals(attribute.Key, key, StringComparison.Ordinal))?.Value;
}
