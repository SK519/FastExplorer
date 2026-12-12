# Build script for FastExplorer Root Launcher (Rust Native)
param(
    [string]$Arch = "x64", # "x64" or "arm64"
    [string]$Version = "2.3.2",
    [switch]$DebugBuild,
    [switch]$AllowLockedSkip
)

$ErrorActionPreference = "Stop"

if (-not (Get-Command "cargo" -ErrorAction SilentlyContinue)) {
    $cargoBin = Join-Path $env:USERPROFILE ".cargo\bin"
    if (Test-Path (Join-Path $cargoBin "cargo.exe")) {
        $env:PATH = "$cargoBin;$env:PATH"
    }
}

$ProjectDir = Split-Path -Parent $PSScriptRoot
$CrateDir = "$ProjectDir\Native\fast_launcher"
$Target = if ($Arch -ieq "arm64") { "aarch64-pc-windows-msvc" } else { "x86_64-pc-windows-msvc" }
$Profile = if ($DebugBuild) { "debug" } else { "release" }
$OutputDir = "$CrateDir\bin\win-$Arch"

if (-not (Test-Path $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

Write-Host "Building FastExplorer.exe launcher (Rust) for $Target ($Profile, v$Version)..." -ForegroundColor Cyan

$prevVer = $env:FASTEXPLORER_VERSION
$env:FASTEXPLORER_VERSION = $Version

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
    $env:FASTEXPLORER_VERSION = $prevVer
}

$BuiltExe = "$CrateDir\target\$Target\$Profile\FastExplorer.exe"
if (-not (Test-Path $BuiltExe)) {
    Write-Error "Expected executable not found at $BuiltExe"
    exit 1
}

$DestExe = "$OutputDir\FastExplorer.exe"
try {
    Copy-Item $BuiltExe $DestExe -Force
    (Get-Item $DestExe).LastWriteTime = Get-Date
    $size = (Get-Item $DestExe).Length
    Write-Host "Build SUCCESS: $DestExe (Size: $([math]::Round($size / 1KB, 1)) KB / $size bytes)" -ForegroundColor Green
}
catch {
    if ($AllowLockedSkip) {
        Write-Warning "FastExplorer.exe is currently running/locked; skipping copy to $DestExe (new build is at $BuiltExe)."
    }
    else {
        throw
    }
}
