# FastExplorer Installer Build Script
param(
    [string]$Arch = "x64",          # "x64" or "arm64"
    [string]$Version = "1.0.0",
    [switch]$Release,               # GitHub Releases に自動アップロード
    [string]$Notes = "",            # リリースノート (説明文)
    [string]$Title = "",            # リリースタイトル (省略時は "FastExplorer vX.X.X")
    [switch]$Draft,                 # 下書き (Draft)として作成
    [switch]$Prerelease,            # プレリリースとして作成
    [switch]$SkipInstaller          # publish レイアウト作成のみ行い Inno Setup コンパイルをスキップ
)

$ErrorActionPreference = "Stop"

# 'v' または 'V' が先頭についている場合はトリム (例: "v1.0.1" -> "1.0.1")
$CleanVersion = $Version.TrimStart('v', 'V')
if ([string]::IsNullOrWhiteSpace($CleanVersion)) {
    $CleanVersion = "1.0.0"
}

$ProjectDir = Split-Path -Parent $PSScriptRoot
Set-Location $ProjectDir

# Clean dist folder (delete previous installer artifacts)
$distDir = "$ProjectDir\dist"
if (Test-Path $distDir) {
    Write-Host "0. Cleaning previous installer artifacts in dist/..." -ForegroundColor DarkGray
    Get-ChildItem -Path $distDir -Filter "*.exe" -File | Remove-Item -Force -ErrorAction SilentlyContinue
} else {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}

