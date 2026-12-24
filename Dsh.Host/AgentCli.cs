using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Host;

/** First-class CLI entry point (`dsharp agent <subcommand>`) sharing the host Mesh RPC control plane. */
public static class AgentCli
{
    private const string UsageText = """
        Usage: dsharp agent <subcommand> [options]
          discover [--query <text>] [--kind <kind>] [--scope all|host|localMachine|lan|space] [--cwd <dir>] [--include-exited] [--json]
          dispatch --kind <kind> [--acp | --terminal] [--cwd <dir>] [--worktree <branch>] [--name <title>] [--prompt <text>] [--wait] [--json]
          send <target-id> <message> [--intent notify|task|steer] [--json]
          read <target-id> [--since <seq>] [--lines <n>] [--json]
          wait <target-id> [--timeout <ms>] [--json]
          cancel <target-id> [--json]
          board read [--board <id>] [--since <seq>] [--lines <n>] [--json]
          board post --to <target> --kind <INFO|ASK|RESULT|HOLD|VETO> --body <text> [--board <id>] [--json]
          peers [--json]
        """;

    public static bool Handles(string[] args) => args.Length > 0 && args[0] == "agent";

    public static async Task<int> RunAsync(
        HarnessHome home,
        string[] args,
        CancellationToken cancellationToken = default,
        TextWriter? stdout = null,
        TextWriter? stderr = null)
    {
        var output = stdout ?? Console.Out;
        var error = stderr ?? Console.Error;
        var rest = args.Length > 0 && args[0] == "agent" ? args[1..] : args;
        if (rest.Length == 0 || rest.Contains("--help") || rest.Contains("-h"))
        {
            await output.WriteLineAsync(UsageText).ConfigureAwait(false);
            return 0;
        }

        var (positional, flags, options) = Parse(rest);
        var json = flags.Contains("--json");
        var subcommand = positional.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(subcommand))
        {
            await error.WriteLineAsync("dsharp agent: subcommand is required (try `dsharp agent --help`)").ConfigureAwait(false);
            return 2;
        }

