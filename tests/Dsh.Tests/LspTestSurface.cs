using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Tools;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Runtime.Composition;

namespace Dsh.Tests;

/**
 * LSP 工具面的测试脚手架: 走真实装配拿到工具清单, 直接调用工具体。
 *
 * 工具不再注册进 agent 的工具运行时(对外形态是 `@deepseek-ai/dsh-lsp` 起的 streamable-http MCP 端点),
 * 所以测试也不再经 ToolRuntime, 断言直接打在工具返回的 JSON 上。
 */
internal sealed class LspTestSurface : IDisposable
{
    private readonly IDisposable? _registration;

    private LspTestSurface(Context context, LspProviderRegistry providers, IDisposable? registration)
    {
        Context = context;
        Providers = providers;
        Surface = new LspToolSurface(providers);
        _registration = registration;
    }

    /** 只装给定的语言族: 用来单独验证一门语言的工具。 */
    public static LspTestSurface ForLanguages(params ILanguageToolProvider[] languages)
    {
        var context = new Context();
        var providers = new LspProviderRegistry(context);
        var registrations = languages.Select(providers.RegisterLanguage).ToArray();
        return new LspTestSurface(context, providers, new Bundle(registrations));
    }

    /** 完整装配: 与生产同一条路 —— dsh-lsp 与各 adapter 插件由调度器按 Inject 排序激活。 */
    public static LspTestSurface ForPlugin()
    {
        var context = new Context();
        var host = new PluginHost();
        host.RegisterCompiledIn();
        var entries = host.Catalog.PackageNames
            .Where(name => name.StartsWith(LspCapability.PackageName, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(name => Entry(host, name))
            .OfType<PluginEntry>()
            .ToList();
        var composition = Composition.StartAsync(context, entries).GetAwaiter().GetResult();
        var providers = context.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("the LSP plugin did not register its provider registry");
        return new LspTestSurface(context, providers, new Deactivation(composition));
    }

    /** 端点由 LspMcpServerTests 单独覆盖; 这里的装配不监听端口。 */
    private static PluginEntry? Entry(PluginHost host, string package)
        => host.Catalog.TryCreateDefinition(package, out var definition)
            ? new PluginEntry(definition!, package == LspCapability.PackageName ? NoEndpoint : null)
            : null;

    private static readonly Dictionary<string, object?> NoEndpoint = new() { ["mcp_enabled"] = false };

    public Context Context { get; }

    public LspProviderRegistry Providers { get; }

    public LspToolSurface Surface { get; }

    public IReadOnlyList<string> Names
        => Surface.Tools.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray();

    public LspTool Tool(string name)
        => Surface.Find(name)
            ?? throw new InvalidOperationException($"tool \"{name}\" is not part of the surface: {string.Join(", ", Names)}");

    public Task<JsonNode> CallAsync(string name, object args)
        => CallAsync(name, JsonSerializer.SerializeToElement(args));

    public async Task<JsonNode> CallAsync(string name, string argsJson)
    {
        using var document = JsonDocument.Parse(argsJson);
        return await CallAsync(name, document.RootElement);
    }

    public void Dispose()
    {
        Surface.Dispose();
        _registration?.Dispose();
    }

    private async Task<JsonNode> CallAsync(string name, JsonElement args)
    {
        var result = await Tool(name).Execute(args, new LspToolCall(
            Environment.CurrentDirectory,
            TestContext.Current.CancellationToken));
        return result is JsonNode node
            ? node
            : JsonSerializer.SerializeToNode(result)
                ?? throw new InvalidOperationException($"{name} returned nothing");
    }

    private sealed class Bundle(IReadOnlyList<IDisposable> registrations) : IDisposable
    {
        public void Dispose()
        {
            foreach (var registration in registrations)
                registration.Dispose();
        }
    }

    private sealed class Deactivation(Composition composition) : IDisposable
    {
        public void Dispose() => composition.DeactivateAll();
    }
}
