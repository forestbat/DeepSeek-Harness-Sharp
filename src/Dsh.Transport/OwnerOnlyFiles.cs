using System.Net.Sockets;
using System.Runtime.Versioning;

namespace Dsh.Transport;

/**
 * Files and directories that only the current OS user can open.
 * They carry local secrets such as endpoint tokens, so a file is restricted from the moment it exists instead of being tightened afterwards.
 */
public static class OwnerOnlyFiles
{
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /** Creates the directory, or tightens an existing one, so that only the owner can list or enter it. */
    public static void EnsureDirectory(string path) => Dsh.Runtime.OwnerOnlyStorage.EnsureDirectory(path);

    /** Atomically creates an owner-only file; an existing path is never replaced. */
    public static FileStream Create(string path) => Dsh.Runtime.OwnerOnlyStorage.Create(path);

    /** Writes a new owner-only file, replacing whatever was at the path. */
    public static void Write(string path, string contents) => Dsh.Runtime.OwnerOnlyStorage.Write(path, contents);

    /**
     * Writes a file that an OS sandbox must read or rewrite.
     * Unix keeps owner-only mode; Windows uses the directory's inherited ACL so AppContainer SID grants can reach the file.
     */
    public static void WriteForSandbox(string path, string contents)
    {
        if (OperatingSystem.IsWindows())
            File.WriteAllText(path, contents);
        else
            Write(path, contents);
    }

    public static void Write(string path, ReadOnlySpan<byte> contents) => Dsh.Runtime.OwnerOnlyStorage.Write(path, contents);

    /** Atomically replaces an owner-only file via a restricted sibling temporary file. */
    public static void WriteAtomic(string path, ReadOnlySpan<byte> contents) => Dsh.Runtime.OwnerOnlyStorage.WriteAtomic(path, contents);

    /**
     * Binds a Unix domain socket that only the owner can connect to.
     * The socket is created inside an owner-only directory, so nobody else can reach it in the moment before its own mode is narrowed to 0600.
     */
    [UnsupportedOSPlatform("windows")]
    public static Socket ListenUnixSocket(string socketPath, int backlog)
    {
        EnsureDirectory(Path.GetDirectoryName(socketPath)!);
        File.Delete(socketPath);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            File.SetUnixFileMode(socketPath, OwnerReadWrite);
            listener.Listen(backlog);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }
}
