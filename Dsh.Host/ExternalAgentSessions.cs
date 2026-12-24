using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.AgentAdapters;
using Dsh.Boot;
using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Transport;

namespace Dsh.Host;

/**
 * External agent sessions owned by the host (host.agent.* for everything but harness sessions).
 * Terminal mode runs the agent's TUI in the PTY daemon (external session, survives host restarts).
 * ACP mode runs the agent's ACP entry as a child process (acp session, exits with the host and can be resumed).
 * Only sessions started here are known; nothing is scanned or adopted.
 */
internal sealed class ExternalAgentSessions : IAsyncDisposable
{
    private readonly AcpSessionServices _services;
    private readonly HostPtySessions _ptys;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Context _ctx;
    private readonly ConcurrentDictionary<string, AcpAgentSession> _live = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _terminalMcpFiles = new(StringComparer.Ordinal);

    public ExternalAgentSessions(Context ctx, AcpSessionServices services, HostPtySessions ptys)
    {
        _ctx = ctx;
        _services = services;
        _ptys = ptys;
        _services.Registry.SessionExited += OnSessionExited;
    }

    private HostSessionRegistry Registry => _services.Registry;

    /** The harness entry, every built-in adapter with its probed executables, and the two user-defined kinds. */
    public static async Task<IReadOnlyList<RemoteAgentCatalogEntry>> CatalogAsync(CancellationToken cancellationToken)
    {
        var probes = await Task.WhenAll(AgentAdapterCatalog.BuiltIn.Select(adapter => AgentExecutableLocator.ProbeAsync(adapter, cancellationToken))).ConfigureAwait(false);
        var builtIn = AgentAdapterCatalog.BuiltIn.Zip(probes, (adapter, probe) => new RemoteAgentCatalogEntry(
            adapter.Kind, adapter.DisplayName, HostSessionKinds.External, probe.CanRunInteractive || probe.CanRunAcp, probe.CanRunInteractive, probe.CanRunAcp,
            adapter.Syntax.ResumeLatest is not null || probe.CanRunAcp, false, probe.InteractivePath, probe.AcpPath, probe.Version,
            Software.Catalog.SoftwareCatalogRegistry.TryResolveItemId(adapter.Kind)));
        return
        [
            new RemoteAgentCatalogEntry(HostAgentKinds.Dsharp, "DeepSeek Harness", HostSessionKinds.Harness, true, false, false, true, false),
            .. builtIn,
            new RemoteAgentCatalogEntry(AgentKinds.Terminal, "Custom command", HostSessionKinds.External, true, true, false, false, true),
            new RemoteAgentCatalogEntry(AgentKinds.Acp, "Custom ACP agent", HostSessionKinds.Acp, true, false, true, true, true),
        ];
    }

