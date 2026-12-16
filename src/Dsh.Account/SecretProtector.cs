using Dsh.Llm;

namespace Dsh.Account;

/** Account secret protector reusing Dsh.Llm protection primitives while preserving DeepSeek DPAPI entropy. */
public static class SecretProtector
{
    private const string LegacyEntropy = "Dsh.Account.v1";

    public static ISecretProtector Create() => OAuthSecretProtector.Create(LegacyEntropy);
}
