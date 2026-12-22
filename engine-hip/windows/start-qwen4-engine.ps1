# Start Qwen4-35B-A3B on the RX 7900 XTX with the native bespoke HIP engine (qwen4_hip_server), MTP speculative
# decoding and Windows power throttling disabled, in its own console window (the tray app is the normal way to run it).
#
#   powershell -ExecutionPolicy Bypass -File .\start-qwen4-engine.ps1               # MTP1, port 8085
#   powershell -ExecutionPolicy Bypass -File .\start-qwen4-engine.ps1 -Mtp 2 -Port 8090
#   ... -Model <model folder or GGUF file> -Gpu <auto|HIP device index>
#
# -Model: a folder is searched for shard 1 of the GGUF model (see dist-files\qwen4-common.ps1); default =
# $env:QWEN4_MODEL, else Model= from the tray's settings (dist\tokenkessel\run\settings.ini), else models\.
# -Gpu auto = the gfx1100 GPU with the most memory (e.g. the XTX behind a Ryzen iGPU, or an eGPU).
#
# The server runs in its own console window (log output there); close the window or Stop-Process to stop it.
# Load takes ~15-20 s when the model is in the Windows file cache, a few minutes cold from a slow (USB) disk.
param(
    [ValidateSet('0', '1', '2', '3')] [string]$Mtp = '1',
    [int]$Port = 8085,
    [int]$Ctx = 131072,
    [string]$Model = '',
    [string]$Gpu = 'auto',
    [string]$OllamaModel = 'qwen4-35b-a3b:ud-iq4_xs',
    [string]$ListenHost = '127.0.0.1',
    [string]$Alias = 'qwen4-35b-a3b'
)
$ErrorActionPreference = 'Stop'
$root   = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $PSScriptRoot 'dist-files\qwen4-common.ps1')
# Production binary snapshot (run\prod, gitignored) wins over the development build, so engine experiments never change production.
$server = Join-Path $root 'run\prod\qwen4_hip_server.exe'
if (-not (Test-Path $server)) { $server = Join-Path $root 'src\rdna3-qwen4-opt\engine\build-win\qwen4_hip_server.exe' }
if (-not (Test-Path $server)) { throw "Missing: $server" }
$Model = if ($Model) { Resolve-Qwen4Model $Model } else { Get-Qwen4DefaultModel $root }
Write-Host "Model: $Model"
$tray = Get-TrayExe $root   # GPU list helper (--list-gpus)
if (-not (Test-Path "$env:WINDIR\System32\amdhip64_7.dll")) {
    throw 'HIP runtime amdhip64_7.dll not found in System32 (AMD Adrenalin driver with HIP 7 runtime missing?)'
}

# 1) Never two engines on the XTX at once (VRAM): refuse if another server holds the GPU, unload the model from Ollama.
foreach ($n in 'llama-server', 'qwen4_hip_server') {
    $other = Get-Process $n -ErrorAction SilentlyContinue
    if ($other) { throw "$n is already running (PID $($other.Id -join ', ')) - stop it first." }
}
if (Get-Command ollama -ErrorAction SilentlyContinue) { cmd /c "ollama stop $OllamaModel >nul 2>&1" }
$hip = Select-Qwen4Gpu $Gpu $tray
if ($null -ne $hip) { $env:HIP_VISIBLE_DEVICES = $hip }   # inherited by the server process

# 2) Start the server in its own console window.
$serverArgs = @(
    '-m', "`"$Model`"", '--alias', $Alias, '-c', "$Ctx", '--kv', 'q4_0',
    '--mtp', $Mtp, '--draft-vocab', '49152', '--vram-margin', '1024',
    '--reasoning', 'on', '--reasoning-preserve',
    '--host', $ListenHost, '--port', "$Port"
)
$p = Start-Process -FilePath $server -ArgumentList $serverArgs -WorkingDirectory (Split-Path $server) -PassThru

# 3) Opt the process out of Windows power throttling (EcoQoS) and raise priority.
#    Without this, Windows randomly drops background inference processes to 10-30 tok/s.
Add-Type -Namespace Qwen4Engine -Name Native -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct PPTS { public uint Version; public uint ControlMask; public uint StateMask; }
[DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
[DllImport("kernel32.dll", SetLastError=true)] public static extern bool SetProcessInformation(IntPtr h, int cls, ref PPTS info, uint size);
[DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
'@ -ErrorAction SilentlyContinue
$h = [Qwen4Engine.Native]::OpenProcess(0x0200, $false, $p.Id)       # PROCESS_SET_INFORMATION
$s = New-Object Qwen4Engine.Native+PPTS; $s.Version = 1; $s.ControlMask = 5; $s.StateMask = 0  # never throttle
$ok = [Qwen4Engine.Native]::SetProcessInformation($h, 4, [ref]$s, [uint32][Runtime.InteropServices.Marshal]::SizeOf($s))
[void][Qwen4Engine.Native]::CloseHandle($h)
$p.PriorityClass = 'High'

Write-Host "qwen4_hip_server PID $($p.Id) (MTP: $Mtp, ctx: $Ctx, throttling off: $ok, priority: High)"
Write-Host "OpenAI-compatible API: http://${ListenHost}:$Port/v1  (model id: $Alias; ready when /health answers)"
Write-Host "Stop it by closing its window or: Stop-Process -Id $($p.Id)"
