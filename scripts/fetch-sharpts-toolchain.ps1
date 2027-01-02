#requires -Version 7
param(
    [string]$Commit,
    [string]$Version,
    [string]$SourceRoot,
    [string]$FeedDirectory,
    [string]$StateDirectory,
    [string]$DotNet
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$feed = if ($FeedDirectory) { [System.IO.Path]::GetFullPath($FeedDirectory) } else { Join-Path $root 'artifacts/sharpts-feed' }
$state = if ($StateDirectory) { [System.IO.Path]::GetFullPath($StateDirectory) } else { Join-Path $root 'artifacts/sharpts-toolchain' }
$repository = 'https://github.com/nickna/SharpTS.git'

if (-not $Commit) {
    $reference = $null
    for ($attempt = 0; $attempt -lt 3 -and -not $reference; $attempt++) {
        if ($attempt -gt 0) { Start-Sleep -Seconds 2 }
        $candidate = & git ls-remote $repository refs/heads/main 2>$null
        if ($LASTEXITCODE -eq 0 -and $candidate) { $reference = $candidate }
    }
    if ($reference) {
        $Commit = (($reference | Select-Object -First 1) -split '\s+')[0]
    }
    else {
        $response = Invoke-RestMethod -Uri 'https://api.github.com/repos/nickna/SharpTS/commits/main' `
            -Headers @{ 'User-Agent' = 'dsh-typescript-toolchain' } -TimeoutSec 60
        $Commit = $response.sha
    }
}
if ($Commit -notmatch '^[0-9a-f]{40}$') { throw "Invalid SharpTS commit: $Commit" }

$version = if ($Version) { $Version } else { $null }
if (-not $version) {
    $tags = $null
    for ($attempt = 0; $attempt -lt 3 -and -not $tags; $attempt++) {
        if ($attempt -gt 0) { Start-Sleep -Seconds 2 }
        $candidate = & git ls-remote --tags --refs $repository 'v*' 2>$null
        if ($LASTEXITCODE -eq 0) { $tags = $candidate }
    }
    if (-not $tags) {
        $rows = Invoke-RestMethod -Uri 'https://api.github.com/repos/nickna/SharpTS/tags?per_page=100' `
            -Headers @{ 'User-Agent' = 'dsh-typescript-toolchain' } -TimeoutSec 60
        $tags = @($rows | ForEach-Object { "refs/tags/$($_.name)" })
    }
    if (-not $tags) { throw 'Unable to list SharpTS release tags.' }
    $latest = [version]'0.0.0'
    foreach ($line in $tags) {
        if ($line -match 'refs/tags/v(\d+\.\d+\.\d+)$') {
            $candidate = [version]$Matches[1]
            if ($candidate -gt $latest) { $latest = $candidate }
        }
    }
    $version = "$($latest.Major).$($latest.Minor).$($latest.Build + 1)-sharpts.$($Commit.Substring(0, 12))"
}
if ($version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+([-.+][0-9A-Za-z][0-9A-Za-z.-]*)?$') {
    throw "Invalid SharpTS package version: $version"
}

$source = if ($SourceRoot) { [System.IO.Path]::GetFullPath($SourceRoot) } else { Join-Path $state "source/$Commit" }
if (-not (Test-Path -LiteralPath (Join-Path $source 'src/SharpTS/SharpTS.csproj'))) {
    if ($SourceRoot) { throw "SharpTS source root is incomplete: $source" }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $source) | Out-Null
    $stage = Join-Path (Split-Path -Parent $source) ".stage-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    try {
        $archive = Join-Path $stage "SharpTS-$Commit.tar.gz"
        Invoke-WebRequest -Uri "https://codeload.github.com/nickna/SharpTS/tar.gz/$Commit" -OutFile $archive
        $tar = if ($IsWindows) { Join-Path ([Environment]::GetFolderPath('System')) 'tar.exe' } else { 'tar' }
        & $tar -xzf $archive -C $stage
        if ($LASTEXITCODE -ne 0) { throw "SharpTS source extraction failed for $Commit." }
        Move-Item -LiteralPath (Join-Path $stage "SharpTS-$Commit") -Destination $source
    }
    finally {
        if (Test-Path -LiteralPath $stage) { Remove-Item -Recurse -Force -LiteralPath $stage }
    }
}
if (Test-Path -LiteralPath (Join-Path $source '.git')) {
    $head = (& git -C $source rev-parse HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $head) {
        $head = $head.Trim()
        if ($head -ne $Commit) {
            throw "SharpTS source root is at $head, not requested commit $Commit."
        }
    }
}

