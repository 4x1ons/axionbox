# Install-AxionBox.ps1 - Secure task installer for AxionBox (.NET 10)
# Must be run from an Administrator PowerShell prompt (Windows requires elevation
# to register AtLogOn triggers and remove elevated/AtLogOn legacy Theme-* tasks).
# Note: AxionBox-Watchdog itself is still registered with RunLevel Limited.
#
# 1. Registers AxionBox-Watchdog -> out\axionbox-bg.exe watchdog (0 VBS shims, real exit codes)
# 2. Removes obsolete 5 Theme-* scheduled tasks (now handled in-process by ThemeHostedService in ImeHudWinUi)
# 3. With -InstallElevatedPowerPolicy: stages PowerPolicyHost.exe into
#    %ProgramFiles%\AxionBox\PowerPolicy\ (admin-only write ACL) to permanently eliminate S01 UAC bypass.
param(
    [switch]$InstallElevatedPowerPolicy,
    [switch]$InstallNativeRgbAmbient,
    [switch]$SyncPowerPolicyOnly,
    [switch]$KeepLegacyThemeTasks
)

$ErrorActionPreference = 'Stop'

$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Install-AxionBox.ps1 must be run from an Administrator PowerShell prompt (registering AtLogOn tasks and removing Theme-Apply-Now/Theme-Apply-Cursors require elevation)."
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $repoRoot 'out'
$bgExe = Join-Path $outDir 'axionbox-bg.exe'
$userAccount = [Security.Principal.WindowsIdentity]::GetCurrent().Name
if ([string]::IsNullOrWhiteSpace($userAccount)) { $userAccount = "$env:USERDOMAIN\$env:USERNAME" }

if (-not (Test-Path -LiteralPath $bgExe -PathType Leaf)) {
    throw "Missing $bgExe. Run .\scripts\Build-AxionBox.ps1 first."
}

# Ensure out\ and tools\ime-hud-winui\out\ run at Medium IL (not inherited Low IL from repo)
foreach ($binDir in @($outDir, (Join-Path $repoRoot 'tools\ime-hud-winui\out'))) {
    if (Test-Path -LiteralPath $binDir -PathType Container) {
        & icacls.exe $binDir /setintegritylevel '(OI)(CI)M' /T /C /Q 2>$null | Out-Null
    }
}

# 1) Watchdog task (Limited / current user, windowless WinExe, zero VBS)
if (-not $SyncPowerPolicyOnly) {
    $watchdogAction = New-ScheduledTaskAction -Execute $bgExe -Argument 'watchdog' -WorkingDirectory $repoRoot
    $watchdogLogon = New-ScheduledTaskTrigger -AtLogOn
    $watchdogRepeat = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
    $watchdogSettings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -MultipleInstances IgnoreNew -StartWhenAvailable
    $watchdogPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName 'AxionBox-Watchdog' -Action $watchdogAction -Trigger @($watchdogLogon, $watchdogRepeat) -Settings $watchdogSettings -Principal $watchdogPrincipal -Description 'AxionBox .NET 10 Watchdog (windowless)' -Force -ErrorAction Stop | Out-Null
    Write-Host "[OK] Registered AxionBox-Watchdog (Limited) -> $bgExe watchdog" -ForegroundColor Green
}

# 2) Clean up obsolete 5 Theme scheduled tasks (replaced by ThemeHostedService inside ImeHudWinUi) and legacy pre-AxionBox task names
if (-not $KeepLegacyThemeTasks -and -not $SyncPowerPolicyOnly) {
    foreach ($legacy in @('Theme-Light', 'Theme-Dark', 'Theme-Schedule-Update', 'Theme-Apply-Now', 'Theme-Apply-Cursors', 'Lat3ncyToolbox-Watchdog', 'Lat3ncyToolbox-PowerPolicy-Updater', 'PowerPolicy', 'RGB-Ambient')) {
        $existing = Get-ScheduledTask -TaskName $legacy -ErrorAction SilentlyContinue
        if ($existing) {
            Unregister-ScheduledTask -TaskName $legacy -Confirm:$false -ErrorAction Stop
            Write-Host "[OK] Removed obsolete task: $legacy" -ForegroundColor Yellow
        }
    }
}

