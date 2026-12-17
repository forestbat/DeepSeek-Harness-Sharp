using System.Text;
using Dsh.RemoteHost;

namespace Dsh.Fleet;

/**
 * 远端是 Windows 时的一举一动: 与 RemoteShell 的 POSIX 片段一一对应, 只是换成 PowerShell。
 * 每条命令都包成 `powershell -EncodedCommand <base64>`: base64 里没有引号与 $, 无论 ssh 的默认 shell 是 cmd 还是 PowerShell 都原样交给 powershell.exe。
 */
public static class WindowsDsharp
{
    /** 把 PowerShell 脚本包成一条不看引号的远端命令。 */
    public static string Command(string script)
        => $"powershell -NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}";

    /** 解析 harness home 到 $h: $env:DSH_HOME 或 %USERPROFILE%\.dsh, 再跟一个非空的 .storage-root 标记。 */
    private const string ResolveHome =
        "$h = if ($env:DSH_HOME) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE '.dsh' }; "
        + "$m = Join-Path $h '.storage-root'; if ((Test-Path -LiteralPath $m) -and (Get-Item -LiteralPath $m).Length -gt 0) { $r = (Get-Content -Raw -LiteralPath $m).Trim(); if ($r) { $h = $r } }; ";

    /** 启动宿主: Start-Process -NoNewWindow 让 dsharp 直接继承 ssh 的 stdio, 走 PowerShell 管道会破坏协议流。 */
    public static string Launch(MachineSpec machine)
        => Command(Home(machine)
            + Find(machine)
            + $"if (-not $c) {{ [Console]::Error.WriteLine('{SshHostLauncher.MissingMarker}'); exit 127 }}; "
            + "$p = Start-Process -FilePath $c -ArgumentList 'host','--serve','--stdio' -NoNewWindow -PassThru -Wait; exit $p.ExitCode");

    /** 一次 ssh 拿齐 harness home 与这台机器会跑的那份 dsharp 及标记, 输出与 POSIX 端同形的 key=value 行。 */
    public static string Inspect(MachineSpec machine)
        => Command(ResolveHome
            + "Write-Output \"home=$h\"; "
            + Find(machine)
            + "if ($c) { $d = Split-Path -Parent $c; Write-Output \"path=$c\"; "
            + $"$v = Join-Path $d '{RemoteDsharpInstaller.VersionFileName}'; if (Test-Path -LiteralPath $v) {{ Write-Output \"version=$((Get-Content -Raw -LiteralPath $v).Trim())\" }}; "
            + $"$p = Join-Path $d '{RemoteDsharpInstaller.ProtocolFileName}'; if (Test-Path -LiteralPath $p) {{ Write-Output \"protocol=$((Get-Content -Raw -LiteralPath $p).Trim())\" }} }}");

    /** 远端直接下载并解压到 %USERPROFILE%\.dsharp\<rid>(或指定目录), 打印安装目录; 没下载器就失败, 由 auto 回退到本地下发。 */
    public static string DownloadScript(DeploySettings settings, string rid, string stopCommand, string? directory = null)
    {
        var proxy = string.IsNullOrWhiteSpace(settings.ServerProxy) ? "" : $"-x {Quote(settings.ServerProxy.Trim())} ";
        return Command("$ErrorActionPreference = 'Stop'; "
            + Directory(rid, directory) + "New-Item -ItemType Directory -Force -Path $dir | Out-Null; Set-Location -LiteralPath $dir; "
            + $"$url = {Quote(RemoteDsharpInstaller.AssetUrl(settings, rid))}; "
            + $"if (Get-Command curl.exe -ErrorAction SilentlyContinue) {{ curl.exe -fL --connect-timeout 15 --max-time 900 --retry 2 {proxy}-o dsharp.tar.gz $url; if ($LASTEXITCODE -ne 0) {{ throw \"curl.exe 退出码 $LASTEXITCODE\" }} }} "
            + "else { Invoke-WebRequest -Uri $url -OutFile dsharp.tar.gz -UseBasicParsing }; "
            + stopCommand
            + "tar.exe -xf dsharp.tar.gz; Remove-Item -LiteralPath dsharp.tar.gz -Force; Write-Output $dir");
    }

    /** 解压 scp 上传到 %USERPROFILE% 下的归档到安装目录, 打印安装目录。 */
    public static string UploadScript(string archiveName, string rid, string stopCommand, string? directory = null)
        => Command("$ErrorActionPreference = 'Stop'; "
            + Directory(rid, directory) + "New-Item -ItemType Directory -Force -Path $dir | Out-Null; "
            + stopCommand
            + $"$archive = Join-Path $env:USERPROFILE {Quote(archiveName)}; "
            + "tar.exe -xf $archive -C $dir; Remove-Item -LiteralPath $archive -Force; Write-Output $dir");

    /** 停掉由 installedPath 跑着的宿主: 只认该路径且命令行是 `host --serve --stdio` 的 dsharp.exe, 并等它退出。 */
    public static string StopHost(string? installedPath)
    {
        if (string.IsNullOrEmpty(installedPath))
            return "";
        var query = "Get-CimInstance Win32_Process -Filter \"Name='dsharp.exe'\" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains("
            + Quote(installedPath) + ") -and $_.CommandLine -like '*host --serve --stdio*' }";
        return $"{query} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}; "
            + $"for ($i = 0; $i -lt {RemoteDsharpInstaller.StopWaitAttempts}; $i++) {{ if (-not ({query})) {{ break }}; Start-Sleep -Milliseconds 200 }}; ";
    }

    /** 写部署后的两个标记: 发布版本(诊断用)与协议(兼容判断用)。 */
    public static string WriteIdentity(string rid, string identity)
        => Command("$dir = Join-Path $env:USERPROFILE '.dsharp\\" + rid + "'; "
            + $"Set-Content -LiteralPath (Join-Path $dir '{RemoteDsharpInstaller.VersionFileName}') -Value {Quote(identity)} -NoNewline; "
            + $"Set-Content -LiteralPath (Join-Path $dir '{RemoteDsharpInstaller.ProtocolFileName}') -Value '{HostProtocol.Version}' -NoNewline");

    /** 这台机器上会跑的 dsharp.exe, 结果在 $c(没有就是空): 部署目录 → PATH → ~/.local/bin → 配置的远端目录。 */
    private static string Find(MachineSpec machine)
    {
        var remoteDirectory = string.IsNullOrEmpty(machine.RemotePath) ? "" : $", {Quote($"{machine.RemotePath.TrimEnd('\\')}\\dsharp.exe")}";
        return "$rid = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }; "
            + "$c = @(\"$env:USERPROFILE\\.dsharp\\$rid\\dsharp.exe\", (Get-Command dsharp -ErrorAction SilentlyContinue).Source, \"$env:USERPROFILE\\.local\\bin\\dsharp.exe\""
            + remoteDirectory
            + ") | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1; ";
    }

    private static string Home(MachineSpec machine)
        => string.IsNullOrWhiteSpace(machine.HarnessHome) ? "" : $"$env:DSH_HOME = {Quote(machine.HarnessHome)}; ";

    /** 安装目录定到 $dir: 指定目录原样用, 否则 %USERPROFILE%\.dsharp\<rid>。 */
    private static string Directory(string rid, string? directory)
        => directory is { Length: > 0 }
            ? $"$dir = {directory}; "
            : $"$dir = Join-Path $env:USERPROFILE '.dsharp\\{rid}'; ";

    /** PowerShell 单引号字面量(引号内再写一个引号转义)。 */
    private static string Quote(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
}
