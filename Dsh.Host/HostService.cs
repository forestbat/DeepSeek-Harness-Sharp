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
        if (!OperatingSystem.IsLinux())
            return new ServiceOutcome(false, "dsharp host service 只支持带 systemd 的 Linux（当前平台请用系统自带的守护方式）");
        return action switch
        {
            "install" => await InstallAsync(home).ConfigureAwait(false),
            "uninstall" => await UninstallAsync().ConfigureAwait(false),
            "status" => await StatusAsync().ConfigureAwait(false),
            _ => new ServiceOutcome(false, "用法: dsharp host service [install | status | uninstall]"),
        };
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
