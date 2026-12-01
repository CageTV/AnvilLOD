# Proves the release guards REFUSE a stale plugin DLL, not just accept a fresh one.
#
#   .\packaging\test-version-guards.ps1
#
# Exit code 0: every guard refused a stale DLL and accepted a current one. 1: at least one case did not behave.
#
# Nothing is built for real. skse\build.ps1 runs in a sandbox with stand-in vcpkg/cmake programs, so the DLL the "build" produces is
# under this script's control and the guard itself decides. build.ps1 and package.ps1 are the real scripts: skse\dist is staled for a
# moment and restored afterwards, so do not run this while a release is being packaged from the same tree.

param([string]$Root = (Split-Path $PSScriptRoot -Parent))

$ErrorActionPreference = "Stop"
$version = (Get-Content (Join-Path $Root "VERSION") -Raw).Trim()
$stale = "0.0.0-no-such-build"          # no DLL in the tree carries this
$temp = Join-Path $env:TEMP ("anvillod-guards-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $temp | Out-Null
$failures = 0

function Report([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { Write-Host "PASS  $name" -ForegroundColor Green }
    else {
        Write-Host "FAIL  $name" -ForegroundColor Red
        if ($detail) { Write-Host ((($detail.Trim() -split "`n") | Select-Object -First 6) -join "`n") -ForegroundColor Red }
        $script:failures++
    }
}

function Invoke-Script([string]$script, [string[]]$arguments) {
    # "Continue" while the child runs: Windows PowerShell 5.1 turns anything a native program writes to stderr (a guard's own
    # throw, which is exactly what this script is here to see) into a terminating error of this script.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { $out = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $script @arguments 2>&1 }
    finally { $ErrorActionPreference = $previous }
    return @{ Code = $LASTEXITCODE; Text = ($out | Out-String) }
}

Write-Host "AnvilLOD $version - do the guards refuse a stale plugin DLL?" -ForegroundColor Cyan

# ---- 1) skse\build.ps1: the DLL it just built does not carry VERSION -> it must throw and leave dist alone
$sandbox = Join-Path $temp "sandbox"
$bin = Join-Path $temp "bin"
New-Item -ItemType Directory -Force -Path (Join-Path $sandbox "skse"), $bin | Out-Null
Copy-Item (Join-Path $Root "skse\build.ps1") (Join-Path $sandbox "skse\build.ps1")
Set-Content -Path (Join-Path $sandbox "VERSION") -Value $version -NoNewline
Set-Content -Path (Join-Path $bin "vcpkg.cmd") -Value "@exit /b 0" -Encoding ASCII
# "cmake --build" writes the DLL the real build would have written, carrying ANVILLOD_TEST_DLL_VERSION (the rest of cmake is a no-op).
Set-Content -Path (Join-Path $bin "cmake.cmd") -Encoding ASCII -Value @'
@echo off
if "%1"=="--build" (
  if not exist "build\Release" mkdir "build\Release"
  >"build\Release\AnvilLOD.dll" echo %ANVILLOD_TEST_DLL_VERSION%
)
exit /b 0
'@

$skseDist = Join-Path $sandbox "skse\dist\1.5.97-1.6.1170\SKSE\Plugins\AnvilLOD.dll"
$oldPath = $env:PATH
try {
    $env:PATH = "$bin;$oldPath"
    $buildArgs = @("-Vcpkg", (Join-Path $bin "vcpkg.cmd"), "-Line", "1")

    $env:ANVILLOD_TEST_DLL_VERSION = $stale
    $r = Invoke-Script (Join-Path $sandbox "skse\build.ps1") $buildArgs
    Report "skse\build.ps1 refuses a built DLL that does not carry VERSION" `
        ($r.Code -ne 0 -and $r.Text -match "does not contain" -and -not (Test-Path $skseDist)) $r.Text

    $env:ANVILLOD_TEST_DLL_VERSION = $version
    $r = Invoke-Script (Join-Path $sandbox "skse\build.ps1") $buildArgs
    $text = if (Test-Path $skseDist) { [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($skseDist)) } else { "" }
    Report "skse\build.ps1 accepts a DLL that carries VERSION" ($r.Code -eq 0 -and $text.Contains($version)) $r.Text
}
finally {
    $env:PATH = $oldPath
    Remove-Item Env:\ANVILLOD_TEST_DLL_VERSION -ErrorAction SilentlyContinue
}

# ---- 2) build.ps1 / package.ps1: a stale copy already in skse\dist must stop the release before it is copied anywhere
$realDll = Join-Path $Root "skse\dist\1.5.97-1.6.1170\SKSE\Plugins\AnvilLOD.dll"
$backup = Join-Path $temp "AnvilLOD.installed.dll"
$hadReal = Test-Path $realDll
if ($hadReal) { Copy-Item $realDll $backup -Force }
try {
    Set-Content -Path $realDll -Value $stale -Encoding ASCII

    $dest = Join-Path $temp "tool-out"
    $r = Invoke-Script (Join-Path $Root "build.ps1") @("-Dest", $dest)
    Report "build.ps1 refuses to bundle a stale skse\dist DLL" `
        ($r.Code -ne 0 -and $r.Text -match "does not contain" -and -not (Test-Path (Join-Path $dest "AnvilLOD.App.exe"))) $r.Text

    $mod = Join-Path $temp "mods\AnvilLOD"
    $installed = Join-Path $mod "SKSE\1.5.97-1.6.1170\AnvilLOD.dll"
    New-Item -ItemType Directory -Force -Path (Split-Path $installed) | Out-Null
    Set-Content -Path $installed -Value "the plugin the game had before" -Encoding ASCII
    $r = Invoke-Script (Join-Path $Root "package.ps1") @("-SkipBuild", "-InstallMod", $mod)
    Report "package.ps1 refuses a stale SKSE build before writing the FOMOD or touching the installed mod" `
        ($r.Code -ne 0 -and $r.Text -match "does not carry" -and (Get-Content $installed -Raw) -match "the plugin the game had before") $r.Text
}
finally {
    if ($hadReal) { Copy-Item $backup $realDll -Force } else { Remove-Item $realDll -Force -ErrorAction SilentlyContinue }
}

# ---- 3) and the same package.ps1 accepts current builds, so the guard is not just failing everything
$mod2 = Join-Path $temp "mods\AnvilLOD2"
New-Item -ItemType Directory -Force -Path $mod2 | Out-Null
$r = Invoke-Script (Join-Path $Root "package.ps1") @("-SkipBuild", "-InstallMod", $mod2)
$copied = Join-Path $mod2 "SKSE\1.5.97-1.6.1170\AnvilLOD.dll"
$copiedText = if (Test-Path $copied) { [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($copied)) } else { "" }
Report "package.ps1 accepts current builds and refreshes the installed plugin" ($r.Code -eq 0 -and $copiedText.Contains($version)) $r.Text

$dest2 = Join-Path $temp "tool-out2"
$r = Invoke-Script (Join-Path $Root "build.ps1") @("-Dest", $dest2)
Report "build.ps1 still builds and bundles current DLLs" ($r.Code -eq 0 -and (Test-Path (Join-Path $dest2 "AnvilLOD.App.exe"))) $r.Text

Remove-Item -Recurse -Force $temp -ErrorAction SilentlyContinue
if ($failures -gt 0) { Write-Host "$failures case(s) did not behave as required." -ForegroundColor Red; exit 1 }
Write-Host "All guards refused a stale DLL and accepted a current one." -ForegroundColor Green