        try
        {
            await HostAutostart.EnsureRunningAsync(home, null, cancellationToken).ConfigureAwait(false);
            await using var client = await RemoteHostConnector.TryConnectClientAsync(
                home.Root, null, "dsharp-agent-cli", cancellationToken).ConfigureAwait(false);
            if (client?.GetCapability<IWorkspaceMesh>() is not { } mesh)
            {
                await error.WriteLineAsync("dsharp agent: connected host does not expose Agent Mesh capability").ConfigureAwait(false);
                return 1;
            }
            return await ExecuteAsync(mesh, subcommand, positional, flags, options, json, output, error, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            await error.WriteLineAsync($"dsharp agent: {failure.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    internal static async Task<int> ExecuteForMeshAsync(
        IWorkspaceMesh mesh,
        string[] args,
        CancellationToken cancellationToken = default,
        TextWriter? stdout = null,
        TextWriter? stderr = null)
    {
        var output = stdout ?? Console.Out;
        var error = stderr ?? Console.Error;
        var rest = args.Length > 0 && args[0] == "agent" ? args[1..] : args;
        var (positional, flags, options) = Parse(rest);
        var json = flags.Contains("--json");
        var subcommand = positional.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(subcommand))
            return 2;
        return await ExecuteAsync(mesh, subcommand, positional, flags, options, json, output, error, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ExecuteAsync(
        IWorkspaceMesh mesh,
        string subcommand,
        List<string> positional,
        HashSet<string> flags,
        Dictionary<string, string> options,
        bool json,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        switch (subcommand)
        {
            case "discover":
            {
                var scope = Enum.TryParse<AgentDiscoveryScope>(options.GetValueOrDefault("--scope"), true, out var sc)
                    ? sc
                    : AgentDiscoveryScope.All;
                var query = new AgentDiscoveryQuery(
                    Query: options.GetValueOrDefault("--query"),
                    Kind: options.GetValueOrDefault("--kind"),
                    Scope: scope,
                    Cwd: options.GetValueOrDefault("--cwd"),
                    IncludeExited: flags.Contains("--include-exited"));
                var entries = await mesh.DiscoverAgentsAsync(query, ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(entries, DshHostJsonContext.Default.IReadOnlyListAgentDiscoveryEntry)).ConfigureAwait(false);
                else if (entries.Count == 0)
                    await output.WriteLineAsync("(no matching agents found)").ConfigureAwait(false);
                else
                {
                    foreach (var entry in entries)
                    {
                        var branch = entry.GitBranch is { Length: > 0 } b ? $" branch={b} (+chg:{entry.ChangedFilesCount})" : "";
                        await output.WriteLineAsync($"{entry.EntryId}\t{entry.Source}\t{entry.AgentKind}/{entry.Mode}\t{entry.State}\t{entry.Name}{branch}").ConfigureAwait(false);
                    }
                }
                return 0;
            }
            case "dispatch":
            {
                var kind = options.GetValueOrDefault("--kind") ?? throw new ArgumentException("--kind is required");
                var mode = flags.Contains("--acp") ? RemoteAgentModes.Acp
                    : flags.Contains("--terminal") ? RemoteAgentModes.Terminal
                    : options.GetValueOrDefault("--mode");
                var snapshot = await mesh.DispatchAgentAsync(new RemoteMeshDispatchRequest(
                    kind,
                    mode,
                    options.GetValueOrDefault("--cwd") ?? Directory.GetCurrentDirectory(),
                    options.GetValueOrDefault("--prompt"),
                    options.GetValueOrDefault("--name"),
                    options.GetValueOrDefault("--target"),
                    WorktreeBranch: options.GetValueOrDefault("--worktree"),
                    WaitForCompletion: flags.Contains("--wait")), ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(snapshot, DshHostJsonContext.Default.AgentExecutionSnapshot)).ConfigureAwait(false);
                else
                    await output.WriteLineAsync($"dispatched agent={snapshot.AgentId.Value} session={snapshot.SessionId?.Value ?? "-"} state={snapshot.State}").ConfigureAwait(false);
                return 0;
            }
            case "send":
            {
                if (positional.Count < 3)
                    throw new ArgumentException("usage: dsharp agent send <target-id> <message>");
                var intent = Enum.TryParse<AgentMessageIntent>(options.GetValueOrDefault("--intent"), true, out var parsed)
                    ? parsed
                    : AgentMessageIntent.Task;
                var result = await mesh.SendToAgentAsync(new RemoteMeshSendRequest(positional[1], positional[2], intent), ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(result, DshHostJsonContext.Default.AgentDeliveryResult)).ConfigureAwait(false);
                else
                    await output.WriteLineAsync($"{result.Status} envelope={result.EnvelopeId} target={result.TargetAgentId.Value}").ConfigureAwait(false);
                return 0;
            }
            case "read":
            {
                if (positional.Count < 2)
                    throw new ArgumentException("usage: dsharp agent read <target-id>");
                var since = long.TryParse(options.GetValueOrDefault("--since"), out var s) ? s : 0;
                var lines = int.TryParse(options.GetValueOrDefault("--lines"), out var l) ? l : 80;
                var snap = await mesh.ReadAgentOutputAsync(new RemoteMeshReadRequest(positional[1], since, lines), ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(snap, DshHostJsonContext.Default.AgentOutputSnapshot)).ConfigureAwait(false);
                else
                    foreach (var line in snap.Lines)
                        await output.WriteLineAsync(line).ConfigureAwait(false);
                return 0;
            }
            case "wait":
            {
                if (positional.Count < 2)
                    throw new ArgumentException("usage: dsharp agent wait <target-id>");
                var timeout = int.TryParse(options.GetValueOrDefault("--timeout"), out var t) ? t : 30_000;
                var snap = await mesh.WaitAgentAsync(new RemoteMeshWaitRequest(positional[1], timeout), ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(snap, DshHostJsonContext.Default.AgentExecutionSnapshot)).ConfigureAwait(false);
                else
                    await output.WriteLineAsync($"{snap.AgentId.Value} state={snap.State} completed={snap.Completed}").ConfigureAwait(false);
                return 0;
            }
            case "cancel":
            {
                if (positional.Count < 2)
                    throw new ArgumentException("usage: dsharp agent cancel <target-id>");
                var cancelled = await mesh.CancelAgentAsync(positional[1], ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync($"{{\"cancelled\":{(cancelled ? "true" : "false")}}}").ConfigureAwait(false);
                else
                    await output.WriteLineAsync(cancelled ? "cancelled" : "not cancelled").ConfigureAwait(false);
                return cancelled ? 0 : 1;
            }
            case "board":
            {
                var action = positional.ElementAtOrDefault(1) ?? "read";
                if (action == "post")
                {
                    var posted = await mesh.PostBoardAsync(new HostBoardPostRequest(
                        options.GetValueOrDefault("--to") ?? "ALL",
                        options.GetValueOrDefault("--kind") ?? "INFO",
                        options.GetValueOrDefault("--body") ?? throw new ArgumentException("--body is required"),
                        options.GetValueOrDefault("--board")), ct).ConfigureAwait(false);
                    await output.WriteLineAsync(json
                        ? JsonSerializer.Serialize(posted, DshHostJsonContext.Default.HostBoardMessageInfo)
                        : $"#{posted.Seq} [{posted.Kind}] {posted.From} -> {posted.To}: {posted.Body}").ConfigureAwait(false);
                    return 0;
                }
                var since = long.TryParse(options.GetValueOrDefault("--since"), out var bSince) ? bSince : 0;
                var limit = int.TryParse(options.GetValueOrDefault("--lines"), out var bLines) ? bLines : 30;
                var board = await mesh.ReadBoardAsync(new HostBoardReadRequest(options.GetValueOrDefault("--board"), since, limit), ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(board, DshHostJsonContext.Default.HostBoardSnapshot)).ConfigureAwait(false);
                else
                {
                    foreach (var msg in board.Messages)
                        await output.WriteLineAsync($"#{msg.Seq} [{msg.Kind}] {msg.From} -> {msg.To}: {msg.Body}").ConfigureAwait(false);
                    foreach (var claim in board.Claims)
                        await output.WriteLineAsync($"claim {claim.Id} owner={claim.Owner} {claim.Path}:{claim.StartLine}-{claim.EndLine} ({claim.Intent})").ConfigureAwait(false);
                }
                return 0;
            }
            case "peers":
            {
                var peers = await mesh.ListLanPeersAsync(ct).ConfigureAwait(false);
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(peers, DshHostJsonContext.Default.IReadOnlyListLanPeerBeacon)).ConfigureAwait(false);
                else if (peers.Count == 0)
                    await output.WriteLineAsync("(no LAN peer beacons detected)").ConfigureAwait(false);
                else
                    foreach (var peer in peers)
                        await output.WriteLineAsync($"{peer.NodeId}\t{peer.DisplayName}\t{peer.Endpoint}").ConfigureAwait(false);
                return 0;
            }
            default:
                await error.WriteLineAsync($"dsharp agent: unknown subcommand \"{subcommand}\"").ConfigureAwait(false);
                return 2;
        }
    }

    private static (List<string> Positional, HashSet<string> Flags, Dictionary<string, string> Options) Parse(string[] args)
    {
        var positional = new List<string>();
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
                continue;
            }
            if (arg is "--json" or "--acp" or "--terminal" or "--include-exited" or "--wait")
            {
                flags.Add(arg);
                continue;
            }
            if (i + 1 < args.Length)
                options[arg] = args[++i];
        }
        return (positional, flags, options);
    }
}
