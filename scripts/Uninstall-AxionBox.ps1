#Requires -Version 5.1
# Uninstall-AxionBox.ps1 - Safe, idempotent cleanup for this AxionBox checkout.
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch]$RemoveUserData,
    [switch]$RemovePowerPolicyStage,
    [switch]$RemoveGitHooks
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch {}
$prevWhatIf = $WhatIfPreference
$WhatIfPreference = $false
try { Import-Module CimCmdlets, ScheduledTasks -ErrorAction SilentlyContinue } finally { $WhatIfPreference = $prevWhatIf }

$repoRoot = (Split-Path -Parent $PSScriptRoot).TrimEnd('\')
$repoPrefix = $repoRoot.ToLowerInvariant() + '\'
$principal = [Security.Principal.WindowsPrincipal]([Security.Principal.WindowsIdentity]::GetCurrent())
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

Write-Host "AxionBox Uninstall ($repoRoot)" -ForegroundColor Cyan
if ($WhatIfPreference) {
    Write-Host "  [Dry-Run] No system changes will be made." -ForegroundColor DarkGray
}

# 1) Stop only processes belonging to this checkout
$targetNames = @('ImeHudWinUi.exe', 'axionbox-bg.exe', 'CursorSizeHost.exe', 'AutoHotkey64.exe', 'AutoHotkey32.exe', 'axionbox-cli.exe')
try {
    $procs = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -in $targetNames -and $_.ProcessId -ne $PID
    })
    foreach ($p in $procs) {
        $exePath = if ($p.ExecutablePath) { [string]$p.ExecutablePath } else { '' }
        $cmdLine = if ($p.CommandLine) { [string]$p.CommandLine } else { '' }
        $owned = $false
        if ($p.Name -in @('AutoHotkey64.exe', 'AutoHotkey32.exe')) {
            $owned = $cmdLine.ToLowerInvariant().Contains((Join-Path $repoRoot 'ahk\main.ahk').ToLowerInvariant())
        } elseif ($exePath) {
            $owned = $exePath.ToLowerInvariant().StartsWith($repoPrefix, [StringComparison]::Ordinal)
        }
        if ($owned -and $PSCmdlet.ShouldProcess("$($p.Name) (PID $($p.ProcessId))", 'Stop repo-owned process')) {
            try {
                Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop
                Write-Host "[OK] Stopped $($p.Name) (PID $($p.ProcessId))" -ForegroundColor Green
            } catch {
                Write-Host "[WARN] Could not stop $($p.Name) (PID $($p.ProcessId)): $($_.Exception.Message)" -ForegroundColor Yellow
            }
        }
    }
} catch {
    Write-Host "[WARN] Process inspection skipped: $($_.Exception.Message)" -ForegroundColor Yellow
}

# 2) Unregister AxionBox scheduled tasks
$userTasks = @('AxionBox-Watchdog', 'AxionBox-RgbAmbient')
$elevatedTasks = @('AxionBox-PowerPolicy', 'AxionBox-PowerPolicy-Updater')
foreach ($taskName in $userTasks) {
    $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if ($task -and $PSCmdlet.ShouldProcess("ScheduledTask:$taskName", 'Unregister')) {
        try {
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
            Write-Host "[OK] Removed scheduled task: $taskName" -ForegroundColor Green
        } catch {
            Write-Host "[WARN] Could not remove task ${taskName}: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}
foreach ($taskName in $elevatedTasks) {
    $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if (-not $task) { continue }
    if (-not $isAdmin) {
        Write-Host "[WARN] Elevated task '$taskName' exists; rerun in an Administrator terminal to remove it." -ForegroundColor Yellow
        continue
    }
    if ($PSCmdlet.ShouldProcess("ScheduledTask:$taskName", 'Unregister')) {
        try {
            Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
            Write-Host "[OK] Removed elevated scheduled task: $taskName" -ForegroundColor Green
        } catch {
            Write-Host "[WARN] Could not remove elevated task ${taskName}: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}

# 3) Remove Startup shortcuts
$startupDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup'
foreach ($lnkName in @('AxionBox.lnk', 'Lat3ncy Toolbox.lnk')) {
    $lnkPath = Join-Path $startupDir $lnkName
    if ((Test-Path -LiteralPath $lnkPath -PathType Leaf) -and $PSCmdlet.ShouldProcess($lnkPath, 'Remove Startup shortcut')) {
        Remove-Item -LiteralPath $lnkPath -Force -ErrorAction SilentlyContinue
        Write-Host "[OK] Removed Startup shortcut: $lnkName" -ForegroundColor Green
    }
}

# 4) Remove HKCU native Toast AUMID registration
$aumidKey = 'HKCU:\Software\Classes\AppUserModelId\AxionBox'
if ((Test-Path -LiteralPath $aumidKey) -and $PSCmdlet.ShouldProcess($aumidKey, 'Remove Toast AUMID registry key')) {
    Remove-Item -LiteralPath $aumidKey -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "[OK] Removed Toast AUMID: AxionBox" -ForegroundColor Green
}

# 5) Optional elevated PowerPolicy Program Files stage cleanup
$stageDir = Join-Path $env:ProgramFiles 'AxionBox\PowerPolicy'
if ($RemovePowerPolicyStage -and (Test-Path -LiteralPath $stageDir)) {
    if (-not $isAdmin) {
        Write-Host "[WARN] Rerun as Administrator with -RemovePowerPolicyStage to remove $stageDir" -ForegroundColor Yellow
    } elseif ($PSCmdlet.ShouldProcess($stageDir, 'Remove staged PowerPolicy binaries')) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
        $parentDir = Split-Path -Parent $stageDir
        if ((Test-Path -LiteralPath $parentDir) -and @(Get-ChildItem -LiteralPath $parentDir -Force -ErrorAction SilentlyContinue).Count -eq 0) {
            Remove-Item -LiteralPath $parentDir -Force -ErrorAction SilentlyContinue
        }
        Write-Host "[OK] Removed staged PowerPolicy directory: $stageDir" -ForegroundColor Green
    }
}

# 6) Optional user data removal (preserved by default so credentials/configs are never lost accidentally)
$userDataDir = Join-Path $env:LOCALAPPDATA 'axionbox'
if ($RemoveUserData) {
    if ((Test-Path -LiteralPath $userDataDir) -and $PSCmdlet.ShouldProcess($userDataDir, 'Remove user data, caches, logs, and credentials')) {
        Remove-Item -LiteralPath $userDataDir -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[OK] Removed user data directory: $userDataDir" -ForegroundColor Green
    }
} else {
    Write-Host "[INFO] Preserved user data directory: $userDataDir (pass -RemoveUserData to delete)" -ForegroundColor DarkGray
}

# 7) Optional repo-local git hooksPath cleanup
if ($RemoveGitHooks -and (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    try {
        $hooksPath = (& git.exe -C $repoRoot config --local --get core.hooksPath 2>$null)
        if ($LASTEXITCODE -eq 0 -and [string]$hooksPath -eq '.githooks') {
            if ($PSCmdlet.ShouldProcess("$repoRoot/.git/config core.hooksPath", 'Unset')) {
                & git.exe -C $repoRoot config --local --unset core.hooksPath 2>$null
                Write-Host "[OK] Unset repo-local core.hooksPath" -ForegroundColor Green
            }
        }
    } catch {}
}

Write-Host "AxionBox uninstall complete." -ForegroundColor Cyan
exit 0