    /**
     * The session's working directory: ProjectPath itself, or a git worktree of its repository.
     * An existing worktree at the requested path is reused; otherwise it is added (relative paths are taken from ProjectPath).
     */
    public static async Task<string> PrepareDirectoryAsync(string projectPath, RemoteWorktreeChoice? worktree, CancellationToken cancellationToken)
    {
        var project = HostPathPolicy.Expand(projectPath);
        if (!Directory.Exists(project))
            throw new DirectoryNotFoundException($"project directory does not exist: {project}");
        if (worktree is null)
            return project;
        var inspector = new GitInspector(project);
        var target = worktree.Path.StartsWith('~') ? HostPathPolicy.Expand(worktree.Path) : Path.GetFullPath(worktree.Path, project);
        var existing = (await inspector.ListWorktreesAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(candidate => string.Equals(Path.TrimEndingDirectorySeparator(candidate.Path), Path.TrimEndingDirectorySeparator(target), PathComparison));
        return existing?.Path ?? (await inspector.AddWorktreeAsync(new GitWorktreeAddRequest(target, worktree.NewBranch, worktree.StartPoint), cancellationToken).ConfigureAwait(false)).Path;
    }

    public bool IsAcp(string sessionId) => Registry.Get(sessionId)?.Kind == HostSessionKinds.Acp;

    public async Task<RemoteSessionSummary> StartAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
    {
        var directory = await PrepareDirectoryAsync(request.ProjectPath, request.Worktree, cancellationToken).ConfigureAwait(false);
        var adapter = AdapterFor(request);
        var mode = request.Mode ?? (request.AgentKind == AgentKinds.Acp ? RemoteAgentModes.Acp : RemoteAgentModes.Terminal);
        var command = mode switch
        {
            RemoteAgentModes.Acp => adapter.Acp ?? throw new NotSupportedException($"{adapter.DisplayName} has no ACP mode"),
            RemoteAgentModes.Terminal => TerminalCommand(adapter, request.InitialPrompt),
            _ => throw new ArgumentException($"unknown agent mode: {mode}"),
        };
        var launch = new HostAgentLaunch(command.Executable, command.Arguments, request.Environment);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var registration = new RemoteSessionSummary($"acp-{Guid.NewGuid():N}",
            mode == RemoteAgentModes.Acp ? HostSessionKinds.Acp : HostSessionKinds.External,
            adapter.Kind, directory, request.Title ?? adapter.DisplayName, HostSessionStatuses.Idle, now, now, 0, null);
        return mode == RemoteAgentModes.Acp
            ? await StartAcpAsync(registration, launch, request.InitialPrompt, cancellationToken).ConfigureAwait(false)
            : await StartTerminalAsync(registration, launch, request.Columns, request.Rows, cancellationToken).ConfigureAwait(false);
    }

    public void Prompt(string sessionId, string text, MessageAttribution? attribution = null, string? messageId = null)
        => Live(sessionId).Prompt(text, attribution, messageId);

    public AcpAgentSession? TryGetSession(string sessionId)
        => _live.TryGetValue(sessionId, out var session) ? session : null;

    public Task WaitTurnAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (TryGetSession(sessionId) is { } session)
            return session.WaitTurnAsync(cancellationToken);
        if (Registry.Get(sessionId) is { Status: HostSessionStatuses.Exited })
            return Task.CompletedTask;
        throw new KeyNotFoundException($"external session \"{sessionId}\" is not running");
    }

    public IReadOnlyList<SessionEvent>? TryReadTranscriptEvents(string sessionId)
    {
        if (TryGetSession(sessionId) is { } live)
            return live.TranscriptSession.SnapshotEvents();
        var id = SessionId.Create(sessionId);
        if (_ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(id) is { } stored)
            return stored.SnapshotEvents();
        var persistence = _ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        if (persistence?.Stat(id) is not null)
        {
            using var handle = persistence.Open(id, SessionAccess.Read);
            return handle.Read();
        }
        return null;
    }

    public Task CancelAsync(string sessionId, CancellationToken cancellationToken) => Live(sessionId).CancelAsync(cancellationToken);

    /** Ends the agent process; the registry records the exit (with the exit code the process reported). */
    public async Task StopAsync(string sessionId, CancellationToken cancellationToken)
    {
        var record = Registry.Get(sessionId) ?? throw new InvalidOperationException($"unknown agent session: {sessionId}");
        if (record.Kind == HostSessionKinds.External)
        {
            await _ptys.StopAsync(sessionId, cancellationToken).ConfigureAwait(false);
            CleanupTerminalArtifacts(sessionId);
            return;
        }
        CleanupTerminalArtifacts(sessionId);
        if (!_live.TryRemove(sessionId, out var session))
            return;
        await session.DisposeAsync().ConfigureAwait(false);
    }

