using Dsh.Boot;
using Dsh.Plugins;
using Dsh.Plugins.TypeScript.Build;

using Dsh.Runtime;
using Dsh.ScriptHost;
using Dsh.Tui;

namespace Dsh.Host;

/** 入口组合根: 解析 CLI 参数并组合插件, 然后分发到 tui/gui/headless 分支。两个宿主 exe 的 Program 只做转发。 */
public static class HarnessEntrypoint
{
    /** 配置坏了不是"未处理异常": 打一行能照着修的说明再退出, 而不是让用户读 YamlDotNet 的栈。 */
    public static async Task<int> RunAsync(string[] args, string? defaultCommand = null)
    {
        try
        {
            global::Dsh.Plugins.Generated.DshPluginCatalog.RegisterAll();
            if (global::Dsh.Plugins.Generated.DshPluginCatalog.TryRunWorkerAsync(args) is { } worker)
                return await worker;
            return await RunCoreAsync(args, defaultCommand);
        }
        catch (InvalidDataException error)
        {
            await Console.Error.WriteLineAsync($"dsharp: {error.Message}");
            return 1;
        }
    }

    private static async Task<int> RunCoreAsync(string[] args, string? defaultCommand)
    {
        if (args.Contains(PtcScriptHost.HostArgument))
            return await PtcScriptHost.RunAsync(args);
        if (defaultCommand is not null && args is not ["host", ..] and not ["tui", ..])
            args = [defaultCommand, .. args];
        // The web process alone owns ASP.NET. Forward before parsing so this assembly knows no web options or WebBridge types.
        if (args.FirstOrDefault() == "web")
            return await WebHostLauncher.RunAsync(args[1..]);
        if (args.Length >= 2 && args[0] == "host" && args[1] == "web")
            return await WebHostLauncher.RunAsync(args[2..]);
        if (args.Length >= 2 && args[0] == "host" && args[1] == "share")
            return await HostShareCli.RunAsync(HarnessStorage.ResolveDefaultHome(), args[2..]);
        // machine/session/doctor have their own options (--host, --machine, ...): they are parsed as a whole, not by the loop below.
        if (FleetCli.Handles(args) && !args.Contains("--help") && !args.Contains("-h"))
            return await FleetCli.RunAsync(HarnessStorage.ResolveDefaultHome(), args, (home, sessionId) => RunEntrypointAsync(home, "tui", sessionId));

        string? resumeSessionId = null;
        var dumpConfig = false;
        var gpu = false;
        var shell = false;
        string? gpuScreenshot = null;
        string? gpuCapturePlan = null;
        string? gpuCard = null;
        var hostStdio = false;
        var hostServe = false;
        string? hostToken = null;
        string? hostListen = null;
        var positional = new List<string>();
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--session" when index + 1 < args.Length:
                    resumeSessionId = args[++index];
                    break;
                case "--dump-config":
                    dumpConfig = true;
                    break;
                case "--gpu":
                    gpu = true;
                    break;
                case "--shell":
                    shell = true;
                    break;
                case "--stdio":
                    hostStdio = true;
                    break;
                case "--serve":
                    hostServe = true;
                    break;
                case "--token" when index + 1 < args.Length:
                    hostToken = args[++index];
                    break;
                case "--listen" when index + 1 < args.Length:
                    hostListen = args[++index];
                    break;
                case "--gpu-screenshot" when index + 1 < args.Length:
                    gpuScreenshot = args[++index];
                    gpu = true;
                    break;
                case "--gpu-capture-plan" when index + 1 < args.Length:
                    gpuCapturePlan = args[++index];
                    gpu = true;
                    break;
                case "--gpu-card" when index + 1 < args.Length:
                    gpuCard = args[++index];
                    break;
                // 子命令自己的选项(config schema / storage 等): 原样透传给子命令解析, 不当未知选项报错。
                case "--write-template" or "--verify" or "--json" or "--markdown" or "--md"
                    or "--allow-unverified-compiler":
                    positional.Add(args[index]);
                    break;
                case "--path" when index + 1 < args.Length:
                    positional.Add(args[index]);
                    positional.Add(args[++index]);
                    break;
                case "--out" or "--sharpts" or "--esbuild" or "--contract" or "--entry" or "--plugins" or "--cache" when index + 1 < args.Length:
                    positional.Add(args[index]);
                    positional.Add(args[++index]);
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    // 未知的 --选项 必须报错: 否则会被当成任务提示词喂给 headless(例如把 `dsharp tui list` 误写成
                    // `dsharp --tui list`), 表现为"什么都没打印然后卡住"。
                    if (args[index].StartsWith("--", StringComparison.Ordinal))
                    {
                        await Console.Error.WriteLineAsync($"dsharp: unknown option \"{args[index]}\" (try --help)");
                        return 2;
                    }
                    positional.Add(args[index]);
                    break;
            }
        }

        // §18/D14: 统一持久化根只由 settings.storage.root > DSH_HOME 环境变量 > ~/.dsh 决定, 不再有 --home。
        var harnessHome = HarnessStorage.ResolveDefaultHome();
        if (dumpConfig)
        {
            var settings = HarnessSettings.Load(harnessHome);
            var discovery = await ConfigBoot.InspectPluginsAsync(
                new HarnessOptions(harnessHome, Directory.GetCurrentDirectory(), IsTui: false, Client: HarnessClientKinds.Host),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var lines = new List<string>
            {
                $"dsh-home: {harnessHome.Root}",
                $"provider: {settings.ResolveDefaultModel()?.Provider ?? "(not configured)"}",
                $"model: {settings.ResolveDefaultModel()?.Model ?? "(not configured)"}",
            };
            lines.AddRange(discovery.Descriptors
                .OrderBy(descriptor => descriptor.Package, StringComparer.Ordinal)
                .Select(descriptor => $"plugin: {descriptor.Package} ({HarnessPluginManager.FormatForm(descriptor.Form) ?? descriptor.Form.ToString()}, "
                    + $"enabled={(settings.Plugins.TryGetValue(descriptor.Package, out var setting) ? setting.Enabled : true)})"));
            lines.AddRange(discovery.Skipped.Select(skip => $"skipped: {Path.GetFileName(skip.File)}: {skip.Reason}"));
            await Console.Out.WriteLineAsync(string.Join('\n', lines));
            return 0;
        }

        var command = positional.FirstOrDefault();
        // 旧习惯别名: `dsharp attach <pty-id>` 等价 `dsharp tui attach <pty-id>`(仅命中宿主里的终端会话, 其它仍按任务走)。
        if (command == "attach"
            && positional.Count >= 2
            && await IsHostTerminalSessionAsync(harnessHome, positional[1]).ConfigureAwait(false))
            return await RunTuiAttachAsync(harnessHome, positional[1], gpu, shell, gpuScreenshot, gpuCard, gpuCapturePlan);
        switch (command)
        {
            case "tui":
                {
                    // 旧习惯的 `tui list/attach/kill-pty/daemon` 继续可用, 能力在宿主里(终端与 harness 会话都归宿主)。
                    var subcommand = positional.Skip(1).FirstOrDefault();
                    if (subcommand is "list")
                        return await RunTuiListAsync(harnessHome);
                    if (subcommand == "attach")
                    {
                        if (positional.Count < 3)
                        {
                            await Console.Error.WriteLineAsync("dsharp: tui attach requires a session id");
                            return 1;
                        }

                        return await RunTuiAttachAsync(harnessHome, positional[2], gpu, shell, gpuScreenshot, gpuCard, gpuCapturePlan);
                    }
                    if (subcommand is "kill-pty")
                    {
                        if (positional.Count < 3)
                        {
                            await Console.Error.WriteLineAsync("dsharp: tui kill-pty requires a terminal id (see `dsharp tui list`)");
                            return 1;
                        }

                        return await RunTuiKillPtyAsync(harnessHome, positional[2]);
                    }
                    if (subcommand is "daemon")
                        return await RunTuiDaemonAsync(harnessHome);
                    return await RunEntrypointAsync(harnessHome, "tui", resumeSessionId, gpu, shell, gpuScreenshot, gpuCard, gpuCapturePlan);
                }
            case "gui":
                // 组合插件之前先摘掉自己的控制台
                ConsoleWindow.DetachIfOwned();
                // macOS 的 Avalonia.Native(Cocoa) 要求 UI 在进程主线程初始化; GUI 的正常路径横跨多个 await,
                // 主线程会被宿主阻塞, 因此在首个 await 之前同步走主线程路径(此处仍在进程主线程上)。
                if (OperatingSystem.IsMacOS())
                    return RunGuiOnMainThread(harnessHome, resumeSessionId);
                return await RunEntrypointAsync(harnessHome, "gui", resumeSessionId);
            case "host":
                {
                    var subcommand = positional.Skip(1).FirstOrDefault();
                    if (subcommand is "serve" || hostServe)
                        return await RunHostServeAsync(harnessHome, hostStdio, hostToken, hostListen);
                    if (subcommand is "service")
                        return await RunHostServiceAsync(harnessHome, positional.Skip(2).FirstOrDefault());
                    if (subcommand is "restart")
                        return await RunHostRestartAsync(harnessHome, hostToken);
                    if (subcommand is "status")
                        return await RunHostStatusAsync(harnessHome);
                    if (subcommand is "repair")
                        return await RunHostRepairAsync(harnessHome, positional.Skip(2).ToList(), hostToken);
                    if (subcommand is "pty")
                        return await RunHostPtyAsync(harnessHome, positional.Skip(2).ToList(), hostToken);
                    await Console.Error.WriteLineAsync("dsharp: host requires a subcommand (serve | web | service | share | restart | status | repair | pty)");
                    return 1;
                }
            case "headless":
                return await BootCli.RunHeadlessAsync(harnessHome, string.Join(' ', positional.Skip(1)), resumeSessionId,
                    global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            case "storage":
                return await RunStorageCommandAsync(harnessHome, positional.Skip(1).ToList());
            case "config":
                return await RunConfigCommandAsync(positional.Skip(1).ToList());
            case "plugin":
                return await RunPluginCommandAsync(harnessHome, positional.Skip(1).ToList());
            case "register-terminal":
                return await TerminalEntryRegistration.RegisterAsync(Console.Out);
            case null:
                return await RunEntrypointAsync(harnessHome, "tui", resumeSessionId, gpu, shell, gpuScreenshot, gpuCard, gpuCapturePlan);
            default:
                return await BootCli.RunHeadlessAsync(harnessHome, string.Join(' ', positional), runtimeFactory:
                    global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        }
    }

    private static async Task<int> RunPluginCommandAsync(HarnessHome harnessHome, List<string> arguments)
    {
        var action = arguments.FirstOrDefault();
        if (action is not ("build" or "pack"))
        {
            await Console.Error.WriteLineAsync("dsharp: plugin requires a subcommand (build | pack)");
            return 2;
        }
        var pack = action == "pack";
        string? source = null;
        string? output = null;
        string? entry = null;
        string? sharpts = null;
        string? esbuild = null;
        string? contract = null;
        string? plugins = null;
        string? cache = null;
        var allowUnverifiedCompiler = false;
        for (var index = 1; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument == "--allow-unverified-compiler")
            {
                allowUnverifiedCompiler = true;
                continue;
            }
            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                if (index + 1 >= arguments.Count)
                {
                    await Console.Error.WriteLineAsync($"dsharp: option {argument} requires a value");
                    return 2;
                }
                var value = arguments[++index];
                switch (argument)
                {
                    case "--out": output = value; break;
                    case "--entry": entry = value; break;
                    case "--sharpts": sharpts = value; break;
                    case "--esbuild": esbuild = value; break;
                    case "--contract": contract = value; break;
                    case "--plugins": plugins = value; break;
                    case "--cache": cache = value; break;
                    default:
                        await Console.Error.WriteLineAsync($"dsharp: unknown option \"{argument}\"");
                        return 2;
                }
            }
            else if (source is null)
            {
                source = argument;
            }
            else
            {
                await Console.Error.WriteLineAsync($"dsharp: unexpected argument \"{argument}\"");
                return 2;
            }
        }
        if (source is null)
        {
            await Console.Error.WriteLineAsync(pack
                ? "usage: dsharp plugin pack <built-dir|package-dir|npm-spec|github:owner/repo> [--sharpts <SharpTS.dll>] [--out <archive.tar.gz>] [--entry <file>] [--esbuild <command>] [--contract <dll>] [--cache <dir>] [--allow-unverified-compiler]"
                : "usage: dsharp plugin build <package-dir|npm-spec|github:owner/repo> --sharpts <SharpTS.dll> [--out <dir>] [--plugins <dir>] [--entry <file>] [--esbuild <command>] [--contract <dll>] [--cache <dir>] [--allow-unverified-compiler]");
            return 2;
        }
        var sourceDirectory = Path.GetFullPath(source);
        if (pack && sharpts is null && TypeScriptPluginManifest.ExistsIn(sourceDirectory))
        {
            try
            {
                var manifest = TypeScriptPluginManifest.TryRead(sourceDirectory, out var failure)
                    ?? throw new InvalidOperationException(failure ?? "invalid TypeScript plugin manifest");
                var archive = output is not null
                    ? Path.GetFullPath(output)
                    : Path.Combine(Environment.CurrentDirectory, $"{manifest.Package.Replace('/', '-')}.tar.gz");
                TypeScriptPluginBuilder.Pack(sourceDirectory, archive);
                await Console.Out.WriteLineAsync($"packed {manifest.Package}: {archive}");
                return 0;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                await Console.Error.WriteLineAsync($"dsharp: plugin pack failed: {error.Message}");
                return 1;
            }
        }
        if (sharpts is null)
        {
            await Console.Error.WriteLineAsync($"dsharp: plugin {action} requires --sharpts <SharpTS.dll>");
            return 2;
        }
        var packArchive = pack
            ? output is not null ? Path.GetFullPath(output) : null
            : null;
        var outputDirectory = pack
            ? Path.Combine(packArchive is not null ? Path.GetDirectoryName(packArchive)! : Environment.CurrentDirectory,
                $".dsh-pack-build-{Guid.NewGuid():N}")
            : output is not null
                ? Path.GetFullPath(output)
                : Directory.Exists(sourceDirectory)
                    ? Path.Combine(sourceDirectory, "dsh-build")
                    : Path.Combine(Environment.CurrentDirectory, "dsh-build");
        var cacheDirectory = cache is not null
            ? Path.GetFullPath(cache)
            : Path.Combine(harnessHome.CachePath, "typescript-plugins");
        try
        {
            using var fetched = await TypeScriptPluginBuilder.FetchSourceAsync(source, outputDirectory,
                CancellationToken.None);
            var options = new TypeScriptPluginBuildOptions(
                fetched.DirectoryPath,
                outputDirectory,
                Path.GetFullPath(sharpts),
                contract ?? Path.Combine(AppContext.BaseDirectory, "Dsh.Plugins.TypeScript.Contracts.dll"),
                entry,
                esbuild ?? "npx --yes esbuild",
                VerifyToolchain: !allowUnverifiedCompiler,
                CacheDirectory: cacheDirectory);
            var result = await TypeScriptPluginBuilder.BuildAsync(options);
            if (pack)
            {
                var archive = packArchive ?? Path.Combine(Environment.CurrentDirectory, $"{result.Package.Replace('/', '-')}.tar.gz");
                TypeScriptPluginBuilder.Pack(result.OutputDirectory, archive);
                await Console.Out.WriteLineAsync($"packed {result.Package}: {archive}");
                try { Directory.Delete(result.OutputDirectory, recursive: true); } catch (IOException) { }
                return 0;
            }
            await Console.Out.WriteLineAsync($"built {result.Package}: {result.OutputDirectory}{(result.CacheHit ? " (cached)" : "")}");
            if (plugins is not null)
            {
                var installed = PluginInstall.InstallTypeScriptPackage(result.OutputDirectory,
                    Path.GetFullPath(plugins), overwrite: true,
                    directoryName: result.Package.Replace('/', '-'));
                HarnessSettings.UpdatePlugin(harnessHome, result.Package,
                    existing => (existing ?? new PluginSetting()) with { Enabled = true });
                await Console.Out.WriteLineAsync($"installed {result.Package}: {installed}");
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            await Console.Error.WriteLineAsync($"dsharp: plugin {action} failed: {error.Message}");
            return 1;
        }
    }

    /**
     * 宿主没有会话后端时立刻退出: 带着"没有会话后端"继续服务, 用户点开会话只会拿到
     * `no session persistence backend configured for resume` —— 真正的原因(库被占、插件没加载)被它盖住。
     * 原因已经由 `run/host.health` 与日志记下, 这里把它原样复述到 stderr。
     */
    private static async Task<int?> RefuseToServeWithoutSessionStoreAsync(HarnessApp app, HarnessHome home)
    {
        if (app.Ctx.Get<Dsh.Core.ISessionPersistence>(Dsh.Core.ISessionPersistence.ServiceName, false) is not null)
            return null;
        var paths = DshPaths.FromContext(app.Ctx) ?? DshPaths.Default(home.Root);
        var detail = HostHealth.Read(paths) is { IsFailure: true } health
            ? $"{health.Stage}: {health.Error ?? health.ErrorType ?? "unknown"}"
            : "the session backend did not register (see the sessionPersistence log lines)";
        await Console.Error.WriteLineAsync($"dsharp: host cannot start: {detail}").ConfigureAwait(false);
        return 1;
    }

    /**
     * `dsharp host restart`: 显式重启本机宿主。
     * 宿主里跑着的会话与它持有的终端会随之结束 —— 所以这条命令把"结束了什么"打印出来, 而不是静默重启。
     */
    private static async Task<int> RunHostRestartAsync(HarnessHome home, string? token)
    {
        var running = 0;
        if (await Dsh.RemoteHost.RemoteHostConnector.TryConnectClientAsync(home.Root, token, clientName: "host-restart", CancellationToken.None).ConfigureAwait(false) is { } client)
        {
            await using (client)
            {
                var sessions = await client.ListHostSessionsAsync(CancellationToken.None).ConfigureAwait(false);
                running = sessions.Count(session => session.Status != Dsh.RemoteHost.HostSessionStatuses.Exited);
            }
        }
        await Console.Out.WriteLineAsync($"dsharp: restarting the host for {home.Root} (ending {running} live session(s) and its terminals)").ConfigureAwait(false);
        try
        {
            await HostAutostart.RestartAsync(home, token, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            await Console.Error.WriteLineAsync($"dsharp: host restart failed: {error.Message}").ConfigureAwait(false);
            return 1;
        }
        await Console.Out.WriteLineAsync("dsharp: host restarted").ConfigureAwait(false);
        return 0;
    }

    /**
     * `dsharp host repair import [--from <dir>]` / `export --session <id> [--to <dir>]`:
     * 动作由宿主执行(它持有库), 这里只把命令递过去并把结果打出来。
     */
    private static async Task<int> RunHostRepairAsync(HarnessHome home, List<string> arguments, string? token)
    {
        var action = arguments.FirstOrDefault();
        if (action is not ("import" or "export"))
        {
            await Console.Error.WriteLineAsync("dsharp: host repair requires 'import' or 'export'").ConfigureAwait(false);
            return 2;
        }
        string? directory = null;
        string? sessionId = null;
        for (var index = 1; index < arguments.Count; index++)
        {
            switch (arguments[index])
            {
                case "--from" or "--to" when index + 1 < arguments.Count:
                    directory = arguments[++index];
                    break;
                case "--session" when index + 1 < arguments.Count:
                    sessionId = arguments[++index];
                    break;
                default:
                    await Console.Error.WriteLineAsync($"dsharp: unknown option \"{arguments[index]}\"").ConfigureAwait(false);
                    return 2;
            }
        }
        await HostAutostart.EnsureRunningAsync(home, token, CancellationToken.None).ConfigureAwait(false);
        if (await Dsh.RemoteHost.RemoteHostConnector.TryConnectClientAsync(home.Root, token, clientName: "host-repair", CancellationToken.None).ConfigureAwait(false) is not { } client)
        {
            await Console.Error.WriteLineAsync("dsharp: host is not reachable").ConfigureAwait(false);
            return 1;
        }
        await using (client)
        {
            var repair = client.GetCapability<Dsh.Workspace.IWorkspaceRepair>();
            if (repair is null)
            {
                await Console.Error.WriteLineAsync("dsharp: this host does not support session repair (host.repair)").ConfigureAwait(false);
                return 1;
            }
            try
            {
                var result = action == "import"
                    ? await repair.ImportAsync(directory, CancellationToken.None).ConfigureAwait(false)
                    : await repair.ExportAsync(sessionId ?? throw new InvalidOperationException("export requires --session <id>"), directory, CancellationToken.None).ConfigureAwait(false);
                await Console.Out.WriteLineAsync(result.Detail).ConfigureAwait(false);
                return 0;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or Dsh.Transport.JsonRpcException or StreamJsonRpc.RemoteRpcException)
            {
                await Console.Error.WriteLineAsync($"dsharp: host repair failed: {error.Message}").ConfigureAwait(false);
                return 1;
            }
        }
    }

    /**
     * `dsharp host pty list|attach <id>|kill <id>`: 终端归宿主之后, 这三件事仍然要能在命令行里做。
     * attach 把当前终端接到宿主里的那个 PTY 上(Ctrl+] 或终止进程即断开, 终端本体继续活着)。
     */
    private static async Task<int> RunHostPtyAsync(HarnessHome home, List<string> arguments, string? token)
    {
        var action = arguments.FirstOrDefault() ?? "list";
        if (action is not ("list" or "attach" or "kill"))
        {
            await Console.Error.WriteLineAsync("dsharp: host pty requires 'list', 'attach <id>' or 'kill <id>'").ConfigureAwait(false);
            return 2;
        }
        await HostAutostart.EnsureRunningAsync(home, token, CancellationToken.None).ConfigureAwait(false);
        if (await Dsh.RemoteHost.RemoteHostConnector.TryConnectClientAsync(home.Root, token, clientName: "host-pty", CancellationToken.None).ConfigureAwait(false) is not { } client)
        {
            await Console.Error.WriteLineAsync("dsharp: host is not reachable").ConfigureAwait(false);
            return 1;
        }
        await using (client)
        {
            if (action == "list")
            {
                var terminals = (await client.ListHostSessionsAsync(CancellationToken.None).ConfigureAwait(false))
                    .Where(session => session.Kind is Dsh.RemoteHost.HostSessionKinds.Terminal or Dsh.RemoteHost.HostSessionKinds.External)
                    .ToList();
                if (terminals.Count == 0)
                {
                    await Console.Out.WriteLineAsync("no terminal sessions").ConfigureAwait(false);
                    return 0;
                }
                foreach (var terminal in terminals)
                    await Console.Out.WriteLineAsync($"{terminal.SessionId}  {terminal.Kind,-8} {terminal.Status,-8} {terminal.Title}").ConfigureAwait(false);
                return 0;
            }
            if (arguments.Count < 2)
            {
                await Console.Error.WriteLineAsync($"dsharp: host pty {action} requires a pty id (see `dsharp host pty list`)").ConfigureAwait(false);
                return 2;
            }
            var id = arguments[1];
            if (action == "kill")
            {
                await client.Pty.StopPtyAsync(id, CancellationToken.None).ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"stopped {id}").ConfigureAwait(false);
                return 0;
            }
            using var rawMode = Dsh.Tui.TerminalRawMode.TryEnable(enableMouse: true, emitMouseReports: true);
            try
            {
                await client.Pty.AttachPtyAsync(id, Console.OpenStandardInput(), Console.OpenStandardOutput(), CancellationToken.None).ConfigureAwait(false);
                return 0;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or Dsh.Transport.JsonRpcException)
            {
                await Console.Error.WriteLineAsync($"dsharp: cannot attach to {id}: {error.Message}").ConfigureAwait(false);
                return 1;
            }
        }
    }

    /** 连接本机宿主; `ensureRunning` 为 true 时按需拉起(与 TUI/GUI 启动同一条路)。 */
    private static async Task<Dsh.RemoteHost.RemoteHostClient?> ConnectHostClientAsync(HarnessHome home, string clientName, bool ensureRunning)
    {
        if (ensureRunning)
            await HostAutostart.EnsureRunningAsync(home, token: null, CancellationToken.None).ConfigureAwait(false);
        return await Dsh.RemoteHost.RemoteHostConnector
            .TryConnectClientAsync(home.Root, null, clientName, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<bool> IsHostTerminalSessionAsync(HarnessHome home, string id)
    {
        if (!File.Exists(Dsh.RemoteHost.RemoteHostEndpoint.EndpointFile(home.Root)))
            return false;
        try
        {
            await using var client = await ConnectHostClientAsync(home, "tui-attach-probe", ensureRunning: false).ConfigureAwait(false);
            if (client is null)
                return false;
            var sessions = await client.ListHostSessionsAsync(CancellationToken.None).ConfigureAwait(false);
            return sessions.FirstOrDefault(session => string.Equals(session.SessionId, id, StringComparison.Ordinal))
                is { Kind: Dsh.RemoteHost.HostSessionKinds.Terminal or Dsh.RemoteHost.HostSessionKinds.External };
        }
        catch (Exception error) when (IsHostCliFailure(error))
        {
            return false;
        }
    }

    /** `dsharp tui list`: 列出宿主里的会话(harness 会话与终端), 便于复制 id 后 `tui attach` / `kill-pty`。 */
    private static async Task<int> RunTuiListAsync(HarnessHome home)
    {
        try
        {
            await using var client = await ConnectHostClientAsync(home, "tui-list", ensureRunning: true).ConfigureAwait(false);
            if (client is null)
            {
                await Console.Error.WriteLineAsync("dsharp: host is not reachable").ConfigureAwait(false);
                return 1;
            }
            var sessions = await client.ListHostSessionsAsync(CancellationToken.None).ConfigureAwait(false);
            if (sessions.Count == 0)
            {
                await Console.Out.WriteLineAsync("no host sessions").ConfigureAwait(false);
                return 0;
            }
            foreach (var session in sessions)
                await Console.Out.WriteLineAsync(
                    $"{session.SessionId}\t{session.Kind ?? Dsh.RemoteHost.HostSessionKinds.Harness}\t{session.Status}\t{session.Title ?? session.Cwd}")
                    .ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (IsHostCliFailure(error))
        {
            await Console.Error.WriteLineAsync($"dsharp: tui list failed: {error.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /** `dsharp tui attach <id>`: 终端会话接当前终端(Ctrl+] 离开且会话继续), harness/ACP 会话恢复进 TUI。 */
    private static async Task<int> RunTuiAttachAsync(
        HarnessHome home,
        string id,
        bool gpu,
        bool shell,
        string? gpuScreenshot,
        string? gpuCard,
        string? gpuCapturePlan)
    {
        try
        {
            await using var client = await ConnectHostClientAsync(home, "tui-attach", ensureRunning: true).ConfigureAwait(false);
            if (client is not null)
            {
                var sessions = await client.ListHostSessionsAsync(CancellationToken.None).ConfigureAwait(false);
                var target = sessions.FirstOrDefault(session => string.Equals(session.SessionId, id, StringComparison.Ordinal));
                if (target is { Kind: Dsh.RemoteHost.HostSessionKinds.Terminal or Dsh.RemoteHost.HostSessionKinds.External })
                {
                    await Console.Out.WriteLineAsync(
                        $"dsharp: attaching to {id} (host terminal; leave with {Dsh.Pty.ConsoleTunnel.DetachKeyName}; the session keeps running)")
                        .ConfigureAwait(false);
                    await Dsh.Pty.ConsoleTunnel.RunAsync(
                        (input, output, token) => client.Pty.AttachPtyAsync(id, input, output, token),
                        (columns, rows, token) => client.Pty.ResizePtyAsync(id, columns, rows, token),
                        CancellationToken.None).ConfigureAwait(false);
                    await Console.Out.WriteLineAsync($"dsharp: detached from {id}").ConfigureAwait(false);
                    return 0;
                }
            }
        }
        catch (Exception error) when (IsHostCliFailure(error))
        {
            await Console.Error.WriteLineAsync($"dsharp: cannot attach to {id}: {error.Message}").ConfigureAwait(false);
            return 1;
        }
        return await RunEntrypointAsync(home, "tui", id, gpu, shell, gpuScreenshot, gpuCard, gpuCapturePlan);
    }

    /** `dsharp tui kill-pty <id>`: 终止宿主里指名的终端会话。 */
    private static async Task<int> RunTuiKillPtyAsync(HarnessHome home, string id)
    {
        try
        {
            await using var client = await ConnectHostClientAsync(home, "tui-kill-pty", ensureRunning: false).ConfigureAwait(false);
            if (client is null)
            {
                await Console.Out.WriteLineAsync("host is not running").ConfigureAwait(false);
                return 0;
            }
            var sessions = await client.ListHostSessionsAsync(CancellationToken.None).ConfigureAwait(false);
            var target = sessions.FirstOrDefault(session => string.Equals(session.SessionId, id, StringComparison.Ordinal));
            if (target is null)
            {
                await Console.Error.WriteLineAsync($"dsharp: no session \"{id}\" on host (see `dsharp tui list`)").ConfigureAwait(false);
                return 1;
            }
            if (target.Kind is not (Dsh.RemoteHost.HostSessionKinds.Terminal or Dsh.RemoteHost.HostSessionKinds.External))
            {
                await Console.Error.WriteLineAsync(
                    $"dsharp: {id} is a {target.Kind ?? Dsh.RemoteHost.HostSessionKinds.Harness} session, not a terminal").ConfigureAwait(false);
                return 1;
            }
            await client.Pty.StopPtyAsync(id, CancellationToken.None).ConfigureAwait(false);
            await Console.Out.WriteLineAsync($"stopped {id}").ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (IsHostCliFailure(error))
        {
            await Console.Error.WriteLineAsync($"dsharp: tui kill-pty failed: {error.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /** `dsharp tui daemon`: PTY daemon 已并进宿主; 保留旧命令, 只需确保宿主在跑。 */
    private static async Task<int> RunTuiDaemonAsync(HarnessHome home)
    {
        try
        {
            await HostAutostart.EnsureRunningAsync(home, token: null, CancellationToken.None).ConfigureAwait(false);
            await Console.Out.WriteLineAsync("dsharp: host is running (the PTY daemon is part of `dsharp host serve`)").ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (IsHostCliFailure(error))
        {
            await Console.Error.WriteLineAsync($"dsharp: cannot start host: {error.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static bool IsHostCliFailure(Exception error)
        => error is IOException or InvalidOperationException or ArgumentException or TimeoutException
            or Dsh.Transport.JsonRpcException or StreamJsonRpc.RemoteRpcException;

    /** `dsharp host status`: 直接把 `run/host.health` 与端点状态讲清楚, 不打开会话库。 */
    private static async Task<int> RunHostStatusAsync(HarnessHome home)
    {
        var settings = HarnessSettings.Load(home);
        var paths = HarnessStorage.Paths(HarnessStorage.ApplyStorageRoot(home, settings), settings);
        var health = HostHealth.Read(paths);
        var endpoint = Dsh.RemoteHost.RemoteHostEndpoint.EndpointFile(home.Root);
        var up = File.Exists(endpoint);
        await Console.Out.WriteLineAsync($"endpoint: {(up ? endpoint : $"{endpoint} (absent)")}").ConfigureAwait(false);
        await Console.Out.WriteLineAsync(health is null
            ? "health: no record (the host has not started since this record was introduced)"
            : $"health: {health.Status} at {health.At:O} stage={health.Stage}"
              + (health.IsFailure ? $" error={health.ErrorType}: {health.Error}" : $" version={health.Version}")
              + (health.DatabasePath is { Length: > 0 } path ? $" db={path}" : "")).ConfigureAwait(false);
        return up ? 0 : 1;
    }

    /** 把宿主的守护交给用户级 systemd: 不需要 root, 也不需要 write 系统单元目录。 */
    private static async Task<int> RunHostServiceAsync(HarnessHome home, string? action)
    {
        var outcome = await HostService.RunAsync(home, action).ConfigureAwait(false);
        if (outcome.Ok)
            await Console.Out.WriteLineAsync(outcome.Message).ConfigureAwait(false);
        else
            await Console.Error.WriteLineAsync(outcome.Message).ConfigureAwait(false);
        return outcome.Ok ? 0 : 1;
    }

    private static async Task<int> RunHostServeAsync(HarnessHome home, bool useStdio, string? token, string? listen)
    {
        if (useStdio) return await HostStdio.RunAsync(home, token).ConfigureAwait(false);

        if (listen is not null)
            return await RunHostListenAsync(home, listen, token);

        using var instance = HostAutostart.TryAcquireInstance(home);
        if (instance is null)
        {
            using var connection = await Dsh.RemoteHost.RemoteHostConnector.ConnectAsync(home.Root, CancellationToken.None);
            return 0;
        }

        using var app = await ConfigBoot.Compose(new HarnessOptions(home, Directory.GetCurrentDirectory(), IsTui: false, Client: HarnessClientKinds.Host),
            global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        if (await RefuseToServeWithoutSessionStoreAsync(app, home).ConfigureAwait(false) is { } refusal)
            return refusal;
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(app);
        var factory = app.Ctx.Get<Dsh.RemoteHost.RemoteHostServerFactory>(Dsh.RemoteHost.RemoteHostServerFactory.ServiceName, false)
            ?? throw new InvalidOperationException("remote-host-server 插件未加载，无法启动 host");
        using var cancellation = new CancellationTokenSource();
        var server = factory.Create(
            new Dsh.RemoteHost.RemoteHostServerOptions(token, RequestShutdown: () => cancellation.Cancel()),
            backend);
        await Console.Out.WriteLineAsync($"dsharp host serving on {Dsh.RemoteHost.RemoteHostEndpoint.SocketPath(home.Root)}");
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        // SIGTERM 同样走正常收尾(登记表落盘、删 socket), 而不是被运行时直接终止。
        using var termination = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });
        await Dsh.RemoteHost.RemoteHostListener.ServeLoopbackAsync(server, home.Root, cancellation.Token);
        return 0;
    }

    /**
     * 局域网监听(手机客户端等): 直接服务 JSON-RPC, token 在握手里校验, 不写 run 目录的端口文件。
     * 非回环地址必须带 token: 否则一条裸 TCP 端口就能拿到这个宿主的全部会话与工具能力。
     */
    private static async Task<int> RunHostListenAsync(HarnessHome home, string listen, string? token)
    {
        if (!System.Net.IPEndPoint.TryParse(listen, out var endpoint))
        {
            await Console.Error.WriteLineAsync($"dsharp: invalid --listen \"{listen}\" (expected address:port, e.g. 0.0.0.0:47321)");
            return 2;
        }
        using var app = await ConfigBoot.Compose(new HarnessOptions(home, Directory.GetCurrentDirectory(), IsTui: false, Client: HarnessClientKinds.Host));
        if (await RefuseToServeWithoutSessionStoreAsync(app, home).ConfigureAwait(false) is { } lanRefusal)
            return lanRefusal;
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(app);
        token = Dsh.RemoteHost.RemoteHostListener.ResolveExposedToken(endpoint, token, requireToken: backend.ShareControl.Current is not null);
        var server = new Dsh.RemoteHost.RemoteHostServer(new Dsh.RemoteHost.RemoteHostServerOptions(token), backend);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        using var termination = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });
        await Dsh.RemoteHost.RemoteHostListener.ServeEndpointAsync(server, endpoint, async actual =>
        {
            await Console.Out.WriteLineAsync($"dsharp host listening on {actual}");
            if (token is { Length: > 0 })
                await Console.Out.WriteLineAsync($"token: {token}");
        }, cancellation.Token);
        return 0;
    }



    /**
     * `dsharp storage paths`: 打印 §18 解析后的根与各分区, 便于核对 settings.storage 是否生效。
     * `dsharp storage migrate <old> <new>`: 手动搬运(与启动时的自动迁移共用同一实现)。
     */
    /** `dsharp config schema`: 打印/校验/重写配置面(顶层 settings + 各插件参数, 全部来自编译期生成的 schema)。 */
    private static async Task<int> RunConfigCommandAsync(List<string> arguments)
    {
        var subcommand = arguments.FirstOrDefault();
        if (subcommand is null or "schema")
        {
            var path = ValueOf(arguments, "--path") ?? SettingsTemplate.DefaultPath;
            if (arguments.Contains("--write-template"))
            {
                var changed = SettingsTemplate.Write(path);
                await Console.Out.WriteLineAsync(changed
                    ? $"settings.yaml 生成块已更新（说明注释已保留）: {path}"
                    : $"settings.yaml 生成块已是最新: {path}");
                return 0;
            }
            if (arguments.Contains("--verify"))
            {
                var problem = SettingsTemplate.Verify(path);
                if (problem is null)
                {
                    await Console.Out.WriteLineAsync($"settings.yaml 生成块与配置面一致（说明注释未参与比较）: {path}");
                    return 0;
                }
                await Console.Error.WriteLineAsync(problem);
                return 1;
            }
            var format = arguments.Contains("--json") ? "json" : "markdown";
            await Console.Out.WriteAsync(SettingsSchemaCatalog.Render(format));
            return 0;
        }

        await Console.Error.WriteLineAsync("dsharp: config requires a subcommand (schema [--json|--markdown|--verify|--write-template])");
        return 1;
    }

    private static string? ValueOf(List<string> arguments, string option)
    {
        var index = arguments.IndexOf(option);
        return index >= 0 && index + 1 < arguments.Count ? arguments[index + 1] : null;
    }

    private static async Task<int> RunStorageCommandAsync(HarnessHome home, List<string> arguments)
    {
        var subcommand = arguments.FirstOrDefault();
        if (subcommand is null or "paths")
        {
            var settings = HarnessSettings.Load(home);
            var paths = HarnessStorage.Paths(home, settings);
            await Console.Out.WriteLineAsync($"root: {paths.Root}");
            foreach (var name in Dsh.Runtime.DshPaths.Names)
                await Console.Out.WriteLineAsync($"{name}: {paths.Path(name)}");
            return 0;
        }

        if (subcommand != "migrate")
        {
            await Console.Error.WriteLineAsync("dsharp: storage requires a subcommand (paths | migrate <old> <new>)");
            return 1;
        }

        if (arguments.Count < 3)
        {
            await Console.Error.WriteLineAsync("dsharp: storage migrate requires <old> and <new> roots");
            return 1;
        }

        var source = HarnessHome.Resolve(arguments[1]);
        var target = HarnessHome.Resolve(arguments[2]);
        if (!Directory.Exists(source.Root))
        {
            await Console.Error.WriteLineAsync($"dsharp: storage migrate old root {source.Root} does not exist");
            return 1;
        }

        // 搬运清单按"旧根自己的 settings"解析(改动后旧根里实际存在的分区名), 目标根的分区配置与此无关。
        var sourceSettings = HarnessSettings.Load(source);
        var results = HarnessStorage.Migrate(source, target, sourceSettings.Storage);
        foreach (var (directory, outcome) in results)
            await Console.Out.WriteLineAsync($"  {directory}: {outcome}");
        await Console.Out.WriteLineAsync(results.Count == 0
            ? "storage migrate: nothing to do (same root or nothing to move)"
            : $"storage migrate: {results.Count} partition(s) handled");
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: dsharp [options] [task...]
                   dsharp tui [list | attach <id> [--gpu] | kill-pty <pty-id> | daemon]
                   dsharp attach <pty-id> [--gpu]   (等价 dsharp tui attach <pty-id>)
                   dsharp tui --session <id> [--gpu]   (恢复 harness 会话; --gpu 开独立窗口)
                   dsharp gui [--session <id>]
                   dsharp web [--port N] [--print-token]   (启动独立安装的 dsharp-web，不在本进程加载 Web 框架)
                   dsharp headless "task"
                   dsharp host serve [--stdio] [--token <t>] [--listen <addr:port>]   (后台工作区宿主: --stdio 通过 ssh 桥接并承载 Host 帧及已启用的 LSP 协议能力; --listen 供手机等外部客户端直连)
                   dsharp host web [--port N] [--print-token]   (同上；只监听 127.0.0.1，跨设备用 ssh -L 转发)
                   dsharp host restart   (显式重启本机宿主: 其上正在跑的会话与终端会随之结束)
                   dsharp host status    (打印 run/host.health 与端点状态, 不打开会话库)
                   dsharp host share <status|enable|disable|space-create|invite|join|spaces|peers|revoke|revoke-all>
                    dsharp host service [install | status | uninstall]   (Linux: 用当前用户的 systemd 单元托管宿主)

                   dsharp register-terminal    (Linux: 注册为桌面环境的默认终端)                   dsharp storage paths        (打印 storage.root 与各分区解析结果)
                   dsharp storage migrate <old> <new>   (手动搬运旧根数据)
                   dsharp config schema [--json | --markdown]   (列出所有可配置项: 顶层 settings + 各插件参数)
                   dsharp config schema --verify [--path <模板>]        (校验 settings.yaml 模板存在)
                   dsharp config schema --write-template [--path <模板>] (兼容旧命令;模板由人工维护,不再自动改写)
            """);
        Console.WriteLine(FleetCli.Usage);
        Console.WriteLine("""

            Options:
              --session <id>     open an existing session (gui) or resume one (tui)
              --gpu              open the standalone terminal window with the GPU renderer
              --shell            start with a real shell pane (Dsh.Pty) in the focused slot
              --gpu-screenshot <path>  capture the GPU frame buffer to PNG/TIFF and exit
              --gpu-capture-plan <file>  drive scripted keys and capture multiple GPU frames (hidden window)
              --gpu-card <N|path>      pick the DRM card for bare-TTY GBM/KMS (e.g. 1 or /dev/dri/card1)
              --dump-config      print the resolved harness configuration and exit
              -h, --help         show this help

            tui kill-pty <pty-id>: 终止宿主里指定的那个终端会话(见 dsharp tui list)。

            tui attach 的 <id> 两种都支持(tmux 习惯):
              · 宿主里的终端会话(见 dsharp tui list) —— 直接接管它的字节流(Ctrl+] 离开, 会话继续运行);
              · harness 会话 —— 恢复进窗口(本终端 TUI; 加 --gpu 开独立窗口)。
            注: 另一个 TUI 进程内的 shell 窗格无法跨进程 attach。
            """);
    }

    private static async Task<int> RunEntrypointAsync(
        HarnessHome home,
        string entrypoint,
        string? resumeSessionId = null,
        bool gpu = false,
        bool shell = false,
        string? gpuScreenshot = null,
        string? gpuCard = null,
        string? gpuCapturePlan = null)
    {
        var options = new HarnessOptions(
            home,
            Directory.GetCurrentDirectory(),
            IsTui: entrypoint == "tui",
            OwnsSessions: entrypoint switch
            {
                // GUI 组合本地能力(编辑器、插件管理), 会话在 host 里。
                "gui" => false,
                // TUI 是纯客户端: 交互、截图、捕获计划、压测都只出界面/帧, 会话由 host 建与持有。
                "tui" => false,
                _ => true,
            },
            Client: entrypoint switch
            {
                "tui" => HarnessClientKinds.Tui,
                "gui" => HarnessClientKinds.Desktop,
                _ => HarnessClientKinds.Host,
            });
        using var app = await ConfigBoot.Compose(options, global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        // TUI 只做 UI: 组合根负责把本机宿主拉起来并连上, 会话来源交给它。
        await using var localHost = entrypoint == "tui"
            ? await ConnectLocalHostAsync(app.Home, options.Client, default)
            : null;
        if (localHost is not null)
            app.Ctx.SetOwn(Dsh.Workspace.WorkspaceHostProp.Name, localHost.Client);
        return await app.RunEntrypointAsync(entrypoint, new PluginEntrypointOptions(
            app.Home,
            Directory.GetCurrentDirectory(),
            resumeSessionId,
            gpu,
            shell,
            gpuScreenshot,
            gpuCapturePlan,
            gpuCard,
            StartLocalHostAsync,
            RestartLocalHostAsync));
    }

    /** 拉起本机宿主并连上; 返回的连接由调用方持有到 UI 结束。 */
    private static async Task<ConnectedLocalHost> ConnectLocalHostAsync(HarnessHome home, string? clientName, CancellationToken cancellationToken)
    {
        await HostAutostart.EnsureRunningAsync(home, token: null, cancellationToken).ConfigureAwait(false);
        var stream = await Dsh.RemoteHost.RemoteHostConnector.ConnectAsync(home.Root, cancellationToken).ConfigureAwait(false);
        var client = await Dsh.RemoteHost.RemoteHostClient
            .ConnectAsync(stream, token: null, clientName: clientName, cancellationToken).ConfigureAwait(false);
        return new ConnectedLocalHost(client);
    }

    /** 本机宿主连接的所有权包装: UI 跑完就断开, 宿主进程按设计继续活着。 */
    private sealed class ConnectedLocalHost(Dsh.RemoteHost.RemoteHostClient client) : IAsyncDisposable
    {
        public Dsh.RemoteHost.RemoteHostClient Client { get; } = client;

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    /** macOS 专用: 由进程主线程同步组合 harness 并运行 GUI(Avalonia.Native 要求主线程初始化 UI)。 */
    private static int RunGuiOnMainThread(HarnessHome home, string? resumeSessionId)
    {
        var cwd = Directory.GetCurrentDirectory();
        using var app = ConfigBoot.Compose(new HarnessOptions(home, cwd, IsTui: false, OwnsSessions: false, Client: HarnessClientKinds.Desktop),
            global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime).GetAwaiter().GetResult();
        return Dsh.Gui.GuiRunner.RunOnMainThread(app, cwd, resumeSessionId, StartLocalHostAsync, RestartLocalHostAsync);
    }

    /** GUI 连接本机 host 时按需拉起: 以脱离会话的方式起 `host serve`, 与 CLI 的 `session *` 一致。 */
    private static Task StartLocalHostAsync(string harnessHome, CancellationToken cancellationToken)
        => HostAutostart.EnsureRunningAsync(HarnessHome.Resolve(harnessHome), token: null, cancellationToken);

    /** GUI 失败窗口的"重启宿主": 请旧宿主收尾、等它让出 host.lock, 再拉起一个新的。 */
    private static Task RestartLocalHostAsync(string harnessHome, CancellationToken cancellationToken)
        => HostAutostart.RestartAsync(HarnessHome.Resolve(harnessHome), token: null, cancellationToken);
}






