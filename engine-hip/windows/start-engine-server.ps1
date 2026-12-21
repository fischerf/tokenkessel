# Start the native qwen4_hip_server (bespoke HIP engine) on the RX 7900 XTX with power throttling disabled.
#   powershell -ExecutionPolicy Bypass -File engine-hip\windows\start-engine-server.ps1 [-Mtp 2] [-Port 8086] [-Ctx 65536] [-ServerExe <server.exe>]
#      [-Model <folder or GGUF file>] [-Gpu auto|<HIP index>] [-Mmproj auto|<mmproj GGUF>] [-VisionDevice gpu|cpu]
# -Mmproj: image input (vision encoder from llama.cpp mtmd in <repo>\llama.cpp); auto = mmproj-*.gguf next to the model
# (Find-Qwen4Mmproj). -VisionDevice: cpu (default, no VRAM) or gpu (Vulkan; the server falls back to the CPU if the
# VRAM left after loading the model is too small).
# OpenAI-compatible API at http://127.0.0.1:<Port>/v1. Log: logs\win-engine\server-<Port>.log. Stop: Stop-Process -Name qwen4_hip_server
# Default model: $env:QWEN4_MODEL, else the tray's model (dist\qwen4-engine\run\settings.ini), else models\.
param(
    [ValidateSet('0', '1', '2', '3')] [string]$Mtp = '2',
    [int]$Port = 8086,
    [int]$Ctx = 65536,
    [string]$Model = '',
    [string]$Gpu = 'auto',
    [string]$ListenHost = '127.0.0.1',
    [string]$ExtraArgs = '',
    [string]$ServerExe = '',
    [string]$Mmproj = '',
    [ValidateSet('cpu', 'gpu')] [string]$VisionDevice = 'cpu'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $PSScriptRoot 'dist-files\qwen4-common.ps1')
$Model = if ($Model) { Resolve-Qwen4Model $Model } else { Get-Qwen4DefaultModel $root }
$hip = Select-Qwen4Gpu $Gpu (Get-Qwen4TrayExe $root)
if ($null -ne $hip) { $env:HIP_VISIBLE_DEVICES = $hip }   # inherited by the server process
$exe  = if ($ServerExe) { $ServerExe } else { Join-Path $root 'src\rdna3-qwen4-opt\engine\build-win\qwen4_hip_server.exe' }
if (-not (Test-Path $exe)) { throw "Missing $exe (build with engine-hip\windows\build-engine.ps1)" }
if (Get-Process llama-server -ErrorAction SilentlyContinue) { throw 'llama-server is running on the GPU - stop it first (never two engines on the XTX).' }
if (Get-Process qwen4_hip_server -ErrorAction SilentlyContinue) { throw 'qwen4_hip_server is already running.' }

$logDir = Join-Path $root 'logs\win-engine'
New-Item -ItemType Directory -Force $logDir | Out-Null
$log = Join-Path $logDir "server-$Port.log"

$serverArgs = @('-m', "`"$Model`"", '--alias', 'qwen4-35b-a3b', '-c', "$Ctx", '--kv', 'q4_0', '--mtp', $Mtp,
                '--draft-vocab', '49152', '--vram-margin', '1024', '--reasoning', 'on', '--reasoning-preserve',
                '--host', $ListenHost, '--port', "$Port") + @($ExtraArgs -split '\s+' | ? { $_ })
if ($Mmproj -eq 'auto') {
    $Mmproj = Find-Qwen4Mmproj $Model
    if (-not $Mmproj) { throw "No mmproj-*.gguf next to $Model" }
}
if ($Mmproj) {
    $serverArgs += @('--mmproj', "`"$Mmproj`"", '--vision-lib', "`"$(Join-Path $root 'llama.cpp')`"", '--vision-device', $VisionDevice)
    Write-Host "vision: $Mmproj ($VisionDevice)"
}
$p = Start-Process -FilePath $exe -ArgumentList $serverArgs -WindowStyle Hidden -PassThru `
                   -RedirectStandardOutput $log -RedirectStandardError "$log.err"
& (Join-Path $root 'bench\no_throttle.ps1') -ProcessId $p.Id | Write-Host
Write-Host "qwen4_hip_server PID $($p.Id) (MTP $Mtp, ctx $Ctx) -> http://${ListenHost}:$Port/v1   log: $log"