    /**
     * ACP sessions reopen the agent's own session under the same host session id.
     * Terminal-mode agents start again with their adapter's "continue the latest session" arguments in the same directory and come back
     * as a new session (the PTY daemon names PTYs); the exited record stays as it was.
     */
    public async Task<RemoteSessionSummary> ResumeAsync(string sessionId, CancellationToken cancellationToken)
    {
        var record = Registry.Get(sessionId) ?? throw new InvalidOperationException($"unknown agent session: {sessionId}");
        if (record.Status != HostSessionStatuses.Exited)
            throw new InvalidOperationException($"session {sessionId} is still running");
        var launch = Registry.AgentLaunch(sessionId) ?? throw new InvalidOperationException($"session {sessionId} has no agent launch command");
        if (record.Kind == HostSessionKinds.Acp)
            return await StartAcpAsync(record, launch, null, cancellationToken).ConfigureAwait(false);
        var adapter = AgentAdapterCatalog.Find(record.AgentKind!);
        var command = adapter?.ResumeCommand() ?? throw new NotSupportedException($"{record.Title ?? record.AgentKind} has no resume arguments");
        return await StartTerminalAsync(record, launch with { Executable = command.Executable, Arguments = command.Arguments }, null, null, cancellationToken).ConfigureAwait(false);
    }


    private async Task<RemoteSessionSummary> StartTerminalAsync(RemoteSessionSummary record, HostAgentLaunch launch, int? columns, int? rows, CancellationToken cancellationToken)
    {
        var executable = AgentExecutableLocator.Resolve(launch.Executable)
            ?? throw new FileNotFoundException($"agent executable not found on PATH: {launch.Executable}", launch.Executable);
        var (injectedArgs, configFile) = PrepareTerminalMcpArguments(record, launch.Arguments);
        try
        {
            var start = new RemotePtyStartRequest(executable, injectedArgs, record.ProjectPath, columns, rows, record.Title);
            var id = await _ptys.StartAgentAsync(start, record.ProjectPath!, record.AgentKind!, launch.Environment, cancellationToken).ConfigureAwait(false);
            McpServer?.RebindSessionId(record.SessionId, id);
            if (configFile is not null)
            {
                if (Registry.Get(id) is { Status: HostSessionStatuses.Exited })
                    TryDeleteFile(configFile);
                else
                    _terminalMcpFiles[id] = configFile;
            }
            return Registry.Get(id) ?? throw new InvalidOperationException($"session {id} was not registered");
        }
        catch
        {
            CleanupTerminalArtifacts(record.SessionId);
            if (configFile is not null)
                TryDeleteFile(configFile);
            throw;
        }
    }

    internal (IReadOnlyList<string> Arguments, string? ConfigFile) PrepareTerminalMcpArguments(
        RemoteSessionSummary record,
        IReadOnlyList<string> baseArguments)
    {
        var mcp = _services.McpServer ?? _ctx.GetProp(HostOrchestratorMcpServer.PropName) as HostOrchestratorMcpServer;
        if (mcp is null || !ShouldAutoInjectMcp())
            return (baseArguments, null);
        var kind = record.AgentKind ?? AgentKinds.Terminal;
        var customSpec = FindCustomAdapter(kind);
        if (customSpec is { McpArgs.Count: > 0 })
            return ExpandCustomMcpArgs(baseArguments, customSpec.McpArgs, record, mcp);
        if (string.Equals(kind, AgentKinds.ClaudeCode, StringComparison.Ordinal))
        {
            var sessionUrl = mcp.IssueSessionUrl(record.SessionId, kind, record.Title);
            var filePath = WriteMcpConfigFile(record.SessionId, sessionUrl);
            return ([.. baseArguments, "--mcp-config", filePath], filePath);
        }
        if (string.Equals(kind, AgentKinds.Codex, StringComparison.Ordinal))
        {
            var sessionUrl = mcp.IssueSessionUrl(record.SessionId, kind, record.Title);
            return ([.. baseArguments, "-c", $"mcp_servers.{HostOrchestratorMcpServer.ServerName.Replace('-', '_')}.url=\"{sessionUrl}\""], null);
        }
        return (baseArguments, null);
    }

