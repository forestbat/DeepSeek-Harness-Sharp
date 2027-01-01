using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Dsh.Sandbox;

/// <summary>
/// One stable per-user AppContainer profile/SID for script sandboxes.
/// Reusing it lets later launches and later host processes skip grants that were already applied.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSandboxIdentity
{
    private static readonly Lock Gate = new();
    private static WindowsSandboxIdentity? _shared;
    private const int HResultAlreadyExists = unchecked((int)0x800700B7);

    private WindowsSandboxIdentity(string profileName, nint sidPointer)
    {
        ProfileName = profileName;
        SidPointer = sidPointer;
        Sid = new SecurityIdentifier(sidPointer);
    }

    public static WindowsSandboxIdentity Shared()
    {
        lock (Gate)
        {
            if (_shared is not null)
                return _shared;
            var name = StableProfileName();
            var result = WindowsNative.CreateAppContainerProfile(name, "Dsh script sandbox",
                "Persistent per-user script isolation profile", 0, 0, out var sid);
            if (result == HResultAlreadyExists)
                result = WindowsNative.DeriveAppContainerSidFromAppContainerName(name, out sid);
            if (result < 0)
                Marshal.ThrowExceptionForHR(result);
            var identity = new WindowsSandboxIdentity(name, sid);
            _shared = identity;
            return identity;
        }
    }

    public string ProfileName { get; }
    public nint SidPointer { get; }
    public SecurityIdentifier Sid { get; }

    private static string StableProfileName()
    {
        var user = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(user));
        return $"Dsh.S.{Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}";
    }
}
