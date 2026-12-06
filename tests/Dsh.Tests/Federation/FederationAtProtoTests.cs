using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Federation;
using Dsh.Federation.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests.Federation;

public sealed class FederationAtProtoTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("federation-atproto");

    public void Dispose() => TempTree.Delete(_root);

    private sealed class LoopbackFederationServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private readonly Dictionary<string, XrpcListRecordsItem> _records = new(StringComparer.Ordinal);
        public List<AtProtoLabel> Labels { get; } = [];
        public DidDocument? DidDocument { get; set; }
        public WellKnownAgentDocument? AgentDocument { get; set; }
        public ActivityPubActor? RemoteActor { get; set; }
        public WebFingerResponse? WebFinger { get; set; }
        public string? HandleDid { get; set; }
        public Func<string, string, IReadOnlyDictionary<string, string>, byte[], Task<ActivityPubInboxOutcome>>? InboxHandler { get; set; }

        public string BaseUrl { get; }
        public string HostAuthority { get; }

        public LoopbackFederationServer()
        {
            var port = AllocatePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            HostAuthority = $"127.0.0.1:{port}";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _acceptTask = Task.Run(ServeLoopAsync);
        }

        private async Task ServeLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }
                _ = Task.Run(() => HandleRequestAsync(ctx));
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            var query = ctx.Request.Url?.Query ?? string.Empty;
            using var ms = new MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
            var body = ms.ToArray();

            int status = 200;
            string responseText = "{}";
            string contentType = "application/json";

            if (path == "/.well-known/did.json" || path.StartsWith("/did:plc:", StringComparison.Ordinal))
            {
                responseText = DidDocument is not null
                    ? JsonSerializer.Serialize(DidDocument, FederationPluginJsonContext.Default.DidDocument)
                    : "{}";
                status = DidDocument is not null ? 200 : 404;
            }
            else if (path == "/.well-known/agent.json")
            {
                responseText = AgentDocument is not null
                    ? JsonSerializer.Serialize(AgentDocument, FederationPluginJsonContext.Default.WellKnownAgentDocument)
                    : "{}";
                status = AgentDocument is not null ? 200 : 404;
            }
            else if (path == "/.well-known/atproto-did")
            {
                contentType = "text/plain";
                responseText = HandleDid ?? string.Empty;
                status = string.IsNullOrEmpty(HandleDid) ? 404 : 200;
            }
            else if (path == "/.well-known/webfinger")
            {
                responseText = WebFinger is not null
                    ? JsonSerializer.Serialize(WebFinger, FederationPluginJsonContext.Default.WebFingerResponse)
                    : "{}";
                status = WebFinger is not null ? 200 : 404;
            }
            else if (path == "/ap/actor")
            {
                contentType = "application/activity+json";
                responseText = RemoteActor is not null
                    ? JsonSerializer.Serialize(RemoteActor, FederationPluginJsonContext.Default.ActivityPubActor)
                    : "{}";
                status = RemoteActor is not null ? 200 : 404;
            }
            else if (path == "/ap/inbox" && ctx.Request.HttpMethod == "POST" && InboxHandler is not null)
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string? key in ctx.Request.Headers.AllKeys)
                {
                    if (key is not null)
                        headers[key] = ctx.Request.Headers[key] ?? string.Empty;
                }
                var outcome = await InboxHandler(ctx.Request.HttpMethod, path + query, headers, body).ConfigureAwait(false);
                status = outcome.Accepted ? 202 : 401;
                responseText = JsonSerializer.Serialize(new XrpcRecordRef(outcome.ActorUri, outcome.RejectionReason ?? "ok"), FederationPluginJsonContext.Default.XrpcRecordRef);
            }
            else if (path == "/xrpc/com.atproto.repo.createRecord" && ctx.Request.HttpMethod == "POST")
            {
                using var doc = JsonDocument.Parse(body);
                var repo = doc.RootElement.GetProperty("repo").GetString()!;
                var col = doc.RootElement.GetProperty("collection").GetString()!;
                var rkey = doc.RootElement.TryGetProperty("rkey", out var rk) ? rk.GetString()! : Guid.NewGuid().ToString("N");
                var recordEl = doc.RootElement.GetProperty("record").Clone();
                var uri = AgentLexicons.FormatAtUri(repo, col, rkey);
                var cid = AtProtoRepoStore.ComputeDagCborCid(body);
                _records[$"{col}/{rkey}"] = new XrpcListRecordsItem(uri, cid, recordEl);
                responseText = JsonSerializer.Serialize(new XrpcRecordRef(uri, cid), FederationPluginJsonContext.Default.XrpcRecordRef);
            }
            else if (path == "/xrpc/com.atproto.repo.listRecords")
            {
                var col = System.Web.HttpUtility.ParseQueryString(query)["collection"] ?? string.Empty;
                var items = _records.Where(p => p.Key.StartsWith($"{col}/", StringComparison.Ordinal)).Select(p => p.Value).ToList();
                responseText = JsonSerializer.Serialize(new XrpcListRecordsResponse(items), FederationPluginJsonContext.Default.XrpcListRecordsResponse);
            }
            else if (path == "/xrpc/com.atproto.label.queryLabels")
            {
                responseText = JsonSerializer.Serialize(new XrpcQueryLabelsResponse(Labels), FederationPluginJsonContext.Default.XrpcQueryLabelsResponse);
            }
            else
            {
                status = 404;
            }

            var outBytes = Encoding.UTF8.GetBytes(responseText);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = outBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(outBytes).ConfigureAwait(false);
            ctx.Response.Close();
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
    public void AtProtoRepoStore_BuildsDagCborMstAndVerifiesHybridSignedCommits()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var signingKey = HybridPqCrypto.GenerateSigningKeyPair();
        var repo = new AtProtoRepoStore("did:web:repo.example", signingKey, clock);

        var cbor1 = AtProtoRepoStore.EncodeJsonStringMapAsDagCbor(new Dictionary<string, string>
        {
            ["$type"] = AgentLexicons.AgentCardCollection,
            ["name"] = "Planner",
        });
        var cbor2 = AtProtoRepoStore.EncodeJsonStringMapAsDagCbor(new Dictionary<string, string>
        {
            ["$type"] = AgentLexicons.VerifyReceiptCollection,
            ["status"] = "passed",
        });

        var (entry1, commit1, _) = repo.PutRecord(AgentLexicons.AgentCardCollection, "planner-1", cbor1);
        Assert.StartsWith("b", entry1.RecordCid, StringComparison.Ordinal);
        Assert.True(repo.VerifyCommit(commit1, signingKey.PublicKey));

        var (_, commit2, _) = repo.PutRecord(AgentLexicons.VerifyReceiptCollection, "rcpt-1", cbor2);
        Assert.NotNull(commit2.PrevCommitCid);
        Assert.True(repo.VerifyCommit(commit2, signingKey.PublicKey));

        var decoded = AtProtoRepoStore.DecodeStringMapFromDagCbor(repo.GetRecord(AgentLexicons.AgentCardCollection, "planner-1")!.CborBytes);
        Assert.Equal("Planner", decoded["name"]);
        Assert.False(repo.VerifyCommit(commit2 with { Did = "did:web:tampered.example" }, signingKey.PublicKey));
    }

    [Fact]
    public async Task DidWebAtProtoDirectoryLabelerAndActivityPubS2s_WorkEndToEndOverLoopback()
    {
        await using var server = new LoopbackFederationServer();
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var home = new HarnessHome(_root);

        var ctx = new Context();
        ctx.SetOwn("dshHomePath", _root);
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var bus = new AgentMessageBus(ctx);

        var targetAgent = AgentId.Create("agent-federated");
        var signingKey = HybridPqCrypto.GenerateSigningKeyPair();
        var did = $"did:web:{Uri.EscapeDataString(server.HostAuthority)}";

        var options = new FederationOptions
        {
            Did = did,
            Handle = "agent.local.test",
            PdsEndpoint = server.BaseUrl,
            PlcDirectoryEndpoint = server.BaseUrl,
            LabelerEndpoints = [server.BaseUrl],
            ActivityPubActorUri = $"{server.BaseUrl}/ap/actor",
            PrivateEndpointsOnly = true,
            DefaultAgentId = targetAgent.Value,
        };

        using var httpClient = new HttpClient();
        var trustEngine = new ProgressiveTrustEngine(ctx, home, clock);
        var resolver = new DidWebResolver(
            options,
            httpClient,
            trustEngine,
            urlRewriter: raw =>
            {
                var uri = new Uri(raw);
                return new UriBuilder(uri) { Scheme = "http", Host = "127.0.0.1", Port = new Uri(server.BaseUrl).Port }.Uri;
            });

        server.DidDocument = new DidDocument(
            did,
            AlsoKnownAs: ["at://agent.local.test"],
            VerificationMethod:
            [
                new DidVerificationMethod(
                    $"{did}#pq",
                    "HybridEd25519MLDsa65VerificationKey2026",
                    did,
                    HybridSigningKey: HybridSigningPublicKeyDto.FromKey(signingKey.PublicKey)),
            ],
            Service:
            [
                new DidServiceEndpoint("#atproto_pds", "AtprotoPersonalDataServer", server.BaseUrl),
                new DidServiceEndpoint("#ap", "ActivityPubActor", $"{server.BaseUrl}/ap/actor"),
            ]);
        server.AgentDocument = new WellKnownAgentDocument(
            "card-wk",
            "WellKnown Agent",
            "Discovered via .well-known/agent.json",
            server.BaseUrl,
            ["planning"],
            did,
            targetAgent.Value,
            HybridSigningPublicKeyDto.FromKey(signingKey.PublicKey));
        server.HandleDid = did;

        var resolvedHandleDid = await resolver.ResolveHandleToDidAsync("agent.local.test", ct);
        Assert.Equal(did, resolvedHandleDid);

        var resolvedIdentity = await resolver.ResolveDidAsync(did, ct);
        Assert.Equal("agent.local.test", resolvedIdentity.Handle);
        Assert.Equal(server.BaseUrl, resolvedIdentity.PdsEndpoint);
        Assert.Equal(targetAgent, trustEngine.ResolveAgentId(ProtocolKind.DidWeb, did));
        Assert.Equal(targetAgent, trustEngine.ResolveAgentId(ProtocolKind.ActivityPub, $"{server.BaseUrl}/ap/actor"));

        var directory = new AtProtoDirectoryClient(options, httpClient, resolver, trustEngine, signingKey);
        var cardRecord = new AgentCardRecord(
            AgentLexicons.AgentCardCollection,
            "card-at-1",
            "ATProto Worker",
            "Published to PDS",
            $"{server.BaseUrl}/a2a",
            ["codegen"],
            targetAgent.Value,
            CreatedAt: clock.GetUtcNow().ToUnixTimeMilliseconds());
        var publishedRef = await directory.PublishAgentCardAsync(server.BaseUrl, did, cardRecord, "card-at-1", ct);
        Assert.StartsWith($"at://{did}/{AgentLexicons.AgentCardCollection}/card-at-1", publishedRef.Uri, StringComparison.Ordinal);

        var discoveryProvider = new AtProtoDiscoveryProvider(directory);
        var discovered = await discoveryProvider.DiscoverAsync(ct);
        Assert.Contains(discovered, c => c.CardId == "card-at-1");

        // Labeler revocation label immediately marks the DID as Revoked in ProgressiveTrustEngine.
        server.Labels.Add(new AtProtoLabel("did:web:labeler.example", $"at://{did}/{AgentLexicons.AgentCardCollection}/card-at-1", "!suspend"));
        await directory.QueryAndApplyLabelsAsync(server.BaseUrl, cancellationToken: ct);
        Assert.Equal(TrustStage.Revoked, trustEngine.GetPeer(did)?.Stage);

        // ActivityPub S2S Actor, WebFinger, and HTTP-Signature-verified Task dispatch.
        var apTrustEngine = new ProgressiveTrustEngine(new Context(), new HarnessHome(Path.Combine(_root, "ap")), clock);
        var activityPub = new ActivityPubS2sAdapter(ctx, options, httpClient, apTrustEngine, clock);
        server.RemoteActor = activityPub.BuildActorDocument(server.BaseUrl);
        server.WebFinger = activityPub.BuildWebFingerDocument("agent@127.0.0.1", server.BaseUrl);
        server.InboxHandler = (method, pathAndQuery, headers, bodyBytes) =>
            activityPub.HandleInboxRequestAsync(method, pathAndQuery, headers, bodyBytes, ct);

        var actorHref = await resolver.ResolveWebFingerActorAsync("acct:agent@127.0.0.1", server.BaseUrl, ct);
        Assert.Equal(server.RemoteActor.Id, actorHref);

        using var apResp = await activityPub.SendTaskAsync(
            new Uri($"{server.BaseUrl}/ap/inbox"),
            "task-ap-1",
            "Run Review",
            "Verify federated diff",
            targetAgent.Value,
            "corr-1",
            cancellationToken: ct);
        Assert.Equal(HttpStatusCode.Accepted, apResp.StatusCode);

        var delivered = Assert.Single(bus.PeekOffline(targetAgent));
        Assert.Equal(MessageTrustLevel.ExternalAgent, delivered.TrustLevel);
        Assert.Contains("Run Review", delivered.Body, StringComparison.Ordinal);

        // Forged HTTP Signature on inbox request must be rejected.
        var forgedOutcome = await activityPub.HandleInboxRequestAsync(
            "POST",
            "/ap/inbox",
            new Dictionary<string, string>
            {
                ["Date"] = clock.GetUtcNow().ToString("R"),
                ["Digest"] = "SHA-256=invalid",
                ["Signature"] = "keyId=\"fake\",algorithm=\"hs2019\",signature=\"AAAA\"",
            },
            Encoding.UTF8.GetBytes("{}"),
            ct);
        Assert.False(forgedOutcome.Accepted);

        using var toolReg = FederationTools.Register(ctx, resolver, directory, activityPub);
        var resolveToolOut = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("call-resolve"),
            Name = FederationTools.ResolveIdentityToolName,
            Arguments = JsonDocument.Parse($$"""{"identifier":"{{did}}"}""").RootElement,
            Signal = ct,
        });
        Assert.False(resolveToolOut.IsError);

        using (AgentTurnAttribution.Enter(new MessageAttribution(
            new MessagePrincipal(PrincipalKind.ExternalChannel, "ext-ap", "External"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task)))
        {
            var blockedPublish = await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-ext-pub"),
                Name = FederationTools.PublishRecordToolName,
                Arguments = JsonDocument.Parse($$"""{"pds_url":"{{server.BaseUrl}}","repo_did":"{{did}}","card_id":"c1","name":"n1","endpoint":"{{server.BaseUrl}}"}""").RootElement,
                Signal = ct,
            });
            Assert.True(blockedPublish.IsError);
        }
    }

    [Fact]
    public async Task DidWebAndFederationEndpoints_EnforceSsrfAndDidValidationRules()
    {
        var ct = TestContext.Current.CancellationToken;
        using var httpClient = new HttpClient();
        var publicOptions = new FederationOptions { PrivateEndpointsOnly = false };
        var publicResolver = new DidWebResolver(publicOptions, httpClient);

        // Path traversal and malformed did:web / did:plc syntax rejected.
        Assert.Throws<ArgumentException>(() => DidWebResolver.BuildDidWebUri("did:web:example.com:..:admin"));
        Assert.Throws<ArgumentException>(() => DidWebResolver.BuildDidWebUri("did:web:example.com:foo%2Fbar"));
        Assert.Throws<ArgumentException>(() => DidWebResolver.BuildDidWebUri("did:web:attacker.com%40victim.com"));
        await Assert.ThrowsAsync<ArgumentException>(() => publicResolver.ResolveDidAsync("did:plc:INVALIDUPPERCASE1234", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => publicResolver.ResolveDidAsync("did:plc:tooshort", ct));

        // SSRF protection when PrivateEndpointsOnly = false blocks private, loopback, link-local metadata, and internal hosts.
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicResolver.ResolveDidAsync("did:web:127.0.0.1", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicResolver.ResolveDidAsync("did:web:169.254.169.254", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicResolver.ResolveDidAsync("did:web:10.0.0.1", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicResolver.ResolveDidAsync("did:web:192.168.1.1", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicResolver.ResolveDidAsync("did:web:%5B%3A%3A1%5D", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicResolver.ResolveDidAsync("did:web:localhost", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicResolver.ResolveHandleToDidAsync("service.internal", ct));

        var apTrust = new ProgressiveTrustEngine(new Context(), new HarnessHome(Path.Combine(_root, "ssrf-ap")));
        var ap = new ActivityPubS2sAdapter(new Context(), publicOptions, httpClient, apTrust);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ap.SendTaskAsync(new Uri("https://169.254.169.254/latest/meta-data"), "t1", "task", "body", cancellationToken: ct));

        // PrivateEndpointsOnly = true rejects public internet endpoints and cloud link-local metadata.
        var privateResolver = new DidWebResolver(new FederationOptions { PrivateEndpointsOnly = true }, httpClient);
        await Assert.ThrowsAsync<InvalidOperationException>(() => privateResolver.ResolveDidAsync("did:web:example.com", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => privateResolver.ResolveDidAsync("did:web:169.254.169.254", ct));
    }

    [Fact]
    public async Task AtProtoRepoMstAndActivityPubHttpSignatures_EnforceCanonicalIntegrity()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var signingKey = HybridPqCrypto.GenerateSigningKeyPair();

        // DAG-CBOR canonical sorting uses UTF-8 byte length, and MST handles multi-level depth gaps deterministically.
        var cborA = AtProtoRepoStore.EncodeJsonStringMapAsDagCbor(new Dictionary<string, string>
        {
            ["bb"] = "2",
            ["a"] = "1",
            ["你好"] = "utf8",
        });
        var cborB = AtProtoRepoStore.EncodeJsonStringMapAsDagCbor(new Dictionary<string, string>
        {
            ["你好"] = "utf8",
            ["a"] = "1",
            ["bb"] = "2",
        });
        Assert.Equal(cborA, cborB);

        var repo1 = new AtProtoRepoStore("did:web:mst.example", signingKey, clock);
        var repo2 = new AtProtoRepoStore("did:web:mst.example", signingKey, clock);
        repo1.PutRecord(AgentLexicons.AgentCardCollection, "alpha", cborA);
        repo1.PutRecord(AgentLexicons.AgentCardCollection, "beta", cborB);
        var (_, c1, _) = repo1.PutRecord(AgentLexicons.AgentCardCollection, "gamma", cborA);

        repo2.PutRecord(AgentLexicons.AgentCardCollection, "gamma", cborA);
        repo2.PutRecord(AgentLexicons.AgentCardCollection, "beta", cborB);
        var (_, c2, _) = repo2.PutRecord(AgentLexicons.AgentCardCollection, "alpha", cborA);

        Assert.Equal(c1.DataRootCid, c2.DataRootCid);
        Assert.True(repo1.VerifyCommit(c1, signingKey.PublicKey));

        // ActivityPub inbox rejects missing Host, incomplete signed headers, and malformed base64 without crashing.
        var apTrust = new ProgressiveTrustEngine(new Context(), new HarnessHome(Path.Combine(_root, "ap-sig")), clock);
        using var httpClient = new HttpClient();
        var ap = new ActivityPubS2sAdapter(new Context(), new FederationOptions { PrivateEndpointsOnly = true }, httpClient, apTrust, clock);

        var bodyBytes = Encoding.UTF8.GetBytes("""{"@context":["https://www.w3.org/ns/activitystreams"],"id":"a1","type":"Offer","actor":"https://127.0.0.1/ap/actor","to":"https://127.0.0.1/ap/inbox","object":{"type":"Task","id":"t1","name":"n1","content":"hi"},"published":"2026-12-01T12:00:00Z"}""");
        var digest = $"SHA-256={Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(bodyBytes))}";
        var date = clock.GetUtcNow().ToString("R");

        var missingHost = await ap.HandleInboxRequestAsync("POST", "/ap/inbox", new Dictionary<string, string>
        {
            ["Date"] = date,
            ["Digest"] = digest,
            ["Signature"] = "keyId=\"k\",algorithm=\"hs2019\",headers=\"(request-target) host date digest\",signature=\"AAAA\"",
        }, bodyBytes, ct);
        Assert.False(missingHost.Accepted);

        var incompleteHeaders = await ap.HandleInboxRequestAsync("POST", "/ap/inbox", new Dictionary<string, string>
        {
            ["Host"] = "127.0.0.1",
            ["Date"] = date,
            ["Digest"] = digest,
            ["Signature"] = "keyId=\"k\",algorithm=\"hs2019\",headers=\"(request-target) date\",signature=\"AAAA\"",
        }, bodyBytes, ct);
        Assert.False(incompleteHeaders.Accepted);
    }
}
