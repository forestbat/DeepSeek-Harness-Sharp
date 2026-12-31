using System.Text.Json;
using Dsh.Acp;
using Dsh.Core;
using Dsh.AgentAdapters;
using Dsh.AgentAdapters.Acp;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Notifications;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Agent;

namespace Dsh.Host;

/** What an ACP session needs from the host: the registry, pending queue, notification history, and optional orchestrator MCP bridge. */
internal sealed record AcpSessionServices(
    HostSessionRegistry Registry,
    HostPendingDecisions Pending,
    HostNotificationCenter Notifications,
    HostOrchestratorMcpServer? McpServer = null,
    string? HomeRoot = null);

/**
 * One external agent driven over ACP and owned by the Host; the process outlives client connections.
 * Turns run in the background and updates feed the shared transcript.
 * Pending decisions are shared across clients with first-winner semantics and only the provider's once options are selected.
 * Remembered approvals reuse the existing logical Session journal for an exact stable tool name.
 * A cancelled request answers "cancelled", and persisted history remains readable after the process exits.
 */
internal sealed class AcpAgentSession : IAsyncDisposable
{
    /** initialize and session/new of a cold agent take seconds (OpenCode starts an internal server first). */
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(90);

    /** Error code on turn/end when session/prompt failed instead of returning a stop reason. */
    private const string PromptFailedCode = "acp_prompt_failed";

    private readonly AcpAgentProcess _process;
    private readonly AcpTranscript _transcript;
    private readonly AcpSessionServices _services;
    private readonly HostOrchestratorMcpServer? _mcpServer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _turnGate = new();
    private Task _turn = Task.CompletedTask;

    private AcpAgentSession(
        string sessionId,
        string acpSessionId,
        AcpAgentProcess process,
        AcpTranscript transcript,
        AcpSessionServices services,
        HostOrchestratorMcpServer? mcpServer)
    {
        SessionId = sessionId;
        AcpSessionId = acpSessionId;
        _process = process;
        _transcript = transcript;
        _services = services;
        _mcpServer = mcpServer;
        process.Client.SessionUpdate += OnUpdate;
        _ = PumpPermissionsAsync();
    }

    public string SessionId { get; }

    /** The agent's own session id, kept for session/resume after the process ends. */
    public string AcpSessionId { get; }

    /** Completes with the exit code once the agent process is gone. */
    public Task<int> Exited => _process.Exited;

    public Session TranscriptSession => _transcript.Session;

    public bool IsTurnRunning
    {
        get
        {
            lock (_turnGate)
                return !_turn.IsCompleted;
        }
    }

    public Task WaitTurnAsync(CancellationToken cancellationToken = default)
    {
        Task turn;
        lock (_turnGate)
            turn = _turn;
        return turn.WaitAsync(cancellationToken);
    }

