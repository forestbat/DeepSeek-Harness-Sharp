using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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

        // 5. Discord: PING + message webhook + outbound reply.
        var pingResp = await http.PostAsync(
            $"{baseUrl}/webhooks/discord",
            new StringContent("""{"type":1}""", Encoding.UTF8, "application/json"),
            Ct);
        Assert.Equal(HttpStatusCode.OK, pingResp.StatusCode);
        Assert.Contains("\"type\":1", await pingResp.Content.ReadAsStringAsync(Ct));

        var unauthDiscordResp = await http.PostAsync(
            $"{baseUrl}/webhooks/discord",
            new StringContent("""{"id":"dmsg-0","channel_id":"D999","content":"unauth","author":{"id":"du1","username":"bob"}}""", Encoding.UTF8, "application/json"),
            Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthDiscordResp.StatusCode);

        using var discordReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent("""{"id":"dmsg-1","channel_id":"D999","content":"ping agent","author":{"id":"du1","username":"bob"}}""", Encoding.UTF8, "application/json"),
        };
        discordReq.Headers.Add("X-Webhook-Token", "super-discord-secret");
        var discordResp = await http.SendAsync(discordReq, Ct);
        Assert.Equal(HttpStatusCode.OK, discordResp.StatusCode);
        Assert.Contains(discordAgentId, persistent.WokenAgents);

        var discordEnvelope = bus.SentEnvelopes.First(e => e.TargetAgentId == discordAgentId);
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

        var bindResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-bind"),
            Name = ChannelTools.ChannelBindTool,
            Arguments = JsonDocument.Parse("""{"action":"bind","binding_id":"tool-bind","adapter_kind":"github","channel_key":"org/tool-repo","target_agent_id":"agent-tools"}""").RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        Assert.IsType<ToolExecutionResult.Success>(bindResult);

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

        // Also verify plugin entrypoint and ConfigType == null.
        using var pluginHome = new TempHome();
        var pluginCtx = pluginHome.CreateContext();
        _ = new SessionStore(pluginCtx);
        _ = new SystemPrompt(pluginCtx, new SystemPromptConfig());
        _ = new ToolRuntime(pluginCtx);
        _ = CommandsService.Register(pluginCtx);
        var channelsPlugin = new Dsh.Channels.Plugin("@deepseek-ai/dsh-channels");
        Assert.Null(((IDshPlugin)channelsPlugin).ConfigType);
        using var channelsApplied = await channelsPlugin.ApplyAsync(pluginCtx, null, Ct);
        Assert.NotNull(pluginCtx.Get<IExternalChannelRouter>(IExternalChannelRouter.ServiceName, false));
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
        engine.EnsureSubscribed(watchdog.AgentId, bus);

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

        // Discord also returns 503 on Rejected.
        bus.DeliveryGate = null;
        bus.DefaultStatus = AgentDeliveryStatus.Rejected;
        var discordRes = await discordAdapter.HandleInboundAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-webhook-token"] = "secret-val" },
            Encoding.UTF8.GetBytes("""{"id":"dc-1","channel_id":"D1","content":"hi","author":{"id":"u1","username":"u1"}}"""),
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
