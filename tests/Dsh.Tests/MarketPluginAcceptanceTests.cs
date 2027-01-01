using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;

namespace Dsh.Tests;

/** Runs locally built real market packages through hosted activation, tool registration and event dispatch. */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class MarketPluginAcceptanceTests
{
    private const int MinimumMarketPlugins = 10;

    [Fact(Timeout = 240000)]
    [Trait("Category", "MarketAcceptance")]
    public async Task RealMarketPlugins_ActivateAndRegisterToolsOrEvents()
    {
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var source = Path.Combine(repository, "artifacts", "market-acceptance", "plugins");
        if (!Directory.Exists(source))
            Assert.Skip("Real market plugin acceptance packages are not built locally.");
        var packages = Directory.EnumerateDirectories(source)
            .Select(directory => (Directory: directory, Manifest: TypeScriptPluginManifest.TryRead(directory, out _)))
            .Where(item => item.Manifest is not null)
            .OrderBy(item => item.Manifest!.Package, StringComparer.Ordinal)
            .ToArray();
        Assert.True(packages.Length >= MinimumMarketPlugins,
            $"Expected at least {MinimumMarketPlugins} real market packages, found {packages.Length} under {source}.");

        var root = TempTree.CreateDirectory("market-acceptance");
        try
        {
            var home = new HarnessHome(Path.Combine(root, "home"));
            Directory.CreateDirectory(home.Root);
            var settings = new StringBuilder();
            settings.AppendLine("safety:");
            settings.AppendLine("  autoApprove: true");
            settings.AppendLine("plugins:");
            foreach (var package in packages)
            {
                settings.Append("  ").AppendLine(JsonSerializer.Serialize(package.Manifest!.Package) + ":");
                settings.AppendLine("    enabled: false");
                settings.AppendLine("    execution: host");
            }
            await File.WriteAllTextAsync(home.SettingsFile, settings.ToString(), TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: root, PluginsDirectory: source),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var manager = app.Ctx.Get<HarnessPluginManager>("pluginManager")!;
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            var activated = 0;
            var addedToolTotal = 0;
            var addedEventTotal = 0;
            var failures = new List<string>();
            foreach (var package in packages)
            {
                var name = package.Manifest!.Package;
                var beforeTools = tools.Schemas().Select(schema => schema.Name).ToHashSet(StringComparer.Ordinal);
                var beforeEvents = app.Ctx.EventSubscriptions
                    .Select(item => $"{item.NotificationType}:{item.Handler}").ToHashSet(StringComparer.Ordinal);
                var message = await manager.EnableAsync(name);
                var activation = app.Composition!.Find(name);
                if (activation?.State != ActivationState.Active)
                {
                    failures.Add($"{name}: {activation?.Error ?? message}");
                    continue;
                }
                activated++;
                var addedTools = tools.Schemas().Count(schema => !beforeTools.Contains(schema.Name));
                var addedEvents = app.Ctx.EventSubscriptions
                    .Count(item => !beforeEvents.Contains($"{item.NotificationType}:{item.Handler}"));
                addedToolTotal += addedTools;
                addedEventTotal += addedEvents;
                var metadata = Assert.Single(manager.GetInstalledPlugins(includePaths: false),
                    item => item.Package == name);
                Assert.Equal("compiled-typescript", metadata.Form);
            }
            Assert.True(failures.Count == 0,
                $"{failures.Count} real market plugin(s) failed to activate:\n{string.Join('\n', failures)}");
            Assert.True(activated >= MinimumMarketPlugins,
                $"Only {activated} real market plugins activated; need at least {MinimumMarketPlugins}.");
            Assert.True(addedToolTotal > 0, "No real market plugin registered a tool.");
            Assert.True(addedEventTotal > 0, "No real market plugin registered an event subscription.");
            var id = SessionId.Create(Guid.NewGuid().ToString("N"));
            var session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion, Id = id, Cwd = root, CreatedAt = 0, IsSeeded = false,
            });
            using var agent = new AgentLoopAgent(app.Ctx, id, new AgentOptions(), session, _ => 0);
            var sessionEvent = session.Append(new TurnStartPayload(1));
            await app.Ctx.Parallel(new SessionEventNotification(session, sessionEvent));
            await app.Ctx.Parallel(new ToolChangeNotification());
        }
        finally { TempTree.Delete(root); }
    }
}
