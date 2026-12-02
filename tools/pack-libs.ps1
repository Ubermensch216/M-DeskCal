# Packs the shared libraries (DeskCal.Core, DeskCal.Data, DeskCal.Sync, DeskCal.Ai) into a local NuGet feed for the phone app
# M-MobileCal. The version is the solution's <Version> in Directory.Build.props.
#
#   powershell -ExecutionPolicy Bypass -File tools\pack-libs.ps1                     -> D:\Dev\packages
#   powershell -ExecutionPolicy Bypass -File tools\pack-libs.ps1 -Output D:\feed
#   powershell -ExecutionPolicy Bypass -File tools\pack-libs.ps1 -Force              re-pack the same version
#
# NuGet caches a package by its version, so re-packing the same version normally has no effect on M-MobileCal: bump <Version>
# instead. -Force replaces the packages in the feed AND removes that version from this computer's NuGet cache.
param(
    [string]$Output = "D:\Dev\packages",
    [switch]$Force,
    [switch]$SkipTests
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$libs = "DeskCal.Core", "DeskCal.Data", "DeskCal.Sync", "DeskCal.Ai"

$version = (dotnet msbuild (Join-Path $root "src\DeskCal.Core\DeskCal.Core.csproj") -getProperty:Version -nologo).Trim()
if (-not $version) { throw "버전을 읽지 못했습니다 (Directory.Build.props)." }
New-Item -ItemType Directory -Force $Output | Out-Null

$existing = $libs | Where-Object { Test-Path (Join-Path $Output "$_.$version.nupkg") }
if ($existing -and -not $Force) {
    throw "피드에 이미 $version 버전이 있습니다 ($($existing -join ', ')). Directory.Build.props 의 Version 을 올리거나 -Force 를 쓰세요."
}

if (-not $SkipTests) {
    Write-Host "테스트 실행 중..."
    dotnet test (Join-Path $root "tests\DeskCal.Tests\DeskCal.Tests.csproj") -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "테스트가 실패해 패키지를 만들지 않았습니다." }
}

if ($Force) {
    $cache = Join-Path $env:USERPROFILE ".nuget\packages"
    foreach ($lib in $libs) {
        Remove-Item (Join-Path $Output "$lib.$version.nupkg") -ErrorAction SilentlyContinue
        $cached = Join-Path $cache (Join-Path $lib.ToLowerInvariant() $version.ToLowerInvariant())
        if (Test-Path $cached) { Remove-Item -Recurse -Force $cached }
    }
}

foreach ($lib in $libs) {
    dotnet pack (Join-Path $root "src\$lib\$lib.csproj") -c Release -o $Output --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "$lib 패키지를 만들지 못했습니다." }
}
Write-Host ""
Write-Host "완료: $version -> $Output"
$libs | ForEach-Object { Write-Host "  $_.$version.nupkg" }
