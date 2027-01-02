using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Core;
using Dsh.Gui.Services;

namespace Dsh.Gui.ViewModels;

/** Interactive view state for one multi-account slot stored under an OAuth subscription provider. */
public sealed partial class OAuthAccountItemViewModel : ObservableObject
{
    private readonly Func<string, Task> _activate;
    private readonly Func<string, Task> _remove;

    public OAuthAccountItemViewModel(
        OAuthAccountSummary summary,
        Func<string, Task> activate,
        Func<string, Task> remove)
    {
        AccountKey = summary.AccountKey;
        _activate = activate;
        _remove = remove;
        Update(summary);
    }

    public string AccountKey { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    private string? _label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    private string? _email;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCooldown))]
    [NotifyPropertyChangedFor(nameof(CooldownText))]
    private long? _cooldownUntilUnixMs;

    [ObservableProperty]
    private bool _isActive;

    public string DisplayLabel => Label is { Length: > 0 } label
        ? label
        : Email is { Length: > 0 } email ? email : AccountKey;

    // 冷却到期没有时钟驱动刷新, 要等下一次快照 Apply 才更新显示。
    public bool HasCooldown => CooldownUntilUnixMs is { } until
        && until > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public string CooldownText => CooldownUntilUnixMs is { } until
        ? $"冷却至 {DateTimeOffset.FromUnixTimeMilliseconds(until).ToLocalTime():HH:mm:ss}"
        : "";

    public void Update(OAuthAccountSummary summary)
    {
        Label = summary.Label;
        Email = summary.Email;
        CooldownUntilUnixMs = summary.CooldownUntilUnixMs;
        IsActive = summary.IsActive;
    }

    [RelayCommand]
    private Task ActivateAsync() => _activate(AccountKey);

    [RelayCommand]
    private Task RemoveAsync() => _remove(AccountKey);
}

/** UI state machine driving sign-in, prompts, and account rotation for one IAuthFlowService provider. */
public sealed partial class OAuthProviderPanelViewModel : ObservableObject
{
    private readonly IAuthFlowService _authFlows;

    public OAuthProviderPanelViewModel(IAuthFlowService authFlows, OAuthProviderDescriptor descriptor, OAuthFlowSnapshot snapshot)
    {
        _authFlows = authFlows;
        ProviderId = descriptor.ProviderId;
        DisplayName = descriptor.DisplayName;
        Kind = descriptor.Kind;
        SupportsMultiAccount = descriptor.SupportsMultiAccount;
        BuiltInClientCredentials = descriptor.BuiltInClientCredentials;
        RiskNotice = descriptor.RiskNotice ?? "";
        DefaultBaseUrl = descriptor.DefaultBaseUrl ?? "";
        Apply(snapshot);
    }

    public string ProviderId { get; }

    public string DisplayName { get; }

    public OAuthFlowKind Kind { get; }

    public bool SupportsMultiAccount { get; }

    public bool BuiltInClientCredentials { get; }

    public bool RequiresCustomClientCredentials => !BuiltInClientCredentials;

    public string RiskNotice { get; }

    public bool HasRiskNotice => RiskNotice.Length > 0;

    public string DefaultBaseUrl { get; }

    public string KindLabel => Kind switch
    {
        OAuthFlowKind.BrowserPkce => "浏览器 OAuth",
        OAuthFlowKind.DeviceCode => "设备码验证",
        OAuthFlowKind.ManualCode => "授权码粘贴",
        OAuthFlowKind.ApiKey => "API Key / OAuth",
        _ => "预设",
    };

