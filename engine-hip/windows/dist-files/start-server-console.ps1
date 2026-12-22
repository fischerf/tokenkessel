# Start qwen4_hip_server (next to this script) in its own console window, without the tray app.
# Power throttling is disabled and the priority raised.
# Model: -Model (folder or GGUF file), else Model= from run\settings.ini, else the folder models\ next to this script.
# GPU:   -Gpu (auto or HIP device index), else Gpu= from run\settings.ini, else auto (AMD GPU with the most memory).
# Image input: mmproj-*.gguf next to the model; Vision= from run\settings.ini: gpu (default; the CPU if the VRAM is
#        full), cpu or off. Needs the llama.cpp\ folder next to this script.
#   start-server-console.cmd [MTP] [Port]
param([string]$Mtp = '1', [int]$Port = 8085, [int]$Ctx = 131072, [string]$Model = '', [string]$Gpu = '', [string]$Vision = '')
$ErrorActionPreference = 'Stop'
$here   = $PSScriptRoot
$server = Join-Path $here 'qwen4_hip_server.exe'
. (Join-Path $here 'qwen4-common.ps1')

$ini = Join-Path $here 'run\settings.ini'
if (Test-Path $ini) {
    $lines = Get-Content $ini
    if (-not $Model) { $line = $lines | ? { $_ -like 'Model=*' } | Select-Object -First 1; if ($line) { $Model = $line.Substring(6).Trim() } }
    if (-not $Gpu)   { $line = $lines | ? { $_ -like 'Gpu=*' }   | Select-Object -First 1; if ($line) { $Gpu = $line.Substring(4).Trim() } }
    if (-not $Vision) { $line = $lines | ? { $_ -like 'Vision=*' } | Select-Object -First 1; if ($line) { $Vision = $line.Substring(7).Trim() } }
}
$Vision = $Vision.ToLowerInvariant()
if ($Vision -ne 'off' -and $Vision -ne 'cpu') { $Vision = 'gpu' }
if (-not $Model) { $Model = Join-Path $here 'models' }
$Model = Resolve-Qwen4Model $Model    # throws with a clear message if nothing is found
if (-not (Test-Path "$env:WINDIR\System32\amdhip64_7.dll")) { throw 'amdhip64_7.dll missing (install the AMD driver with the HIP 7 runtime)' }
foreach ($n in 'llama-server', 'qwen4_hip_server') {
    $other = Get-Process $n -ErrorAction SilentlyContinue
    if ($other) { throw "$n is already running (PID $($other.Id -join ', ')) - stop it first." }
}
$hip = Select-Qwen4Gpu $Gpu (Join-Path $here 'Tokenkessel.exe')
if ($null -ne $hip) { $env:HIP_VISIBLE_DEVICES = $hip }   # inherited by the server process

Write-Host "Model: $Model"
$serverArgs = @('-m', "`"$Model`"", '--alias', 'qwen4-35b-a3b', '-c', "$Ctx", '--kv', 'q4_0', '--mtp', $Mtp,
                '--draft-vocab', '49152', '--vram-margin', '1024', '--reasoning', 'on', '--reasoning-preserve',
                '--host', '127.0.0.1', '--port', "$Port")
$mmproj = if ($Vision -ne 'off') { Find-Qwen4Mmproj $Model } else { $null }
$vlib = Join-Path $here 'llama.cpp'
if ($mmproj -and (Test-Path (Join-Path $vlib 'mtmd.dll'))) {
    $serverArgs += @('--mmproj', "`"$mmproj`"", '--vision-lib', "`"$vlib`"", '--vision-device', $Vision)
    Write-Host "Image input: $mmproj ($Vision)"
}
$p = Start-Process -FilePath $server -ArgumentList $serverArgs -WorkingDirectory $here -PassThru

Add-Type -Namespace Qwen4Console -Name Native -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct PPTS { public uint Version; public uint ControlMask; public uint StateMask; }
[DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
[DllImport("kernel32.dll", SetLastError=true)] public static extern bool SetProcessInformation(IntPtr h, int cls, ref PPTS info, uint size);
[DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
'@ -ErrorAction SilentlyContinue
$h = [Qwen4Console.Native]::OpenProcess(0x0200, $false, $p.Id)
$s = New-Object Qwen4Console.Native+PPTS; $s.Version = 1; $s.ControlMask = 5; $s.StateMask = 0
$ok = [Qwen4Console.Native]::SetProcessInformation($h, 4, [ref]$s, [uint32][Runtime.InteropServices.Marshal]::SizeOf($s))
[void][Qwen4Console.Native]::CloseHandle($h)
$p.PriorityClass = 'High'
Write-Host "qwen4_hip_server PID $($p.Id) (MTP $Mtp, throttling off: $ok) -> http://127.0.0.1:$Port/v1"
Write-Host 'Close the server window to stop the server.'
