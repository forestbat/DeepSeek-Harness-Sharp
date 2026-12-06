using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Federation.Core;

namespace Dsh.Decentralized;

public sealed record RelayPublishResult(string RelayUrl, bool Accepted, string Message);

/** Multi-relay NIP-01 WebSocket client enforcing relay whitelist/privacy rules and verifying event signatures on read. */
public sealed class NostrRelayClient(DecentralizedOptions options, HarnessHome? home = null)
{
    private const int MaxRelayFrameBytes = 4 * 1024 * 1024;
    private readonly DecentralizedOptions _options = options ?? new DecentralizedOptions();

    public static void ValidatePublicEvent(NostrEvent nostrEvent, HarnessHome? home = null)
    {
        ArgumentNullException.ThrowIfNull(nostrEvent);
        if (nostrEvent.Kind is NostrKinds.GiftWrap or NostrKinds.Seal)
            return;

        OutboundPrivacyGuard.ValidateText(nostrEvent.Content, home);
        foreach (var tag in nostrEvent.Tags)
        {
            foreach (var item in tag)
                OutboundPrivacyGuard.ValidateText(item, home);
        }
    }

    public IReadOnlyList<string> ValidateConfiguredRelays(IEnumerable<string>? overrideRelays = null)
    {
        var candidates = overrideRelays ?? _options.Relays;
        var validated = new List<string>();
        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var normalized = ValidateRelayUrl(raw);
            if (!validated.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                validated.Add(normalized);
        }
        return validated;
    }

    public string ValidateRelayUrl(string relayUrl)
    {
        if (!Uri.TryCreate(relayUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            throw new InvalidOperationException($"Invalid relay WebSocket URL '{relayUrl}'.");
        }
        var normalized = uri.AbsoluteUri.TrimEnd('/');
        if (_options.AllowedRelays.Count > 0)
        {
            var matched = _options.AllowedRelays.Any(allowed =>
                Uri.TryCreate(allowed.Trim(), UriKind.Absolute, out var allowedUri)
                && string.Equals(allowedUri.AbsoluteUri.TrimEnd('/'), normalized, StringComparison.OrdinalIgnoreCase));
            if (!matched)
                throw new InvalidOperationException($"Relay '{normalized}' is not in AllowedRelays.");
        }
        if (_options.PrivateRelaysOnly && !IsPrivateOrExplicitlyAllowed(uri, normalized))
            throw new InvalidOperationException($"Relay '{normalized}' rejected because PrivateRelaysOnly is enabled.");
        return normalized;
    }

    public async Task<IReadOnlyList<RelayPublishResult>> PublishAsync(
        NostrEvent nostrEvent,
        IEnumerable<string>? targetRelays = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nostrEvent);
        if (!nostrEvent.VerifySignature())
            throw new InvalidOperationException("Refusing to publish Nostr event with invalid signature.");
        ValidatePublicEvent(nostrEvent, home);

        var relays = ValidateConfiguredRelays(targetRelays);
        if (relays.Count == 0)
            return [];

        var eventJson = JsonSerializer.Serialize(nostrEvent, DecentralizedJsonContext.Default.NostrEvent);
        var frame = $"[\"EVENT\",{eventJson}]";
        var results = new List<RelayPublishResult>(relays.Count);

        foreach (var relay in relays)
        {
            var result = await PublishToSingleRelayAsync(relay, nostrEvent.Id, frame, cancellationToken).ConfigureAwait(false);
            results.Add(result);
        }
        return results;
    }

    public async Task<IReadOnlyList<NostrEvent>> QueryAsync(
        NostrFilter filter,
        IEnumerable<string>? targetRelays = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var relays = ValidateConfiguredRelays(targetRelays);
        if (relays.Count == 0)
            return [];

        var subId = $"sub-{Guid.NewGuid():N}"[..16];
        var filterJson = JsonSerializer.Serialize(filter, DecentralizedJsonContext.Default.NostrFilter);
        var reqFrame = $"[\"REQ\",\"{subId}\",{filterJson}]";
        var closeFrame = $"[\"CLOSE\",\"{subId}\"]";

        var seen = new Dictionary<string, NostrEvent>(StringComparer.Ordinal);
        foreach (var relay in relays)
        {
            var events = await QuerySingleRelayAsync(relay, subId, reqFrame, closeFrame, cancellationToken).ConfigureAwait(false);
            foreach (var ev in events)
            {
                if (ev.VerifySignature())
                    seen.TryAdd(ev.Id, ev);
            }
        }
        return [.. seen.Values.OrderByDescending(ev => ev.CreatedAt)];
    }

