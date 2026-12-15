<#
.SYNOPSIS
  用 UPX 压缩发布产物里的可执行文件与原生库。

.DESCRIPTION
  只压"操作系统加载器会先执行解包桩"的文件: PE 可执行文件、原生 DLL、ELF 可执行文件与共享库、Mach-O。
  托管程序集(*.dll 里的 IL)不压 —— CLR 直接按 PE 映射文件内容, 没有桩可跑, 压了只会加载失败。

  每个文件单独压、压完立即 `upx -t` 反解校验; 校验不过就还原备份并报错, 不留半压坏的产物。

.PARAMETER Directory
  发布目录(自包含产物根目录)。

.PARAMETER Upx
  upx 可执行文件路径或命令名, 默认走 PATH。

.PARAMETER SkipMissing
  找不到 upx 时只告警而不失败(本机没有 upx 时仍可跑通打包)。

.PARAMETER Force
  允许 upx 用 --force 压它默认拒绝的映像(例如开了 Control Flow Guard 的原生库)。
  这些文件压完仍能用, 但 CFG 缓解措施会随打包一起失效, 所以默认不开。
#>
#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Directory,
    [string] $Upx = 'upx',
    [switch] $SkipMissing,
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not (Test-Path -LiteralPath $Directory -PathType Container)) {
    throw "目录不存在: $Directory"
}
$upxPath = (Get-Command $Upx -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1)?.Source
if (-not $upxPath) {
    if ($SkipMissing) {
        Write-Warning "找不到 upx($Upx), 跳过压缩"
        return
    }
    throw "找不到 upx($Upx); 请先安装 upx 或显式传入 -Upx <路径>"
}

function Read-PeKind {
    <# 返回 'managed' / 'native', 不是 PE 时返回 $null。 #>
    param([byte[]] $Head, [string] $Path)
    if ($Head.Length -lt 64 -or $Head[0] -ne 0x4D -or $Head[1] -ne 0x5A) { return $null }   # "MZ"
    $peOffset = [BitConverter]::ToInt32($Head, 0x3C)
    if ($peOffset -lt 0 -or $peOffset + 24 -ge $Head.Length) { return 'native' }
    if ($Head[$peOffset] -ne 0x50 -or $Head[$peOffset + 1] -ne 0x45) { return 'native' }      # "PE"
    $sectionCount = [BitConverter]::ToUInt16($Head, $peOffset + 6)
    $optionalSize = [BitConverter]::ToUInt16($Head, $peOffset + 20)
    $optional = $peOffset + 24
    # 可选头里数据目录的起始: PE32 是 +96, PE32+ 是 +112; 第 15 项(索引 14)是 COM 描述符(CLI 头)。
    $magic = [BitConverter]::ToUInt16($Head, $optional)
    $directories = $optional + ($(if ($magic -eq 0x20B) { 112 } else { 96 }))
    $cliEntry = $directories + 14 * 8
    if ($cliEntry + 8 -le $optional + $optionalSize -and $cliEntry + 8 -le $Head.Length) {
        $rva = [BitConverter]::ToUInt32($Head, $cliEntry)
        if ($rva -ne 0) { return 'managed' }
    }
    return 'native'
}

function Test-PackCandidate {
    <# 读文件头判断它是不是"能压的那类映像"。 #>
    param([string] $Path)
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $head = New-Object byte[] ([Math]::Min(1024, $stream.Length))
        $read = $stream.Read($head, 0, $head.Length)
        if ($read -lt 4) { return $false }
        if ($head.Length -gt 0x40) {
            $kind = Read-PeKind -Head $head -Path $Path
            if ($kind -eq 'native') { return $true }
            if ($kind -eq 'managed') { return $false }
        }
        # ELF: 可执行文件与共享库都能压; Mach-O 交给 upx 自己判断。
        if ($head[0] -eq 0x7F -and $head[1] -eq 0x45 -and $head[2] -eq 0x4C -and $head[3] -eq 0x46) { return $true }
        $machO = [BitConverter]::ToUInt32($head, 0)
        return $machO -in @(0xFEEDFACE, 0xFEEDFACF, 0xCEFAEDFE, 0xCFFAEDFE, 0xCAFEBABE, 0xBEBAFECA)
    }
    finally {
        $stream.Dispose()
    }
}

function Invoke-Upx {
    param([string[]] $Arguments)
    & $upxPath @Arguments 2>&1 | ForEach-Object { Write-Verbose $_ }
    return $LASTEXITCODE
}

$files = Get-ChildItem -LiteralPath $Directory -File -Recurse |
    Where-Object { $_.Extension -notin @('.pdb', '.dbg') }
$candidates = @($files | Where-Object { Test-PackCandidate -Path $_.FullName })
if ($candidates.Count -eq 0) {
    Write-Host "没有可压缩的映像: $Directory"
    return
}

$before = ($candidates | Measure-Object -Property Length -Sum).Sum
$packed = 0
$failed = @()
$arguments = @('--best', '--lzma', '--quiet')
if ($Force) { $arguments += '--force' }
foreach ($file in $candidates) {
    # 自己留一份原件再压: 校验不过时按它还原, 不留半压坏的文件(upx 自带的 --backup 会把末字符换成 ~, 名字不可预测)。
    $original = "$($file.FullName).upx-orig"
    Copy-Item -LiteralPath $file.FullName -Destination $original -Force
    if ((Invoke-Upx ($arguments + $file.FullName)) -ne 0) {
        Remove-Item -LiteralPath $original -Force -ErrorAction SilentlyContinue
        $failed += $file.FullName
        continue
    }
    if ((Invoke-Upx @('--test', '--quiet', $file.FullName)) -ne 0) {
        Move-Item -LiteralPath $original -Destination $file.FullName -Force
        throw "upx 反解校验失败, 已还原原件: $($file.FullName)"
    }
    Remove-Item -LiteralPath $original -Force -ErrorAction SilentlyContinue
    $packed += 1
}

# 重新取一遍大小: FileInfo 把 Length 缓存在实例上, 直接对同一批对象求和会得到压缩前的数字。
$after = ($candidates | ForEach-Object { [System.IO.FileInfo]::new($_.FullName).Length } | Measure-Object -Sum).Sum

Write-Host ("upx: 压缩 {0}/{1} 个映像, {2:N1} MB -> {3:N1} MB" -f $packed, $candidates.Count, ($before / 1MB), ($after / 1MB))
if ($failed.Count -gt 0) {
    # 单个文件 upx 不认(例如某些 Mach-O 变体)不算失败: 它保持原样, 产物仍然可用。
    Write-Warning "upx 跳过了 $($failed.Count) 个文件:`n$($failed -join "`n")"
}
