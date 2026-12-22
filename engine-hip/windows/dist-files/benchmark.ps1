# Qwen4 engine self-test & benchmark: checks the system, the server's answers (greedy facts, thinking, tool call) and
# measures output / prompt speed. Uses the running server (tray) if one answers on the port, else starts a temporary
# server itself (and stops it again). Report: run\benchmark-<date>.txt.
#   benchmark.cmd                     full run (~2-3 min with a running server)
#   benchmark.cmd -Quick              greedy speed only, 1 run each (~1 min)
#   powershell -ExecutionPolicy Bypass -File benchmark.ps1 [-Port 8085] [-Model <folder>] [-Gpu auto|<index>] [-Quick]
param([int]$Port = 0, [string]$Model = '', [string]$Gpu = '', [int]$Ctx = 131072, [switch]$Quick,
      [string]$ReportDir = '', [switch]$Pause)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
. (Join-Path $here 'qwen4-common.ps1')
$inv = [Globalization.CultureInfo]::InvariantCulture
function F([string]$fmt) { [string]::Format($inv, $fmt, [object[]]$args) }

# Reference: RX 7900 XTX in a PCIe slot (Ryzen 9 9950X3D, 128K ctx, MTP 1, engine 20c0dba), tok/s.
$ref = @{ 'greedy code' = 209; 'greedy prose' = 176; 'think code' = 182; 'think prose' = 168; 'prefill 8K' = 1700 }

$report = New-Object Collections.Generic.List[string]
function Say([string]$s = '', [string]$color = '') {
    if ($color) { Write-Host $s -ForegroundColor $color } else { Write-Host $s }
    $report.Add($s)
}
$checks = New-Object Collections.Generic.List[object]
function Check([string]$name, [string]$status, [string]$detail) {
    $checks.Add([pscustomobject]@{ Name = $name; Status = $status; Detail = $detail })
    $c = switch ($status) { 'PASS' { 'Green' } 'WARN' { 'Yellow' } default { 'Red' } }
    Say ((F '  [{0}] {1,-22} {2}' $status $name $detail)) $c
}

