using System.Text.Json;
using Dsh.Core;
using Dsh.Federation.Core;

namespace Dsh.Federation;

public sealed record ResolvedIdentity(
    string Did,
    DidDocument Document,
    string? Handle = null,
    string? PdsEndpoint = null,
    string? ActivityPubActorUri = null,
    WellKnownAgentDocument? AgentCard = null);

/** Resolves did:web, did:plc, ATProto handles, .well-known/agent.json, and WebFinger documents, registering verified multi-protocol bindings in ProgressiveTrustEngine. */
public sealed class DidWebResolver(
    FederationOptions options,
    HttpClient httpClient,
    ProgressiveTrustEngine? trustEngine = null,
    Func<string, CancellationToken, Task<string?>>? dnsTxtHandleLookup = null,
    Func<string, Uri>? urlRewriter = null)
{
    public async Task<ResolvedIdentity> ResolveDidAsync(string did, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(did);
        var trimmed = did.Trim();
        Uri targetUri;
        ProtocolKind protocol;
        if (trimmed.StartsWith("did:web:", StringComparison.Ordinal))
        {
            targetUri = BuildDidWebUri(trimmed);
            protocol = ProtocolKind.DidWeb;
        }
        else if (trimmed.StartsWith("did:plc:", StringComparison.Ordinal))
        {
            FederatedEndpointPolicy.ValidateDidPlc(trimmed);
            var plcBase = options.PlcDirectoryEndpoint.TrimEnd('/');
            targetUri = new Uri($"{plcBase}/{Uri.EscapeDataString(trimmed)}");
            protocol = ProtocolKind.DidPlc;
        }
        else
        {
            throw new NotSupportedException($"Unsupported DID method in '{did}'.");
        }

        var effectiveUri = ValidateEndpointUri(targetUri);
        using var response = await httpClient.GetAsync(effectiveUri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var doc = JsonSerializer.Deserialize(json, FederationPluginJsonContext.Default.DidDocument)
            ?? throw new InvalidDataException($"Empty DID document returned from '{effectiveUri}'.");

        if (!string.Equals(doc.Id, trimmed, StringComparison.Ordinal))
            throw new InvalidDataException($"DID document id '{doc.Id}' does not match requested DID '{trimmed}'.");

        var pds = doc.Service?.FirstOrDefault(s => string.Equals(s.Id, "#atproto_pds", StringComparison.Ordinal) || string.Equals(s.Type, "AtprotoPersonalDataServer", StringComparison.Ordinal))?.ServiceEndpoint;
        var apActor = doc.Service?.FirstOrDefault(s => string.Equals(s.Type, "ActivityPubActor", StringComparison.Ordinal))?.ServiceEndpoint;
        var handle = doc.AlsoKnownAs?.FirstOrDefault(aka => aka.StartsWith("at://", StringComparison.OrdinalIgnoreCase))?["at://".Length..];

        WellKnownAgentDocument? wellKnownAgent = null;
        if (protocol == ProtocolKind.DidWeb)
            wellKnownAgent = await TryFetchWellKnownAgentAsync(targetUri, cancellationToken).ConfigureAwait(false);

        if (trustEngine is not null && wellKnownAgent?.AgentId is { } agentIdRaw && !string.IsNullOrWhiteSpace(agentIdRaw))
        {
            var agentId = AgentId.Create(agentIdRaw);
            trustEngine.BindPrincipal(protocol, doc.Id, agentId, wellKnownAgent.CardId);
            if (!string.IsNullOrWhiteSpace(apActor))
                trustEngine.BindPrincipal(ProtocolKind.ActivityPub, apActor, agentId, wellKnownAgent.CardId);
        }

        return new ResolvedIdentity(doc.Id, doc, handle, pds, apActor, wellKnownAgent);
    }

    public async Task<string> ResolveHandleToDidAsync(string handle, CancellationToken cancellationToken = default)
    {
        var normalized = FederatedEndpointPolicy.NormalizeAndValidateHandle(handle);
        if (dnsTxtHandleLookup is not null)
        {
            var dnsDid = await dnsTxtHandleLookup(normalized, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(dnsDid) && dnsDid.StartsWith("did:", StringComparison.Ordinal))
                return dnsDid.Trim();
        }

        var wellKnownUri = ValidateEndpointUri(new Uri($"https://{normalized}/.well-known/atproto-did"));
        using var response = await httpClient.GetAsync(wellKnownUri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
        if (!body.StartsWith("did:", StringComparison.Ordinal))
            throw new InvalidDataException($"Invalid ATProto DID resolution response for handle '{normalized}'.");
        return body;
    }

    public async Task<string?> ResolveWebFingerActorAsync(string accountResource, string? baseOrigin = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountResource);
        var normalizedResource = accountResource.StartsWith("acct:", StringComparison.OrdinalIgnoreCase)
            ? accountResource
            : $"acct:{accountResource.TrimStart('@')}";

        string origin;
        if (!string.IsNullOrWhiteSpace(baseOrigin))
        {
            origin = baseOrigin.TrimEnd('/');
        }
        else
        {
            var atIndex = normalizedResource.IndexOf('@');
            if (atIndex <= 5 || atIndex >= normalizedResource.Length - 1)
                throw new ArgumentException($"Invalid WebFinger account '{accountResource}'.", nameof(accountResource));
            var domain = FederatedEndpointPolicy.NormalizeAndValidateHandle(normalizedResource[(atIndex + 1)..]);
            origin = $"https://{domain}";
        }

        var uri = ValidateEndpointUri(new Uri($"{origin}/.well-known/webfinger?resource={Uri.EscapeDataString(normalizedResource)}"));
        using var response = await httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var wf = JsonSerializer.Deserialize(json, FederationPluginJsonContext.Default.WebFingerResponse);
        return wf?.Links?.FirstOrDefault(link =>
            string.Equals(link.Rel, "self", StringComparison.OrdinalIgnoreCase)
            && (link.Type is null || link.Type.Contains("activity+json", StringComparison.OrdinalIgnoreCase) || link.Type.Contains("ld+json", StringComparison.OrdinalIgnoreCase)))?.Href;
    }

    public async Task<WellKnownAgentDocument?> TryFetchWellKnownAgentAsync(Uri baseUri, CancellationToken cancellationToken = default)
    {
        var agentUri = ValidateEndpointUri(new Uri(baseUri, "/.well-known/agent.json"));
        try
        {
            using var response = await httpClient.GetAsync(agentUri, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json, FederationPluginJsonContext.Default.WellKnownAgentDocument);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }

    public static Uri BuildDidWebUri(string didWeb)
        => FederatedEndpointPolicy.BuildDidWebUri(didWeb);

    internal Uri ValidateEndpointUri(Uri uri)
        => FederatedEndpointPolicy.ValidateAndRewriteUri(uri, options, urlRewriter);

    internal Uri ValidateEndpointUrl(string url)
        => FederatedEndpointPolicy.ValidateUrl(url, options, urlRewriter);
}
