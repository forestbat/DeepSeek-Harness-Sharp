using System.Text;
using Dsh.Llm;

namespace Dsh.Core;

/** Interactive sign-in mechanism exposed by a registered OAuth provider. */
public enum OAuthFlowKind
{
    BrowserPkce,
    DeviceCode,
    ManualCode,
    ApiKey,
    Preset,
}

/** UI-facing lifecycle phase for a specific OAuth provider sign-in flow. */
public enum OAuthFlowPhase
{
    SignedOut,
    Initializing,
    WaitingBrowser,
    WaitingDeviceCode,
    WaitingManualInput,
    Exchanging,
    SignedIn,
    Cancelled,
    Failed,
}

/** Static metadata describing an OAuth or subscription provider that users can sign in to. */
public sealed record OAuthProviderDescriptor(
    string ProviderId,
    string DisplayName,
    OAuthFlowKind Kind,
    bool SupportsMultiAccount = true,
    string? RiskNotice = null,
    bool BuiltInClientCredentials = true,
    string? DefaultBaseUrl = null);

/** Safe summary of a stored OAuth subscription account without exposing raw tokens. */
public sealed record OAuthAccountSummary(
    string AccountKey,
    string? Label,
    string? Email,
    long ExpiresAtUnixMs,
    long? CooldownUntilUnixMs,
    bool IsActive);

/** Optional inputs passed when initiating an OAuth login flow. */
public sealed record OAuthFlowLoginRequest(
    string? AccountKey = null,
    string? Label = null,
    string? ClientId = null,
    string? ClientSecret = null,
    string? ProjectId = null,
    bool AllowManualFallback = true)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(
            $"AccountKey = {AccountKey}, Label = {Label}, ClientId = {ClientId}, "
            + $"ClientSecret = {(ClientSecret is null ? "null" : "***")}, ProjectId = {ProjectId}, AllowManualFallback = {AllowManualFallback}");
        return true;
    }
}

/** Immutable UI snapshot of one provider's current OAuth login state and stored accounts. */
public sealed record OAuthFlowSnapshot(
    string ProviderId,
    string DisplayName,
    OAuthFlowKind Kind,
    OAuthFlowPhase Phase,
    string? AuthorizeUrl,
    string? RedirectUri,
    string? UserCode,
    string? VerificationUri,
    string? VerificationUriComplete,
    DateTimeOffset? DeviceCodeExpiresAt,
    string? PromptMessage,
    bool PromptIsSecret,
    string? ProgressMessage,
    string? FailureCode,
    string? FailureDetail,
    string? ActiveAccountKey,
    IReadOnlyList<OAuthAccountSummary> Accounts,
    bool SupportsMultiAccount = true,
    string? RiskNotice = null);

/** Callback surface used by OAuth providers to surface URLs, device codes, and manual prompts. */
public interface IOAuthFlowUi
{
    void ShowAuthorizationUrl(string authorizeUrl, string? redirectUri = null);

    void ShowDeviceCode(
        string userCode,
        string verificationUri,
        DateTimeOffset? expiresAt = null,
        string? verificationUriComplete = null);

    void ReportProgress(string message);

    Task<string?> PromptAsync(
        string message,
        bool isSecret = false,
        string? placeholder = null,
        CancellationToken cancellationToken = default);
}

/** Provider-specific OAuth login and refresh implementation registered into IAuthFlowService. */
public interface IOAuthFlowProvider
{
    OAuthProviderDescriptor Descriptor { get; }

    Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken);

    Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken);

    Task LogoutAsync(OAuthAccountSlot slot, CancellationToken cancellationToken) => Task.CompletedTask;
}

/** Cross-UI service coordinating multi-provider OAuth logins, manual input submission, refresh, and account rotation. */
public interface IAuthFlowService
{
    public const string ServiceName = "authFlows";

    event Action<string>? Changed;

    IDisposable RegisterProvider(IOAuthFlowProvider provider);

    IReadOnlyList<OAuthProviderDescriptor> ListProviders();

    OAuthFlowSnapshot GetSnapshot(string providerId);

    IReadOnlyList<OAuthFlowSnapshot> GetAllSnapshots();

    Task<OAuthFlowSnapshot> LoginAsync(
        string providerId,
        OAuthFlowLoginRequest? request = null,
        Func<string, bool, string?, CancellationToken, Task<string?>>? promptHandler = null,
        CancellationToken cancellationToken = default);

    Task SubmitInputAsync(string providerId, string? value);

    Task CancelAsync(string providerId);

    Task SetActiveAccountAsync(string providerId, string accountKey, CancellationToken cancellationToken = default);

    Task LogoutAsync(string providerId, string? accountKey = null, CancellationToken cancellationToken = default);

    Task<OAuthAccountSlot?> ResolveValidCredentialAsync(
        string providerId,
        bool forceRefresh = false,
        string? failingAccessToken = null,
        string? accountKey = null,
        CancellationToken cancellationToken = default);

    Task<OAuthAccountSlot?> RotateRateLimitedAsync(
        string providerId,
        string accountKey,
        TimeSpan cooldownDuration,
        CancellationToken cancellationToken = default);
}
