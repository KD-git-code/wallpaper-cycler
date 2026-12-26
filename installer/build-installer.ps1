param(
    [string]$Version = "1.0.0",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "WallpaperCycle.csproj"
$testProj = Join-Path $repoRoot "WallpaperCycle.Tests\WallpaperCycle.Tests.csproj"
$publishDir = Join-Path $PSScriptRoot "publish"
$outputDir = Join-Path $PSScriptRoot "output"
$issFile = Join-Path $PSScriptRoot "WallpaperCycle.iss"

# Locate Inno Setup compiler (ISCC.exe)
$isccCandidates = @(
    @(
        (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path $_) }
)

if ($isccCandidates.Count -eq 0) {
    throw "Inno Setup 6 (ISCC.exe) was not found. Install it from https://jrsoftware.org/isinfo.php"
}
$iscc = $isccCandidates[0]
Write-Host "Using Inno Setup compiler: $iscc"

if (-not $SkipTests) {
    Write-Host "Running unit tests..."
    & dotnet test $testProj -c Release
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed." }
}

if (Test-Path $publishDir) {
    Remove-Item -Recurse -Force $publishDir
}
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null

Write-Host "Publishing self-contained win-x64 bundle (v$Version)..."
& dotnet publish $csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Version=$Version `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Write-Host "Compiling installer with Inno Setup..."
& $iscc "/DMyAppVersion=$Version" $issFile
if ($LASTEXITCODE -ne 0) { throw "ISCC compilation failed." }

$installerPath = Join-Path $outputDir "WallpaperCycle-Setup-$Version.exe"
if (-not (Test-Path $installerPath)) {
    throw "Expected installer was not produced: $installerPath"
}

$sizeMb = [math]::Round((Get-Item $installerPath).Length / 1MB, 2)
Write-Host "Installer built successfully: $installerPath ($sizeMb MB)"