    private (IReadOnlyList<string> Arguments, string? ConfigFile) ExpandCustomMcpArgs(
        IReadOnlyList<string> baseArguments,
        IReadOnlyList<string> templateArgs,
        RemoteSessionSummary record,
        HostOrchestratorMcpServer mcp)
    {
        var sessionUrl = mcp.IssueSessionUrl(record.SessionId, record.AgentKind ?? AgentKinds.Terminal, record.Title);
        string? configFile = null;
        var expanded = new List<string>(baseArguments.Count + templateArgs.Count);
        expanded.AddRange(baseArguments);
        foreach (var raw in templateArgs)
        {
            var value = raw.Replace("{mcpUrl}", sessionUrl, StringComparison.Ordinal);
            if (value.Contains("{mcpConfigFile}", StringComparison.Ordinal))
            {
                configFile ??= WriteMcpConfigFile(record.SessionId, sessionUrl);
                value = value.Replace("{mcpConfigFile}", configFile, StringComparison.Ordinal);
            }
            expanded.Add(value);
        }
        return (expanded, configFile);
    }

    private string WriteMcpConfigFile(string sessionId, string sessionUrl)
    {
        var root = _services.HomeRoot ?? _ctx.GetProp("dshHomePath") as string ?? HarnessStorage.ResolveDefaultHome().Root;
        var dir = Path.Combine(root, "run", "mcp-configs");
        OwnerOnlyFiles.EnsureDirectory(dir);
        var path = Path.Combine(dir, $"{sessionId}.json");
        var rootObj = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [HostOrchestratorMcpServer.ServerName] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = sessionUrl,
                },
            },
        };
        OwnerOnlyFiles.Write(path, JsonSerializer.SerializeToUtf8Bytes(rootObj, DshHostJsonContext.Default.JsonObject));
        return path;
    }

    private bool ShouldAutoInjectMcp()
        => TryLoadSettings()?.Mesh?.AutoInjectMcp ?? true;

    private CustomAgentAdapterSettings? FindCustomAdapter(string kind)
        => TryLoadSettings()?.Mesh?.CustomAdapters.FirstOrDefault(item => string.Equals(item.Kind, kind, StringComparison.Ordinal));

    private HarnessSettings? TryLoadSettings()
    {
        if (_ctx.Get<SafetyPolicySource>(SafetyPolicySource.ServiceName, false) is { } policy)
            return policy.Read();
        var homePath = _services.HomeRoot ?? _ctx.GetProp("dshHomePath") as string;
        if (string.IsNullOrWhiteSpace(homePath))
            return null;
        var home = HarnessHome.Resolve(homePath);
        return File.Exists(home.SettingsFile) ? HarnessSettings.Load(home) : null;
    }

    private HostOrchestratorMcpServer? McpServer
        => _services.McpServer ?? _ctx.GetProp(HostOrchestratorMcpServer.PropName) as HostOrchestratorMcpServer;

    private void OnSessionExited(RemoteSessionSummary exited)
        => CleanupTerminalArtifacts(exited.SessionId);

    private void CleanupTerminalArtifacts(string sessionId)
    {
        McpServer?.RevokeSessionTokens(sessionId);
        if (_terminalMcpFiles.TryRemove(sessionId, out var path))
            TryDeleteFile(path);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    /** Registered only after the agent accepted the session, so a failed start leaves nothing behind. */
    private async Task<RemoteSessionSummary> StartAcpAsync(RemoteSessionSummary record, HostAgentLaunch launch, string? initialPrompt, CancellationToken cancellationToken)
    {
        var command = new AgentCommand(launch.Executable, launch.Arguments);
        var session = await AcpAgentSession.StartAsync(record, command, launch.Environment, launch.AcpSessionId, _ctx, _services, cancellationToken).ConfigureAwait(false);
        Registry.Register(record with { Status = HostSessionStatuses.Idle, ExitCode = null }, launch with { AcpSessionId = session.AcpSessionId });
        _live[record.SessionId] = session;
        _ = WatchExitAsync(session);
        await Registry.FlushAsync().ConfigureAwait(false);
        if (initialPrompt is not null)
            session.Prompt(initialPrompt);
        return Registry.Get(record.SessionId)!;
    }

    /** An agent that exits by itself is released here; one stopped through StopAsync was already removed. */
    private async Task WatchExitAsync(AcpAgentSession session)
    {
        await session.Exited.ConfigureAwait(false);
        if (_live.TryRemove(new KeyValuePair<string, AcpAgentSession>(session.SessionId, session)))
            await session.DisposeAsync().ConfigureAwait(false);
    }


    private AcpAgentSession Live(string sessionId)
        => _live.TryGetValue(sessionId, out var session) ? session : throw new InvalidOperationException($"ACP session {sessionId} is not running");


    private AgentAdapter AdapterFor(RemoteAgentStartRequest request)
    {
        if (AgentAdapterCatalog.Find(request.AgentKind) is { } builtIn)
            return builtIn;
        if (FindCustomAdapter(request.AgentKind) is { } customDef && customDef.Kind is { Length: > 0 } kind)
        {
            var interactive = customDef.Command is { Count: > 0 }
                ? new AgentCommand(customDef.Command[0], [.. customDef.Command.Skip(1)])
                : null;
            var acp = customDef.AcpCommand is { Count: > 0 }
                ? new AgentCommand(customDef.AcpCommand[0], [.. customDef.AcpCommand.Skip(1)])
                : null;
            return AgentAdapterCatalog.Custom(kind, customDef.DisplayName ?? kind, interactive, acp);
        }
        var command = request.Command is { } custom
            ? new AgentCommand(custom.Executable, custom.Arguments)
            : throw new ArgumentException($"agent kind {request.AgentKind} needs a command");
        var name = request.Title ?? Path.GetFileName(command.Executable);
        return request.AgentKind switch
        {
            AgentKinds.Terminal => AgentAdapterCatalog.Terminal(name, command),
            AgentKinds.Acp => AgentAdapterCatalog.GenericAcp(name, command),
            _ => throw new ArgumentException($"unknown agent kind: {request.AgentKind}"),
        };
    }

    /** Built-in agents take the prompt through their own syntax; a custom command takes it where an argument is exactly "{prompt}". */
    private static AgentCommand TerminalCommand(AgentAdapter adapter, string? prompt)
    {
        if (adapter.Kind != AgentKinds.Terminal)
            return adapter.InteractiveCommand(prompt) ?? throw new NotSupportedException($"{adapter.DisplayName} has no terminal mode");
        var command = adapter.Interactive!;
        if (prompt is not null && !command.Arguments.Contains(AgentLaunchSyntax.PromptToken))
            throw new ArgumentException($"the command takes no initial prompt: put {AgentLaunchSyntax.PromptToken} where it belongs among the arguments");
        return command with
        {
            Arguments = [.. command.Arguments.Where(argument => prompt is not null || argument != AgentLaunchSyntax.PromptToken)
                .Select(argument => argument == AgentLaunchSyntax.PromptToken ? prompt! : argument)],
        };
    }


    /** ACP agents end with the host (their sessions stay resumable); terminal-mode agents stay in the PTY daemon. */
    public async ValueTask DisposeAsync()
    {
        _services.Registry.SessionExited -= OnSessionExited;
        foreach (var id in _terminalMcpFiles.Keys.ToList())
            CleanupTerminalArtifacts(id);
        foreach (var id in _live.Keys)
        {
            if (_live.TryRemove(id, out var session))
                await session.DisposeAsync().ConfigureAwait(false);
        }
    }
}