    /**
     * Starts the agent process and opens a new ACP session, or reopens ResumeId (session/resume when supported, else session/load,
     * whose history replay is not recorded again because the transcript already holds it).
     */
    public static async Task<AcpAgentSession> StartAsync(
        RemoteSessionSummary registration,
        AgentCommand command,
        IReadOnlyDictionary<string, string>? environment,
        string? resumeId,
        Context ctx,
        AcpSessionServices services,
        CancellationToken cancellationToken)
    {
        var workingDirectory = registration.ProjectPath!;
        var process = AcpAgentProcess.Start(command, workingDirectory, environment);
        try
        {
            var client = process.Client;
            var info = await client.InitializeAsync(new AcpImplementationInfo("dsharp-host", HostProtocol.ReleaseVersion), cancellationToken).WaitAsync(HandshakeTimeout, cancellationToken).ConfigureAwait(false);
            var mcpServer = services.McpServer ?? ctx.GetProp(HostOrchestratorMcpServer.PropName) as HostOrchestratorMcpServer;
            var mcpServers = mcpServer is { } mcp
                ? mcp.BuildAcpMcpServers(registration.SessionId, registration.AgentKind ?? AgentKinds.Acp, registration.Title, info.SupportsHttpMcp, services.HomeRoot)
                : null;
            var opened = resumeId is null
                ? client.NewSessionAsync(workingDirectory, mcpServers, cancellationToken)
                : info.CanResumeSession ? client.ResumeSessionAsync(resumeId, workingDirectory, mcpServers, cancellationToken)
                : info.CanLoadSession ? client.LoadSessionAsync(resumeId, workingDirectory, mcpServers, cancellationToken)
                : throw new NotSupportedException($"{command.Executable} can neither resume nor load ACP sessions");
            var session = await opened.WaitAsync(HandshakeTimeout, cancellationToken).ConfigureAwait(false);
            var acpSessionId = session.SessionId ?? resumeId ?? throw new InvalidOperationException("the agent returned no session id");
            var transcript = await AcpTranscript.OpenAsync(ctx, registration).ConfigureAwait(false);
            return new AcpAgentSession(registration.SessionId, acpSessionId, process, transcript, services, mcpServer);
        }
        catch
        {
            await process.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /** Hands one user turn to the agent; throws when a turn is still running. */
    public int Prompt(string text, MessageAttribution? attribution = null, string? messageId = null)
    {
        var promptText = FormatPromptText(text, attribution);
        var source = attribution is not null ? AgentEnvelopeFactory.CreateRemoteRoomPromptSource() : null;
        lock (_turnGate)
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            if (!_turn.IsCompleted)
                throw new InvalidOperationException($"session {SessionId} is still running a turn; cancel it first");
            _transcript.BeginTurn(promptText, source, messageId);
            var startedTurn = CurrentTurnNumber();
            _services.Registry.SetLiveStatus(SessionId, HostSessionStatuses.Running);
            _turn = RunTurnAsync(promptText);
            return startedTurn;
        }
    }

    private int CurrentTurnNumber()
    {
        var session = _transcript.Session;
        for (var seq = session.Seq - 1; seq >= session.ResidentFrom; seq--)
        {
            if (session.EventAt(seq)?.Data is TurnStartPayload start)
                return start.Turn;
        }
        return 0;
    }

    internal static string FormatPromptText(string text, MessageAttribution? attribution)
        => attribution is null
            ? text
            : AgentEnvelopeFactory.FormatMessageEnvelopeText(
                "REMOTE MESSAGE",
                attribution.Sender,
                attribution.TrustLevel,
                attribution.Intent,
                text,
                includeSenderId: true);

    /** session/cancel: the agent ends the turn with stopReason "cancelled"; its open permission requests are answered "cancelled". */
    public Task CancelAsync(CancellationToken cancellationToken) => _process.Client.CancelAsync(AcpSessionId, cancellationToken);

    private async Task RunTurnAsync(string text)
    {
        var failed = false;
        try
        {
            var stopReason = await _process.Client.PromptAsync(AcpSessionId, text, _lifetime.Token).ConfigureAwait(false);
            _transcript.EndTurn(stopReason);
            failed = string.Equals(stopReason, AcpMethods.StopRefusal, StringComparison.Ordinal)
                || (!string.Equals(stopReason, AcpMethods.StopEndTurn, StringComparison.Ordinal)
                    && !string.Equals(stopReason, AcpMethods.StopCancelled, StringComparison.Ordinal)
                    && !string.Equals(stopReason, AcpMethods.StopMaxTokens, StringComparison.Ordinal));
        }
        catch (Exception error)
        {
            if (_lifetime.IsCancellationRequested)
                return;
            failed = true;
            _transcript.FailTurn(error.Message, PromptFailedCode);
            _services.Notifications.Report(NotificationKind.Error, SessionId, $"{_services.Notifications.Label(SessionId)} failed", error.Message);
        }
        _services.Registry.SetLiveStatus(SessionId, HostSessionStatuses.Idle);
        _services.Registry.RecordTurnCompleted(SessionId, failed);
    }

    private void OnUpdate(AcpSessionUpdate update)
    {
        if (update.SessionId == AcpSessionId)
            _transcript.Apply(update);
    }

    private async Task PumpPermissionsAsync()
    {
        try
        {
            await foreach (var permission in _process.Client.PermissionRequests.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                _ = BridgePermissionAsync(permission);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /** The request is scoped to its own id, so a request the agent withdrew (turn cancelled, agent gone) is cancelled for every client. */
    private async Task BridgePermissionAsync(AcpPermissionRequest permission)
    {
        if (permission.IsResolved)
            return;
        var toolCall = permission.ToolCall;
        var arguments = toolCall.Raw.ValueKind == JsonValueKind.Object && toolCall.Raw.TryGetProperty("rawInput", out var input) ? input.GetRawText() : null;
        var stableName = toolCall.Raw.ValueKind == JsonValueKind.Object && toolCall.Raw.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString() : null;
        if (string.IsNullOrWhiteSpace(stableName))
            stableName = null;
        var (allowOnce, rejectOnce) = OnceOptions(permission.Options);
        if (_transcript.TryCompletePermissionWithoutPrompt(permission, stableName, arguments, allowOnce))
            return;
        var toolName = stableName ?? toolCall.Kind ?? toolCall.Title ?? "tool";
        var request = new RemoteApprovalRequest(permission.RequestId, SessionId, toolName, arguments, toolCall.Title,
            ApprovalHints.Impact(toolName, arguments), new RemoteApprovalAvailability(allowOnce is not null,
                allowOnce is not null && stableName is not null, rejectOnce is not null));
        var answer = _services.Pending.AskApprovalAsync(request, permission.RequestId);
        if (await Task.WhenAny(answer, permission.Outcome).ConfigureAwait(false) != answer)
        {
            _services.Pending.CancelScope(permission.RequestId);
            return;
        }
        var response = await answer.ConfigureAwait(false);
        var outcome = response switch
        {
            null or { Cancelled: true } => ApprovalOutcome.Cancelled,
            { Allow: true, RememberForSession: true } => ApprovalOutcome.AllowedForSession,
            { Allow: true } => ApprovalOutcome.AllowedOnce,
            _ => ApprovalOutcome.Rejected,
        };
        var option = outcome switch
        {
            ApprovalOutcome.AllowedOnce or ApprovalOutcome.AllowedForSession => allowOnce,
            ApprovalOutcome.Rejected => rejectOnce,
            _ => null,
        };
        _transcript.CompletePermission(permission, toolName, arguments, option, outcome);
    }

    private static (AcpPermissionOption? Allow, AcpPermissionOption? Reject) OnceOptions(IReadOnlyList<AcpPermissionOption> options)
    {
        AcpPermissionOption? allow = null;
        AcpPermissionOption? reject = null;
        for (var index = 0; index < options.Count; index++)
        {
            var option = options[index];
            if (option.Kind == AcpMethods.PermissionAllowOnce)
                allow ??= option;
            else if (option.Kind == AcpMethods.PermissionRejectOnce)
                reject ??= option;
            if (allow is not null && reject is not null)
                break;
        }
        return (allow, reject);
    }

    /** Ends the agent process: stdin closed, then killed after a grace period. */
    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        Task turn;
        lock (_turnGate)
            turn = _turn;
        _process.Client.SessionUpdate -= OnUpdate;
        await _process.DisposeAsync().ConfigureAwait(false);
        await turn.ConfigureAwait(false);
        await _transcript.DisposeAsync().ConfigureAwait(false);
        _mcpServer?.RevokeSessionTokens(SessionId);
        _services.Registry.MarkExited(SessionId, await Exited.ConfigureAwait(false));
        _lifetime.Dispose();
    }
}


