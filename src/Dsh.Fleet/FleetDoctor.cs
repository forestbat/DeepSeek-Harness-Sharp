using System.Diagnostics;
using System.Runtime.InteropServices;
using Dsh.Boot;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Fleet;

/**
 * Diagnoses one machine for `dsharp doctor`: ssh reachability, platform, the deployed dsharp and its release, whether the host runs, endpoint permissions, the PTY daemon and a live host round trip.
 * The same POSIX status script runs over ssh for remote machines and through /bin/sh for the local one, so both report from the machine's own view.
 */
public static class FleetDoctor
{
    private const string OwnerOnlyDirectoryMode = "700";
    private const string OwnerOnlyFileMode = "600";
    private const string HostSocket = "host.sock";
    private const string PtySocket = "dsh.sock";
    private const string ModePrefix = "mode.";
    private const string LocalCommand = "dsharp";

    /** Endpoint files that must stay owner-only: the host's and the PTY daemon's socket and token. */
    private static readonly string[] EndpointFiles = [HostSocket, "host.token", PtySocket, "dsh.token"];

    public static async Task<IReadOnlyList<DoctorCheck>> CheckAsync(MachineSpec machine, FleetOptions options, CancellationToken cancellationToken, IRemoteMachineTransport? transport = null, Action<DoctorCheck>? progress = null)
    {
        transport ??= new SshTransport(machine, options.SshTransportAdapter, options.Timeout);
        List<DoctorCheck> checks = [];
        // 每算出一条就交给调用方: 界面不必等整次诊断结束才有反馈。
        void Add(DoctorCheck check)
        {
            checks.Add(check);
            progress?.Invoke(check);
        }
        if (!machine.IsLocal)
        {
            var reach = await CheckSshAsync(machine, transport, cancellationToken, options.Timeout).ConfigureAwait(false);
            Add(reach);
            if (reach.Outcome == DoctorOutcome.Failed)
                return checks;
        }

        var commandPath = await InstallationAsync(machine, transport, options.Timeout, Add, cancellationToken).ConfigureAwait(false);
        if (commandPath is null && !machine.IsLocal)
            return checks;
        var status = await StatusAsync(machine, transport, options.Timeout, cancellationToken).ConfigureAwait(false);
        Add(HostCheck(machine, transport, commandPath, status));
        Add(PermissionCheck(machine, transport, status));

        Add(await ConnectionAsync(machine, transport, options, commandPath, cancellationToken).ConfigureAwait(false));
        return checks;
    }

    /** 一次 SSH 连通检查: 给这一步一个 Operation 预算, 卡住就报这一步失败并给出修复命令。 */
    public static async Task<DoctorCheck> CheckSshAsync(MachineSpec machine, IRemoteMachineTransport transport, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var budget = timeout ?? TimeSpan.FromSeconds(FleetSettings.DefaultTimeoutSeconds);
        RemoteProcessResult result;
        try
        {
            result = await transport.CaptureAsync("true", cancellationToken, budget).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            // 挂住的一步只算这一步失败: 后面的检查没必要跟着一起放弃整次诊断。
            return new DoctorCheck("ssh", DoctorOutcome.Failed,
                OutboundProxy.Redact(error.Message, machine.Password, machine.Proxy),
                OutboundProxy.Redact(SshFixCommand(machine, transport), machine.Password, machine.Proxy));
        }
        if (!result.TransportFailed && result.ExitCode == 0)
            return new DoctorCheck("ssh", DoctorOutcome.Ok, $"{machine.Target} accepts the connection ({machine.Auth})");
        var fix = SshFixCommand(machine, transport);
        return new DoctorCheck("ssh", DoctorOutcome.Failed,
            OutboundProxy.Redact(result.FailureDetail, machine.Password, machine.Proxy),
            OutboundProxy.Redact(fix, machine.Password, machine.Proxy));
    }

    private static string SshFixCommand(MachineSpec machine, IRemoteMachineTransport transport)
        => !machine.IsIroh && machine.Auth == SshAuth.Key && machine.KeyPath is { Length: > 0 } key
            ? $"ssh-copy-id -p {machine.Port} -i {RemoteShell.Quote($"{key}.pub")} {machine.User}@{machine.Host}"
            : transport.CommandLine("true");

