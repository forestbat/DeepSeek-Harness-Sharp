using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class OAuthFoundationTests
{
    [Theory]
    [InlineData("http://127.0.0.1:1455/auth/callback?code=c1&state=s1", "c1", "s1")]
    [InlineData("https://console.anthropic.com/oauth/code/callback?code=c2&state=s2", "c2", "s2")]
    [InlineData("c3#s3", "c3", "s3")]
    [InlineData("code=c4&state=s4", "c4", "s4")]
    [InlineData("bare-code", "bare-code", null)]
    [InlineData("   ", null, null)]
    public void Pkce_ParseAuthorizationInput_ExtractsCodeAndState(string input, string? expectedCode, string? expectedState)
    {
        var (code, state) = OAuthPkce.ParseAuthorizationInput(input);
        Assert.Equal(expectedCode, code);
        Assert.Equal(expectedState, state);
    }

    [Fact]
    public void Jwt_ExtractsChatGptAccountIdAndStructuredClaims()
    {
        var header = Base64Url.EncodeToString("""{"alg":"none"}"""u8);
        var payload = Base64Url.EncodeToString(
            """{"https://api.openai.com/auth":{"chatgpt_account_id":"org_user_99"},"email":"dev@example.com","exp":1893456000}"""u8);
        var jwt = $"{header}.{payload}.sig";

        Assert.Equal("org_user_99", OAuthJwt.TryGetChatGptAccountId(jwt));
        Assert.Equal("dev@example.com", OAuthJwt.TryGetStringClaim(jwt, "email"));
        Assert.Equal(1893456000L, OAuthJwt.TryGetLongClaim(jwt, "exp"));
        Assert.Null(OAuthJwt.TryReadPayload("not-a-jwt"));
    }

    [Fact]
    public void Dpop_GeneratesRfc7638ThumbprintAndRawEs256Signature()
    {
        var key = OAuthDpop.CreateKey();
        const string sampleBearer = "dpop-sample-value";
        var proof = OAuthDpop.CreateProof(
            key,
            "post",
            "https://generativelanguage.googleapis.com/v1beta/interactions?alt=sse#frag",
            nonce: "nonce-123",
            accessToken: sampleBearer,
            issuedAt: DateTimeOffset.FromUnixTimeSeconds(1760000000),
            jti: "jti-1");

        var parts = proof.Split('.');
        Assert.Equal(3, parts.Length);

        var header = JsonDocument.Parse(Base64UrlDecode(parts[0])).RootElement;
        Assert.Equal("dpop+jwt", header.GetProperty("typ").GetString());
        Assert.Equal("ES256", header.GetProperty("alg").GetString());
        var jwk = header.GetProperty("jwk");
        Assert.Equal(key.KeyId, Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(key.PublicJwkJson))));

        var payload = JsonDocument.Parse(Base64UrlDecode(parts[1])).RootElement;
        Assert.Equal("POST", payload.GetProperty("htm").GetString());
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/interactions", payload.GetProperty("htu").GetString());
        Assert.Equal("nonce-123", payload.GetProperty("nonce").GetString());
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(sampleBearer))), payload.GetProperty("ath").GetString());

        var signature = Base64UrlDecode(parts[2]);
        Assert.Equal(64, signature.Length);

        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = Base64UrlDecode(jwk.GetProperty("x").GetString()!),
                Y = Base64UrlDecode(jwk.GetProperty("y").GetString()!),
            },
        });
        Assert.True(verifier.VerifyData(
            Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
            signature,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public async Task LoopbackOAuthServer_FallsBackFromBusyPortAndSurfacesErrorCallback()
    {
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var busyPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        await using var server = new LoopbackOAuthServer(
            preferredPort: busyPort,
            callbackPath: "/auth/callback",
            redirectHost: "localhost");
        server.Start();

        Assert.NotEqual(busyPort, server.Port);
        Assert.StartsWith($"http://localhost:{server.Port}/auth/callback", server.RedirectUri, StringComparison.Ordinal);

        var state = OAuthPkce.NewState();
        var wait = server.WaitForCallbackAsync(state, TestContext.Current.CancellationToken);
        using var http = new HttpClient();
        using var response = await http.GetAsync(
            $"http://127.0.0.1:{server.Port}/auth/callback?error=access_denied&error_description=cancelled&state={state}",
            TestContext.Current.CancellationToken);
        var callback = await wait;

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(callback);
        Assert.False(callback.IsSuccess);
        Assert.Equal("access_denied", callback.Error);
        Assert.Equal("cancelled", callback.ErrorDescription);
    }

    [Fact]
    public async Task DeviceFlow_PollsPendingAndSlowDownDeterministically()
    {
        var clock = new FakeClock(DateTimeOffset.FromUnixTimeSeconds(1760000000));
        var prompt = new OAuthDeviceCodePrompt("dev-1", "ABCD-EFGH", "https://example.test/device", null, 300, 5);
        var attempt = 0;

        var tokenTask = OAuthDeviceFlow.PollTokenAsync(
            "github-copilot",
            prompt,
            _ =>
            {
                attempt++;
                const string grantedValue = "sample-device-grant";
                HttpResponseMessage response = attempt switch
                {
                    1 => JsonResponse(HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""),
                    2 => JsonResponse(HttpStatusCode.BadRequest, """{"error":"slow_down"}"""),
                    _ => JsonResponse(HttpStatusCode.OK, $"{{\"access_token\":\"{grantedValue}\",\"token_type\":\"bearer\"}}"),
                };
                return Task.FromResult(response);
            },
            clock,
            TestContext.Current.CancellationToken);

        await clock.AdvanceWhenWaitingAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await clock.AdvanceWhenWaitingAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await clock.AdvanceWhenWaitingAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var token = await tokenTask;
        Assert.Equal("sample-device-grant", token.GetProperty("access_token").GetString());
        Assert.Equal(3, attempt);
        Assert.Throws<OAuthException>(() => OAuthDeviceFlow.ValidateEndpoint("http://untrusted.example/token", "kimi-coding"));
    }

    [Fact]
    public async Task CredentialStore_FailsClosedOnCorruptionAndProtectsUnixMode()
    {
        using var home = new AccountTempHome();
        var dir = Path.Combine(home.Root, "credentials", "oauth");
        using var store = new OAuthCredentialStore(dir);
        var cancellationToken = TestContext.Current.CancellationToken;

        await store.UpsertAccountAsync(
            "openai-codex",
            new OAuthAccountSlot("acct-1", "Work", "w@example.com", "at-secret", "rt-secret", 2000000000000L),
            cancellationToken: cancellationToken);

        var bucketPath = store.BucketPath("openai-codex");
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(bucketPath));
        else
            Assert.DoesNotContain("at-secret", Encoding.UTF8.GetString(File.ReadAllBytes(bucketPath)));

        Assert.Equal(["openai-codex"], store.ListProviders());

        await File.WriteAllTextAsync(bucketPath, "{corrupted", cancellationToken);
        Assert.Null(store.ReadBucket("openai-codex"));
        Assert.Empty(store.ListProviders());
    }

    [Fact]
    public async Task CredentialStore_DoubleCheckedLock_DeduplicatesConcurrentAndForcedRefreshes()
    {
        using var home = new AccountTempHome();
        var dir = Path.Combine(home.Root, "credentials", "oauth");
        var clock = new FixedTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1760000000));
        using var storeA = new OAuthCredentialStore(dir, timeProvider: clock);
        using var storeB = new OAuthCredentialStore(dir, timeProvider: clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        await storeA.UpsertAccountAsync(
            "anthropic",
            new OAuthAccountSlot("acct-1", "Main", null, "at-old", "rt-1", 1759999000_000L),
            cancellationToken: cancellationToken);

        var refreshCount = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OAuthAccountSlot> SlowRefresh(OAuthAccountSlot slot, CancellationToken ct)
        {
            Interlocked.Increment(ref refreshCount);
            await gate.Task.WaitAsync(ct);
            return slot with
            {
                AccessToken = "at-new",
                RefreshToken = "rt-2",
                ExpiresAtUnixMs = 1760003600_000L,
            };
        }

        var tasks = new List<Task<OAuthAccountSlot?>>();
        for (var i = 0; i < 6; i++)
        {
            var store = i % 2 == 0 ? storeA : storeB;
            tasks.Add(store.ResolveOrRefreshAsync("anthropic", SlowRefresh, cancellationToken: cancellationToken));
        }

        await Task.Delay(80, cancellationToken);
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, refreshCount);
        Assert.All(results, slot => Assert.Equal("at-new", slot!.AccessToken));

        var afterStale401 = await storeB.ResolveOrRefreshAsync(
            "anthropic",
            SlowRefresh,
            forceRefresh: true,
            failingAccessToken: "at-old",
            cancellationToken: cancellationToken);

        Assert.Equal(1, refreshCount);
        Assert.Equal("at-new", afterStale401!.AccessToken);
    }

    [Fact]
    public async Task CredentialStore_RateLimitRotation_CyclesHealthyAccountsAndRespectsCooldownExpiry()
    {
        using var home = new AccountTempHome();
        var dir = Path.Combine(home.Root, "credentials", "oauth");
        var clock = new FixedTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1760000000));
        using var store = new OAuthCredentialStore(dir, timeProvider: clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        await store.UpsertAccountAsync(
            "openai-codex",
            new OAuthAccountSlot("acct-1", "One", null, "at-1", "rt-1", 1760003600_000L),
            setActive: true,
            cancellationToken: cancellationToken);
        await store.UpsertAccountAsync(
            "openai-codex",
            new OAuthAccountSlot("acct-2", "Two", null, "at-2", "rt-2", 1760003600_000L),
            setActive: false,
            cancellationToken: cancellationToken);

        Assert.Equal("acct-1", store.SelectUsableAccount("openai-codex")!.AccountKey);

        var rotated = await store.MarkRateLimitedAndRotateAsync("openai-codex", "acct-1", TimeSpan.FromMinutes(2), cancellationToken);
        Assert.NotNull(rotated);
        Assert.Equal("acct-2", rotated.AccountKey);
        Assert.Equal("acct-2", store.SelectUsableAccount("openai-codex")!.AccountKey);

        var exhausted = await store.MarkRateLimitedAndRotateAsync("openai-codex", "acct-2", TimeSpan.FromMinutes(2), cancellationToken);
        Assert.Null(exhausted);
        Assert.Null(store.SelectUsableAccount("openai-codex"));

        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal("acct-2", store.SelectUsableAccount("openai-codex")!.AccountKey);
    }

    [Fact]
    public async Task AuthFlowService_CoordinatesPromptLoginAccountSwitchAndLogout()
    {
        using var home = new AccountTempHome();
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", home.Root);
        using var registration = new Dsh.Core.Plugin(Dsh.Core.Plugin.Core).Apply(ctx, null);
        var service = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
        var provider = new FakeOAuthProvider();
        using var providerReg = service.RegisterProvider(provider);
        var cancellationToken = TestContext.Current.CancellationToken;

        var phases = new List<OAuthFlowPhase>();
        service.Changed += id =>
        {
            if (id == "fake-oauth")
                phases.Add(service.GetSnapshot(id).Phase);
        };

        var loginTask = service.LoginAsync("fake-oauth", cancellationToken: cancellationToken);
        await provider.PromptReady.Task.WaitAsync(cancellationToken);

        var waitingSnapshot = service.GetSnapshot("fake-oauth");
        Assert.Equal(OAuthFlowPhase.WaitingManualInput, waitingSnapshot.Phase);
        Assert.Equal("https://auth.example/authorize", waitingSnapshot.AuthorizeUrl);

        await service.SubmitInputAsync("fake-oauth", "manual-code-1");
        var signedInSnapshot = await loginTask;

        Assert.Equal(OAuthFlowPhase.SignedIn, signedInSnapshot.Phase);
        Assert.Equal("acct-1", signedInSnapshot.ActiveAccountKey);
        Assert.Single(signedInSnapshot.Accounts);
        Assert.Contains(OAuthFlowPhase.WaitingBrowser, phases);
        Assert.Contains(OAuthFlowPhase.WaitingManualInput, phases);

        var resolved = await service.ResolveValidCredentialAsync("fake-oauth", cancellationToken: cancellationToken);
        Assert.Equal("tok-1", resolved!.AccessToken);

        await service.LogoutAsync("fake-oauth", cancellationToken: cancellationToken);
        var signedOutSnapshot = service.GetSnapshot("fake-oauth");
        Assert.Equal(OAuthFlowPhase.SignedOut, signedOutSnapshot.Phase);
        Assert.Empty(signedOutSnapshot.Accounts);
        Assert.Equal(["tok-1"], provider.LoggedOutTokens);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static byte[] Base64UrlDecode(string segment)
    {
        var padded = segment.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod > 0)
            padded += new string('=', 4 - mod);
        return Convert.FromBase64String(padded);
    }

    private sealed class FixedTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<(DateTimeOffset Target, TaskCompletionSource Tcs)> _waiters = [];
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var target = GetUtcNow() + dueTime;
            var waiter = new FakeTimer();
            RegisterTimerWaiter(target, callback, state);
            return waiter;
        }

        public async Task AdvanceWhenWaitingAsync(TimeSpan delta, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool hasWaiters;
                lock (_gate)
                    hasWaiters = _waiters.Count > 0;
                if (hasWaiters)
                    break;
                await Task.Yield();
            }
            List<TaskCompletionSource> due = [];
            lock (_gate)
            {
                _now += delta;
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Target <= _now)
                    {
                        due.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }
            foreach (var tcs in due)
                tcs.TrySetResult();
        }

        private void RegisterTimerWaiter(DateTimeOffset target, TimerCallback callback, object? state)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.Task.ContinueWith(_ => callback(state), TaskScheduler.Default);
            lock (_gate)
                _waiters.Add((target, tcs));
        }

        private sealed class FakeTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeOAuthProvider : IOAuthFlowProvider
    {
        private int _count;

        public TaskCompletionSource PromptReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> LoggedOutTokens { get; } = [];

        public OAuthProviderDescriptor Descriptor { get; } = new(
            "fake-oauth",
            "Fake Subscription",
            OAuthFlowKind.ManualCode,
            SupportsMultiAccount: true);

        public async Task<OAuthAccountSlot> LoginAsync(
            IOAuthFlowUi ui,
            OAuthFlowLoginRequest request,
            CancellationToken cancellationToken)
        {
            ui.ShowAuthorizationUrl("https://auth.example/authorize");
            PromptReady.TrySetResult();
            var code = await ui.PromptAsync("Enter code", cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(code))
                throw new OAuthException(OAuthFailure.Cancelled, Descriptor.ProviderId);
            var n = Interlocked.Increment(ref _count);
            return new OAuthAccountSlot(
                request.AccountKey ?? $"acct-{n}",
                request.Label ?? $"Account {n}",
                $"user{n}@example.com",
                $"tok-{n}",
                $"ref-{n}",
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
        }

        public Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
            => Task.FromResult(slot with
            {
                AccessToken = $"{slot.AccessToken}-refreshed",
                ExpiresAtUnixMs = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
            });

        public Task LogoutAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
        {
            LoggedOutTokens.Add(slot.AccessToken);
            return Task.CompletedTask;
        }
    }
}
