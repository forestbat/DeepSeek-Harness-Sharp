using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Dsh.Lsp.Language;

/** Markdown 没有类型系统: 它的真实强项是标题层级树、链接目标与代码块。 */
public sealed class MarkdownLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "markdown";

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Dynamic,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.None,
        LanguageMemberKinds.None,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        new()
        {
            Name = "markdown_outline",
            Description = "Return the Markdown heading tree with links, images and fenced code blocks, marking relative links whose target is missing.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = ExecuteAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:markdown", "Markdown outline, links and code blocks."),
        },
    ];

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var markdown = Markdig.Markdown.Parse(document.Text);
        var directory = Path.GetDirectoryName(document.Uri.Replace("file:///", string.Empty, StringComparison.Ordinal));
        var headings = Headings(markdown);
        var links = Links(markdown, directory);
        var code = CodeBlocks(markdown);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("markdig", false),
            ["headings"] = new JsonArray(headings.Select(heading => (JsonNode?)heading).ToArray()),
            ["links"] = new JsonArray(links.Select(link => (JsonNode?)link).ToArray()),
            ["codeBlocks"] = new JsonArray(code.Select(block => (JsonNode?)block).ToArray()),
            ["brokenLinks"] = links
                .Where(link => link["missing"]?.GetValue<bool>() == true)
                .Select(link => link["target"]?.GetValue<string>())
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray() is { Length: > 0 } broken
                ? new JsonArray(broken.Select(target => (JsonNode?)target).ToArray())
                : null,
        };
    }

    private static List<JsonObject> Headings(MarkdownDocument markdown)
    {
        var headings = new List<JsonObject>();
        var stack = new Stack<(int Level, string Id)>();
        foreach (var heading in markdown.Descendants<HeadingBlock>())
        {
            var text = Inline(markdown, heading);
            var id = Slug(text);
            while (stack.Count > 0 && stack.Peek().Level >= heading.Level)
                stack.Pop();
            headings.Add(new JsonObject
            {
                ["level"] = heading.Level,
                ["text"] = text,
                ["slug"] = id,
                ["parent"] = stack.Count == 0 ? null : stack.Peek().Id,
                ["line"] = heading.Line + 1,
            });
            stack.Push((heading.Level, id));
        }

        return headings;
    }

    private static List<JsonObject> Links(MarkdownDocument markdown, string? directory)
    {
        var links = new List<JsonObject>();
        foreach (var link in markdown.Descendants<LinkInline>())
        {
            var target = link.Url ?? string.Empty;
            var external = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith('#');
            var missing = !external && directory is not null && target.Length > 0
                && !File.Exists(Path.GetFullPath(Path.Combine(directory, target.Split('#')[0])));
            links.Add(new JsonObject
            {
                ["kind"] = link.IsImage ? "image" : "link",
                ["target"] = target,
                ["text"] = Inline(markdown, link),
                ["external"] = external,
                ["missing"] = missing,
                ["line"] = link.Line + 1,
            });
        }

        return links;
    }

    private static List<JsonObject> CodeBlocks(MarkdownDocument markdown)
        => markdown.Descendants<FencedCodeBlock>()
            .Select(block => new JsonObject
            {
                ["language"] = block.Info,
                ["line"] = block.Line + 1,
                ["lines"] = block.Lines.Count,
            })
            .ToList();

    private static string Inline(MarkdownDocument markdown, LeafBlock block)
    {
        if (block.Inline is null)
            return string.Empty;
        var text = new List<string>();
        foreach (var inline in block.Inline)
            Collect(inline, text);
        return string.Concat(text).Trim();
    }

    private static string Inline(MarkdownDocument markdown, ContainerInline container)
    {
        _ = markdown;
        var text = new List<string>();
        foreach (var inline in container)
            Collect(inline, text);
        return string.Concat(text).Trim();
    }

    private static void Collect(Inline inline, List<string> text)
    {
        switch (inline)
        {
            case LiteralInline literal:
                text.Add(literal.Content.ToString());
                break;
            case CodeInline code:
                text.Add(code.Content);
                break;
            case LineBreakInline:
                text.Add(" ");
                break;
            case ContainerInline nested:
                foreach (var child in nested)
                    Collect(child, text);
                break;
        }
    }

    /** GitHub 风格的锚点: 小写、空格换连字符、去掉标点。 */
    private static string Slug(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var character in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
                builder.Append(character);
            else if (character is ' ' or '-' or '_')
                builder.Append('-');
        }

        return builder.ToString();
    }
}
