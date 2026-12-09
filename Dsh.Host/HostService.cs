using System.Diagnostics;
using Dsh.Boot;

namespace Dsh.Host;

/**
 * 宿主守护: 用当前用户的 systemd 单元托管 `host serve`, 不依赖 root/sudo。
 *
 * `Restart=on-failure` 而不是 `always`: 宿主在"已有实例占着锁"与正常 SIGTERM 收尾两种情况下都以 0 退出,
 * 那是设计内的结束, 不该被反复拉起。
 */
public static class HostService
{
    internal const string UnitName = "dsharp-host.service";

    public sealed record ServiceOutcome(bool Ok, string Message);

    public static async Task<ServiceOutcome> RunAsync(HarnessHome home, string? action)
    {
        if (action is not (null or "install" or "uninstall" or "status"))
            return new ServiceOutcome(false, "用法: dsharp host service [install | status | uninstall]");
        if (OperatingSystem.IsWindows())
            return action switch
            {
                "install" => await InstallWindowsAsync(home).ConfigureAwait(false),
                "uninstall" => await RunToolAsync("schtasks", ["/Delete", "/TN", WindowsTaskName, "/F"]).ConfigureAwait(false),
                "status" => await RunToolAsync("schtasks", ["/Query", "/TN", WindowsTaskName]).ConfigureAwait(false),
                _ => new ServiceOutcome(false, "用法: dsharp host service [install | status | uninstall]"),
            };
        if (OperatingSystem.IsMacOS())
            return action switch
            {
                "install" => await InstallMacAsync(home).ConfigureAwait(false),
                "uninstall" => await UninstallMacAsync().ConfigureAwait(false),
                "status" => await RunToolAsync("launchctl", ["list", MacLabel]).ConfigureAwait(false),
                _ => new ServiceOutcome(false, "用法: dsharp host service [install | status | uninstall]"),
            };
        if (!OperatingSystem.IsLinux())
            return new ServiceOutcome(false, "dsharp host service 支持 Linux(systemd)、Windows(登录任务) 与 macOS(LaunchAgent)");
        return action switch
        {
            "install" => await InstallAsync(home).ConfigureAwait(false),
            "uninstall" => await UninstallAsync().ConfigureAwait(false),
            "status" => await StatusAsync().ConfigureAwait(false),
            _ => new ServiceOutcome(false, "用法: dsharp host service [install | status | uninstall]"),
        };
    }

    private const string WindowsTaskName = "dsharp-host";

    private const string MacLabel = "com.dsh.host";

    /**
     * Windows 没有用户级 systemd 的等价物: 用"登录时运行"的计划任务。
     * 命令行经 cmd 设好 DSH_HOME 再起宿主 —— 计划任务本身没有环境变量。
     */
    private static async Task<ServiceOutcome> InstallWindowsAsync(HarnessHome home)
    {
        var (executable, arguments) = HostAutostart.ServeCommand();
        var command = string.Join(' ', new[] { executable }.Concat(arguments));
        var line = $"cmd.exe /c set \"{HarnessHome.HomeEnv}={home.Root}\" && \"{command}\"";
        var created = await RunToolAsync("schtasks",
            ["/Create", "/SC", "ONLOGON", "/TN", WindowsTaskName, "/TR", line, "/F"]).ConfigureAwait(false);
        return created.Ok
            ? created with { Message = $"已创建登录任务 {WindowsTaskName}: {line}" }
            : created;
    }

