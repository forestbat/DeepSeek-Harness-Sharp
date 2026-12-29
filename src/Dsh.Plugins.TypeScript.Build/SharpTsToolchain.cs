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
    public const string PinnedCommit = "46d495f0fb776c6ebeb872f7f12682bd35cc5af7";

    /** .NET SDK used to build the pinned SharpTS toolchain. */
    public const string PinnedSdk = "10.0.405";
    public const string CompilerSha256 = "E0FAC2934554603E65B9A222D8656BA38B0772FCF56F4CDDA2BDEDD71E352BC0";
    public const string HostingAbstractionsSha256 = "C93002AB88FD9B880A1DB36F6CF548D55E7BCD85A779CA100D89296CEF3F5F4A";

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
