using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Xml;
using System.Xml.Linq;
using Dsh.Core;

namespace Dsh.Channels;

internal sealed record WebhookHandleResult(
    int StatusCode,
    string Body,
    string ContentType = ChannelAdapterSupport.JsonContentType);

internal interface IWebhookInboundAdapter
{
    IReadOnlyList<string> Routes { get; }

    Task<WebhookHandleResult> HandleHttpAsync(
        string method,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken);
}

internal static class ChannelAdapterSupport
{
    public const long DefaultReplayWindowSeconds = 300;
    public const string JsonContentType = "application/json; charset=utf-8";
    public const string PlainTextContentType = "text/plain; charset=utf-8";
    private const int Sha256DigestBytes = 32;
    private const int Sha256HexLength = Sha256DigestBytes * 2;

    public static async Task<WebhookHandleResult> DispatchAndFireAsync(
        ExternalChannelRouter router,
        ChannelInboundMessage inbound,
        string sourceKind,
        string eventName,
        string triggerSummary,
        string deliveryId,
        CancellationToken cancellationToken,
        Func<WebhookAckResponse, WebhookHandleResult>? formatSuccess = null)
    {
        var delivery = await router.DispatchInboundAsync(inbound, cancellationToken).ConfigureAwait(false);
        if (delivery.Status == AgentDeliveryStatus.Rejected)
        {
            return JsonAck(
                503,
                new WebhookAckResponse(false, delivery.Status.ToString(), delivery.EnvelopeId, 0, delivery.Reason ?? "Delivery rejected."));
        }

        var triggers = await router.FireTriggerWithStatusAsync(sourceKind, eventName, triggerSummary, deliveryId, cancellationToken).ConfigureAwait(false);
        if (triggers.RejectedCount > 0)
        {
            return JsonAck(
                503,
                new WebhookAckResponse(
                    false,
                    delivery.Status.ToString(),
                    delivery.EnvelopeId,
                    triggers.FiredCount,
                    "One or more automation triggers were rejected."));
        }

        var ack = new WebhookAckResponse(true, delivery.Status.ToString(), delivery.EnvelopeId, triggers.FiredCount);
        return formatSuccess is not null ? formatSuccess(ack) : JsonAck(200, ack);
    }

    public static Task<WebhookHandleResult> HandlePostOnlyAsync(
        string method,
        Func<Task<WebhookHandleResult>> handlePost)
        => string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
            ? handlePost()
            : Task.FromResult(MethodNotAllowed());

    public static WebhookHandleResult MethodNotAllowed()
        => ErrorResult(405, "Method not allowed.");

    public static WebhookHandleResult EmptyPlainTextAck()
        => new(200, "", PlainTextContentType);

    public static string? ReadParam(
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        string queryName,
        params string[] headerNames)
    {
        if (queryParams.TryGetValue(queryName, out var queryVal) && !string.IsNullOrWhiteSpace(queryVal))
            return queryVal;
        foreach (var headerName in headerNames)
        {
            if (headers.TryGetValue(headerName, out var headerVal) && !string.IsNullOrWhiteSpace(headerVal))
                return headerVal;
        }
        return null;
    }

    public static async Task PostJsonAsync<TPayload>(
        Func<HttpClient> httpFactory,
        string url,
        TPayload payload,
        JsonTypeInfo<TPayload> typeInfo,
        AuthenticationHeaderValue? authorization,
        CancellationToken cancellationToken)
    {
        using var client = httpFactory();
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (authorization is not null)
            request.Headers.Authorization = authorization;
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public static AuthenticationHeaderValue? BearerAuth(
        ExternalChannelRouter router,
        ChannelBinding binding,
        string adapterKind,
        string scheme = "Bearer")
        => router.ResolveBotToken(binding, adapterKind) is { Length: > 0 } token
            ? new AuthenticationHeaderValue(scheme, token)
            : null;

    public static bool ValidateUnixTimestamp(string? raw, DateTimeOffset now, long maxSkewSeconds, bool milliseconds = false)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts))
        {
            return false;
        }
        var current = milliseconds ? now.ToUnixTimeMilliseconds() : now.ToUnixTimeSeconds();
        var maxSkew = milliseconds ? maxSkewSeconds * 1000 : maxSkewSeconds;
        return ts >= current - maxSkew && ts <= current + maxSkew;
    }

    public static bool VerifyHmacSha256Hex(string secret, ReadOnlySpan<byte> payload, string? signatureHeader, string prefix)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(signatureHeader))
            return false;
        var trimmed = signatureHeader.Trim();
        if (prefix.Length > 0 && !trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var hex = trimmed.AsSpan(prefix.Length);
        if (hex.Length != Sha256HexLength)
            return false;
        var provided = TryDecodeHex(hex, Sha256DigestBytes);
        if (provided is null)
            return false;
        Span<byte> expected = stackalloc byte[Sha256DigestBytes];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload, expected);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    public static byte[]? TryDecodeHex(ReadOnlySpan<char> hex, int expectedBytes)
    {
        if (hex.Length != expectedBytes * 2)
            return null;
        try
        {
            return Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static bool FixedTimeEqualsUtf8(string expected, string supplied)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));

    public static string AppendQueryParams(string url, string querySuffix)
    {
        var separator = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{url}{separator}{querySuffix}";
    }

    public static JsonDocument? TryParseJson(byte[] rawBody)
    {
        try
        {
            return JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? GetString(JsonElement obj, string property)
        => obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static string? TryNestedString(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return null;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    public static Dictionary<string, string> VerifiedHeaders(params (string Key, string Value)[] extra)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-dsh-signature-verified"] = "true",
        };
        foreach (var (key, value) in extra)
            headers[key] = value;
        return headers;
    }

    public static WebhookHandleResult IgnoredAck()
        => JsonAck(200, new WebhookAckResponse(true, "ignored"));

    public static WebhookHandleResult ErrorResult(int statusCode, string message)
        => new(statusCode, JsonError(message));

    public static WebhookHandleResult JsonAck(int statusCode, WebhookAckResponse ack)
        => new(statusCode, JsonSerializer.Serialize(ack, DshChannelsJsonContext.Default.WebhookAckResponse));

    public static string JsonError(string message)
        => JsonSerializer.Serialize(new WebhookAckResponse(false, Error: message), DshChannelsJsonContext.Default.WebhookAckResponse);
}

public sealed class WebhookChannelAdapter(ExternalChannelRouter router, Func<HttpClient> httpFactory) : IExternalChannelAdapter, IWebhookInboundAdapter
{
    public const string Kind = "github";
    private const string SignaturePrefix = "sha256=";
    private static readonly string[] InboundRoutes = ["/webhooks/github"];

    public string AdapterKind => Kind;
    IReadOnlyList<string> IWebhookInboundAdapter.Routes => InboundRoutes;

    Task<WebhookHandleResult> IWebhookInboundAdapter.HandleHttpAsync(
        string method,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
        => ChannelAdapterSupport.HandlePostOnlyAsync(method, () => HandleInboundAsync(headers, rawBody, cancellationToken));

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(binding.OutboundUrl))
            throw new InvalidOperationException($"Binding '{binding.BindingId}' does not have an OutboundUrl configured.");
        await ChannelAdapterSupport.PostJsonAsync(
            httpFactory,
            binding.OutboundUrl,
            new GitHubOutboundPayload(message.Body),
            DshChannelsJsonContext.Default.GitHubOutboundPayload,
            authorization: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<WebhookHandleResult> HandleInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        if (!headers.TryGetValue("x-github-event", out var ghEvent) || string.IsNullOrWhiteSpace(ghEvent))
            return ChannelAdapterSupport.ErrorResult(400, "Missing x-github-event header.");
        using var doc = ChannelAdapterSupport.TryParseJson(rawBody);
        if (doc is null)
            return ChannelAdapterSupport.ErrorResult(400, "Invalid JSON payload.");

        var eventName = ghEvent.Trim();
        var root = doc.RootElement;
        var repository = ChannelAdapterSupport.TryNestedString(root, "repository", "full_name");
        var summary = BuildGitHubSummary(root, eventName, repository);
        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        headers.TryGetValue("x-hub-signature-256", out var signature);
        var verifiedBinding = VerifyMatchingBinding(router.FindBindings(Kind, repository, explicitBindingId), rawBody, signature);
        if (verifiedBinding is null)
            return ChannelAdapterSupport.ErrorResult(401, "Missing or invalid X-Hub-Signature-256.");

        var inbound = BuildInboundMessage(verifiedBinding, headers, root, eventName, repository, summary);
        return await ChannelAdapterSupport.DispatchAndFireAsync(
            router,
            inbound,
            Kind,
            eventName,
            summary,
            inbound.ExternalMessageId,
            cancellationToken).ConfigureAwait(false);
    }