# 3) Elevated PowerPolicyHost staged in admin-protected %ProgramFiles%
if ($InstallElevatedPowerPolicy) {
    $powerBuildDir = Join-Path $outDir 'power-policy'
    $powerExeSrc = Join-Path $powerBuildDir 'PowerPolicyHost.exe'
    if (-not (Test-Path -LiteralPath $powerExeSrc -PathType Leaf)) {
        throw "Missing $powerExeSrc. Run .\scripts\Build-AxionBox.ps1 first."
    }

    $stageDir = Join-Path $env:ProgramFiles 'AxionBox\PowerPolicy'
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    # Stop running PowerPolicyHost gracefully first, wait for exit, then force-stop if still holding DLL handles
    $localAppDataDir = Join-Path $env:LOCALAPPDATA 'axionbox'
    $stopFile = Join-Path $localAppDataDir 'power-policy.stop'
    try {
        New-Item -ItemType Directory -Path $localAppDataDir -Force | Out-Null
        [System.IO.File]::WriteAllText($stopFile, 'stop', [System.Text.Encoding]::UTF8)
    } catch {}

    Stop-ScheduledTask -TaskName 'AxionBox-PowerPolicy' -ErrorAction SilentlyContinue

    $remaining = @()
    for ($i = 0; $i -lt 25; $i++) {
        $remaining = @(Get-Process -Name 'PowerPolicyHost' -ErrorAction SilentlyContinue)
        if ($remaining.Count -eq 0) { break }
        Start-Sleep -Milliseconds 200
    }

    if ($remaining.Count -gt 0) {
        foreach ($proc in $remaining) {
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        }
        for ($i = 0; $i -lt 15; $i++) {
            $remaining = @(Get-Process -Name 'PowerPolicyHost' -ErrorAction SilentlyContinue)
            if ($remaining.Count -eq 0) { break }
            Start-Sleep -Milliseconds 200
        }
    }

    if ($remaining.Count -gt 0) {
        $pids = ($remaining | ForEach-Object { $_.Id }) -join ', '
        throw "PowerPolicyHost is still running (PID: $pids); cannot overwrite files in $stageDir."
    }

    Remove-Item -LiteralPath $stopFile -Force -ErrorAction SilentlyContinue

    # Clean stale assemblies (e.g. old AxionBox.Core.dll after decoupling) while keeping config.toml
    $sourceNames = @(Get-ChildItem -LiteralPath $powerBuildDir -File | ForEach-Object { $_.Name.ToLowerInvariant() })
    foreach ($existingFile in @(Get-ChildItem -LiteralPath $stageDir -File -ErrorAction SilentlyContinue)) {
        if ($existingFile.Name -ieq 'config.toml') { continue }
        if ($existingFile.Extension -in @('.dll', '.exe', '.json', '.pdb') -and ($existingFile.Name.ToLowerInvariant() -notin $sourceNames)) {
            Remove-Item -LiteralPath $existingFile.FullName -Force -ErrorAction SilentlyContinue
        }
    }

    Copy-Item -Path (Join-Path $powerBuildDir '*') -Destination $stageDir -Recurse -Force
    $cfgSrc = Join-Path $repoRoot 'tools\power-policy\config.toml'
    if (Test-Path -LiteralPath $cfgSrc -PathType Leaf) {
        Copy-Item -LiteralPath $cfgSrc -Destination (Join-Path $stageDir 'config.toml') -Force
    }

    # Harden ACL: Administrators/SYSTEM full control, Users read+execute only (no user write)
    & icacls.exe $stageDir /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' 'Administrators:(OI)(CI)F' 'Users:(OI)(CI)RX' | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "icacls failed with exit code $LASTEXITCODE on $stageDir"
    }

    $stagedExe = Join-Path $stageDir 'PowerPolicyHost.exe'
    if ($SyncPowerPolicyOnly) {
        $existingPp = Get-ScheduledTask -TaskName 'AxionBox-PowerPolicy' -ErrorAction SilentlyContinue
        $existingUser = if ($existingPp -and $existingPp.Principal) { [string]$existingPp.Principal.UserId } else { '' }
        $hasValidUser = -not [string]::IsNullOrWhiteSpace($existingUser) -and ($existingUser -notmatch '(^|\\)SYSTEM$')
        if ($hasValidUser -and $existingPp.Actions -and ($existingPp.Actions[0].Execute -ieq $stagedExe)) {
            Start-ScheduledTask -TaskName 'AxionBox-PowerPolicy' -ErrorAction Stop
            Write-Host "[OK] Synced elevated PowerPolicy binaries (preserved existing principal) -> $stagedExe" -ForegroundColor Green
        } else {
            $targetUser = if ($hasValidUser) { $existingUser } else { '' }
            if ([string]::IsNullOrWhiteSpace($targetUser)) {
                $wdTask = Get-ScheduledTask -TaskName 'AxionBox-Watchdog' -ErrorAction SilentlyContinue
                $wdUser = if ($wdTask -and $wdTask.Principal) { [string]$wdTask.Principal.UserId } else { '' }
                if (-not [string]::IsNullOrWhiteSpace($wdUser) -and ($wdUser -notmatch '(^|\\)SYSTEM$')) {
                    $targetUser = $wdUser
                } else {
                    $targetUser = $userAccount
                }
            }
            $ppAction = New-ScheduledTaskAction -Execute $stagedExe -Argument "--repo `"$repoRoot`"" -WorkingDirectory $stageDir
            $ppTrigger = New-ScheduledTaskTrigger -AtLogOn
            $ppSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
            $ppPrincipal = New-ScheduledTaskPrincipal -UserId $targetUser -LogonType Interactive -RunLevel Highest
            Register-ScheduledTask -TaskName 'AxionBox-PowerPolicy' -Action $ppAction -Trigger $ppTrigger -Settings $ppSettings -Principal $ppPrincipal -Description 'AxionBox Elevated PowerPolicyHost (ProgramFiles isolated)' -Force -ErrorAction Stop | Out-Null
            Start-ScheduledTask -TaskName 'AxionBox-PowerPolicy' -ErrorAction Stop
            Write-Host "[OK] Synced & registered elevated PowerPolicy ($targetUser) -> $stagedExe" -ForegroundColor Green
        }
    } else {
        $ppAction = New-ScheduledTaskAction -Execute $stagedExe -Argument "--repo `"$repoRoot`"" -WorkingDirectory $stageDir
        $ppTrigger = New-ScheduledTaskTrigger -AtLogOn
        $ppSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
        $ppPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Highest
        Register-ScheduledTask -TaskName 'AxionBox-PowerPolicy' -Action $ppAction -Trigger $ppTrigger -Settings $ppSettings -Principal $ppPrincipal -Description 'AxionBox Elevated PowerPolicyHost (ProgramFiles isolated)' -Force -ErrorAction Stop | Out-Null
        Start-ScheduledTask -TaskName 'AxionBox-PowerPolicy' -ErrorAction Stop
        Write-Host "[OK] Staged & registered elevated PowerPolicy -> $stagedExe" -ForegroundColor Green
    }
}

