using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Gui.Services;
using Dsh.Gui.Views;
using Dsh.RemoteHost;
using Dsh.Software;
using Dsh.Software.Gui;
using Dsh.Workspace;

namespace Dsh.Tests;

/** Verifies headless rendering of the Software Management workspace page across Dark and Light themes. */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class SoftwareGuiTests
{
    private const int RenderWidth = 1440;
    private const int RenderHeight = 900;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact(Timeout = HeadlessGui.FactTimeoutMilliseconds)]
    public Task SoftwarePage_RendersSidebarEntryAndCardsInDarkAndLightThemes()
        => RenderSoftwarePageCoreAsync(outputDir: null, TestContext.Current.CancellationToken);

    internal static Task RenderSoftwarePageScreenshotsAsync(string outputDir, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);
        return RenderSoftwarePageCoreAsync(outputDir, cancellationToken);
    }

    private static Task RenderSoftwarePageCoreAsync(string? outputDir, CancellationToken cancellationToken) => HeadlessGui.RunAsync(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var window = new MainWindow(environment.App, await environment.OpenChatAsync());
        var previousTheme = Application.Current!.RequestedThemeVariant;
        try
        {
            window.Width = RenderWidth;
            window.Height = RenderHeight;
            window.Show();
            Render(window);
            Assert.Empty(window.GetVisualDescendants().OfType<SoftwarePageView>());

            var viewModel = window.ViewModel!;
            Assert.Contains(
                viewModel.Workspace.Pages.Available,
                page => page.Id == "software" && page.Label == "软件管理");

            var fakeHost = new FakeGuiSoftwareHost();
            using var seededVm = new SoftwarePageViewModel(
                (_, _) => Task.FromResult<IWorkspaceHost>(fakeHost),
                ["local", "win-build"],
                "local",
                autoLoad: false);

            await seededVm.RefreshAsync();
            var fdItem = Assert.Single(seededVm.Items, item => item.Id == "fd");
            await seededVm.InstallItemAsync(fdItem);

            seededVm.SelectedItem = Assert.Single(seededVm.Items, item => item.Id == "nuget");
            await seededVm.ExplainSelectedAsync();

            Assert.True(seededVm.HasSelectedExplain);
            Assert.True(seededVm.HasActivePlan);
            Assert.Contains("fd", seededVm.LogText, StringComparison.Ordinal);

            using var pageOverride = viewModel.Workbench.RegisterPage(
                "software",
                "软件管理",
                _ => seededVm,
                "M12,3 L20,7.5 L20,16.5 L12,21 L4,16.5 L4,7.5 Z M12,12 L20,7.5 M12,12 L4,7.5 M12,12 L12,21");
            Dispatcher.UIThread.RunJobs();

            var softwareEntry = Assert.Single(viewModel.Workspace.Pages.Available, page => page.Id == "software");
            viewModel.ShowWorkspacePageCommand.Execute(softwareEntry);
            Render(window);

            var pageHost = window.FindControl<ContentControl>("WorkspacePageHost");
            Assert.NotNull(pageHost);
            Assert.Single(window.GetVisualDescendants().OfType<SoftwarePageView>());
            var pageView = Assert.Single(
                pageHost.GetVisualDescendants().OfType<SoftwarePageView>(),
                view => view.IsEffectivelyVisible);
            Assert.Same(seededVm, pageView.DataContext);
            var texts = pageView.GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(block => block.Text)
                .Where(static text => !string.IsNullOrWhiteSpace(text))
                .ToList();
            Assert.Contains(texts, text => text!.Contains("nuget", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(texts, text => text == "检测命令与输出");
            Assert.Contains(texts, text => text == "待执行步骤预览");

            if (outputDir is not null)
            {
                viewModel.CurrentWorkspace = "~/workspace/demo-project";
                Render(window);
            }

            var darkPng = CaptureThemePng(window, GuiSettings.ThemeDark);
            var lightPng = CaptureThemePng(window, GuiSettings.ThemeLight);

            AssertValidPng(darkPng);
            AssertValidPng(lightPng);
            Assert.False(darkPng.AsSpan().SequenceEqual(lightPng), "Dark and Light software screenshots must render distinct palettes.");

            if (outputDir is not null)
            {
                Directory.CreateDirectory(outputDir);
                await File.WriteAllBytesAsync(Path.Combine(outputDir, "software-dark.png"), darkPng, cancellationToken);
                await File.WriteAllBytesAsync(Path.Combine(outputDir, "software-light.png"), lightPng, cancellationToken);
            }
        }
        finally
        {
            ThemeService.Apply(Application.Current!, new GuiSettings(environment.App.Home).Load());
            Application.Current!.RequestedThemeVariant = previousTheme;
            window.Close();
            await window.ViewModel!.DisposeAsync();
            Dispatcher.UIThread.RunJobs();
        }
    });

    private static void Render(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        window.CaptureRenderedFrame()?.Dispose();
        Dispatcher.UIThread.RunJobs();
    }

    private static byte[] CaptureThemePng(MainWindow window, string theme)
    {
        ThemeService.Apply(Application.Current!, new GuiSettingsSnapshot { Theme = theme });
        Render(window);

        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Assert.Equal(new PixelSize(RenderWidth, RenderHeight), frame.PixelSize);

        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    private static void AssertValidPng(byte[] bytes)
    {
        Assert.True(bytes.Length > 4096, $"Expected substantial rendered PNG payload, got {bytes.Length} bytes.");
        Assert.True(bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature), "Rendered output does not start with PNG signature.");
    }

    private sealed class FakeGuiSoftwareHost : IWorkspaceHost
    {
        public HostHelloResponse Hello => new(true, HostProtocol.Version, HostProtocol.ReleaseVersion, null, [SoftwareProtocol.Capability]);
        public bool Supports(string capability) => capability == SoftwareProtocol.Capability;
        public Task<long> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(1L);
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "windows", "/workspace"));
        public IWorkspaceAgents Agent => throw new NotSupportedException();
        public T? GetCapability<T>() where T : class => null;
        public IWorkspaceFiles Files => throw new NotSupportedException();
        public IWorkspaceGit Git => throw new NotSupportedException();
        public IWorkspaceNotifications Notifications => throw new NotSupportedException();
        public IWorkspaceSessionEditing SessionEditing => throw new NotSupportedException();
        public IWorkspacePlugins Plugins => throw new NotSupportedException();
        public IWorkspaceNetwork Network => throw new NotSupportedException();
        public IWorkspaceTerminals Pty => throw new NotSupportedException();
        public IWorkspaceSoftware Software { get; } = new FakeGuiSoftwareDomain();
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => throw new NotSupportedException();
        public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => throw new NotSupportedException();
        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeGuiSoftwareDomain : IWorkspaceSoftware
    {
        private bool _fdInstalled;

        public Task<RemoteSoftwareEnsureResult> EnsureAsync(bool installIfMissing = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwareEnsureResult(true, true, "0.1.0"));

        public Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest = false, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwareSnapshot(
                true,
                true,
                "0.1.0",
                [
                    new RemoteSoftwareItem("dotnet-sdk", "tool", "toolchains", "dotnet-sdk", true, "10.0.100", "managed", "~/.dotnet/dotnet", "winget", "user", "10.0.100", Description: ".NET SDK (dotnet CLI, MSBuild, NuGet)", IsRecommended: true),
                    new RemoteSoftwareItem("nuget", "tool", "toolchains", "nuget", true, "6.14.0", "managed", "nuget.exe", "winget", "user", "6.14.0", Description: "NuGet package manager CLI (.NET & NuGet)", IsRecommended: true),
                    new RemoteSoftwareItem("csharpier", "tool", "toolchains", "csharpier", true, "0.30.6", "managed", "~/.dotnet/tools/csharpier", "dotnet-tool", "user", "0.31.0", Description: "Opinionated C# code formatter (.NET global tool via NuGet)"),
                    new RemoteSoftwareItem("fd", "tool", "base", "fd", _fdInstalled, _fdInstalled ? "10.2.0" : null, _fdInstalled ? "managed" : null, _fdInstalled ? "fd" : null, "winget", "user", "10.2.0", Description: "Fast, user-friendly find alternative (fd / fdfind)", IsRecommended: true),
                    new RemoteSoftwareItem("everything", "tool", "base", "everything", false, null, null, null, "winget", "user", Description: "Voidtools Everything instant file search and es CLI (Windows)", IsRecommended: true),
                    new RemoteSoftwareItem("ripgrep", "tool", "base", "ripgrep", true, "14.1.1", "managed", "rg", "winget", "user", "14.1.1", Description: "Fast recursive grep (with PCRE2)", IsRecommended: true),
                    new RemoteSoftwareItem("git", "tool", "base", "git", true, "2.48.1", "external", "git", "winget", "user", Description: "Distributed version control", IsRecommended: true),
                    new RemoteSoftwareItem("gh", "tool", "base", "gh", true, "2.67.0", "managed", "gh", "winget", "user", Description: "GitHub CLI", IsRecommended: true),
                    new RemoteSoftwareItem("jq", "tool", "base", "jq", true, "1.7.1", "managed", "jq", "winget", "user", Description: "Lightweight command-line JSON processor", IsRecommended: true),
                    new RemoteSoftwareItem("curl", "tool", "base", "curl", true, "8.11.1", "external", "curl", "winget", "user", Description: "HTTP client", IsRecommended: true),
                ]));

        public Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
        {
            var id = items.FirstOrDefault() ?? "nuget";
            return Task.FromResult(new RemoteSoftwarePlan(
                [
                    new RemoteSoftwarePlanUnit(
                        id,
                        "tool",
                        operation,
                        "winget",
                        "user",
                        [new RemoteSoftwarePlanStep("install", $"winget install --id sharkdp.fd --exact --silent --accept-package-agreements --accept-source-agreements --scope user")],
                        [],
                        "requested"),
                ],
                [],
                false));
        }

        public Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force = false, Action<RemoteSoftwareEvent>? onEvent = null, CancellationToken cancellationToken = default)
        {
            var target = items.FirstOrDefault() ?? "fd";
            if (target == "fd")
                _fdInstalled = true;

            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "unit_start", 0, target, Action: operation, Via: "winget", Scope: "user"));
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "line", 0, target, Line: "Found fd [sharkdp.fd] Version 10.2.0"));
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "unit_done", 0, target, Outcome: "ok", Version: "10.2.0"));
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "summary", Ok: 1, Total: 1));
            return Task.FromResult(new RemoteSoftwareRunResult(runId, true, 1, 1, 0, 0));
        }

        public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default)
        {
            var plan = new RemoteSoftwarePlan(
                [
                    new RemoteSoftwarePlanUnit(
                        "nuget",
                        "tool",
                        "update",
                        "winget",
                        "user",
                        [new RemoteSoftwarePlanStep("update", "winget upgrade --id Microsoft.NuGet --exact --silent --accept-package-agreements --accept-source-agreements")],
                        ["dotnet-sdk"],
                        "requested"),
                    new RemoteSoftwarePlanUnit(
                        "csharpier",
                        "tool",
                        "update",
                        "dotnet-tool",
                        "user",
                        [new RemoteSoftwarePlanStep("update", "dotnet tool update -g csharpier")],
                        ["dotnet-sdk"],
                        "available update"),
                ],
                [],
                false);

            return Task.FromResult(new RemoteSoftwareExplain(
                new RemoteSoftwareItem(itemId, "tool", "toolchains", itemId, true, "6.14.0", "managed", "nuget.exe", "winget", "user", "6.14.0", Description: "NuGet package manager CLI (.NET & NuGet)", IsRecommended: true),
                "NuGet package manager CLI (.NET & NuGet)",
                "nuget help",
                0,
                "NuGet Version: 6.14.0.3",
                plan));
        }
    }
}
