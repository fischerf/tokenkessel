# Package engine + tray into a portable zip: dist\tokenkessel-win-x64-<yyyyMMdd>.zip
#   powershell -ExecutionPolicy Bypass -File engine-hip\windows\package-dist.ps1 [-BuildEngine]
# Rebuilds the tray app (and the engine with -BuildEngine), stages dist\tokenkessel\ and zips it.
# Package contents: server, tray, VC++ runtime, engine-hip\windows\dist-files\*, the project README.md, VERSION.txt and,
# if present, the llama.cpp release in <root>\llama.cpp\ (alternative backend of the tray; unpack a
# llama-*-bin-win-vulkan-x64.zip there, all files; a ROCm build also needs llama.cpp\rocm\, see README
# "Other models with llama.cpp").
#   -WslDistro: WSL distribution for the Mono tray build on hosts without Visual Studio (see tray\build-tray.ps1)
#   -NoLlama:   leave llama.cpp out (package ~1 MB instead of ~30 MB)
param([switch]$BuildEngine, [string]$WslDistro = 'Ubuntu-qwen4-hip', [switch]$NoLlama)
$ErrorActionPreference = 'Stop'
$root    = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$engine  = Join-Path $root 'src\rdna3-qwen4-opt'
$server  = Join-Path $engine 'engine\build-win\qwen4_hip_server.exe'
$tray    = Join-Path $PSScriptRoot 'tray\bin\Tokenkessel.exe'
$files   = Join-Path $PSScriptRoot 'dist-files'
$dist    = Join-Path $root 'dist'
$stage   = Join-Path $dist 'tokenkessel'
$zip     = Join-Path $dist ("tokenkessel-win-x64-{0:yyyyMMdd}.zip" -f (Get-Date))
# Never replace an existing (possibly published) zip: a second package on the same day gets a letter suffix (b, c, ...)
for ($c = [int][char]'b'; (Test-Path $zip) -and $c -le [int][char]'z'; $c++) {
    $zip = Join-Path $dist ("tokenkessel-win-x64-{0:yyyyMMdd}{1}.zip" -f (Get-Date), [char]$c)
}
$llama   = Join-Path $root 'llama.cpp'
$withLlama = (-not $NoLlama) -and (Test-Path (Join-Path $llama 'llama-server.exe'))

if (Get-Process Tokenkessel -ErrorAction SilentlyContinue) { throw 'Tokenkessel.exe is running - close it first (the exe is rebuilt).' }
if ($BuildEngine) { & (Join-Path $PSScriptRoot 'build-engine.ps1') -Target qwen4_hip_server | Out-Host }
& (Join-Path $PSScriptRoot 'tray\build-tray.ps1') -WslDistro $WslDistro | Out-Null
foreach ($f in $server, $tray) { if (-not (Test-Path $f)) { throw "Missing $f" } }

$crtDlls = 'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll'
$crt = Get-ChildItem "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\*\VC\Redist\MSVC" -Directory -ErrorAction SilentlyContinue |
       Sort-Object Name -Descending | % { Join-Path $_.FullName 'x64\Microsoft.VC142.CRT' } | ? { Test-Path $_ } | Select-Object -First 1