# 3b) Native C# AxionBox-RgbAmbient task (Limited / current user, windowless WinExe, zero Python)
if ($InstallNativeRgbAmbient -and -not $SyncPowerPolicyOnly) {
    $rgbAction = New-ScheduledTaskAction -Execute $bgExe -Argument 'rgb-ambient' -WorkingDirectory $repoRoot
    $rgbTrigger = New-ScheduledTaskTrigger -AtLogOn
    $rgbTrigger.Delay = 'PT15S'
    $rgbSettings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -StartWhenAvailable
    $rgbPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName 'AxionBox-RgbAmbient' -Action $rgbAction -Trigger $rgbTrigger -Settings $rgbSettings -Principal $rgbPrincipal -Description 'AxionBox Native C# RGB Ambient (windowless)' -Force -ErrorAction Stop | Out-Null
    Write-Host "[OK] Registered AxionBox-RgbAmbient (Native C#, Limited) -> $bgExe rgb-ambient" -ForegroundColor Green
}

# 4) Migrate legacy Startup shortcuts (wscript.exe -> Toolbox-Launch.vbs or Lat3ncy Toolbox.lnk) to windowless axionbox-bg.exe
if (-not $SyncPowerPolicyOnly) {
    $startupDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup'
    $startupLnk = Join-Path $startupDir 'AxionBox.lnk'
    $legacyLnk = Join-Path $startupDir 'Lat3ncy Toolbox.lnk'
    if (Test-Path -LiteralPath $legacyLnk -PathType Leaf) {
        try {
            if (-not (Test-Path -LiteralPath $startupLnk -PathType Leaf)) {
                Move-Item -LiteralPath $legacyLnk -Destination $startupLnk -Force
            } else {
                Remove-Item -LiteralPath $legacyLnk -Force
            }
            Write-Host "[OK] Removed legacy Startup shortcut: $legacyLnk" -ForegroundColor Yellow
        } catch {
            Write-Host "[WARN] Could not remove legacy Startup shortcut: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
    if (Test-Path -LiteralPath $startupLnk -PathType Leaf) {
        try {
            $shell = New-Object -ComObject WScript.Shell
            $lnk = $shell.CreateShortcut($startupLnk)
            if ($lnk.TargetPath -like '*wscript.exe' -or $lnk.Arguments -like '*Toolbox-Launch.vbs*' -or $lnk.TargetPath -like '*toolbox-bg.exe' -or ($lnk.TargetPath -like '*axionbox-bg.exe' -and ($lnk.TargetPath -ine $bgExe -or $lnk.WorkingDirectory -ine $repoRoot -or $lnk.IconLocation -ine "$bgExe,0"))) {
                $lnk.TargetPath = $bgExe
                $lnk.Arguments = 'start'
                $lnk.WorkingDirectory = $repoRoot
                $lnk.IconLocation = "$bgExe,0"
                $lnk.WindowStyle = 7
                $lnk.Save()
                Write-Host "[OK] Migrated Startup shortcut to windowless $bgExe start" -ForegroundColor Green
            }
        } catch {
            Write-Host "[WARN] Could not migrate Startup shortcut: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}

# 4b) Pre-register native AxionBox Toast AUMID so notifications show AxionBox identity immediately
if (-not $SyncPowerPolicyOnly) {
    $cliExe = Join-Path $repoRoot 'out\axionbox-cli.exe'
    if (Test-Path -LiteralPath $cliExe -PathType Leaf) {
        try {
            & $cliExe toast --register-aumid | Out-Null
            if ($LASTEXITCODE -eq 0) {
                Write-Host "[OK] Registered native AxionBox Toast AUMID" -ForegroundColor Green
            } else {
                Write-Host "[WARN] Native AxionBox Toast AUMID registration returned exit $LASTEXITCODE" -ForegroundColor Yellow
            }
        } catch {
            Write-Host "[WARN] Could not register native AxionBox Toast AUMID: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}

# 5) Enable repo-local git post-merge hook so `git pull` auto-rebuilds when C# sources change
$hooksDir = Join-Path $repoRoot '.githooks'
if (-not $SyncPowerPolicyOnly -and (Test-Path -LiteralPath $hooksDir -PathType Container) -and (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    try {
        & git.exe -C $repoRoot config core.hooksPath .githooks 2>$null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "[OK] Enabled git core.hooksPath = .githooks (auto-deploy on C# pull)" -ForegroundColor Green
        }
    } catch {}
}
