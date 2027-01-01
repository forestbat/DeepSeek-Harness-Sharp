param(
    [Parameter(Mandatory = $true)][string]$SourceRoot,
    [Parameter(Mandatory = $true)][string]$Compiler,
    [Parameter(Mandatory = $true)][string]$OutputRoot,
    [string]$Cli = (Join-Path $PSScriptRoot '..\DeepSeek-Harness-Sharp\bin\Debug\net11.0\dsharp.exe'),
    [string]$CacheDirectory,
    [int]$ThrottleLimit = [Environment]::ProcessorCount,
    [string]$Baseline,
    [switch]$UpdateBaseline,
    [int]$MinimumPackages = 0
)

$ErrorActionPreference = 'Stop'
$source = [System.IO.Path]::GetFullPath($SourceRoot)
$output = [System.IO.Path]::GetFullPath($OutputRoot)
$cliPath = [System.IO.Path]::GetFullPath($Cli)
$compilerPath = [System.IO.Path]::GetFullPath($Compiler)
if (-not (Test-Path $cliPath)) { throw "dsharp CLI not found: $cliPath" }
if (-not (Test-Path $compilerPath)) { throw "SharpTS compiler not found: $compilerPath" }
New-Item -ItemType Directory -Force -Path $output | Out-Null
$cache = if ($CacheDirectory) { [System.IO.Path]::GetFullPath($CacheDirectory) } else { Join-Path $output '.cache' }
New-Item -ItemType Directory -Force -Path $cache | Out-Null

$packages = foreach ($directory in (Get-ChildItem -Path $source -Directory | Sort-Object Name)) {
    $candidate = Join-Path $directory.FullName 'package'
    if (Test-Path (Join-Path $candidate 'package.json')) {
        [pscustomobject]@{ Name = $directory.Name; Path = $candidate }
    } elseif (Test-Path (Join-Path $directory.FullName 'package.json')) {
        [pscustomobject]@{ Name = $directory.Name; Path = $directory.FullName }
    }
}

function Get-FailureCategory([string]$Log, [int]$ExitCode) {
    $text = if (Test-Path -LiteralPath $Log) { Get-Content -LiteralPath $Log -Raw -ErrorAction SilentlyContinue } else { '' }
    if ($ExitCode -eq 0) { return 'passed' }
    if ($text -match 'uses node:sqlite|native Node addon') { return 'unsupported-native-or-sqlite' }
    if ($text -match 'Parse Error') { return 'parse-error' }
    if ($text -match 'Type Error') { return 'type-error' }
    if ($text -match 'Could not resolve|Cannot find module|ERR_MODULE_NOT_FOUND|No such file') { return 'missing-dependency' }
    if ($text -match 'esbuild failed|esbuild.*error') { return 'bundle-error' }
    if ($text -match 'SharpTS compile failed') { return 'compile-error' }
    if ($text -match 'timed out|timeout') { return 'timeout' }
    return 'other'
}

$rawResults = $packages | ForEach-Object -Parallel {
    $target = Join-Path $using:output $_.Name
    if (Test-Path -LiteralPath $target) { Remove-Item -Recurse -Force -LiteralPath $target }
    $log = Join-Path $using:output ($_.Name + '.log')
    & $using:cliPath plugin build $_.Path --sharpts $using:compilerPath --out $target --cache $using:cache *> $log
    $code = $LASTEXITCODE
    [pscustomobject]@{
        Package = $_.Name
        Passed = ($code -eq 0)
        ExitCode = $code
        Log = $log
    }
} -ThrottleLimit $ThrottleLimit

$results = $rawResults | Sort-Object Package | ForEach-Object {
    [pscustomobject]@{
        Package = $_.Package
        Passed = $_.Passed
        ExitCode = $_.ExitCode
        Log = $_.Log
        Category = if ($_.Passed) { 'passed' } else { Get-FailureCategory $_.Log $_.ExitCode }
    }
}

$results | Format-Table -AutoSize | Out-String | Write-Output
$passed = @($results | Where-Object { $_.Passed }).Count
$failed = @($results | Where-Object { -not $_.Passed }).Count
$categories = ($results | Group-Object Category | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join ' '
Write-Output "corpus: total=$($results.Count) passed=$passed failed=$failed categories=[$categories]"
if ($UpdateBaseline) {
    if (-not $Baseline) { throw '-UpdateBaseline requires -Baseline <path>' }
    $map = [ordered]@{}
    foreach ($result in $results) { $map[$result.Package] = $result.Category }
    $map | ConvertTo-Json | Set-Content -LiteralPath $Baseline -Encoding utf8
    Write-Output "baseline written: $Baseline"
}
if ($MinimumPackages -gt 0 -and $results.Count -lt $MinimumPackages) {
    throw "corpus has $($results.Count) packages, below the required minimum $MinimumPackages"
}
if ($Baseline -and -not $UpdateBaseline) {
    if (-not (Test-Path -LiteralPath $Baseline)) { throw "corpus baseline not found: $Baseline" }
    $expected = Get-Content -LiteralPath $Baseline -Raw | ConvertFrom-Json -AsHashtable
    $regressions = @()
    foreach ($result in $results) {
        if (-not $expected.ContainsKey($result.Package)) { continue }
        $wanted = [string]$expected[$result.Package]
        if ($wanted -eq 'passed' -and $result.Category -ne 'passed') {
            $regressions += "$($result.Package): expected passed, got $($result.Category)"
        }
        elseif ($wanted -ne 'passed' -and $result.Category -eq 'passed') {
            Write-Output "corpus improvement: $($result.Package) now passes (baseline $wanted)"
        }
        elseif ($wanted -ne $result.Category) {
            $regressions += "$($result.Package): expected $wanted, got $($result.Category)"
        }
    }
    if ($regressions.Count -gt 0) {
        $regressions | ForEach-Object { Write-Output $_ }
        exit 1
    }
    exit 0
}
if ($failed -gt 0) { exit 1 }
