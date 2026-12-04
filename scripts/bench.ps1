<#
  Resident footprint benchmark: start --tray, sample N seconds, write JSON.
  Usage:
    powershell -File scripts/bench.ps1 [-Exe path] [-Seconds 45] [-WarmupSeconds 10] [-Out dist/bench.json] [-StopExisting]

  -StopExisting is required when the port is already in use: the script then asks
  that running instance to exit through /api/action (never kills by process name).
  By default it refuses to touch an instance it did not start.
#>
param(
    [string]$Exe = "",
    [int]$Seconds = 45,
    [int]$WarmupSeconds = 10,
    [string]$Out = "dist/bench.json",
    [switch]$StopExisting
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Exe)) {
    $Exe = Join-Path $root "src/ClassroomKit.Agent/bin/Release/net8.0-windows10.0.19041.0/ClassroomKit.Agent.exe"
}
if (-not (Test-Path $Exe)) { throw "exe not found (build first): $Exe" }

$cfgPath = Join-Path $env:ProgramData "ClassroomKit\config.json"
$token = $null
$port = 36037
if (Test-Path $cfgPath) {
    try {
        $cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
        if ($cfg.token) { $token = $cfg.token }
        if ($cfg.port -and $cfg.port -ge 1024 -and $cfg.port -le 65535) { $port = [int]$cfg.port }
    } catch { }
}

function Test-PortOpen {
    try {
        $client = New-Object System.Net.Sockets.TcpClient
        $iar = $client.BeginConnect("127.0.0.1", $port, $null, $null)
        $open = $iar.AsyncWaitHandle.WaitOne(200)
        if ($open) { $client.EndConnect($iar) }
        $client.Close()
        return $open
    } catch { return $false }
}

function Invoke-ExitApi {
    if (-not $token) { return $false }
    try {
        $headers = @{ "X-Token" = $token }
        Invoke-RestMethod -Uri ("http://127.0.0.1:{0}/api/action" -f $port) -Method Post -Headers $headers -ContentType "application/json" -Body '{"action":"exit"}' -TimeoutSec 5 | Out-Null
        return $true
    } catch { return $false }
}

function Stop-OwnProcess($proc) {
    if ($null -eq $proc) { return }
    try {
        if ($proc.HasExited) { return }
        $null = Invoke-ExitApi
        for ($i = 0; $i -lt 20 -and -not $proc.HasExited; $i++) {
            Start-Sleep -Milliseconds 500
            try { $proc.Refresh() } catch { break }
        }
        if (-not $proc.HasExited) { $proc.Kill() }
    } catch { }
}

# Refuse by default when the port is already in use: never stop a daemon the teacher relies on.
if (Test-PortOpen) {
    if (-not $StopExisting) {
        $msg = "port {0} already in use: another ClassroomKit.Agent is running. Stop it first, or re-run with -StopExisting to ask that instance to exit."
        throw ($msg -f $port)
    }
    if (-not (Invoke-ExitApi)) { throw ("port {0} is in use but the exit API rejected the token" -f $port) }
    for ($i = 0; $i -lt 20 -and (Test-PortOpen); $i++) { Start-Sleep -Milliseconds 500 }
    if (Test-PortOpen) { throw ("port {0} still busy after exit request" -f $port) }
}

