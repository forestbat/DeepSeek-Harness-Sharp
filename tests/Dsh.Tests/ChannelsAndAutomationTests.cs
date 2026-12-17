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

    private static async Task<AgentProfile> CreateSuspendedAgentAsync(V050AgentRuntimeHarness harness, string name, string agentId)
    {
        var profile = await harness.Manager.CreateAsync(
            new AgentProfileRegistration(
                name,
                AgentId: AgentId.Create(agentId),
                Cwd: harness.WorkspaceDir,
                Options: new AgentOptions("test-provider", "test-model")),
            Ct);
        Assert.Equal(AgentLifecycleState.Suspended, profile.State);
        return profile;
    }

    private static async Task WaitForAgentEnvelopeAsync(V050AgentRuntimeHarness harness, AgentId agentId, Func<AgentEnvelope, bool> predicate)
    {
        await V050TestHelpers.WaitUntilAsync(() =>
        {
            var agent = harness.Agents.GetByAgent(agentId);
            return agent is not null && agent.Session.SnapshotEvents()
                .Select(ev => ev.Data)
                .OfType<AgentEnvelopePayload>()
                .Any(payload => predicate(payload.Envelope));
        }, Ct, timeoutMs: 8000);
    }

    [Fact]
    public async Task Channels_HttpWebhooksVerifySignaturesWakeSuspendedAgentsAndDeliverOutbound()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            if (body.Contains("deploy status?", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("Deploy v0.5.0 succeeded on all nodes.");
            if (body.Contains("ping agent", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("Hello Discord!");
            return V050TestHelpers.TextSse("Acknowledged.");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);

        var ciAgentId = (await CreateSuspendedAgentAsync(harness, "CI Agent", "agent-ci")).AgentId;
        var slackAgentId = (await CreateSuspendedAgentAsync(harness, "Slack Agent", "agent-slack")).AgentId;
        var discordAgentId = (await CreateSuspendedAgentAsync(harness, "Discord Agent", "agent-discord")).AgentId;
        var watchdogAgentId = (await CreateSuspendedAgentAsync(harness, "Watchdog Agent", "agent-watchdog")).AgentId;

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(harness.Ctx);
        var githubAdapter = new WebhookChannelAdapter(router, () => new HttpClient());
        var slackAdapter = new SlackChannelAdapter(router, () => new HttpClient());
        var discordAdapter = new DiscordChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(githubAdapter);
        using var r2 = router.RegisterAdapter(slackAdapter);
        using var r3 = router.RegisterAdapter(discordAdapter);

        await using var listener = new ChannelWebhookListener([githubAdapter, slackAdapter, discordAdapter]);
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);
        var baseUrl = $"http://127.0.0.1:{port}";

        var (discordPub, discordPriv) = Ed25519.KeyPairFromSeed(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var discordPubHex = Convert.ToHexStringLower(discordPub);
        router.SetSecret("gh-secret-ref", "super-github-secret");
        router.SetSecret("slack-secret-ref", "super-slack-secret");
        router.SetSecret("slack-bind:botToken", "xoxb-test-token");
        router.SetSecret("discord-secret-ref", discordPubHex);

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

        // 2. GitHub: signed request wakes suspended ciAgent + triggers watchdogAgent in real runtime.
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

        await WaitForAgentEnvelopeAsync(harness, ciAgentId, env => env.IdempotencyKey == "gh-bind:deliv-100");
        await WaitForAgentEnvelopeAsync(harness, watchdogAgentId, env => env.IdempotencyKey == "trigger:ci-fail-trigger:deliv-100");
        await harness.Agents.GetByAgent(ciAgentId)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(watchdogAgentId)!.WhenIdle().WaitAsync(Ct);

        // 3. Slack: url_verification + signed event_callback + real LLM turn -> outbound HTTP reply.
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
            Assert.Contains("challenge-xyz", await challengeResp.Content.ReadAsStringAsync(Ct));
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

        await WaitForAgentEnvelopeAsync(harness, slackAgentId, env =>
            env.Sender.Kind == PrincipalKind.ExternalChannel
            && env.TrustLevel == MessageTrustLevel.ExternalAgent
            && env.Body == "deploy status?");

        (string Path, string? Authorization, string Body) slackOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out slackOutbound), Ct, timeoutMs: 8000);
        Assert.Equal("/slack-post", slackOutbound.Path);
        Assert.Equal("Bearer xoxb-test-token", slackOutbound.Authorization);
        Assert.Contains("C12345", slackOutbound.Body);
        Assert.Contains("1700000.100", slackOutbound.Body);
        Assert.Contains("Deploy v0.5.0 succeeded on all nodes.", slackOutbound.Body);

        // 4. Slack stale timestamp (>300s) rejected with 401; duplicate event_id deduplicated.
        var staleTs = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds().ToString();
        var staleSig = "v0=" + V050TestHelpers.ComputeHmacHex("super-slack-secret", $"v0:{staleTs}:{slackEventBody}");
        using (var staleReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/slack")
        {
            Content = new StringContent(slackEventBody, Encoding.UTF8, "application/json"),
        })
        {
            staleReq.Headers.Add("X-Slack-Request-Timestamp", staleTs);
            staleReq.Headers.Add("X-Slack-Signature", staleSig);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(staleReq, Ct)).StatusCode);
        }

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

        // 5. Discord: authenticate before PING, require timestamp, reject X-Webhook-Token and X-Hub-Signature-256 HMAC forgery, enforce Ed25519 only.
        router.Bind(new ChannelBinding("discord-ed-bind", "discord", "D998", discordAgentId, SecretRef: "discord-secret-ref", OutboundUrl: outboundSink.UrlFor("/discord-post")));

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
            staticTokenReq.Headers.Add("X-Webhook-Token", discordPubHex);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(staticTokenReq, Ct)).StatusCode);
        }

        // An attacker knowing the Discord public key cannot forge an HMAC request via X-Hub-Signature-256.
        var forgedBody = """{"id":"dmsg-1","channel_id":"D999","content":"forged ping","author":{"id":"du1","username":"bob"}}""";
        var forgedPubKeyHmac = "sha256=" + V050TestHelpers.ComputeHmacHex(discordPubHex, forgedBody);
        using (var hmacForgeReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent(forgedBody, Encoding.UTF8, "application/json"),
        })
        {
            hmacForgeReq.Headers.Add("X-Signature-Timestamp", discordTs);
            hmacForgeReq.Headers.Add("X-Hub-Signature-256", forgedPubKeyHmac);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(hmacForgeReq, Ct)).StatusCode);
        }

        var edMsgBody = """{"id":"dmsg-ed-1","channel_id":"D998","content":"ping agent","author":{"id":"du2","username":"alice"}}""";
        var edMsgSig = Convert.ToHexStringLower(Ed25519.Sign(discordPriv, Encoding.UTF8.GetBytes(discordTs + edMsgBody)));
        using (var edMsgReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/discord")
        {
            Content = new StringContent(edMsgBody, Encoding.UTF8, "application/json"),
        })
        {
            edMsgReq.Headers.Add("X-Signature-Timestamp", discordTs);
            edMsgReq.Headers.Add("X-Signature-Ed25519", edMsgSig);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(edMsgReq, Ct)).StatusCode);
        }

        (string Path, string? Authorization, string Body) discordOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out discordOutbound), Ct, timeoutMs: 8000);
        Assert.Equal("/discord-post", discordOutbound.Path);
        Assert.Contains("Hello Discord!", discordOutbound.Body);

        // 6. AutomationTriggerEngine subscribes to TurnFailed runtime events and wakes suspended real watchdog agent.
        await harness.Agents.GetByAgent(discordAgentId)!.WhenIdle().WaitAsync(Ct);
        await harness.Manager.SuspendAsync(watchdogAgentId, Ct);
        Assert.Equal(AgentLifecycleState.Suspended, harness.Manager.Get(watchdogAgentId)!.State);

        router.AddTrigger(new AutomationTriggerRule(
            "agent-fail-trigger",
            "Wake watchdog on agent turn failure",
            "agent",
            "turn.failed",
            watchdogAgentId,
            "Recover failed turn: {summary}"));
        await harness.Bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-turn-fail-1",
            discordAgentId,
            null,
            AgentRuntimeEventKind.TurnFailed,
            "Tool execution timed out",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), Ct);

        await WaitForAgentEnvelopeAsync(harness, watchdogAgentId, env => env.Body.Contains("Tool execution timed out", StringComparison.Ordinal));
        await harness.Agents.GetByAgent(watchdogAgentId)!.WhenIdle().WaitAsync(Ct);
    }

    [Fact]
    public async Task ToolsAndCommands_RegisterAndExecuteForChannels()
    {
        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root);
        var commands = CommandsService.Register(harness.Ctx);

        var callerHandle = await harness.Agents.Create(new CreateAgentOptions(SessionId.Create("main-session")), Ct);
        using var callerOwnership = callerHandle.Dispose;

        await CreateSuspendedAgentAsync(harness, "Tools Agent", "agent-tools");

        await using var router = new ExternalChannelRouter(harness.Ctx);
        var gh = new WebhookChannelAdapter(router, () => new HttpClient());
        var sl = new SlackChannelAdapter(router, () => new HttpClient());
        var dc = new DiscordChannelAdapter(router, () => new HttpClient());
        await using var listener = new ChannelWebhookListener([gh, sl, dc]);

        using var channelToolsReg = ChannelTools.Apply(harness.Ctx, router);
        using var channelCmdReg = ChannelCommands.Apply(harness.Ctx, router, listener);

        // Verify progressive disclosure on all 4 tools and absence of plaintext secret parameter on channel_bind.
        foreach (var toolName in new[] { ChannelTools.ChannelBindTool, ChannelTools.ChannelSendTool, ChannelTools.TriggerAddTool, ChannelTools.TriggerListTool })
        {
            var toolDef = harness.Tools.Get(toolName);
            Assert.NotNull(toolDef);
            Assert.Equal("channels", toolDef.Disclosure?.Group);
            Assert.False(toolDef.Disclosure?.DefaultVisible);
        }
        var bindProperties = harness.Tools.Get(ChannelTools.ChannelBindTool)!.Parameters["properties"]!.AsObject();
        Assert.False(bindProperties.ContainsKey("secret"));
        Assert.True(bindProperties.ContainsKey("secret_ref"));

        // Unknown target_agent_id fails immediately with actionable error rather than waiting until inbound webhook arrival.
        var badBindResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-bind-missing"),
            Name = ChannelTools.ChannelBindTool,
            Arguments = JsonDocument.Parse("""{"action":"bind","binding_id":"bad-bind","adapter_kind":"github","channel_key":"org/repo","target_agent_id":"missing-agent"}""").RootElement,
            Agent = callerHandle.Agent,
            Signal = Ct,
        });
        var badBindErr = Assert.IsType<ToolExecutionResult.Failure>(badBindResult);
        Assert.Contains("missing-agent", badBindErr.Error.Message, StringComparison.Ordinal);

        var badTriggerResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-trg-missing"),
            Name = ChannelTools.TriggerAddTool,
            Arguments = JsonDocument.Parse("""{"name":"Bad","source_kind":"github","event_pattern":"push","target_agent_id":"missing-agent","prompt_template":"{summary}"}""").RootElement,
            Agent = callerHandle.Agent,
            Signal = Ct,
        });
        var badTriggerErr = Assert.IsType<ToolExecutionResult.Failure>(badTriggerResult);
        Assert.Contains("missing-agent", badTriggerErr.Error.Message, StringComparison.Ordinal);

        router.SetSecret("gh-tool-ref", "gh-secret-val");
        var bindResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-bind"),
            Name = ChannelTools.ChannelBindTool,
            Arguments = JsonDocument.Parse("""{"action":"bind","binding_id":"tool-bind","adapter_kind":"github","channel_key":"org/tool-repo","target_agent_id":"agent-tools","secret_ref":"gh-tool-ref"}""").RootElement,
            Agent = callerHandle.Agent,
            Signal = Ct,
        });
        Assert.IsType<ToolExecutionResult.Success>(bindResult);
        Assert.Equal("gh-tool-ref", Assert.Single(router.ListBindings()).SecretRef);

        var bindListResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-bind-list"),
            Name = ChannelTools.ChannelBindTool,
            Arguments = JsonDocument.Parse("""{"action":"list"}""").RootElement,
            Agent = callerHandle.Agent,
            Signal = Ct,
        });
        var bindListSuccess = Assert.IsType<ToolExecutionResult.Success>(bindListResult);
        var listedBinding = Assert.Single(bindListSuccess.Value.GetProperty("bindings").EnumerateArray());
        Assert.True(listedBinding.GetProperty("hasSecret").GetBoolean());
        Assert.Equal("gh-tool-ref", Assert.Single(bindListSuccess.Value.GetProperty("secretRefs").EnumerateArray()).GetString());

        var cmdBindRes = await commands.Execute(
            callerHandle.Agent,
            "/channel bind cmd-bind slack C_CMD agent-tools - cmd-secret-ref",
            Ct);
        Assert.NotNull(cmdBindRes);
        Assert.IsType<CommandResult.Success>(cmdBindRes.Result);
        var cmdBound = Assert.Single(router.ListBindings(), b => b.BindingId == "cmd-bind");
        Assert.Null(cmdBound.OutboundUrl);
        Assert.Equal("cmd-secret-ref", cmdBound.SecretRef);

        var triggerAddResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-trigger-add"),
            Name = ChannelTools.TriggerAddTool,
            Arguments = JsonDocument.Parse("""{"rule_id":"tool-trg","name":"Tool Trigger","source_kind":"github","event_pattern":"push","target_agent_id":"agent-tools","prompt_template":"Handle {event}: {summary}"}""").RootElement,
            Agent = callerHandle.Agent,
            Signal = Ct,
        });
        Assert.IsType<ToolExecutionResult.Success>(triggerAddResult);

        var triggerListResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-trigger-list"),
            Name = ChannelTools.TriggerListTool,
            Arguments = JsonDocument.Parse("""{"source_kind":"github"}""").RootElement,
            Agent = callerHandle.Agent,
            Signal = Ct,
        });
        var triggerListSuccess = Assert.IsType<ToolExecutionResult.Success>(triggerListResult);
        Assert.Single(triggerListSuccess.Value.GetProperty("triggers").EnumerateArray());

        var channelListCmd = await commands.Execute(callerHandle.Agent, "/channel list", Ct);
        Assert.NotNull(channelListCmd);
        var channelListSuccess = Assert.IsType<CommandResult.Success>(channelListCmd.Result);
        Assert.Contains("tool-bind", channelListSuccess.Text);

        var channelCmd = await commands.Execute(callerHandle.Agent, "/channel listener status", Ct);
        Assert.NotNull(channelCmd);
        Assert.IsType<CommandResult.Success>(channelCmd.Result);

        // Verify plugin entrypoint, ConfigType == ChannelsPluginConfig, non-string secret warning, ListenPrefix checks, and all 6 adapters.
        var bareCtx = new Context();
        _ = new SessionStore(bareCtx);
        _ = new SystemPrompt(bareCtx, new SystemPromptConfig());
        _ = new ToolRuntime(bareCtx);
        _ = CommandsService.Register(bareCtx);
        var channelsPlugin = new Dsh.Channels.Plugin("@deepseek-ai/dsh-channels");
        Assert.Equal(typeof(ChannelsPluginConfig), ((IDshPlugin)channelsPlugin).ConfigType);
        var bindWarnings = new List<string>();
        var boundConfig = PluginConfigBinding.Bind(
            typeof(ChannelsPluginConfig),
            new Dictionary<string, object?>
            {
                ["listenHost"] = "127.0.0.1",
                ["allowedCidrs"] = new List<object?> { "127.0.0.0/8" },
                ["secrets"] = new Dictionary<string, object?>
                {
                    ["feishu-ref"] = "fs-secret",
                    ["nested-bad"] = new Dictionary<string, object?> { ["encryptKey"] = "nested" },
                },
                ["weComWebhookKey"] = "wc-key",
            },
            bindWarnings.Add);
        Assert.Empty(bindWarnings);

        var applied = await channelsPlugin.ApplyAsync(bareCtx, boundConfig, Ct);
        await using var appliedDisposable = Assert.IsAssignableFrom<IAsyncDisposable>(applied);
        var pluginRouter = bareCtx.Get<IExternalChannelRouter>(IExternalChannelRouter.ServiceName, false);
        Assert.NotNull(pluginRouter);
        Assert.Equal(["dingtalk", "discord", "feishu", "github", "slack", "wecom"], pluginRouter.ListAdapterKinds());
        Assert.Equal(["feishu-ref"], pluginRouter.ListSecretRefs());
        Assert.NotNull(bareCtx.Get<ChannelWebhookListener>("channelWebhookListener", false));
        Assert.Contains(bareCtx.Root.Logger.Buffer, msg => msg.Text.Contains("nested-bad", StringComparison.Ordinal) && msg.Text.Contains("expected a string", StringComparison.Ordinal));
        Assert.Contains(bareCtx.Root.Logger.Buffer, msg => msg.Text.Contains("Channel persistence is disabled", StringComparison.Ordinal));

        // ListenPrefix rejects non-http schemes and non-root paths.
        await Assert.ThrowsAsync<InvalidOperationException>(() => channelsPlugin.ApplyAsync(
            new Context(),
            new ChannelsPluginConfig { ListenPrefix = "https://0.0.0.0:8443" },
            Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => channelsPlugin.ApplyAsync(
            new Context(),
            new ChannelsPluginConfig { ListenPrefix = "http://127.0.0.1:8080/hooks" },
            Ct));

        // Missing IAgentMessageBus diagnostic is actionable.
        using var noBusRouter = new ExternalChannelRouter(new Context());
        noBusRouter.Bind(new ChannelBinding("no-bus-b", "github", "org/repo", AgentId.Create("agent-x")));
        var noBusResult = await noBusRouter.DispatchInboundAsync(new ChannelInboundMessage("no-bus-b", "github", "org/repo", "d1", "u", "u", "hi", 1000), Ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, noBusResult.Status);
        Assert.Contains("AgentMessageBus", noBusResult.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebhookListener_RequiresAuthForNonLoopbackEnforcesTokenCidrAndBodyLimit()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        await using var router = new ExternalChannelRouter(ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        IWebhookInboundAdapter[] adapters = [github, slack, discord];

        await using var unauthedListener = new ChannelWebhookListener(adapters);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            unauthedListener.StartListenerAsync(0, "0.0.0.0", Ct));

        // allowedCidrs-only listener accepts loopback CIDR and denies non-matching CIDR cleanly with 403.
        await using var allowLoopbackCidr = new ChannelWebhookListener(adapters, allowedCidrs: ["127.0.0.0/8", "::1/128"]);
        await allowLoopbackCidr.StartListenerAsync(0, "0.0.0.0", Ct);
        using (var cidrHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{allowLoopbackCidr.Port}") })
            Assert.Equal(HttpStatusCode.OK, (await cidrHttp.GetAsync("/health", Ct)).StatusCode);

        await using var denyLoopbackCidr = new ChannelWebhookListener(adapters, allowedCidrs: ["10.0.0.0/8"]);
        await denyLoopbackCidr.StartListenerAsync(0, "127.0.0.1", Ct);
        using (var denyHttp = new HttpClient { BaseAddress = denyLoopbackCidr.BaseUri })
            Assert.Equal(HttpStatusCode.Forbidden, (await denyHttp.GetAsync("/health", Ct)).StatusCode);

        // Configuring BOTH authToken and allowedCidrs enforces OR authorization: token-only OR CIDR-only succeeds, unauthorized fails.
        await using var bothNonMatchingCidr = new ChannelWebhookListener(adapters, authToken: "both-secret-token", allowedCidrs: ["10.0.0.0/8"]);
        await bothNonMatchingCidr.StartListenerAsync(0, "127.0.0.1", Ct);
        using (var bothHttp = new HttpClient { BaseAddress = bothNonMatchingCidr.BaseUri })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await bothHttp.GetAsync("/health", Ct)).StatusCode);
            using var tokenOkReq = new HttpRequestMessage(HttpMethod.Get, "/health");
            tokenOkReq.Headers.TryAddWithoutValidation("Authorization", "Bearer both-secret-token");
            Assert.Equal(HttpStatusCode.OK, (await bothHttp.SendAsync(tokenOkReq, Ct)).StatusCode);
        }

        await using var bothMatchingCidr = new ChannelWebhookListener(adapters, authToken: "both-secret-token", allowedCidrs: ["127.0.0.0/8"]);
        await bothMatchingCidr.StartListenerAsync(0, "127.0.0.1", Ct);
        using (var cidrOnlyHttp = new HttpClient { BaseAddress = bothMatchingCidr.BaseUri })
            Assert.Equal(HttpStatusCode.OK, (await cidrOnlyHttp.GetAsync("/health", Ct)).StatusCode);

        // Default maxBodyBytes is 25 MB (GitHub push support) while configurable limit enforces 413 cleanly.
        Assert.Equal(25 * 1024 * 1024, ChannelWebhookListener.DefaultMaxBodyBytes);
        await using var listener = new ChannelWebhookListener(adapters, authToken: "secret-webhook-token", maxBodyBytes: 64 * 1024);
        var port = await listener.StartListenerAsync(0, "127.0.0.1", Ct);
        Assert.True(port > 0);

        using var http = new HttpClient { BaseAddress = listener.BaseUri };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/health", Ct)).StatusCode);

        using (var wrongReq = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            wrongReq.Headers.TryAddWithoutValidation("Authorization", "Bearer wrong-token");
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(wrongReq, Ct)).StatusCode);
        }

        using (var bearerReq = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            bearerReq.Headers.TryAddWithoutValidation("Authorization", "Bearer secret-webhook-token");
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(bearerReq, Ct)).StatusCode);
        }

        using (var headerReq = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            headerReq.Headers.TryAddWithoutValidation("X-Webhook-Auth", "secret-webhook-token");
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(headerReq, Ct)).StatusCode);
        }

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
        await using (var tcpStream = tcp.GetStream())
        {
            var rawHead = Encoding.ASCII.GetBytes(
                $"POST /webhooks/github HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer secret-webhook-token\r\nContent-Length: {(64 * 1024) + 128}\r\n\r\n");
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
    public async Task GitHubAndDiscordAdapters_ValidateHeadersSchemaTimestampInteractionsAndDedup()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(_ => V050TestHelpers.TextSse("Done"), Ct);
        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var router = new ExternalChannelRouter(harness.Ctx, clock);
        await using var outboundSink = new LoopbackWebhookCapture();

        var agentId = (await CreateSuspendedAgentAsync(harness, "Adapter Agent", "agent-adapters")).AgentId;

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

        var (dcPub, dcPriv) = Ed25519.KeyPairFromSeed(Enumerable.Range(11, 32).Select(i => (byte)i).ToArray());
        var dcPubHex = Convert.ToHexStringLower(dcPub);
        router.Bind(new ChannelBinding(
            "dc-bind",
            DiscordChannelAdapter.Kind,
            "chan-1",
            agentId,
            SecretRef: "dc-secret"));
        router.SetSecret("dc-secret", dcPubHex);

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
        var staleTimestamp = (clock.GetUtcNow().ToUnixTimeSeconds() - 600).ToString();
        var staleDiscordResult = await discord.HandleInboundAsync(
            DiscordEd25519Headers(dcPriv, staleTimestamp, dcPayload),
            dcPayload,
            Ct);
        Assert.Equal(401, staleDiscordResult.StatusCode);

        // Knowing Discord public key does not allow x-hub-signature-256 HMAC forgery.
        var freshTs = clock.GetUtcNow().ToUnixTimeSeconds().ToString();
        var forgedHmacHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-hub-signature-256"] = "sha256=" + V050TestHelpers.ComputeHmacHex(dcPubHex, Encoding.UTF8.GetString(dcPayload)),
            ["x-signature-timestamp"] = freshTs,
        };
        Assert.Equal(401, (await discord.HandleInboundAsync(forgedHmacHeaders, dcPayload, Ct)).StatusCode);

        // Fresh Discord payload without "id" deduplicates on identical replay.
        var freshHeaders = DiscordEd25519Headers(dcPriv, freshTs, dcPayload);
        var firstDiscord = await discord.HandleInboundAsync(freshHeaders, dcPayload, Ct);
        Assert.Equal(200, firstDiscord.StatusCode);
        var replayDiscord = await discord.HandleInboundAsync(freshHeaders, dcPayload, Ct);
        Assert.Equal(200, replayDiscord.StatusCode);
        Assert.Contains(nameof(AgentDeliveryStatus.Deduplicated), replayDiscord.Body);

        // Discord interactions (types 2, 3, and 5) respond with deferred type == 5 ACK while unsupported type 4 is ignored.
        var slashPayload = Encoding.UTF8.GetBytes("""{"id":"int-2","type":2,"channel_id":"chan-1","data":{"name":"ask","options":[{"name":"topic","value":"ci"}]},"member":{"user":{"id":"du-int","username":"carol"}}}""");
        var slashResult = await discord.HandleInboundAsync(DiscordEd25519Headers(dcPriv, freshTs, slashPayload), slashPayload, Ct);
        Assert.Equal(200, slashResult.StatusCode);
        Assert.Contains("\"type\":5", slashResult.Body);
        await WaitForAgentEnvelopeAsync(harness, agentId, env => env.Body == "/ask topic=ci");

        var componentPayload = Encoding.UTF8.GetBytes("""{"id":"int-3","type":3,"channel_id":"chan-1","data":{"custom_id":"approve_deploy","component_type":2,"values":["prod"]},"member":{"user":{"id":"du-int","username":"carol"}}}""");
        var componentResult = await discord.HandleInboundAsync(DiscordEd25519Headers(dcPriv, freshTs, componentPayload), componentPayload, Ct);
        Assert.Equal(200, componentResult.StatusCode);
        Assert.Contains("\"type\":5", componentResult.Body);
        await WaitForAgentEnvelopeAsync(harness, agentId, env => env.Body == "approve_deploy prod");

        var modalPayload = Encoding.UTF8.GetBytes("""{"id":"int-5","type":5,"channel_id":"chan-1","data":{"custom_id":"deploy_modal","components":[{"type":1,"components":[{"type":4,"custom_id":"reason","value":"hotfix"}]}]},"member":{"user":{"id":"du-int","username":"carol"}}}""");
        var modalResult = await discord.HandleInboundAsync(DiscordEd25519Headers(dcPriv, freshTs, modalPayload), modalPayload, Ct);
        Assert.Equal(200, modalResult.StatusCode);
        Assert.Contains("\"type\":5", modalResult.Body);
        await WaitForAgentEnvelopeAsync(harness, agentId, env => env.Body == "deploy_modal reason=hotfix");

        var autocompletePayload = Encoding.UTF8.GetBytes("""{"id":"int-4","type":4,"channel_id":"chan-1","data":{"name":"ask","options":[{"name":"topic","value":"c","focused":true}]},"member":{"user":{"id":"du-int","username":"carol"}}}""");
        var autocompleteResult = await discord.HandleInboundAsync(DiscordEd25519Headers(dcPriv, freshTs, autocompletePayload), autocompletePayload, Ct);
        Assert.Equal(200, autocompleteResult.StatusCode);
        Assert.Contains("\"status\":\"ignored\"", autocompleteResult.Body);
        await harness.Agents.GetByAgent(agentId)!.WhenIdle().WaitAsync(Ct);
    }

    [Fact]
    public async Task P11_AutomationTriggerEngine_QueueOverflow_TracksAndLogsDroppedEvents()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var bus = new FaultInjectingMessageBus(ctx);
        await using var router = new ExternalChannelRouter(ctx);

        var watchdog = AgentId.Create("overflow-watchdog");
        router.AddTrigger(new AutomationTriggerRule(
            "overflow-rule",
            "Overflow trigger",
            "agent",
            "turn.failed",
            watchdog,
            "{summary}"));

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.OnSendGate = _ =>
        {
            firstEntered.TrySetResult();
            return releaseWorker.Task;
        };

        await using var engine = new AutomationTriggerEngine(ctx, router);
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
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            var q1Idx = body.LastIndexOf("q1", StringComparison.Ordinal);
            var q2Idx = body.LastIndexOf("q2", StringComparison.Ordinal);
            if (q2Idx > q1Idx)
                return V050TestHelpers.TextSse("reply 2");
            if (q1Idx >= 0)
                return V050TestHelpers.TextSse("reply 1");
            return V050TestHelpers.TextSse("ok");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var agentA = (await CreateSuspendedAgentAsync(harness, "Agent A", "agent-a")).AgentId;
        var agentB = (await CreateSuspendedAgentAsync(harness, "Agent B", "agent-b")).AgentId;
        var agentWatch = (await CreateSuspendedAgentAsync(harness, "Agent Watch", "agent-watch")).AgentId;

        await using var router = new ExternalChannelRouter(harness.Ctx);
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
        Assert.Contains("\"triggersFired\":1", firstGh.Body, StringComparison.Ordinal);

        await WaitForAgentEnvelopeAsync(harness, agentWatch, env => env.IdempotencyKey == "trigger:trig-gh:deliv-f23");
        var retryGh = await githubAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
        Assert.Equal(200, retryGh.StatusCode);
        Assert.Contains("\"status\":\"Deduplicated\"", retryGh.Body, StringComparison.Ordinal);
        Assert.Contains("\"triggersFired\":0", retryGh.Body, StringComparison.Ordinal);

        // Two messages in the same Slack thread each get their own automatic real turn reply.
        await router.DispatchInboundAsync(new ChannelInboundMessage("slack-a", "slack", "C_A", "EvThread1", "U1", "U1", "q1", 1000, "1700.77"), Ct);
        await router.DispatchInboundAsync(new ChannelInboundMessage("slack-a", "slack", "C_A", "EvThread2", "U1", "U1", "q2", 1000, "1700.77"), Ct);

        await V050TestHelpers.WaitUntilAsync(() => outboundPosts.Count >= 2, Ct, timeoutMs: 8000);
        Assert.Equal(2, outboundPosts.Count);
        Assert.Contains(outboundPosts, item => item.Body == "reply 1" && item.ThreadId == "1700.77");
        Assert.Contains(outboundPosts, item => item.Body == "reply 2" && item.ThreadId == "1700.77");

        await harness.Agents.GetByAgent(agentA)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(agentWatch)!.WhenIdle().WaitAsync(Ct);

        // Cancelled/rejected bus delivery must not persist dedup, allowing legitimate retry (isolated fault-injection bus).
        using var faultHome = new TempHome();
        var faultCtx = faultHome.CreateContext();
        var faultBus = new FaultInjectingMessageBus(faultCtx);
        await using var faultRouter = new ExternalChannelRouter(faultCtx);
        faultRouter.Bind(new ChannelBinding("slack-a", "slack", "C_A", AgentId.Create("fault-agent")));

        faultBus.NextException = new OperationCanceledException("simulated cancel");
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            faultRouter.DispatchInboundAsync(new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "first try", 1000, "thread-f24"), Ct));
        faultBus.NextStatus = AgentDeliveryStatus.Rejected;
        var rejectedAttempt = await faultRouter.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "second try", 1000, "thread-f24"),
            Ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, rejectedAttempt.Status);
        faultBus.NextStatus = null;
        var acceptedRetry = await faultRouter.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "third try", 1000, "thread-f24"),
            Ct);
        Assert.Equal(AgentDeliveryStatus.WokeAndDelivered, acceptedRetry.Status);
        var dupAfterAccept = await faultRouter.DispatchInboundAsync(
            new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "fourth try", 1000, "thread-f24"),
            Ct);
        Assert.Equal(AgentDeliveryStatus.Deduplicated, dupAfterAccept.Status);

        // IPv6 listener constructs valid bracketed BaseUri and serves /health.
        if (Socket.OSSupportsIPv6)
        {
            await using var listener = new ChannelWebhookListener([githubAdapter, slackAdapter, discordAdapter]);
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
        var holdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeHoldTag = new string?[1];
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            var tag = Volatile.Read(ref activeHoldTag[0]);
            if (tag is not null
                && body.Contains($"hold-{tag}", StringComparison.Ordinal)
                && !body.Contains($"held-{tag}", StringComparison.Ordinal))
            {
                return V050TestHelpers.ToolCallSse($"call-{tag}", "hold_turn", $$"""{"tag":"{{tag}}"}""");
            }
            if (tag is not null && body.Contains($"held-{tag}", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("suppressed stale reply");
            return V050TestHelpers.TextSse("reply concrete");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        harness.Track(harness.Tools.Register(new ToolDefinition
        {
            Name = "hold_turn",
            Description = "Pauses the current turn while test mutates binding state.",
            Parameters = AgentToolSchema.ObjectSchema(["tag"], new JsonObject { ["tag"] = AgentToolSchema.Prop("string") }),
            Output = AgentToolSchema.ObjectOutput(value => value.TryGetProperty("status", out var s) ? s.GetString() ?? "held" : "held"),
            Execute = async (args, exec) =>
            {
                var tag = AgentToolSchema.RequireString(args, "tag");
                holdEntered.TrySetResult();
                await releaseHold.Task.WaitAsync(exec.Signal).ConfigureAwait(false);
                return new JsonObject { ["status"] = $"held-{tag}" };
            },
        }));

        var agentA = (await CreateSuspendedAgentAsync(harness, "Agent A", "agent-a")).AgentId;
        var agentB = (await CreateSuspendedAgentAsync(harness, "Agent B", "agent-b")).AgentId;
        await using var router = new ExternalChannelRouter(harness.Ctx);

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

        // Wildcard Slack binding routes reply to the concrete inbound ChannelKey.
        router.Bind(new ChannelBinding("slack-wild", "slack", "*", agentA, OutboundUrl: "https://slack.example.invalid/post"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.SendOutboundAsync(new ChannelOutboundMessage("slack-wild", "direct wildcard"), Ct));

        Volatile.Write(ref activeHoldTag[0], null);
        await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_CONCRETE", "m1", "u1", "U1", "first concrete", 1000, "t1"), Ct);
        await V050TestHelpers.WaitUntilAsync(() => !posted.IsEmpty, Ct, timeoutMs: 8000);
        Assert.Single(posted);
        Assert.Equal("C_CONCRETE", posted.TryDequeue(out var firstPost) ? firstPost.ChannelKey : null);
        await harness.Agents.GetByAgent(agentA)!.WhenIdle().WaitAsync(Ct);

        // Rebinding while an active turn is mid-execution drops its pending reply route before TurnCompleted fires.
        Volatile.Write(ref activeHoldTag[0], "t2");
        await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_OLD", "m2", "u1", "U1", "hold-t2", 1002, "t2"), Ct);
        await holdEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post"));
        releaseHold.TrySetResult();
        await harness.Agents.GetByAgent(agentA)!.WhenIdle().WaitAsync(Ct);
        await Task.Delay(100, Ct);
        Assert.Empty(posted);

        // Disabling while a turn is mid-execution blocks both SendOutboundAsync and pending reply forwarding.
        holdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref activeHoldTag[0], "t3");
        await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_NEW", "m3", "u1", "U1", "hold-t3", 1004, "t3"), Ct);
        await holdEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post", Enabled: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.SendOutboundAsync(new ChannelOutboundMessage("slack-wild", "blocked", ChannelKey: "C_NEW"), Ct));
        releaseHold.TrySetResult();
        await harness.Agents.GetByAgent(agentB)!.WhenIdle().WaitAsync(Ct);
        await Task.Delay(100, Ct);
        Assert.Empty(posted);

        // Unbinding while a turn is mid-execution drops pending reply routes.
        holdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref activeHoldTag[0], "t4");
        router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post", Enabled: true));
        await router.DispatchInboundAsync(
            new ChannelInboundMessage("slack-wild", "slack", "C_NEW", "m4", "u1", "U1", "hold-t4", 1006, "t4"), Ct);
        await holdEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(router.Unbind("slack-wild"));
        releaseHold.TrySetResult();
        await harness.Agents.GetByAgent(agentB)!.WhenIdle().WaitAsync(Ct);
        await Task.Delay(100, Ct);
        Assert.Empty(posted);
    }

    [Fact]
    public async Task R2_F27_ConcurrentDuplicateWebhookJoinsFailure_AndGitHubPartialTriggerRetriesCleanly()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var bus = new FaultInjectingMessageBus(ctx);
        await using var router = new ExternalChannelRouter(ctx);

        var agentMain = AgentId.Create("agent-main");
        var agentT1 = AgentId.Create("agent-t1");
        var agentT2 = AgentId.Create("agent-t2");
        var (dcPub, dcPriv) = Ed25519.KeyPairFromSeed(Enumerable.Range(21, 32).Select(i => (byte)i).ToArray());
        router.SetSecret("wh-sec", "secret-val");
        router.SetSecret("dc-ed-sec", Convert.ToHexStringLower(dcPub));
        router.Bind(new ChannelBinding("gh-b", "github", "org/repo", agentMain, SecretRef: "wh-sec"));
        router.Bind(new ChannelBinding("sl-b", "slack", "C1", agentMain, SecretRef: "wh-sec"));
        router.Bind(new ChannelBinding("dc-b", "discord", "D1", agentMain, SecretRef: "dc-ed-sec"));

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

        var discordRes = await discordAdapter.HandleInboundAsync(
            DiscordEd25519Headers(dcPriv, ts, Encoding.UTF8.GetBytes(dcRejectPayload)),
            Encoding.UTF8.GetBytes(dcRejectPayload),
            Ct);
        Assert.Equal(503, discordRes.StatusCode);

        // GitHub partial trigger failure returns 503, and retry resumes only the failed trigger.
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

        bus.RejectTarget = null;
        var retryGh = await ghAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
        Assert.Equal(200, retryGh.StatusCode);
        Assert.Contains("\"triggersFired\":1", retryGh.Body, StringComparison.Ordinal);
        Assert.Equal(1, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentMain));
        Assert.Equal(1, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentT1));
        Assert.Equal(1, bus.SentEnvelopes.Count(e => e.TargetAgentId == agentT2));
    }

    [Fact]
    public async Task R2_F28_PersistenceOrdering_ChannelMutationsNeverRevertOnDisk()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();

        await using var router = new ExternalChannelRouter(ctx);
        var agent = AgentId.Create("agent-order");
        for (var round = 0; round < 15; round++)
        {
            var tBind = Task.Run(() => router.Bind(new ChannelBinding("b-race", "slack", $"C_{round}", agent)), Ct);
            var tUnbind = Task.Run(() => router.Unbind("b-race"), Ct);
            await Task.WhenAll(tBind, tUnbind);

            router.Bind(new ChannelBinding("b-race", "slack", $"C_FINAL_{round}", agent, Enabled: false));
            var reloadCtx = home.CreateContext();
            await using var reloaded = new ExternalChannelRouter(reloadCtx);
            var persisted = Assert.Single(reloaded.ListBindings(), b => b.BindingId == "b-race");
            Assert.False(persisted.Enabled);
            Assert.Equal($"C_FINAL_{round}", persisted.ChannelKey);
        }
    }

    [Fact]
    public async Task SlackAndDiscord_FilterSelfLoopsAndEmptyEventsAndFireAutomationTriggers()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(_ => V050TestHelpers.TextSse("Triggered ok"), Ct);
        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        await using var router = new ExternalChannelRouter(harness.Ctx);

        var targetAgent = (await CreateSuspendedAgentAsync(harness, "Target Agent", "agent-target")).AgentId;
        var slackWatchdog = (await CreateSuspendedAgentAsync(harness, "Slack Watch", "agent-slack-watch")).AgentId;
        var discordWatchdog = (await CreateSuspendedAgentAsync(harness, "Discord Watch", "agent-discord-watch")).AgentId;

        var (dcPub, dcPriv) = Ed25519.KeyPairFromSeed(Enumerable.Range(31, 32).Select(i => (byte)i).ToArray());
        router.SetSecret("sl-sec", "slack-secret");
        router.SetSecret("dc-sec", Convert.ToHexStringLower(dcPub));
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
            Assert.Contains("\"status\":\"ignored\"", res.Body, StringComparison.Ordinal);
        }
        Assert.Empty(server.RequestBodies);

        var mentionBody = """{"type":"event_callback","event_id":"EvReal1","event":{"type":"app_mention","channel":"C100","user":"U42","text":"check build","ts":"2.1"}}""";
        var mentionRes = await slack.HandleInboundAsync(SlackHeaders("slack-secret", ts, mentionBody), Encoding.UTF8.GetBytes(mentionBody), Ct);
        Assert.Equal(200, mentionRes.StatusCode);
        Assert.Contains("\"triggersFired\":1", mentionRes.Body, StringComparison.Ordinal);
        await WaitForAgentEnvelopeAsync(harness, slackWatchdog, env => env.Body.Contains("check build", StringComparison.Ordinal));

        var discordBody = """{"id":"dc-msg-1","channel_id":"D100","content":"hello discord","author":{"id":"du1","username":"alice"}}""";
        var discordRes = await discord.HandleInboundAsync(
            DiscordEd25519Headers(dcPriv, ts, Encoding.UTF8.GetBytes(discordBody)),
            Encoding.UTF8.GetBytes(discordBody),
            Ct);
        Assert.Equal(200, discordRes.StatusCode);
        Assert.Contains("\"triggersFired\":1", discordRes.Body, StringComparison.Ordinal);
        await WaitForAgentEnvelopeAsync(harness, discordWatchdog, env => env.Body.Contains("hello discord", StringComparison.Ordinal));

        await harness.Agents.GetByAgent(targetAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(slackWatchdog)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(discordWatchdog)!.WhenIdle().WaitAsync(Ct);
    }

    [Fact]
    public async Task FeishuAdapter_VerifiesChallengeDecryptsEnvelopesFiltersBotsAndSignsOutbound()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            if (body.Contains("run status", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("All checks passed.");
            return V050TestHelpers.TextSse("Feishu ack");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);

        var feishuAgent = (await CreateSuspendedAgentAsync(harness, "Feishu Agent", "agent-feishu")).AgentId;
        var larkAgent = (await CreateSuspendedAgentAsync(harness, "Lark Agent", "agent-lark")).AgentId;
        var triggerAgent = (await CreateSuspendedAgentAsync(harness, "Feishu Trigger Agent", "agent-feishu-trig")).AgentId;

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(harness.Ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        var feishu = new FeishuChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(feishu);

        await using var listener = new ChannelWebhookListener([github, slack, discord, feishu]);
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);
        var baseUrl = $"http://127.0.0.1:{port}";

        router.SetSecret("feishu-sec", "feishu-secret-key");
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

        // 2. url_verification with valid X-Lark-Signature succeeds even with trailing slash.
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var larkSig = ComputeLarkSignature(ts, "nonce-1", "feishu-secret-key", challengeJson);
        using (var sigChallengeReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/feishu/")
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
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(staleTokenReq, Ct)).StatusCode);
        }

        // 4. Schema 2.0 im.message.receive_v1 wakes agent, fires trigger, and emits signed outbound JSON without unused Bearer header.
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

        await WaitForAgentEnvelopeAsync(harness, feishuAgent, env => env.Body == "run status");
        await WaitForAgentEnvelopeAsync(harness, triggerAgent, env => env.IdempotencyKey == "trigger:fs-trig:om_1");

        (string Path, string? Authorization, string Body) fsOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out fsOutbound), Ct, timeoutMs: 8000);
        Assert.Equal("/feishu-out", fsOutbound.Path);
        Assert.Null(fsOutbound.Authorization);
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
        await WaitForAgentEnvelopeAsync(harness, larkAgent, env => env.Body == "encrypted hello");
        await harness.Agents.GetByAgent(feishuAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(larkAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(triggerAgent)!.WhenIdle().WaitAsync(Ct);

        var llmCallsBeforeIgnores = server.RequestBodies.Count;
        var botBody = """{"schema":"2.0","header":{"event_id":"ev-bot","event_type":"im.message.receive_v1","token":"feishu-secret-key"},"event":{"sender":{"sender_type":"app","sender_id":{"open_id":"ou_app"}},"message":{"message_id":"om_bot","chat_id":"oc_chat1","message_type":"text","content":"{\"text\":\"self\"}"}}}""";
        var imageBody = """{"schema":"2.0","header":{"event_id":"ev-img","event_type":"im.message.receive_v1","token":"feishu-secret-key"},"event":{"sender":{"sender_type":"user","sender_id":{"open_id":"ou_u"}},"message":{"message_id":"om_img","chat_id":"oc_chat1","message_type":"image","content":"{}"}}}""";
        foreach (var ignoredBody in new[] { botBody, imageBody })
        {
            var resp = await http.PostAsync($"{baseUrl}/webhooks/feishu", new StringContent(ignoredBody, Encoding.UTF8, "application/json"), Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("\"status\":\"ignored\"", await resp.Content.ReadAsStringAsync(Ct));
        }

        await harness.Agents.GetByAgent(feishuAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(larkAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(triggerAgent)!.WhenIdle().WaitAsync(Ct);
        Assert.Equal(llmCallsBeforeIgnores, server.RequestBodies.Count);
    }

    [Fact]
    public async Task DingTalkAdapter_VerifiesHeaderAndQuerySignReturnsCallbackTextAndSignsOutboundUrl()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            if (body.Contains("build status?", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("DingTalk reply ok");
            return V050TestHelpers.TextSse("DingTalk ack");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);

        var dtAgent = (await CreateSuspendedAgentAsync(harness, "DingTalk Agent", "agent-dingtalk")).AgentId;
        var dtWatch = (await CreateSuspendedAgentAsync(harness, "DingTalk Watch", "agent-dt-watch")).AgentId;

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(harness.Ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        var dingtalk = new DingTalkChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(dingtalk);

        await using var listener = new ChannelWebhookListener([github, slack, discord, dingtalk]);
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);
        var baseUrl = $"http://127.0.0.1:{port}";

        const string secret = "SEC-dingtalk-secret";
        router.SetSecret("dt-sec", secret);
        router.Bind(new ChannelBinding("dt-bind", "dingtalk", "conv-1", dtAgent, SecretRef: "dt-sec", OutboundUrl: outboundSink.UrlFor("/dt-out?access_token=abc")));
        router.AddTrigger(new AutomationTriggerRule("dt-trig", "DT Trigger", "dingtalk", "text", dtWatch, "DT: {summary}"));

        using var http = new HttpClient();
        var inboundBody = """{"conversationId":"conv-1","msgId":"dt-m1","senderStaffId":"staff-1","senderNick":"Zhang","msgtype":"text","text":{"content":"build status?"}}""";

        // Missing or stale timestamp (> 3,600,000 ms) returns 401.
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

        // Valid request via headers returns empty HTTP 200 text/plain, wakes agent, and signs outbound query params without Bearer header.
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
            Assert.Equal("text/plain", okResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("", await okResp.Content.ReadAsStringAsync(Ct));
        }

        // Ignored/empty-text DingTalk callback also returns empty HTTP 200 text/plain.
        var emptyDtBody = """{"conversationId":"conv-1","msgId":"dt-empty","senderStaffId":"staff-1","msgtype":"picture"}""";
        using (var emptyReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/dingtalk")
        {
            Content = new StringContent(emptyDtBody, Encoding.UTF8, "application/json"),
        })
        {
            emptyReq.Headers.Add("timestamp", freshMs);
            emptyReq.Headers.Add("sign", DingTalkChannelAdapter.ComputeSign(secret, freshMs));
            var emptyResp = await http.SendAsync(emptyReq, Ct);
            Assert.Equal(HttpStatusCode.OK, emptyResp.StatusCode);
            Assert.Equal("text/plain", emptyResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("", await emptyResp.Content.ReadAsStringAsync(Ct));
        }

        // Query-parameter fallback (timestamp & sign in query string) also authenticates cleanly with empty 200 ACK.
        var queryBody = """{"conversationId":"conv-1","msgId":"dt-m2","senderStaffId":"staff-2","senderNick":"Li","msgtype":"text","text":{"content":"query auth check"}}""";
        var querySign = Uri.EscapeDataString(DingTalkChannelAdapter.ComputeSign(secret, freshMs));
        var queryResp = await http.PostAsync(
            $"{baseUrl}/webhooks/dingtalk?timestamp={freshMs}&sign={querySign}",
            new StringContent(queryBody, Encoding.UTF8, "application/json"),
            Ct);
        Assert.Equal(HttpStatusCode.OK, queryResp.StatusCode);
        Assert.Equal("text/plain", queryResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("", await queryResp.Content.ReadAsStringAsync(Ct));

        await WaitForAgentEnvelopeAsync(harness, dtAgent, env => env.IdempotencyKey == "dt-bind:dt-m2");
        await WaitForAgentEnvelopeAsync(harness, dtWatch, env => env.IdempotencyKey == "trigger:dt-trig:dt-m1");

        (string Path, string? Authorization, string Body) dtOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out dtOutbound) && dtOutbound.Body.Contains("DingTalk reply ok", StringComparison.Ordinal), Ct, timeoutMs: 8000);
        Assert.Null(dtOutbound.Authorization);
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

        await harness.Agents.GetByAgent(dtAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(dtWatch)!.WhenIdle().WaitAsync(Ct);
    }

    [Fact]
    public async Task WeComAdapter_VerifiesGetEchoStrDecryptsXmlAndSignedJsonAndSendsOutbound()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            if (body.Contains("hello wecom", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("Reply from agent");
            return V050TestHelpers.TextSse("WeCom ack");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);

        var wcAgent = (await CreateSuspendedAgentAsync(harness, "WeCom Agent", "agent-wecom")).AgentId;
        var wcWatch = (await CreateSuspendedAgentAsync(harness, "WeCom Watch", "agent-wc-watch")).AgentId;

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(harness.Ctx);
        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        var wecom = new WeComChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(wecom);

        await using var listener = new ChannelWebhookListener([github, slack, discord, wecom]);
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

        // 1. GET /webhooks/wecom preserves unescaped '+' in Base64 echostr, verifies SHA1, and decrypts echostr.
        string echoCipher;
        var echoSeed = 0;
        do
        {
            echoCipher = EncryptWeCom(encodingAesKey, $"echo+{echoSeed++}+wecom", receiveId);
        }
        while (!echoCipher.Contains('+', StringComparison.Ordinal) && echoSeed < 64);

        var echoSig = ComputeWeComSha1(wecomToken, ts, nonce, echoCipher);
        var echoResp = await http.GetAsync(
            $"{baseUrl}/webhooks/wecom?msg_signature={Uri.EscapeDataString(echoSig)}&timestamp={ts}&nonce={nonce}&echostr={echoCipher}",
            Ct);
        Assert.Equal(HttpStatusCode.OK, echoResp.StatusCode);
        Assert.Equal("text/plain", echoResp.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("echo+", await echoResp.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var badEchoResp = await http.GetAsync(
            $"{baseUrl}/webhooks/wecom?msg_signature=0000000000000000000000000000000000000000&timestamp={ts}&nonce={nonce}&echostr={Uri.EscapeDataString(echoCipher)}",
            Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, badEchoResp.StatusCode);

        // 2. POST /webhooks/wecom encrypted XML returns empty 200 plain text, wakes real agent, fires trigger, and sends outbound text.
        var innerXml = "<xml><ToUserName><![CDATA[corp-1]]></ToUserName><FromUserName><![CDATA[wc-user1]]></FromUserName><MsgType><![CDATA[text]]></MsgType><Content><![CDATA[hello wecom]]></Content><MsgId>wc-msg-1</MsgId><ChatId><![CDATA[wc-chat-1]]></ChatId></xml>";
        var encryptedXmlCipher = EncryptWeCom(encodingAesKey, innerXml, receiveId);
        var outerXml = $"<xml><ToUserName><![CDATA[corp-1]]></ToUserName><Encrypt><![CDATA[{encryptedXmlCipher}]]></Encrypt></xml>";
        var xmlSig = ComputeWeComSha1(wecomToken, ts, nonce, encryptedXmlCipher);
        var xmlResp = await http.PostAsync(
            $"{baseUrl}/webhooks/wecom?msg_signature={Uri.EscapeDataString(xmlSig)}&timestamp={ts}&nonce={nonce}",
            new StringContent(outerXml, Encoding.UTF8, "application/xml"),
            Ct);
        Assert.Equal(HttpStatusCode.OK, xmlResp.StatusCode);
        Assert.Equal("", await xmlResp.Content.ReadAsStringAsync(Ct));

        await WaitForAgentEnvelopeAsync(harness, wcAgent, env => env.Body == "hello wecom");
        await WaitForAgentEnvelopeAsync(harness, wcWatch, env => env.IdempotencyKey == "trigger:wc-trig:wc-msg-1");

        (string Path, string? Authorization, string Body) wcOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out wcOutbound), Ct, timeoutMs: 8000);
        Assert.Equal("/wc-out", wcOutbound.Path);
        Assert.Contains("Reply from agent", wcOutbound.Body);

        // Outbound with raw webhook key secret appends ?key=... and omits Bearer header.
        await router.SendOutboundAsync(new ChannelOutboundMessage("wc-bot-bind", "Alert"), Ct);
        (string Path, string? Authorization, string Body) botOutbound = default;
        await V050TestHelpers.WaitUntilAsync(() => outboundSink.Received.TryDequeue(out botOutbound), Ct);
        Assert.Equal("/wc-robot?key=raw-robot-key", botOutbound.Path);
        Assert.Null(botOutbound.Authorization);
        Assert.Contains("Alert", botOutbound.Body);

        // 3. Official WeCom SHA1 JSON succeeds with empty 200 body; unsigned/HMAC JSON & missing-chatId fail-open attempts return 401.
        var jsonMsg = """{"chatid":"wc-chat-1","msgid":"wc-json-1","msgtype":"text","from":{"userid":"wc-u2"},"text":{"content":"json hello"}}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync($"{baseUrl}/webhooks/wecom", new StringContent(jsonMsg, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        using (var signedJsonReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/wecom")
        {
            Content = new StringContent(jsonMsg, Encoding.UTF8, "application/json"),
        })
        {
            signedJsonReq.Headers.Add("timestamp", ts);
            signedJsonReq.Headers.Add("nonce", nonce);
            signedJsonReq.Headers.Add("x-wecom-signature", ComputeWeComSha1(wecomToken, ts, nonce, jsonMsg));
            var signedJsonResp = await http.SendAsync(signedJsonReq, Ct);
            Assert.Equal(HttpStatusCode.OK, signedJsonResp.StatusCode);
            Assert.Equal("", await signedJsonResp.Content.ReadAsStringAsync(Ct));
        }
        await WaitForAgentEnvelopeAsync(harness, wcAgent, env => env.IdempotencyKey == "wc-bind:wc-json-1" && env.Body == "json hello");

        // Non-official HMAC-SHA256 JSON must be rejected.
        var hmacJsonMsg = """{"chatid":"wc-chat-1","msgid":"wc-json-2","msgtype":"text","from":{"userid":"wc-u3"},"text":{"content":"json hmac rejected"}}""";
        using (var hmacJsonReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/wecom")
        {
            Content = new StringContent(hmacJsonMsg, Encoding.UTF8, "application/json"),
        })
        {
            hmacJsonReq.Headers.Add("timestamp", ts);
            hmacJsonReq.Headers.Add("nonce", nonce);
            hmacJsonReq.Headers.Add("x-wecom-signature", "sha256=" + V050TestHelpers.ComputeHmacHex(wecomToken, hmacJsonMsg));
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(hmacJsonReq, Ct)).StatusCode);
        }

        // Non-wildcard binding must reject messages omitting chatid / ToUserName (no fail-open).
        var missingChatJson = """{"msgid":"wc-json-nochat","msgtype":"text","from":{"userid":"wc-u4"},"text":{"content":"no chat"}}""";
        using (var noChatReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/webhooks/wecom")
        {
            Content = new StringContent(missingChatJson, Encoding.UTF8, "application/json"),
        })
        {
            noChatReq.Headers.Add("timestamp", ts);
            noChatReq.Headers.Add("nonce", nonce);
            noChatReq.Headers.Add("x-wecom-signature", ComputeWeComSha1(wecomToken, ts, nonce, missingChatJson));
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(noChatReq, Ct)).StatusCode);
        }

        await harness.Agents.GetByAgent(wcAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(wcWatch)!.WhenIdle().WaitAsync(Ct);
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

        var profile = await CreateSuspendedAgentAsync(harness, "real-channel-agent", "agent-real-turn");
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
            ev.Data is AgentEnvelopePayload payload && payload.Envelope.TrustLevel == MessageTrustLevel.ExternalAgent);

        // Turn 2: silent conclude -> zero assistant text -> MUST NOT re-send Turn 1 reply or "Turn ... completed".
        var body2 = """{"type":"event_callback","event_id":"EvRealTurn2","event":{"type":"message","channel":"C_REAL","user":"U1","text":"silent prompt","ts":"10.2"}}""";
        var res2 = await slack.HandleInboundAsync(SlackHeaders("real-secret", ts, body2), Encoding.UTF8.GetBytes(body2), Ct);
        Assert.Equal(200, res2.StatusCode);
        await V050TestHelpers.WaitUntilAsync(() => Volatile.Read(ref llmCall) >= 2, Ct);
        await agent.WhenIdle().WaitAsync(Ct);
        await Task.Delay(100, Ct);
        Assert.Empty(postedTexts);

        // Turn 3 -> immediate Turn 4: synchronous capture preserves Turn 3 reply text even while Turn 4 overwrites/appends later.
        Volatile.Write(ref gateOutbound, true);
        var body3 = """{"type":"event_callback","event_id":"EvRealTurn3","event":{"type":"message","channel":"C_REAL","user":"U1","text":"third prompt","ts":"10.3"}}""";
        var res3 = await slack.HandleInboundAsync(SlackHeaders("real-secret", ts, body3), Encoding.UTF8.GetBytes(body3), Ct);
        Assert.Equal(200, res3.StatusCode);
        await outboundGateEntered.Task.WaitAsync(Ct);

        Volatile.Write(ref gateOutbound, false);
        var body4 = """{"type":"event_callback","event_id":"EvRealTurn4","event":{"type":"message","channel":"C_REAL","user":"U1","text":"fourth prompt","ts":"10.4"}}""";
        var res4 = await slack.HandleInboundAsync(SlackHeaders("real-secret", ts, body4), Encoding.UTF8.GetBytes(body4), Ct);
        Assert.Equal(200, res4.StatusCode);
        await V050TestHelpers.WaitUntilAsync(() => Volatile.Read(ref llmCall) >= 4, Ct);
        await agent.WhenIdle().WaitAsync(Ct);

        releaseOutboundGate.TrySetResult();
        await V050TestHelpers.WaitUntilAsync(() => postedTexts.Count >= 2, Ct, timeoutMs: 5000);
        Assert.Equal(["Turn 3 real reply", "Turn 4 captured reply"], [.. postedTexts]);
    }

    [Fact]
    public async Task WebhookListener_Returns503WhenConcurrencyGateIsFull()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var bus = new FaultInjectingMessageBus(ctx);
        await using var router = new ExternalChannelRouter(ctx);
        var agentId = AgentId.Create("agent-gate");
        router.SetSecret("sl-sec", "gate-secret");
        router.Bind(new ChannelBinding("sl-gate", "slack", "C_GATE", agentId, SecretRef: "sl-sec"));

        var github = new WebhookChannelAdapter(router, () => new HttpClient());
        var slack = new SlackChannelAdapter(router, () => new HttpClient());
        var discord = new DiscordChannelAdapter(router, () => new HttpClient());
        await using var listener = new ChannelWebhookListener([github, slack, discord], maxConcurrentRequests: 1);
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
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            if (body.Contains("hi2", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("will fail");
            if (body.Contains("hi3", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("slow reply");
            return V050TestHelpers.TextSse("ok after retry");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);

        var mainAgent = (await CreateSuspendedAgentAsync(harness, "Main Retry", "agent-retry")).AgentId;
        var watchAgent = (await CreateSuspendedAgentAsync(harness, "Iso Watch", "agent-iso-watch")).AgentId;

        await using var router = new ExternalChannelRouter(harness.Ctx);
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

        // 1. Transient failure recovers on 2nd attempt via real runtime turn.
        await router.DispatchInboundAsync(new ChannelInboundMessage("sl-retry", "slack", "C_RETRY", "m-retry-1", "u1", "U1", "hi1", 1000, "t1"), Ct);
        await V050TestHelpers.WaitUntilAsync(() => Volatile.Read(ref attemptCount) >= 2, Ct, timeoutMs: 8000);
        Assert.Equal(2, attemptCount);
        await harness.Agents.GetByAgent(mainAgent)!.WhenIdle().WaitAsync(Ct);

        // 2. Exhausted retries log warning and emit Custom failure event on real bus.
        var customEvents = new ConcurrentQueue<AgentRuntimeEvent>();
        using var customSub = harness.Bus.Subscribe(new AgentEventSubscription("sub-custom", default, null, [AgentRuntimeEventKind.Custom], false), ev =>
        {
            customEvents.Enqueue(ev);
            return ValueTask.CompletedTask;
        });

        alwaysFail = true;
        var d2 = await router.DispatchInboundAsync(new ChannelInboundMessage("sl-retry", "slack", "C_RETRY", "m-retry-2", "u1", "U1", "hi2", 1002, "t2"), Ct);
        await V050TestHelpers.WaitUntilAsync(() => !customEvents.IsEmpty, Ct, timeoutMs: 8000);
        var corr2 = harness.Agents.GetByAgent(mainAgent)!.Session.SnapshotEvents()
            .Select(e => e.Data).OfType<AgentEnvelopePayload>().Last(p => p.Envelope.EnvelopeId == d2.EnvelopeId).Envelope.CorrelationId!;
        Assert.Contains(customEvents, ev => ev.Kind == AgentRuntimeEventKind.Custom && ev.CorrelationId == corr2);
        Assert.Contains(harness.Ctx.Root.Logger.Buffer, msg => msg.Text.Contains("Outbound channel reply failed for binding 'sl-retry'", StringComparison.Ordinal));
        await harness.Agents.GetByAgent(mainAgent)!.WhenIdle().WaitAsync(Ct);

        // 3. Blocked outbound reply worker does not stall automation trigger worker waking real watchAgent.
        alwaysFail = false;
        blockNextOutbound = true;
        await router.DispatchInboundAsync(new ChannelInboundMessage("sl-retry", "slack", "C_RETRY", "m-iso-3", "u1", "U1", "hi3", 1004, "t3"), Ct);
        await outboundEntered.Task.WaitAsync(Ct);
        await harness.Agents.GetByAgent(mainAgent)!.WhenIdle().WaitAsync(Ct);

        await harness.Bus.PublishEventAsync(new AgentRuntimeEvent("e-iso-trig", mainAgent, null, AgentRuntimeEventKind.TurnFailed, "boom", 1006), Ct);
        await WaitForAgentEnvelopeAsync(harness, watchAgent, env => env.Body.Contains("boom", StringComparison.Ordinal));
        await harness.Agents.GetByAgent(watchAgent)!.WhenIdle().WaitAsync(Ct);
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

    [Fact]
    public async Task FeishuAndDingTalk_PreferOutboundSignSecretAndSupportEncryptKeyOnlyWithoutVerificationToken()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(body =>
        {
            if (body.Contains("split-fs", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("Feishu split sign ok");
            if (body.Contains("split-dt", StringComparison.Ordinal))
                return V050TestHelpers.TextSse("DingTalk split sign ok");
            return V050TestHelpers.TextSse("Encrypted only ok");
        }, Ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var fsAgent = (await CreateSuspendedAgentAsync(harness, "Feishu Split", "agent-fs-split")).AgentId;
        var dtAgent = (await CreateSuspendedAgentAsync(harness, "DingTalk Split", "agent-dt-split")).AgentId;
        var encOnlyAgent = (await CreateSuspendedAgentAsync(harness, "Feishu EncOnly", "agent-fs-enc-only")).AgentId;

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(harness.Ctx);
        var feishu = new FeishuChannelAdapter(router, () => new HttpClient());
        var dingtalk = new DingTalkChannelAdapter(router, () => new HttpClient());
        using var r1 = router.RegisterAdapter(feishu);
        using var r2 = router.RegisterAdapter(dingtalk);

        router.SetSecret("fs-split", "fs-inbound-secret");
        router.SetSecret("fs-split:signSecret", "fs-outbound-sign-secret");
        router.SetSecret("dt-split", "dt-inbound-secret");
        router.SetSecret("dt-split:signSecret", "dt-outbound-sign-secret");
        router.SetSecret("fs-enc-only:encryptKey", "feishu-aes-only-key");

        Assert.Equal(["dt-split", "fs-split"], router.ListSecretRefs());

        router.Bind(new ChannelBinding("fs-split-b", "feishu", "oc_split", fsAgent, SecretRef: "fs-split", OutboundUrl: outboundSink.UrlFor("/fs-split-out")));
        router.Bind(new ChannelBinding("dt-split-b", "dingtalk", "conv_split", dtAgent, SecretRef: "dt-split", OutboundUrl: outboundSink.UrlFor("/dt-split-out")));
        router.Bind(new ChannelBinding("fs-enc-b", "feishu", "oc_enc_only", encOnlyAgent, SecretRef: "fs-enc-only"));
        Assert.True(router.HasSecret(Assert.Single(router.ListBindings(), b => b.BindingId == "fs-enc-b")));

        // Encrypted Feishu callback works when ONLY <secretRef>:encryptKey is configured and payload contains standard header.token.
        var encInner = """{"schema":"2.0","header":{"event_id":"ev-enc-only","event_type":"im.message.receive_v1","token":"feishu-default-token"},"event":{"sender":{"sender_type":"user","sender_id":{"open_id":"ou_1"}},"message":{"message_id":"om_enc1","chat_id":"oc_enc_only","message_type":"text","content":"{\"text\":\"enc-only hello\"}"}}}""";
        var encEnvelope = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { encrypt = EncryptFeishu("feishu-aes-only-key", encInner) }));
        var encRes = await feishu.HandleInboundAsync(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), encEnvelope, Ct);
        Assert.Equal(200, encRes.StatusCode);
        await WaitForAgentEnvelopeAsync(harness, encOnlyAgent, env => env.Body == "enc-only hello");

        // Distinct inbound vs outbound signSecret on Feishu.
        var fsInBody = """{"schema":"2.0","header":{"event_id":"ev-fs-split","event_type":"im.message.receive_v1","token":"fs-inbound-secret"},"event":{"sender":{"sender_type":"user","sender_id":{"open_id":"ou_2"}},"message":{"message_id":"om_sp1","chat_id":"oc_split","message_type":"text","content":"{\"text\":\"split-fs\"}"}}}""";
        var fsRes = await feishu.HandleInboundAsync(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), Encoding.UTF8.GetBytes(fsInBody), Ct);
        Assert.Equal(200, fsRes.StatusCode);

        // Distinct inbound vs outbound signSecret on DingTalk.
        var dtMs = router.Clock.GetUtcNow().ToUnixTimeMilliseconds().ToString();
        var dtHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["timestamp"] = dtMs,
            ["sign"] = DingTalkChannelAdapter.ComputeSign("dt-inbound-secret", dtMs),
        };
        var dtInBody = """{"conversationId":"conv_split","msgId":"dt-sp1","senderStaffId":"u-dt","senderNick":"Wei","msgtype":"text","text":{"content":"split-dt"}}""";
        var dtRes = await dingtalk.HandleInboundAsync(dtHeaders, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), Encoding.UTF8.GetBytes(dtInBody), Ct);
        Assert.Equal(200, dtRes.StatusCode);

        var received = new List<(string Path, string Body)>();
        await V050TestHelpers.WaitUntilAsync(() =>
        {
            while (outboundSink.Received.TryDequeue(out var item))
                received.Add((item.Path, item.Body));
            return received.Count >= 2;
        }, Ct, timeoutMs: 8000);

        var fsOut = Assert.Single(received, r => r.Path.StartsWith("/fs-split-out", StringComparison.Ordinal));
        using (var fsOutDoc = JsonDocument.Parse(fsOut.Body))
        {
            var outTs = fsOutDoc.RootElement.GetProperty("timestamp").GetString()!;
            Assert.Equal(FeishuChannelAdapter.ComputeOutboundSign("fs-outbound-sign-secret", outTs), fsOutDoc.RootElement.GetProperty("sign").GetString());
        }

        var dtOut = Assert.Single(received, r => r.Path.StartsWith("/dt-split-out", StringComparison.Ordinal));
        var dtQuery = dtOut.Path.Split('?', 2)[1].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        Assert.True(DingTalkChannelAdapter.VerifySignature("dt-outbound-sign-secret", dtQuery["timestamp"], dtQuery["sign"], DateTimeOffset.UtcNow));

        await harness.Agents.GetByAgent(fsAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(dtAgent)!.WhenIdle().WaitAsync(Ct);
        await harness.Agents.GetByAgent(encOnlyAgent)!.WhenIdle().WaitAsync(Ct);
    }

    [Fact]
    public async Task ChannelBindingMetadata_EnforcesAutoReplySuppressionAndVerifiedOwnerTrust()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(_ => V050TestHelpers.TextSse("Done"), Ct);
        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var targetAgent = (await CreateSuspendedAgentAsync(harness, "Meta Agent", "agent-meta")).AgentId;

        await using var outboundSink = new LoopbackWebhookCapture();
        await using var router = new ExternalChannelRouter(harness.Ctx);
        using var adapterReg = router.RegisterAdapter(new SlackChannelAdapter(router, () => new HttpClient()));
        using var toolsReg = ChannelTools.Apply(harness.Ctx, router);

        // channel_bind omits metadata/trustLevel so LLM tools cannot self-escalate trust.
        var bindProps = harness.Tools.Get(ChannelTools.ChannelBindTool)!.Parameters["properties"]!.AsObject();
        Assert.False(bindProps.ContainsKey("metadata"));
        Assert.False(bindProps.ContainsKey("trustLevel"));
        Assert.False(bindProps.ContainsKey("trustedOwnerPrincipalId"));

        router.Bind(new ChannelBinding(
            "meta-bind",
            "slack",
            "C_META",
            targetAgent,
            OutboundUrl: outboundSink.UrlFor("/meta-out"),
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["trustLevel"] = nameof(MessageTrustLevel.OwnerHuman),
                ["trustedOwnerPrincipalId"] = "owner-u1",
                ["autoReply"] = "false",
            }));

        await router.DispatchInboundAsync(new ChannelInboundMessage(
            "meta-bind", "slack", "C_META", "m-owner-ok", "owner-u1", "Owner", "owner verified", 1000,
            Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-dsh-signature-verified"] = "true" }), Ct);
        await router.DispatchInboundAsync(new ChannelInboundMessage(
            "meta-bind", "slack", "C_META", "m-other", "stranger-u2", "Stranger", "stranger verified", 1001,
            Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-dsh-signature-verified"] = "true" }), Ct);
        await router.DispatchInboundAsync(new ChannelInboundMessage(
            "meta-bind", "slack", "C_META", "m-unverified", "owner-u1", "Owner", "owner unverified", 1002), Ct);

        await WaitForAgentEnvelopeAsync(harness, targetAgent, env => env.IdempotencyKey == "meta-bind:m-unverified");
        await harness.Agents.GetByAgent(targetAgent)!.WhenIdle().WaitAsync(Ct);

        var envelopes = harness.Agents.GetByAgent(targetAgent)!.Session.SnapshotEvents()
            .Select(e => e.Data).OfType<AgentEnvelopePayload>().Select(p => p.Envelope).ToList();
        Assert.Equal(MessageTrustLevel.OwnerHuman, envelopes.Single(e => e.IdempotencyKey == "meta-bind:m-owner-ok").TrustLevel);
        Assert.Equal(MessageTrustLevel.ExternalAgent, envelopes.Single(e => e.IdempotencyKey == "meta-bind:m-other").TrustLevel);
        Assert.Equal(MessageTrustLevel.ExternalAgent, envelopes.Single(e => e.IdempotencyKey == "meta-bind:m-unverified").TrustLevel);
        Assert.Empty(outboundSink.Received);
    }

    [Fact]
    public async Task WebhookListener_HidesInternalErrorsDrainsFaultsAndPluginStartupCleansUpOnFailure()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var throwingAdapter = new ThrowingWebhookAdapter();
        await using var listener = new ChannelWebhookListener([throwingAdapter], logger: ctx.LoggerFor("channels"));
        var port = await listener.StartListenerAsync(0, cancellationToken: Ct);

        using (var http = new HttpClient { BaseAddress = listener.BaseUri })
        {
            var resp = await http.PostAsync("/webhooks/boom", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync(Ct);
            Assert.Contains("Internal server error.", body, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive-db-password", body, StringComparison.Ordinal);
            Assert.Contains(ctx.Root.Logger.Buffer, msg => msg.Text.Contains("sensitive-db-password", StringComparison.Ordinal));
        }

        // Abrupt client disconnect during shutdown never throws from StopAsync.
        using (var rawSocket = new TcpClient())
        {
            await rawSocket.ConnectAsync(IPAddress.Loopback, port, Ct);
            await using var rawStream = rawSocket.GetStream();
            await rawStream.WriteAsync(Encoding.ASCII.GetBytes("POST /webhooks/boom HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 100\r\n\r\n{"), Ct);
            await rawStream.FlushAsync(Ct);
        }
        await listener.StopAsync();

        // Plugin.ApplyAsync cleans up router/listener registration cleanly when binding an occupied port fails.
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var failCtx = home.CreateContext();
        _ = new SessionStore(failCtx);
        _ = new SystemPrompt(failCtx, new SystemPromptConfig());
        _ = new ToolRuntime(failCtx);
        _ = CommandsService.Register(failCtx);
        var channelsPlugin = new Dsh.Channels.Plugin("@deepseek-ai/dsh-channels");

        await Assert.ThrowsAnyAsync<Exception>(() => channelsPlugin.ApplyAsync(
            failCtx,
            new ChannelsPluginConfig { ListenHost = "127.0.0.1", ListenPort = occupiedPort },
            Ct));
        Assert.Null(failCtx.Get<ChannelWebhookListener>("channelWebhookListener", false));
        Assert.Null(failCtx.Get<IExternalChannelRouter>());
        Assert.Null(failCtx.Get<ToolRuntime>(ToolRuntime.ServiceName, false)?.Get(ChannelTools.ChannelBindTool));
    }

    [Fact]
    public async Task SecretBoundaries_IgnoreMetadataPlaintext_SeparateInboundVsOutboundHasSecret_AndUseAgentSpawnHint()
    {
        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root);
        var callerHandle = await harness.Agents.Create(new CreateAgentOptions(SessionId.Create("sec-main")), Ct);
        using var callerOwnership = callerHandle.Dispose;
        var agent = await CreateSuspendedAgentAsync(harness, "Bound Agent", "bound-agent");

        await using var router = new ExternalChannelRouter(harness.Ctx);
        router.SetSecret("outbound-only-ref:signSecret", "dt-outbound-only");
        router.Bind(new ChannelBinding("out-only", "dingtalk", "conv_out", agent.AgentId, SecretRef: "outbound-only-ref"));
        router.Bind(new ChannelBinding(
            "meta-ignored",
            "feishu",
            "oc_meta",
            agent.AgentId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["secret"] = "plaintext-secret",
                ["signSecret"] = "plaintext-sign",
                ["encryptKey"] = "plaintext-aes",
            }));

        var outboundBinding = Assert.Single(router.ListBindings(), b => b.BindingId == "out-only");
        Assert.False(router.HasSecret(outboundBinding));
        Assert.True(router.HasOutboundSecret(outboundBinding));

        var metaBinding = Assert.Single(router.ListBindings(), b => b.BindingId == "meta-ignored");
        Assert.False(router.HasSecret(metaBinding));
        Assert.Null(router.ResolveSecret(metaBinding));

        using var reg = ChannelTools.Apply(harness.Ctx, router);
        var listResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("list-sec"),
            Name = ChannelTools.ChannelBindTool,
            Arguments = JsonDocument.Parse("""{"action":"list"}""").RootElement,
            Agent = callerHandle.Agent,
            Signal = Ct,
        });
        var listed = Assert.IsType<ToolExecutionResult.Success>(listResult);
        var listedOut = listed.Value.GetProperty("bindings").EnumerateArray().Single(item => item.GetProperty("bindingId").GetString() == "out-only");
        Assert.False(listedOut.GetProperty("hasSecret").GetBoolean());
        Assert.True(listedOut.GetProperty("hasOutboundSecret").GetBoolean());

        var missingErr = Assert.Throws<ArgumentException>(() =>
            router.Bind(new ChannelBinding("bad-agent", "slack", "C1", AgentId.Create("missing-agent"))));
        Assert.Contains("agent_spawn", missingErr.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("persistent_agent_spawn", missingErr.Message, StringComparison.Ordinal);
    }

    private sealed class ThrowingWebhookAdapter : IWebhookInboundAdapter
    {
        public IReadOnlyList<string> Routes => ["/webhooks/boom"];

        public Task<WebhookHandleResult> HandleHttpAsync(
            string method,
            IReadOnlyDictionary<string, string> queryParams,
            IReadOnlyDictionary<string, string> headers,
            byte[] rawBody,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("leak sensitive-db-password");
    }

    private static Dictionary<string, string> DiscordEd25519Headers(byte[] privateKey, string ts, byte[] body)
    {
        var tsBytes = Encoding.UTF8.GetBytes(ts);
        var payload = new byte[tsBytes.Length + body.Length];
        tsBytes.CopyTo(payload, 0);
        body.CopyTo(payload.AsSpan(tsBytes.Length));
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["x-signature-timestamp"] = ts,
            ["x-signature-ed25519"] = Convert.ToHexStringLower(Ed25519.Sign(privateKey, payload)),
        };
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

    /** Fault-injection-only message bus for tests exercising concurrency gates, queue overflow, and transient SendAsync failures. */
    private sealed class FaultInjectingMessageBus : IAgentMessageBus
    {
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

        public FaultInjectingMessageBus(Context ctx) => ctx.Provide(IAgentMessageBus.ServiceName, this);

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

            return new AgentDeliveryResult(
                envelope.EnvelopeId,
                NextStatus ?? (envelope.WakeIfSuspended ? AgentDeliveryStatus.WokeAndDelivered : DefaultStatus),
                envelope.TargetAgentId);
        }

        public Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId) => [];

        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null)
        {
            var entry = (subscription, handler);
            lock (_gate)
                _subscriptions.Add(entry);
            return new CallbackDisposable(() =>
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
                    if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
                        break;
                }

                var rawText = Encoding.UTF8.GetString(buffer, 0, total);
                var split = rawText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var headerSection = split >= 0 ? rawText[..split] : rawText;
                var body = split >= 0 ? rawText[(split + 4)..] : "";
                var headerLines = headerSection.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var path = headerLines.Length > 0 && headerLines[0].Split(' ') is [_, var reqTarget, ..]
                    ? reqTarget
                    : "/";

                string? authorization = null;
                var contentLength = 0;
                foreach (var line in headerLines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0)
                        continue;
                    var name = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))
                        authorization = value;
                    else if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(value, out contentLength);
                }

                var remaining = contentLength - Encoding.UTF8.GetByteCount(body);
                if (remaining > 0)
                {
                    var extra = new byte[remaining];
                    var offset = 0;
                    while (offset < remaining)
                    {
                        var read = await stream.ReadAsync(extra.AsMemory(offset, remaining - offset), _cts.Token).ConfigureAwait(false);
                        if (read == 0)
                            break;
                        offset += read;
                    }
                    body += Encoding.UTF8.GetString(extra, 0, offset);
                }

                Received.Enqueue((path, authorization, body));
                var okBytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                await stream.WriteAsync(okBytes, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
        }
    }
}