    private async Task<RelayPublishResult> PublishToSingleRelayAsync(
        string relayUrl,
        string eventId,
        string frame,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Math.Max(500, _options.DiscoveryTimeoutMs));
        using var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(new Uri(relayUrl), timeoutCts.Token).ConfigureAwait(false);
            await SendTextAsync(socket, frame, timeoutCts.Token).ConfigureAwait(false);
            var reply = await ReceiveTextAsync(socket, timeoutCts.Token).ConfigureAwait(false);
            if (reply is null)
                return new(relayUrl, false, "Relay closed connection without OK response.");

            using var doc = JsonDocument.Parse(reply);
            if (doc.RootElement.ValueKind == JsonValueKind.Array
                && doc.RootElement.GetArrayLength() >= 4
                && doc.RootElement[0].GetString() == "OK"
                && string.Equals(doc.RootElement[1].GetString(), eventId, StringComparison.OrdinalIgnoreCase))
            {
                var ok = doc.RootElement[2].GetBoolean();
                var message = doc.RootElement[3].GetString() ?? string.Empty;
                return new(relayUrl, ok, message);
            }
            return new(relayUrl, false, "Unexpected relay response frame.");
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or JsonException)
        {
            return new(relayUrl, false, error.Message);
        }
        finally
        {
            await CloseQuietlyAsync(socket).ConfigureAwait(false);
        }
    }

    private async Task<List<NostrEvent>> QuerySingleRelayAsync(
        string relayUrl,
        string subId,
        string reqFrame,
        string closeFrame,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Math.Max(500, _options.DiscoveryTimeoutMs));
        using var socket = new ClientWebSocket();
        var collected = new List<NostrEvent>();
        try
        {
            await socket.ConnectAsync(new Uri(relayUrl), timeoutCts.Token).ConfigureAwait(false);
            await SendTextAsync(socket, reqFrame, timeoutCts.Token).ConfigureAwait(false);

            while (!timeoutCts.IsCancellationRequested)
            {
                var raw = await ReceiveTextAsync(socket, timeoutCts.Token).ConfigureAwait(false);
                if (raw is null)
                    break;
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2)
                    continue;
                var kind = doc.RootElement[0].GetString();
                if (kind == "EVENT" && doc.RootElement.GetArrayLength() >= 3 && doc.RootElement[1].GetString() == subId)
                {
                    var ev = doc.RootElement[2].Deserialize(DecentralizedJsonContext.Default.NostrEvent);
                    if (ev is not null)
                        collected.Add(ev);
                }
                else if (kind == "EOSE" && doc.RootElement[1].GetString() == subId)
                {
                    await SendTextAsync(socket, closeFrame, timeoutCts.Token).ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or JsonException)
        {
            // Return verified events collected before relay disconnect or timeout.
        }
        finally
        {
            await CloseQuietlyAsync(socket).ConfigureAwait(false);
        }
        return collected;
    }

    private bool IsPrivateOrExplicitlyAllowed(Uri uri, string normalized)
    {
        if (_options.AllowedRelays.Any(allowed =>
            Uri.TryCreate(allowed.Trim(), UriKind.Absolute, out var allowedUri)
            && string.Equals(allowedUri.AbsoluteUri.TrimEnd('/'), normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (uri.IsLoopback)
            return true;
        if (IPAddress.TryParse(uri.Host, out var ip))
            return IsPrivateIp(ip);
        return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPrivateIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip))
            return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var v6 = ip.GetAddressBytes();
            return (v6[0] & 0xFE) == 0xFC;
        }
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4)
            return false;
        if (bytes[0] == 169 && bytes[1] == 254)
            return false;
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static async Task SendTextAsync(ClientWebSocket socket, string message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (stream.Length + result.Count > MaxRelayFrameBytes)
                throw new WebSocketException("Relay response frame exceeded maximum allowed size.");
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // Ignore transport teardown races.
            }
        }
    }
}
