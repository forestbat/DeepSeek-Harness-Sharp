using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Inspection;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Plugins.Sandbox;
using Dsh.Plugins.TypeScript.Build;
using Dsh.Runtime;

namespace Dsh.Tests;

    public sealed class TypeScriptPluginTests
    {
        private const string Package = "test/typescript-minimal";
        private const string WorkerPackage = "test/typescript-worker";

    [Fact(Timeout = 60000)]
    public async Task CompiledTypeScriptPlugin_LoadsRegistersToolAndReceivesConfig()
    {
        var root = TempTree.CreateDirectory("ts-plugin");
        try
        {
            var plugins = Path.Combine(root, "plugins");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-fixture"), Path.Combine(plugins, "typescript-minimal"));
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                plugins:
                  "test/typescript-minimal":
                    prefix: custom
                """, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);

            var activation = app.Composition!.Find(Package);
            Assert.NotNull(activation);
            Assert.True(activation.State == ActivationState.Active, activation.Error);
            var prompt = await app.Ctx.Get<SystemPrompt>(SystemPrompt.ServiceName)!
                .Assemble(new AssembleContext());
            Assert.Contains(prompt.Sections, section => section.Name == "test:typescript-minimal"
                && section.Text == "TypeScript plugin prompt: custom");
            Assert.Contains(prompt.Sections, section => section.Name == "test:assembly-ts"
                && section.Text == "from-ts-assembly");
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            Assert.NotNull(tools.Get("ts_echo"));
            var inspectedTools = InspectCatalog.List(app.Ctx, null, InspectCatalog.Tool)["categories"]![0]!["items"]!.AsArray();
            Assert.Contains(inspectedTools, item => item!["name"]!.GetValue<string>() == "ts_echo");
            var inspectedEvents = InspectCatalog.List(app.Ctx, null, InspectCatalog.Event)["categories"]![0]!;
            Assert.True(inspectedEvents["available"]!.GetValue<bool>());
            Assert.Contains(inspectedEvents["items"]!.AsArray(),
                item => item!["name"]!.GetValue<string>() == typeof(Dsh.Agent.ToolChangeNotification).Name);

            var id = SessionId.Create(Guid.NewGuid().ToString("N"));
            var session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion, Id = id, Cwd = root, CreatedAt = 0, IsSeeded = false,
            });
            using var agent = new AgentLoopAgent(app.Ctx, id, new AgentOptions(), session, _ => 0);
            var sessionEvent = session.Append(new TurnStartPayload(1));
            var result = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "hi" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });

            Assert.False(result.IsError, string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text)));
            var text = string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));
            Assert.Equal("custom:hi", text);
            var success = Assert.IsType<ToolExecutionResult.Success>(result);
            Assert.Equal(2, success.Value.GetProperty("count").GetInt32());
            Assert.True(success.Value.GetProperty("events").GetInt32() >= 1);
            var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;
            var execution = await commands.Execute(agent, "/ts-echo hello",
                TestContext.Current.CancellationToken);
            Assert.NotNull(execution);
            var commandSuccess = Assert.IsType<CommandResult.Success>(execution.Result);
            Assert.Equal("custom: hello:ok", commandSuccess.Text);
            await app.Ctx.Parallel(new SessionEventNotification(session, sessionEvent));
            var eventExecution = await commands.Execute(agent, "/ts-event",
                TestContext.Current.CancellationToken);
            Assert.NotNull(eventExecution);
            Assert.Equal($"{id.Value}|turn/start|{sessionEvent.Seq}|1",
                Assert.IsType<CommandResult.Success>(eventExecution.Result).Text);
            var blocked = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "blocked" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.True(blocked.IsError);
            Assert.Contains("blocked by ts",
                string.Concat(blocked.Content.OfType<TextBlock>().Select(block => block.Text)));
            var guarded = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "guarded" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.True(guarded.IsError);
            Assert.Contains("guarded by ts",
                string.Concat(guarded.Content.OfType<TextBlock>().Select(block => block.Text)));
            var post = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "post" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.False(post.IsError);
            Assert.Equal("post:custom:post",
                string.Concat(post.Content.OfType<TextBlock>().Select(block => block.Text)));
            var context = Assert.Single(post.AdditionalContexts!);
            Assert.Equal("context-note",
                string.Concat(context.Content.OfType<TextBlock>().Select(block => block.Text)));
            var preStepMessage = MessageFactory.CreateUserText("hello");
            var preStepPayload = new PreStepPayload(agent, new List<UserMessage> { preStepMessage },
                1, 1, TestContext.Current.CancellationToken);
            var decision = await app.Ctx.Waterfall(new AgentPreStepNotification(preStepPayload),
                () => ValueTask.FromResult<object?>(
                    new PreStepDecision.Enter(new List<UserMessage> { preStepMessage })));
            var enter = Assert.IsType<PreStepDecision.Enter>(decision);
            Assert.NotEmpty(enter.Messages);
            var preStepExecution = await commands.Execute(agent, "/ts-prestep",
                TestContext.Current.CancellationToken);
            Assert.Equal("1:enter",
                Assert.IsType<CommandResult.Success>(preStepExecution!.Result).Text);
            var routed = await app.Ctx.Waterfall(
                new AgentRequestNotification(new AgentRequestPayload(agent, 1, 1,
                    TestContext.Current.CancellationToken)),
                () => ValueTask.FromResult<object?>(
                    new LlmCallConfig("base-provider", "base-model")));
            var routedConfig = Assert.IsType<LlmCallConfig>(routed);
            Assert.Equal("ts-provider", routedConfig.Provider);
            Assert.Equal("ts-model", routedConfig.Model);
            var requestExecution = await commands.Execute(agent, "/ts-request",
                TestContext.Current.CancellationToken);
            Assert.Equal("base-provider/base-model",
                Assert.IsType<CommandResult.Success>(requestExecution!.Result).Text);
            var llmExecution = await commands.Execute(agent, "/ts-llm",
                TestContext.Current.CancellationToken);
            Assert.Equal("ok",
                Assert.IsType<CommandResult.Success>(llmExecution!.Result).Text);
            var requestErrorDecision = await app.Ctx.Waterfall(
                new AgentRequestErrorNotification(new AgentRequestErrorPayload(agent, 1, 1, "p",
                    new LlmFailure("retry me", "TS_RETRY"), null, TestContext.Current.CancellationToken)),
                () => ValueTask.FromResult<object?>(null));
            Assert.IsType<RequestErrorAction.Retry>(requestErrorDecision);

            var sessionStore = app.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
            using var sessionEntry = sessionStore.Enter(session);
            var agentRegistry = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
            agentRegistry.Register(agent);
            await app.Ctx.Parallel(new AgentCreatedNotification(agent));
            async Task<string> RunCommand(string input)
            {
                var commandExecution = await commands.Execute(agent, input,
                    TestContext.Current.CancellationToken);
                Assert.NotNull(commandExecution);
                return Assert.IsType<CommandResult.Success>(commandExecution.Result).Text;
            }
            Assert.Equal($"{id.Value}:ctx", await RunCommand("/ts-agent-created"));
            var scopeText = await RunCommand($"/ts-scope {id.Value}");
            Assert.StartsWith($"{id.Value}|{id.Value}|", scopeText);
            Assert.Contains($"|{root}|", scopeText);
            Assert.Contains("|ok|hidden|", scopeText);
            Assert.True(int.Parse(scopeText.Split('|')[^1]) >= 1);
            var restricted = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "hi" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.True(restricted.IsError);
            Assert.Equal("cleared", await RunCommand("/ts-scope-clear"));
            var restored = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "hi" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.False(restored.IsError, string.Concat(restored.Content.OfType<TextBlock>().Select(block => block.Text)));
            Assert.Equal("guarded", await RunCommand($"/ts-scope-guard {id.Value}"));
            var guardedByScope = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "scoped" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.True(guardedByScope.IsError);
            Assert.Contains("blocked by scoped guard",
                string.Concat(guardedByScope.Content.OfType<TextBlock>().Select(block => block.Text)));
            Assert.Equal("cleared", await RunCommand("/ts-scope-guard-clear"));
            Assert.Equal("registered", await RunCommand($"/ts-scope-tool {id.Value}"));
            Assert.Null(tools.Get("ts_scoped"));
            var scopedToolResult = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_scoped",
                Arguments = JsonSerializer.SerializeToElement(new { text = "hi" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.False(scopedToolResult.IsError,
                string.Concat(scopedToolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            Assert.Equal("scoped:hi",
                string.Concat(scopedToolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            var unscopedToolResult = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_scoped",
                Arguments = JsonSerializer.SerializeToElement(new { text = "hi" }),
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.True(unscopedToolResult.IsError);
            Assert.Equal("cleared", await RunCommand("/ts-scope-tool-clear"));
            Assert.Equal($"0|1|true|{id.Value}", await RunCommand($"/ts-agent-inject {id.Value}"));
            Assert.Contains(agent.Inbox.NextStep,
                message => MessageText.Flatten(message.Content).Contains("from-ts", StringComparison.Ordinal));
            Assert.Equal("b1,a1|1|2|serial:5|bail:2|w:inner|undefined|child|ok|disposed|ok",
                await RunCommand("/ts-cordis"));
            Assert.Equal("base|replaced|changed>replaced|yes|replaced|none|ok",
                await RunCommand("/ts-settings"));
            var namespaceSection = Assert.IsAssignableFrom<IDictionary<string, object?>>(
                HarnessSettings.ReadPath(home, ["plugin_namespaces", "ts-test"]));
            Assert.Equal("replaced", namespaceSection["prefix"]);
            Assert.Equal("x", namespaceSection["extra"]);
            var sessionText = await RunCommand($"/ts-session {id.Value}");
            var sessionParts = sessionText.Split('|');
            Assert.Equal(id.Value, sessionParts[0]);
            Assert.Equal(root, sessionParts[1]);
            Assert.Equal(root, sessionParts[2]);
            Assert.Equal("test/custom", sessionParts[5]);
            Assert.True(int.Parse(sessionParts[7]) >= 1);
            Assert.Contains(session.SnapshotEvents(), sessionEvent => sessionEvent.Type == "test/custom");
            var createdSessionParts = (await RunCommand($"/ts-session-create {root}")).Split('|');
            Assert.NotEqual(id.Value, createdSessionParts[0]);
            Assert.Equal(root, createdSessionParts[1]);
            Assert.Equal("false", createdSessionParts[2]);
            var forkedParts = (await RunCommand($"/ts-session-fork {createdSessionParts[0]}")).Split('|');
            Assert.NotEqual(createdSessionParts[0], forkedParts[0]);
            Assert.Equal(createdSessionParts[0], forkedParts[1]);
            Assert.Equal("true", forkedParts[2]);
            var createdAgentParts = (await RunCommand("/ts-agent-create")).Split('|');
            Assert.NotEqual(id.Value, createdAgentParts[0]);
            Assert.Equal("idle", createdAgentParts[1]);
            Assert.Equal(createdAgentParts[0], createdAgentParts[2]);
            Assert.Equal("disposed", await RunCommand("/ts-agent-dispose"));
            Assert.Null(agentRegistry.Get(SessionId.Create(createdAgentParts[0])));
            Assert.Equal("secret-value:file|yes|no|read|listed|yes|no|mod",
                await RunCommand("/ts-credentials"));
            Assert.Equal("2|1|1|0|2|7|a",
                await RunCommand("/ts-storage ts-test-domain"));
            var fsPath = Path.Combine(root, "fs-service.txt");
            Assert.Equal("create|hello|file|5|world|world|file|yes|path",
                await RunCommand($"/ts-fs {fsPath}"));
            Assert.Equal("world", await File.ReadAllTextAsync(fsPath, TestContext.Current.CancellationToken));
            Assert.Equal("0|out|stderr|pid", await RunCommand("/ts-subprocess"));
            Assert.Equal("registered|local|listed|names", await RunCommand("/ts-skills"));
            Assert.Equal("compaction|web", await RunCommand("/ts-compaction-webserver"));
            Assert.Equal("provider|ts-model|4096", await RunCommand("/ts-llm-adapter"));
            var llmRuntime = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
            var prepared = await llmRuntime.PrepareCall(
                new LlmCallConfig("ts-test-provider", "ts-model"),
                TestContext.Current.CancellationToken);
            var chunks = new List<StreamChunk>();
            await foreach (var chunk in prepared.Stream(new GenerateOptions
            {
                Provider = prepared.Config.Provider,
                Model = prepared.Config.Model,
                ReasoningEffort = prepared.Config.ReasoningEffort,
                Temperature = prepared.Config.Temperature,
                MaxTokens = prepared.Config.MaxTokens,
                Stop = prepared.Config.Stop,
                Messages = [],
            }, TestContext.Current.CancellationToken))
                chunks.Add(chunk);
            Assert.Contains(chunks, chunk => chunk is StreamChunk.TextDelta delta && delta.Text == "adapter:ts-model");
            Assert.Contains(chunks, chunk => chunk is StreamChunk.Finish { Reason: FinishReason.Stop });
            Assert.Equal("disposed", await RunCommand("/ts-llm-adapter-dispose"));
            Assert.DoesNotContain(llmRuntime.ListProviders(), provider => provider.Id == "ts-test-provider");
            Assert.Equal("plain|redacted|token|set", await RunCommand("/ts-settings-secrets"));
            Assert.Equal("watching", await RunCommand("/ts-settings-watch"));
            HarnessSettings.MutatePath(home, ["plugin_namespaces", "ts-watch"], current =>
            {
                var updated = current is IDictionary<string, object?> map
                    ? new Dictionary<string, object?>(map)
                    : new Dictionary<string, object?>();
                updated["flag"] = "external";
                return (updated, "mutated");
            });
            var watched = "none";
            for (var attempt = 0; attempt < 100 && watched != "external"; attempt++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
                watched = await RunCommand("/ts-settings-watch-state");
            }
            Assert.Equal("external", watched);
            var execSuccess = Assert.IsType<ToolExecutionResult.Success>(result);
            Assert.Equal(id.Value, execSuccess.Value.GetProperty("agentId").GetString());
            Assert.Equal(id.Value, execSuccess.Value.GetProperty("sessionId").GetString());
            Assert.True(execSuccess.Value.GetProperty("hasSignal").GetBoolean());
            var present = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "present" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            var presentSuccess = Assert.IsType<ToolExecutionResult.Success>(present);
            Assert.NotNull(presentSuccess.Meta);
            Assert.Equal("present", presentSuccess.Meta.Value.GetProperty("kind").GetString());
            Assert.Equal("custom:present", presentSuccess.Meta.Value.GetProperty("valueText").GetString());
            var callView = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "callview" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            var callViewSuccess = Assert.IsType<ToolExecutionResult.Success>(callView);
            Assert.NotNull(callViewSuccess.Meta);
            Assert.Equal("call", callViewSuccess.Meta.Value.GetProperty("kind").GetString());
            Assert.Equal("callview", callViewSuccess.Meta.Value.GetProperty("text").GetString());
            var finalized = await tools.Execute(new ToolExecutionInput
            {
                Name = "ts_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "finalize" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.False(finalized.IsError);
            Assert.Equal("finalized:custom:finalize",
                string.Concat(finalized.Content.OfType<TextBlock>().Select(block => block.Text)));
            var toolDefinition = tools.Get("ts_echo")!;
            Assert.NotNull(toolDefinition.IsConcurrencySafe);
            Assert.True(toolDefinition.IsConcurrencySafe(JsonSerializer.SerializeToElement(new { text = "safe" })));
            Assert.False(toolDefinition.IsConcurrencySafe(JsonSerializer.SerializeToElement(new { text = "unsafe" })));
            using var waitSignal = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var waitTask = tools.Execute(new ToolExecutionInput
            {
                Name = "ts_wait",
                Arguments = JsonSerializer.SerializeToElement(new { }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = waitSignal.Token,
            });
            var waitState = "none";
            for (var attempt = 0; attempt < 100 && waitState != "waiting"; attempt++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
                waitState = await RunCommand("/ts-abort-state");
            }
            Assert.Equal("waiting", waitState);
            waitSignal.Cancel();
            try
            {
                await waitTask;
            }
            catch (OperationCanceledException)
            {
            }
            var abortState = "waiting";
            for (var attempt = 0; attempt < 100 && abortState != "aborted"; attempt++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
                abortState = await RunCommand("/ts-abort-state");
            }
            Assert.Equal("aborted", abortState);
            var capabilityFile = Path.Combine(root, "capability.txt");
            Assert.Equal("5|5|true|data", await RunCommand($"/ts-file {capabilityFile}"));
            Assert.Equal("hello", await File.ReadAllTextAsync(capabilityFile, TestContext.Current.CancellationToken));

            await activation.DeactivateAsync();
            Assert.Null(tools.Get("ts_echo"));
            Assert.DoesNotContain(commands.List(agent), descriptor => descriptor.Name == "ts-echo");

            var manager = app.Ctx.Get<HarnessPluginManager>("pluginManager")!;
            var enabled = await manager.EnableAsync(Package);
            Assert.True(enabled.Contains("activated", StringComparison.Ordinal), enabled);
            var reactivated = app.Composition.Find(Package);
            Assert.NotNull(reactivated);
            Assert.Equal(ActivationState.Active, reactivated.State);
            Assert.NotNull(tools.Get("ts_echo"));
            var reactivatedExecution = await commands.Execute(agent, "/ts-echo again",
                TestContext.Current.CancellationToken);
            Assert.NotNull(reactivatedExecution);
            Assert.Equal("custom: again:ok",
                Assert.IsType<CommandResult.Success>(reactivatedExecution.Result).Text);
        }
        finally { TempTree.Delete(root); }
    }

    [Fact(Timeout = 60000)]
    public async Task CompiledTypeScriptPlugin_AddsReloadsRemovesAndDiscoversFromDisk()
    {
        var root = TempTree.CreateDirectory("ts-plugin-lifecycle");
        try
        {
            var plugins = Path.Combine(root, "plugins");
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                """, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var manager = app.Ctx.Get<HarnessPluginManager>("pluginManager")!;
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            var minimalSource = Path.Combine(root, "source-minimal");
            var alternateSource = Path.Combine(root, "source-alternate");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-fixture"), minimalSource);
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-alternate"), alternateSource);

            var added = await manager.AddAsync(minimalSource, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("activated", added);
            Assert.NotNull(tools.Get("ts_echo"));
            Assert.Null(tools.Get("ts_alt"));
            Assert.True(Directory.Exists(Path.Combine(plugins, "source-minimal")));

            var reloaded = await manager.ReloadAsync(Package, alternateSource,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("reloaded", reloaded);
            Assert.Null(tools.Get("ts_echo"));
            Assert.NotNull(tools.Get("ts_alt"));
            Assert.Equal(ActivationState.Active, app.Composition!.Find(Package)?.State);

            await manager.RemoveAsync(Package);
            Assert.Null(tools.Get("ts_alt"));
            Assert.False(Directory.Exists(Path.Combine(plugins, "source-minimal")));
            Assert.Null(app.Composition!.Find(Package));

            var installed = Path.Combine(plugins, "manual-typescript");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-fixture"), installed);
            HarnessSettings.UpdatePlugin(home, Package, _ => new Dsh.Plugins.PluginSetting { Enabled = true });
            await manager.SynchronizeWithDiskAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ActivationState.Active, app.Composition!.Find(Package)?.State);
            Assert.NotNull(tools.Get("ts_echo"));
        }
        finally { TempTree.Delete(root); }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
    }

    [Fact]
    public void Scan_RegistersTypeScriptPackageDescriptor()
    {
        var root = TempTree.CreateDirectory("ts-plugin-scan");
        try
        {
            var package = Path.Combine(root, "typescript-minimal");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-fixture"), package);
            var host = new PluginHost();
            var result = host.Scan(root, nativeBridge: null);

            Assert.Empty(result.Skipped);
            var managed = Assert.Single(result.Managed);
            Assert.Equal(Package, managed.Package);
            Assert.True(host.Catalog.TryDescribe(Package, out var descriptor));
            Assert.Equal(PluginForm.CompiledTypeScript, descriptor!.Form);
            Assert.True(descriptor.Capabilities.HasFlag(PluginCapabilities.Unload));
            Assert.Equal(PluginForm.CompiledTypeScript, PluginHost.InspectForm(managed.ArtifactPath!));
            managed.Context.Unload();
        }
        finally { TempTree.Delete(root); }
    }

    [Fact]
    public void Scan_RejectsEscapingTypeScriptArtifact()
    {
        var root = TempTree.CreateDirectory("ts-plugin-invalid");
        try
        {
            var package = Path.Combine(root, "bad-typescript");
            Directory.CreateDirectory(package);
            File.WriteAllText(Path.Combine(package, TypeScriptPluginManifest.FileName), """
                {"schemaVersion":1,"package":"test/bad","artifact":"../Plugin.dll"}
                """);
            var host = new PluginHost();
            var result = host.Scan(root, nativeBridge: null);

            Assert.Empty(result.Managed);
            var skip = Assert.Single(result.Skipped);
            Assert.Contains("artifact", skip.Reason);
        }
        finally { TempTree.Delete(root); }
    }

    [Fact]
    public void Scan_UnloadsTypeScriptPackageContext()
    {
        var root = TempTree.CreateDirectory("ts-plugin-unload");
        try
        {
            var package = Path.Combine(root, "typescript-minimal");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-fixture"), package);
            var weak = UnloadPackage(root);
            Assert.True(PluginUnloader.WaitForCollection(weak, out var report), report);
        }
        finally { TempTree.Delete(root); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UnloadPackage(string root)
    {
        var host = new PluginHost();
        var result = host.Scan(root, nativeBridge: null);
        var managed = Assert.Single(result.Managed);
        host.Catalog.Remove(managed.Package);
        return PluginUnloader.Unload(managed.Context);
    }

    [Fact(Timeout = 120000)]
    public async Task TypeScriptBuilder_BuildsPackageAndLoadsInHost()
    {
        var compilerFile = Path.Combine(AppContext.BaseDirectory, "sharpts-compiler.txt");
        if (!File.Exists(compilerFile))
            Assert.Skip("SharpTS compiler path was not generated.");
        var compiler = (await File.ReadAllTextAsync(compilerFile, TestContext.Current.CancellationToken)).Trim();
        if (!File.Exists(compiler))
            Assert.Skip("SharpTS compiler binary is unavailable.");
        if (!CommandExists("npx"))
            Assert.Skip("npx is not installed.");
        var root = TempTree.CreateDirectory("ts-builder");
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", "typescript", "package-build");
            var output = Path.Combine(root, "build");
            var cache = Path.Combine(root, "cache");
            var options = new TypeScriptPluginBuildOptions(
                source, output, compiler, Path.Combine(AppContext.BaseDirectory, "Dsh.Plugins.TypeScript.Contracts.dll"),
                CacheDirectory: cache);
            var result = await TypeScriptPluginBuilder.BuildAsync(options);
            Assert.Equal("test/built-ts-plugin", result.Package);
            Assert.False(result.CacheHit);
            Assert.True(File.Exists(result.ManifestPath));
            Assert.True(File.Exists(result.ArtifactPath));
            using (var manifestDocument = JsonDocument.Parse(
                await File.ReadAllTextAsync(result.ManifestPath, TestContext.Current.CancellationToken)))
            {
                var toolchain = manifestDocument.RootElement.GetProperty("toolchain");
                Assert.Equal(SharpTsToolchain.Commit, toolchain.GetProperty("commit").GetString());
                Assert.Equal(SharpTsToolchain.Version, toolchain.GetProperty("version").GetString());
                Assert.Equal(SharpTsToolchain.Sha256(compiler), toolchain.GetProperty("compilerSha256").GetString());
                var capabilities = manifestDocument.RootElement.GetProperty("directCapabilities")
                    .EnumerateArray().Select(item => item.GetString()).ToArray();
                Assert.Contains("read", capabilities);
                Assert.Contains("write", capabilities);
            }
            var cached = await TypeScriptPluginBuilder.BuildAsync(options with { OutputDirectory = Path.Combine(root, "build2") });
            Assert.True(cached.CacheHit);
            Assert.True(File.Exists(cached.ArtifactPath));
            var archive = Path.Combine(root, "built-ts-plugin.tar.gz");
            TypeScriptPluginBuilder.Pack(output, archive);
            var archiveBytes = await File.ReadAllBytesAsync(archive, TestContext.Current.CancellationToken);
            Assert.True(archiveBytes.Length > 2 && archiveBytes[0] == 0x1f && archiveBytes[1] == 0x8b);

            var plugins = Path.Combine(root, "plugins");
            CopyDirectory(output, Path.Combine(plugins, "built-ts-plugin"));
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                """, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var activation = app.Composition!.Find("test/built-ts-plugin");
            Assert.NotNull(activation);
            Assert.Equal(ActivationState.Active, activation.State);
            var manager = app.Ctx.Get<HarnessPluginManager>("pluginManager")!;
            var metadata = Assert.Single(manager.GetInstalledPlugins(includePaths: false),
                item => item.Package == "test/built-ts-plugin");
            Assert.Equal("compiled-typescript", metadata.Form);
            Assert.Contains("[compiled-typescript", manager.Describe("test/built-ts-plugin"));
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            Assert.NotNull(tools.Get("built_echo"));
            var prompt = await app.Ctx.Get<SystemPrompt>(SystemPrompt.ServiceName)!
                .Assemble(new AssembleContext());
            Assert.Contains(prompt.Sections, section => section.Name == "test:built-ts-plugin"
                && section.Text == "Built TS prompt: schema");
            var schemaProvider = Assert.Single(DshPluginSettingsRegistry.All(),
                provider => provider.Package == "test/built-ts-plugin");
            var prefixSetting = Assert.Single(schemaProvider.Settings, setting => setting.Key == "prefix");
            Assert.Equal(PluginSettingKind.Text, prefixSetting.Kind);
            Assert.Equal("\"schema\"", prefixSetting.DefaultLiteral);
            Assert.Equal("Reply prefix", prefixSetting.Description);
            var flagsSetting = Assert.Single(schemaProvider.Settings, setting => setting.Key == "flags");
            Assert.Contains("test/built-ts-plugin", SettingsSchemaCatalog.RenderTemplateBlock());
            var configKey = "plugins.\"test/built-ts-plugin\".prefix";
            var inspected = InspectCatalog.Query(app.Ctx, null, InspectCatalog.Config, configKey);
            Assert.Equal(configKey, inspected["data"]!["path"]!.GetValue<string>());
            Assert.Equal(PluginSettingKind.Mapping, flagsSetting.Kind);
            var loudSetting = Assert.Single(flagsSetting.Children!);
            Assert.Equal("loud", loudSetting.Key);
            Assert.Equal(PluginSettingKind.Boolean, loudSetting.Kind);
            Assert.Equal("true", loudSetting.DefaultLiteral);
            var id = SessionId.Create(Guid.NewGuid().ToString("N"));
            var session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion, Id = id, Cwd = root, CreatedAt = 0, IsSeeded = false,
            });
            using var agent = new AgentLoopAgent(app.Ctx, id, new AgentOptions(), session, _ => 0);
            session.Append(new TurnStartPayload(1));
            var toolResult = await tools.Execute(new ToolExecutionInput
            {
                Name = "built_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "ok" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.False(toolResult.IsError, string.Concat(toolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            Assert.Contains("schema:ok", string.Concat(toolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            await activation.DeactivateAsync();
            Assert.DoesNotContain(DshPluginSettingsRegistry.All(),
                provider => provider.Package == "test/built-ts-plugin");
        }
        finally { TempTree.Delete(root); }
    }

    [Fact(Timeout = 120000)]
    public async Task TypeScriptBuilder_RejectsUnsupportedNodeSqliteWithClearDiagnostic()
    {
        var compilerFile = Path.Combine(AppContext.BaseDirectory, "sharpts-compiler.txt");
        if (!File.Exists(compilerFile))
            Assert.Skip("SharpTS compiler path was not generated.");
        var compiler = (await File.ReadAllTextAsync(compilerFile, TestContext.Current.CancellationToken)).Trim();
        if (!File.Exists(compiler))
            Assert.Skip("SharpTS compiler binary is unavailable.");
        if (!CommandExists("npx"))
            Assert.Skip("npx is not installed.");
        var root = TempTree.CreateDirectory("ts-builder-sqlite");
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", "typescript", "package-sqlite");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TypeScriptPluginBuilder.BuildAsync(
                new TypeScriptPluginBuildOptions(source, Path.Combine(root, "build"), compiler,
                    Path.Combine(AppContext.BaseDirectory, "Dsh.Plugins.TypeScript.Contracts.dll"))));
            Assert.Contains("node:sqlite", error.Message);
        }
        finally { TempTree.Delete(root); }
    }

    [Fact(Timeout = 120000)]
    public async Task TypeScriptBuilder_CompilesNodeModuleImportMetaDynamicImportAndTopLevelAwait()
    {
        var compilerFile = Path.Combine(AppContext.BaseDirectory, "sharpts-compiler.txt");
        if (!File.Exists(compilerFile))
            Assert.Skip("SharpTS compiler path was not generated.");
        var compiler = (await File.ReadAllTextAsync(compilerFile, TestContext.Current.CancellationToken)).Trim();
        if (!File.Exists(compiler))
            Assert.Skip("SharpTS compiler binary is unavailable.");
        if (!SharpTsToolchainCheck.Inspect(compiler).Verified)
            Assert.Skip("Node module features require the pinned SharpTS compiler.");
        if (!CommandExists("npx"))
            Assert.Skip("npx is not installed.");
        var root = TempTree.CreateDirectory("ts-builder-node-features");
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", "typescript", "package-node-features");
            var output = Path.Combine(root, "build");
            var result = await TypeScriptPluginBuilder.BuildAsync(new TypeScriptPluginBuildOptions(
                source, output, compiler, Path.Combine(AppContext.BaseDirectory, "Dsh.Plugins.TypeScript.Contracts.dll"),
                VerifyToolchain: true));
            var plugins = Path.Combine(root, "plugins");
            CopyDirectory(output, Path.Combine(plugins, "node-features-ts-plugin"));
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                """, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var activation = app.Composition!.Find(result.Package);
            Assert.NotNull(activation);
            Assert.True(activation.State == ActivationState.Active, activation.Error);
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            Assert.NotNull(tools.Get("node_features"));
            var id = SessionId.Create(Guid.NewGuid().ToString("N"));
            var session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion, Id = id, Cwd = root, CreatedAt = 0, IsSeeded = false,
            });
            using var agent = new AgentLoopAgent(app.Ctx, id, new AgentOptions(), session, _ => 0);
            var toolResult = await tools.Execute(new ToolExecutionInput
            {
                Name = "node_features",
                Arguments = JsonSerializer.SerializeToElement(new { }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.False(toolResult.IsError, string.Concat(toolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            Assert.Equal("tla|function|string|true|dynamic",
                string.Concat(toolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            await activation.DeactivateAsync();
        }
        finally { TempTree.Delete(root); }
    }

    [Fact(Timeout = 120000)]
    public async Task TypeScriptBuilder_LoadsNonHostedFallbackThroughProgramMain()
    {
        var compilerFile = Path.Combine(AppContext.BaseDirectory, "sharpts-compiler.txt");
        if (!File.Exists(compilerFile))
            Assert.Skip("SharpTS compiler path was not generated.");
        var compiler = (await File.ReadAllTextAsync(compilerFile, TestContext.Current.CancellationToken)).Trim();
        if (!File.Exists(compiler))
            Assert.Skip("SharpTS compiler binary is unavailable.");
        if (!CommandExists("npx"))
            Assert.Skip("npx is not installed.");
        var root = TempTree.CreateDirectory("ts-builder-fallback");
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", "typescript", "package-fallback");
            var output = Path.Combine(root, "build");
            var result = await TypeScriptPluginBuilder.BuildAsync(new TypeScriptPluginBuildOptions(
                source, output, compiler, Path.Combine(AppContext.BaseDirectory, "Dsh.Plugins.TypeScript.Contracts.dll"),
                Hosted: false));
            var plugins = Path.Combine(root, "plugins");
            CopyDirectory(output, Path.Combine(plugins, "fallback-ts-plugin"));
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                """, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var activation = app.Composition!.Find(result.Package);
            Assert.NotNull(activation);
            Assert.True(activation.State == ActivationState.Active, activation.Error);
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            Assert.NotNull(tools.Get("fallback_echo"));
            var id = SessionId.Create(Guid.NewGuid().ToString("N"));
            var session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion, Id = id, Cwd = root, CreatedAt = 0, IsSeeded = false,
            });
            using var agent = new AgentLoopAgent(app.Ctx, id, new AgentOptions(), session, _ => 0);
            var toolResult = await tools.Execute(new ToolExecutionInput
            {
                Name = "fallback_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "ok" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.False(toolResult.IsError, string.Concat(toolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            Assert.Equal("fallback:ok", string.Concat(toolResult.Content.OfType<TextBlock>().Select(block => block.Text)));
            await activation.DeactivateAsync();
        }
        finally { TempTree.Delete(root); }
    }

    [Fact(Timeout = 60000)]
    public async Task CompiledTypeScriptPlugin_DirectCapabilitiesRespectPermissions()
    {
        var root = TempTree.CreateDirectory("ts-plugin-direct-capabilities");
        try
        {
            var plugins = Path.Combine(root, "plugins");
            var package = Path.Combine(plugins, "typescript-minimal");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-fixture"), package);
            var manifestPath = Path.Combine(package, TypeScriptPluginManifest.FileName);
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, TestContext.Current.CancellationToken))!.AsObject();
            manifest["directCapabilities"] = new JsonArray("read");
            await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(), TestContext.Current.CancellationToken);
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                plugins:
                  "test/typescript-minimal":
                    permissions:
                      read: false
                """, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var activation = app.Composition!.Find(Package);
            Assert.NotNull(activation);
            Assert.Equal(ActivationState.Failed, activation.State);
            Assert.Contains("read permission is denied", activation.Error ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally { TempTree.Delete(root); }
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    public async Task CompiledTypeScriptPlugin_RunsInSandboxWorker()
    {
        await SandboxTestBackend.RequireAsync();
        var root = TempTree.CreateDirectory("ts-plugin-sandbox-worker");
        try
        {
            var plugins = Path.Combine(root, "plugins");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-worker"),
                Path.Combine(plugins, "typescript-worker"));
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                sandbox:
                  enabled: true
                """, TestContext.Current.CancellationToken);
            var input = Path.Combine(root, "worker-input.txt");
            await File.WriteAllTextAsync(input, "worker host file", TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                PluginSandboxModule.CreateRuntime);
            var activation = app.Composition!.Find(WorkerPackage);
            Assert.NotNull(activation);
            Assert.True(activation.State == ActivationState.Active, activation.Error);
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            Assert.NotNull(tools.Get("worker_echo"));
            Assert.NotNull(tools.Get("worker_event"));
            Assert.NotNull(tools.Get("worker_fs_read"));
            Assert.NotNull(tools.Get("worker_direct_fs"));
            var id = SessionId.Create(Guid.NewGuid().ToString("N"));
            var session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion, Id = id, Cwd = root, CreatedAt = 0, IsSeeded = false,
            });
            using var agent = new AgentLoopAgent(app.Ctx, id, new AgentOptions(), session, _ => 0);
            async Task<string> Run(string name, object arguments)
            {
                var result = await tools.Execute(new ToolExecutionInput
                {
                    Name = name,
                    Arguments = JsonSerializer.SerializeToElement(arguments),
                    Agent = agent,
                    CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                    Signal = TestContext.Current.CancellationToken,
                });
                Assert.False(result.IsError, string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text)));
                return string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));
            }
            Assert.Equal("worker:hi", await Run("worker_echo", new { text = "hi" }));
            Assert.Equal("none", await Run("worker_event", new { }));
            var sessionEvent = session.Append(new TurnStartPayload(1));
            await app.Ctx.Parallel(new SessionEventNotification(session, sessionEvent));
            Assert.Equal($"{id.Value}|turn/start", await Run("worker_event", new { }));
            var blocked = await tools.Execute(new ToolExecutionInput
            {
                Name = "worker_echo",
                Arguments = JsonSerializer.SerializeToElement(new { text = "blocked" }),
                Agent = agent,
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.True(blocked.IsError);
            Assert.Contains("blocked by worker ts",
                string.Concat(blocked.Content.OfType<TextBlock>().Select(block => block.Text)));
            Assert.Equal("worker host file", await Run("worker_fs_read", new { path = input }));
            var direct = await Run("worker_direct_fs", new { path = input });
            Assert.DoesNotContain("worker host file", direct);
            var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;
            var commandExecution = await commands.Execute(agent, "/worker-cmd hello",
                TestContext.Current.CancellationToken);
            var commandResult = Assert.IsType<CommandResult.Success>(commandExecution!.Result);
            Assert.StartsWith("worker-cmd: hello:", commandResult.Text);
            Assert.NotNull(commands.Find(agent, "worker-cmd"));
            await activation.DeactivateAsync();
            Assert.Null(commands.Find(agent, "worker-cmd"));
            Assert.Null(tools.Get("worker_echo"));
        }
        finally { TempTree.Delete(root); }
    }

    [Fact(Timeout = 60000)]
    public async Task CompiledTypeScriptPlugin_HostCapabilitiesRespectPermissions()
    {
        var root = TempTree.CreateDirectory("ts-plugin-permissions");
        try
        {
            var plugins = Path.Combine(root, "plugins");
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "typescript-fixture"), Path.Combine(plugins, "typescript-minimal"));
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            await File.WriteAllTextAsync(home.SettingsFile, """
                safety:
                  autoApprove: true
                plugins:
                  "test/typescript-minimal":
                    permissions:
                      write: false
                      network: false
                """, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: plugins),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var activation = app.Composition!.Find(Package);
            Assert.NotNull(activation);
            Assert.True(activation.State == ActivationState.Active, activation.Error);
            var id = SessionId.Create(Guid.NewGuid().ToString("N"));
            var session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion, Id = id, Cwd = root, CreatedAt = 0, IsSeeded = false,
            });
            using var agent = new AgentLoopAgent(app.Ctx, id, new AgentOptions(), session, _ => 0);
            var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;
            var fileExecution = await commands.Execute(agent, $"/ts-file {Path.Combine(root, "denied.txt")}",
                TestContext.Current.CancellationToken);
            var fileError = Assert.IsType<CommandResult.Error>(fileExecution!.Result);
            Assert.Contains("write permission is denied", fileError.Text);
            Assert.False(File.Exists(Path.Combine(root, "denied.txt")));
            var httpExecution = await commands.Execute(agent, "/ts-http",
                TestContext.Current.CancellationToken);
            var httpError = Assert.IsType<CommandResult.Error>(httpExecution!.Result);
            Assert.Contains("network permission is denied", httpError.Text);
        }
        finally { TempTree.Delete(root); }
    }

    [Fact]
    public void SharpTsToolchain_RejectsUnverifiedCompilerBuild()
    {
        var check = new SharpTsToolchainCheck("SharpTS.dll", "unexpected", null, Verified: false);
        var error = Assert.Throws<InvalidOperationException>(() => SharpTsToolchain.RequireVerified(check));
        Assert.Contains("SharpTS compiler", error.Message);
        if (SharpTsToolchain.CompilerSha256 is { } compilerSha256)
            Assert.Contains(compilerSha256, error.Message);
        else
            Assert.Contains("fetch-sharpts-toolchain.ps1", error.Message);
    }

    private static bool CommandExists(string command)
    {
        try
        {
            var start = OperatingSystem.IsWindows()
                ? new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true }
                : new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            if (OperatingSystem.IsWindows())
            {
                start.ArgumentList.Add("/d");
                start.ArgumentList.Add("/s");
                start.ArgumentList.Add("/c");
                start.ArgumentList.Add($"where {command}");
            }
            else
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"command -v {command}");
            }
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null)
                return false;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

}
