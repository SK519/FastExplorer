# Build script for fast_archive.dll (Rust Native Archive Engine)
param(
    [string]$Arch = "x64", # "x64" or "arm64"
    [switch]$DebugBuild
)

$ErrorActionPreference = "Stop"

if (-not (Get-Command "cargo" -ErrorAction SilentlyContinue)) {
    $cargoBin = Join-Path $env:USERPROFILE ".cargo\bin"
    if (Test-Path (Join-Path $cargoBin "cargo.exe")) {
        $env:PATH = "$cargoBin;$env:PATH"
    }
}

$ProjectDir = Split-Path -Parent $PSScriptRoot
$CrateDir = "$ProjectDir\Native\fast_archive"
$Target = if ($Arch -ieq "arm64") { "aarch64-pc-windows-msvc" } else { "x86_64-pc-windows-msvc" }
$Profile = if ($DebugBuild) { "debug" } else { "release" }
$OutputDir = "$CrateDir\bin\win-$Arch"

if (-not (Test-Path $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

Write-Host "Building fast_archive.dll (Rust) for $Target ($Profile)..." -ForegroundColor Cyan

Push-Location $CrateDir
try {
    $cargoArgs = @("build", "--target", $Target)
    if (-not $DebugBuild) {
        $cargoArgs += "--release"
    }
    & cargo @cargoArgs
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build failed with exit code $LASTEXITCODE"
    }
}
finally {
    Pop-Location
}

$BuiltDll = "$CrateDir\target\$Target\$Profile\fast_archive.dll"
if (-not (Test-Path $BuiltDll)) {
    Write-Error "Expected DLL not found at $BuiltDll"
    exit 1
}

$DestDll = "$OutputDir\fast_archive.dll"
Copy-Item $BuiltDll $DestDll -Force
(Get-Item $DestDll).LastWriteTime = Get-Date
$size = (Get-Item $DestDll).Length
Write-Host "Build SUCCESS: $DestDll (Size: $([math]::Round($size / 1MB, 2)) MB / $size bytes)" -ForegroundColor Green