$publishDir = "$ProjectDir\bin\Release\net10.0-windows10.0.19041.0\win-$Arch\publish"
if (Test-Path $publishDir) {
    Write-Host "0.5. Cleaning previous publish output..." -ForegroundColor DarkGray
    Remove-Item -Path $publishDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "1. Publishing Release build for win-$Arch (Version: $CleanVersion)..." -ForegroundColor Cyan

# Publish specified architecture with version metadata (Rust is built explicitly in steps 1.4-1.6)
dotnet publish -c Release -r "win-$Arch" /p:Platform=$Arch /p:BuildRustNative=false --self-contained true /p:PublishReadyToRun=true /p:Version=$CleanVersion /p:AssemblyVersion=$CleanVersion /p:FileVersion=$CleanVersion /p:InformationalVersion=$CleanVersion
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Clean up unnecessary language folders and unused files from publish directory
$allowedDirs = @("Assets", "ja-JP", "ja", "en-us", "en-US", "en")
if (Test-Path $publishDir) {
    Get-ChildItem -Directory -Path $publishDir | ForEach-Object {
        if ($allowedDirs -notcontains $_.Name) {
            Remove-Item -Path $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    # 不要な PDB / winmd / AI / 診断ファイルの一掃
    Get-ChildItem -Path $publishDir -File -Include "*.pdb", "*.winmd", "onnxruntime.dll", "DirectML.dll", "NPUDetect.dll", "WinUIEdit.dll", "PerceptiveStreaming.dll", "workloads.*.json", "Microsoft.Windows.Widgets.dll", "Microsoft.UI.Xaml.Phone.dll", "Microsoft.Web.WebView2.Core.dll", "WebView2Loader.dll", "Microsoft.DiaSymReader.Native.amd64.dll", "clrgcexp.dll", "createdump.exe" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Get-ChildItem -Path $publishDir -File -Filter "Microsoft.Windows.AI.*" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Get-ChildItem -Path $publishDir -File -Filter "Microsoft.Windows.Internal.AI.*" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Get-ChildItem -Path $publishDir -File -Filter "mscordac*" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Get-ChildItem -Path $publishDir -File -Filter "mscordbi*" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
}

# Consolidate all runtime DLLs, .pri, and apphost into lib\
Write-Host "`n1.3. Organizing runtime & DLLs into lib\..." -ForegroundColor Cyan
$libDir = "$publishDir\lib"
New-Item -ItemType Directory -Path $libDir -Force | Out-Null
$rootKeepNames = @("lib", "config.json", "icon.ico", "FastExplorerWatcher.exe")
Get-ChildItem -Path $publishDir -Force | ForEach-Object {
    if ($rootKeepNames -notcontains $_.Name) {
        Move-Item -Path $_.FullName -Destination $libDir -Force
    }
}

# Copy icon.ico to publish root
Copy-Item "$ProjectDir\Assets\icon.ico" "$publishDir\icon.ico" -Force

# Build Rust fast_archive.dll and copy to lib\
Write-Host "`n1.4. Building Rust fast_archive.dll..." -ForegroundColor Cyan
& "$ProjectDir\Build\build_archive.ps1" -Arch $Arch
Copy-Item "$ProjectDir\Native\fast_archive\bin\win-$Arch\fast_archive.dll" "$libDir\fast_archive.dll" -Force

# Build Rust FastExplorerWatcher.exe and copy to publish root
Write-Host "`n1.5. Building Rust FastExplorerWatcher..." -ForegroundColor Cyan
& "$ProjectDir\Build\build_watcher.ps1" -Arch $Arch
Copy-Item "$ProjectDir\Native\fast_watcher\bin\win-$Arch\FastExplorerWatcher.exe" "$publishDir\FastExplorerWatcher.exe" -Force

# Build Rust Root Launcher FastExplorer.exe and copy to publish root
Write-Host "`n1.6. Building Rust Root Launcher FastExplorer.exe..." -ForegroundColor Cyan
& "$ProjectDir\Build\build_launcher.ps1" -Arch $Arch -Version $CleanVersion
Copy-Item "$ProjectDir\Native\fast_launcher\bin\win-$Arch\FastExplorer.exe" "$publishDir\FastExplorer.exe" -Force

if ($SkipInstaller) {
    $rootCount = (Get-ChildItem -Path $publishDir -Force).Count
    $libCount = (Get-ChildItem -Path $libDir -Force).Count
    Write-Host "`nPublish layout ready (-SkipInstaller):" -ForegroundColor Green
    Write-Host "  Root ($publishDir): $rootCount items" -ForegroundColor Green
    Write-Host "  Lib  ($libDir): $libCount items" -ForegroundColor Green
    exit 0
}

# Locate Inno Setup Compiler dynamically
$iscc = $null

# 1. Check PATH
$pathCmd = (Get-Command "ISCC.exe" -ErrorAction SilentlyContinue).Source
if ($pathCmd -and (Test-Path $pathCmd)) {
    $iscc = $pathCmd
}

# 2. Check standard install directories via environment variables
if (-not $iscc) {
    $searchRoots = @(
        "${env:LocalAppData}\Programs",
        ${env:ProgramFiles},
        ${env:ProgramFiles(x86)},
        ${env:ProgramW6432}
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique

    $candidates = @()
    foreach ($root in $searchRoots) {
        $candidates += "$root\Inno Setup 7\ISCC.exe"
        $candidates += "$root\Inno Setup 6\ISCC.exe"
    }

    foreach ($path in $candidates) {
        if (Test-Path $path) {
            $iscc = $path
            break
        }
    }
}

# 3. Check Registry
if (-not $iscc) {
    $regKeys = @(
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 7_is1",
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 7_is1",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1",
        "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 7_is1",
        "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1"
    )
    foreach ($rk in $regKeys) {
        if (Test-Path $rk) {
            $installLoc = (Get-ItemProperty -Path $rk -Name "InstallLocation" -ErrorAction SilentlyContinue).InstallLocation
            if ($installLoc -and (Test-Path "$installLoc\ISCC.exe")) {
                $iscc = "$installLoc\ISCC.exe"
                break
            }
        }
    }
}

if (-not $iscc -or -not (Test-Path $iscc)) {
    Write-Error "ISCC.exe (Inno Setup Compiler) was not found."
    exit 1
}

Write-Host "`n2. Compiling Installer with Inno Setup (Version: $CleanVersion)..." -ForegroundColor Cyan
$outputBaseFilename = "FastExplorer_Setup_v$CleanVersion"
& $iscc "/DAppArch=$Arch" "/DMyAppVersion=$CleanVersion" "/DOutputBaseFilename=$outputBaseFilename" "$ProjectDir\Build\installer.iss"

# Also create FastExplorer_Setup.exe copy for convenient local testing
if (Test-Path "$ProjectDir\dist\$outputBaseFilename.exe") {
    Copy-Item "$ProjectDir\dist\$outputBaseFilename.exe" "$ProjectDir\dist\FastExplorer_Setup.exe" -Force
}

Write-Host "`nSUCCESS! Installer created at:" -ForegroundColor Green
Write-Host "  - $ProjectDir\dist\$outputBaseFilename.exe" -ForegroundColor Green
Write-Host "  - $ProjectDir\dist\FastExplorer_Setup.exe" -ForegroundColor Green

# 3. GitHub Releases 自動アップロード (オプション: -Release 指定時)
if ($Release) {
    Write-Host "`n3. Uploading Release to GitHub..." -ForegroundColor Cyan

    $ghCmd = (Get-Command "gh.exe" -ErrorAction SilentlyContinue).Source
    if (-not $ghCmd) {
        $ghPaths = @(
            "${env:ProgramFiles}\GitHub CLI\gh.exe",
            "${env:ProgramFiles(x86)}\GitHub CLI\gh.exe",
            "${env:LocalAppData}\Programs\GitHub CLI\gh.exe"
        )
        foreach ($p in $ghPaths) {
            if (Test-Path $p) {
                $ghCmd = $p
                break
            }
        }
    }

    if (-not $ghCmd) {
        Write-Warning "GitHub CLI (gh) was not found."
        Write-Host "Please install GitHub CLI with: winget install --id GitHub.cli" -ForegroundColor Yellow
        Write-Host "Then run: gh auth login" -ForegroundColor Yellow
        exit 1
    }

    $tag = "v$CleanVersion"
    $relTitle = if (-not [string]::IsNullOrWhiteSpace($Title)) { $Title } else { "FastExplorer $tag" }
    
    $notesFile = "$ProjectDir\release_notes_v$CleanVersion.md"
    $installerPath = "$ProjectDir\dist\$outputBaseFilename.exe"

    $ghArgs = @(
        "release", "create", $tag,
        $installerPath,
        "--title", $relTitle
    )

    if (Test-Path $notesFile) {
        $ghArgs += @("--notes-file", $notesFile)
    } else {
        $relNotes = if (-not [string]::IsNullOrWhiteSpace($Notes)) { $Notes } else { "Release $tag" }
        $ghArgs += @("--notes", $relNotes)
    }

    if ($Draft) { $ghArgs += "--draft" }
    if ($Prerelease) { $ghArgs += "--prerelease" }

    Write-Host "Executing: gh $($ghArgs -join ' ')" -ForegroundColor DarkGray
    & $ghCmd @ghArgs

    if ($LASTEXITCODE -ne 0) {
        # リリースが既に存在する場合はアセットの上書きアップロードを試行
        Write-Host "Release $tag already exists or create failed. Attempting upload with --clobber..." -ForegroundColor Yellow
        & $ghCmd release upload $tag $installerPath --clobber
    }

    if ($LASTEXITCODE -eq 0) {
        Write-Host "`nSUCCESS: Created and published release $tag to GitHub!" -ForegroundColor Green
    } else {
        Write-Error "Failed to create or upload GitHub release. Make sure you are authenticated with gh auth login."
    }
}
