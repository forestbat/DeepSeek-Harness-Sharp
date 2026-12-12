using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Toon;

namespace Dsh.Host;

/**
 * 窗格工具(pane_list / pane_read / pane_send): 注册在宿主里, 数据来自 UI 发布上来的窗格快照。
 *
 * 会话与 agent 都在宿主里, 所以工具必须在宿主里; 而窗格只在 UI 进程里, 于是宿主看到的是一份发布副本:
 * 读取是只读副本上的操作, 写入(pane_send)则排队等所属窗口下一轮 poll 取走并应用。
 */
internal static class HostPaneTools
{
    private const string PaneListToolName = "pane_list";
    private const string PaneReadToolName = "pane_read";
    private const string PaneSendToolName = "pane_send";

    private const int DefaultLines = 200;
    private const int MaxLines = 2000;

    public static IDisposable Register(HarnessRemoteRuntime runtime, HostPaneWindows windows)
    {
        var tools = runtime.App.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the host pane tools require the tools service");
        var ctx = runtime.App.Ctx;
        return new DisposeBundle([
            tools.Register(PaneListDefinition(ctx, windows)),
            tools.Register(PaneReadDefinition(ctx, windows)),
            tools.Register(PaneSendDefinition(ctx, windows)),
        ]);
    }

    private static ToolDefinition PaneListDefinition(Context ctx, HostPaneWindows windows) => new()
    {
        Name = PaneListToolName,
        Description = "List the panes of every UI window connected to this host: window, pane id, kind (chat/shell/subagent), title, bound session or terminal, and which pane is focused. Read-only.",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject { ["format"] = FormatParameter.DeepClone() },
        },
        Output = new ToolOutputDefinition(PaneListSchema, (args, value) => Render(ctx, args, value)),
        IsConcurrencySafe = _ => true,
        // 没有 UI 连上来时窗格工具无从下手: 从工具表里消失, 免得每个会话都白背这份 schema。
        IsAvailable = () => windows.HasWindows,
        Execute = (_, _) => Task.FromResult<object?>(ListPanes(windows)),
    };

    private static ToolDefinition PaneReadDefinition(Context ctx, HostPaneWindows windows) => new()
    {
        Name = PaneReadToolName,
        Description = "Read the published content of one UI pane (trailing lines of its transcript or terminal screen). Read-only.",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("paneId"),
            ["properties"] = new JsonObject
            {
                ["paneId"] = new JsonObject { ["type"] = "integer", ["description"] = "Pane id from pane_list." },
                ["window"] = new JsonObject { ["type"] = "string", ["description"] = "Window id from pane_list; needed when several windows have a pane with the same id." },
                ["lines"] = LinesParameter.DeepClone(),
                ["format"] = FormatParameter.DeepClone(),
            },
        },
        Output = new ToolOutputDefinition(PaneReadSchema, (args, value) => Render(ctx, args, value)),
        IsConcurrencySafe = _ => true,
        IsAvailable = () => windows.HasWindows,
        Execute = (args, _) => Task.FromResult<object?>(ReadPane(windows, args)),
    };


    private static ToolDefinition PaneSendDefinition(Context ctx, HostPaneWindows windows) => new()
    {
        Name = PaneSendToolName,
        Description = "Send input to a pane of a UI window: `text` submits text (chat pane) or writes bytes (shell pane), `key` writes raw keys to a shell pane, `focus` switches that window's focused pane. Queued to the owning window; applied on its next poll. Read-write.",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("paneId", "kind"),
            ["properties"] = new JsonObject
            {
                ["paneId"] = new JsonObject { ["type"] = "integer", ["description"] = "Pane id from pane_list." },
                ["window"] = new JsonObject { ["type"] = "string", ["description"] = "Window id from pane_list; needed when several windows have a pane with the same id." },
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("text", "key", "focus"), ["description"] = "text: send/submit input; key: write raw keys to a shell pane; focus: switch focus." },
                ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Payload for kind=text." },
                ["keys"] = new JsonObject { ["type"] = "string", ["description"] = "Payload for kind=key (raw bytes written to a shell pane)." },
            },
        },
        Output = new ToolOutputDefinition(PaneSendSchema, (args, value) => Render(ctx, args, value)),
        IsConcurrencySafe = _ => false,
        IsAvailable = () => windows.HasWindows,
        Execute = (args, _) => Task.FromResult<object?>(SendPane(windows, args)),
    };

    private static JsonArray ListPanes(HostPaneWindows windows)
    {
        var rows = new List<JsonNode?>();
        foreach (var window in windows.Snapshot())
        {
            foreach (var pane in window.Panes)
                rows.Add(ProjectPane(window, pane));
        }
        return new JsonArray([.. rows]);
    }

    private static JsonObject ProjectPane(RemotePaneWindow window, RemotePane pane)
    {
        var row = new JsonObject
        {
            ["window"] = window.WindowId,
            ["id"] = pane.Id,
            ["kind"] = pane.Kind,
            ["title"] = pane.Title,
            ["focused"] = pane.Focused,
        };
        if (pane.SessionId is { Length: > 0 } sessionId)
            row["sessionId"] = sessionId;
        if (pane.PtyId is { Length: > 0 } ptyId)
            row["ptyId"] = ptyId;
        if (pane.Command is { Length: > 0 } command)
            row["command"] = command;
        if (pane.Exited)
            row["exited"] = true;
        return row;
    }

    /** 读一个窗格: 返回的是 UI 发布上来的尾行(发布上限决定最多能拿到多少)。 */
    private static JsonObject ReadPane(HostPaneWindows windows, JsonElement args)
    {
        var paneId = args.GetProperty("paneId").GetInt32();
        var windowId = OptionalString(args, "window");
        var window = windows.FindWindow(paneId, windowId)
            ?? throw new InvalidOperationException($"pane {paneId} is not published by any UI window{(windowId is null ? "" : $" of window {windowId}")} (run pane_list)");
        var pane = window.Panes.First(candidate => candidate.Id == paneId);
        return ReadResult(pane.Lines ?? [], RequestedLines(args), new JsonObject
        {
            ["window"] = window.WindowId,
            ["paneId"] = paneId,
            ["kind"] = pane.Kind,
            ["title"] = pane.Title,
        });
    }


    private static JsonObject SendPane(HostPaneWindows windows, JsonElement args)
    {
        var paneId = args.GetProperty("paneId").GetInt32();
        var kind = OptionalString(args, "kind") ?? "text";
        var payload = OptionalString(args, "text") ?? OptionalString(args, "keys") ?? "";
        var windowId = windows.QueuePaneInput(paneId, kind, payload)
            ?? throw new InvalidOperationException($"pane {paneId} is not published by any UI window (run pane_list)");
        return new JsonObject
        {
            ["paneId"] = paneId,
            ["kind"] = kind,
            ["window"] = windowId,
            ["result"] = "queued",
        };
    }

    private static JsonObject ReadResult(IReadOnlyList<string> lines, int requested, JsonObject header)
    {
        var take = Math.Min(lines.Count, requested);
        header["truncated"] = lines.Count > take;
        header["lines"] = new JsonArray([.. lines.Skip(lines.Count - take).Select(line => (JsonNode?)JsonValue.Create(line))]);
        return header;
    }

    private static int RequestedLines(JsonElement args)
        => args.TryGetProperty("lines", out var value) && value.ValueKind == JsonValueKind.Number
            ? Math.Clamp(value.GetInt32(), 1, MaxLines)
            : DefaultLines;

    private static string? OptionalString(JsonElement args, string name)
        => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /** 按 format 渲染: text 给纯文本行, json 给结构化原文, toon 经 toon 插件编码(缺失在请求时就报错)。 */
    private static IReadOnlyList<ContentBlock> Render(Context ctx, JsonElement args, JsonElement value)
    {
        var format = OptionalString(args, "format") ?? "text";
        switch (format)
        {
            case "json":
                return [new TextBlock(value.GetRawText())];
            case "toon":
                var codec = ctx.Get<ToonCodecService>(ToonCodecService.ServiceName, false)
                    ?? throw new InvalidOperationException("format \"toon\" requires the @deepseek-ai/dsh-toon plugin (it provides the toon-codec service)");
                return [new TextBlock(codec.Encode(JsonNode.Parse(value.GetRawText())))];
            default:
                return [new TextBlock(RenderText(value))];
        }
    }

    private static string RenderText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return RenderPaneListText(value);
        if (value.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String)
            return result.GetString() ?? "";
        IEnumerable<string> lines = value.TryGetProperty("lines", out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(line => line.GetString() ?? "")
            : [];
        var text = string.Join('\n', lines);
        if (value.TryGetProperty("truncated", out var truncated) && truncated.GetBoolean() && value.TryGetProperty("lines", out var kept))
            text = $"(truncated to the last {kept.GetArrayLength()} lines)\n{text}";
        return text;
    }

    private static string RenderPaneListText(JsonElement value)
    {
        if (value.GetArrayLength() == 0)
            return "(no panes: no UI window has published its panes yet)";
        var lines = new List<string>();
        foreach (var row in value.EnumerateArray())
        {
            var line = $"{row.GetProperty("window").GetString()} pane {row.GetProperty("id").GetInt32()} [{row.GetProperty("kind").GetString()}] {row.GetProperty("title").GetString()}";
            if (row.TryGetProperty("sessionId", out var sessionId))
                line += $" session={sessionId.GetString()}";
            if (row.TryGetProperty("ptyId", out var ptyId))
                line += $" pty={ptyId.GetString()}";
            if (row.GetProperty("focused").GetBoolean())
                line += " (focused)";
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    private static readonly JsonObject FormatParameter = new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray("text", "json", "toon"),
        ["description"] = "Output format: `text` (default, plain lines), `json` (structured JSON), or `toon` (requires the @deepseek-ai/dsh-toon plugin).",
    };

    private static readonly JsonObject LinesParameter = new()
    {
        ["type"] = "integer",
        ["description"] = $"Number of trailing lines to return (default {DefaultLines}, max {MaxLines}; the UI publishes at most the last few hundred lines of a pane).",
    };

    private static readonly JsonObject PaneListSchema = new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("window", "id", "kind", "title", "focused"),
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string" },
                ["id"] = new JsonObject { ["type"] = "integer" },
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("chat", "subagent", "shell") },
                ["title"] = new JsonObject { ["type"] = "string" },
                ["sessionId"] = new JsonObject { ["type"] = "string" },
                ["ptyId"] = new JsonObject { ["type"] = "string" },
                ["command"] = new JsonObject { ["type"] = "string" },
                ["focused"] = new JsonObject { ["type"] = "boolean" },
                ["exited"] = new JsonObject { ["type"] = "boolean" },
            },
        },
    };

    private static readonly JsonObject PaneReadSchema = new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("truncated", "lines"),
        ["properties"] = new JsonObject
        {
            ["window"] = new JsonObject { ["type"] = "string" },
            ["paneId"] = new JsonObject { ["type"] = "integer" },
            ["kind"] = new JsonObject { ["type"] = "string" },
            ["title"] = new JsonObject { ["type"] = "string" },
            ["sessionId"] = new JsonObject { ["type"] = "string" },
            ["truncated"] = new JsonObject { ["type"] = "boolean" },
            ["lines"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        },
    };

    private static readonly JsonObject PaneSendSchema = new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("paneId", "kind", "window", "result"),
        ["properties"] = new JsonObject
        {
            ["paneId"] = new JsonObject { ["type"] = "integer" },
            ["kind"] = new JsonObject { ["type"] = "string" },
            ["window"] = new JsonObject { ["type"] = "string" },
            ["result"] = new JsonObject { ["type"] = "string" },
        },
    };

    private sealed class DisposeBundle(IReadOnlyList<IDisposable> disposables) : IDisposable
    {
        public void Dispose()
        {
            foreach (var disposable in disposables)
                disposable.Dispose();
        }
    }
}







