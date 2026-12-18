using Dsh.Llm;

namespace Dsh.Account;

/** PKCE S256 and constant-time state utilities backed by Dsh.Llm shared OAuth helpers. */
public static class AccountPkce
{
    public static string NewVerifier() => OAuthPkce.NewVerifier();

    public static string NewState() => OAuthPkce.NewState();

    public static string Challenge(string verifier) => OAuthPkce.Challenge(verifier);

    public static bool FixedTimeEquals(string expected, string actual) => OAuthPkce.FixedTimeEquals(expected, actual);
}
