# Builds the two release downloads into .\release:
#
#   AnvilLOD-<version>.zip                 the tool (app + command line), unzip anywhere and run AnvilLOD.App.exe
#   AnvilLOD SKSE Plugin-<version>.zip     FOMOD for MO2/Vortex: asks for the game version and installs the
#                                          matching AnvilLOD.dll (SE 1.5.97 - AE 1.6.1170, newer than 1.6.1170, or Skyrim VR 1.4.15)
#
#   .\package.ps1                  build everything, then package
#   .\package.ps1 -SkipBuild       package what's already in dist\ and skse\dist\

param([switch]$SkipBuild, [string]$InstallMod)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$version = (Get-Content (Join-Path $PSScriptRoot "VERSION") -Raw).Trim()
if (-not $version) { throw "The VERSION file is empty" }
Write-Host "AnvilLOD $version" -ForegroundColor Cyan

# The plugin carries the version it was built from: CMake bakes VERSION into ANVILLOD_VERSION_STRING and the MCM's About page
# prints it. So the DLL's own bytes say what the game will show - 0.2.97 shipped while the deployed plugin was still 0.2.89.
function Test-DllVersion([string]$Path, [string]$Version) {
    if (-not (Test-Path $Path)) { return $false }
    $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($Path))
    return $text.Contains($Version)
}

# Refuse before anything is written: a stale skse\dist copy would otherwise go into the FOMOD zip first and only then be noticed.
$skseLines = @("1.5.97-1.6.1170", "1.7.x", "1.4.15-VR")
foreach ($line in $skseLines) {
    $checkedDll = Join-Path $PSScriptRoot "skse\dist\$line\SKSE\Plugins\AnvilLOD.dll"
    if (-not (Test-Path $checkedDll)) { throw "Missing $checkedDll - build it with skse\build.ps1 -Line all" }
    if (-not (Test-DllVersion $checkedDll $version)) {
        throw "$checkedDll does not carry ${version}: the SKSE build is stale. Run skse\build.ps1 -Line all, then package again."
    }
}

$toolDist = Join-Path $PSScriptRoot "dist\tool"
if (-not $SkipBuild) {
    # SKSE first: the tool build bundles all three DLLs (tool\SKSE\<line>) so Generate can install the right one.
    & "$PSScriptRoot\skse\build.ps1" -Line all
    & "$PSScriptRoot\build.ps1" -Dest $toolDist
    if ($LASTEXITCODE -ne 0) { throw "Tool build failed." }
}

