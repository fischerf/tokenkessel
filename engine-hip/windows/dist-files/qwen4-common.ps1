# Shared helpers for the console launchers (dot-sourced): model folder -> GGUF file, GPU selection.
# Same rules as the tray app (Tokenkessel.cs: ModelPath, GpuProbe).

# Model may be a folder (searched up to 3 levels deep, shallowest first) or a GGUF file. Split models resolve to
# shard 1 ("-00001-of-0000N.gguf"); mmproj-* (vision projector) and mtp-* (standalone MTP heads) are skipped.
function Resolve-Qwen4Model([string]$Path) {
    $Path = $Path.Trim().Trim('"')
    $shard = '-(\d{5})-of-(\d{5})\.gguf$'
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        if ($Path -match $shard -and $Matches[1] -ne '00001') {
            $first = $Path -replace $shard, "-00001-of-$($Matches[2]).gguf"
            if (Test-Path -LiteralPath $first -PathType Leaf) { return $first }
        }
        return $Path
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "Model folder/file not found: $Path" }
    $level = @($Path)
    for ($depth = 0; $depth -le 3 -and $level.Count -gt 0; $depth++) {
        $found = @(); $next = @()
        foreach ($d in $level) {
            $found += @(Get-ChildItem -LiteralPath $d -Filter *.gguf -File -ErrorAction SilentlyContinue | Where-Object {
                $n = $_.Name.ToLowerInvariant()
                -not ($n.StartsWith('mmproj') -or $n.StartsWith('mtp-')) -and (-not ($n -match $shard) -or $Matches[1] -eq '00001')
            } | ForEach-Object FullName)
            $next += @(Get-ChildItem -LiteralPath $d -Directory -ErrorAction SilentlyContinue | ForEach-Object FullName)
        }
        if ($found.Count -gt 0) {
            $found = @($found | Sort-Object)
            if ($found.Count -gt 1) { Write-Warning "$($found.Count) models in $Path, using $($found[0]) (choose a subfolder to pick another)" }
            return $found[0]
        }
        $level = @($next | Sort-Object)
    }
    throw "No GGUF model file in $Path"
}

# Default model for the development scripts in a source checkout (<Root> = repository root): $env:QWEN4_MODEL (folder
# or GGUF file), else Model= from the packaged tray's settings (dist\tokenkessel\run\settings.ini), else <Root>\models.
# Returns the resolved shard-1 GGUF file.
function Get-Qwen4DefaultModel([string]$Root) {
    $m = $env:QWEN4_MODEL
    if (-not $m) {
        $ini = @('tokenkessel', 'qwen4-engine') | % { Join-Path $Root "dist\$_\run\settings.ini" } | ? { Test-Path $_ } | Select-Object -First 1   # qwen4-engine: package folder before the rename
        if ($ini) { $line = Get-Content $ini | ? { $_ -like 'Model=*' } | Select-Object -First 1; if ($line) { $m = $line.Substring(6).Trim() } }
    }
    if (-not $m) { $m = Join-Path $Root 'models' }
    try { return Resolve-Qwen4Model $m }
    catch { throw "$_  (pass -Model <folder or file> or set `$env:QWEN4_MODEL)" }
}

# Vision projector of a model (like the tray): mmproj-*.gguf in the model's folder or up to two folders above it; a
# folder above only counts if its name (without "-GGUF") is part of the model file name, so that a projector of
# another model in e.g. Downloads\ is never used. F16 first, then BF16, others, F32. $null = none.
function Find-Qwen4Mmproj([string]$ModelFile) {
    $stem = [IO.Path]::GetFileNameWithoutExtension($ModelFile).ToLowerInvariant()
    $d = Split-Path $ModelFile -Parent
    for ($up = 0; $up -le 2 -and $d; $up++) {
        $ok = $true
        if ($up -gt 0) {
            $n = (Split-Path $d -Leaf).ToLowerInvariant()
            if ($n.EndsWith('-gguf')) { $n = $n.Substring(0, $n.Length - 5) }
            $ok = $n.Length -ge 4 -and $stem.Contains($n)
        }
        if ($ok) {
            $f = Get-ChildItem $d -Filter 'mmproj*.gguf' -File -ErrorAction SilentlyContinue |
                 Sort-Object { $l = $_.Name.ToLowerInvariant(); if ($l.Contains('-f16')) { 0 } elseif ($l.Contains('-bf16')) { 1 } elseif ($l.Contains('f32')) { 3 } else { 2 } }, Name |
                 Select-Object -First 1
            if ($f) { return $f.FullName }
        }
        $d = Split-Path $d -Parent
    }
    return $null
}

# Tokenkessel.exe used as GPU-list helper in a source checkout: the packaged one, else the development build.
function Get-TrayExe([string]$Root) {
    @((Join-Path $Root 'dist\tokenkessel\Tokenkessel.exe'), (Join-Path $Root 'engine-hip\windows\tray\bin\Tokenkessel.exe')) |
        ? { Test-Path $_ } | Select-Object -First 1
}

