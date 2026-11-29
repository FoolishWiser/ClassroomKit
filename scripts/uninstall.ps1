<#
.SYNOPSIS
  卸载 ClassroomKit（需要管理员）。
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\ClassroomKit",
    [switch]$RemoveData,
    [switch]$RestorePeerLimit
)

$ErrorActionPreference = "Continue"
$dataDir = Join-Path $env:ProgramData "ClassroomKit"
$agent = Join-Path $InstallDir "ClassroomKit.Agent.exe"
$failures = New-Object System.Collections.Generic.List[string]

function Fail([string]$message) {
    $failures.Add($message) | Out-Null
    Write-Host "  [失败] $message" -ForegroundColor Red
}

Write-Host "==> 关闭热点" -ForegroundColor Cyan
if (Test-Path $agent) { & $agent --off | Out-Null }

Write-Host "==> 停止守护进程" -ForegroundColor Cyan
Get-Process ClassroomKit.Agent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600

Write-Host "==> 删除自启任务" -ForegroundColor Cyan
foreach ($task in @("ClassroomKit-Agent", "ClassroomKit-Service")) {
    & schtasks.exe /Query /TN $task *> $null
    if ($LASTEXITCODE -eq 0) {
        & schtasks.exe /Delete /TN $task /F *> $null
        if ($LASTEXITCODE -ne 0) { Fail "删除计划任务 $task 失败（退出码 $LASTEXITCODE）" }
        else { Write-Host "  已删除计划任务 $task" }
    } else {
        Write-Host "  计划任务 $task 不存在，跳过"
    }
}

Write-Host "==> 停止并删除护航服务" -ForegroundColor Cyan
& sc.exe query ClassroomKit-Service *> $null
if ($LASTEXITCODE -eq 0) {
    & sc.exe stop ClassroomKit-Service *> $null
    $stopCode = $LASTEXITCODE
    if ($stopCode -ne 0 -and $stopCode -ne 1062) { Fail "停止护航服务失败（退出码 $stopCode）" }
    Start-Sleep -Seconds 1
    & sc.exe delete ClassroomKit-Service *> $null
    $deleteCode = $LASTEXITCODE
    if ($deleteCode -ne 0 -and $deleteCode -ne 1060) { Fail "删除护航服务失败（退出码 $deleteCode）" }
    else { Write-Host "  已删除护航服务" }
} else {
    Write-Host "  护航服务不存在，跳过"
}

if ($RestorePeerLimit) {
    Write-Host "==> 恢复默认设备数上限" -ForegroundColor Cyan
    & reg.exe delete "HKLM\SYSTEM\CurrentControlSet\Services\icssvc\Settings" /v WifiMaxPeers /f *> $null
    & sc.exe stop icssvc *> $null
    Start-Sleep -Seconds 1
    & sc.exe start icssvc *> $null
}

Write-Host "==> 删除程序目录" -ForegroundColor Cyan
if (Test-Path $InstallDir) {
    try { Remove-Item $InstallDir -Recurse -Force -ErrorAction Stop }
    catch { Fail "删除程序目录失败：$($_.Exception.Message)" }
}

if ($RemoveData) {
    Write-Host "==> 删除配置与日志" -ForegroundColor Cyan
    if (Test-Path $dataDir) {
        try { Remove-Item $dataDir -Recurse -Force -ErrorAction Stop }
        catch { Fail "删除配置与日志失败：$($_.Exception.Message)" }
    }
}

if ($failures.Count -gt 0) {
    Write-Host "卸载未完成，以下项目失败：" -ForegroundColor Red
    foreach ($item in $failures) { Write-Host "  - $item" -ForegroundColor Red }
    exit 1
}

Write-Host "卸载完成（热点本身是系统功能，不受影响）" -ForegroundColor Green
