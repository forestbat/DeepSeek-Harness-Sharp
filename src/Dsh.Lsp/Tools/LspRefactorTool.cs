using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/**
 * T11 (I14): 唯一的写路径。
 *
 * 默认 preview, 只把将要发生的编辑算出来; apply=true 才落盘, 并带上 WriteTargets 走审批。
 */
internal static class LspRefactorTool
{
    public const string Name = "lsp_refactor";

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Prepare or apply a rename, or list and apply code actions. Preview is the default; nothing is written unless apply is true.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["action"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("prepare_rename", "rename", "code_actions", "apply_code_action"),
                        ["description"] = "Defaults to prepare_rename.",
                    },
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["end_line"] = LspToolSupport.LineParameter("1-based end line for code action ranges."),
                    ["end_character"] = LspToolSupport.CharacterParameter(),
                    ["new_name"] = LspToolSupport.StringParameter("Replacement name for rename."),
                    ["title"] = LspToolSupport.StringParameter("Code action title to apply."),
                    ["apply"] = LspToolSupport.BooleanParameter("Write the edit to disk; false previews only."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            WriteTargets = Writes,
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var action = LspJson.String(args, "action") ?? "prepare_rename";
        var position = LspToolSupport.Position(args);
        var apply = LspToolSupport.Bool(args, "apply");
        var body = action switch
        {
            "prepare_rename" => await PrepareAsync(workspace, path, position, exec).ConfigureAwait(false),
            "rename" => await RenameAsync(args, workspace, path, position, apply, exec).ConfigureAwait(false),
            "code_actions" => await ActionsAsync(workspace, path, args, position, exec).ConfigureAwait(false),
            "apply_code_action" => await ApplyActionAsync(args, workspace, path, position, apply, exec).ConfigureAwait(false),
            _ => throw new ArgumentException($"unknown action '{action}'"),
        };
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["action"] = action,
            ["applied"] = apply && action is "rename" or "apply_code_action" && body["applied"]?.GetValue<bool>() == true,
            ["result"] = body,
        };
    }

    private static async Task<JsonObject> PrepareAsync(
        LspWorkspace workspace,
        string path,
        LspPosition position,
        ToolRunContext exec)
    {
        var target = await workspace.PrepareRenameAsync(path, position, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["metadata"] = LspToolSupport.Metadata(
                "lsp:prepareRename",
                target is null,
                target is null ? "the server cannot rename this position" : null),
            ["range"] = target is null ? null : LspToolSupport.Range(target.Range),
            ["placeholder"] = target?.Placeholder,
        };
    }

    private static async Task<JsonObject> RenameAsync(
        JsonElement args,
        LspWorkspace workspace,
        string path,
        LspPosition position,
        bool apply,
        ToolRunContext exec)
    {
        var newName = LspJson.String(args, "new_name")
            ?? throw new ArgumentException("new_name is required for rename");
        var result = await workspace.ApplyRenameAsync(path, position, newName, apply, exec.Signal).ConfigureAwait(false);
        return Applied(result, apply);
    }

    private static async Task<JsonObject> ActionsAsync(
        LspWorkspace workspace,
        string path,
        JsonElement args,
        LspPosition position,
        ToolRunContext exec)
    {
        var actions = await workspace.GetCodeActionsAsync(path, Window(args, position), exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["metadata"] = LspToolSupport.Metadata(
                "lsp:codeAction",
                actions.Count == 0,
                actions.Count == 0 ? "the server offered no code action for this range" : null),
            ["actions"] = new JsonArray(actions.Select(action => (JsonNode?)new JsonObject
            {
                ["title"] = action.Title,
                ["kind"] = action.Kind,
                ["isPreferred"] = action.IsPreferred,
                ["disabled"] = action.IsDisabled,
                ["reason"] = action.DisabledReason,
                ["conflicts"] = Conflicts(action.Edit),
            }).ToArray()),
        };
    }

    private static async Task<JsonObject> ApplyActionAsync(
        JsonElement args,
        LspWorkspace workspace,
        string path,
        LspPosition position,
        bool apply,
        ToolRunContext exec)
    {
        var title = LspJson.String(args, "title")
            ?? throw new ArgumentException("title is required for apply_code_action");
        var result = await workspace
            .ApplyCodeActionAsync(path, Window(args, position), title, apply, exec.Signal)
            .ConfigureAwait(false);
        return Applied(result, apply);
    }

    /** 落盘前的诊断只作提示: 有问题的编辑照样如实报告, 由调用方决定下一步。 */
    private static JsonObject Applied(WorkspaceEditApplyResult result, bool apply)
        => new()
        {
            ["metadata"] = LspToolSupport.Metadata(
                "lsp:workspaceEdit",
                result.Conflicted,
                result.Conflicted ? "the edit conflicts with the current file contents" : null),
            ["applied"] = apply && result.IsValid,
            ["written"] = apply,
            ["documents"] = new JsonArray(result.Documents.Select(document => (JsonNode?)new JsonObject
            {
                ["uri"] = document.Uri,
                ["valid"] = document.Issues.Count == 0,
                ["issues"] = new JsonArray(document.Issues.Select(issue => (JsonNode?)new JsonObject
                {
                    ["code"] = issue.Code,
                    ["message"] = issue.Message,
                    ["range"] = issue.Range is { } range ? LspToolSupport.Range(range) : null,
                }).ToArray()),
                ["text"] = apply ? null : document.NewText,
            }).ToArray()),
            ["command"] = result.Command is { } command
                ? new JsonObject
                {
                    ["command"] = command.Command,
                    ["error"] = command.Error,
                }
                : null,
        };

    /** 冲突只来自同一文档内的重叠编辑: 落盘前先说清哪几处打架。 */
    private static JsonArray? Conflicts(WorkspaceEditFact? edit)
    {
        if (edit is null)
            return null;
        var conflicts = new JsonArray();
        foreach (var document in edit.Documents)
        {
            var ordered = document.Edits.OrderBy(editFact => editFact.Range.Start.CompareTo(editFact.Range.End)).ToArray();
            for (var index = 1; index < ordered.Length; index++)
            {
                if (!ordered[index - 1].Range.Overlaps(ordered[index].Range))
                    continue;
                conflicts.Add(new JsonObject
                {
                    ["uri"] = document.Uri,
                    ["first"] = LspToolSupport.Range(ordered[index - 1].Range),
                    ["second"] = LspToolSupport.Range(ordered[index].Range),
                });
            }
        }

        return conflicts.Count == 0 ? null : conflicts;
    }

    private static LspRange Window(JsonElement args, LspPosition position)
        => new(
            position,
            new LspPosition(
                Math.Max(0, (LspJson.Int32(args, "end_line") ?? position.Line + 1) - 1),
                Math.Max(0, (LspJson.Int32(args, "end_character") ?? position.Character + 1) - 1)));

    /** 只有会真正落盘的调用才申报写目标; preview 不碰磁盘。 */
    private static IReadOnlyList<string> Writes(JsonElement args, ToolRunContext exec)
    {
        if (!LspToolSupport.Bool(args, "apply"))
            return [];
        var path = LspJson.String(args, "path");
        if (path is null)
            return [];
        var root = LspJson.String(args, "root")
            ?? exec.Agent?.Session.WorkingDirectory
            ?? Environment.CurrentDirectory;
        return [Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path))];
    }
}