# Lists the HIP devices via "Tokenkessel.exe --list-gpus" (a child process; the launcher itself never loads HIP).
# Returns objects Index/Bytes/Pci/Arch/Name/Supported, or $null if the tray exe is missing or the probe failed.
# The engine is built for gfx1100 only (RX 7900 XTX/XT/GRE, PRO W7800/W7900); an empty Arch (unknown) is allowed.
function Get-Qwen4Gpus([string]$TrayExe) {
    if (-not $TrayExe -or -not (Test-Path -LiteralPath $TrayExe)) { return $null }
    $out = [IO.Path]::GetTempFileName()
    $saved = $env:HIP_VISIBLE_DEVICES
    try {
        Remove-Item Env:HIP_VISIBLE_DEVICES -ErrorAction SilentlyContinue   # list every device (unfiltered indices)
        $p = Start-Process -FilePath $TrayExe -ArgumentList '--list-gpus' -NoNewWindow -Wait -PassThru -RedirectStandardOutput $out
        if ($p.ExitCode -ne 0) { return $null }
        return @(Get-Content -LiteralPath $out | Where-Object { $_ -match '^\d+\t' } | ForEach-Object {
            $f = $_ -split "`t", 5
            [pscustomobject]@{ Index = [int]$f[0]; Bytes = [int64]$f[1]; Pci = $f[2]; Arch = $f[3]; Name = $f[4]
                               Supported = (-not $f[3]) -or $f[3].StartsWith('gfx1100') }
        })
    } catch { return $null }
    finally {
        if ($null -ne $saved) { $env:HIP_VISIBLE_DEVICES = $saved }
        Remove-Item -LiteralPath $out -ErrorAction SilentlyContinue
    }
}

# Opt a process out of Windows power throttling (EcoQoS; otherwise background inference can drop to 10-30 tok/s)
# and raise its priority.
function Set-Qwen4NoThrottle([Diagnostics.Process]$Process) {
    Add-Type -Namespace Qwen4Common -Name Native -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct PPTS { public uint Version; public uint ControlMask; public uint StateMask; }
[DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
[DllImport("kernel32.dll", SetLastError=true)] public static extern bool SetProcessInformation(IntPtr h, int cls, ref PPTS info, uint size);
[DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
'@ -ErrorAction SilentlyContinue
    $h = [Qwen4Common.Native]::OpenProcess(0x0200, $false, $Process.Id)   # PROCESS_SET_INFORMATION
    $s = New-Object Qwen4Common.Native+PPTS; $s.Version = 1; $s.ControlMask = 5; $s.StateMask = 0
    $ok = [Qwen4Common.Native]::SetProcessInformation($h, 4, [ref]$s, [uint32][Runtime.InteropServices.Marshal]::SizeOf($s))
    [void][Qwen4Common.Native]::CloseHandle($h)
    try { $Process.PriorityClass = 'High' } catch { }
    return $ok
}

# Gpu = 'auto' (supported AMD GPU with the most memory) or a HIP device index. Returns the index to put into
# HIP_VISIBLE_DEVICES, or $null = leave the environment alone (probe unavailable and Gpu = auto).
function Select-Qwen4Gpu([string]$Gpu, [string]$TrayExe) {
    if (-not $Gpu) { $Gpu = 'auto' }
    $devs = Get-Qwen4Gpus $TrayExe
    if ($null -eq $devs) {
        if ($Gpu -eq 'auto') { Write-Warning 'GPU list unavailable (Tokenkessel.exe not found); HIP_VISIBLE_DEVICES unchanged'; return $null }
        return $Gpu
    }
    if ($devs.Count -eq 0) { throw 'No AMD GPU found (eGPU not plugged in or AMD driver missing).' }
    $all = ($devs | ForEach-Object { "$($_.Index): $($_.Name) ($($_.Arch))" }) -join '; '
    $dev = if ($Gpu -eq 'auto') { $devs | Where-Object Supported | Sort-Object Bytes -Descending | Select-Object -First 1 }
           else { $devs | Where-Object { "$($_.Index)" -eq $Gpu.Trim() } | Select-Object -First 1 }
    if (-not $dev -and $Gpu -eq 'auto') { throw "No supported GPU (gfx1100: RX 7900 XTX/XT/GRE, PRO W7800/W7900) found. Available: $all" }
    if (-not $dev) { throw "GPU $Gpu not found. Available: $all" }
    if (-not $dev.Supported) { throw "GPU $($dev.Index): $($dev.Name) ($($dev.Arch)) is not supported - the engine needs gfx1100." }
    Write-Host ("GPU: HIP device {0} = {1} ({2}, {3:N1} GB) -> HIP_VISIBLE_DEVICES={0}" -f $dev.Index, $dev.Name, $dev.Arch, ($dev.Bytes / 1GB))
    return "$($dev.Index)"
}
