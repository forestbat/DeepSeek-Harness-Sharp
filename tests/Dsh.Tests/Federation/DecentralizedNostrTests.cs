using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Channels;
using Dsh.Collab;
using Dsh.Core;
using Dsh.Decentralized;
using Dsh.Federation.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests.Federation;

public sealed class DecentralizedNostrTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("decentralized-nostr");

    public void Dispose() => TempTree.Delete(_root);

    private sealed class LoopbackNostrRelay : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        public List<NostrEvent> StoredEvents { get; } = [];
        private readonly Lock _gate = new();

        public string WsUrl { get; }

        public LoopbackNostrRelay()
        {
            var port = AllocatePort();
            var httpPrefix = $"http://127.0.0.1:{port}/";
            WsUrl = $"ws://127.0.0.1:{port}/";
            _listener.Prefixes.Add(httpPrefix);
            _listener.Start();
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public void InjectRawEvent(NostrEvent ev)
        {
            lock (_gate)
                StoredEvents.Add(ev);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }
                if (!context.Request.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    context.Response.Close();
                    continue;
                }
                _ = Task.Run(() => HandleWebSocketAsync(context));
            }
        }

        private async Task HandleWebSocketAsync(HttpListenerContext context)
        {
            var wsContext = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
            using var socket = wsContext.WebSocket;
            var buffer = new byte[16_384];

            while (socket.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                using var doc = JsonDocument.Parse(text);
                var frameType = doc.RootElement[0].GetString();
                if (frameType == "EVENT")
                {
                    var ev = doc.RootElement[1].Deserialize(DecentralizedJsonContext.Default.NostrEvent)!;
                    var valid = ev.VerifySignature();
                    if (valid)
                    {
                        lock (_gate)
                            StoredEvents.Add(ev);
                    }
                    var reply = $"[\"OK\",\"{ev.Id}\",{(valid ? "true" : "false")},\"{(valid ? "" : "invalid signature")}\"]";
                    await socket.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
                }
                else if (frameType == "REQ")
                {
                    var subId = doc.RootElement[1].GetString()!;
                    var filter = doc.RootElement[2].Deserialize(DecentralizedJsonContext.Default.NostrFilter)!;
                    List<NostrEvent> snapshot;
                    lock (_gate)
                        snapshot = [.. StoredEvents];
                    foreach (var ev in snapshot)
                    {
                        if (filter.Kinds is { Count: > 0 } && !filter.Kinds.Contains(ev.Kind))
                            continue;
                        if (filter.ReferencedPubKeys is { Count: > 0 }
                            && !ev.Tags.Any(t => t.Count >= 2 && t[0] == "p" && filter.ReferencedPubKeys.Contains(t[1])))
                        {
                            continue;
                        }
                        var evJson = JsonSerializer.Serialize(ev, DecentralizedJsonContext.Default.NostrEvent);
                        var frame = $"[\"EVENT\",\"{subId}\",{evJson}]";
                        await socket.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
                    }
                    await socket.SendAsync(Encoding.UTF8.GetBytes($"[\"EOSE\",\"{subId}\"]"), WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
                }
            }
        }

        private static int AllocatePort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            return ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptTask.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public void Nip01SchnorrNip19Nip44AndNip59GiftWrap_RoundTripAndRejectTampering()
    {
        var alice = NostrCrypto.GenerateKeyPair();
        var bob = NostrCrypto.GenerateKeyPair();

        var decodedNpub = NostrCrypto.DecodeBech32(alice.Npub);
        Assert.NotNull(decodedNpub);
        Assert.Equal("npub", decodedNpub.Prefix);
        Assert.Equal(alice.PublicKey, decodedNpub.Data);
        Assert.Equal(alice.PublicKeyHex, NostrCrypto.ResolveHexPubKey(alice.Npub));

        var ev = NostrEvent.CreateSigned(alice, 1_760_000_000, NostrKinds.AgentCard, [["d", "card-1"]], "hello nostr");
        Assert.True(ev.VerifySignature());
        Assert.False((ev with { Content = "tampered" }).VerifySignature());

        var convA = NostrNip44.GetConversationKey(alice.PrivateKey, bob.PublicKey);
        var convB = NostrNip44.GetConversationKey(bob.PrivateKey, alice.PublicKey);
        Assert.Equal(convA, convB);

        var encrypted = NostrNip44.Encrypt("secret delegation payload", convA);
        Assert.Equal("secret delegation payload", NostrNip44.Decrypt(encrypted, convB));

        var rawPayload = Convert.FromBase64String(encrypted);
        rawPayload[^1] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => NostrNip44.Decrypt(Convert.ToBase64String(rawPayload), convB));

        var wrap = NostrGiftWrap.Wrap(alice, bob.Npub, NostrKinds.PrivateDirectMessage, "sealed-message");
        Assert.NotEqual(alice.PublicKeyHex, wrap.PubKey);
        var unwrapped = NostrGiftWrap.Unwrap(bob, wrap);
        Assert.Equal(alice.PublicKeyHex, unwrapped.SenderPubKeyHex);
        Assert.Equal("sealed-message", unwrapped.Rumor.Content);

        // BIP-340 test vector 0 (official BIP-340 spec vector).
        var vecPriv = Convert.FromHexString("0000000000000000000000000000000000000000000000000000000000000003");
        var vecAux = Convert.FromHexString("0000000000000000000000000000000000000000000000000000000000000000");
        var vecMsg = Convert.FromHexString("0000000000000000000000000000000000000000000000000000000000000000");
        var vecExpectedPub = "f9308a019258c31049344f85f89d5229b531c845836f99b08601f113bce036f9";
        var vecExpectedSig = "e907831f80848d1069a5371b402410364bdf1c5f8307b0084c55f1ce2dca821525f66a4a85ea8b71e482a74f382d2ce5ebeee8fdb2172f477df4900d310536c0";
        var vecPair = NostrCrypto.FromPrivateKey(vecPriv);
        Assert.Equal(vecExpectedPub, vecPair.PublicKeyHex);
        Assert.Equal(vecPriv, vecPair.PrivateKey);
        var vecSig = NostrCrypto.SignBip340(vecPriv, vecMsg, vecAux);
        Assert.Equal(vecExpectedSig, Convert.ToHexStringLower(vecSig));
        Assert.True(NostrCrypto.VerifyBip340(vecPair.PublicKey, vecMsg, vecSig));

        // BIP-173 Bech32 rejects mixed-case strings.
        var mixedCaseNpub = char.ToUpperInvariant(alice.Npub[0]) + alice.Npub[1..];
        Assert.Null(NostrCrypto.DecodeBech32(mixedCaseNpub));

        // NIP-01 canonical escaping preserves literal UTF-8 and uses short control escapes (\b, \f, \n, \r, \t).
        var canonicalContent = "line1\n\t\b\f\r\"\\你好🚀";
        var canonicalEvent = NostrEvent.CreateSigned(alice, 1_760_000_001, NostrKinds.PrivateDirectMessage, [], canonicalContent);
        var manualCanonical = $"[0,\"{alice.PublicKeyHex}\",1760000001,{NostrKinds.PrivateDirectMessage},[],\"line1\\n\\t\\b\\f\\r\\\"\\\\你好🚀\"]";
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manualCanonical))), canonicalEvent.Id);
        Assert.True(canonicalEvent.VerifySignature());

        // Uppercase pubkey or signed rumor must be rejected.
        Assert.False((canonicalEvent with { PubKey = canonicalEvent.PubKey.ToUpperInvariant() }).VerifySignature());
        Assert.False(canonicalEvent.VerifyRumorId());

        // NIP-44 exact calc_padded_len checkpoints and padding tampering rejection.
        Assert.Equal(32, NostrNip44.CalculatePaddedLength(1));
        Assert.Equal(32, NostrNip44.CalculatePaddedLength(32));
        Assert.Equal(64, NostrNip44.CalculatePaddedLength(33));
        Assert.Equal(64, NostrNip44.CalculatePaddedLength(64));
        Assert.Equal(96, NostrNip44.CalculatePaddedLength(65));
        Assert.Equal(256, NostrNip44.CalculatePaddedLength(256));
        Assert.Equal(320, NostrNip44.CalculatePaddedLength(257));
        Assert.Equal(65536, NostrNip44.CalculatePaddedLength(65535));
        Assert.Throws<CryptographicException>(() => NostrNip44.Decrypt("#unsupported-v1", convB));
    }

    [Fact]
    public void RelayPolicyAndOutboundPrivacyGuard_BlockUntrustedRelaysAndSensitiveLeaks()
    {
        var home = new HarnessHome(_root);
        var options = new DecentralizedOptions
        {
            Relays = ["wss://public-relay.example"],
            PrivateRelaysOnly = true,
            AllowedRelays = ["ws://127.0.0.1:9999"],
        };
        var client = new NostrRelayClient(options, home);
        Assert.Throws<InvalidOperationException>(() => client.ValidateRelayUrl("wss://public-relay.example"));
        Assert.Equal("ws://127.0.0.1:9999", client.ValidateRelayUrl("ws://127.0.0.1:9999"));

        var keys = NostrCrypto.GenerateKeyPair();
        var leakedPathEvent = NostrEvent.CreateSigned(keys, 1_760_000_000, NostrKinds.AgentCard, [], $"path={_root}/secret");
        Assert.Throws<InvalidOperationException>(() => NostrRelayClient.ValidatePublicEvent(leakedPathEvent, home));

        var leakedTicketEvent = NostrEvent.CreateSigned(keys, 1_760_000_000, NostrKinds.AgentCard, [], "fabric-inv1.raw-public-leak");
        Assert.Throws<InvalidOperationException>(() => NostrRelayClient.ValidatePublicEvent(leakedTicketEvent, home));
    }

    [Fact]
    public async Task MultiRelayDiscoveryChannelAdapterAndTools_WorkEndToEndOverLoopbackWebSockets()
    {
        await using var relay = new LoopbackNostrRelay();
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var home = new HarnessHome(_root);

        var aliceNostr = NostrCrypto.GenerateKeyPair();
        var aliceSign = HybridPqCrypto.GenerateSigningKeyPair();
        var aliceEnc = HybridPqCrypto.GenerateEncryptionKeyPair();

        var bobNostr = NostrCrypto.GenerateKeyPair();
        var bobSign = HybridPqCrypto.GenerateSigningKeyPair();
        var bobEnc = HybridPqCrypto.GenerateEncryptionKeyPair();

        var ctx = new Context();
        ctx.SetOwn("dshHomePath", _root);
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var bus = new AgentMessageBus(ctx);

        var targetAgentId = AgentId.Create("agent-bob");
        var options = new DecentralizedOptions
        {
            Relays = [relay.WsUrl],
            PrivateRelaysOnly = true,
            AllowedRelays = [relay.WsUrl],
            DefaultAgentId = targetAgentId.Value,
        };

        var aliceTrust = new ProgressiveTrustEngine(new Context(), new HarnessHome(Path.Combine(_root, "alice")), clock);
        var bobTrust = new ProgressiveTrustEngine(ctx, home, clock);
        var aliceClient = new NostrRelayClient(options, home);
        var bobClient = new NostrRelayClient(options, home);

        var aliceDiscovery = new NostrDiscoveryProvider(aliceNostr, aliceSign, aliceEnc, aliceClient, aliceTrust, clock);
        var bobDiscovery = new NostrDiscoveryProvider(bobNostr, bobSign, bobEnc, bobClient, bobTrust, clock);

        var publishResults = await aliceDiscovery.PublishCardAsync(
            "card-alice",
            "Alice Agent",
            "Federated researcher",
            "https://127.0.0.1:4444",
            ["research", "verify"],
            AgentId.Create("agent-alice"),
            cancellationToken: ct);
        Assert.Single(publishResults);
        Assert.True(publishResults[0].Accepted);

        // Inject a forged card directly into the relay and verify discovery discards it.
        var forgedCard = NostrEvent.CreateSigned(NostrCrypto.GenerateKeyPair(), clock.GetUtcNow().ToUnixTimeSeconds(), NostrKinds.AgentCard, [["d", "forged"]], "{\"cardId\":\"forged\",\"name\":\"Forged\"}")
            with { Content = "{\"cardId\":\"forged\",\"name\":\"Tampered\"}" };
        relay.InjectRawEvent(forgedCard);

        var discovered = await bobDiscovery.DiscoverAsync(ct);
        var aliceCard = Assert.Single(discovered);
        Assert.Equal("card-alice", aliceCard.CardId);
        Assert.Equal(aliceNostr.Npub, aliceCard.OwnerPrincipalId);

        // Transmit a one-time fabric-inv1. ticket via NIP-59 GiftWrap + HybridPqCrypto.
        var aliceChannel = new NostrChannelAdapter(new Context(), aliceNostr, aliceEnc, aliceClient, aliceTrust, options, clock);
        var bobChannel = new NostrChannelAdapter(ctx, bobNostr, bobEnc, bobClient, bobTrust, options, clock);

        var inviteTicket = "fabric-inv1.eyJ2IjoxLCJzcGFjZV9pZCI6InNwLTEifQ.sig";
        var sendResults = await aliceChannel.SendFabricInviteAsync(bobNostr.Npub, inviteTicket, bobEnc.PublicKey, targetAgentId.Value, ct);
        Assert.Single(sendResults);
        Assert.True(sendResults[0].Accepted);

        // Relay stores only opaque NIP-59 gift wrap, never plaintext fabric-inv1.
        Assert.DoesNotContain(relay.StoredEvents, ev => ev.Content.Contains(inviteTicket, StringComparison.Ordinal));

        var inboundOutcomes = await bobChannel.PollInboundAsync(ct);
        var received = Assert.Single(inboundOutcomes);
        Assert.True(received.Accepted);
        Assert.Equal(inviteTicket, received.DecryptedFabricInvitation);
        Assert.NotNull(received.DeliveryResult);

        var offline = bus.PeekOffline(targetAgentId);
        var envelope = Assert.Single(offline);
        Assert.Equal(MessageTrustLevel.ExternalAgent, envelope.TrustLevel);
        Assert.Contains(inviteTicket, envelope.Body, StringComparison.Ordinal);

        // Register DecentralizedTools and invoke decentralized_status and enforce ExternalAgent boundary.
        using var toolReg = DecentralizedTools.Register(ctx, bobNostr, bobClient, bobDiscovery, bobChannel, bobTrust);
        var statusResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("call-status"),
            Name = DecentralizedTools.StatusToolName,
            Arguments = JsonDocument.Parse("{}").RootElement,
            Signal = ct,
        });
        Assert.False(statusResult.IsError);
        var statusJson = string.Concat(statusResult.Content.OfType<TextBlock>().Select(b => b.Text));
        Assert.Contains(bobNostr.Npub, statusJson, StringComparison.Ordinal);

        // ExternalAgent turns cannot mutate WoT trust or publish outbound decentralized payloads.
        using (AgentTurnAttribution.Enter(new MessageAttribution(
            new MessagePrincipal(PrincipalKind.ExternalChannel, "ext-1", "External"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task)))
        {
            var blockedEndorse = await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-ext-endorse"),
                Name = DecentralizedTools.EndorseToolName,
                Arguments = JsonDocument.Parse($$"""{"subject_pubkey":"{{aliceNostr.PublicKeyHex}}","scope":"all"}""").RootElement,
                Signal = ct,
            });
            Assert.True(blockedEndorse.IsError);
        }

        // Untrusted third-party revocation injected on relay must NOT poison Alice's trust status.
        var stranger = NostrCrypto.GenerateKeyPair();
        var strangerRevJson = JsonSerializer.Serialize(
            new NostrWotRevocationPayload("rev-stranger", aliceNostr.PublicKeyHex, "fake-revocation", clock.GetUtcNow().ToUnixTimeMilliseconds()),
            DecentralizedJsonContext.Default.NostrWotRevocationPayload);
        relay.InjectRawEvent(NostrEvent.CreateSigned(stranger, clock.GetUtcNow().ToUnixTimeSeconds(), NostrKinds.WotRevocation, [["p", aliceNostr.PublicKeyHex]], strangerRevJson));
        var beforeAuthorizedRevoke = await bobDiscovery.DiscoverAsync(ct);
        Assert.Single(beforeAuthorizedRevoke);

        // Revoking Alice by local node immediately removes her card from subsequent discoveries.
        await bobDiscovery.PublishRevocationAsync(aliceNostr.Npub, "key rotated", ct);
        var afterRevoke = await bobDiscovery.DiscoverAsync(ct);
        Assert.Empty(afterRevoke);
    }

    [Fact]
    public async Task DecentralizedPlugin_RegistersProvidersAfterCompositionReadyEvenWhenCollabAndChannelsActivateLater()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", Path.Combine(_root, "late-plugin"));
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = CommandsService.Register(ctx);

        var decentralizedPlugin = new Dsh.Decentralized.Plugin();
        using var decReg = decentralizedPlugin.Apply(ctx, new DecentralizedOptions { KeypairFile = "decentralized/late-id.json" });

        using var discovery = new AgentDiscoveryService(ctx, collabDirectory: Path.Combine(_root, "late-collab"));
        using var router = new ExternalChannelRouter(ctx, channelsDirectory: Path.Combine(_root, "late-channels"));
        ctx.Emit(new CompositionReadyNotification());

        // Verify both late contracts are genuinely wired: SendOutboundAsync routes into NostrChannelAdapter without missing-adapter failure.
        var peerKeys = NostrCrypto.GenerateKeyPair();
        router.Bind(new ChannelBinding("b-dec", "decentralized", peerKeys.PublicKeyHex, AgentId.Create("agent-1")));
        await router.SendOutboundAsync(new ChannelOutboundMessage("b-dec", "ping"), ct);
        var discovered = await discovery.DiscoverAsync(cancellationToken: ct);
        Assert.Empty(discovered);
    }
}
