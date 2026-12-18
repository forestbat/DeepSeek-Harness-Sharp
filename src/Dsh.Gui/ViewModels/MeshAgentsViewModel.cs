using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Core;
using Dsh.RemoteHost;

namespace Dsh.Gui.ViewModels;

/** Manages persistent agent registration, wake/suspend lifecycle, and cross-agent messaging. */
public sealed partial class MeshAgentsViewModel : ObservableObject
{
    private readonly AgentMeshViewModel _host;

    internal MeshAgentsViewModel(AgentMeshViewModel host)
    {
        _host = host;
    }

    public ObservableCollection<AgentProfile> Items { get; } = [];

    public IReadOnlyList<AgentBackendKind> BackendKinds { get; } = Enum.GetValues<AgentBackendKind>();

    public IReadOnlyList<AgentMessageIntent> MessageIntents { get; } = Enum.GetValues<AgentMessageIntent>();

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private AgentProfile? _selectedAgent;
    [ObservableProperty] private string _newAgentName = "";
    [ObservableProperty] private string _newAgentDescription = "";
    [ObservableProperty] private AgentBackendKind _newAgentBackendKind = AgentBackendKind.Local;
    [ObservableProperty] private string _agentMessageText = "";
    [ObservableProperty] private AgentMessageIntent _agentMessageIntent = AgentMessageIntent.Task;
    [ObservableProperty] private string _lastDeliverySummary = "";

    internal void Sync(IReadOnlyList<AgentProfile> agents)
    {
        var selectedId = SelectedAgent?.AgentId;
        AgentMeshViewModel.SyncCollection(Items, agents);
        if (selectedId is { } id)
            SelectedAgent = Items.FirstOrDefault(agent => agent.AgentId == id);
    }

    internal void Reset()
    {
        Items.Clear();
        SelectedAgent = null;
        LastDeliverySummary = "";
    }

    [RelayCommand]
    private Task CreateAgentAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(NewAgentName))
        {
            _host.SetStatus("请输入智能体名称。");
            return Task.CompletedTask;
        }
        var name = NewAgentName.Trim();
        var description = string.IsNullOrWhiteSpace(NewAgentDescription) ? null : NewAgentDescription.Trim();
        var backendKind = NewAgentBackendKind;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var created = await mesh.CreateAgentAsync(new AgentProfileRegistration(name, description, backendKind), ct);
            await _host.RefreshAgentsAndRoomsAsync(mesh, generation, ct, () =>
            {
                NewAgentName = "";
                NewAgentDescription = "";
                SelectedAgent = Items.FirstOrDefault(agent => agent.AgentId == created.AgentId) ?? created;
                _host.SetStatus($"已创建智能体 {created.Name} ({created.AgentId.Value})。");
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task WakeAgentAsync(AgentProfile? target, CancellationToken cancellationToken)
    {
        var agent = ResolveTargetAgent(target, "请先选择一个智能体。");
        if (agent is null)
            return Task.CompletedTask;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var woken = await mesh.WakeAgentAsync(agent.AgentId.Value, ct);
            await _host.RefreshAgentsAndRoomsAsync(mesh, generation, ct, () =>
            {
                SelectedAgent = Items.FirstOrDefault(item => item.AgentId == woken.AgentId) ?? woken;
                _host.SetStatus($"已唤醒 {woken.Name} ({woken.State})。");
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task SuspendAgentAsync(AgentProfile? target, CancellationToken cancellationToken)
    {
        var agent = ResolveTargetAgent(target, "请先选择一个智能体。");
        if (agent is null)
            return Task.CompletedTask;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            await mesh.SuspendAgentAsync(agent.AgentId.Value, ct);
            await _host.RefreshAgentsAndRoomsAsync(mesh, generation, ct, () =>
                _host.SetStatus($"已休眠 {agent.Name}。"));
        }, cancellationToken);
    }

    [RelayCommand]
    private Task SendToAgentAsync(CancellationToken cancellationToken)
    {
        var agent = SelectedAgent;
        if (agent is null)
        {
            _host.SetStatus("请先选择一个目标智能体。");
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(AgentMessageText))
        {
            _host.SetStatus("请输入要发送的消息内容。");
            return Task.CompletedTask;
        }
        var text = AgentMessageText.Trim();
        var intent = AgentMessageIntent;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var result = await mesh.SendToAgentAsync(
                new RemoteMeshSendRequest(agent.AgentId.Value, text, intent, agent.ActiveSessionId?.Value), ct);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                AgentMessageText = "";
                LastDeliverySummary = $"{result.Status} ({result.EnvelopeId})";
                _host.SetStatus($"消息投递结果：{result.Status}。");
            });
        }, cancellationToken);
    }

    private AgentProfile? ResolveTargetAgent(AgentProfile? target, string missingMessage)
    {
        var agent = target ?? SelectedAgent;
        if (agent is null)
        {
            _host.SetStatus(missingMessage);
            return null;
        }
        if (!Items.Any(item => item.AgentId == agent.AgentId))
        {
            _host.SetStatus("所选智能体已不在当前列表中。");
            return null;
        }
        return agent;
    }
}
