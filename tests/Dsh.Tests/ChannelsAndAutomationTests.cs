using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Channels;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests;

public sealed class ChannelsAndAutomationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Channels_HttpWebhooksVerifySignaturesWakeSuspendedAgentsAndDeliverOutbound()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);

        var ciAgentId = AgentId.Create("agent-ci");
        var slackAgentId = AgentId.Create("agent-slack");
        var discordAgentId = AgentId.Create("agent-discord");
        var watchdogAgentId = AgentId.Create("agent-watchdog");
        foreach (var id in new[] { ciAgentId, slackAgentId, discordAgentId, watchdogAgentId })
            await persistent.CreateAsync(new AgentProfileRegistration(id.Value, AgentId: id), Ct);

        await using var outboundSink = new LoopbackWebhookCapture();
        using var router = new ExternalChannelRouter(ctx);
        var githubAdapter = new WebhookChannelAdapter(router, () => new HttpClient());
        var slackAdapter = new SlackChannelAdapter(router, () => new HttpClient());
        var discordAdapter = new DiscordChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(githubAdapter);
        using var r2 = router.RegisterAdapter(slackAdapter);
        using var r3 = router.RegisterAdapter(discordAdapter);

        await using var listener = new ChannelWebhookListener(githubAdapter, slackAdapter, discordAdapter);
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);
        var baseUrl = $"http://127.0.0.1:{port}";

        router.SetSecret("gh-secret-ref", "super-github-secret");
        router.SetSecret("slack-secret-ref", "super-slack-secret");
        router.SetSecret("slack-bind:botToken", "xoxb-test-token");
        router.SetSecret("discord-secret-ref", "super-discord-secret");

        router.Bind(new ChannelBinding("gh-bind", "github", "org/repo", ciAgentId, SecretRef: "gh-secret-ref"));
        router.Bind(new ChannelBinding("slack-bind", "slack", "C12345", slackAgentId, SecretRef: "slack-secret-ref", OutboundUrl: outboundSink.UrlFor("/slack-post")));
        router.Bind(new ChannelBinding("discord-bind", "discord", "D999", discordAgentId, SecretRef: "discord-secret-ref", OutboundUrl: outboundSink.UrlFor("/discord-post")));

        router.AddTrigger(new AutomationTriggerRule(
            "ci-fail-trigger",
            "Wake watchdog on CI failure",
            "github.ci",
            "workflow_*",
            watchdogAgentId,
            "Investigate CI event {event}: {summary}"));

        using var http = new HttpClient();

        // 1. GitHub: unsigned request rejected with 401.
        var ghBody = """{"action":"completed","repository":{"full_name":"org/repo"},"sender":{"login":"octocat"},"workflow_run":{"name":"CI","conclusion":"failure"}}""";
        using (var unsignedReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/github")
        {
            Content = new StringContent(ghBody, Encoding.UTF8, "application/json"),
        })
        {
            unsignedReq.Headers.Add("X-GitHub-Event", "workflow_run");
            var unsignedResp = await http.SendAsync(unsignedReq, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unsignedResp.StatusCode);
        }

        // 2. GitHub: signed request wakes ciAgent + triggers watchdogAgent.
        var ghSig = "sha256=" + V050TestHelpers.ComputeHmacHex("super-github-secret", ghBody);
        using (var ghReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/github")
        {
            Content = new StringContent(ghBody, Encoding.UTF8, "application/json"),
        })
        {
            ghReq.Headers.Add("X-GitHub-Event", "workflow_run");
            ghReq.Headers.Add("X-GitHub-Delivery", "deliv-100");
            ghReq.Headers.Add("X-Hub-Signature-256", ghSig);
            var ghResp = await http.SendAsync(ghReq, Ct);
            Assert.Equal(HttpStatusCode.OK, ghResp.StatusCode);
        }

        Assert.Contains(ciAgentId, persistent.WokenAgents);
        Assert.Contains(watchdogAgentId, persistent.WokenAgents);

        // 3. Slack: url_verification + signed event_callback + outbound HTTP reply.
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var slackChallengeBody = """{"type":"url_verification","challenge":"challenge-xyz"}""";
        var slackChallengeSig = "v0=" + V050TestHelpers.ComputeHmacHex("super-slack-secret", $"v0:{ts}:{slackChallengeBody}");
        using (var challengeReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/slack")
        {
            Content = new StringContent(slackChallengeBody, Encoding.UTF8, "application/json"),
        })
        {
            challengeReq.Headers.Add("X-Slack-Request-Timestamp", ts);
            challengeReq.Headers.Add("X-Slack-Signature", slackChallengeSig);
            var challengeResp = await http.SendAsync(challengeReq, Ct);
            Assert.Equal(HttpStatusCode.OK, challengeResp.StatusCode);
            var challengeJson = await challengeResp.Content.ReadAsStringAsync(Ct);
            Assert.Contains("challenge-xyz", challengeJson);
        }

        var slackEventBody = """{"type":"event_callback","event_id":"Ev001","event":{"type":"app_mention","user":"U777","text":"deploy status?","channel":"C12345","ts":"1700000.100"}}""";
        var slackEventSig = "v0=" + V050TestHelpers.ComputeHmacHex("super-slack-secret", $"v0:{ts}:{slackEventBody}");
        using (var eventReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/slack")
        {
            Content = new StringContent(slackEventBody, Encoding.UTF8, "application/json"),
        })
        {
            eventReq.Headers.Add("X-Slack-Request-Timestamp", ts);
            eventReq.Headers.Add("X-Slack-Signature", slackEventSig);
            var eventResp = await http.SendAsync(eventReq, Ct);
            Assert.Equal(HttpStatusCode.OK, eventResp.StatusCode);
        }

        var slackEnvelope = bus.SentEnvelopes.First(e => e.TargetAgentId == slackAgentId);
        Assert.Equal(PrincipalKind.ExternalChannel, slackEnvelope.Sender.Kind);
        Assert.Equal(MessageTrustLevel.ExternalAgent, slackEnvelope.TrustLevel);
        Assert.Contains(slackAgentId, persistent.WokenAgents);

        // Agent completes turn -> ExternalChannelRouter automatically posts outbound Slack HTTP reply.
        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-slack-done",
            slackAgentId,
            null,
            AgentRuntimeEventKind.TurnCompleted,
            "Deploy is green",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            slackEnvelope.CorrelationId,
            "Deploy v0.5.0 succeeded on all nodes."), Ct);

        (string Path, string? Authorization, string Body) slackOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out slackOutbound), Ct);
        Assert.False(string.IsNullOrEmpty(slackOutbound.Path));
        Assert.Equal("/slack-post", slackOutbound.Path);
        Assert.Equal("Bearer xoxb-test-token", slackOutbound.Authorization);
        Assert.Contains("C12345", slackOutbound.Body);
        Assert.Contains("1700000.100", slackOutbound.Body);
        Assert.Contains("Deploy v0.5.0 succeeded on all nodes.", slackOutbound.Body);

        // 4. Slack stale timestamp (>300s) rejected with 401.
        var staleTs = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds().ToString();
        var staleSig = "v0=" + V050TestHelpers.ComputeHmacHex("super-slack-secret", $"v0:{staleTs}:{slackEventBody}");
        using (var staleReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/slack")
        {
            Content = new StringContent(slackEventBody, Encoding.UTF8, "application/json"),
        })
        {
            staleReq.Headers.Add("X-Slack-Request-Timestamp", staleTs);
            staleReq.Headers.Add("X-Slack-Signature", staleSig);
            var staleResp = await http.SendAsync(staleReq, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, staleResp.StatusCode);
        }

        // Duplicate Slack event_id is deduplicated.
        var dupResult = await router.DispatchInboundAsync(new ChannelInboundMessage(
            "slack-bind",
            "slack",
            "C12345",
            "Ev001",
            "U777",
            "U777",
            "deploy status?",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), Ct);
        Assert.Equal(AgentDeliveryStatus.Deduplicated, dupResult.Status);

        // 5. Discord: authenticate before PING, require timestamp, reject X-Webhook-Token, support Ed25519 and HMAC-SHA256.
        var (discordPub, discordPriv) = Ed25519.KeyPairFromSeed(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        router.SetSecret("discord-ed-ref", Convert.ToHexStringLower(discordPub));
        router.Bind(new ChannelBinding("discord-ed-bind", "discord", "D998", discordAgentId, SecretRef: "discord-ed-ref", OutboundUrl: outboundSink.UrlFor("/discord-post")));

        var unauthPingResp = await http.PostAsync(
            $"{baseUrl}/webhooks/discord",
            new StringContent("""{"type":1}""", Encoding.UTF8, "application/json"),
            Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthPingResp.StatusCode);

        var discordTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var pingBody = """{"type":1}""";
        var edPingSig = Convert.ToHexStringLower(Ed25519.Sign(discordPriv, Encoding.UTF8.GetBytes(discordTs + pingBody)));
        using (var edPingReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent(pingBody, Encoding.UTF8, "application/json"),
        })
        {
            edPingReq.Headers.Add("X-Signature-Timestamp", discordTs);
            edPingReq.Headers.Add("X-Signature-Ed25519", edPingSig);
            var edPingResp = await http.SendAsync(edPingReq, Ct);
            Assert.Equal(HttpStatusCode.OK, edPingResp.StatusCode);
            Assert.Contains("\"type\":1", await edPingResp.Content.ReadAsStringAsync(Ct));
        }

        using (var staticTokenReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent("""{"id":"dmsg-0","channel_id":"D999","content":"unauth","author":{"id":"du1","username":"bob"}}""", Encoding.UTF8, "application/json"),
        })
        {
            staticTokenReq.Headers.Add("X-Webhook-Token", "super-discord-secret");
            var staticTokenResp = await http.SendAsync(staticTokenReq, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, staticTokenResp.StatusCode);
        }

        var discordBody = """{"id":"dmsg-1","channel_id":"D999","content":"ping agent","author":{"id":"du1","username":"bob"}}""";
        var discordHmacSig = "sha256=" + V050TestHelpers.ComputeHmacHex("super-discord-secret", discordBody);
        using (var missingTsReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent(discordBody, Encoding.UTF8, "application/json"),
        })
        {
            missingTsReq.Headers.Add("X-Hub-Signature-256", discordHmacSig);
            var missingTsResp = await http.SendAsync(missingTsReq, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, missingTsResp.StatusCode);
        }

        using var discordReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent(discordBody, Encoding.UTF8, "application/json"),
        };
        discordReq.Headers.Add("X-Signature-Timestamp", discordTs);
        discordReq.Headers.Add("X-Hub-Signature-256", discordHmacSig);
        var discordResp = await http.SendAsync(discordReq, Ct);
        Assert.Equal(HttpStatusCode.OK, discordResp.StatusCode);
        Assert.Contains(discordAgentId, persistent.WokenAgents);

        var edMsgBody = """{"id":"dmsg-ed-1","channel_id":"D998","content":"ed25519 msg","author":{"id":"du2","username":"alice"}}""";
        var edMsgSig = Convert.ToHexStringLower(Ed25519.Sign(discordPriv, Encoding.UTF8.GetBytes(discordTs + edMsgBody)));
        using (var edMsgReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent(edMsgBody, Encoding.UTF8, "application/json"),
        })
        {
            edMsgReq.Headers.Add("X-Signature-Timestamp", discordTs);
            edMsgReq.Headers.Add("X-Signature-Ed25519", edMsgSig);
            var edMsgResp = await http.SendAsync(edMsgReq, Ct);
            Assert.Equal(HttpStatusCode.OK, edMsgResp.StatusCode);
        }

        var discordEnvelope = bus.SentEnvelopes.First(e => e.TargetAgentId == discordAgentId && e.Body == "ping agent");
        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-discord-done",
            discordAgentId,
            null,
            AgentRuntimeEventKind.TurnCompleted,
            "Pong",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            discordEnvelope.CorrelationId,
            "Hello Discord!"), Ct);

        (string Path, string? Authorization, string Body) discordOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out discordOutbound), Ct);
        Assert.False(string.IsNullOrEmpty(discordOutbound.Path));
        Assert.Equal("/discord-post", discordOutbound.Path);
        Assert.Contains("Hello Discord!", discordOutbound.Body);

        // 6. AutomationTriggerEngine subscribes to TurnFailed runtime events and wakes bound agent.
        await persistent.SuspendAsync(watchdogAgentId, Ct);
        persistent.WokenAgents.Clear();
        router.AddTrigger(new AutomationTriggerRule(
            "agent-fail-trigger",
            "Wake watchdog on agent turn failure",
            "agent",
            "turn.failed",
            watchdogAgentId,
            "Recover failed turn: {summary}"));
        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-turn-fail-1",
            discordAgentId,
            null,
            AgentRuntimeEventKind.TurnFailed,
            "Tool execution timed out",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), Ct);
        await V050TestHelpers.WaitUntilAsync(() => persistent.WokenAgents.Contains(watchdogAgentId), Ct);
        Assert.Contains(watchdogAgentId, persistent.WokenAgents);
    }

    [Fact]
    public async Task ToolsAndCommands_RegisterAndExecuteForChannels()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var commands = CommandsService.Register(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        _ = new TestAgentMessageBus(ctx, persistent);

        var handle = await agents.Create(new CreateAgentOptions(SessionId.Create("main-session")), Ct);
        using var ownership = handle.Dispose;

        using var router = new ExternalChannelRouter(ctx);
        var gh = new WebhookChannelAdapter(router, () => new HttpClient());
        var sl = new SlackChannelAdapter(router, () => new HttpClient());
        var dc = new DiscordChannelAdapter(router, () => new HttpClient());
        using var listener = new ChannelWebhookListener(gh, sl, dc);

        using var channelToolsReg = ChannelTools.Apply(ctx, router);
        using var channelCmdReg = ChannelCommands.Apply(ctx, router, listener);

        // Verify progressive disclosure on all 4 tools and absence of plaintext secret parameter on channel_bind.
        foreach (var toolName in new[] { ChannelTools.ChannelBindTool, ChannelTools.ChannelSendTool, ChannelTools.TriggerAddTool, ChannelTools.TriggerListTool })
        {
            var toolDef = tools.Get(toolName);
            Assert.NotNull(toolDef);
            Assert.Equal("channels", toolDef.Disclosure?.Group);
            Assert.False(toolDef.Disclosure?.DefaultVisible);
        }
        var bindProperties = tools.Get(ChannelTools.ChannelBindTool)!.Parameters["properties"]!.AsObject();
        Assert.False(bindProperties.ContainsKey("secret"));
        Assert.True(bindProperties.ContainsKey("secret_ref"));

        var bindResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-bind"),
            Name = ChannelTools.ChannelBindTool,
            Arguments = JsonDocument.Parse("""{"action":"bind","binding_id":"tool-bind","adapter_kind":"github","channel_key":"org/tool-repo","target_agent_id":"agent-tools","secret_ref":"gh-tool-ref"}""").RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        Assert.IsType<ToolExecutionResult.Success>(bindResult);
        Assert.Equal("gh-tool-ref", Assert.Single(router.ListBindings()).SecretRef);

        var triggerAddResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-trigger-add"),
            Name = ChannelTools.TriggerAddTool,
            Arguments = JsonDocument.Parse("""{"rule_id":"tool-trg","name":"Tool Trigger","source_kind":"github","event_pattern":"push","target_agent_id":"agent-tools","prompt_template":"Handle {event}: {summary}"}""").RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        Assert.IsType<ToolExecutionResult.Success>(triggerAddResult);

        var triggerListResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-trigger-list"),
            Name = ChannelTools.TriggerListTool,
            Arguments = JsonDocument.Parse("""{"source_kind":"github"}""").RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        var triggerListSuccess = Assert.IsType<ToolExecutionResult.Success>(triggerListResult);
        Assert.Single(triggerListSuccess.Value.GetProperty("triggers").EnumerateArray());

        var channelListCmd = await commands.Execute(handle.Agent, "/channel list", Ct);
        Assert.NotNull(channelListCmd);
        var channelListSuccess = Assert.IsType<CommandResult.Success>(channelListCmd.Result);
        Assert.Contains("tool-bind", channelListSuccess.Text);

        var channelCmd = await commands.Execute(handle.Agent, "/channel listener status", Ct);
        Assert.NotNull(channelCmd);
        Assert.IsType<CommandResult.Success>(channelCmd.Result);

        // Also verify plugin entrypoint, ConfigType == ChannelsPluginConfig, and all 6 registered adapters.
        using var pluginHome = new TempHome();
        var pluginCtx = pluginHome.CreateContext();
        _ = new SessionStore(pluginCtx);
        _ = new SystemPrompt(pluginCtx, new SystemPromptConfig());
        _ = new ToolRuntime(pluginCtx);
        _ = CommandsService.Register(pluginCtx);
        var channelsPlugin = new Dsh.Channels.Plugin("@deepseek-ai/dsh-channels");
        Assert.Equal(typeof(ChannelsPluginConfig), ((IDshPlugin)channelsPlugin).ConfigType);
        var bindWarnings = new List<string>();
        var boundConfig = PluginConfigBinding.Bind(
            typeof(ChannelsPluginConfig),
            new Dictionary<string, object?>
            {
                ["listenHost"] = "127.0.0.1",
                ["secrets"] = new Dictionary<string, object?> { ["feishu-ref"] = "fs-secret" },
                ["feishuBotToken"] = "fs-bot",
                ["dingTalkBotToken"] = "dt-bot",
                ["weComWebhookKey"] = "wc-key",
            },
            bindWarnings.Add);
        Assert.Empty(bindWarnings);

        var applied = await channelsPlugin.ApplyAsync(pluginCtx, boundConfig, Ct);
        await using var appliedDisposable = Assert.IsAssignableFrom<IAsyncDisposable>(applied);
        var pluginRouter = pluginCtx.Get<IExternalChannelRouter>(IExternalChannelRouter.ServiceName, false);
        Assert.NotNull(pluginRouter);
        Assert.Equal(["dingtalk", "discord", "feishu", "github", "slack", "wecom"], pluginRouter.ListAdapterKinds());
        Assert.Equal(["feishu-ref"], pluginRouter.ListSecretRefs());
        Assert.NotNull(pluginCtx.Get<ChannelWebhookListener>("channelWebhookListener", false));
    }

    [Fact]
    public async Task WebhookListener_RequiresAuthForNonLoopbackEnforcesTokenAndRejectsOversizedBody()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        _ = new TestAgentMessageBus(ctx, persistent);
        using var router = new ExternalChannelRouter(ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());

        await using var unauthedListener = new ChannelWebhookListener(github, slack, discord);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            unauthedListener.StartListenerAsync(0, "0.0.0.0", Ct));

        await using var listener = new ChannelWebhookListener(github, slack, discord, authToken: "secret-webhook-token");
        var port = await listener.StartListenerAsync(0, "127.0.0.1", Ct);
        Assert.True(port > 0);

        using var http = new HttpClient { BaseAddress = listener.BaseUri };
        var missingAuth = await http.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, missingAuth.StatusCode);

        using var wrongReq = new HttpRequestMessage(HttpMethod.Get, "/health");
        wrongReq.Headers.TryAddWithoutValidation("Authorization", "Bearer wrong-token");
        var wrongAuth = await http.SendAsync(wrongReq, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongAuth.StatusCode);

        using var bearerReq = new HttpRequestMessage(HttpMethod.Get, "/health");
        bearerReq.Headers.TryAddWithoutValidation("Authorization", "Bearer secret-webhook-token");
        var bearerOk = await http.SendAsync(bearerReq, Ct);
        Assert.Equal(HttpStatusCode.OK, bearerOk.StatusCode);

        using var headerReq = new HttpRequestMessage(HttpMethod.Get, "/health");
        headerReq.Headers.TryAddWithoutValidation("X-Webhook-Auth", "secret-webhook-token");
        var headerOk = await http.SendAsync(headerReq, Ct);
        Assert.Equal(HttpStatusCode.OK, headerOk.StatusCode);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
        await using (var tcpStream = tcp.GetStream())
        {
            var rawHead = Encoding.ASCII.GetBytes(
                $"POST /webhooks/github HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer secret-webhook-token\r\nContent-Length: {(2 * 1024 * 1024) + 64}\r\n\r\n");
            await tcpStream.WriteAsync(rawHead, Ct);
            await tcpStream.FlushAsync(Ct);
            using var responseReader = new StreamReader(tcpStream, Encoding.ASCII);
            var statusLine = await responseReader.ReadLineAsync(Ct);
            Assert.NotNull(statusLine);
            Assert.Contains("413", statusLine);
        }

        await listener.StopAsync();
        Assert.False(listener.IsListening);
    }

    [Fact]
    public async Task GitHubAndDiscordAdapters_ValidateHeadersSchemaTimestampAndDeterministicDedup()
    {
        using var home = new TempHome();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        _ = new TestAgentMessageBus(ctx, persistent);
        using var router = new ExternalChannelRouter(ctx, clock);
        await using var outboundSink = new LoopbackWebhookCapture();

        var agentId = AgentId.Create("agent-adapters");
        await persistent.CreateAsync(new AgentProfileRegistration(agentId.Value, AgentId: agentId), Ct);

        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());

        router.Bind(new ChannelBinding(
            "gh-bind",
            WebhookChannelAdapter.Kind,
            "org/repo",
            agentId,
            OutboundUrl: outboundSink.UrlFor("/gh-outbound"),
            SecretRef: "gh-secret"));
        router.SetSecret("gh-secret", "gh-secret-val");

        router.Bind(new ChannelBinding(
            "dc-bind",
            DiscordChannelAdapter.Kind,
            "chan-1",
            agentId,
            SecretRef: "dc-secret"));
        router.SetSecret("dc-secret", "dc-secret-val");

        // GitHub outbound uses { "body": ... }.
        var ghBinding = Assert.Single(router.FindBindings(WebhookChannelAdapter.Kind, "org/repo", "gh-bind"));
        await github.SendAsync(ghBinding, new ChannelOutboundMessage("gh-bind", WebhookChannelAdapter.Kind, "org/repo", "Issue comment body"), Ct);
        Assert.True(outboundSink.Received.TryDequeue(out var ghOutbound));
        Assert.Equal("/gh-outbound", ghOutbound.Path);
        Assert.Contains("\"body\"", ghOutbound.Body);
        Assert.DoesNotContain("\"content\"", ghOutbound.Body);

        // Missing x-github-event returns 400.
        var missingEventResult = await github.HandleInboundAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Encoding.UTF8.GetBytes("""{"repository":{"full_name":"org/repo"}}"""),
            Ct);
        Assert.Equal(400, missingEventResult.StatusCode);

        // Stale x-signature-timestamp on Discord returns 401.
        var dcPayload = Encoding.UTF8.GetBytes("""{"channel_id":"chan-1","content":"hello without id"}""");
        var dcSig = "sha256=" + V050TestHelpers.ComputeHmacHex("dc-secret-val", Encoding.UTF8.GetString(dcPayload));
        var staleTimestamp = (clock.GetUtcNow().ToUnixTimeSeconds() - 600).ToString();
        var staleDiscordResult = await discord.HandleInboundAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-hub-signature-256"] = dcSig,
                ["x-signature-timestamp"] = staleTimestamp,
            },
            dcPayload,
            Ct);
        Assert.Equal(401, staleDiscordResult.StatusCode);

        // Fresh Discord payload without "id" deduplicates on identical replay.
        var freshHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-hub-signature-256"] = dcSig,
            ["x-signature-timestamp"] = clock.GetUtcNow().ToUnixTimeSeconds().ToString(),
        };
        var firstDiscord = await discord.HandleInboundAsync(freshHeaders, dcPayload, Ct);
        Assert.Equal(200, firstDiscord.StatusCode);
        var replayDiscord = await discord.HandleInboundAsync(freshHeaders, dcPayload, Ct);
        Assert.Equal(200, replayDiscord.StatusCode);
        Assert.Contains(nameof(AgentDeliveryStatus.Deduplicated), replayDiscord.JsonBody);
    }

    [Fact]
    public async Task P11_AutomationTriggerEngine_QueueOverflow_TracksAndLogsDroppedEvents()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);
        using var router = new ExternalChannelRouter(ctx);

        var watchdog = await persistent.CreateAsync(new AgentProfileRegistration("overflow-watchdog"), Ct);
        router.AddTrigger(new AutomationTriggerRule(
            "overflow-rule",
            "Overflow trigger",
            "agent",
            "turn.failed",
            watchdog.AgentId,
            "{summary}"));

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.OnSendGate = _ =>
        {
            firstEntered.TrySetResult();
            return releaseWorker.Task;
        };

        using var engine = new AutomationTriggerEngine(ctx, router);
        engine.EnsureSubscribed(bus);

        var sourceAgent = AgentId.Create("overflow-source");
        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-gate-0",
            sourceAgent,
            null,
            AgentRuntimeEventKind.TurnFailed,
            "gate trigger",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), Ct);
        await firstEntered.Task.WaitAsync(Ct);

        for (var i = 1; i <= 600; i++)
        {
            await bus.PublishEventAsync(new AgentRuntimeEvent(
                $"evt-flood-{i}",
                sourceAgent,
                null,
                AgentRuntimeEventKind.TurnFailed,
                $"flood-{i}",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), Ct);
        }

        releaseWorker.TrySetResult();

        Assert.True(engine.DroppedEventCount >= 80, $"Expected at least 80 dropped events, saw {engine.DroppedEventCount}");
        Assert.Contains(ctx.Root.Logger.Buffer, message =>
            message.Text.Contains("Automation trigger event queue overflow", StringComparison.Ordinal));
    }

    [Fact]
    public async Task F13_F23_F24_F25_F34_ChannelsRouterAdaptersAndIpv6Listener_WorkEndToEnd()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);

        var agentA = AgentId.Create("agent-a");
        var agentB = AgentId.Create("agent-b");
        var agentWatch = AgentId.Create("agent-watch");
        await persistent.CreateAsync(new AgentProfileRegistration("A", AgentId: agentA), Ct);
        await persistent.CreateAsync(new AgentProfileRegistration("B", AgentId: agentB), Ct);
        await persistent.CreateAsync(new AgentProfileRegistration("Watch", AgentId: agentWatch), Ct);

        using var router = new ExternalChannelRouter(ctx);
        var outboundPosts = new ConcurrentQueue<ChannelOutboundMessage>();
        var githubAdapter = new WebhookChannelAdapter(router, () => new HttpClient());
        var slackAdapter = new SlackChannelAdapter(router, () => new HttpClient());
        var discordAdapter = new DiscordChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(githubAdapter);
        using var r2 = router.RegisterAdapter(new RecordingSlackAdapter(outboundPosts));
        using var r3 = router.RegisterAdapter(discordAdapter);

        router.SetSecret("shared-secret", "top-secret-value");
        router.Bind(new ChannelBinding("slack-a", "slack", "C_A", agentA, SecretRef: "shared-secret", OutboundUrl: "https://slack.example.invalid/post"));
        router.Bind(new ChannelBinding("slack-b", "slack", "C_B", agentB, SecretRef: "shared-secret", OutboundUrl: "https://slack.example.invalid/post"));
        router.Bind(new ChannelBinding("gh-a", "github", "org/repo-a", agentA, SecretRef: "shared-secret"));
        router.AddTrigger(new AutomationTriggerRule("trig-gh", "GH", "github", "push", agentWatch, "Push: {summary}"));

        // Explicit bindingId must still match adapterKind and channelKey.
        Assert.Empty(router.FindBindings("github", "org/repo-a", "slack-a"));
        Assert.Empty(router.FindBindings("slack", "C_B", "slack-a"));
        var mismatchedDispatch = await router.DispatchInboundAsync(new ChannelInboundMessage(
            "slack-a", "slack", "C_B", "m-mismatch", "u1", "u1", "hi", 1000), Ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, mismatchedDispatch.Status);

        // Signed Slack event for channel C_B claiming X-Dsh-Binding-Id: slack-a must get 401.
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var crossChannelBody = """{"type":"event_callback","event_id":"EvCross1","event":{"type":"message","channel":"C_B","user":"U1","text":"hi","ts":"1700.1"}}""";
        var crossSig = "v0=" + V050TestHelpers.ComputeHmacHex("top-secret-value", $"v0:{ts}:{crossChannelBody}");
        var crossRes = await slackAdapter.HandleInboundAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-slack-request-timestamp"] = ts,
                ["x-slack-signature"] = crossSig,
                ["x-dsh-binding-id"] = "slack-a",
            },
            Encoding.UTF8.GetBytes(crossChannelBody),
            Ct);
        Assert.Equal(401, crossRes.StatusCode);

        // GitHub retry with same X-GitHub-Delivery fires trigger only once.
        var ghBody = """{"repository":{"full_name":"org/repo-a"},"sender":{"login":"octo"},"head_commit":{"message":"fix"}}""";
        var ghSig = "sha256=" + V050TestHelpers.ComputeHmacHex("top-secret-value", ghBody);
        var ghHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-github-event"] = "push",
            ["x-github-delivery"] = "deliv-f23",
            ["x-hub-signature-256"] = ghSig,
        };
        var firstGh = await githubAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
        Assert.Equal(200, firstGh.StatusCode);
        Assert.Contains("\"triggersFired\":1", firstGh.JsonBody, StringComparison.Ordinal);

        var triggerEnvelope = bus.SentEnvelopes.Last(e => e.TargetAgentId == agentWatch);
        Assert.Equal("trigger:trig-gh:deliv-f23", triggerEnvelope.IdempotencyKey);

        var countBeforeRetry = bus.SentEnvelopes.Count;
        var retryGh = await githubAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
        Assert.Equal(200, retryGh.StatusCode);
        Assert.Contains("\"status\":\"Deduplicated\"", retryGh.JsonBody, StringComparison.Ordinal);
        Assert.Contains("\"triggersFired\":0", retryGh.JsonBody, StringComparison.Ordinal);
        Assert.Equal(countBeforeRetry, bus.SentEnvelopes.Count);

        // Cancelled/rejected bus delivery must not persist dedup, allowing legitimate retry.
        bus.NextException = new OperationCanceledException("simulated cancel");
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            router.DispatchInboundAsync(new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "first try", 1000, "thread-f24"), Ct));
        bus.NextStatus = AgentDeliveryStatus.Rejected;
        var rejectedAttempt = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "second try", 1000, "thread-f24"),
            Ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, rejectedAttempt.Status);
        bus.NextStatus = null;

        var acceptedRetry = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "third try", 1000, "thread-f24"),
            Ct);
        Assert.Equal(AgentDeliveryStatus.DeliveredLive, acceptedRetry.Status);

        var dupAfterAccept = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "fourth try", 1000, "thread-f24"),
            Ct);
        Assert.Equal(AgentDeliveryStatus.Deduplicated, dupAfterAccept.Status);

        // Two distinct messages in the same Slack thread each get their own automatic reply.
        var msg1 = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvThread1", "U1", "U1", "q1", 1000, "1700.77"),
            Ct);
        var msg2 = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvThread2", "U1", "U1", "q2", 1000, "1700.77"),
            Ct);
        var env1 = bus.SentEnvelopes.Last(e => e.EnvelopeId == msg1.EnvelopeId);
        var env2 = bus.SentEnvelopes.Last(e => e.EnvelopeId == msg2.EnvelopeId);
        Assert.NotEqual(env1.CorrelationId, env2.CorrelationId);

        await bus.PublishEventAsync(new AgentRuntimeEvent("e1", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d1", 1001, env1.CorrelationId, "reply 1"), Ct);
        await bus.PublishEventAsync(new AgentRuntimeEvent("e2", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d2", 1002, env2.CorrelationId, "reply 2"), Ct);

        await V050TestHelpers.WaitUntilAsync(() => outboundPosts.Count >= 2, Ct);
        Assert.Equal(2, outboundPosts.Count);
        Assert.Contains(outboundPosts, item => item.Body == "reply 1" && item.ThreadId == "1700.77");
        Assert.Contains(outboundPosts, item => item.Body == "reply 2" && item.ThreadId == "1700.77");

        // IPv6 listener constructs valid bracketed BaseUri and serves /health.
        if (Socket.OSSupportsIPv6)
        {
            await using var listener = new ChannelWebhookListener(githubAdapter, slackAdapter, discordAdapter);
            var v6Port = await listener.StartListenerAsync(0, "::1", Ct);
            Assert.True(v6Port > 0);
            Assert.True(listener.IsListening);
            Assert.Equal($"http://[::1]:{v6Port}/", listener.BaseUri?.ToString());
            using var http = new HttpClient();
            var health = await http.GetAsync($"{listener.BaseUri}health", Ct);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
    }

    [Fact]
    public async Task R2_F7_ChannelReplySafety_DropsStalePendingOnRebindDisableUnbindAndRequiresConcreteSlackChannel()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var bus = new TestAgentMessageBus(ctx);
        using var router = new ExternalChannelRouter(ctx);

        var posted = new ConcurrentQueue<(string ChannelKey, ChannelOutboundMessage Message)>();
        HttpClient CreateHttpClient() => new(new StubHttpHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync(Ct);
            using var doc = JsonDocument.Parse(body);
            var ch = doc.RootElement.GetProperty("channel").GetString() ?? "";
            posted.Enqueue((ch, new ChannelOutboundMessage("slack-wild", doc.RootElement.GetProperty("text").GetString() ?? "",
                doc.RootElement.TryGetProperty("thread_ts", out var th) ? th.GetString() : null)));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var slackAdapter = new SlackChannelAdapter(router, CreateHttpClient);
        using var reg = router.RegisterAdapter(slackAdapter);
        var agentA = AgentId.Create("agent-a");
        var agentB = AgentId.Create("agent-b");

        // Wildcard Slack binding routes reply to the concrete inbound ChannelKey.
        router.Bind(new ChannelBinding("slack-wild", "slack", "*", agentA, OutboundUrl: "https://slack.example.invalid/post"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.SendOutboundAsync(new ChannelOutboundMessage("slack-wild", "direct wildcard"), Ct));

        var d1 = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_CONCRETE", "m1", "u1", "U1", "hello", 1000, "t1"), Ct);
        var corr1 = bus.SentEnvelopes.Last(e => e.EnvelopeId == d1.EnvelopeId).CorrelationId!;
        await bus.PublishEventAsync(new AgentRuntimeEvent("e1", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d", 1001, corr1, "reply concrete"), Ct);
        await V050TestHelpers.WaitUntilAsync(() => !posted.IsEmpty, Ct);
        Assert.Single(posted);
        Assert.Equal("C_CONCRETE", posted.TryDequeue(out var firstPost) ? firstPost.ChannelKey : null);

        // Rebinding drops prior pending reply routes.
        var d2 = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_OLD", "m2", "u1", "U1", "hello 2", 1002, "t2"), Ct);
        var corr2 = bus.SentEnvelopes.Last(e => e.EnvelopeId == d2.EnvelopeId).CorrelationId!;
        router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post"));
        await bus.PublishEventAsync(new AgentRuntimeEvent("e2", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d", 1003, corr2, "stale"), Ct);
        await Task.Delay(50, Ct);
        Assert.Empty(posted);

        // Disabling blocks both SendOutboundAsync and pending reply forwarding.
        var d3 = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_NEW", "m3", "u1", "U1", "hello 3", 1004, "t3"), Ct);
        var corr3 = bus.SentEnvelopes.Last(e => e.EnvelopeId == d3.EnvelopeId).CorrelationId!;
        router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post", Enabled: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.SendOutboundAsync(new ChannelOutboundMessage("slack-wild", "blocked", ChannelKey: "C_NEW"), Ct));
        await bus.PublishEventAsync(new AgentRuntimeEvent("e3", agentB, null, AgentRuntimeEventKind.TurnCompleted, "d", 1005, corr3, "disabled"), Ct);
        await Task.Delay(50, Ct);
        Assert.Empty(posted);

        // Unbinding drops pending reply routes.
        router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post", Enabled: true));
        var d4 = await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_NEW", "m4", "u1", "U1", "hello 4", 1006, "t4"), Ct);
        var corr4 = bus.SentEnvelopes.Last(e => e.EnvelopeId == d4.EnvelopeId).CorrelationId!;
        Assert.True(router.Unbind("slack-wild"));
        await bus.PublishEventAsync(new AgentRuntimeEvent("e4", agentB, null, AgentRuntimeEventKind.TurnCompleted, "d", 1007, corr4, "unbound"), Ct);
        await Task.Delay(50, Ct);
        Assert.Empty(posted);
    }

    [Fact]
    public async Task R2_F27_ConcurrentDuplicateWebhookJoinsFailure_AndGitHubPartialTriggerRetriesCleanly()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var bus = new TestAgentMessageBus(ctx);
        using var router = new ExternalChannelRouter(ctx);

        var agentMain = AgentId.Create("agent-main");
        var agentT1 = AgentId.Create("agent-t1");
        var agentT2 = AgentId.Create("agent-t2");
        router.SetSecret("wh-sec", "secret-val");
        router.Bind(new ChannelBinding("gh-b", "github", "org/repo", agentMain, SecretRef: "wh-sec"));
        router.Bind(new ChannelBinding("sl-b", "slack", "C1", agentMain, SecretRef: "wh-sec"));
        router.Bind(new ChannelBinding("dc-b", "discord", "D1", agentMain, SecretRef: "wh-sec"));

        // 1. Concurrent Slack duplicate joins leader's Rejected outcome and returns 503 (never false 200).
        var slackAdapter = new SlackChannelAdapter(router, () => new HttpClient());
        var discordAdapter = new DiscordChannelAdapter(router, () => new HttpClient());
        var ghAdapter = new WebhookChannelAdapter(router, () => new HttpClient());

        var ts = router.Clock.GetUtcNow().ToUnixTimeSeconds().ToString();
        var slackBody = """{"type":"event_callback","event_id":"EvJoinFail","event":{"type":"message","channel":"C1","user":"U1","text":"hi","ts":"1.1"}}""";
        var slackSig = "v0=" + V050TestHelpers.ComputeHmacHex("secret-val", $"v0:{ts}:{slackBody}");
        var slackHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-slack-request-timestamp"] = ts,
            ["x-slack-signature"] = slackSig,
        };

        bus.DeliveryGate = new TaskCompletionSource<AgentDeliveryStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaderTask = slackAdapter.HandleInboundAsync(slackHeaders, Encoding.UTF8.GetBytes(slackBody), Ct);
        await bus.GateEntered.Task.WaitAsync(Ct);
        var followerTask = slackAdapter.HandleInboundAsync(slackHeaders, Encoding.UTF8.GetBytes(slackBody), Ct);

        bus.DeliveryGate.SetResult(AgentDeliveryStatus.Rejected);
        var leaderRes = await leaderTask;
        var followerRes = await followerTask;
        Assert.Equal(503, leaderRes.StatusCode);
        Assert.Equal(503, followerRes.StatusCode);

        // Discord rejects static X-Webhook-Token and returns 503 on Rejected when signed properly.
        bus.DeliveryGate = null;
        bus.DefaultStatus = AgentDeliveryStatus.Rejected;
        var dcRejectPayload = """{"id":"dc-1","channel_id":"D1","content":"hi","author":{"id":"u1","username":"u1"}}""";
        var unauthDiscordRes = await discordAdapter.HandleInboundAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-webhook-token"] = "secret-val" },
            Encoding.UTF8.GetBytes(dcRejectPayload),
            Ct);
        Assert.Equal(401, unauthDiscordRes.StatusCode);

        var dcSig = "sha256=" + V050TestHelpers.ComputeHmacHex("secret-val", dcRejectPayload);
        var discordRes = await discordAdapter.HandleInboundAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-signature-timestamp"] = ts,
                ["x-hub-signature-256"] = dcSig,
            },
            Encoding.UTF8.GetBytes(dcRejectPayload),
            Ct);
        Assert.Equal(503, discordRes.StatusCode);

        // 2. GitHub partial trigger failure returns 503, and retry resumes only the failed trigger.
        bus.DefaultStatus = AgentDeliveryStatus.DeliveredLive;
        router.AddTrigger(new AutomationTriggerRule("t1", "T1", "github", "push", agentT1, "T1: {summary}"));
        router.AddTrigger(new AutomationTriggerRule("t2", "T2", "github", "push", agentT2, "T2: {summary}"));
        bus.RejectTarget = agentT2;

        var ghBody = """{"repository":{"full_name":"org/repo"},"sender":{"login":"octo"},"head_commit":{"message":"fix"}}""";
        var ghSig = "sha256=" + V050TestHelpers.ComputeHmacHex("secret-val", ghBody);
        var ghHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-github-event"] = "push",
            ["x-github-delivery"] = "deliv-partial-1",
            ["x-hub-signature-256"] = ghSig,
        };

        var firstGh = await ghAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
        Assert.Equal(503, firstGh.StatusCode);
        Assert.Equal(1, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentT1));
        Assert.Equal(0, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentT2));

        // Clear rejection on t2 and retry with same delivery ID: main delivery & t1 dedup, t2 fires.
        bus.RejectTarget = null;
        var retryGh = await ghAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
        Assert.Equal(200, retryGh.StatusCode);
        Assert.Contains("\"triggersFired\":1", retryGh.JsonBody, StringComparison.Ordinal);
        Assert.Equal(1, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentMain));
        Assert.Equal(1, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentT1));
        Assert.Equal(1, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentT2));
    }

    [Fact]
    public async Task R2_F28_PersistenceOrdering_ChannelMutationsNeverRevertOnDisk()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();

        using var router = new ExternalChannelRouter(ctx);
        var agent = AgentId.Create("agent-order");
        for (var round = 0; round < 15; round++)
        {
            var tBind = Task.Run(() => router.Bind(new ChannelBinding("b-race", "slack", $"C_{round}", agent)), Ct);
            var tUnbind = Task.Run(() => router.Unbind("b-race"), Ct);
            await Task.WhenAll(tBind, tUnbind);

            router.Bind(new ChannelBinding("b-race", "slack", $"C_FINAL_{round}", agent, Enabled: false));
            var reloadCtx = home.CreateContext();
            using var reloaded = new ExternalChannelRouter(reloadCtx);
            var persisted = Assert.Single(reloaded.ListBindings(), b => b.BindingId == "b-race");
            Assert.False(persisted.Enabled);
            Assert.Equal($"C_FINAL_{round}", persisted.ChannelKey);
        }
    }

    [Fact]
    public async Task SlackAndDiscord_FilterSelfLoopsAndEmptyEventsAndFireAutomationTriggers()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);
        await using var router = new ExternalChannelRouter(ctx);

        var targetAgent = AgentId.Create("agent-target");
        var slackWatchdog = AgentId.Create("agent-slack-watch");
        var discordWatchdog = AgentId.Create("agent-discord-watch");
        foreach (var id in new[] { targetAgent, slackWatchdog, discordWatchdog })
            await persistent.CreateAsync(new AgentProfileRegistration(id.Value, AgentId: id), Ct);

        router.SetSecret("sl-sec", "slack-secret");
        router.SetSecret("dc-sec", "discord-secret");
        router.Bind(new ChannelBinding("sl-b", "slack", "C100", targetAgent, SecretRef: "sl-sec"));
        router.Bind(new ChannelBinding("dc-b", "discord", "D100", targetAgent, SecretRef: "dc-sec"));
        router.AddTrigger(new AutomationTriggerRule("sl-trig", "Slack Mention", "slack", "app_mention", slackWatchdog, "Slack: {summary}"));
        router.AddTrigger(new AutomationTriggerRule("dc-trig", "Discord Msg", "discord", "message", discordWatchdog, "Discord: {summary}"));

        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        var ts = router.Clock.GetUtcNow().ToUnixTimeSeconds().ToString();

        var ignoredPayloads = new[]
        {
            """{"type":"event_callback","event_id":"EvBot1","event":{"type":"message","channel":"C100","bot_id":"B123","text":"echo","ts":"1.1"}}""",
            """{"type":"event_callback","event_id":"EvBot2","event":{"type":"message","channel":"C100","subtype":"bot_message","user":"U1","text":"echo","ts":"1.2"}}""",
            """{"type":"event_callback","event_id":"EvReact","event":{"type":"reaction_added","channel":"C100","user":"U1","ts":"1.3"}}""",
            """{"type":"event_callback","event_id":"EvEmpty","event":{"type":"message","channel":"C100","user":"U1","text":"   ","ts":"1.4"}}""",
        };
        foreach (var body in ignoredPayloads)
        {
            var res = await slack.HandleInboundAsync(SlackHeaders("slack-secret", ts, body), Encoding.UTF8.GetBytes(body), Ct);
            Assert.Equal(200, res.StatusCode);
            Assert.Contains("\"status\":\"ignored\"", res.JsonBody, StringComparison.Ordinal);
        }
        Assert.Empty(bus.SentEnvelopes);

        var mentionBody = """{"type":"event_callback","event_id":"EvReal1","event":{"type":"app_mention","channel":"C100","user":"U42","text":"check build","ts":"2.1"}}""";
        var mentionRes = await slack.HandleInboundAsync(SlackHeaders("slack-secret", ts, mentionBody), Encoding.UTF8.GetBytes(mentionBody), Ct);
        Assert.Equal(200, mentionRes.StatusCode);
        Assert.Contains("\"triggersFired\":1", mentionRes.JsonBody, StringComparison.Ordinal);
        Assert.Contains(slackWatchdog, persistent.WokenAgents);

        var discordBody = """{"id":"dc-msg-1","channel_id":"D100","content":"hello discord","author":{"id":"du1","username":"alice"}}""";
        var discordHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-signature-timestamp"] = ts,
            ["x-hub-signature-256"] = "sha256=" + V050TestHelpers.ComputeHmacHex("discord-secret", discordBody),
        };
        var discordRes = await discord.HandleInboundAsync(discordHeaders, Encoding.UTF8.GetBytes(discordBody), Ct);
        Assert.Equal(200, discordRes.StatusCode);
        Assert.Contains("\"triggersFired\":1", discordRes.JsonBody, StringComparison.Ordinal);
        Assert.Contains(discordWatchdog, persistent.WokenAgents);
    }

    [Fact]
    public async Task FeishuAdapter_VerifiesChallengeDecryptsEnvelopesFiltersBotsAndSignsOutbound()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);

        var feishuAgent = AgentId.Create("agent-feishu");
        var larkAgent = AgentId.Create("agent-lark");
        var triggerAgent = AgentId.Create("agent-feishu-trig");
        foreach (var id in new[] { feishuAgent, larkAgent, triggerAgent })
            await persistent.CreateAsync(new AgentProfileRegistration(id.Value, AgentId: id), Ct);

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        var feishu = new FeishuChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(feishu);

        await using var listener = new ChannelWebhookListener(github, slack, discord, feishu: feishu);
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);
        var baseUrl = $"http://127.0.0.1:{port}";

        router.SetSecret("feishu-sec", "feishu-secret-key");
        router.SetSecret("feishu:botToken", "tenant-feishu-token");
        router.SetSecret("lark-sec", "lark-verif-token");
        router.SetSecret("lark-sec:encryptKey", "lark-aes-encrypt-key");

        router.Bind(new ChannelBinding("fs-bind", "feishu", "oc_chat1", feishuAgent, SecretRef: "feishu-sec", OutboundUrl: outboundSink.UrlFor("/feishu-out")));
        router.Bind(new ChannelBinding("lk-bind", "lark", "oc_lark1", larkAgent, SecretRef: "lark-sec", OutboundUrl: outboundSink.UrlFor("/lark-out")));
        router.AddTrigger(new AutomationTriggerRule("fs-trig", "Feishu Msg", "feishu", "*", triggerAgent, "Feishu: {summary}"));

        using var http = new HttpClient();

        // 1. url_verification without auth returns 401.
        var challengeJson = """{"type":"url_verification","challenge":"ch-123","token":"wrong-token"}""";
        var unauthChallenge = await http.PostAsync($"{baseUrl}/webhooks/feishu", new StringContent(challengeJson, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthChallenge.StatusCode);

        // 2. url_verification with valid X-Lark-Signature succeeds.
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var larkSig = ComputeLarkSignature(ts, "nonce-1", "feishu-secret-key", challengeJson);
        using (var sigChallengeReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/feishu")
        {
            Content = new StringContent(challengeJson, Encoding.UTF8, "application/json"),
        })
        {
            sigChallengeReq.Headers.Add("X-Lark-Request-Timestamp", ts);
            sigChallengeReq.Headers.Add("X-Lark-Request-Nonce", "nonce-1");
            sigChallengeReq.Headers.Add("X-Lark-Signature", larkSig);
            var okResp = await http.SendAsync(sigChallengeReq, Ct);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.Contains("ch-123", await okResp.Content.ReadAsStringAsync(Ct));
        }

        // 3. Verification token succeeds with fresh timestamp and fails with stale timestamp.
        var tokenChallenge = """{"type":"url_verification","challenge":"ch-tok","token":"feishu-secret-key"}""";
        var okTokenResp = await http.PostAsync($"{baseUrl}/webhooks/feishu", new StringContent(tokenChallenge, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, okTokenResp.StatusCode);
        Assert.Contains("ch-tok", await okTokenResp.Content.ReadAsStringAsync(Ct));

        var staleTs = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds().ToString();
        using (var staleTokenReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/feishu")
        {
            Content = new StringContent(tokenChallenge, Encoding.UTF8, "application/json"),
        })
        {
            staleTokenReq.Headers.Add("X-Lark-Request-Timestamp", staleTs);
            var staleTokenResp = await http.SendAsync(staleTokenReq, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, staleTokenResp.StatusCode);
        }

        // 4. Schema 2.0 im.message.receive_v1 wakes agent and emits signed outbound JSON.
        var schema2Body = """{"schema":"2.0","header":{"event_id":"ev-fs-1","event_type":"im.message.receive_v1","token":"feishu-secret-key"},"event":{"sender":{"sender_type":"user","sender_id":{"open_id":"ou_user1"}},"message":{"message_id":"om_1","chat_id":"oc_chat1","root_id":"om_root1","message_type":"text","content":"{\"text\":\"run status\"}"}}}""";
        var schema2Sig = ComputeLarkSignature(ts, "nonce-2", "feishu-secret-key", schema2Body);
        using (var msgReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/feishu")
        {
            Content = new StringContent(schema2Body, Encoding.UTF8, "application/json"),
        })
        {
            msgReq.Headers.Add("X-Lark-Request-Timestamp", ts);
            msgReq.Headers.Add("X-Lark-Request-Nonce", "nonce-2");
            msgReq.Headers.Add("X-Lark-Signature", schema2Sig);
            var msgResp = await http.SendAsync(msgReq, Ct);
            Assert.Equal(HttpStatusCode.OK, msgResp.StatusCode);
            Assert.Contains("\"triggersFired\":1", await msgResp.Content.ReadAsStringAsync(Ct));
        }

        var fsEnvelope = bus.SentEnvelopes.First(e => e.TargetAgentId == feishuAgent);
        Assert.Equal("run status", fsEnvelope.Body);
        Assert.Contains(feishuAgent, persistent.WokenAgents);
        Assert.Contains(triggerAgent, persistent.WokenAgents);

        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-fs-done",
            feishuAgent,
            null,
            AgentRuntimeEventKind.TurnCompleted,
            "Feishu reply",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            fsEnvelope.CorrelationId,
            "All checks passed."), Ct);

        (string Path, string? Authorization, string Body) fsOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out fsOutbound), Ct);
        Assert.Equal("/feishu-out", fsOutbound.Path);
        Assert.Equal("Bearer tenant-feishu-token", fsOutbound.Authorization);
        Assert.NotNull(fsOutbound.Body);
        using (var outDoc = JsonDocument.Parse(fsOutbound.Body!))
        {
            Assert.Equal("text", outDoc.RootElement.GetProperty("msg_type").GetString());
            Assert.Equal("All checks passed.", outDoc.RootElement.GetProperty("content").GetProperty("text").GetString());
            var outTs = outDoc.RootElement.GetProperty("timestamp").GetString()!;
            var outSign = outDoc.RootElement.GetProperty("sign").GetString()!;
            Assert.Equal(FeishuChannelAdapter.ComputeOutboundSign("feishu-secret-key", outTs), outSign);
        }

        // 5. Encrypted envelope over /webhooks/lark decrypts AES-256-CBC and dispatches; app/bot and image are ignored.
        var larkInner = """{"schema":"2.0","header":{"event_id":"ev-lk-1","event_type":"im.message.receive_v1","token":"lark-verif-token"},"event":{"sender":{"sender_type":"user","sender_id":{"open_id":"ou_lk1"}},"message":{"message_id":"om_lk1","chat_id":"oc_lark1","message_type":"text","content":"{\"text\":\"encrypted hello\"}"}}}""";
        var encPayload = JsonSerializer.Serialize(new { encrypt = EncryptFeishu("lark-aes-encrypt-key", larkInner) });
        var encResp = await http.PostAsync($"{baseUrl}/webhooks/lark", new StringContent(encPayload, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, encResp.StatusCode);
        Assert.Contains(bus.SentEnvelopes, e => e.TargetAgentId == larkAgent && e.Body == "encrypted hello");

        var sentCountBeforeIgnores = bus.SentEnvelopes.Count;
        var botBody = """{"schema":"2.0","header":{"event_id":"ev-bot","event_type":"im.message.receive_v1","token":"feishu-secret-key"},"event":{"sender":{"sender_type":"app","sender_id":{"open_id":"ou_app"}},"message":{"message_id":"om_bot","chat_id":"oc_chat1","message_type":"text","content":"{\"text\":\"self\"}"}}}""";
        var imageBody = """{"schema":"2.0","header":{"event_id":"ev-img","event_type":"im.message.receive_v1","token":"feishu-secret-key"},"event":{"sender":{"sender_type":"user","sender_id":{"open_id":"ou_u"}},"message":{"message_id":"om_img","chat_id":"oc_chat1","message_type":"image","content":"{}"}}}""";
        foreach (var ignoredBody in new[] { botBody, imageBody })
        {
            var resp = await http.PostAsync($"{baseUrl}/webhooks/feishu", new StringContent(ignoredBody, Encoding.UTF8, "application/json"), Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("\"status\":\"ignored\"", await resp.Content.ReadAsStringAsync(Ct));
        }
        Assert.Equal(sentCountBeforeIgnores, bus.SentEnvelopes.Count);
    }

    [Fact]
    public async Task DingTalkAdapter_VerifiesTimestampAndHmacSignAndSignsOutboundUrl()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);

        var dtAgent = AgentId.Create("agent-dingtalk");
        var dtWatch = AgentId.Create("agent-dt-watch");
        await persistent.CreateAsync(new AgentProfileRegistration(dtAgent.Value, AgentId: dtAgent), Ct);
        await persistent.CreateAsync(new AgentProfileRegistration(dtWatch.Value, AgentId: dtWatch), Ct);

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        var dingtalk = new DingTalkChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(dingtalk);

        await using var listener = new ChannelWebhookListener(github, slack, discord, dingtalk: dingtalk);
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);
        var baseUrl = $"http://127.0.0.1:{port}";

        const string secret = "SEC-dingtalk-secret";
        router.SetSecret("dt-sec", secret);
        router.SetSecret("dingtalk:botToken", "dt-bot-token");
        router.Bind(new ChannelBinding("dt-bind", "dingtalk", "conv-1", dtAgent, SecretRef: "dt-sec", OutboundUrl: outboundSink.UrlFor("/dt-out?access_token=abc")));
        router.AddTrigger(new AutomationTriggerRule("dt-trig", "DT Trigger", "dingtalk", "text", dtWatch, "DT: {summary}"));

        using var http = new HttpClient();
        var inboundBody = """{"conversationId":"conv-1","msgId":"dt-m1","senderStaffId":"staff-1","senderNick":"Zhang","msgtype":"text","text":{"content":"build status?"}}""";

        // Missing or stale timestamp (> 3,600,000 ms) or bad sign returns 401.
        var unauthResp = await http.PostAsync($"{baseUrl}/webhooks/dingtalk", new StringContent(inboundBody, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        var staleMs = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds().ToString();
        using (var staleReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/dingtalk")
        {
            Content = new StringContent(inboundBody, Encoding.UTF8, "application/json"),
        })
        {
            staleReq.Headers.Add("timestamp", staleMs);
            staleReq.Headers.Add("sign", DingTalkChannelAdapter.ComputeSign(secret, staleMs));
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(staleReq, Ct)).StatusCode);
        }

        // Valid request wakes agent, fires trigger, and signs outbound query params.
        var freshMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        using (var okReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/dingtalk")
        {
            Content = new StringContent(inboundBody, Encoding.UTF8, "application/json"),
        })
        {
            okReq.Headers.Add("timestamp", freshMs);
            okReq.Headers.Add("sign", DingTalkChannelAdapter.ComputeSign(secret, freshMs));
            var okResp = await http.SendAsync(okReq, Ct);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.Contains("\"triggersFired\":1", await okResp.Content.ReadAsStringAsync(Ct));
        }
        Assert.Contains(dtAgent, persistent.WokenAgents);
        Assert.Contains(dtWatch, persistent.WokenAgents);

        var dtEnvelope = bus.SentEnvelopes.First(e => e.TargetAgentId == dtAgent);
        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-dt-done",
            dtAgent,
            null,
            AgentRuntimeEventKind.TurnCompleted,
            "DT reply",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            dtEnvelope.CorrelationId,
            "DingTalk reply ok"), Ct);

        (string Path, string? Authorization, string Body) dtOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out dtOutbound), Ct);
        Assert.Equal("Bearer dt-bot-token", dtOutbound.Authorization);
        Assert.Contains("timestamp=", dtOutbound.Path);
        Assert.Contains("sign=", dtOutbound.Path);
        var query = dtOutbound.Path!.Split('?', 2)[1]
            .Split('&')
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        Assert.True(DingTalkChannelAdapter.VerifySignature(secret, query["timestamp"], query["sign"], DateTimeOffset.UtcNow));
        using var dtOutDoc = JsonDocument.Parse(dtOutbound.Body!);
        Assert.Equal("text", dtOutDoc.RootElement.GetProperty("msgtype").GetString());
        Assert.Equal("DingTalk reply ok", dtOutDoc.RootElement.GetProperty("text").GetProperty("content").GetString());
    }

    [Fact]
    public async Task WeComAdapter_VerifiesGetEchoStrDecryptsXmlAndSignedJsonAndSendsOutbound()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);

        var wcAgent = AgentId.Create("agent-wecom");
        var wcWatch = AgentId.Create("agent-wc-watch");
        await persistent.CreateAsync(new AgentProfileRegistration(wcAgent.Value, AgentId: wcAgent), Ct);
        await persistent.CreateAsync(new AgentProfileRegistration(wcWatch.Value, AgentId: wcWatch), Ct);

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        var wecom = new WeComChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(wecom);

        await using var listener = new ChannelWebhookListener(github, slack, discord, wecom: wecom);
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);
        var baseUrl = $"http://127.0.0.1:{port}";

        const string wecomToken = "wecom-token-1";
        var rawAesKeyBytes = Enumerable.Range(10, 32).Select(i => (byte)i).ToArray();
        var encodingAesKey = Convert.ToBase64String(rawAesKeyBytes).TrimEnd('=');
        const string receiveId = "corp-1";
        router.SetSecret("wc-sec", $"{wecomToken}:{encodingAesKey}:{receiveId}");
        router.SetSecret("wc-webhook-raw", "raw-robot-key");

        router.Bind(new ChannelBinding("wc-bind", "wecom", "wc-chat-1", wcAgent, SecretRef: "wc-sec", OutboundUrl: outboundSink.UrlFor("/wc-out")));
        router.Bind(new ChannelBinding("wc-bot-bind", "wecom", "wc-bot-room", wcAgent, SecretRef: "wc-webhook-raw", OutboundUrl: outboundSink.UrlFor("/wc-robot")));
        router.AddTrigger(new AutomationTriggerRule("wc-trig", "WeCom Trigger", "wecom", "*", wcWatch, "WeCom: {summary}"));

        using var http = new HttpClient();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        const string nonce = "nonce-wc";

        // 1. GET /webhooks/wecom verifies SHA1 and decrypts 32-byte PKCS#7 padded echostr to plain text.
        var echoCipher = EncryptWeCom(encodingAesKey, "echo-hello-wecom", receiveId);
        var echoSig = ComputeWeComSha1(wecomToken, ts, nonce, echoCipher);
        var echoResp = await http.GetAsync(
            $"{baseUrl}/webhooks/wecom?msg_signature={Uri.EscapeDataString(echoSig)}&timestamp={ts}&nonce={nonce}&echostr={Uri.EscapeDataString(echoCipher)}",
            Ct);
        Assert.Equal(HttpStatusCode.OK, echoResp.StatusCode);
        Assert.Equal("text/plain", echoResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("echo-hello-wecom", await echoResp.Content.ReadAsStringAsync(Ct));

        var badEchoResp = await http.GetAsync(
            $"{baseUrl}/webhooks/wecom?msg_signature=0000000000000000000000000000000000000000&timestamp={ts}&nonce={nonce}&echostr={Uri.EscapeDataString(echoCipher)}",
            Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, badEchoResp.StatusCode);

        // 2. POST /webhooks/wecom encrypted XML decrypts message, wakes agent, fires trigger, and sends outbound text.
        var innerXml = "<xml><ToUserName><![CDATA[corp-1]]></ToUserName><FromUserName><![CDATA[wc-user1]]></FromUserName><MsgType><![CDATA[text]]></MsgType><Content><![CDATA[hello wecom]]></Content><MsgId>wc-msg-1</MsgId><ChatId><![CDATA[wc-chat-1]]></ChatId></xml>";
        var encryptedXmlCipher = EncryptWeCom(encodingAesKey, innerXml, receiveId);
        var outerXml = $"<xml><ToUserName><![CDATA[corp-1]]></ToUserName><Encrypt><![CDATA[{encryptedXmlCipher}]]></Encrypt></xml>";
        var xmlSig = ComputeWeComSha1(wecomToken, ts, nonce, encryptedXmlCipher);
        var xmlResp = await http.PostAsync(
            $"{baseUrl}/webhooks/wecom?msg_signature={Uri.EscapeDataString(xmlSig)}&timestamp={ts}&nonce={nonce}",
            new StringContent(outerXml, Encoding.UTF8, "application/xml"),
            Ct);
        Assert.Equal(HttpStatusCode.OK, xmlResp.StatusCode);
        Assert.Contains("\"triggersFired\":1", await xmlResp.Content.ReadAsStringAsync(Ct));
        Assert.Contains(wcAgent, persistent.WokenAgents);
        Assert.Contains(wcWatch, persistent.WokenAgents);

        var wcEnvelope = bus.SentEnvelopes.First(e => e.TargetAgentId == wcAgent && e.Body == "hello wecom");
        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-wc-done",
            wcAgent,
            null,
            AgentRuntimeEventKind.TurnCompleted,
            "WeCom reply",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            wcEnvelope.CorrelationId,
            "Reply from agent"), Ct);

        (string Path, string? Authorization, string Body) wcOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out wcOutbound), Ct);
        Assert.Equal("/wc-out", wcOutbound.Path);
        Assert.Contains("Reply from agent", wcOutbound.Body);

        // Outbound with raw webhook key secret appends ?key=... when URL lacks key=.
        await router.SendOutboundAsync(new ChannelOutboundMessage("wc-bot-bind", "Alert"), Ct);
        (string Path, string? Authorization, string Body) botOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out botOutbound), Ct);
        Assert.Equal("/wc-robot?key=raw-robot-key", botOutbound.Path);
        Assert.Contains("Alert", botOutbound.Body);

        // 3. Unsigned JSON rejected with 401; signed JSON accepted.
        var jsonMsg = """{"chatid":"wc-chat-1","msgid":"wc-json-1","msgtype":"text","from":{"userid":"wc-u2"},"text":{"content":"json hello"}}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync($"{baseUrl}/webhooks/wecom", new StringContent(jsonMsg, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        using var signedJsonReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/wecom")
        {
            Content = new StringContent(jsonMsg, Encoding.UTF8, "application/json"),
        };
        signedJsonReq.Headers.Add("timestamp", ts);
        signedJsonReq.Headers.Add("nonce", nonce);
        signedJsonReq.Headers.Add("x-wecom-signature", ComputeWeComSha1(wecomToken, ts, nonce, jsonMsg));
        var signedJsonResp = await http.SendAsync(signedJsonReq, Ct);
        Assert.Equal(HttpStatusCode.OK, signedJsonResp.StatusCode);
        Assert.Contains(bus.SentEnvelopes, e =>
            e.IdempotencyKey == "wc-bind:wc-json-1"
            && e.Sender.Id == "wc-u2"
            && e.Body == "json hello");

        var hmacJsonMsg = """{"chatid":"wc-chat-1","msgid":"wc-json-2","msgtype":"text","from":{"userid":"wc-u3"},"text":{"content":"json hmac hello"}}""";
        using var hmacJsonReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/wecom")
        {
            Content = new StringContent(hmacJsonMsg, Encoding.UTF8, "application/json"),
        };
        hmacJsonReq.Headers.Add("timestamp", ts);
        hmacJsonReq.Headers.Add("nonce", nonce);
        hmacJsonReq.Headers.Add("x-wecom-signature", "sha256=" + V050TestHelpers.ComputeHmacHex(wecomToken, hmacJsonMsg));
        var hmacJsonResp = await http.SendAsync(hmacJsonReq, Ct);
        Assert.Equal(HttpStatusCode.OK, hmacJsonResp.StatusCode);
        Assert.Contains(bus.SentEnvelopes, e =>
            e.IdempotencyKey == "wc-bind:wc-json-2"
            && e.Sender.Id == "wc-u3"
            && e.Body == "json hmac hello");
    }

    [Fact]
    public async Task ExtractReplyText_ScopesToCurrentTurn_ThroughRealRuntimeHarnessAndMockLlm()
    {
        var llmCall = 0;
        await using var server = await V050MockDeepSeekServer.StartAsync(_ =>
        {
            var current = Interlocked.Increment(ref llmCall);
            return current switch
            {
                1 => V050TestHelpers.TextSse("Turn 1 real reply"),
                2 => V050TestHelpers.ToolCallSse("call-silent", "silent_conclude", "{}"),
                3 => V050TestHelpers.TextSse("Turn 3 real reply"),
                _ => V050TestHelpers.TextSse("Turn 4 captured reply"),
            };
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        harness.Track(harness.Tools.Register(new ToolDefinition
        {
            Name = "silent_conclude",
            Description = "Concludes the turn without emitting assistant text.",
            Parameters = AgentToolSchema.ObjectSchema([], new JsonObject()),
            Output = AgentToolSchema.ObjectOutput(_ => "concluded"),
            Execute = (_, exec) =>
            {
                exec.ConcludeTurn();
                return Task.FromResult<object?>(new JsonObject { ["ok"] = true });
            },
        }));

        await using var router = new ExternalChannelRouter(harness.Ctx);
        var postedTexts = new ConcurrentQueue<string>();
        var gateOutbound = false;
        var outboundGateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOutboundGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        HttpClient CreateSlackClient() => new(new StubHttpHandler(async req =>
        {
            var payload = await req.Content!.ReadAsStringAsync(Ct);
            using var doc = JsonDocument.Parse(payload);
            var text = doc.RootElement.GetProperty("text").GetString() ?? "";
            if (Volatile.Read(ref gateOutbound))
            {
                outboundGateEntered.TrySetResult();
                await releaseOutboundGate.Task.WaitAsync(Ct);
            }
            postedTexts.Enqueue(text);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var slack = new SlackChannelAdapter(router, CreateSlackClient);
        using var adapterReg = router.RegisterAdapter(slack);
        router.SetSecret("slack-real-sec", "real-secret");

        var profile = await harness.Manager.CreateAsync(
            new AgentProfileRegistration(
                "real-channel-agent",
                Cwd: harness.WorkspaceDir,
                Options: new AgentOptions("test-provider", "test-model")),
            Ct);
        router.Bind(new ChannelBinding(
            "slack-real",
            "slack",
            "C_REAL",
            profile.AgentId,
            SecretRef: "slack-real-sec",
            OutboundUrl: "https://slack.example.invalid/post"));

        var ts = router.Clock.GetUtcNow().ToUnixTimeSeconds().ToString();

        // Turn 1: agent emits text reply -> forwarded to outbound.
        var body1 = """{"type":"event_callback","event_id":"EvRealTurn1","event":{"type":"message","channel":"C_REAL","user":"U1","text":"first prompt","ts":"10.1"}}""";
        var res1 = await slack.HandleInboundAsync(SlackHeaders("real-secret", ts, body1), Encoding.UTF8.GetBytes(body1), Ct);
        Assert.Equal(200, res1.StatusCode);

        await V050TestHelpers.WaitUntilAsync(() => !postedTexts.IsEmpty, Ct, timeoutMs: 5000);
        Assert.True(postedTexts.TryDequeue(out var reply1));
        Assert.Equal("Turn 1 real reply", reply1);

        var agent = await harness.Manager.WakeAsync(profile.AgentId, Ct);
        await agent.WhenIdle().WaitAsync(Ct);
        Assert.Contains(agent.Session.SnapshotEvents(), ev =>
            ev.Data is AgentEnvelopePayload { Envelope.TrustLevel: MessageTrustLevel.ExternalAgent, Envelope.Sender.Kind: PrincipalKind.ExternalChannel });

        // Turn 2: agent only invokes silent_conclude (no assistant TextBlock) -> must NOT resend Turn 1 text or Summary.
        var body2 = """{"type":"event_callback","event_id":"EvRealTurn2","event":{"type":"message","channel":"C_REAL","user":"U1","text":"silent prompt","ts":"10.2"}}""";
        var res2 = await slack.HandleInboundAsync(SlackHeaders("real-secret", ts, body2), Encoding.UTF8.GetBytes(body2), Ct);
        Assert.Equal(200, res2.StatusCode);

        await V050TestHelpers.WaitUntilAsync(() => Volatile.Read(ref llmCall) >= 2, Ct, timeoutMs: 5000);
        await agent.WhenIdle().WaitAsync(Ct);
        await Task.Delay(150, Ct);
        Assert.Empty(postedTexts);

        // Turn 3: agent emits new text reply -> forwarded cleanly.
        var body3 = """{"type":"event_callback","event_id":"EvRealTurn3","event":{"type":"message","channel":"C_REAL","user":"U1","text":"third prompt","ts":"10.3"}}""";
        var res3 = await slack.HandleInboundAsync(SlackHeaders("real-secret", ts, body3), Encoding.UTF8.GetBytes(body3), Ct);
        Assert.Equal(200, res3.StatusCode);

        await V050TestHelpers.WaitUntilAsync(() => !postedTexts.IsEmpty, Ct, timeoutMs: 5000);
        Assert.True(postedTexts.TryDequeue(out var reply3));
        Assert.Equal("Turn 3 real reply", reply3);
        await agent.WhenIdle().WaitAsync(Ct);

        // Turn 4: reply captured at TurnCompleted time stays intact even when a newer turn immediately advances the session tail.
        Volatile.Write(ref gateOutbound, true);
        var body4 = """{"type":"event_callback","event_id":"EvRealTurn4","event":{"type":"message","channel":"C_REAL","user":"U1","text":"fourth prompt","ts":"10.4"}}""";
        var res4 = await slack.HandleInboundAsync(SlackHeaders("real-secret", ts, body4), Encoding.UTF8.GetBytes(body4), Ct);
        Assert.Equal(200, res4.StatusCode);

        await outboundGateEntered.Task.WaitAsync(Ct);
        await agent.WhenIdle().WaitAsync(Ct);
        agent.Session.Append(new TurnStartPayload(99));
        agent.Session.Append(
            new AssistantMessagePayload(
                99,
                1,
                MessageFactory.CreateAssistantMessage([new TextBlock("Turn 99 overwritten tail")], "test-provider", "test-model")),
            new SurfaceOp.Append());

        releaseOutboundGate.TrySetResult();
        await V050TestHelpers.WaitUntilAsync(() => !postedTexts.IsEmpty, Ct, timeoutMs: 3000);
        Assert.Equal("Turn 4 captured reply", Assert.Single(postedTexts));
    }

    [Fact]
    public async Task WebhookListener_Returns503WhenConcurrencyGateIsFull()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var bus = new TestAgentMessageBus(ctx);
        await using var router = new ExternalChannelRouter(ctx);
        var agentId = AgentId.Create("agent-gate");
        router.SetSecret("sl-sec", "gate-secret");
        router.Bind(new ChannelBinding("sl-gate", "slack", "C_GATE", agentId, SecretRef: "sl-sec"));

        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        await using var listener = new ChannelWebhookListener(github, slack, discord, maxConcurrentRequests: 1);
        await listener.StartListenerAsync(0, cancellationToken: Ct);

        using var http = new HttpClient { BaseAddress = listener.BaseUri };
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var body = """{"type":"event_callback","event_id":"EvGate1","event":{"type":"message","channel":"C_GATE","user":"U1","text":"hold","ts":"1.1"}}""";

        bus.DeliveryGate = new TaskCompletionSource<AgentDeliveryStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstReq = new HttpRequestMessage(HttpMethod.Post, "/webhooks/slack")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        foreach (var (k, v) in SlackHeaders("gate-secret", ts, body))
            firstReq.Headers.Add(k, v);

        var firstTask = http.SendAsync(firstReq, Ct);
        await bus.GateEntered.Task.WaitAsync(Ct);

        // While slot 1 is held past the 5s concurrency gate timeout, a 2nd request gets 503 cleanly.
        var secondResp = await http.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, secondResp.StatusCode);
        Assert.Contains("Too many concurrent webhook requests.", await secondResp.Content.ReadAsStringAsync(Ct));

        bus.DeliveryGate.SetResult(AgentDeliveryStatus.DeliveredLive);
        var firstResp = await firstTask;
        Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);

        var thirdResp = await http.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.OK, thirdResp.StatusCode);
    }

    [Fact]
    public async Task OutboundReply_RetriesTransientFailureNotifiesOnExhaustionAndIsolatesTriggerQueue()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);

        var mainAgent = AgentId.Create("agent-retry");
        var watchAgent = AgentId.Create("agent-iso-watch");
        await persistent.CreateAsync(new AgentProfileRegistration(mainAgent.Value, AgentId: mainAgent), Ct);
        await persistent.CreateAsync(new AgentProfileRegistration(watchAgent.Value, AgentId: watchAgent), Ct);

        await using var router = new ExternalChannelRouter(ctx);
        var attemptCount = 0;
        var blockNextOutbound = false;
        var outboundEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOutbound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alwaysFail = false;

        HttpClient CreateClient() => new(new StubHttpHandler(async _ =>
        {
            var attempt = Interlocked.Increment(ref attemptCount);
            if (blockNextOutbound)
            {
                outboundEntered.TrySetResult();
                await releaseOutbound.Task.WaitAsync(Ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (alwaysFail || attempt == 1)
                throw new HttpRequestException("simulated transient failure");
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        using var reg = router.RegisterAdapter(new SlackChannelAdapter(router, CreateClient));
        router.Bind(new ChannelBinding("sl-retry", "slack", "C_RETRY", mainAgent, OutboundUrl: "https://slack.example.invalid/post"));
        router.AddTrigger(new AutomationTriggerRule("iso-trig", "Isolate", "agent", "turn.failed", watchAgent, "Failed: {summary}"));

        // 1. Transient failure recovers on 2nd attempt.
        var d1 = await router.DispatchInboundAsync(new ChannelInboundMessage("sl-retry", "slack", "C_RETRY", "m-retry-1", "u1", "U1", "hi", 1000, "t1"), Ct);
        var corr1 = bus.SentEnvelopes.Last(e => e.EnvelopeId == d1.EnvelopeId).CorrelationId!;
        await bus.PublishEventAsync(new AgentRuntimeEvent("e-retry-1", mainAgent, null, AgentRuntimeEventKind.TurnCompleted, "d", 1001, corr1, "ok after retry"), Ct);
        await V050TestHelpers.WaitUntilAsync(() => Volatile.Read(ref attemptCount) >= 2, Ct);
        Assert.Equal(2, attemptCount);

        // 2. Exhausted retries log warning and emit Custom failure event on bus.
        var customEvents = new ConcurrentQueue<AgentRuntimeEvent>();
        using var customSub = bus.Subscribe(new AgentEventSubscription("sub-custom", default, null, [AgentRuntimeEventKind.Custom], false), ev =>
        {
            customEvents.Enqueue(ev);
            return ValueTask.CompletedTask;
        });

        alwaysFail = true;
        var d2 = await router.DispatchInboundAsync(new ChannelInboundMessage("sl-retry", "slack", "C_RETRY", "m-retry-2", "u1", "U1", "hi2", 1002, "t2"), Ct);
        var corr2 = bus.SentEnvelopes.Last(e => e.EnvelopeId == d2.EnvelopeId).CorrelationId!;
        await bus.PublishEventAsync(new AgentRuntimeEvent("e-retry-2", mainAgent, null, AgentRuntimeEventKind.TurnCompleted, "d", 1003, corr2, "will fail"), Ct);
        await V050TestHelpers.WaitUntilAsync(() => !customEvents.IsEmpty, Ct);
        Assert.Contains(customEvents, ev => ev.Kind == AgentRuntimeEventKind.Custom && ev.CorrelationId == corr2);
        Assert.Contains(ctx.Root.Logger.Buffer, msg => msg.Text.Contains("Outbound channel reply failed for binding 'sl-retry'", StringComparison.Ordinal));

        // 3. Blocked outbound reply worker does not stall automation trigger worker.
        alwaysFail = false;
        blockNextOutbound = true;
        var d3 = await router.DispatchInboundAsync(new ChannelInboundMessage("sl-retry", "slack", "C_RETRY", "m-iso-3", "u1", "U1", "hi3", 1004, "t3"), Ct);
        var corr3 = bus.SentEnvelopes.Last(e => e.EnvelopeId == d3.EnvelopeId).CorrelationId!;
        await bus.PublishEventAsync(new AgentRuntimeEvent("e-iso-reply", mainAgent, null, AgentRuntimeEventKind.TurnCompleted, "d", 1005, corr3, "slow reply"), Ct);
        await outboundEntered.Task.WaitAsync(Ct);

        await bus.PublishEventAsync(new AgentRuntimeEvent("e-iso-trig", mainAgent, null, AgentRuntimeEventKind.TurnFailed, "boom", 1006), Ct);
        await V050TestHelpers.WaitUntilAsync(() => persistent.WokenAgents.Contains(watchAgent), Ct);
        Assert.Contains(watchAgent, persistent.WokenAgents);
        releaseOutbound.TrySetResult();
    }

    [Fact]
    public async Task SharedInfrastructure_Ed25519PersisterAndAsyncDisposeBag_WorkAsExpected()
    {
        // 1. Dsh.Core.Ed25519 and Dsh.RemoteHost.Share.Ed25519 cross-verify.
        var seed = Enumerable.Range(0, 32).Select(i => (byte)(255 - i)).ToArray();
        var (corePub, corePriv) = Dsh.Core.Ed25519.KeyPairFromSeed(seed);
        var (sharePub, sharePriv) = Dsh.RemoteHost.Share.Ed25519.KeyPairFromSeed(seed);
        Assert.Equal(corePub, sharePub);
        var msg = "cross-verify-ed25519"u8;
        var sig = Dsh.Core.Ed25519.Sign(corePriv, msg);
        Assert.True(Dsh.RemoteHost.Share.Ed25519.Verify(sharePub, msg, sig));
        Assert.True(Dsh.Core.Ed25519.Verify(sharePub, msg, Dsh.RemoteHost.Share.Ed25519.Sign(sharePriv, msg)));

        // 2. RevisionSnapshotPersister<T>.FlushAsync and DisposeAsync.
        using var home = new TempHome();
        var snapshotPath = Path.Combine(home.Root, "rev-test.txt");
        await using (var persister = new RevisionSnapshotPersister<string>())
        {
            var r1 = persister.MarkDirty();
            var r2 = persister.MarkDirty();
            var writes = 0;
            await persister.FlushAsync(
                r1,
                snapshotPath,
                () => "v2",
                async (p, content, ct) =>
                {
                    Interlocked.Increment(ref writes);
                    await File.WriteAllTextAsync(p, content, ct);
                },
                Ct);
            await persister.FlushAsync(
                r2,
                snapshotPath,
                () => "stale-v2",
                async (p, content, ct) =>
                {
                    Interlocked.Increment(ref writes);
                    await File.WriteAllTextAsync(p, content, ct);
                },
                Ct);
            Assert.Equal(1, writes);
            Assert.Equal("v2", await File.ReadAllTextAsync(snapshotPath, Ct));
        }

        // 3. DisposeBag.Add(IAsyncDisposable) and EffectScope async plugin disposal.
        var events = new List<string>();
        var bag = new DisposeBag(new CallbackDisposable(() => events.Add("sync-1")));
        bag.Add(new AsyncCallbackDisposable(async () =>
        {
            await Task.Delay(10, Ct);
            events.Add("async-2");
        }));

        var ctx = home.CreateContext();
        var definition = PluginDefinition.From((_, _, _) => Task.FromResult<object?>(bag), "async-dispose-test");
        var activation = await ctx.Scheduler.AddAsync(definition);
        Assert.Equal(ActivationState.Active, activation.State);
        await activation.DeactivateAsync();
        Assert.Equal(["sync-1", "async-2"], events);
    }

    private static Dictionary<string, string> SlackHeaders(string secret, string ts, string body)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["x-slack-request-timestamp"] = ts,
            ["x-slack-signature"] = "v0=" + V050TestHelpers.ComputeHmacHex(secret, $"v0:{ts}:{body}"),
        };

    private static string ComputeLarkSignature(string ts, string nonce, string secret, string rawBody)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ts}{nonce}{secret}{rawBody}")));

    private static string EncryptFeishu(string encryptKey, string plainJson)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(encryptKey));
        var iv = Enumerable.Range(0, 16).Select(i => (byte)(i + 1)).ToArray();
        using var aes = Aes.Create();
        aes.Key = key;
        var cipher = aes.EncryptCbc(Encoding.UTF8.GetBytes(plainJson), iv, PaddingMode.PKCS7);
        var combined = new byte[iv.Length + cipher.Length];
        iv.CopyTo(combined, 0);
        cipher.CopyTo(combined, iv.Length);
        return Convert.ToBase64String(combined);
    }

    private static string ComputeWeComSha1(string token, string ts, string nonce, string payload)
    {
        string[] parts = [token, ts, nonce, payload];
        Array.Sort(parts, StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(string.Concat(parts))));
    }

    private static string EncryptWeCom(string encodingAesKey, string plainText, string receiveId)
    {
        var key = Convert.FromBase64String($"{encodingAesKey}=");
        var msgBytes = Encoding.UTF8.GetBytes(plainText);
        var receiveBytes = Encoding.UTF8.GetBytes(receiveId);
        var rawLen = 16 + 4 + msgBytes.Length + receiveBytes.Length;
        var pad = 32 - (rawLen % 32);
        if (pad == 0)
            pad = 32;
        var padded = new byte[rawLen + pad];
        RandomNumberGenerator.Fill(padded.AsSpan(0, 16));
        BinaryPrimitives.WriteInt32BigEndian(padded.AsSpan(16, 4), msgBytes.Length);
        msgBytes.CopyTo(padded, 20);
        receiveBytes.CopyTo(padded, 20 + msgBytes.Length);
        padded.AsSpan(rawLen).Fill((byte)pad);
        using var aes = Aes.Create();
        aes.Key = key;
        return Convert.ToBase64String(aes.EncryptCbc(padded, key.AsSpan(0, 16), PaddingMode.None));
    }

    private sealed class AsyncCallbackDisposable(Func<ValueTask> disposeAsync) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => disposeAsync();
    }

    private sealed class TempHome : IDisposable
    {
        public string Root { get; } = TempTree.CreateDirectory("dsh-channels-test");

        public Context CreateContext()
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", Root);
            return ctx;
        }

        public void Dispose() => TempTree.Delete(Root);
    }

    private sealed class TestAgentDirectoryStore : IAgentDirectoryStore
    {
        private readonly Dictionary<AgentId, AgentProfile> _profiles = [];

        public TestAgentDirectoryStore(Context ctx) => ctx.Provide(IAgentDirectoryStore.ServiceName, this);

        public AgentProfile? Get(AgentId id) => _profiles.GetValueOrDefault(id);

        public IReadOnlyList<AgentProfile> List() => [.. _profiles.Values];

        public void Save(AgentProfile profile) => _profiles[profile.AgentId] = profile;

        public bool Delete(AgentId id) => _profiles.Remove(id);
    }

    private sealed class TestPersistentAgentManager : IPersistentAgentManager
    {
        private readonly IAgentDirectoryStore _directory;

        public List<AgentId> WokenAgents { get; } = [];

        public TestPersistentAgentManager(Context ctx, IAgentDirectoryStore directory)
        {
            _directory = directory;
            ctx.Provide(IPersistentAgentManager.ServiceName, this);
        }

        public Task<AgentProfile> CreateAsync(AgentProfileRegistration registration, CancellationToken cancellationToken = default)
        {
            var agentId = registration.AgentId ?? AgentId.New();
            var profile = new AgentProfile(
                agentId,
                registration.Name,
                registration.Description,
                registration.BackendKind,
                registration.InitialSessionId,
                registration.InitialSessionId is { } sid ? [sid] : [],
                AgentLifecycleState.Suspended,
                registration.TargetMachine,
                registration.TargetUri,
                registration.Cwd,
                registration.Options,
                registration.AgentPreset,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                registration.Capabilities,
                registration.Metadata);
            _directory.Save(profile);
            return Task.FromResult(profile);
        }

        public AgentProfile? Get(AgentId id) => _directory.Get(id);

        public IReadOnlyList<AgentProfile> List() => _directory.List();

        public Task<IAgent> WakeAsync(AgentId id, CancellationToken cancellationToken = default)
        {
            if (_directory.Get(id) is { } profile)
            {
                WokenAgents.Add(id);
                _directory.Save(profile with { State = AgentLifecycleState.Idle });
            }
            return Task.FromResult<IAgent>(null!);
        }

        public Task SuspendAsync(AgentId id, CancellationToken cancellationToken = default)
        {
            if (_directory.Get(id) is { } profile)
                _directory.Save(profile with { State = AgentLifecycleState.Suspended });
            return Task.CompletedTask;
        }

        public Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(_directory.Get(id)!);

        public Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default)
            => Task.FromResult(_directory.Delete(id));

        public async Task<AgentExecutionSnapshot> SpawnAsync(
            AgentProfileRegistration registration,
            string? prompt = null,
            bool waitForCompletion = false,
            MessagePrincipal? sender = null,
            int? delegationDepth = null,
            CancellationToken cancellationToken = default)
        {
            var profile = await CreateAsync(registration, cancellationToken);
            return new AgentExecutionSnapshot(profile.AgentId, profile.ActiveSessionId, profile.State, Completed: true);
        }
    }

    private sealed class TestAgentMessageBus : IAgentMessageBus
    {
        private readonly IPersistentAgentManager? _agents;
        private readonly Lock _gate = new();
        private readonly List<(AgentEventSubscription Sub, Func<AgentRuntimeEvent, ValueTask>? Handler)> _subscriptions = [];

        public ConcurrentQueue<AgentEnvelope> SentEnvelopes { get; } = new();
        public Func<CancellationToken, Task>? OnSendGate { get; set; }
        public Exception? NextException { get; set; }
        public AgentDeliveryStatus? NextStatus { get; set; }
        public TaskCompletionSource<AgentDeliveryStatus>? DeliveryGate { get; set; }
        public TaskCompletionSource GateEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentDeliveryStatus DefaultStatus { get; set; } = AgentDeliveryStatus.DeliveredLive;
        public AgentId? RejectTarget { get; set; }

        public TestAgentMessageBus(Context ctx, IPersistentAgentManager? agents = null)
        {
            _agents = agents;
            ctx.Provide(IAgentMessageBus.ServiceName, this);
        }

        public async Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (NextException is { } error)
            {
                NextException = null;
                throw error;
            }
            if (DeliveryGate is { } deliveryGate)
            {
                GateEntered.TrySetResult();
                var gatedStatus = await deliveryGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (gatedStatus != AgentDeliveryStatus.Rejected)
                    SentEnvelopes.Enqueue(envelope);
                return new AgentDeliveryResult(envelope.EnvelopeId, gatedStatus, envelope.TargetAgentId);
            }
            if (RejectTarget == envelope.TargetAgentId || NextStatus == AgentDeliveryStatus.Rejected || DefaultStatus == AgentDeliveryStatus.Rejected)
                return new AgentDeliveryResult(envelope.EnvelopeId, NextStatus ?? AgentDeliveryStatus.Rejected, envelope.TargetAgentId);

            SentEnvelopes.Enqueue(envelope);
            if (OnSendGate is { } gate)
                await gate(cancellationToken).ConfigureAwait(false);

            if (NextStatus is { } explicitStatus)
                return new AgentDeliveryResult(envelope.EnvelopeId, explicitStatus, envelope.TargetAgentId);

            var status = DefaultStatus;
            if (_agents?.Get(envelope.TargetAgentId) is { State: AgentLifecycleState.Suspended } && envelope.WakeIfSuspended)
            {
                await _agents.WakeAsync(envelope.TargetAgentId, cancellationToken).ConfigureAwait(false);
                status = AgentDeliveryStatus.WokeAndDelivered;
            }
            return new AgentDeliveryResult(envelope.EnvelopeId, status, envelope.TargetAgentId);
        }

        public Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId) => [];

        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null)
        {
            var entry = (subscription, handler);
            lock (_gate)
                _subscriptions.Add(entry);
            return new Unsubscribe(() =>
            {
                lock (_gate)
                    _subscriptions.Remove(entry);
            });
        }

        public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null)
        {
            lock (_gate)
                return _subscriptions.Select(s => s.Sub).Where(s => publisher is null || s.PublisherAgentId == publisher).ToList();
        }

        public async Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default)
        {
            List<(AgentEventSubscription Sub, Func<AgentRuntimeEvent, ValueTask>? Handler)> snapshot;
            lock (_gate)
                snapshot = [.. _subscriptions];

            foreach (var (sub, handler) in snapshot)
            {
                if (handler is null)
                    continue;
                if (!string.IsNullOrEmpty(sub.PublisherAgentId.Value) && sub.PublisherAgentId != runtimeEvent.AgentId)
                    continue;
                if (sub.Kinds is { Count: > 0 } && !sub.Kinds.Contains(runtimeEvent.Kind))
                    continue;
                await handler(runtimeEvent).ConfigureAwait(false);
            }
        }

        private sealed class Unsubscribe(Action remove) : IDisposable
        {
            public void Dispose() => remove();
        }
    }

    private sealed class RecordingSlackAdapter(ConcurrentQueue<ChannelOutboundMessage> posts) : IExternalChannelAdapter
    {
        public string AdapterKind => SlackChannelAdapter.Kind;

        public Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
        {
            posts.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private sealed class LoopbackWebhookCapture : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;

        public ConcurrentQueue<(string Path, string? Authorization, string Body)> Received { get; } = new();
        public int Port { get; }
        public string UrlFor(string path) => $"http://127.0.0.1:{Port}{path}";

        public LoopbackWebhookCapture()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                _ = HandleAsync(client);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var buffer = new byte[16 * 1024];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total), _cts.Token).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    total += read;
                    var text = Encoding.UTF8.GetString(buffer, 0, total);
                    var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd < 0)
                        continue;

                    var headerBlock = text[..headerEnd];
                    var lines = headerBlock.Split("\r\n");
                    var path = lines[0].Split(' ', 3)[1];
                    string? auth = null;
                    var contentLength = 0;
                    foreach (var line in lines.Skip(1))
                    {
                        var idx = line.IndexOf(':');
                        if (idx <= 0)
                            continue;
                        var key = line[..idx].Trim();
                        var val = line[(idx + 1)..].Trim();
                        if (string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase))
                            auth = val;
                        else if (string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(val, out contentLength);
                    }

                    var headerByteCount = Encoding.ASCII.GetByteCount(headerBlock) + 4;
                    while (total < headerByteCount + contentLength)
                    {
                        var more = await stream.ReadAsync(buffer.AsMemory(total), _cts.Token).ConfigureAwait(false);
                        if (more == 0)
                            break;
                        total += more;
                    }
                    var body = Encoding.UTF8.GetString(buffer, headerByteCount, Math.Min(contentLength, total - headerByteCount));
                    Received.Enqueue((path, auth, body));
                    var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
                    await stream.WriteAsync(ok, _cts.Token).ConfigureAwait(false);
                    break;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            try
            {
                await _acceptTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown cancellation.
            }
            _cts.Dispose();
        }
    }
}
