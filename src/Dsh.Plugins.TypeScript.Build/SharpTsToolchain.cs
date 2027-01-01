using System.Security.Cryptography;

namespace Dsh.Plugins.TypeScript.Build;

/** Pinned SharpTS compiler build used for production TypeScript plugin compilation. */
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
            string.Equals(compilerHash, SharpTsToolchain.CompilerSha256, StringComparison.OrdinalIgnoreCase)
                && string.Equals(companionHash, SharpTsToolchain.HostingAbstractionsSha256, StringComparison.OrdinalIgnoreCase));
    }
}

public static class SharpTsToolchain
{
    /** GitHub main commit verified for hosted TypeScript plugin compilation. */
    public const string PinnedCommit = "5c627a3fdcc1748c3052eaf3e6f0fd64b155688c";

    /** .NET SDK used to build the pinned SharpTS toolchain. */
    public const string PinnedSdk = "10.0.405";
    public const string CompilerSha256 = "2C197F70DEC80AEE8A531DC0355C5E025FB3CFE24D2AF328D63C0FA803720582";
    public const string HostingAbstractionsSha256 = "14294AF1E520C820B521D7EBEB9D4A0B3058FB35693ADE02DFF2856CD830CEFF";

    public static string CompanionPath(string compilerPath)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(compilerPath))!, "SharpTS.Hosting.Abstractions.dll");

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void RequireVerified(SharpTsToolchainCheck check)
    {
        if (check.Verified)
            return;
        throw new InvalidOperationException(
            $"SharpTS compiler is not the pinned toolchain build ({PinnedCommit}, .NET SDK {PinnedSdk}): "
            + $"expected SharpTS.dll SHA-256 {CompilerSha256}, got {check.CompilerSha256}; "
            + $"expected SharpTS.Hosting.Abstractions.dll SHA-256 {HostingAbstractionsSha256}, got {check.HostingAbstractionsSha256 ?? "missing"}. "
            + "Pass --allow-unverified-compiler only to build against an explicitly untrusted compiler.");
    }
}
