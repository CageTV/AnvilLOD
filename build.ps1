# Builds AnvilLOD (Release) and copies the app + CLI into one folder you can run from.
#
#   .\build.ps1                                   -> builds into .\dist
#   .\build.ps1 -Dest "D:\Modlists\MyList\tools\AnvilLOD"
#
# Build the SKSE plugin first (skse\build.ps1); its DLLs in skse\dist are bundled into the tool's SKSE folder.
#
# Always copy the WHOLE output folder: AnvilLOD.App.exe is only a small launcher,
# the actual program lives in the .dll files next to it.

param(
    [string]$Dest = (Join-Path $PSScriptRoot "dist")
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$version = (Get-Content (Join-Path $PSScriptRoot "VERSION") -Raw).Trim()

# The plugin in skse\dist is only as new as the last skse\build.ps1 run, and bundling it blind ships an old DLL (0.2.97 was deployed to the
# game with a 0.2.89 plugin this way, 2026-12-01). The DLL carries its version in its bytes, so every line is checked BEFORE the build: a
# stale copy refuses in a second instead of after minutes of compiling, and nothing is copied anywhere first.
$skseLines = @("1.5.97-1.6.1170", "1.7.x", "1.4.15-VR")
foreach ($line in $skseLines) {
    $checkedDll = Join-Path $PSScriptRoot "skse\dist\$line\SKSE\Plugins\AnvilLOD.dll"
    if (-not (Test-Path $checkedDll)) { continue }
    $bytes = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($checkedDll))
    if (-not $bytes.Contains($version)) {
        Write-Host "skse\dist\$line\AnvilLOD.dll does not contain ${version}: it would put an old plugin in the game. Run skse\build.ps1 -Line all first." -ForegroundColor Red
        exit 1
    }
}

Write-Host "Building AnvilLOD (Release)..." -ForegroundColor Cyan
dotnet build AnvilLOD.sln -c Release
if ($LASTEXITCODE -ne 0) {
    Write-Host "BUILD FAILED - nothing was copied. Send the errors above to Claude." -ForegroundColor Red
    exit $LASTEXITCODE
}

$app = Join-Path $PSScriptRoot "src\AnvilLOD.App\bin\x64\Release\net10.0-windows"
$cli = Join-Path $PSScriptRoot "src\AnvilLOD.Cli\bin\x64\Release\net10.0"

New-Item -ItemType Directory -Force -Path $Dest | Out-Null
Copy-Item "$app\*" $Dest -Recurse -Force
# The CLI writes its --report to AnvilLOD.scan.json next to the exe by default, so a report from whatever list was scanned locally
# can be sitting in bin\: it describes that list (a 668-plugin one from 2026-11-30 02:33 was shipped into a modlist once), so never copy it.
Copy-Item "$cli\*" $Dest -Recurse -Force -Exclude "AnvilLOD.scan.json"

# Bundle the SKSE plugin builds, so Generate can put the right AnvilLOD.dll into the LOD output
# (build them first with skse\build.ps1 -Line all; line 1 = SE 1.5.97 - AE 1.6.1170, line 17 = newer, vr = Skyrim VR 1.4.15).
foreach ($line in @("1.5.97-1.6.1170", "1.7.x", "1.4.15-VR")) {
    $dll = Join-Path $PSScriptRoot "skse\dist\$line\SKSE\Plugins\AnvilLOD.dll"
    $to = Join-Path $Dest "SKSE\$line"
    if (Test-Path $dll) {
        # The plugin in skse\dist is only as new as the last skse\build.ps1 run, so bundling it blind ships an old version
        # (0.2.97 was deployed to the game with a 0.2.89 plugin this way, 2026-12-01). The DLL carries its version in its bytes.
        $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($dll))
        if (-not $text.Contains($version)) {
            Write-Host "skse\dist\$line\AnvilLOD.dll does not contain ${version}: it would put an old plugin in the game. Run skse\build.ps1 -Line all first." -ForegroundColor Red
            exit 1
        }
        New-Item -ItemType Directory -Force -Path $to | Out-Null
        Copy-Item $dll $to -Force
        Write-Host "Bundled SKSE plugin ($line), built $((Get-Item $dll).LastWriteTime)"
    } else {
        $which = switch ($line) { "1.7.x" { "17" } "1.4.15-VR" { "vr" } default { "1" } }
        Write-Host "No SKSE plugin build for $line yet (skse\build.ps1 -Line $which) - Generate can't install that one." -ForegroundColor Yellow
    }
}

# MO2's usvfs crashes a launcher exe that is marked CET shadow stack compatible (the .NET 10 SDK's default), so Directory.Build.props
# turns that off. Make sure it stayed off in both exes: a build that sets it again would not start from MO2's executables list.
function Get-CetCompat([string]$exe) {
    $b = [System.IO.File]::ReadAllBytes($exe)
    $pe = [BitConverter]::ToInt32($b, 0x3c)
    $nsec = [BitConverter]::ToUInt16($b, $pe + 6); $opt = $pe + 24
    $dbgRva = [BitConverter]::ToUInt32($b, $opt + 112 + 6 * 8); $dbgSize = [BitConverter]::ToUInt32($b, $opt + 112 + 6 * 8 + 4)
    $sec = $opt + [BitConverter]::ToUInt16($b, $pe + 20)
    $toOffset = {
        param($rva)
        for ($i = 0; $i -lt $nsec; $i++) {
            $va = [BitConverter]::ToUInt32($b, $sec + $i * 40 + 12); $vs = [BitConverter]::ToUInt32($b, $sec + $i * 40 + 8); $ro = [BitConverter]::ToUInt32($b, $sec + $i * 40 + 20)
            if ($rva -ge $va -and $rva -lt $va + $vs) { return [int]($rva - $va + $ro) }
        }
        -1
    }
    $o = & $toOffset $dbgRva
    if ($dbgRva -eq 0 -or $o -lt 0) { return $false }
    for ($i = 0; $i -lt [int]($dbgSize / 28); $i++) {
        if ([BitConverter]::ToUInt32($b, $o + $i * 28 + 12) -eq 20) {   # IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS
            $ptr = [BitConverter]::ToUInt32($b, $o + $i * 28 + 24)
            return (([BitConverter]::ToUInt32($b, $ptr)) -band 1) -ne 0
        }
    }
    $false
}
foreach ($exe in @("AnvilLOD.App.exe", "AnvilLOD.exe")) {
    if (Get-CetCompat (Join-Path $Dest $exe)) {
        Write-Host "$exe is marked CET compatible: it will crash when started from MO2. Check <CETCompat>false</CETCompat> in Directory.Build.props." -ForegroundColor Red
        exit 1
    }
}

$stamp = (Get-Item (Join-Path $Dest "AnvilLOD.Plugins.dll")).LastWriteTime
Write-Host "Done. AnvilLOD copied to $Dest (Plugins.dll built $stamp)" -ForegroundColor Green
Write-Host "Run AnvilLOD.App.exe from there, or add it to MO2's executables list."
