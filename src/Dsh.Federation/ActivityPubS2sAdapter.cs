using System.Globalization;
using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Runtime;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Dsh.Federation;

public sealed record ActivityPubInboxOutcome(
    bool Accepted,
    string ActorUri,
    string ActivityType,
    string? TaskId = null,
    AgentDeliveryResult? DeliveryResult = null,
    string? RejectionReason = null);

/** ActivityPub server-to-server structured task dispatch adapter implementing Actor, WebFinger, Inbox/Outbox, and Ed25519 HTTP Signatures with ExternalAgent trust enforcement. */
public sealed class ActivityPubS2sAdapter
{
    private const double ReplayWindowMs = 300_000;
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private static readonly string[] RequiredSignedHeaders = ["(request-target)", "host", "date", "digest"];

    private readonly Context _ctx;
    private readonly FederationOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ProgressiveTrustEngine _trustEngine;
    private readonly TimeProvider _clock;
    private readonly HarnessHome? _home;
    private readonly byte[] _edPrivateKey;
    private readonly byte[] _edPublicKey;

    public ActivityPubS2sAdapter(
        Context ctx,
        FederationOptions options,
        HttpClient httpClient,
        ProgressiveTrustEngine trustEngine,
        TimeProvider? clock = null,
        byte[]? ed25519PrivateKey = null,
        HarnessHome? home = null)
    {
        _ctx = ctx;
        _options = options;
        _httpClient = httpClient;
        _trustEngine = trustEngine;
        _clock = clock ?? TimeProvider.System;
        _home = home;
        if (ed25519PrivateKey is { Length: 32 })
        {
            var priv = new Ed25519PrivateKeyParameters(ed25519PrivateKey);
            _edPrivateKey = ed25519PrivateKey;
            _edPublicKey = priv.GeneratePublicKey().GetEncoded();
        }
        else
        {
            var gen = new Ed25519KeyPairGenerator();
            gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
            var pair = gen.GenerateKeyPair();
            _edPrivateKey = ((Ed25519PrivateKeyParameters)pair.Private).GetEncoded();
            _edPublicKey = ((Ed25519PublicKeyParameters)pair.Public).GetEncoded();
        }
    }

    public string PublicKeyMultibase
    {
        get
        {
            var multicodec = new byte[2 + _edPublicKey.Length];
            multicodec[0] = 0xed;
            multicodec[1] = 0x01;
            _edPublicKey.CopyTo(multicodec, 2);
            return $"z{EncodeBase58(multicodec)}";
        }
    }

    public string ActorUri => _options.ActivityPubActorUri ?? "https://localhost/ap/actor";

    public ActivityPubActor BuildActorDocument(string? baseOrigin = null)
    {
        var origin = baseOrigin?.TrimEnd('/') ?? ExtractOrigin(ActorUri);
        var inbox = $"{origin}{_options.ActivityPubInboxPath}";
        var outbox = $"{origin}{_options.ActivityPubOutboxPath}";
        var actorId = _options.ActivityPubActorUri ?? $"{origin}/ap/actor";
        return new ActivityPubActor(
            ["https://www.w3.org/ns/activitystreams", "https://w3id.org/security/v1"],
            actorId,
            "Service",
            _options.Handle ?? "dsh-agent",
            inbox,
            outbox,
            new ActivityPubPublicKey($"{actorId}#main-key", actorId, PublicKeyMultibase),
            new ActivityPubEndpoints(inbox),
            "DSH Federated Task Agent");
    }

    public WebFingerResponse BuildWebFingerDocument(string accountResource, string? baseOrigin = null)
    {
        var subject = accountResource.StartsWith("acct:", StringComparison.OrdinalIgnoreCase)
            ? accountResource
            : $"acct:{accountResource}";
        var actor = BuildActorDocument(baseOrigin);
        return new WebFingerResponse(
            subject,
            [actor.Id],
            [new WebFingerLink("self", "application/activity+json", actor.Id)]);
    }

    public async Task<HttpResponseMessage> SendTaskAsync(
        Uri recipientInboxUri,
        string taskId,
        string taskName,
        string content,
        string? targetAgentId = null,
        string? correlationId = null,
        IReadOnlyDictionary<string, string>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipientInboxUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);

        FederatedEndpointPolicy.ValidateUri(recipientInboxUri, _options);
        OutboundPrivacyGuard.ValidateFields([taskId, taskName, content, targetAgentId, correlationId], _home);
        if (parameters is not null)
            OutboundPrivacyGuard.ValidateFields(parameters.SelectMany(pair => new[] { pair.Key, pair.Value }), _home);

