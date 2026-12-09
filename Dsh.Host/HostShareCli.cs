using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Ide.Bridge;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Transport;
using StreamJsonRpc;

namespace Dsh.Host;

/** CLI handler for `dsharp host share <subcommand>`. */
public static class HostShareCli
{
    private const string UsageText = """
        Usage: dsharp host share <subcommand> [options]
          status [--json]
          enable [--lan | --loopback] [--json]
          disable [--json]
          space-create <name> [--json]
          spaces [--json]
          invite <space-id> [--cap <c1,c2|all>]... [--root <path>]... [--ttl <seconds>] [--max-uses <n>] [--endpoint <host:port>] [--json]
          join <invite-token> [--endpoint <host:port>] [--name <display-name>] [--json]
          peers [--json]
          revoke <space-id> <peer-node-id> [--json]
          revoke-all [<space-id>] [--json]
        """;

    private static readonly HashSet<string> KnownFlags = ["--lan", "--loopback", "--json", "--help", "-h"];
    private static readonly HashSet<string> ValueOptions = ["--cap", "--root", "--ttl", "--max-uses", "--name", "--endpoint"];

    public static async Task<int> RunAsync(HarnessHome home, string[] args, CancellationToken cancellationToken = default, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var (output, error) = (stdout ?? Console.Out, stderr ?? Console.Error);
        var parsed = ParseArguments(args);
        if (parsed.Error is { } parseError) { await error.WriteLineAsync($"dsharp: {parseError}").ConfigureAwait(false); return 2; }
        if (parsed.Has("--help") || parsed.Has("-h")) { await output.WriteLineAsync(UsageText).ConfigureAwait(false); return 0; }
        var subcommand = parsed.Operand(0);
        if (subcommand is null) { await error.WriteLineAsync("dsharp: host share requires a subcommand (try `dsharp host share --help`)").ConfigureAwait(false); return 1; }

        try
        {
            var json = parsed.Has("--json");
            await using var daemon = await TryConnectDaemonAsync(home.Root, cancellationToken).ConfigureAwait(false);
            if (daemon is not null)
                return await ExecuteAsync(daemon.Rpc, subcommand, parsed, json, output, error, cancellationToken).ConfigureAwait(false);

            await using var control = new HostShareControl(Path.Combine(home.HostPath, "share"));
            var local = new HarnessRemoteShareBackend(home, control);
            return await RunOfflineAsync(home, control, local, subcommand, parsed, json, output, error, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException or IOException or JsonRpcException)
        {
            await error.WriteLineAsync($"dsharp: {failure.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> RunOfflineAsync(
        HarnessHome home, HostShareControl control, HarnessRemoteShareBackend local, string subcommand,
        ParsedArgs parsed, bool json, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (subcommand == "enable")
        {
            var scope = ResolveScopeOption(parsed, local.ReadEffectiveSettings()?.ListenScope);
            HarnessRemoteShareBackend.SaveSettings(home, enabled: true, scope);
            _ = control.Identity;
            await WriteStatusAsync(await local.StatusAsync(cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
            return 0;
        }
        if (subcommand == "disable")
        {
            HarnessRemoteShareBackend.SaveSettings(home, enabled: false, HarnessRemoteShareBackend.NormalizeScope(local.ReadEffectiveSettings()?.ListenScope));
            await WriteStatusAsync(await local.StatusAsync(cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
            return 0;
        }
        return await ExecuteAsync(local, subcommand, parsed, json, output, error, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ExecuteAsync(IHostShareRpc rpc, string subcommand, ParsedArgs parsed, bool json, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        switch (subcommand)
        {
            case "status":
                await WriteStatusAsync(await rpc.StatusAsync(cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            case "enable":
                var enabledStatus = await rpc.EnableAsync(new HostShareEnableRequest(ResolveScopeOption(parsed, null)), cancellationToken).ConfigureAwait(false);
                await WriteStatusAsync(enabledStatus, json, output).ConfigureAwait(false);
                return enabledStatus.Error is null ? 0 : 1;
            case "disable":
                await WriteStatusAsync(await rpc.DisableAsync(cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            case "space-create":
                var spaceName = parsed.Operand(1) ?? throw new ArgumentException("space-create requires <name>");
                await WriteSpaceAsync(await rpc.CreateSpaceAsync(new(spaceName), cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            case "spaces":
                await WriteSpacesAsync(await rpc.ListSpacesAsync(cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            case "invite":
                var inviteSpaceId = parsed.Operand(1) ?? throw new ArgumentException("invite requires <space-id>");
                var caps = parsed.Values("--cap") is { Count: > 0 } capList ? string.Join(",", capList) : null;
                var invite = await rpc.CreateInviteAsync(new(inviteSpaceId, caps, parsed.Values("--root"), ParseOptionalPositiveInt(parsed.Value("--ttl"), "--ttl"), ParseOptionalPositiveInt(parsed.Value("--max-uses"), "--max-uses") ?? 1, parsed.Value("--endpoint")), cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync(json ? JsonSerializer.Serialize(invite, HostShareProtocolJsonContext.Default.HostShareInviteResult) : $"inviteId={invite.InviteId} spaceId={invite.SpaceId} expiresAt={invite.ExpiresAtUtc:O}\ntoken={invite.InviteToken}").ConfigureAwait(false);
                return 0;
            case "join":
                var token = parsed.Operand(1) ?? throw new ArgumentException("join requires <invite-token>");
                await WriteSpaceAsync(await rpc.JoinAsync(new(token, parsed.Value("--name"), parsed.Value("--endpoint")), cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            case "peers":
                await WritePeersAsync(await rpc.ListPeersAsync(cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            case "revoke":
                var revSpaceId = parsed.Operand(1) ?? throw new ArgumentException("revoke requires <space-id> <peer-node-id>");
                var peerId = parsed.Operand(2) ?? throw new ArgumentException("revoke requires <space-id> <peer-node-id>");
                await WriteRevokeAsync(await rpc.RevokePeerAsync(new(revSpaceId, peerId), cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            case "revoke-all":
                await WriteRevokeAsync(await rpc.RevokeAllAsync(new(parsed.Operand(1)), cancellationToken).ConfigureAwait(false), json, output).ConfigureAwait(false);
                return 0;
            default:
                await error.WriteLineAsync($"dsharp: unknown host share subcommand \"{subcommand}\"").ConfigureAwait(false);
                return 1;
        }
    }

    private static string ResolveScopeOption(ParsedArgs parsed, string? fallback)
    {
        if (parsed.Has("--lan") && parsed.Has("--loopback")) throw new ArgumentException("--lan and --loopback cannot be combined.");
        return parsed.Has("--lan") ? HostShareSettings.LanScope : parsed.Has("--loopback") ? HostShareSettings.LoopbackScope : HarnessRemoteShareBackend.NormalizeScope(fallback);
    }

    private static int? ParseOptionalPositiveInt(string? raw, string optionName)
        => raw is null ? null : (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : throw new ArgumentException($"{optionName} must be a positive integer."));

    private static async Task WriteStatusAsync(HostShareStatusDto s, bool json, TextWriter output)
    {
        if (json) { await output.WriteLineAsync(JsonSerializer.Serialize(s, HostShareProtocolJsonContext.Default.HostShareStatusDto)).ConfigureAwait(false); return; }
        await output.WriteLineAsync($"enabled={s.Enabled.ToString().ToLowerInvariant()}\nstate={s.State}\nlisten_scope={s.ListenScope}\nnode_id={(s.NodeId.Length == 0 ? "(uninitialized)" : s.NodeId)}").ConfigureAwait(false);
        if (s.ListenAddresses.Count > 0) await output.WriteLineAsync($"listen={string.Join(",", s.ListenAddresses)}").ConfigureAwait(false);
        await output.WriteLineAsync($"spaces={s.SpaceCount} peers={s.PeerCount} leases={s.ActiveLeaseCount}").ConfigureAwait(false);
        if (s.Error is not null) await output.WriteLineAsync($"error={s.Error}").ConfigureAwait(false);
        if (s.Remediation is not null) await output.WriteLineAsync($"remediation={s.Remediation}").ConfigureAwait(false);
    }

    private static Task WriteSpaceAsync(HostShareSpaceDto s, bool json, TextWriter output)
        => output.WriteLineAsync(json ? JsonSerializer.Serialize(s, HostShareProtocolJsonContext.Default.HostShareSpaceDto) : $"{s.SpaceId}  {s.Name}  gen={s.Generation}  members={s.Members.Count}  owner={s.OwnerNodeId}");

    private static async Task WriteSpacesAsync(IReadOnlyList<HostShareSpaceDto> spaces, bool json, TextWriter output)
    {
        if (json) { await output.WriteLineAsync(JsonSerializer.Serialize(spaces, HostShareProtocolJsonContext.Default.IReadOnlyListHostShareSpaceDto)).ConfigureAwait(false); return; }
        if (spaces.Count == 0) { await output.WriteLineAsync("(no spaces)").ConfigureAwait(false); return; }
        foreach (var space in spaces) await WriteSpaceAsync(space, false, output).ConfigureAwait(false);
    }

    private static async Task WritePeersAsync(IReadOnlyList<HostSharePeerDto> peers, bool json, TextWriter output)
    {
        if (json) { await output.WriteLineAsync(JsonSerializer.Serialize(peers, HostShareProtocolJsonContext.Default.IReadOnlyListHostSharePeerDto)).ConfigureAwait(false); return; }
        if (peers.Count == 0) { await output.WriteLineAsync("(no peers)").ConfigureAwait(false); return; }
        foreach (var p in peers) await output.WriteLineAsync($"{p.NodeId}  connected={p.Connected.ToString().ToLowerInvariant()}  spaces={string.Join(",", p.SpaceIds)}  caps={p.Capabilities}").ConfigureAwait(false);
    }

    private static Task WriteRevokeAsync(HostShareRevokeResult r, bool json, TextWriter output)
        => output.WriteLineAsync(json ? JsonSerializer.Serialize(r, HostShareProtocolJsonContext.Default.HostShareRevokeResult) : $"revoked_spaces={r.RevokedSpaces} cancelled_leases={r.CancelledLeases} disconnected={r.DisconnectedSessions}");

    private static async Task<DaemonShareClient?> TryConnectDaemonAsync(string root, CancellationToken cancellationToken)
    {
        if (!File.Exists(RemoteHostEndpoint.EndpointFile(root))) return null;
        Stream? stream = null; JsonRpcChannel? channel = null;
        try
        {
            stream = await RemoteHostConnector.ConnectAsync(root, cancellationToken, attempts: 2).ConfigureAwait(false);
            channel = JsonRpcChannel.Connect(stream, HostRpcFormatter.CreateJson(EditorProtocolJsonContext.Default));
            var hello = await channel.AttachGenerated<IHostRpc>().HelloAsync(new HostHelloRequest(null, HostProtocol.Version, "cli-share"), cancellationToken).ConfigureAwait(false);
            if (!hello.Ok || hello.Capabilities?.Contains(HostShareProtocol.Capability) != true)
            { channel.Dispose(); await stream.DisposeAsync().ConfigureAwait(false); return null; }
            return new(stream, channel, channel.AttachGenerated<IHostShareRpc>());
        }
        catch (Exception error) when (error is SocketException or IOException or InvalidOperationException or JsonRpcException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        { channel?.Dispose(); if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false); return null; }
    }

    private sealed class DaemonShareClient(Stream stream, JsonRpcChannel channel, IHostShareRpc rpc) : IAsyncDisposable
    {
        public IHostShareRpc Rpc { get; } = rpc;
        public async ValueTask DisposeAsync() { channel.Dispose(); await stream.DisposeAsync().ConfigureAwait(false); }
    }

    private sealed record ParsedArgs(List<string> Positional, HashSet<string> Flags, Dictionary<string, List<string>> Options, string? Error)
    {
        public bool Has(string flag) => Flags.Contains(flag);
        public string? Operand(int index) => index < Positional.Count ? Positional[index] : null;
        public string? Value(string option) => Options.GetValueOrDefault(option)?.LastOrDefault();
        public List<string> Values(string option) => Options.GetValueOrDefault(option) ?? [];
    }

    private static ParsedArgs ParseArguments(string[] args)
    {
        List<string> positional = [];
        HashSet<string> flags = new(StringComparer.Ordinal);
        Dictionary<string, List<string>> options = new(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (KnownFlags.Contains(arg)) flags.Add(arg);
            else if (ValueOptions.Contains(arg))
            {
                if (i + 1 >= args.Length) return new(positional, flags, options, $"{arg} requires a value");
                options.TryAdd(arg, []); options[arg].Add(args[++i]);
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal)) return new(positional, flags, options, $"unknown option \"{arg}\" (try `dsharp host share --help`)");
            else positional.Add(arg);
        }
        return new(positional, flags, options, null);
    }
}
