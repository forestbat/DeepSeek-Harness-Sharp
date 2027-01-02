using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Tui;
using Dsh.Workspace;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class OAuthUiTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private string CreateTempHome()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dsh-oauth-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.yaml"), """
            global_default_model: null
            providers: {}
            """);
        _tempDirs.Add(dir);
        return dir;
    }

    [Fact]
    public async Task AccountPanel_DrivesOAuthPromptAndMultiAccountRotation()
    {
        var root = CreateTempHome();
        var ctx = new Context();
        using var store = new OAuthCredentialStore(Path.Combine(root, "oauth"));
        using var authFlows = new AuthFlowService(ctx, store);
        var counter = 0;
        using var registration = authFlows.RegisterProvider(new ScriptedOAuthProvider(
            new OAuthProviderDescriptor(
                "custom-sub",
                "Custom Subscription",
                OAuthFlowKind.ManualCode,
                SupportsMultiAccount: true,
                RiskNotice: "Custom risk warning.",
                BuiltInClientCredentials: false),
            async (ui, request, ct) =>
            {
                var seq = Interlocked.Increment(ref counter);
                ui.ShowAuthorizationUrl($"https://auth.example/authorize?s={seq}", "http://127.0.0.1:9999/cb");
                var code = await ui.PromptAsync($"Paste code #{seq}", isSecret: false, cancellationToken: ct);
                Assert.Equal("client-id-1", request.ClientId);
                Assert.Equal("client-sec-1", request.ClientSecret);
                return new OAuthAccountSlot(
                    $"acct-{seq}",
                    request.Label ?? $"acct-{seq}",
                    $"u{seq}@example.test",
                    $"val-access-{code}",
                    $"val-refresh-{code}",
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
            }));
        using var panel = new AccountPanelViewModel(null, authFlows);

        Assert.True(panel.HasSubscriptionProviders);
        var providerVm = Assert.Single(panel.SubscriptionProviders);
        Assert.True(providerVm.RequiresCustomClientCredentials);
        Assert.True(providerVm.HasRiskNotice);
        providerVm.ClientIdInput = "client-id-1";
        providerVm.ClientSecretInput = "client-sec-1";

        providerVm.LabelInput = "primary";
        providerVm.SignInCommand.Execute(null);
        await WaitUntilAsync(() => providerVm.NeedsPromptInput);
        Assert.True(providerVm.HasAuthorizeUrl);
        providerVm.PromptInput = "code-one";
        await providerVm.SubmitInputCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => providerVm.Accounts.Count == 1 && !providerVm.IsBusy);

        providerVm.ClientSecretInput = "client-sec-1";
        providerVm.LabelInput = "backup";
        providerVm.SignInCommand.Execute(null);
        await WaitUntilAsync(() => providerVm.NeedsPromptInput);
        providerVm.PromptInput = "code-two";
        await providerVm.SubmitInputCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => providerVm.Accounts.Count == 2 && !providerVm.IsBusy);

        var first = providerVm.Accounts.Single(item => item.AccountKey == "acct-1");
        var second = providerVm.Accounts.Single(item => item.AccountKey == "acct-2");
        Assert.False(first.IsActive);
        Assert.True(second.IsActive);

        await first.ActivateCommand.ExecuteAsync(null);
        Assert.True(providerVm.Accounts.Single(item => item.AccountKey == "acct-1").IsActive);
        Assert.False(providerVm.Accounts.Single(item => item.AccountKey == "acct-2").IsActive);

        await first.RemoveCommand.ExecuteAsync(null);
        Assert.Single(providerVm.Accounts);

        await providerVm.LogoutAllCommand.ExecuteAsync(null);
        Assert.Empty(providerVm.Accounts);
        Assert.False(providerVm.HasAccounts);
    }

    [Fact]
    public async Task SettingsPage_ComposesPiAiOAuthProviders_AndCodingPlanPresets() => await HeadlessGui.RunAsync(async () =>
    {
        var environment = await GuiTestEnvironment.CreateAsync();
        await using var environmentScope = environment;
        var window = new MainWindow(environment.App, await environment.OpenChatAsync()) { Width = 1200, Height = 800 };
        var viewModel = window.ViewModel!;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.True(viewModel.Preferences.Account.HasSubscriptionProviders);
            var ids = viewModel.Preferences.Account.SubscriptionProviders.Select(item => item.ProviderId).ToHashSet(StringComparer.Ordinal);
            foreach (var expected in new[]
            {
                "openai-codex", "openai", "anthropic", "github-copilot", "openrouter",
                "kimi-coding", "xai", "meta", "radius",
                "google-ai-ultra", "google-antigravity", "google-gemini-cli",
            })
            {
                Assert.Contains(expected, ids);
            }

            viewModel.ShowSettingsCommand.Execute(null);
            var accountSection = viewModel.Preferences.Sections.First(section => section.Section == SettingsSection.Account);
            accountSection.SelectCommand!.Execute(accountSection);
            Dispatcher.UIThread.RunJobs();

            var settingsView = window.GetVisualDescendants().OfType<SettingsPageView>().Single();
            var oauthSection = settingsView.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "OAuthSubscriptionSection");
            Assert.True(oauthSection.IsEffectivelyVisible);

            var presetCatalog = environment.App.Ctx.Get<ILlmProviderPresetCatalog>(ILlmProviderPresetCatalog.ServiceName, false)!;
            var choices = ProviderChoiceViewModel.Build(ProviderCatalog.Parse(ProviderCatalogTests.Fixture), presetCatalog);
            Assert.Contains(choices, choice => choice.IsPreset && choice.ProviderId == "zai-coding-cn");

            var zaiChoice = choices.First(choice => choice.IsPreset && choice.ProviderId == "zai-coding-cn");
            viewModel.Preferences.SelectedProviderChoice = zaiChoice;
            Assert.Equal("zai-coding-cn", viewModel.Preferences.ProviderName);
            Assert.Contains("bigmodel.cn", viewModel.Preferences.ProviderBaseUrl, StringComparison.Ordinal);
            Assert.Contains("glm-5.4", viewModel.Preferences.ProviderModelIds, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public async Task TuiLogin_MultiProvider_SupportsListCodeUseCancelLogout_AndDynamicModelListing()
    {
        var root = CreateTempHome();
        using var app = await HarnessComposer.Compose(
            new HarnessOptions(HarnessHome.Resolve(root), Directory.GetCurrentDirectory()),
            global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var authFlows = app.Ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName, false)!;
        var loginCount = 0;
        using var customReg = authFlows.RegisterProvider(new ScriptedOAuthProvider(
            new OAuthProviderDescriptor("tui-sub", "TUI Sub", OAuthFlowKind.ManualCode, RiskNotice: "Use responsibly."),
            async (ui, request, ct) =>
            {
                var seq = Interlocked.Increment(ref loginCount);
                ui.ShowAuthorizationUrl($"https://tui.example/auth/{seq}", "http://127.0.0.1:4321/cb");
                var code = await ui.PromptAsync($"Paste token #{seq}", cancellationToken: ct);
                return new OAuthAccountSlot(
                    $"tui-{seq}",
                    request.Label ?? $"tui-{seq}",
                    null,
                    $"val-tui-token-{code}",
                    null,
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
            }));

        var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
        var agents = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-v4-flash")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        using var chat = new ChatWindow(app.Ctx, agent, HarnessHome.Resolve(root));

        Assert.Contains("login", chat.LocalCommandDescriptors.Select(descriptor => descriptor.Name));

        chat.RunSlashCommand(chat.InputPane, "/login list");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return DrawFrame(chat).Contains("tui-sub", StringComparison.Ordinal);
        });

        chat.RunSlashCommand(chat.InputPane, "/login tui-sub --label first");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return DrawFrame(chat).Contains("/login code tui-sub", StringComparison.Ordinal);
        });
        chat.RunSlashCommand(chat.InputPane, "/login code tui-sub input-alpha");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return DrawFrame(chat).Contains("登录成功 (tui-sub): first", StringComparison.Ordinal);
        });

        chat.RunSlashCommand(chat.InputPane, "/login tui-sub --label second");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return authFlows.GetSnapshot("tui-sub").Phase == OAuthFlowPhase.WaitingManualInput;
        });
        chat.RunSlashCommand(chat.InputPane, "/login code tui-sub input-beta");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return authFlows.GetSnapshot("tui-sub").Accounts.Count == 2;
        });

        chat.RunSlashCommand(chat.InputPane, "/login use tui-sub tui-1");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return string.Equals(authFlows.GetSnapshot("tui-sub").ActiveAccountKey, "tui-1", StringComparison.Ordinal);
        });

        chat.RunSlashCommand(chat.InputPane, "/login tui-sub --label aborted");
        await WaitUntilAsync(() => authFlows.GetSnapshot("tui-sub").Phase == OAuthFlowPhase.WaitingManualInput);
        chat.RunSlashCommand(chat.InputPane, "/login cancel tui-sub");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return DrawFrame(chat).Contains("已发送取消请求: tui-sub", StringComparison.Ordinal);
        });

        // Verify ModelCommand lists runtime-registered dynamic OAuth models alongside settings providers.
        using var dynamicHandle = llm.RegisterAdapter(["dyn-oauth"], new FakeModelAdapter(["dyn-model-a"]));
        var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;
        var modelList = await commands.Execute(agent, "/model", TestContext.Current.CancellationToken);
        var modelOutput = Assert.IsType<CommandResult.Success>(modelList!.Result).Text ?? "";
        Assert.Contains("dyn-oauth/dyn-model-a", modelOutput, StringComparison.Ordinal);

        // Verify `/provider add zai-coding-cn --api-key <key>` resolves baseUrl, type, and models from PiAiCatalog.
        var presetAdd = await commands.Execute(
            agent,
            "/provider add zai-coding-cn --api-key sample-coding-key-1",
            TestContext.Current.CancellationToken);
        Assert.IsType<CommandResult.Success>(presetAdd!.Result);
        var reloaded = HarnessSettings.Load(HarnessHome.Resolve(root));
        Assert.True(reloaded.Providers.ContainsKey("zai-coding-cn"));
        Assert.Equal("https://open.bigmodel.cn/api/coding/paas/v4", reloaded.Providers["zai-coding-cn"].Options?.BaseUrl);

        chat.RunSlashCommand(chat.InputPane, "/login logout tui-sub tui-1");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return authFlows.GetSnapshot("tui-sub").Accounts.Count == 1;
        });
    }

    [Fact]
    public async Task TuiLogin_IsListedWhenOnlyAuthFlowServiceIsPresent()
    {
        var root = CreateTempHome();
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        _ = CommandsService.Register(ctx);
        using var store = new OAuthCredentialStore(Path.Combine(root, "oauth"));
        using var authFlows = new AuthFlowService(ctx, store);
        using var reg = authFlows.RegisterProvider(new ScriptedOAuthProvider(
            new OAuthProviderDescriptor("only-oauth", "Only OAuth", OAuthFlowKind.DeviceCode),
            (_, _, _) => Task.FromResult(new OAuthAccountSlot(
                "u1",
                "u1",
                null,
                "val-only-token",
                null,
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds()))));
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-v4-flash")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        using var chat = new ChatWindow(ctx, agent, HarnessHome.Resolve(root));

        Assert.Contains("login", chat.LocalCommandDescriptors.Select(descriptor => descriptor.Name));
        chat.RunSlashCommand(chat.InputPane, "/login");
        await WaitUntilAsync(() =>
        {
            chat.DrainUi();
            return DrawFrame(chat).Contains("only-oauth", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SettingsViewModel_AuthFlowChangeAfterHomeDisposal_DoesNotThrowOnUiThread() => await HeadlessGui.RunAsync(async () =>
    {
        var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var settingsPath = environment.App.Home.SettingsFile;
        var authFlows = environment.App.Ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName, false)!;

        // Hold an exclusive handle so ReadSettingsTextShared fails while an OAuth provider change is queued to the UI thread.
        using (new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Task.Run(() =>
            {
                using var transient = authFlows.RegisterProvider(new ScriptedOAuthProvider(
                    new OAuthProviderDescriptor("transient-oauth", "Transient", OAuthFlowKind.ManualCode),
                    (_, _, _) => throw new NotSupportedException()));
            }, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
        }

        // Dispose the isolated home off the UI thread before draining teardown callbacks posted during provider unregistration.
        await Task.Run(() => environment.DisposeAsync().AsTask(), TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
    });

    [Fact]
    public void GuiSettingsLoad_WhenSettingsFileIsExclusivelyLocked_ReturnsDefaults()
    {
        var root = CreateTempHome();
        var home = HarnessHome.Resolve(root);
        var gui = new GuiSettings(home);
        gui.Save(gui.Load() with { Theme = GuiSettings.ThemeLight, FontSize = 15 });
        Assert.Equal(GuiSettings.ThemeLight, gui.Load().Theme);

        using (new FileStream(home.SettingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var snapshot = gui.Load();
            Assert.Equal(GuiSettings.ThemeDark, snapshot.Theme);
            Assert.Equal(13.5, snapshot.FontSize);
        }

        Assert.Equal(GuiSettings.ThemeLight, gui.Load().Theme);
    }

    [Fact]
    public async Task SettingsViewModel_QueuedAuthFlowRefreshAfterLoggerDisposal_DoesNotThrowOnUiThread() => await HeadlessGui.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateTempHome();
        var home = HarnessHome.Resolve(root);
        using var app = await ConfigBoot.Compose(new HarnessOptions(home, root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        await using var fleet = FleetWorkspace.ForContext(app.Ctx, home, startLocalHost: null);
        var settings = new SettingsViewModel(
            app.Ctx,
            home,
            _ => Task.FromResult(""),
            new GuiSettings(home),
            new SettingsFacade(app.Ctx, home, fleet),
            () => Task.FromException<IWorkspacePlugins>(new NotSupportedException()));
        try
        {
            var authFlows = app.Ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName, false)!;
            IDisposable? registration = null;
            FileStream? windowsLock = null;
            try
            {
                if (OperatingSystem.IsWindows())
                    windowsLock = new FileStream(home.SettingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                else
                    File.SetUnixFileMode(home.SettingsFile, UnixFileMode.None);

                await Task.Run(() =>
                {
                    registration = authFlows.RegisterProvider(new ScriptedOAuthProvider(
                        new OAuthProviderDescriptor("disposed-logger-oauth", "Disposed Logger", OAuthFlowKind.ManualCode),
                        (_, _, _) => throw new NotSupportedException()));
                }, ct);
                // Dispose the HarnessApp (and its LoggerFactory) before draining the queued UI callback while settings.yaml is unreadable.
                app.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                windowsLock?.Dispose();
                if (!OperatingSystem.IsWindows() && File.Exists(home.SettingsFile))
                    File.SetUnixFileMode(home.SettingsFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                registration?.Dispose();
            }
        }
        finally
        {
            settings.BeginNetworkShutdown();
            await settings.WaitForNetworkOperationsAsync();
        }
    });


    [Theory]
    [InlineData("anthropic --client-secret s3cret", "--client-secret")]
    [InlineData("anthropic --client-id", "missing value")]
    [InlineData("anthropic --bogus x", "unknown option")]
    public void ParseOAuthLoginArgs_RejectsSecretAndMalformedOptions(string raw, string expected)
    {
        var (_, _, error) = ChatWindow.ParseOAuthLoginArgs(raw);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void ParseOAuthLoginArgs_KeepsClientIdProjectLabel()
    {
        var (providerId, request, error) = ChatWindow.ParseOAuthLoginArgs(
            "google-antigravity --client-id cid --project proj --label work");
        Assert.Null(error);
        Assert.Equal("google-antigravity", providerId);
        Assert.Equal("cid", request.ClientId);
        Assert.Null(request.ClientSecret);
        Assert.Equal("proj", request.ProjectId);
        Assert.Equal("work", request.Label);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        for (var i = 0; i < 400; i++)
        {
            if (predicate())
                return;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(predicate(), "Timed out waiting for async UI/command condition.");
    }

    private static string DrawFrame(ChatWindow chat)
    {
        var layout = LayoutEngine.Calculate(120, 40);
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        var lines = new List<string>();
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return string.Join('\n', lines);
    }

    private sealed class ScriptedOAuthProvider(
        OAuthProviderDescriptor descriptor,
        Func<IOAuthFlowUi, OAuthFlowLoginRequest, CancellationToken, Task<OAuthAccountSlot>> login) : IOAuthFlowProvider
    {
        public OAuthProviderDescriptor Descriptor => descriptor;

        public Task<OAuthAccountSlot> LoginAsync(
            IOAuthFlowUi ui,
            OAuthFlowLoginRequest request,
            CancellationToken cancellationToken)
            => login(ui, request, cancellationToken);

        public Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
            => Task.FromResult(slot);
    }

    private sealed class FakeModelAdapter(IReadOnlyList<string> modelIds) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo { get; } = new("dyn-oauth", "Dynamic OAuth");

        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        public override IReadOnlyList<LlmModelInfo> ListModels()
            => [.. modelIds.Select(id => new LlmModelInfo("dyn-oauth", id, id))];

        public override IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override LlmResolvedModelInfo ResolveModel(string model)
            => new("dyn-oauth", model, model);
    }
}
