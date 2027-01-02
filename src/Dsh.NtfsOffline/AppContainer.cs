using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>Runs one command inside an AppContainer token for the supplied SID, without capabilities.</summary>
internal static class AppContainer
{
    public static uint RunAndWait(SecurityIdentifier sid, string executable, string arguments, string workingDirectory)
    {
        var sidBytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(sidBytes, 0);
        var pinned = GCHandle.Alloc(sidBytes, GCHandleType.Pinned);
        nuint size = 0;
        Win32.InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(checked((int)size));
        nint capabilitiesMemory = 0;
        try
        {
            Win32.Check(Win32.InitializeProcThreadAttributeList(list, 1, 0, ref size),
                "initialize the AppContainer attribute list");
            capabilitiesMemory = Marshal.AllocHGlobal(Marshal.SizeOf<Win32.SecurityCapabilities>());
            var capabilities = new Win32.SecurityCapabilities
            {
                Sid = pinned.AddrOfPinnedObject(),
                Capabilities = 0,
                CapabilityCount = 0,
                Reserved = 0,
            };
            Marshal.StructureToPtr(capabilities, capabilitiesMemory, false);
            Win32.Check(Win32.UpdateProcThreadAttribute(list, 0, Win32.ProcThreadAttributeSecurityCapabilities,
                capabilitiesMemory, (nuint)Marshal.SizeOf<Win32.SecurityCapabilities>(), 0, 0),
                "configure the AppContainer security capabilities");
            var startup = new Win32.StartupInfoEx
            {
                Startup = new Win32.StartupInfo { Size = Marshal.SizeOf<Win32.StartupInfoEx>() },
                Attributes = list,
            };
            var commandLine = new StringBuilder($"\"{executable}\" {arguments}");
            Win32.Check(Win32.CreateProcessW(executable, commandLine, 0, 0, false, Win32.ExtendedStartupInfoPresent,
                0, workingDirectory, ref startup, out var process), "create the AppContainer process");
            try
            {
                Win32.WaitForSingleObject(process.Process, Win32.Infinite);
                Win32.Check(Win32.GetExitCodeProcess(process.Process, out var exitCode), "read the AppContainer exit code");
                return exitCode;
            }
            finally
            {
                Win32.CloseHandle(process.Thread);
                Win32.CloseHandle(process.Process);
            }
        }
        finally
        {
            Win32.DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            if (capabilitiesMemory != 0)
                Marshal.FreeHGlobal(capabilitiesMemory);
            pinned.Free();
        }
    }
}
