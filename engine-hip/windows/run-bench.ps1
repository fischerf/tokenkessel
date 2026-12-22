# Run the native qwen4_hip_bench with Windows power throttling disabled for the process.
#   powershell -ExecutionPolicy Bypass -File engine-hip\windows\run-bench.ps1 -Label mtp2-768 -BenchArgs '--mtp 2 --n-gen 768'
# -BenchArgs is one string (PowerShell 5.1 -File would parse --mtp as a parameter name), split on spaces. Log: logs\win-engine\bench-<Label>.log
# -Model: folder or GGUF file (default: $env:QWEN4_MODEL, the tray's model, else models\); -Gpu auto|<HIP index>.
param([string]$Label = 'bench', [string]$Model = '', [string]$BenchArgs = '', [string]$Gpu = 'auto')
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $PSScriptRoot 'dist-files\qwen4-common.ps1')
$Model = if ($Model) { Resolve-Qwen4Model $Model } else { Get-Qwen4DefaultModel $root }
$hip = Select-Qwen4Gpu $Gpu (Get-TrayExe $root)
if ($null -ne $hip) { $env:HIP_VISIBLE_DEVICES = $hip }
$exe  = Join-Path $root 'src\rdna3-qwen4-opt\engine\build-win\qwen4_hip_bench.exe'
$logDir = Join-Path $root 'logs\win-engine'
New-Item -ItemType Directory -Force $logDir | Out-Null
$log = Join-Path $logDir "bench-$Label.log"
$BenchArgs = @($BenchArgs -split '\s+' | ? { $_ })

$env:QWEN4_MODEL = $Model
$p = Start-Process -FilePath $exe -ArgumentList (@('--model', "`"$Model`"") + $BenchArgs) -NoNewWindow -PassThru `
                   -RedirectStandardOutput $log -RedirectStandardError "$log.err"
$null = $p.Handle   # PS 5.1: cache the handle, else ExitCode stays empty
& (Join-Path $root 'bench\no_throttle.ps1') -ProcessId $p.Id | Write-Host
$sw = [Diagnostics.Stopwatch]::StartNew()
$p.WaitForExit()
$summary = "exit $($p.ExitCode) after {0:N1} s | args: {1}" -f $sw.Elapsed.TotalSeconds, ($BenchArgs -join ' ')
[IO.File]::AppendAllText($log, "$summary`n", (New-Object Text.UTF8Encoding $false))
Get-Content $log
if ((Get-Item "$log.err").Length -gt 0) { '--- stderr ---'; Get-Content "$log.err" }