    public static bool VerifySignature(string secret, ReadOnlySpan<byte> rawBody, string? signatureHeader)
        => ChannelAdapterSupport.VerifyHmacSha256Hex(secret, rawBody, signatureHeader, SignaturePrefix);

    private ChannelInboundMessage BuildInboundMessage(
        ChannelBinding binding,
        IReadOnlyDictionary<string, string> headers,
        JsonElement root,
        string eventName,
        string? repository,
        string summary)
    {
        headers.TryGetValue("x-github-delivery", out var deliveryId);
        var sender = ChannelAdapterSupport.TryNestedString(root, "sender", "login");
        var effectiveDeliveryId = string.IsNullOrWhiteSpace(deliveryId) ? $"gh-{Guid.NewGuid():N}" : deliveryId;
        return new ChannelInboundMessage(
            binding.BindingId,
            Kind,
            repository ?? binding.ChannelKey,
            effectiveDeliveryId,
            sender ?? "github",
            sender ?? "GitHub",
            summary,
            router.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            repository,
            eventName,
            ChannelAdapterSupport.VerifiedHeaders(("x-github-event", eventName)));
    }

    private ChannelBinding? VerifyMatchingBinding(IReadOnlyList<ChannelBinding> candidates, byte[] rawBody, string? signature)
    {
        foreach (var binding in candidates)
        {
            var secret = router.ResolveSecret(binding);
            if (!string.IsNullOrEmpty(secret) && VerifySignature(secret, rawBody, signature))
                return binding;
        }
        return null;
    }

    private static string BuildGitHubSummary(JsonElement root, string eventName, string? repository)
    {
        var action = ChannelAdapterSupport.GetString(root, "action");
        var sender = ChannelAdapterSupport.TryNestedString(root, "sender", "login");
        var detail = ChannelAdapterSupport.TryNestedString(root, "workflow_run", "conclusion") is { } conclusion
            ? $"{ChannelAdapterSupport.TryNestedString(root, "workflow_run", "name") ?? "workflow"}: {conclusion}"
            : ChannelAdapterSupport.TryNestedString(root, "pull_request", "title")
                ?? ChannelAdapterSupport.TryNestedString(root, "head_commit", "message")
                ?? ChannelAdapterSupport.TryNestedString(root, "issue", "title")
                ?? ChannelAdapterSupport.TryNestedString(root, "comment", "body")
                ?? "";

        var prefix = repository is null ? $"GitHub {eventName}" : $"GitHub {eventName} on {repository}";
        if (!string.IsNullOrWhiteSpace(action))
            prefix = $"{prefix} ({action})";
        if (!string.IsNullOrWhiteSpace(sender))
            prefix = $"{prefix} by {sender}";
        return string.IsNullOrWhiteSpace(detail) ? prefix : $"{prefix}: {detail}";
    }
}

public sealed class SlackChannelAdapter(ExternalChannelRouter router, Func<HttpClient> httpFactory) : IExternalChannelAdapter, IWebhookInboundAdapter
{
    public const string Kind = "slack";
    private const string SignatureVersionPrefix = "v0=";
    private static readonly string[] InboundRoutes = ["/webhooks/slack"];

    public string AdapterKind => Kind;
    IReadOnlyList<string> IWebhookInboundAdapter.Routes => InboundRoutes;

    Task<WebhookHandleResult> IWebhookInboundAdapter.HandleHttpAsync(
        string method,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
        => ChannelAdapterSupport.HandlePostOnlyAsync(method, () => HandleInboundAsync(headers, rawBody, cancellationToken));

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(binding.OutboundUrl))
            throw new InvalidOperationException($"Binding '{binding.BindingId}' does not have an OutboundUrl configured.");
        var targetChannel = !string.IsNullOrWhiteSpace(message.ChannelKey) ? message.ChannelKey : binding.ChannelKey;
        if (string.IsNullOrWhiteSpace(targetChannel) || string.Equals(targetChannel.Trim(), "*", StringComparison.Ordinal))
            throw new InvalidOperationException($"Binding '{binding.BindingId}' requires a concrete target Slack channel.");

        await ChannelAdapterSupport.PostJsonAsync(
            httpFactory,
            binding.OutboundUrl,
            new SlackOutboundPayload(targetChannel, message.ThreadId, message.Body),
            DshChannelsJsonContext.Default.SlackOutboundPayload,
            ChannelAdapterSupport.BearerAuth(router, binding, Kind),
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<WebhookHandleResult> HandleInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        using var doc = ChannelAdapterSupport.TryParseJson(rawBody);
        if (doc is null)
            return ChannelAdapterSupport.ErrorResult(400, "Invalid JSON payload.");

        var root = doc.RootElement;
        var payloadType = ChannelAdapterSupport.GetString(root, "type");
        var channelId = ChannelAdapterSupport.TryNestedString(root, "event", "channel");
        if (VerifyCandidateBinding(headers, rawBody, payloadType, channelId) is not { } verifiedBinding)
            return ChannelAdapterSupport.ErrorResult(401, "Missing or invalid X-Slack-Signature.");

        if (string.Equals(payloadType, "url_verification", StringComparison.Ordinal))
        {
            var challenge = ChannelAdapterSupport.GetString(root, "challenge") ?? "";
            return new WebhookHandleResult(
                200,
                JsonSerializer.Serialize(new SlackUrlVerificationResponse(challenge), DshChannelsJsonContext.Default.SlackUrlVerificationResponse));
        }

        if (TryBuildInbound(verifiedBinding, root, payloadType, channelId) is not { } inbound)
            return ChannelAdapterSupport.IgnoredAck();

        return await ChannelAdapterSupport.DispatchAndFireAsync(
            router,
            inbound,
            Kind,
            inbound.EventType ?? "message",
            inbound.Body,
            inbound.ExternalMessageId,
            cancellationToken).ConfigureAwait(false);
    }

