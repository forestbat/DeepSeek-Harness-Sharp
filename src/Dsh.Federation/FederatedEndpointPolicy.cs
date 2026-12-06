using System.Net;
using System.Net.Sockets;

namespace Dsh.Federation;

/** Validates DID syntax, handle syntax, and outbound HTTP endpoint SSRF / PrivateEndpointsOnly policies. */
internal static class FederatedEndpointPolicy
{
    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("fc00::/7"),
    ];

    private static readonly IPNetwork[] BlockedPublicNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    private static readonly IPNetwork LinkLocalV4 = IPNetwork.Parse("169.254.0.0/16");
    private static readonly IPNetwork LinkLocalV6 = IPNetwork.Parse("fe80::/10");
    private static readonly IPNetwork UnspecifiedV4 = IPNetwork.Parse("0.0.0.0/8");

    public static Uri ValidateAndRewriteUri(Uri uri, FederationOptions options, Func<string, Uri>? urlRewriter = null)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(options);

        var resolved = urlRewriter is not null ? urlRewriter(uri.AbsoluteUri) : uri;
        ValidateUri(resolved, options);
        return resolved;
    }

    public static Uri ValidateUrl(string url, FederationOptions options, Func<string, Uri>? urlRewriter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
            throw new InvalidOperationException($"Invalid federated URL '{url}'.");
        return ValidateAndRewriteUri(parsed, options, urlRewriter);
    }

    public static void ValidateUri(Uri uri, FederationOptions options)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException($"Endpoint '{uri}' rejected because embedded credentials are not allowed.");

        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (!isHttp && !isHttps)
            throw new InvalidOperationException($"Endpoint '{uri}' rejected because scheme '{uri.Scheme}' is not HTTP(S).");

        if (options.PrivateEndpointsOnly)
        {
            if (!IsPermittedPrivateEndpoint(uri))
                throw new InvalidOperationException($"Endpoint '{uri}' rejected because PrivateEndpointsOnly is enabled.");
            return;
        }

        if (!isHttps)
            throw new InvalidOperationException($"Public endpoint '{uri}' rejected because HTTPS is required when PrivateEndpointsOnly is disabled.");

        if (IsBlockedPublicHostOrIp(uri))
            throw new InvalidOperationException($"Public endpoint '{uri}' rejected by SSRF policy.");
    }

    public static void ValidateDidPlc(string did)
    {
        const string prefix = "did:plc:";
        if (!did.StartsWith(prefix, StringComparison.Ordinal))
            throw new ArgumentException($"Invalid did:plc identifier '{did}'.", nameof(did));
        var suffix = did.AsSpan(prefix.Length);
        if (suffix.Length != 24)
            throw new ArgumentException($"did:plc identifier '{did}' must have a 24-character base32 suffix.", nameof(did));
        foreach (var ch in suffix)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= '2' and <= '7')))
                throw new ArgumentException($"did:plc identifier '{did}' contains invalid base32 character '{ch}'.", nameof(did));
        }
    }

    public static Uri BuildDidWebUri(string didWeb)
    {
        const string prefix = "did:web:";
        if (!didWeb.StartsWith(prefix, StringComparison.Ordinal))
            throw new ArgumentException("did:web identifier must begin with lowercase 'did:web:'.", nameof(didWeb));

        var rawParts = didWeb[prefix.Length..].Split(':', StringSplitOptions.None);
        if (rawParts.Length == 0 || rawParts.Any(string.IsNullOrEmpty))
            throw new ArgumentException("Malformed did:web identifier.", nameof(didWeb));

        var host = Uri.UnescapeDataString(rawParts[0]);
        if (string.IsNullOrWhiteSpace(host) || ContainsForbiddenUriChars(host, allowColon: true))
            throw new ArgumentException("Malformed host in did:web identifier.", nameof(didWeb));

        var pathSegments = new List<string>(rawParts.Length - 1);
        for (var i = 1; i < rawParts.Length; i++)
        {
            var segment = Uri.UnescapeDataString(rawParts[i]);
            if (string.IsNullOrWhiteSpace(segment)
                || segment is "." or ".."
                || ContainsForbiddenUriChars(segment, allowColon: false))
            {
                throw new ArgumentException("Invalid path segment in did:web identifier.", nameof(didWeb));
            }
            pathSegments.Add(Uri.EscapeDataString(segment));
        }

        var path = pathSegments.Count == 0
            ? "/.well-known/did.json"
            : $"/{string.Join('/', pathSegments)}/did.json";
        if (!Uri.TryCreate($"https://{host}{path}", UriKind.Absolute, out var result) || !string.IsNullOrEmpty(result.UserInfo))
            throw new ArgumentException("Malformed did:web URI.", nameof(didWeb));
        return result;
    }

    public static string NormalizeAndValidateHandle(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var normalized = handle.Trim().TrimStart('@').ToLowerInvariant();
        if (ContainsForbiddenUriChars(normalized, allowColon: true)
            || normalized.Contains(':')
            || !normalized.Contains('.')
            || Uri.CheckHostName(normalized) != UriHostNameType.Dns)
        {
            throw new ArgumentException($"Invalid federated handle '{handle}'.", nameof(handle));
        }
        return normalized;
    }

    private static bool ContainsForbiddenUriChars(string value, bool allowColon)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                return true;
            if (ch is '/' or '\\' or '?' or '#' or '@')
                return true;
            if (!allowColon && ch == ':')
                return true;
        }
        return false;
    }

    private static bool IsPermittedPrivateEndpoint(Uri uri)
    {
        if (IPAddress.TryParse(uri.Host, out var ip))
            return IsPrivateOrLoopbackIp(ip);
        if (uri.IsLoopback)
            return true;
        return IsLocalHostname(uri.Host);
    }

    private static bool IsBlockedPublicHostOrIp(Uri uri)
    {
        if (IPAddress.TryParse(uri.Host, out var ip))
            return IsNonPublicIp(ip);
        if (uri.IsLoopback || IsLocalHostname(uri.Host) || !uri.Host.Contains('.'))
            return true;
        return false;
    }

    private static bool IsLocalHostname(string host)
        => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrivateOrLoopbackIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (LinkLocalV4.Contains(ip) || LinkLocalV6.Contains(ip) || UnspecifiedV4.Contains(ip) || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any))
            return false;
        if (IPAddress.IsLoopback(ip))
            return true;
        return PrivateNetworks.Any(net => net.Contains(ip));
    }

    private static bool IsNonPublicIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.AddressFamily == AddressFamily.Unspecified)
            return true;
        return BlockedPublicNetworks.Any(net => net.Contains(ip));
    }
}