# Host without Visual Studio: runtime DLLs from the previous package (dist\tokenkessel), else from System32 (the
# installed VC++ redistributable). The server exe comes from build-win either way (built here, on another machine
# or in Windows Sandbox).
$prevVersion = Join-Path $stage 'VERSION.txt'
$prevHip = if (Test-Path $prevVersion) { [regex]::Match((Get-Content $prevVersion -Raw), 'AMD HIP SDK (\S+),').Groups[1].Value } else { '' }
if (-not $crt) {
    $crt = Join-Path ([IO.Path]::GetTempPath()) ('qwen4-crt-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $crt | Out-Null
    foreach ($dll in $crtDlls) {
        $src = @((Join-Path $stage $dll), "$env:WINDIR\System32\$dll") | ? { Test-Path $_ } | Select-Object -First 1
        if (-not $src) { throw "VC++ runtime $dll not found (no VS 2019 redist, no previous package, not in System32)" }
        Copy-Item $src $crt
        Write-Host "VC++ runtime: $dll from $src"
    }
}

# Empty the stage folder instead of deleting it: the folder itself may be held open (Explorer window, console cwd).
if (Test-Path $stage) { Get-ChildItem $stage -Force | Remove-Item -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item $server, $tray $stage
$llamaVersion = ''
if ($withLlama) {
    Copy-Item $llama (Join-Path $stage 'llama.cpp') -Recurse
    if ((Test-Path (Join-Path $llama 'ggml-hip.dll')) -and -not (Test-Path (Join-Path $llama 'rocm\bin\hipblas.dll'))) { Write-Warning 'llama.cpp\rocm\bin\hipblas.dll missing: the ROCm build will run on the CPU' }
    # "version: 13502 (abcdef0)" goes to stderr: run through cmd so PowerShell 5.1 does not treat it as an error.
    $env:PATH = (Join-Path $llama 'rocm\bin') + ';' + $env:PATH
    $llamaVersion = (cmd /c "`"$(Join-Path $llama 'llama-server.exe')`" --version 2>&1" | Select-String 'version:' | Select-Object -First 1)
    $llamaVersion = if ($llamaVersion) { $llamaVersion.Line.Trim() } else { 'unknown' }
}
foreach ($dll in $crtDlls) { Copy-Item (Join-Path $crt $dll) $stage }

# Text files: CRLF; .ps1 with UTF-8 BOM (PowerShell 5.1 reads BOM-less scripts as ANSI), others UTF-8 without BOM.
$utf8Bom = New-Object Text.UTF8Encoding $true
$utf8    = New-Object Text.UTF8Encoding $false
# The package README is the project README (repo root), so there is only one copy to maintain.
$readme = Join-Path $root 'README.md'
if (-not (Test-Path $readme)) { throw "Missing $readme" }
foreach ($f in @(Get-ChildItem $files -File) + @(Get-Item $readme)) {
    $text = [IO.File]::ReadAllText($f.FullName) -replace "`r`n", "`n" -replace "`n", "`r`n"
    $enc = if ($f.Extension -eq '.ps1') { $utf8Bom } else { $utf8 }
    [IO.File]::WriteAllText((Join-Path $stage $f.Name), $text, $enc)
}

$engineCommit  = (git -C $engine log -1 --format='%h %s')
$engineBranch  = (git -C $engine rev-parse --abbrev-ref HEAD)
$engineDirty   = if (git -C $engine status --porcelain --untracked-files=no) { ' (+ uncommitted changes)' } else { '' }
$projectCommit = (git -C $root log -1 --format='%h %s')
$projectDirty  = if (git -C $root status --porcelain --untracked-files=no) { ' (+ uncommitted changes)' } else { '' }
# HIP SDK version the exe was built with: written by build-engine.ps1 next to the exe (survives copying build-win
# from another machine), else the SDK installed here, else the previous package's VERSION.txt.
$hipFile = Join-Path (Split-Path $server -Parent) 'hip-sdk-version.txt'
$hip = if (Test-Path $hipFile) { (Get-Content $hipFile -Raw).Trim() } else { '' }
if (-not $hip) {
    $hip = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
            ? { $_.DisplayName -eq 'HIP SDK Core' } | Select-Object -First 1).DisplayVersion
}
if (-not $hip) { $hip = $prevHip }
if (-not $hip) { $hip = 'unknown'; Write-Warning "HIP SDK version unknown (no $hipFile, no HIP SDK installed, no previous package)" }
# Discrete card first ("Radeon RX/PRO"): on the desktop the Ryzen iGPU "AMD Radeon(TM) Graphics" has its own driver version.
$radeon = 'Radeon.*\b(RX|PRO)\b'
$drv = (Get-CimInstance Win32_VideoController | ? Name -match $radeon | Select-Object -First 1).DriverVersion
if (-not $drv) {   # eGPU unplugged: Win32_VideoController lists only present adapters, the PnP device keeps the driver version
    $pnp = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | ? FriendlyName -match $radeon | Select-Object -First 1
    if ($pnp) { $drv = (Get-PnpDeviceProperty -InstanceId $pnp.InstanceId -KeyName 'DEVPKEY_Device_DriverVersion' -ErrorAction SilentlyContinue).Data }
}
$version = @"
Tokenkessel for Windows - build $(Get-Date -Format 'yyyy-MM-dd HH:mm')
engine (rdna3-qwen4-opt, branch $engineBranch): $engineCommit$engineDirty
project:                                       $projectCommit$projectDirty
built with AMD HIP SDK $hip, gfx1100; tested with AMD driver $drv
qwen4_hip_server.exe  $((Get-Item $server).LastWriteTime.ToString('yyyy-MM-dd HH:mm'))  $((Get-FileHash $server -Algorithm SHA256).Hash)
Tokenkessel.exe       $((Get-Item $tray).LastWriteTime.ToString('yyyy-MM-dd HH:mm'))  $((Get-FileHash $tray -Algorithm SHA256).Hash)
llama.cpp\            $(if ($withLlama) { "llama-server $llamaVersion (ggml-org release, unchanged)" } else { 'not included' })
"@
[IO.File]::WriteAllText((Join-Path $stage 'VERSION.txt'), ($version -replace "`r?`n", "`r`n"), $utf8)

if (Test-Path $zip) { Remove-Item -Force $zip }
# .NET ZipFile instead of Compress-Archive: the ROCm build's ggml-hip.dll is ~2 GB (Compress-Archive in PowerShell 5.1 is
# slow and limited to 2 GB per file). Same layout: the zip contains the folder tokenkessel\.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
Get-ChildItem $stage | Select-Object Name, Length | Format-Table -AutoSize | Out-Host
Get-ChildItem $stage -Force | Remove-Item -Recurse -Force   # dist\ keeps only the zip (+ the possibly locked empty folder)
try { Remove-Item -Force $stage -ErrorAction Stop } catch { }
Get-Item $zip | Select-Object FullName, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } }
