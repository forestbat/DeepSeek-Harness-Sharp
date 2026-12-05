using Dsh.Runtime;

namespace Dsh.Tests;

/** Cross-platform tests for `WslExecutable` probing, distro list decoding, and error/cancellation handling. */
public sealed class WslDiscoveryTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("wsl-discovery");

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public void DecodeListOutput_StripsUtf16NulsBomAndBlankLines()
    {
        var raw = "\uFEFFU\0b\0u\0n\0t\0u\0-\02\04\0.\00\04\0\r\0\n\0\r\0\n\0  A\0r\0c\0h\0  \n\0";
        Assert.Equal(["Ubuntu-24.04", "Arch"], WslExecutable.DecodeListOutput(raw));
    }

    [Fact]
    public void Probe_ReportsUnavailableWhenMissingOrEmptyOrFailing()
    {
        var missing = WslExecutable.Probe(Path.Combine(_root, "missing-wsl.exe"));
        Assert.False(missing.Available);
        Assert.Contains("not found", missing.Reason, StringComparison.OrdinalIgnoreCase);

        var emptyShim = CreateShim("wsl-empty", "@echo off\r\nexit /b 0\r\n", "#!/bin/sh\nexit 0\n");
        var empty = WslExecutable.Probe(emptyShim);
        Assert.False(empty.Available);
        Assert.Contains("no installed distributions", empty.Reason, StringComparison.OrdinalIgnoreCase);

        var failingShim = CreateShim(
            "wsl-fail",
            "@echo off\r\necho Wsl/Service/WSL_E_WSL_OPTIONAL_COMPONENT_REQUIRED\r\nexit /b 1\r\n",
            "#!/bin/sh\nprintf 'Wsl/Service/WSL_E_WSL_OPTIONAL_COMPONENT_REQUIRED\\n'\nexit 1\n");
        var failing = WslExecutable.Probe(failingShim);
        Assert.False(failing.Available);
        Assert.Contains("WSL_E_WSL_OPTIONAL_COMPONENT_REQUIRED", failing.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAndListDistros_ReturnDistributionsAndSurfaceFailures()
    {
        var workingShim = CreateShim(
            "wsl-ok",
            """
            @echo off
            if "%~1"=="--list" if "%~2"=="--quiet" (
              echo Ubuntu-24.04
              echo Arch
              exit /b 0
            )
            exit /b 2
            """,
            """
            #!/bin/sh
            if [ "${1:-}" = "--list" ] && [ "${2:-}" = "--quiet" ]; then
              printf 'Ubuntu-24.04\nArch\n'
              exit 0
            fi
            exit 2
            """);

        var probe = WslExecutable.Probe(workingShim);
        Assert.True(probe.Available, probe.Reason);
        Assert.Null(probe.Reason);

        var distros = await WslExecutable.ListDistrosAsync(TestContext.Current.CancellationToken, workingShim);
        Assert.Equal(["Ubuntu-24.04", "Arch"], distros);

        var failingShim = CreateShim(
            "wsl-list-fail",
            "@echo off\r\necho broken wsl service 1>&2\r\nexit /b 1\r\n",
            "#!/bin/sh\nprintf 'broken wsl service\\n' >&2\nexit 1\n");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WslExecutable.ListDistrosAsync(TestContext.Current.CancellationToken, failingShim));
        Assert.Contains("broken wsl service", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListDistrosAsync_HonorsCallerCancellation()
    {
        var slowShim = CreateShim(
            "wsl-slow",
            "@echo off\r\nping -n 10 127.0.0.1 >nul\r\n",
            "#!/bin/sh\nsleep 10\n");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WslExecutable.ListDistrosAsync(cancellation.Token, slowShim));
    }

    [Fact]
    public void NonWindowsDefaultProbeAndRequire_ReportUnsupported()
    {
        if (OperatingSystem.IsWindows())
            return;

        var probe = WslExecutable.Probe();
        Assert.False(probe.Available);
        Assert.Contains("Windows", probe.Reason, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => WslExecutable.Require());
    }

    private string CreateShim(string name, string cmdBody, string shBody)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(_root, $"{name}.cmd");
            File.WriteAllText(path, cmdBody.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));
            return path;
        }

        var shPath = Path.Combine(_root, $"{name}.sh");
        File.WriteAllText(shPath, shBody);
        File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shPath;
    }
}