        var now = _clock.GetUtcNow();
        var activity = new ActivityPubTaskActivity(
            ["https://www.w3.org/ns/activitystreams"],
            $"{ActorUri}/activities/{Guid.NewGuid():N}",
            "Offer",
            ActorUri,
            recipientInboxUri.AbsoluteUri,
            new ActivityPubTaskObject("Task", taskId, taskName, content, targetAgentId, correlationId, parameters),
            now.ToString("O", CultureInfo.InvariantCulture));

        var json = JsonSerializer.Serialize(activity, FederationPluginJsonContext.Default.ActivityPubTaskActivity);
        var bodyBytes = Encoding.UTF8.GetBytes(json);
        var digestHeader = $"SHA-256={Convert.ToBase64String(SHA256.HashData(bodyBytes))}";
        var dateHeader = now.ToString("R", CultureInfo.InvariantCulture);
        var hostHeader = recipientInboxUri.IsDefaultPort ? recipientInboxUri.Host : $"{recipientInboxUri.Host}:{recipientInboxUri.Port}";
        var requestTarget = $"post {recipientInboxUri.PathAndQuery}";

        var signingString = BuildHttpSigningString(requestTarget, hostHeader, dateHeader, digestHeader);
        var sigBytes = SignEd25519(Encoding.UTF8.GetBytes(signingString));
        var signatureHeader = $"keyId=\"{ActorUri}#main-key\",algorithm=\"hs2019\",headers=\"(request-target) host date digest\",signature=\"{Convert.ToBase64String(sigBytes)}\"";