function Stat($values) {
    if ($null -eq $values -or @($values).Count -eq 0) { return $null }
    $sorted = @($values | Sort-Object)
    $mid = [math]::Floor($sorted.Count / 2)
    $median = if ($sorted.Count % 2 -eq 1) { $sorted[$mid] } else { ($sorted[$mid - 1] + $sorted[$mid]) / 2 }
    [pscustomobject]@{
        median = [int64]$median
        mean   = [int64](($sorted | Measure-Object -Average).Average)
        max    = [int64]$sorted[-1]
        min    = [int64]$sorted[0]
    }
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$proc = Start-Process -FilePath $Exe -ArgumentList "--tray" -PassThru
$portReadyMs = $null
while ($sw.Elapsed.TotalSeconds -lt 30) {
    if (Test-PortOpen) { $portReadyMs = [int]$sw.ElapsedMilliseconds; break }
    if ($proc.HasExited) { throw "process exited early, ExitCode=$($proc.ExitCode)" }
    Start-Sleep -Milliseconds 50
}
if ($null -eq $portReadyMs) { throw ("port {0} did not open within 30s" -f $port) }

if ($WarmupSeconds -gt 0) { Start-Sleep -Seconds $WarmupSeconds }

$cpuStart = $null
try { $cpuStart = $proc.TotalProcessorTime } catch { }
$t0 = [System.Diagnostics.Stopwatch]::StartNew()
$samples = New-Object System.Collections.ArrayList
while ($t0.Elapsed.TotalSeconds -lt $Seconds) {
    Start-Sleep -Milliseconds 1000
    try { $proc.Refresh() } catch { break }
    if ($proc.HasExited) { break }
    $null = $samples.Add([pscustomobject]@{
        t          = [math]::Round($t0.Elapsed.TotalSeconds, 1)
        workingSet = [int64]$proc.WorkingSet64
        private    = [int64]$proc.PrivateMemorySize64
        threads    = [int]$proc.Threads.Count
        handles    = [int]$proc.HandleCount
    })
}
$elapsed = $t0.Elapsed.TotalSeconds
$cpuPct = $null
if ($null -ne $cpuStart) {
    try {
        $cpuEnd = $proc.TotalProcessorTime
        if ($elapsed -gt 0) { $cpuPct = [math]::Round(($cpuEnd - $cpuStart).TotalSeconds / $elapsed * 100, 2) }
    } catch {
        # Process exited during sampling: keep the other metrics, record CPU as null.
    }
}

Stop-OwnProcess $proc
if (Test-PortOpen) { Write-Warning ("port {0} still busy after stop" -f $port) }

$wsStat = Stat ($samples | ForEach-Object { $_.workingSet })
$pvStat = Stat ($samples | ForEach-Object { $_.private })
$thStat = Stat ($samples | ForEach-Object { $_.threads })

$vi = (Get-Item $Exe).VersionInfo
$hash = (Get-FileHash -Path $Exe -Algorithm SHA256).Hash
$result = [pscustomobject]@{
    when         = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    exe          = $Exe
    exeSha256    = $hash
    version      = $vi.ProductVersion
    fileVersion  = $vi.FileVersion
    seconds      = $Seconds
    warmupSeconds = $WarmupSeconds
    port         = $port
    portReadyMs  = $portReadyMs
    cpuPercent   = $cpuPct
    workingSet   = $wsStat
    private      = $pvStat
    threads      = $thStat.median
    handles      = (Stat ($samples | ForEach-Object { $_.handles })).median
    samples      = $samples.Count
}

$outPath = if ([System.IO.Path]::IsPathRooted($Out)) { $Out } else { Join-Path $root $Out }
$dir = Split-Path -Parent $outPath
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
# Windows PowerShell 5.1 writes a BOM with Set-Content -Encoding UTF8; write BOM-less UTF-8 instead.
$json = $result | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($outPath, $json, (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "== ClassroomKit bench =="
Write-Host ("version     : {0} (sha256 {1})" -f $result.version, $hash.Substring(0, 12))
Write-Host ("port ready  : {0} ms" -f $result.portReadyMs)
$cpuText = if ($null -eq $result.cpuPercent) { "n/a" } else { "$($result.cpuPercent) %" }
Write-Host ("idle cpu    : {0} ({1}s mean)" -f $cpuText, $Seconds)
Write-Host ("workingset  : median {0:N1} MiB / max {1:N1} MiB" -f ($wsStat.median / 1MB), ($wsStat.max / 1MB))
Write-Host ("private     : median {0:N1} MiB" -f ($pvStat.median / 1MB))
Write-Host ("threads/handles : {0} / {1}" -f $result.threads, $result.handles)
Write-Host ("samples     : {0} -> {1}" -f $result.samples, $outPath)
