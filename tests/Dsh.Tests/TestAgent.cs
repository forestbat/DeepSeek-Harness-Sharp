using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

/** 工具/命令类测试用的最小 IAgent: 只带身份与一条会话, 记录注入消息, 其余动作是空实现。 */
internal sealed class TestAgent : IAgent
{
    private readonly AgentRegistry? _registry;

    public TestAgent(Context ctx, string? cwd = null, Session? session = null, AgentOptions? options = null,
        AgentStatus? status = null, bool openTurn = false, AgentRegistry? registry = null)
    {
        Ctx = ctx;
        Options = options ?? new AgentOptions();
        Status = status ?? AgentStatus.Idle;
        _registry = registry;
        var id = SessionId.Create($"session-{Guid.NewGuid():N}");
        Session = session ?? Session.Create(id, null, new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = 0,
            Cwd = cwd ?? Path.GetTempPath(),
            IsSeeded = false,
        });
        if (openTurn)
            Session.Append(new TurnStartPayload(1));
    }

    public SessionId Id => Session.Id;
    public AgentId AgentId => Session.Header.AgentId ?? AgentId.FromSession(Id);
    public Session Session { get; }
    public ScopeKey ScopeKey { get; } = new();
    public Context Ctx { get; }
    public AgentStatus Status { get; set; }
    public AgentOptions Options { get; }
    public List<UserMessage> Injected { get; } = [];
    public List<UserMessage> Followups { get; } = [];
    public List<UserMessage> Steers { get; } = [];

    public void Register() => _registry!.Register(this);
    public void Cancel(AgentCancelCause cause, bool keepInbox = false) { }
    public Task WhenIdle() => Task.CompletedTask;
    public void Send(UserMessage message, string target, bool wakeup) { }
    public void Followup(UserMessage message) => Followups.Add(message);
    public void Steer(UserMessage message) => Steers.Add(message);
    public void Inject(UserMessage message) => Injected.Add(message);
}
