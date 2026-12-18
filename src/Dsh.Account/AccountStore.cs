using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Account;

/** Persisted DeepSeek account grant record (version=1). */
public sealed record AccountGrant(int Version, string Token, string Issuer);

/** Persisted device identifier independent of login state. */
public sealed record AccountDevice(string Id);

/**
 * Local storage under HarnessHome web-login/ using DPAPI on Windows and 0600 permissions on Unix.
 * Reads fail closed without falling back to plaintext or recreating grants silently.
 */
public sealed class AccountStore
{
    private const string GrantFileName = "deepseek-account.json";

    private const string DeviceFileName = "deepseek-account-device.json";

    private readonly string _grantPath;
    private readonly string _devicePath;
    private readonly ISecretProtector _protector;

    public AccountStore(HarnessHome home, ISecretProtector? protector = null)
    {
        var directory = Path.Combine(home.Root, "web-login");
        _grantPath = Path.Combine(directory, GrantFileName);
        _devicePath = Path.Combine(directory, DeviceFileName);
        _protector = protector ?? SecretProtector.Create();
    }

    public string GrantPath => _grantPath;

    public string DevicePath => _devicePath;

    public AccountGrant? ReadGrant(string expectedIssuer)
    {
        var payload = OAuthProtectedFile.ReadBytes(_grantPath, _protector);
        if (payload is null)
            return null;
        AccountGrant? grant;
        try
        {
            grant = JsonSerializer.Deserialize(payload, DshAccountJsonContext.Default.AccountGrant);
        }
        catch (JsonException)
        {
            return null;
        }
        if (grant is null || grant.Version != 1 || string.IsNullOrEmpty(grant.Token))
            return null;
        if (!string.Equals(grant.Issuer, expectedIssuer, StringComparison.Ordinal))
        {
            DeleteGrant();
            return null;
        }
        return grant;
    }

    public void WriteGrant(AccountGrant grant)
        => WriteProtected(_grantPath, grant, DshAccountJsonContext.Default.AccountGrant);

    public void DeleteGrant() => OAuthProtectedFile.TryDelete(_grantPath);

    public string GetOrCreateDeviceId()
    {
        var existing = ReadDevice();
        if (existing is not null)
            return existing.Id;
        var created = new AccountDevice(Guid.NewGuid().ToString());
        WriteProtected(_devicePath, created, DshAccountJsonContext.Default.AccountDevice);
        return created.Id;
    }

    private AccountDevice? ReadDevice()
    {
        var payload = OAuthProtectedFile.ReadBytes(_devicePath, _protector);
        if (payload is null)
            return null;
        try
        {
            var device = JsonSerializer.Deserialize(payload, DshAccountJsonContext.Default.AccountDevice);
            return string.IsNullOrEmpty(device?.Id) ? null : device;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteProtected<T>(string path, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        try
        {
            OAuthProtectedFile.WriteBytes(path, bytes, _protector);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AccountException(AccountFailure.Storage);
        }
    }
}
