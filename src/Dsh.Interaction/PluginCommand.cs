using Dsh.Boot;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Plugins;
using System.Runtime.CompilerServices;

namespace Dsh.Interaction;

public static class PluginCommand
{
    public readonly record struct Mutation(string Subcommand, string Target, string? ArtifactPath = null, bool Force = false);

    public static async Task<RemoteCommandResult> ExecuteWithLocalManagerSyncAsync(
        Context ctx,
        bool skipLocalManager,
        string line,
        Func<Task<RemoteCommandResult>> executeHost)
    {
        if (ParseMutationCommand(line) is not { } mutation
            || skipLocalManager
            || ctx.GetProp("hostBackendInProcess") is true
            || ctx.Get<HarnessPluginManager>("pluginManager", false) is not { } localManager)
            return await executeHost();
        if (mutation.Subcommand is "remove" or "reload" or "disable"
            && await localManager.DetachForExternalMutationAsync(
                mutation.Target, reclaimArtifact: mutation.Subcommand is "remove" or "reload") is { } error)
            return new RemoteCommandResult(Known: true, Text: error, FollowupPrompt: null);
        try
        {
            return await executeHost();
        }
        finally
        {
            var discoverArtifacts = mutation.Subcommand == "add" || mutation.ArtifactPath is not null;
            await localManager.SynchronizeWithDiskAsync(discoverArtifacts: discoverArtifacts);
        }
    }