# Zips with forward-slash entry names (Windows PowerShell's Compress-Archive writes backslashes, which some
# extractors and mod managers turn into flat file names).
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
function New-Zip([string]$folder, [string]$zipPath) {
    if (Test-Path $zipPath) { Remove-Item $zipPath }
    $zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $root = (Resolve-Path $folder).Path.TrimEnd('\') + '\'
        Get-ChildItem $folder -Recurse -File | ForEach-Object {
            $name = $_.FullName.Substring($root.Length).Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $name, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $zip.Dispose() }
}

$release = Join-Path $PSScriptRoot "release"
New-Item -ItemType Directory -Force -Path $release | Out-Null

# 1) The tool
$toolZip = Join-Path $release "AnvilLOD-$version.zip"
# Run logs of the app (it writes AnvilLOD.App.log next to itself, with this machine's paths) never go into a download.
Get-ChildItem $toolDist -Filter "*.log" -File | Remove-Item -Force
# The scan cache (AnvilLOD.scan.json) holds this machine's load order and paths: it never goes into a download either.
Get-ChildItem $toolDist -Filter "*.scan.json" -File -Recurse | Remove-Item -Force
Copy-Item "$PSScriptRoot\README.md" $toolDist -Force
Copy-Item "$PSScriptRoot\LICENSE.txt" $toolDist -Force
New-Zip $toolDist $toolZip
Write-Host "Tool:  $toolZip" -ForegroundColor Green

# 2) The SKSE plugin FOMOD
$stage = Join-Path $env:TEMP "AnvilLOD-fomod-$version"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force -Path "$stage\fomod\images", "$stage\common\SKSE\Plugins" | Out-Null
(Get-Content "$PSScriptRoot\packaging\fomod\info.xml" -Raw).Replace("@VERSION@", $version) | Set-Content "$stage\fomod\info.xml" -Encoding UTF8
Copy-Item "$PSScriptRoot\packaging\fomod\ModuleConfig.xml" "$stage\fomod\"
Copy-Item "$PSScriptRoot\assets\fomod.jpg" "$stage\fomod\images\anvillod.jpg"
Copy-Item "$PSScriptRoot\packaging\AnvilLOD.ini" "$stage\common\SKSE\Plugins\AnvilLOD.ini"
Copy-Item "$PSScriptRoot\LICENSE.txt" "$stage\LICENSE.txt"
foreach ($line in "1.5.97-1.6.1170", "1.7.x", "1.4.15-VR") {
    $src = Join-Path $PSScriptRoot "skse\dist\$line\SKSE\Plugins\AnvilLOD.dll"
    if (-not (Test-Path $src)) { throw "Missing $src - build it with skse\build.ps1 -Line all" }
    New-Item -ItemType Directory -Force -Path "$stage\$line\SKSE\Plugins" | Out-Null
    Copy-Item $src "$stage\$line\SKSE\Plugins\"
    $pdb = [IO.Path]::ChangeExtension($src, ".pdb")
    if (Test-Path $pdb) { Copy-Item $pdb "$stage\$line\SKSE\Plugins\" }
}
$fomodZip = Join-Path $release "AnvilLOD SKSE Plugin-$version.zip"
New-Zip $stage $fomodZip
Remove-Item -Recurse -Force $stage
Write-Host "SKSE:  $fomodZip" -ForegroundColor Green

# 3) Refresh the installed plugin builds. The tool runs from the mod folder and Generate installs the matching build from
#    SKSE\<line> next to its exe, so a package that does not update those leaves the game on the old plugin forever.
#    -InstallMod wins over packaging\install.local.txt (machine-specific, gitignored).
if (-not $InstallMod) {
    # A plain text file, one path per line, so no JSON escaping of Windows paths is needed (C:\\Modlists\\…).
    $cfg = Join-Path $PSScriptRoot "packaging\install.local.txt"
    if (Test-Path $cfg) { $InstallMod = ((Get-Content $cfg) | Where-Object { $_.Trim() } | Select-Object -First 1) }
}
if ($InstallMod) {
    if (-not (Test-Path $InstallMod)) { throw "The installed mod folder was not found: $InstallMod" }
    Write-Host "Refreshing the installed SKSE plugin builds" -ForegroundColor Cyan
    foreach ($line in "1.5.97-1.6.1170", "1.7.x", "1.4.15-VR") {
        $src = Join-Path $PSScriptRoot "skse\dist\$line\SKSE\Plugins\AnvilLOD.dll"
        if (-not (Test-Path $src)) { throw "Missing $src - build it with skse\build.ps1 -Line all" }
        if (-not (Test-DllVersion $src $version)) {
            throw "$src does not carry ${version}: the SKSE build is stale. Run skse\build.ps1 -Line all, then package again."
        }
        $dstDir = Join-Path $InstallMod "SKSE\$line"
        New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
        Copy-Item $src $dstDir -Force
        $pdb = [IO.Path]::ChangeExtension($src, ".pdb")
        if (Test-Path $pdb) { Copy-Item $pdb $dstDir -Force }
        if (-not (Test-DllVersion (Join-Path $dstDir "AnvilLOD.dll") $version)) { throw "The copy in $dstDir does not carry $version - the file may be locked by a running tool." }
        Write-Host "  $line -> $dstDir" -ForegroundColor Green
    }
} else {
    Write-Host "No installed mod folder (packaging\install.local.txt or -InstallMod): the installed SKSE builds were NOT refreshed." -ForegroundColor Yellow
}