    public ObservableCollection<OAuthAccountItemViewModel> Accounts { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(IsWaitingDeviceCode))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(StatusSummary))]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private OAuthFlowPhase _phase;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAuthorizeUrl))]
    private string _authorizeUrl = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRedirectUri))]
    private string _redirectUri = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaitingDeviceCode))]
    [NotifyPropertyChangedFor(nameof(StatusSummary))]
    private string _userCode = "";

    [ObservableProperty]
    private string _verificationUri = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsPromptInput))]
    private string _promptMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPromptPlain))]
    private bool _promptIsSecret;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    private string _progressMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(StatusSummary))]
    private string _errorText = "";

    [ObservableProperty]
    private string _clientIdInput = "";

    [ObservableProperty]
    private string _clientSecretInput = "";

    [ObservableProperty]
    private string _projectIdInput = "";

    [ObservableProperty]
    private string _labelInput = "";

    [ObservableProperty]
    private string _promptInput = "";

    public bool IsBusy => Phase is OAuthFlowPhase.Initializing
        or OAuthFlowPhase.WaitingBrowser
        or OAuthFlowPhase.WaitingDeviceCode
        or OAuthFlowPhase.WaitingManualInput
        or OAuthFlowPhase.Exchanging;

    public bool CanSignIn => !IsBusy;

    public bool CanCancel => IsBusy;

    public bool IsWaitingDeviceCode => Phase == OAuthFlowPhase.WaitingDeviceCode && UserCode.Length > 0;

    public bool HasAuthorizeUrl => AuthorizeUrl.Length > 0;

    public bool HasRedirectUri => RedirectUri.Length > 0;

    public bool NeedsPromptInput => PromptMessage.Length > 0;

    public bool IsPromptPlain => !PromptIsSecret;

    public bool HasProgress => ProgressMessage.Length > 0;

    public bool HasError => Phase == OAuthFlowPhase.Failed && ErrorText.Length > 0;

    public bool HasAccounts => Accounts.Count > 0;

    public string StatusSummary => Phase switch
    {
        OAuthFlowPhase.Initializing => "正在初始化认证流程…",
        OAuthFlowPhase.WaitingBrowser => "请在浏览器完成授权登录",
        OAuthFlowPhase.WaitingDeviceCode => $"等待设备码授权: {UserCode}",
        OAuthFlowPhase.WaitingManualInput => "等待输入授权信息",
        OAuthFlowPhase.Exchanging => "正在换取并保存凭据…",
        OAuthFlowPhase.Cancelled => "已取消登录",
        OAuthFlowPhase.Failed => ErrorText.Length > 0 ? $"失败: {ErrorText}" : "登录失败",
        _ => Accounts.Count > 0
            ? $"已登录 {Accounts.Count} 个账号 · 当前: {ActiveAccountDisplay}"
            : "未登录",
    };

    private string ActiveAccountDisplay => Accounts.FirstOrDefault(account => account.IsActive)?.DisplayLabel
        ?? Accounts.FirstOrDefault()?.DisplayLabel
        ?? "";

    /** Projects the latest immutable snapshot onto UI properties without discarding user draft fields. */
    public void Apply(OAuthFlowSnapshot snapshot)
    {
        SyncAccounts(snapshot.Accounts);
        AuthorizeUrl = snapshot.AuthorizeUrl ?? "";
        RedirectUri = snapshot.RedirectUri ?? "";
        UserCode = snapshot.UserCode ?? "";
        VerificationUri = snapshot.VerificationUriComplete ?? snapshot.VerificationUri ?? "";
        PromptMessage = snapshot.PromptMessage ?? "";
        PromptIsSecret = snapshot.PromptIsSecret;
        ProgressMessage = snapshot.ProgressMessage ?? "";
        ErrorText = snapshot.FailureDetail ?? "";
        Phase = snapshot.Phase;
        if (snapshot.Phase == OAuthFlowPhase.SignedIn && RequiresCustomClientCredentials)
            ClientSecretInput = "";
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(StatusSummary));
    }

    private void SyncAccounts(IReadOnlyList<OAuthAccountSummary> incoming)
    {
        // 账号集合没变时只 Update 现有项, 不要 Clear/Add: ItemsControl 会重建全部行,
        // 选中/焦点/悬停状态丢失(与 SettingsViewModel.ReloadModels 同一约定)。
        var sameKeys = Accounts.Count == incoming.Count
            && Accounts.Zip(incoming).All(pair => string.Equals(pair.First.AccountKey, pair.Second.AccountKey, StringComparison.Ordinal));
        if (sameKeys)
        {
            for (var i = 0; i < incoming.Count; i++)
                Accounts[i].Update(incoming[i]);
            return;
        }
        var byKey = Accounts.ToDictionary(item => item.AccountKey, StringComparer.Ordinal);
        Accounts.Clear();
        foreach (var summary in incoming)
        {
            if (byKey.TryGetValue(summary.AccountKey, out var existing))
            {
                existing.Update(summary);
                Accounts.Add(existing);
                continue;
            }
            Accounts.Add(new OAuthAccountItemViewModel(summary, ActivateAccountAsync, RemoveAccountAsync));
        }
    }

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private void SignIn()
    {
        if (IsBusy)
            return;
        var request = new OAuthFlowLoginRequest(
            Label: TrimOrNull(LabelInput),
            ClientId: TrimOrNull(ClientIdInput),
            ClientSecret: TrimOrNull(ClientSecretInput),
            ProjectId: TrimOrNull(ProjectIdInput));
        _ = RunSignInAsync(request);
    }

    private async Task RunSignInAsync(OAuthFlowLoginRequest request)
    {
        try
        {
            await _authFlows.LoginAsync(ProviderId, request).ConfigureAwait(false);
        }
        catch (Exception) when (Phase is OAuthFlowPhase.Cancelled or OAuthFlowPhase.Failed)
        {
        }
        catch (Exception error)
        {
            UiThreadDispatch.Post(() =>
            {
                ErrorText = error.Message;
                Phase = OAuthFlowPhase.Failed;
            });
        }
    }

    [RelayCommand]
    private async Task SubmitInputAsync()
    {
        var value = PromptInput;
        PromptInput = "";
        await _authFlows.SubmitInputAsync(ProviderId, value);
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private Task CancelAsync() => _authFlows.CancelAsync(ProviderId);

    [RelayCommand]
    private Task LogoutAllAsync() => _authFlows.LogoutAsync(ProviderId);

    private Task ActivateAccountAsync(string accountKey)
        => _authFlows.SetActiveAccountAsync(ProviderId, accountKey);

    private Task RemoveAccountAsync(string accountKey)
        => _authFlows.LogoutAsync(ProviderId, accountKey);


    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
