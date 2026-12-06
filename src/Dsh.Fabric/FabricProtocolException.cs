namespace Dsh.Fabric;

public sealed class FabricProtocolException(string error, string? remediation = null)
    : IOException(remediation is null ? error : $"{error}: {remediation}")
{
    public string Error { get; } = error;
    public string? Remediation { get; } = remediation;
}
