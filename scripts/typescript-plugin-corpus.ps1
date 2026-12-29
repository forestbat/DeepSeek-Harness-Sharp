param(
    [Parameter(Mandatory = $true)][string]$SourceRoot,
    [Parameter(Mandatory = $true)][string]$Compiler,
    [Parameter(Mandatory = $true)][string]$OutputRoot,
    [string]$Cli = (Join-Path $PSScriptRoot '..\DeepSeek-Harness-Sharp\bin\Debug\net11.0\dsharp.exe')
)

$ErrorActionPreference = 'Stop'
$source = [System.IO.Path]::GetFullPath($SourceRoot)
$output = [System.IO.Path]::GetFullPath($OutputRoot)
$cliPath = [System.IO.Path]::GetFullPath($Cli)
$compilerPath = [System.IO.Path]::GetFullPath($Compiler)
if (-not (Test-Path $cliPath)) { throw "dsharp CLI not found: $cliPath" }
if (-not (Test-Path $compilerPath)) { throw "SharpTS compiler not found: $compilerPath" }
New-Item -ItemType Directory -Force -Path $output | Out-Null

$packages = foreach ($directory in (Get-ChildItem -Path $source -Directory | Sort-Object Name)) {
    $candidate = Join-Path $directory.FullName 'package'
    if (Test-Path (Join-Path $candidate 'package.json')) {
        [pscustomobject]@{ Name = $directory.Name; Path = $candidate }
    } elseif (Test-Path (Join-Path $directory.FullName 'package.json')) {
        [pscustomobject]@{ Name = $directory.Name; Path = $directory.FullName }
    }
}

$results = foreach ($package in $packages) {
    $target = Join-Path $output $package.Name
    if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    $log = Join-Path $output ($package.Name + '.log')
    & $cliPath plugin build $package.Path --sharpts $compilerPath --out $target *> $log
    $code = $LASTEXITCODE
    [pscustomobject]@{
        Package = $package.Name
        Passed  = ($code -eq 0)
        ExitCode = $code
        Log      = $log
    }
}

$results | Format-Table -AutoSize | Out-String | Write-Output
$passed = @($results | Where-Object { $_.Passed }).Count
$failed = @($results | Where-Object { -not $_.Passed }).Count
Write-Output "corpus: total=$($results.Count) passed=$passed failed=$failed"
if ($failed -gt 0) { exit 1 }