    public static Mutation? ParseMutationCommand(string input)
    {
        if (!input.StartsWith("/plugins", StringComparison.Ordinal)
            || CommandsService.ParseCommand(input) is not { Name: "plugins" } command)
            return null;
        var arguments = command.Selector is { Length: > 0 } selector ? $"{selector}{command.RawInput}" : command.RawInput;
        return ParseMutation(arguments.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static Mutation? ParseMutation(string[] tokens)
    {
        if (tokens.Length < 2) return null;
        return tokens[0] switch
        {
            "add" => new("add", string.Join(' ', tokens.Skip(1)).Trim()),
            "remove" when tokens.Skip(1).FirstOrDefault(token => token != "--force") is { } package
                => new("remove", package, Force: tokens.Contains("--force", StringComparer.Ordinal)),
            "enable" or "disable" => new(tokens[0], tokens[1]),
            "reload" => new("reload", tokens[1], tokens.Length > 2 ? string.Join(' ', tokens.Skip(2)).Trim() : null),
            BanRead or EnableRead or BanWrite or EnableWrite or BanNetwork or EnableNetwork => new(tokens[0], tokens[1]),
            _ => null,
        };
    }

    public static IDisposable Register(Context ctx, PluginCatalog catalog)
    {
        var commands = ctx.Get<CommandsService>(CommandsService.ServiceName, false)!;
        return commands.Register(new CommandDefinition
        {
            Name = "plugins",
            Description = "List, add, remove, disable, or enable DSH plugin modules and set their read, write, or network permissions",
            Input = new CommandInputDescriptor($"list | add <pkg|path> | {PackageOps}"),
            Subcommands = MenuSubcommands,
            Handler = invocation =>
            {
                var tokens = invocation.RawInput.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var manager = ctx.Get<HarnessPluginManager>("pluginManager", false);
                if (tokens.Length == 0 || tokens[0] == "list")
                {
                    var lines = manager is not null
                        ? manager.GetPluginSummaries().Select(summary => $"{summary.Package}: {summary.Description}")
                        : catalog.PackageNames.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal);
                    var failures = manager?.LoadFailures ?? [];
                    var failed = failures.Count == 0
                        ? ""
                        : $"\n加载失败 ({failures.Count}):\n" + string.Join('\n',
                            failures.Select(skip => $"  {Path.GetFileName(skip.File)}: {skip.Reason}"));
                    return Task.FromResult<CommandResult>(
                        new CommandResult.Success($"{string.Join('\n', lines)}{failed}\n{Ops}"));
                }
                if (tokens[0] == "doctor")
                {
                    var failures = manager?.LoadFailures ?? [];
                    var report = failures.Count == 0
                        ? "plugins doctor: 未发现跳过或装载失败的制品"
                        : "plugins doctor: 发现 " + failures.Count + " 个跳过/失败制品\n"
                            + string.Join('\n', failures.Select(skip => $"  {skip.File}: {skip.Reason}"));
                    return Task.FromResult<CommandResult>(new CommandResult.Success(
                        report + "\n排查顺序: 导出符号(dsh_plugin_package/dsh_plugin_entry) → ABI 版本 → 是否 NativeLib=Shared 产物;"
                        + "运行期装载仅支持原生共享库(.so/.dylib,或 Windows 下的原生 .dll)"));
                }
                if (manager is null)
                {
                    return Task.FromResult<CommandResult>(
                        new CommandResult.Error("plugin manager is not available"));
                }
                if (ParseMutation(tokens) is { } mutation)
                    return ExecuteMutationAsync(manager, mutation);
                return Task.FromResult<CommandResult>(
                    new CommandResult.Error($"usage: /plugins list | doctor | add <pkg|path> | {PackageOps}"));
            },
        });
    }

    private static Task<CommandResult> ExecuteMutationAsync(HarnessPluginManager manager, Mutation mutation)
        => RunAsync(mutation.Subcommand switch
        {
            "add" => manager.AddAsync(mutation.Target),
            "remove" => manager.RemoveAsync(mutation.Target, mutation.Force),
            "disable" => manager.DisableAsync(mutation.Target),
            "enable" => manager.EnableAsync(mutation.Target),
            "reload" => manager.ReloadAsync(mutation.Target, mutation.ArtifactPath),
            BanRead => manager.SetPermissionAsync(mutation.Target, PluginPermission.Read, allowed: false),
            EnableRead => manager.SetPermissionAsync(mutation.Target, PluginPermission.Read, allowed: true),
            BanWrite => manager.SetPermissionAsync(mutation.Target, PluginPermission.Write, allowed: false),
            EnableWrite => manager.SetPermissionAsync(mutation.Target, PluginPermission.Write, allowed: true),
            BanNetwork => manager.SetPermissionAsync(mutation.Target, PluginPermission.Network, allowed: false),
            EnableNetwork => manager.SetPermissionAsync(mutation.Target, PluginPermission.Network, allowed: true),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation)),
        });

    private const string BanRead = "ban_read";
    private const string EnableRead = "enable_read";
    private const string BanWrite = "ban_write";
    private const string EnableWrite = "enable_write";
    private const string BanNetwork = "ban_network";
    private const string EnableNetwork = "enable_network";
    private const string PackageOps = $"remove <pkg> [--force] | disable <pkg> | enable <pkg> | reload <pkg> [path] | {BanRead} <pkg> | {EnableRead} <pkg> | {BanWrite} <pkg> | {EnableWrite} <pkg> | {BanNetwork} <pkg> | {EnableNetwork} <pkg>";

    private static string Ops => RuntimeFeature.IsDynamicCodeSupported
        ? $"ops: list | doctor | add <pkg|path> | {PackageOps}"
        : $"ops: list | doctor | add <native library path> | {PackageOps}";

    /** The command overlay's subcommand menu; the package argument is completed from the plugin manager by the front end. */
    private static IReadOnlyList<CommandDescriptor> MenuSubcommands
    {
        get
        {
            var package = new CommandArgumentSchema(PackageArgument, "select", "Plugin package", Required: true);
            return
            [
                new CommandDescriptor("list", "List plugins and their state"),
                new CommandDescriptor("doctor", "Explain skipped or failed plugin artifacts"),
                new CommandDescriptor("add", "Install a plugin by package name or library path",
                    ArgumentSchemas: [new CommandArgumentSchema("package-or-path", "text", "Package name or plugin library path", Required: true)]),
                new CommandDescriptor("remove", "Uninstall a plugin", ArgumentSchemas: [package]),
                new CommandDescriptor("disable", "Disable a plugin", ArgumentSchemas: [package]),
                new CommandDescriptor("enable", "Enable a plugin", ArgumentSchemas: [package]),
                new CommandDescriptor("reload", "Reload a plugin in place or from a new library path",
                    ArgumentSchemas: [package, new CommandArgumentSchema("path", "text", "Optional updated plugin library path", Required: false)]),
                new CommandDescriptor(BanRead, "Deny reads through the sandbox broker", ArgumentSchemas: [package]),
                new CommandDescriptor(EnableRead, "Allow reads through the sandbox broker", ArgumentSchemas: [package]),
                new CommandDescriptor(BanWrite, "Deny writes through the sandbox broker", ArgumentSchemas: [package]),
                new CommandDescriptor(EnableWrite, "Allow writes through the sandbox broker", ArgumentSchemas: [package]),
                new CommandDescriptor(BanNetwork, "Deny network access through the sandbox broker", ArgumentSchemas: [package]),
                new CommandDescriptor(EnableNetwork, "Allow network access through the sandbox broker", ArgumentSchemas: [package]),
            ];
        }
    }

    /** Argument schema name whose candidates are the installed plugin packages. */
    public const string PackageArgument = "package";

    private static async Task<CommandResult> RunAsync(Task<string> operation)
    {
        var message = await operation;
        return new CommandResult.Success(message);
    }
}