$tempServer = $null
$tempLog = $null
try {
    # Settings of the tray (port, model folder, GPU) when present.
    $ini = @((Join-Path $here 'run\settings.ini'), $(if ($ReportDir) { Join-Path $ReportDir 'settings.ini' })) | ? { $_ -and (Test-Path $_) } | Select-Object -First 1
    $iniVals = @{}
    if ($ini) { Get-Content $ini | ? { $_ -match '^([A-Za-z]+)=(.*)$' } | % { $iniVals[$Matches[1]] = $Matches[2].Trim() } }
    if ($Port -le 0) { $Port = if ($iniVals['Port']) { [int]$iniVals['Port'] } else { 8085 } }
    if (-not $Gpu) { $Gpu = if ($iniVals['Gpu']) { $iniVals['Gpu'] } else { 'auto' } }
    if (-not $ReportDir) { $ReportDir = Join-Path $here 'run' }

    Say ('Qwen4 engine self-test & benchmark - ' + (Get-Date -Format 'yyyy-MM-dd HH:mm'))
    $ver = Join-Path $here 'VERSION.txt'
    if (Test-Path $ver) { Say ('Package: ' + ((Get-Content $ver | Select-Object -Skip 1 -First 1) -replace '\s+', ' ')) }
    Say ''
    Say '1) System' 'Cyan'
    $os = Get-CimInstance Win32_OperatingSystem
    $cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim()
    $ramGb = [math]::Round($os.TotalVisibleMemorySize / 1MB, 1)
    Say ('  OS:  ' + $os.Caption + ' (build ' + $os.BuildNumber + ')')
    Say ('  CPU: ' + $cpu)
    Check 'RAM' $(if ($ramGb -ge 30) { 'PASS' } else { 'WARN' }) ((F '{0} GB (the server needs ~12 GB; 32 GB+ recommended)' $ramGb))
    $hipDll = "$env:WINDIR\System32\amdhip64_7.dll"
    if (Test-Path $hipDll) { Check 'HIP runtime' 'PASS' ('amdhip64_7.dll ' + (Get-Item $hipDll).VersionInfo.FileVersion) }
    else { Check 'HIP runtime' 'FAIL' 'amdhip64_7.dll missing - install a current AMD graphics driver'; throw 'stop' }

    $tray = @((Join-Path $here 'Tokenkessel.exe'), (Join-Path $here '..\tray\bin\Tokenkessel.exe')) | ? { Test-Path $_ } | Select-Object -First 1
    $devs = Get-Qwen4Gpus $tray
    $gpuName = ''
    if ($null -eq $devs) { Check 'GPU list' 'WARN' 'not available (Tokenkessel.exe missing)' }
    else {
        foreach ($d in $devs) { Say ((F '        HIP device {0}: {1}, {2}, {3:N1} GB, PCI {4}' $d.Index $d.Name $d.Arch ($d.Bytes / 1GB) $d.Pci)) }
        $sel = if ($Gpu -eq 'auto') { $devs | ? Supported | Sort-Object Bytes -Descending | Select-Object -First 1 } else { $devs | ? { "$($_.Index)" -eq $Gpu } | Select-Object -First 1 }
        if ($sel -and $sel.Supported) {
            $gpuName = $sel.Name
            Check 'GPU' 'PASS' ((F 'device {0}: {1} ({2}) - setting Gpu={3}' $sel.Index $sel.Name $sel.Arch $Gpu))
        } else {
            Check 'GPU' 'FAIL' 'no supported GPU: the engine needs gfx1100 (RX 7900 XTX/XT/GRE, PRO W7800/W7900)'; throw 'stop'
        }
        $vc = Get-CimInstance Win32_VideoController | ? { $_.Name -eq $gpuName } | Select-Object -First 1
        if ($vc) { Say ('        driver ' + $vc.DriverVersion) }
    }

    # 2) Server: the running one, else a temporary one.
    Say ''
    Say '2) Server' 'Cyan'
    $base = "http://127.0.0.1:$Port"
    $health = $null
    try { $health = Invoke-RestMethod "$base/health" -TimeoutSec 3 } catch { }
    if ($health -and $health.status -eq 'ok') {
        Say "  using the running server on port $Port (results are skewed if it is busy with other requests)"
    } else {
        $server = Join-Path $here 'qwen4_hip_server.exe'
        if (-not (Test-Path $server)) { $server = Join-Path $here '..\..\..\src\rdna3-qwen4-opt\engine\build-win\qwen4_hip_server.exe' }
        if (-not (Test-Path $server)) { Check 'server program' 'FAIL' 'qwen4_hip_server.exe not found'; throw 'stop' }
        if (Get-Process qwen4_hip_server, llama-server -ErrorAction SilentlyContinue) {
            Check 'server' 'FAIL' "another inference server runs but does not answer on port $Port - stop it or pass -Port"; throw 'stop'
        }
        if (-not $Model) { $Model = if ($iniVals['Model']) { $iniVals['Model'] } else { Join-Path $here 'models' } }
        try { $modelFile = Resolve-Qwen4Model $Model } catch { Check 'model' 'FAIL' "$_"; throw 'stop' }
        Check 'model' 'PASS' $modelFile
        $hip = Select-Qwen4Gpu $Gpu $tray
        if ($null -ne $hip) { $env:HIP_VISIBLE_DEVICES = $hip }
        $Port = 8099
        $base = "http://127.0.0.1:$Port"
        $tempLog = Join-Path ([IO.Path]::GetTempPath()) 'qwen4-benchmark-server.log'
        $sargs = @('-m', "`"$modelFile`"", '--alias', 'qwen4-35b-a3b', '-c', "$Ctx", '--kv', 'q4_0', '--mtp', '1',
                   '--draft-vocab', '49152', '--vram-margin', '1024', '--reasoning', 'on', '--reasoning-preserve',
                   '--host', '127.0.0.1', '--port', "$Port")
        Say "  starting a temporary server (port $Port, ctx $Ctx, MTP 1) ..."
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $tempServer = Start-Process -FilePath $server -ArgumentList $sargs -WorkingDirectory (Split-Path $server) -WindowStyle Hidden -PassThru `
                                    -RedirectStandardOutput $tempLog -RedirectStandardError "$tempLog.err"
        [void](Set-Qwen4NoThrottle $tempServer)
        while ($sw.Elapsed.TotalSeconds -lt 900) {
            Start-Sleep 1
            if ($tempServer.HasExited) {
                $tail = (@(Get-Content $tempLog -Tail 5 -ErrorAction SilentlyContinue) + @(Get-Content "$tempLog.err" -Tail 5 -ErrorAction SilentlyContinue)) -join ' | '
                Check 'server start' 'FAIL' ("exited with code $($tempServer.ExitCode): $tail"); throw 'stop'
            }
            try { $health = Invoke-RestMethod "$base/health" -TimeoutSec 2 } catch { $health = $null }
            if ($health -and $health.status -eq 'ok') { break }
        }
        if (-not $health) { Check 'server start' 'FAIL' 'not ready after 15 min'; throw 'stop' }
        $load = Get-Content $tempLog | ? { $_ -match 'load time' } | Select-Object -First 1
        Check 'server start' 'PASS' ((F 'ready after {0:N0} s  ({1})' $sw.Elapsed.TotalSeconds ($load -replace '^\[Qwen4Engine\]\s*', '')))
    }
    Check 'server' 'PASS' ((F 'ctx {0}, KV {1}, MTP {2}, VRAM {3:N1} / {4:N1} GB' $health.max_ctx $health.kv_type $health.mtp_draft ($health.vram_used_mib / 1024) ($health.vram_total_mib / 1024)))

    function Chat([hashtable]$body) {
        $body['model'] = 'qwen4-35b-a3b'
        $bytes = [Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Depth 10))
        Invoke-RestMethod -Uri "$base/v1/chat/completions" -Method Post -ContentType 'application/json; charset=utf-8' -Body $bytes -TimeoutSec 900
    }
    $noThink = @{ enable_thinking = $false }

    # 3) Answers
    Say ''
    Say '3) Answers (greedy)' 'Cyan'
    $facts = @(
        @{ n = 'arithmetic'; q = 'What is 17 * 23? Answer with only the number.'; re = '\b391\b' },
        @{ n = 'knowledge'; q = 'What is the capital of Australia? Answer with one word.'; re = '(?i)canberra' },
        @{ n = 'translation'; q = 'Translate "thank you very much" into German. Answer with only the translation.'; re = '(?i)dank' }   # "Danke schoen" / "Vielen Dank"
    )
    foreach ($f in $facts) {
        try {
            $r = Chat @{ messages = @(@{ role = 'user'; content = $f.q }); max_tokens = 48; temperature = 0; chat_template_kwargs = $noThink }
            $a = ("" + $r.choices[0].message.content).Trim()
            Check $f.n $(if ($a -match $f.re) { 'PASS' } else { 'FAIL' }) ('"' + ($a -replace '\s+', ' ') + '"')
        } catch { Check $f.n 'FAIL' "$_" }
    }
    try {
        $r = Chat @{ messages = @(@{ role = 'user'; content = 'What is 12 + 30? Give the final answer as a number.' }); max_tokens = 1024; temperature = 0;
                     chat_template_kwargs = @{ enable_thinking = $true } }
        $m = $r.choices[0].message
        $ok = ("" + $m.reasoning_content).Length -gt 0 -and ("" + $m.content) -match '\b42\b'
        Check 'thinking' $(if ($ok) { 'PASS' } else { 'FAIL' }) ((F 'reasoning {0} chars, answer "{1}"' ("" + $m.reasoning_content).Length (("" + $m.content).Trim() -replace '\s+', ' ')))
    } catch { Check 'thinking' 'FAIL' "$_" }
    try {
        # With a system prompt like real agents send. Batched prefill is not bit-deterministic run to run, so a borderline
        # decision can flip: one retry; passing only on the retry is a warning.
        $tool = @{ type = 'function'; function = @{ name = 'get_weather'; description = 'Get the current weather for a city';
                   parameters = @{ type = 'object'; properties = @{ city = @{ type = 'string'; description = 'City name' } }; required = @('city') } } }
        $sys = 'You are a helpful assistant with access to tools. When a tool can answer the question, call it instead of answering from memory.'
        $detail = ''
        for ($attempt = 1; $attempt -le 2; $attempt++) {
            $r = Chat @{ messages = @(@{ role = 'system'; content = $sys }, @{ role = 'user'; content = 'What is the weather in Paris right now?' });
                         tools = @($tool); max_tokens = 256; temperature = 0; chat_template_kwargs = $noThink }
            $tc = $r.choices[0].message.tool_calls
            $ok = $tc -and $tc[0].function.name -eq 'get_weather' -and $tc[0].function.arguments -match '(?i)paris'
            $detail = if ($tc) { $tc[0].function.name + ' ' + $tc[0].function.arguments } else { 'no tool call: ' + ("" + $r.choices[0].message.content).Trim() }
            if ($ok) { break }
        }
        Check 'tool call' $(if (-not $ok) { 'FAIL' } elseif ($attempt -gt 1) { 'WARN' } else { 'PASS' }) ($detail + $(if ($ok -and $attempt -gt 1) { ' (2nd attempt)' } else { '' }))
    } catch { Check 'tool call' 'FAIL' "$_" }

    # 4) Speed
    Say ''
    Say '4) Speed (768 output tokens per request; tok/s)' 'Cyan'
    $prompts = [ordered]@{
        code  = 'Write a complete, well-commented Python module implementing a thread-safe LRU cache with TTL expiry, plus pytest unit tests covering eviction, expiry and concurrency.'
        prose = 'Write a vivid, original 600-word short story about a lighthouse keeper on a remote island who discovers that the fog itself is trying to communicate.'
    }
    $profiles = [ordered]@{ greedy = @{ temperature = 0; chat_template_kwargs = $noThink } }
    if (-not $Quick) { $profiles['think'] = @{ temperature = 1.0; top_p = 0.95; top_k = 20; seed = 42; chat_template_kwargs = @{ enable_thinking = $true } } }
    $runs = if ($Quick) { 1 } else { 2 }
    [void](Chat @{ messages = @(@{ role = 'user'; content = 'Say hi.' }); max_tokens = 16; temperature = 0; chat_template_kwargs = $noThink })   # warm-up
    $speed = [ordered]@{}
    foreach ($p in $profiles.Keys) {
        foreach ($name in $prompts.Keys) {
            $vals = @()
            for ($i = 1; $i -le $runs; $i++) {
                $body = @{ messages = @(@{ role = 'user'; content = $prompts[$name] }); max_tokens = 768 }
                foreach ($k in $profiles[$p].Keys) { $body[$k] = $profiles[$p][$k] }
                $r = Chat $body
                $t = $r.timings
                $vals += [double]$t.predicted_per_second
                Say ((F '  {0,-6} {1,-5} run {2}: {3,6:N1} tok/s  ({4} tokens, MTP acceptance {5:N0} %, prompt {6:N0} tok/s)' $p $name $i $t.predicted_per_second $t.predicted_n (100 * $t.mtp_acceptance_rate) $t.prompt_per_second))
            }
            $speed["$p $name"] = ($vals | Measure-Object -Maximum).Maximum
        }
    }
    # Long prompt (~8K tokens): prompt processing speed.
    $para = 'The quick brown fox jumps over the lazy dog while the committee reviews section {0} of the annual infrastructure report in detail. '
    $sb = New-Object Text.StringBuilder
    for ($i = 1; $i -le 330; $i++) { [void]$sb.Append([string]::Format($para, $i)) }
    [void]$sb.Append("`n`nHow many numbered sections are mentioned above? Answer briefly.")
    $r = Chat @{ messages = @(@{ role = 'user'; content = $sb.ToString() }); max_tokens = 64; temperature = 0; chat_template_kwargs = $noThink }
    $t = $r.timings
    $speed['prefill 8K'] = [double]$t.prompt_per_second
    Say ((F '  long prompt: {0} tokens processed at {1:N0} tok/s ({2:N1} s), then {3:N1} tok/s output' $t.prompt_n $t.prompt_per_second ($t.prompt_n / [math]::Max(1, $t.prompt_per_second)) $t.predicted_per_second))

    # 5) Summary
    Say ''
    Say '5) Summary' 'Cyan'
    Say ((F '  {0,-14} {1,9} {2,11} {3,7}' 'test' 'measured' 'reference' 'ratio'))
    $slow = $false
    foreach ($k in $speed.Keys) {
        $ratio = $speed[$k] / $ref[$k]
        if ($ratio -lt 0.85) { $slow = $true }
        Say ((F '  {0,-14} {1,9:N1} {2,11:N0} {3,6:N0} %' $k $speed[$k] $ref[$k] (100 * $ratio))) $(if ($ratio -lt 0.85) { 'Yellow' } else { '' })
    }
    Say '  reference: RX 7900 XTX in a PCIe slot (Ryzen 9 9950X3D), 128K context, MTP 1; as Thunderbolt eGPU ~5-15 % lower.'
    if ($slow) {
        Say '  Some results are below 85 % of the reference. Typical causes: another program uses the GPU, the monitor is on the' 'Yellow'
        Say '  card, Thunderbolt eGPU, power-saving mode / Windows power throttling, an older driver, or an RX 7900 XT/GRE.' 'Yellow'
    }
    $fails = @($checks | ? Status -eq 'FAIL').Count
    $warns = @($checks | ? Status -eq 'WARN').Count
    Say ''
    if ($fails -eq 0) { Say ((F 'RESULT: engine works ({0} checks passed, {1} warnings).' ($checks.Count - $warns) $warns)) 'Green' }
    else { Say ((F 'RESULT: {0} check(s) FAILED - see above.' $fails)) 'Red' }
}
catch {
    if ("$_" -ne 'stop') { Say ('ERROR: ' + $_) 'Red' }
    Say ''
    Say 'RESULT: self-test aborted - see above.' 'Red'
}
finally {
    if ($tempServer -and -not $tempServer.HasExited) { Stop-Process -Id $tempServer.Id -Force; Say '(temporary server stopped)' }
    try {
        New-Item -ItemType Directory -Force $ReportDir | Out-Null
        $file = Join-Path $ReportDir ('benchmark-' + (Get-Date -Format 'yyyyMMdd-HHmm') + '.txt')
        [IO.File]::WriteAllLines($file, $report)
        Write-Host "Report: $file"
    } catch { Write-Host "Report not saved: $_" }
    if ($Pause) { Write-Host ''; Read-Host 'Press Enter to close' | Out-Null }
}