    private static Task<ServiceOutcome> InstallMacAsync(HarnessHome home)
    {
        var (executable, arguments) = HostAutostart.ServeCommand();
        var plist = MacPlist(executable, arguments, home.Root);
        var path = MacPlistPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, plist);
        return RunToolAsync("launchctl", ["load", "-w", path]);
    }

    private static async Task<ServiceOutcome> UninstallMacAsync()
    {
        var path = MacPlistPath();
        var unload = await RunToolAsync("launchctl", ["unload", "-w", path]).ConfigureAwait(false);
        if (File.Exists(path))
            File.Delete(path);
        return unload with { Message = unload.Ok ? $"已卸载并删除 {path}" : $"已删除 {path}；卸载返回: {unload.Message}" };
    }

    /** LaunchAgent 内容; 与安装动作分开, 便于把"写什么"单独校验。 */
    public static string MacPlist(string executable, IReadOnlyList<string> arguments, string harnessHome)
    {
        var items = string.Join("", new[] { executable }.Concat(arguments)
            .Select(part => $"    <string>{System.Security.SecurityElement.Escape(part)}</string>\n"));
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\">\n<dict>\n" +
            $"  <key>Label</key><string>{MacLabel}</string>\n" +
            "  <key>ProgramArguments</key>\n  <array>\n" + items + "  </array>\n" +
            $"  <key>EnvironmentVariables</key><dict><key>{HarnessHome.HomeEnv}</key><string>{System.Security.SecurityElement.Escape(harnessHome)}</string></dict>\n" +
            "  <key>RunAtLoad</key><true/>\n" +
            "  <key>KeepAlive</key><false/>\n" +
            "</dict>\n</plist>\n";
    }

    private static string MacPlistPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", $"{MacLabel}.plist");

    /** 调一个外部工具并把它的话原样回报(退出码决定成败)。 */
    private static async Task<ServiceOutcome> RunToolAsync(string fileName, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info) ?? throw new IOException($"无法启动 {fileName}");
            var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            var error = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            var text = (output + error).Trim();
            return new ServiceOutcome(process.ExitCode == 0, text.Length > 0 ? text : "ok");
        }
        catch (Exception failure) when (failure is IOException or System.ComponentModel.Win32Exception)
        {
            return new ServiceOutcome(false, $"无法运行 {fileName}: {failure.Message}");
        }
    }

    /** 单元文件内容; 与安装动作分开, 便于把"写什么"单独校验。 */
    public static string UnitFile(HarnessHome home)
    {
        var (executable, arguments) = HostAutostart.ServeCommand();
        var command = string.Join(' ', new[] { executable }.Concat(arguments).Select(Quote));
        return "[Unit]\n" +
            "Description=dsharp host daemon\n" +
            "After=default.target\n" +
            "\n" +
            "[Service]\n" +
            "Type=simple\n" +
            $"Environment={HarnessHome.HomeEnv}={home.Root}\n" +
            $"ExecStart={command}\n" +
            "Restart=on-failure\n" +
            "RestartSec=2\n" +
            "KillSignal=SIGTERM\n" +
            "TimeoutStopSec=20\n" +
            "\n" +
            "[Install]\n" +
            "WantedBy=default.target\n";
    }

    private static async Task<ServiceOutcome> InstallAsync(HarnessHome home)
    {
        var path = UnitPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, UnitFile(home)).ConfigureAwait(false);
        var reload = await SystemctlAsync("daemon-reload").ConfigureAwait(false);
        if (!reload.Ok)
            return reload;
        var enable = await SystemctlAsync($"enable --now {UnitName}").ConfigureAwait(false);
        return enable.Ok
            ? enable with { Message = $"已安装 {path} 并启动 {UnitName}；开机自启用 linger 保障（loginctl enable-linger {Environment.UserName}）" }
            : enable;
    }

    private static async Task<ServiceOutcome> UninstallAsync()
    {
        var stop = await SystemctlAsync($"disable --now {UnitName}").ConfigureAwait(false);
        var path = UnitPath();
        if (File.Exists(path))
            File.Delete(path);
        await SystemctlAsync("daemon-reload").ConfigureAwait(false);
        return stop with { Message = stop.Ok ? $"已停用并删除 {path}" : $"已删除 {path}；停用失败: {stop.Message}" };
    }

    private static async Task<ServiceOutcome> StatusAsync()
    {
        var active = await SystemctlAsync($"is-active {UnitName}").ConfigureAwait(false);
        var enabled = await SystemctlAsync($"is-enabled {UnitName}").ConfigureAwait(false);
        return new ServiceOutcome(true, $"{UnitName}: {active.Message.Trim()} / {enabled.Message.Trim()}\n单元: {UnitPath()}");
    }

    private static string UnitPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user", UnitName);

    /** systemctl --user 的 is-active/is-enabled 用退出码表达状态, 这里只回报文本, 不做成败判定。 */
    private static async Task<ServiceOutcome> SystemctlAsync(string arguments)
    {
        var info = new ProcessStartInfo("systemctl", $"--user {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        try
        {
            using var process = Process.Start(info) ?? throw new IOException("无法启动 systemctl");
            var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            var error = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            var text = (output + error).Trim();
            return new ServiceOutcome(process.ExitCode == 0, text.Length > 0 ? text : "ok");
        }
        catch (Exception failure) when (failure is IOException or System.ComponentModel.Win32Exception)
        {
            return new ServiceOutcome(false, $"systemctl --user {arguments} 失败: {failure.Message}");
        }
    }

    private static string Quote(string value)
        => value.Any(char.IsWhiteSpace) ? $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"" : value;
}