    /** Adds the platform and dsharp checks; returns the dsharp the machine would run, or null when there is none or the platform is unsupported. */
    private static async Task<string?> InstallationAsync(MachineSpec machine, IRemoteMachineTransport transport, TimeSpan timeout, Action<DoctorCheck> add, CancellationToken cancellationToken)
    {
        if (machine.IsLocal)
        {
            add(new DoctorCheck("platform", DoctorOutcome.Ok, $"{RuntimeInformation.OSDescription} ({RuntimeInformation.RuntimeIdentifier})"));
            add(new DoctorCheck("dsharp", DoctorOutcome.Ok, $"{HostProtocol.ReleaseVersion} at {Environment.ProcessPath}"));
            return Environment.ProcessPath;
        }

        try
        {
            var installation = await new RemoteDsharpInstaller(transport, timeout: timeout).InspectAsync(cancellationToken).ConfigureAwait(false);
            add(new DoctorCheck("platform", DoctorOutcome.Ok, $"{installation.Rid}, harness home {installation.HarnessHome}"));
            add(DsharpCheck(machine, installation));
            return installation.CommandPath;
        }
        catch (Exception error) when (error is NotSupportedException or IOException or TimeoutException)
        {
            add(new DoctorCheck("platform", DoctorOutcome.Failed, OutboundProxy.Redact(error.Message, machine.Password, machine.Proxy)));
            return null;
        }
    }

    private static DoctorCheck DsharpCheck(MachineSpec machine, RemoteDsharpInstaller.Installation installation)
    {
        var deploy = OutboundProxy.Redact($"dsharp machine deploy {machine.Name}", machine.Password, machine.Proxy);
        if (installation.CommandPath is not { } path)
            return new DoctorCheck("dsharp", DoctorOutcome.Failed, "dsharp is not installed", deploy);
        return installation.Protocol == HostProtocol.Version
            ? new DoctorCheck("dsharp", DoctorOutcome.Ok, $"protocol {installation.Protocol} at {path}")
            : new DoctorCheck("dsharp", DoctorOutcome.Warning, $"protocol {installation.Protocol?.ToString() ?? "unknown"} at {path} does not match this client ({HostProtocol.Version})", deploy);
    }

    /** Runs the status script on the machine; a local Windows machine has no POSIX shell and reports nothing. */
    private static async Task<Dictionary<string, string>> StatusAsync(MachineSpec machine, IRemoteMachineTransport transport, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (machine.IsLocal && OperatingSystem.IsWindows())
            return [];
        var script = StatusScript(machine);
        try
        {
            var result = machine.IsLocal
                ? await RemoteShell.RunLocalAsync(script, cancellationToken).ConfigureAwait(false)
                : await transport.CaptureAsync(script, cancellationToken, timeout).ConfigureAwait(false);
            return RemoteDsharpInstaller.KeyValues(result.StdOut);
        }
        catch (TimeoutException)
        {
            // 状态脚本读不到就当作没读到: 后面的连接往返仍然能给出一条有意义的结论。
            return [];
        }
    }

    /** Prints key=value lines: the harness home and endpoint file modes. */
    internal static string StatusScript(MachineSpec machine)
        => RemoteShell.Prelude(machine)
            + RemoteShell.ResolveHome
            + "m() { stat -c %a \"$1\" 2>/dev/null || stat -f %Lp \"$1\" 2>/dev/null; }; "
            + "echo \"home=$h\"; "
            + "[ -d \"$h/run\" ] && echo \"run=$(m \"$h/run\")\"; "
            + $"for f in {string.Join(' ', EndpointFiles)}; do [ -e \"$h/run/$f\" ] && echo \"{ModePrefix}$f=$(m \"$h/run/$f\")\"; done; "
            + "true";

    private static DoctorCheck HostCheck(MachineSpec machine, IRemoteMachineTransport transport, string? commandPath, Dictionary<string, string> status)
    {
        var socket = $"{status.GetValueOrDefault("home")}/run/{HostSocket}";
        if (status.ContainsKey(ModePrefix + HostSocket))
            return new DoctorCheck("host", DoctorOutcome.Ok, $"listening on {socket}");
        var detail = machine.IsLocal
            ? $"no host is listening on {socket}"
            : $"no host is listening on {socket}; ssh connections start one on demand";
        return new DoctorCheck("host", DoctorOutcome.Warning, detail, Fix(machine, transport, $"{DsharpCommand(machine, commandPath)} host serve"));
    }

