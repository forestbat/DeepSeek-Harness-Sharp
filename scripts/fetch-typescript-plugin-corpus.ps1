param(
    [Parameter(Mandatory = $true)][string]$Manifest,
    [Parameter(Mandatory = $true)][string]$Destination
)

$ErrorActionPreference = 'Stop'
$manifestPath = [System.IO.Path]::GetFullPath($Manifest)
$destinationRoot = [System.IO.Path]::GetFullPath($Destination)
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "corpus manifest not found: $manifestPath" }
New-Item -ItemType Directory -Force -Path $destinationRoot | Out-Null
$packages = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
foreach ($entry in ($packages.GetEnumerator() | Sort-Object Key)) {
    $directory = Join-Path $destinationRoot $entry.Key
    $packageJson = Join-Path (Join-Path $directory 'package') 'package.json'
    if (Test-Path -LiteralPath $packageJson) { continue }
    if (Test-Path -LiteralPath $directory) { Remove-Item -Recurse -Force -LiteralPath $directory }
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
    $spec = "$($entry.Value.name)@$($entry.Value.version)"
    & npm pack $spec --pack-destination $directory | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "npm pack failed for $spec" }
    $tarball = Get-ChildItem -LiteralPath $directory -Filter '*.tgz' | Select-Object -First 1
    if ($null -eq $tarball) { throw "npm pack produced no tarball for $spec" }
    & tar -xzf $tarball.FullName -C $directory
    if ($LASTEXITCODE -ne 0) { throw "tar extraction failed for $spec" }
    Remove-Item -Force -LiteralPath $tarball.FullName
    if (-not (Test-Path -LiteralPath $packageJson)) { throw "fetched package has no package.json: $spec" }
}
Write-Output "corpus sources ready: $((Get-ChildItem -LiteralPath $destinationRoot -Directory).Count)"
