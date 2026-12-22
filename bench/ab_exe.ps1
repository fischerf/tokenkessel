# A/B two server executables with bench_server.py (code + prose, 768 tok) and optionally the xtx workloads.
#   powershell -ExecutionPolicy Bypass -File bench\ab_exe.ps1 -Exes 'prod=dist\tokenkessel\qwen4_hip_server.exe,new=src\rdna3-qwen4-opt\engine\build-win\qwen4_hip_server.exe' -Out ab-x [-Mtp 1] [-Profiles 'greedy,think'] [-Runs 2] [-Xtx -XtxWorkloads <AMD-XTX-Qwen4-Engine>\bench\workloads]
param([string]$Exes, [string]$Out = 'ab-exe', [string]$Mtp = '1', [int]$Ctx = 131072, [string]$Profiles = 'greedy,think',
      [int]$Runs = 2, [switch]$Xtx, [int]$Rounds = 1,
      [string]$XtxWorkloads = (Join-Path (Split-Path $PSScriptRoot -Parent) 'archive\AMD-XTX-Qwen4-Engine\bench\workloads'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$outDir = Join-Path $root "logs\win-engine\$Out"
New-Item -ItemType Directory -Force $outDir | Out-Null
for ($r = 1; $r -le $Rounds; $r++) {
  foreach ($e in ($Exes -split ',')) {
    $name, $exe = $e.Split('=')
    if (-not [IO.Path]::IsPathRooted($exe)) { $exe = Join-Path $root $exe }
    & (Join-Path $root 'engine-hip\windows\start-engine-server.ps1') -Mtp $Mtp -Port 8086 -Ctx $Ctx -ServerExe $exe
    $ok = $false
    for ($i = 0; $i -lt 300; $i++) {
        Start-Sleep -Seconds 1
        try { if ((Invoke-WebRequest -UseBasicParsing -TimeoutSec 2 http://127.0.0.1:8086/health).StatusCode -eq 200) { $ok = $true; break } } catch {}
        if (-not (Get-Process qwen4_hip_server -ErrorAction SilentlyContinue)) { break }
    }
    if (-not $ok) { Write-Host "server $name never healthy"; Get-Process qwen4_hip_server -ErrorAction SilentlyContinue | Stop-Process -Force; continue }
    foreach ($p in ($Profiles -split ',')) {
        & python -I (Join-Path $root 'bench\bench_server.py') 8086 "$name-$p" $Runs $p 2>&1 | Tee-Object -Append -FilePath (Join-Path $outDir "$name-$p.txt")
    }
    if ($Xtx) {
        & python -I (Join-Path $root 'bench\xtx_workloads.py') 8086 "$name" $XtxWorkloads `
            'qwen-toolcall,qwen-patch,qwen-memory' 5 (Join-Path $outDir "$name-xtx.jsonl") 2>&1 | Tee-Object -Append -FilePath (Join-Path $outDir "$name-xtx.txt")
    }
    Get-Process qwen4_hip_server -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 3
    Copy-Item (Join-Path $root 'logs\win-engine\server-8086.log.err') (Join-Path $outDir "$name-r$r.server.err") -ErrorAction SilentlyContinue
  }
}