    private static DoctorCheck PermissionCheck(MachineSpec machine, IRemoteMachineTransport transport, Dictionary<string, string> status)
    {
        if (status.GetValueOrDefault("run") is not { } runMode)
            return new DoctorCheck("permissions", DoctorOutcome.Skipped, "no endpoint directory yet");
        var run = $"{status.GetValueOrDefault("home")}/run";
        var loose = EndpointFiles
            .Where(file => status.TryGetValue(ModePrefix + file, out var mode) && mode != OwnerOnlyFileMode)
            .Select(file => $"{run}/{file}")
            .ToList();
        if (runMode == OwnerOnlyDirectoryMode && loose.Count == 0)
            return new DoctorCheck("permissions", DoctorOutcome.Ok, $"{run} is {OwnerOnlyDirectoryMode}, sockets and tokens are {OwnerOnlyFileMode}");
        var fix = $"chmod {OwnerOnlyDirectoryMode} {RemoteShell.Quote(run)}";
        if (loose.Count > 0)
            fix += $" && chmod {OwnerOnlyFileMode} {string.Join(' ', loose.Select(RemoteShell.Quote))}";
        return new DoctorCheck("permissions", DoctorOutcome.Failed, $"{run} is {runMode}; open to others: {(loose.Count == 0 ? "-" : string.Join(", ", loose))}", Fix(machine, transport, fix));
    }


    /** A live round trip: info and ping through the same path a client uses, and the host's release against this client's. */
    private static async Task<DoctorCheck> ConnectionAsync(MachineSpec machine, IRemoteMachineTransport transport, FleetOptions options, string? commandPath, CancellationToken cancellationToken)
    {
        if (machine.IsLocal && !await RemoteHostConnector.IsReachableAsync(HostLink.LocalRoot(machine), cancellationToken).ConfigureAwait(false))
            return new DoctorCheck("connection", DoctorOutcome.Skipped, "the host is not running");
        try
        {
            var clock = Stopwatch.StartNew();
            using var roundTrip = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            roundTrip.CancelAfter(options.Timeout);
            await using var link = machine.IsLocal
                ? await HostLink.OpenLocalAsync(machine, options with { StartLocalHost = null }, roundTrip.Token).ConfigureAwait(false)
                : await HostLink.OpenSshAsync(machine, commandPath, options, roundTrip.Token).ConfigureAwait(false);
            await link.Client.PingAsync(roundTrip.Token).ConfigureAwait(false);
            var info = await link.Client.InfoAsync(roundTrip.Token).ConfigureAwait(false);
            return VersionCheck(machine, info, clock.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DoctorCheck("connection", DoctorOutcome.Failed,
                $"host did not answer within {options.Timeout.TotalSeconds:0}s",
                Fix(machine, transport, $"{DsharpCommand(machine, commandPath)} host serve"));
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            return new DoctorCheck("connection", DoctorOutcome.Failed, OutboundProxy.Redact(error.Message, machine.Password, machine.Proxy), Fix(machine, transport, $"{DsharpCommand(machine, commandPath)} host serve"));
        }
    }

    private static DoctorCheck VersionCheck(MachineSpec machine, HostInfo info, TimeSpan ping)
    {
        var detail = $"host {info.HostVersion} on {info.Platform}, protocol {info.ProtocolVersion}, ping {ping.TotalMilliseconds:F0} ms";
        if (info.ProtocolVersion == HostProtocol.Version)
            return new DoctorCheck("connection", DoctorOutcome.Ok, detail);
        var fix = machine.IsLocal ? null : OutboundProxy.Redact($"dsharp machine deploy {machine.Name} --force", machine.Password, machine.Proxy);
        return new DoctorCheck("connection", DoctorOutcome.Warning, $"{detail}; protocol does not match this client ({HostProtocol.Version}), redeploy or restart it to load the matching release", fix);
    }

    /** The repair runs on the machine with its harness home: directly for the local one, wrapped in an ssh command line for a remote one. */
    private static string Fix(MachineSpec machine, IRemoteMachineTransport transport, string command)
        => OutboundProxy.Redact(machine.IsLocal
            ? $"{RemoteShell.HomeAssignment(machine.HarnessHome)}{command}"
            : transport.CommandLine($"{RemoteShell.Prelude(machine)}{command}"), machine.Password, machine.Proxy);

    private static string DsharpCommand(MachineSpec machine, string? commandPath)
        => machine.IsLocal || commandPath is null ? LocalCommand : RemoteShell.Quote(commandPath);
}