        using var request = new HttpRequestMessage(HttpMethod.Post, recipientInboxUri);
        request.Content = new ByteArrayContent(bodyBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/activity+json");
        request.Headers.Host = hostHeader;
        request.Headers.TryAddWithoutValidation("Date", dateHeader);
        request.Headers.TryAddWithoutValidation("Digest", digestHeader);
        request.Headers.TryAddWithoutValidation("Signature", signatureHeader);

        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ActivityPubInboxOutcome> HandleInboxRequestAsync(
        string httpMethod,
        string pathAndQuery,
        IReadOnlyDictionary<string, string> headers,
        byte[] bodyBytes,
        CancellationToken cancellationToken = default)
    {
        var dateHeader = FindHeader(headers, "Date");
        if (dateHeader is null
            || !DateTimeOffset.TryParse(dateHeader, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var reqTime))
        {
            return new(false, string.Empty, "invalid", RejectionReason: "Missing or invalid HTTP Date header.");
        }
        var ageMs = Math.Abs((_clock.GetUtcNow() - reqTime).TotalMilliseconds);
        if (ageMs > ReplayWindowMs)
            return new(false, string.Empty, "expired", RejectionReason: "HTTP Date header outside 5-minute replay window.");

        var host = FindHeader(headers, "Host");
        if (string.IsNullOrWhiteSpace(host))
            return new(false, string.Empty, "invalid", RejectionReason: "Missing HTTP Host header.");

        var digestHeader = FindHeader(headers, "Digest");
        if (digestHeader is null
            || !VerifySha256Digest(digestHeader, bodyBytes))
        {
            return new(false, string.Empty, "invalid", RejectionReason: "Digest SHA-256 mismatch.");
        }

        var signatureHeader = FindHeader(headers, "Signature");
        if (signatureHeader is null)
            return new(false, string.Empty, "unauthorized", RejectionReason: "Missing HTTP Signature header.");

        var sigParams = ParseSignatureHeader(signatureHeader);
        if (!sigParams.TryGetValue("keyId", out var keyId)
            || !sigParams.TryGetValue("signature", out var signatureB64)
            || !sigParams.TryGetValue("headers", out var signedHeadersRaw))
        {
            return new(false, string.Empty, "unauthorized", RejectionReason: "Malformed HTTP Signature parameters.");
        }
        if (sigParams.TryGetValue("algorithm", out var alg)
            && !string.Equals(alg, "hs2019", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(alg, "ed25519", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, string.Empty, "unauthorized", RejectionReason: $"Unsupported HTTP Signature algorithm '{alg}'.");
        }

        var signedHeaderNames = signedHeadersRaw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!RequiredSignedHeaders.All(required => signedHeaderNames.Contains(required, StringComparer.OrdinalIgnoreCase)))
            return new(false, string.Empty, "unauthorized", RejectionReason: "HTTP Signature must cover (request-target), host, date, and digest.");

        ActivityPubTaskActivity? activity;
        try
        {
            activity = JsonSerializer.Deserialize(bodyBytes, FederationPluginJsonContext.Default.ActivityPubTaskActivity);
        }
        catch (JsonException error)
        {
            return new(false, string.Empty, "invalid", RejectionReason: $"Invalid ActivityPub JSON: {error.Message}");
        }

        if (activity is null
            || string.IsNullOrWhiteSpace(activity.Actor)
            || activity.Object is null
            || !string.Equals(activity.Object.Type, "Task", StringComparison.OrdinalIgnoreCase)
            || activity.Type is not ("Offer" or "Create" or "Accept" or "Reject"))
        {
            return new(false, activity?.Actor ?? string.Empty, activity?.Type ?? "unknown", RejectionReason: "Only structured ActivityPub Task activities are accepted.");
        }

        Uri validatedActorUri;
        try
        {
            validatedActorUri = FederatedEndpointPolicy.ValidateUrl(activity.Actor, _options);
        }
        catch (InvalidOperationException error)
        {
            return new(false, activity.Actor, activity.Type, activity.Object.Id, RejectionReason: error.Message);
        }

        var actorDoc = await FetchActorAsync(validatedActorUri, cancellationToken).ConfigureAwait(false);
        if (actorDoc is null
            || !string.Equals(actorDoc.Id, activity.Actor, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(actorDoc.PublicKey.Owner, actorDoc.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(actorDoc.PublicKey.Id, keyId, StringComparison.Ordinal))
        {
            return new(false, activity.Actor, activity.Type, activity.Object.Id, RejectionReason: "Actor public key mismatch.");
        }

        var requestTarget = $"{httpMethod.ToLowerInvariant()} {pathAndQuery}";
        var signingString = BuildHttpSigningStringFromHeaders(signedHeaderNames, requestTarget, host, dateHeader, digestHeader, headers);
        if (signingString is null)
            return new(false, activity.Actor, activity.Type, activity.Object.Id, RejectionReason: "Missing header referenced by HTTP Signature.");

        byte[] publicKeyBytes;
        byte[] signatureBytes;
        try
        {
            publicKeyBytes = DecodeMultibasePublicKey(actorDoc.PublicKey.PublicKeyMultibase);
            signatureBytes = Convert.FromBase64String(signatureB64);
        }
        catch (FormatException)
        {
            return new(false, activity.Actor, activity.Type, activity.Object.Id, RejectionReason: "Malformed HTTP Signature or actor public key.");
        }

        if (!VerifyEd25519(publicKeyBytes, Encoding.UTF8.GetBytes(signingString), signatureBytes))
            return new(false, activity.Actor, activity.Type, activity.Object.Id, RejectionReason: "HTTP Signature verification failed.");

        var check = _trustEngine.CheckInbound(activity.Actor, activity.Id, reqTime.ToUnixTimeMilliseconds());
        if (!check.Accepted)
            return new(false, activity.Actor, activity.Type, activity.Object.Id, RejectionReason: check.RejectionReason);

        var targetAgent = !string.IsNullOrWhiteSpace(activity.Object.TargetAgentId)
            ? AgentId.Create(activity.Object.TargetAgentId)
            : _trustEngine.ResolveAgentId(ProtocolKind.ActivityPub, activity.Actor)
                ?? (!string.IsNullOrWhiteSpace(_options.DefaultAgentId) ? AgentId.Create(_options.DefaultAgentId) : (AgentId?)null);

        AgentDeliveryResult? delivery = null;
        var bus = _ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is not null && targetAgent is { } agentId)
        {
            var envelope = AgentEnvelopeFactory.Create(
                agentId,
                new MessagePrincipal(PrincipalKind.ExternalChannel, activity.Actor, actorDoc.PreferredUsername, ChannelId: $"ap:{activity.Actor}"),
                MessageTrustLevel.ExternalAgent,
                AgentMessageIntent.Task,
                $"[{activity.Type} Task {activity.Object.Name}] {activity.Object.Content}",
                correlationId: activity.Object.CorrelationId,
                idempotencyKey: $"ap:{activity.Id}",
                createdAt: reqTime.ToUnixTimeMilliseconds(),
                envelopePrefix: "ap",
                downgradeControl: true);
            delivery = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }

        return new(true, activity.Actor, activity.Type, activity.Object.Id, delivery);
    }

    private async Task<ActivityPubActor?> FetchActorAsync(Uri actorUri, CancellationToken cancellationToken)
    {
        if (string.Equals(actorUri.AbsoluteUri, ActorUri, StringComparison.OrdinalIgnoreCase))
            return BuildActorDocument();
        using var request = new HttpRequestMessage(HttpMethod.Get, actorUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/activity+json"));
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, FederationPluginJsonContext.Default.ActivityPubActor);
    }

    private byte[] SignEd25519(byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, new Ed25519PrivateKeyParameters(_edPrivateKey));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static bool VerifyEd25519(byte[] publicKey, byte[] message, byte[] signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64)
            return false;
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(forSigning: false, new Ed25519PublicKeyParameters(publicKey));
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch (Exception error) when (error is ArgumentException or Org.BouncyCastle.Crypto.CryptoException)
        {
            return false;
        }
    }

    private static byte[] DecodeMultibasePublicKey(string multibase)
    {
        if (string.IsNullOrWhiteSpace(multibase) || multibase.Length < 2)
            throw new FormatException("Empty multibase public key.");

        var decoded = multibase[0] switch
        {
            'z' => DecodeBase58(multibase[1..]),
            'm' or 'M' => Convert.FromBase64String(multibase[1..]),
            _ => throw new FormatException($"Unsupported multibase prefix '{multibase[0]}'."),
        };

        if (decoded.Length == 34 && decoded[0] == 0xed && decoded[1] == 0x01)
            return decoded[2..];
        if (decoded.Length == 32)
            return decoded;
        throw new FormatException("Invalid Ed25519 multibase key length.");
    }

    private static string EncodeBase58(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return string.Empty;
        var value = new BigInteger(data, isUnsigned: true, isBigEndian: true);
        var chars = new List<char>(data.Length * 2);
        while (value > BigInteger.Zero)
        {
            value = BigInteger.DivRem(value, 58, out var rem);
            chars.Add(Base58Alphabet[(int)rem]);
        }
        foreach (var b in data)
        {
            if (b == 0)
                chars.Add(Base58Alphabet[0]);
            else
                break;
        }
        chars.Reverse();
        return new string([.. chars]);
    }

    private static byte[] DecodeBase58(string encoded)
    {
        if (string.IsNullOrEmpty(encoded))
            throw new FormatException("Empty base58 string.");
        var value = BigInteger.Zero;
        foreach (var ch in encoded)
        {
            var digit = Base58Alphabet.IndexOf(ch);
            if (digit < 0)
                throw new FormatException("Invalid base58 character.");
            value = (value * 58) + digit;
        }
        var raw = value.IsZero ? [] : value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var leadingZeros = 0;
        while (leadingZeros < encoded.Length && encoded[leadingZeros] == Base58Alphabet[0])
            leadingZeros++;
        if (leadingZeros == 0)
            return raw;
        var result = new byte[leadingZeros + raw.Length];
        raw.CopyTo(result, leadingZeros);
        return result;
    }

    private static bool VerifySha256Digest(string header, byte[] body)
    {
        const string prefix = "SHA-256=";
        var expected = SHA256.HashData(body);
        foreach (var segment in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var actual = Convert.FromBase64String(segment[prefix.Length..].Trim());
                if (CryptographicOperations.FixedTimeEquals(expected, actual))
                    return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
        return false;
    }

    private static string BuildHttpSigningString(string requestTarget, string host, string date, string digest)
        => $"(request-target): {requestTarget}\nhost: {host}\ndate: {date}\ndigest: {digest}";

    private static string? BuildHttpSigningStringFromHeaders(
        string[] headerNames,
        string requestTarget,
        string host,
        string date,
        string digest,
        IReadOnlyDictionary<string, string> headers)
    {
        var lines = new List<string>(headerNames.Length);
        foreach (var rawName in headerNames)
        {
            var lower = rawName.ToLowerInvariant();
            var value = lower switch
            {
                "(request-target)" => requestTarget,
                "host" => host,
                "date" => date,
                "digest" => digest,
                _ => FindHeader(headers, lower),
            };
            if (value is null)
                return null;
            lines.Add($"{lower}: {value}");
        }
        return string.Join('\n', lines);
    }

    private static Dictionary<string, string> ParseSignatureHeader(string header)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim().Trim('"');
            dict[key] = value;
        }
        return dict;
    }

    private static string? FindHeader(IReadOnlyDictionary<string, string> headers, string name)
    {
        foreach (var pair in headers)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }
        return null;
    }

    private static string ExtractOrigin(string uri)
        => Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            ? $"{parsed.Scheme}://{parsed.Authority}"
            : "https://localhost";
}
