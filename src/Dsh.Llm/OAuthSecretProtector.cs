using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Dsh.Llm;

/** Secret protection boundary: DPAPI CurrentUser on Windows and owner-only 0600 files on Unix. */
public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);

    byte[] Unprotect(byte[] protectedBytes);
}

/** Factory for platform-appropriate secret protectors with domain-separated entropy. */
public static class OAuthSecretProtector
{
    public const string DefaultEntropy = "Dsh.OAuth.v1";

    public static ISecretProtector Create(string entropy = DefaultEntropy)
        => OperatingSystem.IsWindows()
            ? new DpapiSecretProtector(Encoding.UTF8.GetBytes(entropy))
            : new PassThroughSecretProtector();

    [SupportedOSPlatform("windows")]
    private sealed class DpapiSecretProtector(byte[] entropy) : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext)
            => ProtectedData.Protect(plaintext, entropy, DataProtectionScope.CurrentUser);

        public byte[] Unprotect(byte[] protectedBytes)
            => ProtectedData.Unprotect(protectedBytes, entropy, DataProtectionScope.CurrentUser);
    }

    private sealed class PassThroughSecretProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext;

        public byte[] Unprotect(byte[] protectedBytes) => protectedBytes;
    }
}

/** Shared protected-file I/O helper guaranteeing fail-closed reads and owner-only atomic writes. */
public static class OAuthProtectedFile
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode SecretFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void EnsureDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, DirectoryMode);
    }

    public static byte[]? ReadBytes(string path, ISecretProtector protector)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            return protector.Unprotect(File.ReadAllBytes(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void WriteBytes(string path, byte[] plaintext, ISecretProtector protector)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is { Length: > 0 })
            EnsureDirectory(directory);
        var payload = protector.Protect(plaintext);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            WriteAtomicFile(tempPath, payload);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception)
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void WriteAtomicFile(string tempPath, byte[] payload)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(tempPath, payload);
            return;
        }
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = SecretFileMode,
        };
        using (var stream = new FileStream(tempPath, options))
            stream.Write(payload);
        // Ensure final permissions match 0600 even when the process umask differs from expectations.
        File.SetUnixFileMode(tempPath, SecretFileMode);
    }
}