$dotnetPath = $null
foreach ($candidate in @($DotNet, 'dotnet', (Join-Path $root 'artifacts/dotnet10/dotnet.exe'))) {
    if (-not $candidate) { continue }
    try {
        Push-Location $source
        try { $sdk = & $candidate --version 2>$null }
        finally { Pop-Location }
        if ($LASTEXITCODE -eq 0 -and $sdk) {
            $dotnetPath = $candidate
            break
        }
    }
    catch { }
}
if (-not $dotnetPath) {
    throw 'SharpTS requires its global.json .NET SDK (10.0.405); install it or pass -DotNet <path to dotnet>.'
}
Push-Location $source
try { $sdk = (& $dotnetPath --version).Trim() }
finally { Pop-Location }

New-Item -ItemType Directory -Force -Path $feed | Out-Null
$package = Join-Path $feed "SharpTS.$version.nupkg"
if (-not (Test-Path -LiteralPath $package)) {
    Push-Location $source
    try {
        & $dotnetPath pack src/SharpTS/SharpTS.csproj -c Release -o $feed `
            -p:MinVerVersionOverride=$version -p:RepositoryCommit=$Commit -v:minimal
        if ($LASTEXITCODE -ne 0) { throw "SharpTS package build failed for $Commit." }
    }
    finally { Pop-Location }
}

$compilerRoot = Join-Path $state "compiler/$version"
$compiler = Join-Path $compilerRoot 'SharpTS.dll'
if (-not (Test-Path -LiteralPath $compiler)) {
    $extracted = Join-Path $state ".extract-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $extracted | Out-Null
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($package, $extracted, $true)
        $tools = Join-Path $extracted 'tools/net10.0/any'
        if (-not (Test-Path -LiteralPath (Join-Path $tools 'SharpTS.dll'))) {
            throw "SharpTS package does not contain tools/net10.0/any/SharpTS.dll: $package"
        }
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $compilerRoot) | Out-Null
        Copy-Item -Recurse -Force -LiteralPath $tools -Destination $compilerRoot
    }
    finally {
        if (Test-Path -LiteralPath $extracted) { Remove-Item -Recurse -Force -LiteralPath $extracted }
    }
}

$compilerHash = (Get-FileHash -LiteralPath $compiler -Algorithm SHA256).Hash
$hosting = Join-Path $compilerRoot 'SharpTS.Hosting.Abstractions.dll'
$hostingHash = (Get-FileHash -LiteralPath $hosting -Algorithm SHA256).Hash
$toolchain = [ordered]@{
    commit = $Commit
    version = $version
    sdk = $sdk
    compiler = $compiler
    compilerSha256 = $compilerHash
    hostingAbstractionsSha256 = $hostingHash
}
New-Item -ItemType Directory -Force -Path $state | Out-Null
$toolchain | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $state 'toolchain.json') -Encoding utf8
$compiler | Set-Content -LiteralPath (Join-Path $state 'compiler-path.txt') -Encoding utf8

$propsPath = Join-Path $root 'artifacts/sharpts-toolchain.props'
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $propsPath) | Out-Null
@"
<Project>
  <PropertyGroup>
    <SharpTSVersion>$version</SharpTSVersion>
    <SharpTSCommit>$Commit</SharpTSCommit>
    <SharpTSBuildSdk>$sdk</SharpTSBuildSdk>
    <SharpTSCompilerSha256>$compilerHash</SharpTSCompilerSha256>
    <SharpTSHostingAbstractionsSha256>$hostingHash</SharpTSHostingAbstractionsSha256>
  </PropertyGroup>
</Project>
"@ | Set-Content -LiteralPath $propsPath -Encoding utf8

Write-Output "sharpts toolchain: commit=$Commit version=$version sdk=$sdk"
Write-Output "sharpts package: $package"
Write-Output "sharpts compiler: $compiler"
