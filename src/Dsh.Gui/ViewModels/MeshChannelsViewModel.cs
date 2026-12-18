using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Core;

namespace Dsh.Gui.ViewModels;

/** Manages external channel bindings and automation trigger rules with host-advertised adapter kinds. */
public sealed partial class MeshChannelsViewModel : ObservableObject
{
    private const string InlineSecretPrefix = "inline:";

    private readonly AgentMeshViewModel _host;
    private bool _hasServerSecretRefs;

    internal MeshChannelsViewModel(AgentMeshViewModel host)
    {
        _host = host;
    }

    public ObservableCollection<ChannelBinding> Items { get; } = [];
    public ObservableCollection<AutomationTriggerRule> Triggers { get; } = [];
    public ObservableCollection<string> AdapterKinds { get; } = [];
    public ObservableCollection<string> SecretRefs { get; } = [];

    public bool HasConfiguredSecrets => SecretRefs.Count > 0;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _adapterKind = "";
    [ObservableProperty] private string _channelKey = "";
    [ObservableProperty] private string _secretRef = "";
    [ObservableProperty] private string _targetAgentId = "";
    [ObservableProperty] private string _outboundUrl = "";

    internal void Sync(
        IReadOnlyList<ChannelBinding>? channels,
        IReadOnlyList<AutomationTriggerRule>? triggers,
        IReadOnlyList<string>? secretRefs,
        IReadOnlyList<string>? adapterKinds)
    {
        if (channels is not null)
            AgentMeshViewModel.SyncCollection(Items, channels);
        if (triggers is not null)
            AgentMeshViewModel.SyncCollection(Triggers, triggers);
        SyncSecretRefs(secretRefs);
        SyncAdapterKinds(adapterKinds);
    }

    internal void Reset()
    {
        Items.Clear();
        Triggers.Clear();
        AdapterKinds.Clear();
        _hasServerSecretRefs = false;
        if (SecretRefs.Count > 0)
        {
            SecretRefs.Clear();
            OnPropertyChanged(nameof(HasConfiguredSecrets));
        }
        SecretRef = "";
        AdapterKind = "";
    }

    private void SyncSecretRefs(IReadOnlyList<string>? secretRefs)
    {
        if (secretRefs is null)
        {
            _hasServerSecretRefs = false;
            if (SecretRefs.Count > 0)
            {
                SecretRefs.Clear();
                OnPropertyChanged(nameof(HasConfiguredSecrets));
            }
            return;
        }
        _hasServerSecretRefs = true;
        var previous = SecretRef;
        AgentMeshViewModel.SyncCollection(SecretRefs, secretRefs);
        OnPropertyChanged(nameof(HasConfiguredSecrets));
        if (!string.IsNullOrWhiteSpace(previous) && SecretRefs.Contains(previous, StringComparer.Ordinal))
            SecretRef = previous;
    }

    private void SyncAdapterKinds(IReadOnlyList<string>? adapterKinds)
    {
        if (adapterKinds is null)
            return;
        var previous = AdapterKind;
        AgentMeshViewModel.SyncCollection(AdapterKinds, adapterKinds);
        if (!string.IsNullOrWhiteSpace(previous) && AdapterKinds.Contains(previous, StringComparer.Ordinal))
            AdapterKind = previous;
        else if (AdapterKinds.Count > 0)
            AdapterKind = AdapterKinds[0];
        else
            AdapterKind = "";
    }

    [RelayCommand]
    private Task BindChannelAsync(CancellationToken cancellationToken)
    {
        if (ValidateBindInputs() is not { } binding)
            return Task.CompletedTask;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var saved = await mesh.BindChannelAsync(binding, ct);
            var channels = await mesh.ListChannelsAsync(ct);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                ChannelKey = "";
                AgentMeshViewModel.SyncCollection(Items, channels);
                _host.SetStatus($"已绑定外部通道 {saved.AdapterKind}:{saved.ChannelKey} -> {saved.TargetAgentId.Value}。");
            });
        }, cancellationToken);
    }

    private ChannelBinding? ValidateBindInputs()
    {
        if (string.IsNullOrWhiteSpace(AdapterKind) || string.IsNullOrWhiteSpace(ChannelKey) || string.IsNullOrWhiteSpace(TargetAgentId))
        {
            _host.SetStatus("请填写通道类型、通道键和目标智能体 ID。");
            return null;
        }
        var rawSecret = SecretRef?.Trim() ?? "";
        if (rawSecret.StartsWith(InlineSecretPrefix, StringComparison.OrdinalIgnoreCase))
        {
            _host.SetStatus("安全策略禁止在界面中使用 inline: 明文密钥，请填写服务端已配置的 SecretRef。");
            return null;
        }
        string? secretRef = string.IsNullOrWhiteSpace(rawSecret) ? null : rawSecret;
        var outboundUrl = string.IsNullOrWhiteSpace(OutboundUrl) ? null : OutboundUrl.Trim();
        if (!ValidateSecretRefPolicy(secretRef, outboundUrl))
            return null;
        return new ChannelBinding(
            $"bind-{Guid.NewGuid():N}",
            AdapterKind.Trim(),
            ChannelKey.Trim(),
            AgentId.Create(TargetAgentId.Trim()),
            SecretRef: secretRef,
            OutboundUrl: outboundUrl,
            CreatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private bool ValidateSecretRefPolicy(string? secretRef, string? outboundUrl)
    {
        if (secretRef is null && outboundUrl is null)
        {
            _host.SetStatus($"入站通道 {AdapterKind.Trim()} 必须填写已配置的签名密钥引用 (SecretRef)。");
            return false;
        }
        if (outboundUrl is not null && (!Uri.TryCreate(outboundUrl, UriKind.Absolute, out var outboundUri) || outboundUri.Scheme is not ("http" or "https")))
        {
            _host.SetStatus("回传 Webhook URL 必须是有效的 http:// 或 https:// 地址。");
            return false;
        }
        if (secretRef is not null && (!_hasServerSecretRefs || !SecretRefs.Contains(secretRef, StringComparer.Ordinal)))
        {
            _host.SetStatus($"服务端未配置签名密钥引用 {secretRef}，请选择已配置的 SecretRef。");
            return false;
        }
        return true;
    }
}