    public static bool VerifySignature(
        string secret,
        string? timestampHeader,
        string? signatureHeader,
        ReadOnlySpan<byte> rawBody,
        DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(secret)
            || !ChannelAdapterSupport.ValidateUnixTimestamp(timestampHeader, now, ChannelAdapterSupport.DefaultReplayWindowSeconds))
        {
            return false;
        }
        var prefixBytes = Encoding.UTF8.GetBytes($"v0:{timestampHeader!.Trim()}:");
        var signedPayload = new byte[prefixBytes.Length + rawBody.Length];
        prefixBytes.CopyTo(signedPayload, 0);
        rawBody.CopyTo(signedPayload.AsSpan(prefixBytes.Length));
        return ChannelAdapterSupport.VerifyHmacSha256Hex(secret, signedPayload, signatureHeader, SignatureVersionPrefix);
    }

    private ChannelBinding? VerifyCandidateBinding(
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        string? payloadType,
        string? channelId)
    {
        headers.TryGetValue("x-slack-request-timestamp", out var timestampHeader);
        headers.TryGetValue("x-slack-signature", out var signatureHeader);
        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        var candidates = router.FindBindings(Kind, channelId, explicitBindingId);
        if (candidates.Count == 0 && payloadType == "url_verification")
            candidates = router.FindBindings(Kind, null, explicitBindingId);

        var now = router.Clock.GetUtcNow();
        foreach (var binding in candidates)
        {
            var secret = router.ResolveSecret(binding);
            if (!string.IsNullOrEmpty(secret) && VerifySignature(secret, timestampHeader, signatureHeader, rawBody, now))
                return binding;
        }
        return null;
    }

    private ChannelInboundMessage? TryBuildInbound(
        ChannelBinding binding,
        JsonElement root,
        string? payloadType,
        string? channelId)
    {
        if (!string.Equals(payloadType, "event_callback", StringComparison.Ordinal)
            || !root.TryGetProperty("event", out var evt)
            || evt.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var eventType = ChannelAdapterSupport.GetString(evt, "type");
        if (eventType is not ("message" or "app_mention"))
            return null;
        if (!string.IsNullOrWhiteSpace(ChannelAdapterSupport.GetString(evt, "bot_id"))
            || string.Equals(ChannelAdapterSupport.GetString(evt, "subtype"), "bot_message", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var text = ChannelAdapterSupport.GetString(evt, "text");
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var user = ChannelAdapterSupport.GetString(evt, "user") ?? "slack-user";
        var ts = ChannelAdapterSupport.GetString(evt, "ts") ?? "";
        var threadTs = ChannelAdapterSupport.GetString(evt, "thread_ts") ?? (string.IsNullOrEmpty(ts) ? null : ts);
        var eventId = ChannelAdapterSupport.GetString(root, "event_id") ?? ts;
        return new ChannelInboundMessage(
            binding.BindingId,
            Kind,
            channelId ?? binding.ChannelKey,
            string.IsNullOrWhiteSpace(eventId) ? $"slack-{Guid.NewGuid():N}" : eventId,
            user,
            user,
            text,
            router.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            threadTs,
            eventType,
            ChannelAdapterSupport.VerifiedHeaders());
    }
}

public sealed class DiscordChannelAdapter(ExternalChannelRouter router, Func<HttpClient> httpFactory) : IExternalChannelAdapter, IWebhookInboundAdapter
{
    public const string Kind = "discord";
    private const int InteractionPingType = 1;
    private const int InteractionApplicationCommandType = 2;
    private const int InteractionMessageComponentType = 3;
    private const int InteractionModalSubmitType = 5;
    private const int DeferredChannelMessageType = 5;
    private static readonly string[] InboundRoutes = ["/webhooks/discord"];

    public string AdapterKind => Kind;
    IReadOnlyList<string> IWebhookInboundAdapter.Routes => InboundRoutes;

    Task<WebhookHandleResult> IWebhookInboundAdapter.HandleHttpAsync(
        string method,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
        => ChannelAdapterSupport.HandlePostOnlyAsync(method, () => HandleInboundAsync(headers, rawBody, cancellationToken));

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(binding.OutboundUrl))
            throw new InvalidOperationException($"Binding '{binding.BindingId}' does not have an OutboundUrl configured.");
        await ChannelAdapterSupport.PostJsonAsync(
            httpFactory,
            binding.OutboundUrl,
            new DiscordOutboundPayload(message.Body),
            DshChannelsJsonContext.Default.DiscordOutboundPayload,
            ChannelAdapterSupport.BearerAuth(router, binding, Kind, "Bot"),
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<WebhookHandleResult> HandleInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        using var doc = ChannelAdapterSupport.TryParseJson(rawBody);
        if (doc is null)
            return ChannelAdapterSupport.ErrorResult(400, "Invalid JSON payload.");
        if (!headers.TryGetValue("x-signature-timestamp", out var tsHeader)
            || !ChannelAdapterSupport.ValidateUnixTimestamp(tsHeader, router.Clock.GetUtcNow(), ChannelAdapterSupport.DefaultReplayWindowSeconds))
        {
            return ChannelAdapterSupport.ErrorResult(401, "Missing or stale Discord request timestamp.");
        }

        var root = doc.RootElement;
        var channelId = ChannelAdapterSupport.GetString(root, "channel_id") ?? ChannelAdapterSupport.GetString(root, "channelId");
        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        var binding = MatchAuthorizedBinding(router.FindBindings(Kind, channelId, explicitBindingId), headers, tsHeader, rawBody);
        if (binding is null)
            return ChannelAdapterSupport.ErrorResult(401, "No matching Discord binding or invalid signature.");

        var interactionType = root.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.Number
            ? typeProp.GetInt32()
            : (int?)null;
        if (interactionType == InteractionPingType)
            return new WebhookHandleResult(200, JsonSerializer.Serialize(new DiscordPongResponse(InteractionPingType), DshChannelsJsonContext.Default.DiscordPongResponse));

        var (body, eventType, useDeferredAck) = ExtractDiscordBody(root, interactionType);
        if (string.IsNullOrWhiteSpace(body))
            return ChannelAdapterSupport.IgnoredAck();

        var inbound = BuildInboundMessage(binding, root, rawBody, channelId, body, eventType);
        Func<WebhookAckResponse, WebhookHandleResult>? formatSuccess = useDeferredAck
            ? static _ => new WebhookHandleResult(200, JsonSerializer.Serialize(new DiscordPongResponse(DeferredChannelMessageType), DshChannelsJsonContext.Default.DiscordPongResponse))
            : null;
        return await ChannelAdapterSupport.DispatchAndFireAsync(
            router,
            inbound,
            Kind,
            eventType,
            body,
            inbound.ExternalMessageId,
            cancellationToken,
            formatSuccess).ConfigureAwait(false);
    }

    public static bool VerifyEd25519Signature(
        string publicKeyHex,
        string timestampHeader,
        ReadOnlySpan<byte> rawBody,
        string? signatureHex)
    {
        if (string.IsNullOrWhiteSpace(publicKeyHex) || string.IsNullOrWhiteSpace(timestampHeader) || string.IsNullOrWhiteSpace(signatureHex))
            return false;
        var publicKey = ChannelAdapterSupport.TryDecodeHex(publicKeyHex.Trim(), Ed25519.PublicKeySize);
        var signature = ChannelAdapterSupport.TryDecodeHex(signatureHex.Trim(), Ed25519.SignatureSize);
        if (publicKey is null || signature is null)
            return false;
        var tsBytes = Encoding.UTF8.GetBytes(timestampHeader);
        var signedPayload = new byte[tsBytes.Length + rawBody.Length];
        tsBytes.CopyTo(signedPayload, 0);
        rawBody.CopyTo(signedPayload.AsSpan(tsBytes.Length));
        return Ed25519.Verify(publicKey, signedPayload, signature);
    }

    private ChannelBinding? MatchAuthorizedBinding(
        IReadOnlyList<ChannelBinding> candidates,
        IReadOnlyDictionary<string, string> headers,
        string timestampHeader,
        byte[] rawBody)
    {
        headers.TryGetValue("x-signature-ed25519", out var edSig);
        foreach (var binding in candidates)
        {
            var secret = router.ResolveSecret(binding);
            if (!string.IsNullOrEmpty(secret) && VerifyEd25519Signature(secret, timestampHeader, rawBody, edSig))
                return binding;
        }
        return null;
    }

    private ChannelInboundMessage BuildInboundMessage(
        ChannelBinding binding,
        JsonElement root,
        byte[] rawBody,
        string? channelId,
        string body,
        string eventType)
    {
        var rawId = ChannelAdapterSupport.GetString(root, "id");
        var messageId = string.IsNullOrWhiteSpace(rawId)
            ? $"discord-sha256:{Convert.ToHexStringLower(SHA256.HashData(rawBody))}"
            : rawId;
        var threadId = ChannelAdapterSupport.GetString(root, "thread_id")
            ?? ChannelAdapterSupport.TryNestedString(root, "message_reference", "message_id")
            ?? channelId
            ?? messageId;
        var senderId = ChannelAdapterSupport.TryNestedString(root, "author", "id")
            ?? ChannelAdapterSupport.TryNestedString(root, "member", "user", "id")
            ?? ChannelAdapterSupport.TryNestedString(root, "user", "id")
            ?? "discord-user";
        var senderName = ChannelAdapterSupport.TryNestedString(root, "author", "username")
            ?? ChannelAdapterSupport.TryNestedString(root, "member", "user", "username")
            ?? ChannelAdapterSupport.TryNestedString(root, "user", "username")
            ?? senderId;
        return new ChannelInboundMessage(
            binding.BindingId,
            Kind,
            channelId ?? binding.ChannelKey,
            messageId,
            senderId,
            senderName,
            body,
            router.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            threadId,
            eventType,
            ChannelAdapterSupport.VerifiedHeaders());
    }

    private static (string Body, string EventType, bool UseDeferredAck) ExtractDiscordBody(JsonElement root, int? interactionType)
    {
        if (ChannelAdapterSupport.GetString(root, "content") is { Length: > 0 } content)
            return (content, "message", false);
        if (IsDeferredInteractionType(interactionType)
            && root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object)
        {
            return (ExtractInteractionBody(data), "interaction", true);
        }
        return ("", "webhook", false);
    }

    private static bool IsDeferredInteractionType(int? interactionType)
        => interactionType is InteractionApplicationCommandType
            or InteractionMessageComponentType
            or InteractionModalSubmitType;

    private static string ExtractInteractionBody(JsonElement data)
    {
        if (ChannelAdapterSupport.GetString(data, "name") is { Length: > 0 } commandName)
            return FormatCommandInteraction(commandName, data);
        if (ChannelAdapterSupport.GetString(data, "custom_id") is { Length: > 0 } customId)
            return FormatCustomIdInteraction(customId, data);
        return "";
    }

    private static string FormatCommandInteraction(string commandName, JsonElement data)
    {
        if (!data.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array)
            return $"/{commandName}";
        var parts = new List<string>();
        foreach (var opt in options.EnumerateArray())
        {
            if (ChannelAdapterSupport.GetString(opt, "name") is { } optName && opt.TryGetProperty("value", out var val))
                parts.Add($"{optName}={val}");
        }
        return parts.Count > 0 ? $"/{commandName} {string.Join(' ', parts)}" : $"/{commandName}";
    }

    private static string FormatCustomIdInteraction(string customId, JsonElement data)
    {
        var parts = new List<string> { customId };
        if (data.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                if (item.ToString() is { Length: > 0 } valText)
                    parts.Add(valText);
            }
        }
        if (data.TryGetProperty("components", out var rows) && rows.ValueKind == JsonValueKind.Array)
            AppendModalComponentValues(rows, parts);
        return string.Join(' ', parts);
    }

    private static void AppendModalComponentValues(JsonElement components, List<string> parts)
    {
        foreach (var item in components.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            if (ChannelAdapterSupport.GetString(item, "custom_id") is { Length: > 0 } fieldId
                && item.TryGetProperty("value", out var fieldVal)
                && fieldVal.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                parts.Add($"{fieldId}={fieldVal}");
            }
            if (item.TryGetProperty("components", out var nested) && nested.ValueKind == JsonValueKind.Array)
                AppendModalComponentValues(nested, parts);
        }
    }
}

public sealed class FeishuChannelAdapter(ExternalChannelRouter router, Func<HttpClient> httpFactory) : IExternalChannelAdapter, IWebhookInboundAdapter
{
    public const string Kind = "feishu";
    private const int AesIvSize = 16;
    private static readonly string[] InboundRoutes = ["/webhooks/feishu", "/webhooks/lark"];

    public string AdapterKind => Kind;
    IReadOnlyList<string> IWebhookInboundAdapter.Routes => InboundRoutes;

    Task<WebhookHandleResult> IWebhookInboundAdapter.HandleHttpAsync(
        string method,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
        => ChannelAdapterSupport.HandlePostOnlyAsync(method, () => HandleInboundAsync(headers, rawBody, cancellationToken));

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(binding.OutboundUrl))
            throw new InvalidOperationException($"Binding '{binding.BindingId}' does not have an OutboundUrl configured.");
        var secret = router.ResolveOutboundSignSecret(binding, Kind);
        string? ts = null;
        string? sign = null;
        if (!string.IsNullOrEmpty(secret))
        {
            ts = router.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            sign = ComputeOutboundSign(secret, ts);
        }
        var payload = new FeishuOutboundPayload("text", new FeishuTextContent(message.Body), ts, sign);
        await ChannelAdapterSupport.PostJsonAsync(
            httpFactory,
            binding.OutboundUrl,
            payload,
            DshChannelsJsonContext.Default.FeishuOutboundPayload,
            authorization: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<WebhookHandleResult> HandleInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        using var doc = ChannelAdapterSupport.TryParseJson(rawBody);
        if (doc is null)
            return ChannelAdapterSupport.ErrorResult(400, "Invalid JSON payload.");

        var root = doc.RootElement;
        if (headers.TryGetValue("x-lark-request-timestamp", out var tsHeader)
            && !ChannelAdapterSupport.ValidateUnixTimestamp(tsHeader, router.Clock.GetUtcNow(), ChannelAdapterSupport.DefaultReplayWindowSeconds))
        {
            return ChannelAdapterSupport.ErrorResult(401, "Stale or invalid Feishu request timestamp.");
        }

        if (ChannelAdapterSupport.GetString(root, "encrypt") is { Length: > 0 } encryptedBase64)
            return await HandleEncryptedInboundAsync(headers, rawBody, encryptedBase64, cancellationToken).ConfigureAwait(false);

        return await HandlePlainInboundAsync(headers, rawBody, root, cancellationToken).ConfigureAwait(false);
    }

    public static string ComputeOutboundSign(string secret, string timestamp)
    {
        var keyBytes = Encoding.UTF8.GetBytes($"{timestamp}\n{secret}");
        return Convert.ToBase64String(HMACSHA256.HashData(keyBytes, ReadOnlySpan<byte>.Empty));
    }

    public static bool VerifyLarkSignature(
        string secret,
        string? timestampHeader,
        string? nonceHeader,
        ReadOnlySpan<byte> rawBody,
        string? signatureHeader,
        DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(secret)
            || string.IsNullOrWhiteSpace(nonceHeader)
            || string.IsNullOrWhiteSpace(signatureHeader)
            || !ChannelAdapterSupport.ValidateUnixTimestamp(timestampHeader, now, ChannelAdapterSupport.DefaultReplayWindowSeconds))
        {
            return false;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(timestampHeader!.Trim()));
        hash.AppendData(Encoding.UTF8.GetBytes(nonceHeader.Trim()));
        hash.AppendData(Encoding.UTF8.GetBytes(secret));
        hash.AppendData(rawBody);
        var expectedHex = Convert.ToHexStringLower(hash.GetHashAndReset());
        return ChannelAdapterSupport.FixedTimeEqualsUtf8(expectedHex, signatureHeader.Trim().ToLowerInvariant());
    }

    public static string DecryptPayload(string encryptKey, string encryptedBase64)
    {
        var decoded = Convert.FromBase64String(encryptedBase64);
        if (decoded.Length < AesIvSize * 2 || (decoded.Length - AesIvSize) % AesIvSize != 0)
            throw new CryptographicException("Invalid Feishu encrypted payload length.");
        using var aes = Aes.Create();
        aes.Key = SHA256.HashData(Encoding.UTF8.GetBytes(encryptKey));
        var plainBytes = aes.DecryptCbc(decoded.AsSpan(AesIvSize), decoded.AsSpan(0, AesIvSize), PaddingMode.PKCS7);
        return Encoding.UTF8.GetString(plainBytes);
    }

    private async Task<WebhookHandleResult> HandlePlainInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        JsonElement root,
        CancellationToken cancellationToken)
    {
        var payloadType = ChannelAdapterSupport.GetString(root, "type");
        var chatId = ExtractChatId(root);
        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        var candidates = router.FindBindings(Kind, chatId, explicitBindingId);
        if (candidates.Count == 0 && payloadType == "url_verification")
            candidates = router.FindBindings(Kind, null, explicitBindingId);

        var binding = MatchPlainBinding(candidates, headers, rawBody, root);
        if (binding is null)
            return ChannelAdapterSupport.ErrorResult(401, "Missing or invalid Feishu signature or verification token.");

        return await ProcessVerifiedPayloadAsync(binding, root, rawBody, cancellationToken).ConfigureAwait(false);
    }

    private async Task<WebhookHandleResult> HandleEncryptedInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        string encryptedBase64,
        CancellationToken cancellationToken)
    {
        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        var candidates = router.FindBindings(Kind, null, explicitBindingId);
        foreach (var binding in candidates)
        {
            if (TryDecryptAndAuthorize(binding, headers, rawBody, encryptedBase64) is not { } decryptedDoc)
                continue;
            using (decryptedDoc)
            {
                var root = decryptedDoc.RootElement;
                if (ChannelAdapterSupport.GetString(root, "type") != "url_verification"
                    && ExtractChatId(root) is { } chatId
                    && !ChannelKeyMatches(binding, chatId))
                {
                    continue;
                }
                return await ProcessVerifiedPayloadAsync(binding, root, rawBody, cancellationToken).ConfigureAwait(false);
            }
        }
        return ChannelAdapterSupport.ErrorResult(401, "Missing or invalid Feishu signature or encryption key.");
    }

    private JsonDocument? TryDecryptAndAuthorize(
        ChannelBinding binding,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        string encryptedBase64)
    {
        var secret = router.ResolveSecret(binding);
        var encryptKey = ResolveEncryptKey(binding) ?? secret;
        if (string.IsNullOrEmpty(encryptKey) || !VerifyOptionalHeaderSignature(secret, encryptKey, headers, rawBody))
            return null;
        try
        {
            var decryptedJson = DecryptPayload(encryptKey, encryptedBase64);
            var doc = JsonDocument.Parse(decryptedJson);
            if (!string.IsNullOrWhiteSpace(secret) && !VerifyOptionalToken(secret, doc.RootElement))
            {
                doc.Dispose();
                return null;
            }
            return doc;
        }
        catch (Exception error) when (error is FormatException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    private bool VerifyOptionalHeaderSignature(
        string? secret,
        string encryptKey,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody)
    {
        var now = router.Clock.GetUtcNow();
        if (headers.TryGetValue("x-lark-signature", out var larkSig))
        {
            headers.TryGetValue("x-lark-request-timestamp", out var ts);
            headers.TryGetValue("x-lark-request-nonce", out var nonce);
            return VerifyLarkSignature(encryptKey, ts, nonce, rawBody, larkSig, now)
                || (!string.IsNullOrEmpty(secret) && VerifyLarkSignature(secret, ts, nonce, rawBody, larkSig, now));
        }
        if (headers.TryGetValue("x-hub-signature-256", out var hubSig))
        {
            headers.TryGetValue("x-signature-timestamp", out var ts);
            var authSecret = secret ?? encryptKey;
            return ChannelAdapterSupport.ValidateUnixTimestamp(ts, now, ChannelAdapterSupport.DefaultReplayWindowSeconds)
                && WebhookChannelAdapter.VerifySignature(authSecret, rawBody, hubSig);
        }
        return true;
    }

    private ChannelBinding? MatchPlainBinding(
        IReadOnlyList<ChannelBinding> candidates,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        JsonElement root)
    {
        var now = router.Clock.GetUtcNow();
        var bodyToken = ExtractToken(root);
        foreach (var binding in candidates)
        {
            var secret = router.ResolveSecret(binding);
            var encryptKey = ResolveEncryptKey(binding);
            if (string.IsNullOrEmpty(secret) && string.IsNullOrEmpty(encryptKey))
                continue;
            if (VerifyPlainAuth(secret, encryptKey, headers, rawBody, bodyToken, now))
                return binding;
        }
        return null;
    }

    private static bool VerifyPlainAuth(
        string? secret,
        string? encryptKey,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        string? bodyToken,
        DateTimeOffset now)
    {
        if (headers.TryGetValue("x-lark-signature", out var larkSig))
        {
            headers.TryGetValue("x-lark-request-timestamp", out var ts);
            headers.TryGetValue("x-lark-request-nonce", out var nonce);
            return (!string.IsNullOrEmpty(secret) && VerifyLarkSignature(secret, ts, nonce, rawBody, larkSig, now))
                || (!string.IsNullOrEmpty(encryptKey) && VerifyLarkSignature(encryptKey, ts, nonce, rawBody, larkSig, now));
        }
        if (headers.TryGetValue("x-hub-signature-256", out var hubSig))
        {
            headers.TryGetValue("x-signature-timestamp", out var ts);
            return !string.IsNullOrEmpty(secret)
                && ChannelAdapterSupport.ValidateUnixTimestamp(ts, now, ChannelAdapterSupport.DefaultReplayWindowSeconds)
                && WebhookChannelAdapter.VerifySignature(secret, rawBody, hubSig);
        }
        return !string.IsNullOrEmpty(secret)
            && !string.IsNullOrEmpty(bodyToken)
            && ChannelAdapterSupport.FixedTimeEqualsUtf8(secret, bodyToken);
    }

    private static bool VerifyOptionalToken(string secret, JsonElement root)
        => ExtractToken(root) is not { Length: > 0 } token || ChannelAdapterSupport.FixedTimeEqualsUtf8(secret, token);

    private string? ResolveEncryptKey(ChannelBinding binding)
    {
        if (binding.Metadata is not null && binding.Metadata.TryGetValue("encryptKey", out var metaKey) && !string.IsNullOrEmpty(metaKey))
            return metaKey;
        return string.IsNullOrWhiteSpace(binding.SecretRef)
            ? null
            : router.ResolveSecretByRef($"{binding.SecretRef}:encryptKey");
    }

    private async Task<WebhookHandleResult> ProcessVerifiedPayloadAsync(
        ChannelBinding binding,
        JsonElement root,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        if (string.Equals(ChannelAdapterSupport.GetString(root, "type"), "url_verification", StringComparison.Ordinal))
        {
            var challenge = ChannelAdapterSupport.GetString(root, "challenge") ?? "";
            return new WebhookHandleResult(
                200,
                JsonSerializer.Serialize(new FeishuChallengeResponse(challenge), DshChannelsJsonContext.Default.FeishuChallengeResponse));
        }

        var inbound = TryExtractSchema2Inbound(binding, root, rawBody) ?? TryExtractSchema1Inbound(binding, root, rawBody);
        if (inbound is null)
            return ChannelAdapterSupport.IgnoredAck();

        return await ChannelAdapterSupport.DispatchAndFireAsync(
            router,
            inbound,
            Kind,
            inbound.EventType ?? "im.message.receive_v1",
            inbound.Body,
            inbound.ExternalMessageId,
            cancellationToken).ConfigureAwait(false);
    }

    private ChannelInboundMessage? TryExtractSchema2Inbound(ChannelBinding binding, JsonElement root, byte[] rawBody)
    {
        if (!root.TryGetProperty("header", out var header) || header.ValueKind != JsonValueKind.Object)
            return null;
        if (!string.Equals(ChannelAdapterSupport.GetString(header, "event_type"), "im.message.receive_v1", StringComparison.Ordinal))
            return null;
        if (!root.TryGetProperty("event", out var evt) || evt.ValueKind != JsonValueKind.Object)
            return null;
        if (IsBotSender(evt) || !evt.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            return null;

        var msgType = ChannelAdapterSupport.GetString(msg, "message_type");
        if (!string.IsNullOrEmpty(msgType) && !string.Equals(msgType, "text", StringComparison.OrdinalIgnoreCase))
            return null;
        var text = ParseFeishuTextContent(ChannelAdapterSupport.GetString(msg, "content"));
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var chatId = ChannelAdapterSupport.GetString(msg, "chat_id") ?? binding.ChannelKey;
        var eventId = ChannelAdapterSupport.GetString(header, "event_id");
        var messageId = ChannelAdapterSupport.GetString(msg, "message_id") ?? eventId ?? HashFallbackId(rawBody);
        var threadId = ChannelAdapterSupport.GetString(msg, "root_id") ?? ChannelAdapterSupport.GetString(msg, "thread_id") ?? chatId;
        var senderId = ChannelAdapterSupport.TryNestedString(evt, "sender", "sender_id", "open_id")
            ?? ChannelAdapterSupport.TryNestedString(evt, "sender", "sender_id", "user_id")
            ?? "feishu-user";
        return new ChannelInboundMessage(
            binding.BindingId,
            Kind,
            chatId,
            messageId,
            senderId,
            senderId,
            text,
            router.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            threadId,
            "im.message.receive_v1",
            ChannelAdapterSupport.VerifiedHeaders());
    }

    private ChannelInboundMessage? TryExtractSchema1Inbound(ChannelBinding binding, JsonElement root, byte[] rawBody)
    {
        if (root.TryGetProperty("header", out _) || !root.TryGetProperty("event", out var evt) || evt.ValueKind != JsonValueKind.Object)
            return null;
        if (!string.Equals(ChannelAdapterSupport.GetString(evt, "type"), "message", StringComparison.Ordinal))
            return null;
        if (IsBotSender(evt))
            return null;

        var text = ChannelAdapterSupport.GetString(evt, "text_without_at_bot") ?? ChannelAdapterSupport.GetString(evt, "text");
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var chatId = ChannelAdapterSupport.GetString(evt, "open_chat_id") ?? ChannelAdapterSupport.GetString(evt, "chat_id") ?? binding.ChannelKey;
        var messageId = ChannelAdapterSupport.GetString(root, "uuid")
            ?? ChannelAdapterSupport.GetString(evt, "open_message_id")
            ?? ChannelAdapterSupport.GetString(evt, "message_id")
            ?? HashFallbackId(rawBody);
        var senderId = ChannelAdapterSupport.GetString(evt, "open_id") ?? ChannelAdapterSupport.GetString(evt, "user_id") ?? "feishu-user";
        var threadId = ChannelAdapterSupport.GetString(evt, "root_id") ?? chatId;
        return new ChannelInboundMessage(
            binding.BindingId,
            Kind,
            chatId,
            messageId,
            senderId,
            senderId,
            text,
            router.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            threadId,
            "message",
            ChannelAdapterSupport.VerifiedHeaders());
    }

    private static bool IsBotSender(JsonElement evt)
    {
        var senderType = ChannelAdapterSupport.TryNestedString(evt, "sender", "sender_type")
            ?? ChannelAdapterSupport.GetString(evt, "sender_type");
        return string.Equals(senderType, "app", StringComparison.OrdinalIgnoreCase)
            || string.Equals(senderType, "bot", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ParseFeishuTextContent(string? contentJson)
    {
        if (string.IsNullOrWhiteSpace(contentJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            return ChannelAdapterSupport.GetString(doc.RootElement, "text");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractToken(JsonElement root)
        => ChannelAdapterSupport.GetString(root, "token") ?? ChannelAdapterSupport.TryNestedString(root, "header", "token");

    private static string? ExtractChatId(JsonElement root)
        => ChannelAdapterSupport.TryNestedString(root, "event", "message", "chat_id")
            ?? ChannelAdapterSupport.TryNestedString(root, "event", "open_chat_id")
            ?? ChannelAdapterSupport.TryNestedString(root, "event", "chat_id");

    private static bool ChannelKeyMatches(ChannelBinding binding, string chatId)
        => binding.ChannelKey == "*" || string.Equals(binding.ChannelKey, chatId, StringComparison.OrdinalIgnoreCase);

    private static string HashFallbackId(byte[] rawBody)
        => $"feishu-sha256:{Convert.ToHexStringLower(SHA256.HashData(rawBody))}";
}

public sealed class DingTalkChannelAdapter(ExternalChannelRouter router, Func<HttpClient> httpFactory) : IExternalChannelAdapter, IWebhookInboundAdapter
{
    public const string Kind = "dingtalk";
    private const long ReplayWindowSeconds = 3600;
    private static readonly string[] InboundRoutes = ["/webhooks/dingtalk"];

    public string AdapterKind => Kind;
    IReadOnlyList<string> IWebhookInboundAdapter.Routes => InboundRoutes;

    Task<WebhookHandleResult> IWebhookInboundAdapter.HandleHttpAsync(
        string method,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
        => ChannelAdapterSupport.HandlePostOnlyAsync(method, () => HandleInboundAsync(headers, queryParams, rawBody, cancellationToken));

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(binding.OutboundUrl))
            throw new InvalidOperationException($"Binding '{binding.BindingId}' does not have an OutboundUrl configured.");

        var targetUrl = binding.OutboundUrl;
        if (router.ResolveOutboundSignSecret(binding, Kind) is { Length: > 0 } secret
            && !targetUrl.Contains("sign=", StringComparison.OrdinalIgnoreCase))
        {
            var ms = router.Clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            var sign = ComputeSign(secret, ms);
            targetUrl = ChannelAdapterSupport.AppendQueryParams(targetUrl, $"timestamp={ms}&sign={Uri.EscapeDataString(sign)}");
        }

        await ChannelAdapterSupport.PostJsonAsync(
            httpFactory,
            targetUrl,
            new BotTextOutboundPayload("text", new BotTextContent(message.Body)),
            DshChannelsJsonContext.Default.BotTextOutboundPayload,
            authorization: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<WebhookHandleResult> HandleInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> queryParams,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        using var doc = ChannelAdapterSupport.TryParseJson(rawBody);
        if (doc is null)
            return ChannelAdapterSupport.ErrorResult(400, "Invalid JSON payload.");

        var root = doc.RootElement;
        var conversationId = ChannelAdapterSupport.GetString(root, "conversationId");
        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        var candidates = router.FindBindings(Kind, conversationId, explicitBindingId);
        var binding = VerifyMatchingBinding(candidates, headers, queryParams);
        if (binding is null)
            return ChannelAdapterSupport.ErrorResult(401, "Missing or invalid DingTalk timestamp or sign.");

        var text = ChannelAdapterSupport.TryNestedString(root, "text", "content") ?? ChannelAdapterSupport.GetString(root, "content");
        if (string.IsNullOrWhiteSpace(text))
            return ChannelAdapterSupport.EmptyPlainTextAck();

        var inbound = BuildInboundMessage(binding, root, rawBody, conversationId, text);
        return await ChannelAdapterSupport.DispatchAndFireAsync(
            router,
            inbound,
            Kind,
            inbound.EventType ?? "text",
            text,
            inbound.ExternalMessageId,
            cancellationToken,
            static _ => ChannelAdapterSupport.EmptyPlainTextAck()).ConfigureAwait(false);
    }

    public static string ComputeSign(string secret, string timestampMs)
    {
        var payload = Encoding.UTF8.GetBytes($"{timestampMs}\n{secret}");
        return Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload));
    }

    public static bool VerifySignature(string secret, string? timestampHeader, string? signHeader, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(secret)
            || string.IsNullOrWhiteSpace(signHeader)
            || !ChannelAdapterSupport.ValidateUnixTimestamp(timestampHeader, now, ReplayWindowSeconds, milliseconds: true))
        {
            return false;
        }
        var expectedSign = ComputeSign(secret, timestampHeader!.Trim());
        return ChannelAdapterSupport.FixedTimeEqualsUtf8(expectedSign, signHeader.Trim());
    }

    private ChannelBinding? VerifyMatchingBinding(
        IReadOnlyList<ChannelBinding> candidates,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> queryParams)
    {
        var timestamp = ChannelAdapterSupport.ReadParam(queryParams, headers, "timestamp", "timestamp");
        var sign = ChannelAdapterSupport.ReadParam(queryParams, headers, "sign", "sign");
        var now = router.Clock.GetUtcNow();
        foreach (var binding in candidates)
        {
            var secret = router.ResolveSecret(binding);
            if (!string.IsNullOrEmpty(secret) && VerifySignature(secret, timestamp, sign, now))
                return binding;
        }
        return null;
    }

    private ChannelInboundMessage BuildInboundMessage(
        ChannelBinding binding,
        JsonElement root,
        byte[] rawBody,
        string? conversationId,
        string text)
    {
        var msgId = ChannelAdapterSupport.GetString(root, "msgId")
            ?? $"dingtalk-sha256:{Convert.ToHexStringLower(SHA256.HashData(rawBody))}";
        var senderId = ChannelAdapterSupport.GetString(root, "senderStaffId")
            ?? ChannelAdapterSupport.GetString(root, "senderId")
            ?? "dingtalk-user";
        var senderName = ChannelAdapterSupport.GetString(root, "senderNick") ?? senderId;
        var eventType = ChannelAdapterSupport.GetString(root, "msgtype") ?? "text";
        return new ChannelInboundMessage(
            binding.BindingId,
            Kind,
            conversationId ?? binding.ChannelKey,
            msgId,
            senderId,
            senderName,
            text,
            router.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            conversationId ?? msgId,
            eventType,
            ChannelAdapterSupport.VerifiedHeaders());
    }
}

public sealed class WeComChannelAdapter(ExternalChannelRouter router, Func<HttpClient> httpFactory) : IExternalChannelAdapter, IWebhookInboundAdapter
{
    public const string Kind = "wecom";
    private const int AesKeySize = 32;
    private const int AesIvSize = 16;
    private const int WeComPkcs7BlockSize = 32;
    private const int RandomPrefixSize = 16;
    private const int MessageLengthHeaderOffset = RandomPrefixSize;
    private const int MessageBodyOffset = RandomPrefixSize + sizeof(int);
    private const int Sha1HexLength = 40;
    private static readonly string[] InboundRoutes = ["/webhooks/wecom"];

    internal readonly record struct WeComCredentials(
        string? Token,
        string? EncodingAesKey,
        string? ReceiveId,
        bool HasColonInSecret);

    private readonly record struct WeComSignedMessage(string Body, string? ChatId, string SenderId, string MsgId, string EventType);

    private readonly record struct WeComDecodeResult(bool Authorized, WeComSignedMessage? Message);

    public string AdapterKind => Kind;
    IReadOnlyList<string> IWebhookInboundAdapter.Routes => InboundRoutes;

    Task<WebhookHandleResult> IWebhookInboundAdapter.HandleHttpAsync(
        string method,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            return HandleVerificationAsync(headers, queryParams);
        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return HandleInboundAsync(headers, queryParams, rawBody, cancellationToken);
        return Task.FromResult(ChannelAdapterSupport.MethodNotAllowed());
    }

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(binding.OutboundUrl))
            throw new InvalidOperationException($"Binding '{binding.BindingId}' does not have an OutboundUrl configured.");

        var targetUrl = ResolveOutboundUrl(binding);
        await ChannelAdapterSupport.PostJsonAsync(
            httpFactory,
            targetUrl,
            new BotTextOutboundPayload("text", new BotTextContent(message.Body)),
            DshChannelsJsonContext.Default.BotTextOutboundPayload,
            authorization: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal Task<WebhookHandleResult> HandleVerificationAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> queryParams)
    {
        var signature = ChannelAdapterSupport.ReadParam(queryParams, headers, "msg_signature", "msg_signature");
        var timestamp = ChannelAdapterSupport.ReadParam(queryParams, headers, "timestamp", "timestamp");
        var nonce = ChannelAdapterSupport.ReadParam(queryParams, headers, "nonce", "nonce");
        var echoStr = queryParams.GetValueOrDefault("echostr");
        if (string.IsNullOrWhiteSpace(signature)
            || string.IsNullOrWhiteSpace(nonce)
            || string.IsNullOrWhiteSpace(echoStr)
            || !ChannelAdapterSupport.ValidateUnixTimestamp(timestamp, router.Clock.GetUtcNow(), ChannelAdapterSupport.DefaultReplayWindowSeconds))
        {
            return Task.FromResult(ChannelAdapterSupport.ErrorResult(401, "Missing or invalid WeCom verification parameters."));
        }

        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        foreach (var binding in router.FindBindings(Kind, null, explicitBindingId))
        {
            var creds = ResolveWeComCredentials(binding);
            if (string.IsNullOrEmpty(creds.Token) || string.IsNullOrEmpty(creds.EncodingAesKey))
                continue;
            if (!VerifyWeComSha1(creds.Token, timestamp!, nonce, echoStr, signature))
                continue;
            if (TryDecryptPayload(creds.EncodingAesKey, echoStr, creds.ReceiveId) is { } plainEcho)
                return Task.FromResult(new WebhookHandleResult(200, plainEcho, ChannelAdapterSupport.PlainTextContentType));
        }
        return Task.FromResult(ChannelAdapterSupport.ErrorResult(401, "Invalid WeCom echostr signature or decryption key."));
    }

    internal async Task<WebhookHandleResult> HandleInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> queryParams,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        if (rawBody.Length == 0)
            return ChannelAdapterSupport.ErrorResult(400, "Empty WeCom payload.");
        if (IsXmlPayload(rawBody))
            return await HandleXmlInboundAsync(headers, queryParams, rawBody, cancellationToken).ConfigureAwait(false);
        return await HandleJsonInboundAsync(headers, queryParams, rawBody, cancellationToken).ConfigureAwait(false);
    }

    internal WeComCredentials ResolveWeComCredentials(ChannelBinding binding)
    {
        var rawSecret = router.ResolveSecret(binding);
        var hasColon = rawSecret is not null && rawSecret.Contains(':', StringComparison.Ordinal);
        string? token = null;
        string? aesKey = null;
        string? receiveId = null;
        if (!string.IsNullOrEmpty(rawSecret))
        {
            var parts = rawSecret.Split(':', 3);
            token = string.IsNullOrEmpty(parts[0]) ? null : parts[0];
            aesKey = parts.Length >= 2 && !string.IsNullOrEmpty(parts[1]) ? parts[1] : null;
            receiveId = parts.Length >= 3 && !string.IsNullOrEmpty(parts[2]) ? parts[2] : null;
        }
        aesKey ??= ResolveOptionalSecret(binding, "encodingAesKey");
        receiveId ??= ResolveOptionalSecret(binding, "receiveId");
        return new WeComCredentials(token, aesKey, receiveId, hasColon);
    }

    public static bool VerifyWeComSha1(
        string token,
        string timestamp,
        string nonce,
        string encryptOrEchoStr,
        string msgSignature)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrWhiteSpace(msgSignature))
            return false;
        var trimmed = msgSignature.Trim();
        if (trimmed.Length != Sha1HexLength)
            return false;
        string[] parts = [token, timestamp, nonce, encryptOrEchoStr];
        Array.Sort(parts, StringComparer.Ordinal);
        var expectedHex = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(string.Concat(parts))));
        return ChannelAdapterSupport.FixedTimeEqualsUtf8(expectedHex, trimmed.ToLowerInvariant());
    }

    public static string DecryptWeComPayload(string encodingAesKey, string cipherBase64, string? expectedReceiveId = null)
    {
        var normalizedKey = encodingAesKey.EndsWith('=') ? encodingAesKey : $"{encodingAesKey}=";
        var key = Convert.FromBase64String(normalizedKey);
        if (key.Length != AesKeySize)
            throw new CryptographicException("Invalid WeCom EncodingAESKey length.");

        var cipherBytes = Convert.FromBase64String(cipherBase64);
        if (cipherBytes.Length < WeComPkcs7BlockSize || cipherBytes.Length % AesIvSize != 0)
            throw new CryptographicException("Invalid WeCom ciphertext length.");

        using var aes = Aes.Create();
        aes.Key = key;
        var decrypted = aes.DecryptCbc(cipherBytes, key.AsSpan(0, AesIvSize), PaddingMode.None);
        var unpaddedLen = ValidateAndStripPkcs7(decrypted);
        return ExtractWeComMessage(decrypted.AsSpan(0, unpaddedLen), expectedReceiveId);
    }

    private string ResolveOutboundUrl(ChannelBinding binding)
    {
        var url = binding.OutboundUrl!;
        if (url.Contains("key=", StringComparison.OrdinalIgnoreCase))
            return url;

        var creds = ResolveWeComCredentials(binding);
        var rawSecret = router.ResolveSecret(binding);
        if (!string.IsNullOrWhiteSpace(rawSecret) && !creds.HasColonInSecret && string.IsNullOrWhiteSpace(creds.EncodingAesKey))
            return ChannelAdapterSupport.AppendQueryParams(url, $"key={Uri.EscapeDataString(rawSecret)}");

        if (router.ResolveWebhookKey(binding, Kind) is { Length: > 0 } webhookKey)
            return ChannelAdapterSupport.AppendQueryParams(url, $"key={Uri.EscapeDataString(webhookKey)}");

        return url;
    }

    private string? ResolveOptionalSecret(ChannelBinding binding, string key)
    {
        if (binding.Metadata is not null && binding.Metadata.TryGetValue(key, out var metaVal) && !string.IsNullOrEmpty(metaVal))
            return metaVal;
        return string.IsNullOrWhiteSpace(binding.SecretRef) ? null : router.ResolveSecretByRef($"{binding.SecretRef}:{key}");
    }

    private async Task<WebhookHandleResult> HandleXmlInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> queryParams,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        var outerXml = TryParseXml(rawBody);
        if (outerXml is null)
            return ChannelAdapterSupport.ErrorResult(400, "Invalid XML payload.");

        var encrypted = outerXml.Element("Encrypt")?.Value;
        var outerToUser = outerXml.Element("ToUserName")?.Value;
        var signature = ChannelAdapterSupport.ReadParam(queryParams, headers, "msg_signature", "x-wecom-signature", "msg_signature");
        var timestamp = ChannelAdapterSupport.ReadParam(queryParams, headers, "timestamp", "timestamp");
        var nonce = ChannelAdapterSupport.ReadParam(queryParams, headers, "nonce", "nonce");
        if (string.IsNullOrWhiteSpace(encrypted)
            || string.IsNullOrWhiteSpace(signature)
            || string.IsNullOrWhiteSpace(nonce)
            || !ChannelAdapterSupport.ValidateUnixTimestamp(timestamp, router.Clock.GetUtcNow(), ChannelAdapterSupport.DefaultReplayWindowSeconds))
        {
            return ChannelAdapterSupport.ErrorResult(401, "Missing or invalid WeCom XML signature parameters.");
        }

        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        foreach (var binding in router.FindBindings(Kind, null, explicitBindingId))
        {
            var decoded = TryDecryptXmlBinding(binding, signature, timestamp!, nonce, encrypted, outerToUser, rawBody);
            if (!decoded.Authorized)
                continue;
            return await DispatchWeComMessageAsync(binding, decoded.Message, cancellationToken).ConfigureAwait(false);
        }
        return ChannelAdapterSupport.ErrorResult(401, "Invalid WeCom XML signature or decryption key.");
    }

    private async Task<WebhookHandleResult> HandleJsonInboundAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> queryParams,
        byte[] rawBody,
        CancellationToken cancellationToken)
    {
        using var doc = ChannelAdapterSupport.TryParseJson(rawBody);
        if (doc is null)
            return ChannelAdapterSupport.ErrorResult(400, "Invalid JSON payload.");

        var signature = ChannelAdapterSupport.ReadParam(queryParams, headers, "msg_signature", "x-wecom-signature", "msg_signature");
        var timestamp = ChannelAdapterSupport.ReadParam(queryParams, headers, "timestamp", "timestamp");
        var nonce = ChannelAdapterSupport.ReadParam(queryParams, headers, "nonce", "nonce");
        if (string.IsNullOrWhiteSpace(signature)
            || string.IsNullOrWhiteSpace(nonce)
            || !ChannelAdapterSupport.ValidateUnixTimestamp(timestamp, router.Clock.GetUtcNow(), ChannelAdapterSupport.DefaultReplayWindowSeconds))
        {
            return ChannelAdapterSupport.ErrorResult(401, "Missing or invalid WeCom JSON signature parameters.");
        }

        headers.TryGetValue("x-dsh-binding-id", out var explicitBindingId);
        foreach (var binding in router.FindBindings(Kind, null, explicitBindingId))
        {
            var decoded = TryVerifyJsonBinding(binding, doc.RootElement, rawBody, signature, timestamp!, nonce);
            if (!decoded.Authorized)
                continue;
            return await DispatchWeComMessageAsync(binding, decoded.Message, cancellationToken).ConfigureAwait(false);
        }
        return ChannelAdapterSupport.ErrorResult(401, "Invalid WeCom JSON signature.");
    }

    private async Task<WebhookHandleResult> DispatchWeComMessageAsync(
        ChannelBinding binding,
        WeComSignedMessage? parsed,
        CancellationToken cancellationToken)
    {
        if (parsed is not { } msg)
            return ChannelAdapterSupport.EmptyPlainTextAck();
        var chatId = msg.ChatId ?? binding.ChannelKey;
        var inbound = new ChannelInboundMessage(
            binding.BindingId,
            Kind,
            chatId,
            msg.MsgId,
            msg.SenderId,
            msg.SenderId,
            msg.Body,
            router.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            chatId,
            msg.EventType,
            ChannelAdapterSupport.VerifiedHeaders());
        return await ChannelAdapterSupport.DispatchAndFireAsync(
            router,
            inbound,
            Kind,
            msg.EventType,
            msg.Body,
            msg.MsgId,
            cancellationToken,
            static _ => ChannelAdapterSupport.EmptyPlainTextAck()).ConfigureAwait(false);
    }

    private WeComDecodeResult TryDecryptXmlBinding(
        ChannelBinding binding,
        string signature,
        string timestamp,
        string nonce,
        string encrypted,
        string? outerToUser,
        byte[] rawBody)
    {
        var creds = ResolveWeComCredentials(binding);
        if (string.IsNullOrEmpty(creds.Token) || string.IsNullOrEmpty(creds.EncodingAesKey))
            return default;
        if (!VerifyWeComSha1(creds.Token, timestamp, nonce, encrypted, signature))
            return default;
        if (TryDecryptPayload(creds.EncodingAesKey, encrypted, creds.ReceiveId) is not { } innerXmlText)
            return default;
        var inner = TryParseXml(Encoding.UTF8.GetBytes(innerXmlText));
        if (inner is null)
            return default;

        var chatId = inner.Element("ChatId")?.Value ?? inner.Element("ToUserName")?.Value ?? outerToUser;
        if (!ChannelMatchesWeCom(binding, chatId, outerToUser))
            return default;

        var msgType = inner.Element("MsgType")?.Value ?? "text";
        var content = inner.Element("Content")?.Value;
        if (!string.Equals(msgType, "text", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(content))
            return new WeComDecodeResult(Authorized: true, null);
        var sender = inner.Element("FromUserName")?.Value ?? "wecom-user";
        var msgId = inner.Element("MsgId")?.Value ?? $"wecom-sha256:{Convert.ToHexStringLower(SHA256.HashData(rawBody))}";
        return new WeComDecodeResult(Authorized: true, new WeComSignedMessage(content, chatId, sender, msgId, msgType));
    }

    private WeComDecodeResult TryVerifyJsonBinding(
        ChannelBinding binding,
        JsonElement root,
        byte[] rawBody,
        string signature,
        string timestamp,
        string nonce)
    {
        var creds = ResolveWeComCredentials(binding);
        if (string.IsNullOrEmpty(creds.Token))
            return default;

        var encrypted = ChannelAdapterSupport.GetString(root, "encrypt");
        var signedPayload = encrypted is { Length: > 0 } ? encrypted : Encoding.UTF8.GetString(rawBody);
        if (!VerifyWeComSha1(creds.Token, timestamp, nonce, signedPayload, signature))
            return default;

        var effectiveRoot = root;
        JsonDocument? decryptedDoc = null;
        if (encrypted is { Length: > 0 })
        {
            if (string.IsNullOrEmpty(creds.EncodingAesKey)
                || TryDecryptPayload(creds.EncodingAesKey, encrypted, creds.ReceiveId) is not { } plainJson)
            {
                return default;
            }
            decryptedDoc = ChannelAdapterSupport.TryParseJson(Encoding.UTF8.GetBytes(plainJson));
            if (decryptedDoc is null)
                return default;
            effectiveRoot = decryptedDoc.RootElement;
        }

        using (decryptedDoc)
            return ExtractJsonMessage(binding, effectiveRoot, rawBody);
    }

    private static WeComDecodeResult ExtractJsonMessage(ChannelBinding binding, JsonElement root, byte[] rawBody)
    {
        var chatId = ChannelAdapterSupport.GetString(root, "chatid")
            ?? ChannelAdapterSupport.GetString(root, "chatId")
            ?? ChannelAdapterSupport.GetString(root, "channel_id");
        if (!ChannelMatchesWeCom(binding, chatId, null))
            return default;

        var msgType = ChannelAdapterSupport.GetString(root, "msgtype") ?? "text";
        var body = ChannelAdapterSupport.TryNestedString(root, "text", "content") ?? ChannelAdapterSupport.GetString(root, "content");
        if (!string.Equals(msgType, "text", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(body))
            return new WeComDecodeResult(Authorized: true, null);

        var sender = ChannelAdapterSupport.TryNestedString(root, "from", "userid")
            ?? ChannelAdapterSupport.GetString(root, "userid")
            ?? ChannelAdapterSupport.GetString(root, "sender")
            ?? "wecom-user";
        var msgId = ChannelAdapterSupport.GetString(root, "msgid")
            ?? ChannelAdapterSupport.GetString(root, "msgId")
            ?? $"wecom-sha256:{Convert.ToHexStringLower(SHA256.HashData(rawBody))}";
        return new WeComDecodeResult(Authorized: true, new WeComSignedMessage(body, chatId, sender, msgId, msgType));
    }

    private static bool ChannelMatchesWeCom(ChannelBinding binding, string? innerChatId, string? outerToUser)
    {
        if (binding.ChannelKey == "*")
            return true;
        if (!string.IsNullOrWhiteSpace(innerChatId) && string.Equals(binding.ChannelKey, innerChatId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(outerToUser) && string.Equals(binding.ChannelKey, outerToUser, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string? TryDecryptPayload(string encodingAesKey, string cipherBase64, string? expectedReceiveId)
    {
        try
        {
            return DecryptWeComPayload(encodingAesKey, cipherBase64, expectedReceiveId);
        }
        catch (Exception error) when (error is FormatException or CryptographicException)
        {
            return null;
        }
    }

    private static int ValidateAndStripPkcs7(byte[] decrypted)
    {
        if (decrypted.Length == 0)
            throw new CryptographicException("Empty WeCom decrypted payload.");
        var pad = decrypted[^1];
        if (pad < 1 || pad > WeComPkcs7BlockSize || pad > decrypted.Length)
            throw new CryptographicException("Invalid WeCom PKCS#7 padding.");
        for (var i = decrypted.Length - pad; i < decrypted.Length; i++)
        {
            if (decrypted[i] != pad)
                throw new CryptographicException("Invalid WeCom PKCS#7 padding bytes.");
        }
        return decrypted.Length - pad;
    }

    private static string ExtractWeComMessage(ReadOnlySpan<byte> unpadded, string? expectedReceiveId)
    {
        if (unpadded.Length < MessageBodyOffset)
            throw new CryptographicException("WeCom decrypted payload too short.");
        var msgLen = BinaryPrimitives.ReadInt32BigEndian(unpadded.Slice(MessageLengthHeaderOffset, sizeof(int)));
        if (msgLen < 0 || MessageBodyOffset + msgLen > unpadded.Length)
            throw new CryptographicException("Invalid WeCom decrypted message length.");
        var msg = Encoding.UTF8.GetString(unpadded.Slice(MessageBodyOffset, msgLen));
        var receiveId = Encoding.UTF8.GetString(unpadded[(MessageBodyOffset + msgLen)..]);
        if (!string.IsNullOrEmpty(expectedReceiveId) && !string.Equals(receiveId, expectedReceiveId, StringComparison.Ordinal))
            throw new CryptographicException("WeCom receiveId mismatch.");
        return msg;
    }

    private static bool IsXmlPayload(byte[] rawBody)
    {
        foreach (var b in rawBody)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                continue;
            return b == (byte)'<';
        }
        return false;
    }

    private static XElement? TryParseXml(byte[] xmlBytes)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        try
        {
            using var stream = new MemoryStream(xmlBytes);
            using var reader = XmlReader.Create(stream, settings);
            return XDocument.Load(reader, LoadOptions.None).Root;
        }
        catch (XmlException)
        {
            return null;
        }
    }
}
