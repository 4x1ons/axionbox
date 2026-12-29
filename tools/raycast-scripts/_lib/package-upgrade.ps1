# AxionBox - Scoop & Winget package upgrade helpers
# Compatible with Windows PowerShell 5.1 and PowerShell 7+ (pwsh).


. (Join-Path $PSScriptRoot 'package-upgrade-helpers.ps1')

function Invoke-ExternalToolStreaming {
  param(
    [Parameter(Mandatory = $true)]
    [string]$FilePath,
    [string[]]$Arguments = @(),
    [int]$TimeoutSeconds = 300,
    [scriptblock]$StatusWriter = $null,
    [scriptblock]$LogWriter = $null,
    [scriptblock]$OnOutputLine = $null,
    [scriptblock]$OnErrorLine = $null,
    [int]$HeartbeatIntervalSeconds = 8,
    [scriptblock]$OnHeartbeat = $null,
    [string]$WorkingDirectory = ''
  )

  $info = [Diagnostics.ProcessStartInfo]::new()
  $info.FileName = $FilePath
  $info.Arguments = (@($Arguments) | ForEach-Object { ConvertTo-PackageUpgradeArgument ([string]$_) }) -join ' '
  $info.UseShellExecute = $false
  $info.CreateNoWindow = $true
  $info.RedirectStandardOutput = $true
  $info.RedirectStandardError = $true
  $info.StandardOutputEncoding = [Text.Encoding]::UTF8
  $info.StandardErrorEncoding = [Text.Encoding]::UTF8
  if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
    $info.WorkingDirectory = $WorkingDirectory
  }
  if ($FilePath.EndsWith('\WindowsPowerShell\v1.0\powershell.exe', [StringComparison]::OrdinalIgnoreCase)) {
    $info.EnvironmentVariables['PSMODULEPATH'] = (
      (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules') + ';' +
      (Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules')
    )
  }

  $outputLines = [System.Collections.Generic.List[string]]::new()
  $timedOut = $false
  $exitCode = -1
  $errorText = ''
  $process = [Diagnostics.Process]::Start($info)
  if (-not $process) {
    throw "无法启动外部命令：$FilePath"
  }

  $stderrTask = $process.StandardError.ReadToEndAsync()
  $cmdStartUtc = [DateTime]::UtcNow
  $lastVisibleUtc = $cmdStartUtc
  $deadline = $cmdStartUtc.AddSeconds($TimeoutSeconds)

  try {
    $readTask = $process.StandardOutput.ReadLineAsync()
    while ($true) {
      if ($readTask.Wait(500)) {
        $line = $readTask.Result
        if ($null -eq $line) {
          break
        }
        $outputLines.Add($line)
        if ($LogWriter -and $line -notmatch '^[\s\-\\|/]+$') {
          & $LogWriter $line
        }
        if ($OnOutputLine) {
          $emitted = & $OnOutputLine $line
          if ($emitted -eq $true) {
            $lastVisibleUtc = [DateTime]::UtcNow
          }
        } else {
          $formatted = Format-PackageUpgradeLine -Line $line
          if ($formatted -and $StatusWriter) {
            & $StatusWriter $formatted
            $lastVisibleUtc = [DateTime]::UtcNow
          }
        }
        $readTask = $process.StandardOutput.ReadLineAsync()
      } else {
        $nowUtc = [DateTime]::UtcNow
        if ($nowUtc -gt $deadline) {
          $timedOut = $true
          try { $process.Kill() } catch {}
          break
        }
        if ($HeartbeatIntervalSeconds -gt 0 -and $OnHeartbeat) {
          if (($nowUtc - $lastVisibleUtc).TotalSeconds -ge $HeartbeatIntervalSeconds) {
            $elapsedSec = [int][Math]::Floor(($nowUtc - $cmdStartUtc).TotalSeconds)
            $null = & $OnHeartbeat $elapsedSec
            $lastVisibleUtc = $nowUtc
          }
        }
      }
    }

    if (-not $timedOut) {
      $remainingMs = [int][Math]::Max(1000, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
      if (-not $process.WaitForExit($remainingMs)) {
        $timedOut = $true
        try { $process.Kill() } catch {}
      } else {
        $process.WaitForExit()
      }
    }

    try {
      if ($stderrTask.Wait(5000)) {
        $errorText = [string]$stderrTask.Result
      }
    } catch {}

    if (-not [string]::IsNullOrWhiteSpace($errorText)) {
      foreach ($errLine in ($errorText -split '\r?\n')) {
        if ($errLine.Length -eq 0) { continue }
        if ($LogWriter) {
          & $LogWriter ("[stderr] " + $errLine)
        }
        if ($OnErrorLine) {
          $null = & $OnErrorLine $errLine
        } else {
          $formattedErr = Format-PackageUpgradeLine -Line $errLine
          if ($formattedErr -and $StatusWriter) {
            & $StatusWriter ("[stderr] " + $formattedErr)
          }
        }
      }
    }

    if (-not $timedOut) {
      $exitCode = [int]$process.ExitCode
    }
  } finally {
    try {
      if ($process -and -not $process.HasExited) {
        $process.Kill()
      }
    } catch {}
    $process.Dispose()
  }

  return @{
    ExitCode    = $exitCode
    TimedOut    = $timedOut
    OutputLines = @($outputLines)
    ErrorText   = $errorText
  }
}

function Invoke-ToolboxPackageUpgrade {
  param(
    [string]$Mode = '',
    [scriptblock]$StatusWriter = $null,
    [scriptblock]$LogWriter = $null,
    [scriptblock]$CommandRunner = $null,
    [scriptblock]$ScoopResolver = $null,
    [scriptblock]$WingetResolver = $null,
    [scriptblock]$HeldAppsResolver = $null,
    [scriptblock]$ElevatedChecker = $null,
    [string]$MutexName = 'Local\AxionBox-PackageUpgrade',
    [string]$LogFilePath = '',
    [int]$HeartbeatIntervalSeconds = 10,
    [scriptblock]$TerminalLauncher = $null,
    [scriptblock]$AhkController = $null,
    [bool]$RetryMsi1603Interactive = $true
  )

  $emitStatus = {
    param([AllowEmptyString()][string]$Message)
    if ($StatusWriter) { & $StatusWriter $Message }
  }
  $emitLog = {
    param([string]$Message)
    if ($LogWriter) { & $LogWriter $Message }
  }

  $resolvedMode = Resolve-PackageUpgradeMode -Mode $Mode
  $useCustomRunner = ($null -ne $CommandRunner)
  $runner = if ($useCustomRunner) { $CommandRunner } else {
    {
      param($RunFilePath, $RunArguments, $RunTimeout, $RunStatus, $RunLog, $RunOnOut, $RunOnErr, $RunHbSec, $RunOnHb)
      Invoke-ExternalToolStreaming -FilePath $RunFilePath -Arguments $RunArguments -TimeoutSeconds $RunTimeout `
        -StatusWriter $RunStatus -LogWriter $RunLog `
        -OnOutputLine $RunOnOut -OnErrorLine $RunOnErr `
        -HeartbeatIntervalSeconds $RunHbSec -OnHeartbeat $RunOnHb
    }
  }
  $resolveScoop = if ($ScoopResolver) { $ScoopResolver } else { { Resolve-ScoopInvocation } }
  $resolveWinget = if ($WingetResolver) { $WingetResolver } else { { Resolve-WingetPath } }
  $resolveHeld = if ($HeldAppsResolver) { $HeldAppsResolver } else { { Get-HeldScoopApps } }
  $checkElevated = if ($ElevatedChecker) { $ElevatedChecker } else { { Test-IsElevatedProcess } }
  $launchTerminal = if ($TerminalLauncher) { $TerminalLauncher } else { { Start-PackageUpgradeTerminal } }
  $defaultRepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
  $ahkCtrl = if ($AhkController) { $AhkController } else {
    {
      param([string]$Op)
      if ($Op -eq 'stop') { return Invoke-ToolboxOwnedAhkStopAndCheck -RepoRoot $defaultRepoRoot }
      if ($Op -eq 'start') { return Start-ToolboxOwnedAhk -RepoRoot $defaultRepoRoot }
      return @{ CanUpdate = $false; Reason = "unknown op: $Op" }
    }
  }

  if ($resolvedMode -eq 'terminal') {
    $probeMutex = $null
    $probeOwned = $false
    $isBusy = $false
    try {
      $probeMutex = [System.Threading.Mutex]::new($false, $MutexName)
      try {
        $probeOwned = $probeMutex.WaitOne(0)
      } catch [System.Threading.AbandonedMutexException] {
        $probeOwned = $true
      }
      if (-not $probeOwned) {
        $isBusy = $true
      }
    } finally {
      if ($probeOwned -and $probeMutex) {
        try { $probeMutex.ReleaseMutex() } catch {}
      }
      if ($probeMutex) {
        $probeMutex.Dispose()
      }
    }

    if ($isBusy) {
      $busyMsg = '已有另一个软件升级任务正在运行，请稍后再试。'
      & $emitStatus $busyMsg
      & $emitLog $busyMsg
      return @{
        Success           = $false
        ExitCode          = 1
        Mode              = 'terminal'
        ScoopStatus       = 'skipped'
        CleanupStatus     = 'skipped'
        WingetStatus      = 'skipped'
        ScoopUpdated      = @()
        ScoopSkipped      = @()
        ScoopFailed       = @()
        CleanupWarnings   = @()
        CacheFreedSummary = ''
        WingetUpdated     = @()
        WingetFailed      = @()
        ElapsedSeconds    = 0
        Summary           = $busyMsg
      }
    }

    $launchInfo = & $launchTerminal
    $launcherName = if ($launchInfo -and $launchInfo.Launcher -eq 'console') { 'PowerShell 窗口' } else { 'Windows Terminal' }
    & $emitStatus (Format-SectionHeader -Title '系统软件升级 · 模式: terminal')
    & $emitStatus "  [✓] 已在 $launcherName 中启动交互式升级"
    & $emitStatus '  [i] 原生终端将显示实时彩色进度条与完整报错输出'
    & $emitStatus ('─' * 54)
    $termSummary = "已在 $launcherName 中启动交互式软件升级"
    & $emitLog $termSummary
    return @{
      Success           = $true
      ExitCode          = 0
      Mode              = 'terminal'
      ScoopStatus       = 'terminal'
      CleanupStatus     = 'terminal'
      WingetStatus      = 'terminal'
      ScoopUpdated      = @()
      ScoopSkipped      = @()
      ScoopFailed       = @()
      CleanupWarnings   = @()
      CacheFreedSummary = ''
      WingetUpdated     = @()
      WingetFailed      = @()
      ElapsedSeconds    = 0
      Summary           = $termSummary
    }
  }

  $mutex = $null
  $hasHandle = $false
  try {
    $mutex = [System.Threading.Mutex]::new($false, $MutexName)
    try {
      $hasHandle = $mutex.WaitOne(0)
    } catch [System.Threading.AbandonedMutexException] {
      $hasHandle = $true
    }
    if (-not $hasHandle) {
      $busyMsg = '已有另一个软件升级任务正在运行，请稍后再试。'
      & $emitStatus $busyMsg
      & $emitLog $busyMsg
      return @{
        Success           = $false
        ExitCode          = 1
        Mode              = $resolvedMode
        ScoopStatus       = 'skipped'
        CleanupStatus     = 'skipped'
        WingetStatus      = 'skipped'
        ScoopUpdated      = @()
        ScoopSkipped      = @()
        ScoopFailed       = @()
        CleanupWarnings   = @()
        CacheFreedSummary = ''
        WingetUpdated     = @()
        WingetFailed      = @()
        ElapsedSeconds    = 0
        Summary           = $busyMsg
      }
    }

    $runStartUtc = [DateTime]::UtcNow
    $scoopStatus = 'skipped'
    $cleanupStatus = 'skipped'
    $wingetStatus = 'skipped'

    $scoopUpdated = [System.Collections.Generic.List[object]]::new()
    $scoopSkipped = [System.Collections.Generic.List[object]]::new()
    $scoopFailed = [System.Collections.Generic.List[object]]::new()
    $cleanupWarnings = [System.Collections.Generic.List[string]]::new()
    $cacheFreedSummary = ''
    $wingetUpdated = [System.Collections.Generic.List[object]]::new()
    $wingetFailed = [System.Collections.Generic.List[object]]::new()

    $runScoopStage = $resolvedMode -in @('all', 'check', 'scoop')
    $runCleanupStage = $resolvedMode -in @('all', 'scoop', 'clean')
    $runWingetStage = $resolvedMode -in @('all', 'check', 'winget')

    $totalSteps = 0
    if ($runScoopStage) { $totalSteps++ }
    if ($runCleanupStage) { $totalSteps++ }
    if ($runWingetStage) { $totalSteps++ }
    $stepIndex = 0

    $invokeParsed = {
      param(
        [string]$TargetFilePath,
        [string[]]$TargetArguments,
        [int]$TargetTimeout,
        [scriptblock]$TargetOnOut,
        [scriptblock]$TargetOnErr,
        [scriptblock]$TargetOnHb
      )
      if ($useCustomRunner) {
        $callTracker = @{ SawOut = $false; SawErr = $false }
        $wrappedOut = if ($TargetOnOut) {
          {
            param($line)
            $callTracker.SawOut = $true
            return (& $TargetOnOut $line)
          }
        } else { $null }
        $wrappedErr = if ($TargetOnErr) {
          {
            param($line)
            $callTracker.SawErr = $true
            return (& $TargetOnErr $line)
          }
        } else { $null }

        $res = & $runner $TargetFilePath $TargetArguments $TargetTimeout $StatusWriter $LogWriter $wrappedOut $wrappedErr $HeartbeatIntervalSeconds $TargetOnHb
        if ($res) {
          if ($TargetOnOut -and -not $callTracker.SawOut -and $res.OutputLines) {
            foreach ($ol in @($res.OutputLines)) {
              $null = & $TargetOnOut ([string]$ol)
            }
          }
          if ($TargetOnErr -and -not $callTracker.SawErr -and -not [string]::IsNullOrWhiteSpace([string]$res.ErrorText)) {
            foreach ($el in (([string]$res.ErrorText) -split '\r?\n')) {
              if ($el.Length -gt 0) {
                $null = & $TargetOnErr $el
              }
            }
          }
        }
        return $res
      }

      return (& $runner $TargetFilePath $TargetArguments $TargetTimeout $StatusWriter $LogWriter $TargetOnOut $TargetOnErr $HeartbeatIntervalSeconds $TargetOnHb)
    }

    $ruleLine = '─' * 54
    & $emitStatus (Format-SectionHeader -Title "系统软件升级 · 模式: $resolvedMode")
    & $emitLog "Starting package upgrade mode=$resolvedMode"

    $isElevated = [bool](& $checkElevated)
    $scoop = if ($runScoopStage -or $runCleanupStage) { & $resolveScoop } else { $null }
    $winget = if ($runWingetStage) { & $resolveWinget } else { $null }

    if (($runScoopStage -or $runCleanupStage) -and $scoop) {
      if ($isElevated) {
        & $emitStatus '  [!] 当前为管理员权限，已跳过 Scoop 操作以免破坏目录权限'
      } else {
        $heldApps = @(& $resolveHeld)
        if ($heldApps.Count -gt 0) {
          & $emitStatus ("  [i] 已锁定  " + ($heldApps -join ', '))
        }
      }
    }

    # Scoop sync / check / upgrade
    if ($runScoopStage) {
      $stepIndex++
      & $emitStatus ''
      & $emitStatus (Format-SectionHeader -Title "[$stepIndex/$totalSteps] Scoop 同步与升级")
      if (-not $scoop) {
        $scoopStatus = 'skipped'
        & $emitStatus '  [-] 未检测到 Scoop，已跳过'
      } elseif ($isElevated) {
        $scoopStatus = 'skipped-elevated'
        & $emitStatus '  [-] 管理员权限下已跳过'
      } else {
        $scoopArgsUpdate = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update')
        $syncState = @{ LastErr = '' }
        $syncRes = & $invokeParsed $scoop.FilePath $scoopArgsUpdate 180 {
          param($line)
          $txt = Strip-AnsiAndCollapseCr -Line $line
          if (-not $txt) { return $false }
          if ($txt -match '^(Updating Scoop|Updating Buckets|Scoop was updated successfully|Already up to date)') {
            return $false
          }
          if ($txt -match 'ERROR|fatal:') {
            $syncState.LastErr = $txt
            & $emitStatus ("  [✗] " + $txt)
            return $true
          }
          return $false
        } {
          param($errLine)
          $txt = Strip-AnsiAndCollapseCr -Line $errLine
          if ($txt -and $txt -notmatch '^(Updating|From | \* | +[0-9a-f]+\.\.[0-9a-f]+)') {
            $syncState.LastErr = $txt
          }
          return $false
        } {
          param($elapsed)
          & $emitStatus ("      · 正在同步 Scoop 仓库… " + (Format-DurationText $elapsed))
        }

        if ($syncRes.TimedOut) {
          $scoopStatus = 'failed'
          & $emitStatus '  [✗] Scoop 仓库同步超时（180s）'
        } elseif ($syncRes.ExitCode -ne 0) {
          $scoopStatus = 'failed'
          $detail = if ($syncState.LastErr) { "：$($syncState.LastErr)" } else { "（exit $($syncRes.ExitCode)）" }
          & $emitStatus ("  [✗] 仓库同步失败" + $detail)
        } elseif ($resolvedMode -eq 'check') {
          & $emitStatus '  [✓] 仓库已同步'
          $scoopArgsStatus = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('status')
          $statusRes = & $invokeParsed $scoop.FilePath $scoopArgsStatus 60 {
            param($line)
            $txt = Format-PackageUpgradeLine -Line $line
            if ($txt) {
              & $emitStatus ("  " + $txt)
              return $true
            }
            return $false
          } $null {
            param($elapsed)
            & $emitStatus ("      · 正在检查 Scoop 状态… " + (Format-DurationText $elapsed))
          }
          if ($statusRes.TimedOut -or $statusRes.ExitCode -ne 0) {
            $scoopStatus = 'failed'
            & $emitStatus '  [✗] Scoop 状态检查失败'
          } else {
            $scoopStatus = 'checked'
          }
        } else {
          & $emitStatus '  [✓] 仓库已同步'
          $sc = @{
            OutdatedCount    = -1
            SawUpToDate      = $false
            ActiveApp        = ''
            From             = ''
            To               = ''
            AppHandled       = $false
            InProcTable      = $false
            ProcApp          = ''
            Procs            = [System.Collections.Generic.List[string]]::new()
            LastPct          = -1
            LastProgressUtc  = [DateTime]::MinValue
            PhaseStartUtc    = [DateTime]::UtcNow
            Phase            = '处理中'
          }
          $scoopArgsUpgrade = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update', '*')
          $upgRes = & $invokeParsed $scoop.FilePath $scoopArgsUpgrade 900 {
            param($line)
            $prog = Parse-UpgradeProgressLine -Line $line
            if ($prog) {
              $now = [DateTime]::UtcNow
              $pctDelta = [Math]::Abs($prog.Percent - $sc.LastPct)
              $secDelta = ($now - $sc.LastProgressUtc).TotalSeconds
              $shouldEmit = ($sc.LastPct -lt 0) -or ($prog.Percent -eq 100 -and $sc.LastPct -ne 100) -or ($pctDelta -ge 20) -or ($secDelta -ge 3 -and $prog.Percent -ne $sc.LastPct)
              if ($shouldEmit) {
                $sc.LastPct = $prog.Percent
                $sc.LastProgressUtc = $now
                $sc.Phase = '下载中'
                $bar = Format-AsciiProgressBar -Percent $prog.Percent -Detail $prog.Detail
                & $emitStatus ("      · 下载中 $bar")
                return $true
              }
              return $false
            }

            $txt = Strip-AnsiAndCollapseCr -Line $line
            if (-not $txt) { return $false }

            if ($sc.InProcTable) {
              if ($txt -match 'Running process detected,\s*skip updating') {
                $procLabel = if ($sc.Procs.Count -gt 0) { ($sc.Procs | Select-Object -Unique) -join '/' } else { '进程占用' }
                $appName = if ($sc.ProcApp) { $sc.ProcApp } else { $sc.ActiveApp }
                $paddedName = Format-DisplayPadRight -Text $appName -TargetWidth 16
                $verText = if ($sc.From -and $sc.To) { "  $($sc.From) → $($sc.To)" } else { '' }
                $scoopSkipped.Add(@{ Name = $appName; From = $sc.From; To = $sc.To; Process = $procLabel })
                & $emitStatus ("  [-] $paddedName$verText  ($procLabel 运行中)")
                $sc.InProcTable = $false
                $sc.ProcApp = ''
                $sc.Procs.Clear()
                $sc.AppHandled = $true
                return $true
              }
              if ($txt -match '^\s*\d+\s+[\d.,]+\s+[\d.,]+\s+[\d.,]+\s+\d+\s+\d+\s+(\S+)') {
                $sc.Procs.Add($Matches[1])
              }
              return $false
            }

            if ($txt -match '^Latest versions for all apps are installed') {
              $sc.SawUpToDate = $true
              & $emitStatus '  [✓] 所有软件已是最新版本'
              return $true
            }
            if ($txt -match '^Updating (\d+) outdated apps?:') {
              $sc.OutdatedCount = [int]$Matches[1]
              & $emitStatus "  [i] 发现 $($sc.OutdatedCount) 个可升级软件"
              return $true
            }
            if ($txt -match "^Updating '([^']+)' \(([^)\s]+)\s*->\s*([^)\s]+)\)") {
              $sc.ActiveApp = $Matches[1]
              $sc.From = $Matches[2]
              $sc.To = $Matches[3]
              $sc.AppHandled = $false
              $sc.LastPct = -1
              $sc.LastProgressUtc = [DateTime]::MinValue
              $sc.Phase = '处理中'
              $sc.PhaseStartUtc = [DateTime]::UtcNow
              return $false
            }
            if ($txt -match '^ERROR The following instances of "([^"]+)" are still running') {
              $sc.InProcTable = $true
              $sc.ProcApp = $Matches[1]
              $sc.Procs.Clear()
              return $false
            }
            if ($txt -match "^'([^']+)' \(([^)]+)\) was installed successfully") {
              $appName = $Matches[1]
              $ver = $Matches[2]
              $paddedName = Format-DisplayPadRight -Text $appName -TargetWidth 16
              $verText = if ($sc.ActiveApp -eq $appName -and $sc.From) { "  $($sc.From) → $ver" } else { "  $ver" }
              $scoopUpdated.Add(@{ Name = $appName; From = $sc.From; To = $ver })
              & $emitStatus ("  [✓] $paddedName$verText")
              $sc.AppHandled = $true
              return $true
            }
            if ($txt -match "^ERROR\s+(.+)$") {
              $errMsg = $Matches[1].Trim()
              $appName = if ($sc.ActiveApp) { $sc.ActiveApp } else { 'scoop' }
              $paddedName = Format-DisplayPadRight -Text $appName -TargetWidth 16
              $scoopFailed.Add(@{ Name = $appName; Reason = $errMsg })
              & $emitStatus ("  [✗] $paddedName  $errMsg")
              $sc.AppHandled = $true
              return $true
            }
            if ($txt -match '^(WARN\s+|.*(?:Checksum|hash mismatch|Download failed|Couldn''t find|Failed to|Exception|Access to the path|denied|拒绝访问))') {
              $sc.LastDiag = $txt
              & $emitStatus ("  [!] $txt")
              return $true
            }
            return $false
          } {
            param($errLine)
            $txt = Strip-AnsiAndCollapseCr -Line $errLine
            if (-not $txt) { return $false }
            if ($txt -match 'The following instances of "([^"]+)" are still running') {
              $sc.InProcTable = $true
              $sc.ProcApp = $Matches[1]
              $sc.Procs.Clear()
              return $false
            }
            if ($txt -match '^(Remove-Item:|Line \||\s*\d+\s*\||\s*\|\s*~+|\s*\|\s*$)') {
              return $false
            }
            if (-not $sc.ContainsKey('ErrLines')) {
              $sc['ErrLines'] = [System.Collections.Generic.List[string]]::new()
            }
            $sc['ErrLines'].Add($txt)
            & $emitStatus ("  [!] $txt")
            return $true
          } {
            param($elapsed)
            $phaseElapsed = [int][Math]::Floor(([DateTime]::UtcNow - $sc.PhaseStartUtc).TotalSeconds)
            $label = if ($sc.ActiveApp) { "$($sc.Phase) ($($sc.ActiveApp))" } else { '处理中' }
            $pctNote = if ($sc.Phase -eq '下载中' -and $sc.LastPct -ge 0) { " $($sc.LastPct)%" } else { '' }
            & $emitStatus ("      · $label$pctNote… " + (Format-DurationText $phaseElapsed))
          }

          $scoopUpgFailed = ($upgRes.TimedOut -or $upgRes.ExitCode -ne 0 -or $scoopFailed.Count -gt 0)
          if ($upgRes.TimedOut) {
            & $emitStatus '  [✗] Scoop 升级超时（900s）'
          } elseif ($scoopUpgFailed -and $scoopFailed.Count -eq 0) {
            & $emitStatus ("  [✗] Scoop 升级失败（exit $($upgRes.ExitCode)），继续后续步骤")
            $tailLines = @($upgRes.OutputLines | ForEach-Object { Strip-AnsiAndCollapseCr -Line $_ } | Where-Object { $_ } | Select-Object -Last 5)
            foreach ($tl in $tailLines) {
              & $emitStatus ("      · $tl")
            }
          }

          # Safe auto-retry for Scoop autohotkey when skipped only due to Toolbox's own main.ahk
          $ahkSkip = $scoopSkipped | Where-Object { $_.Name -ieq 'autohotkey' -and $_.Process -match 'AutoHotkey' } | Select-Object -First 1
          if ($ahkSkip -and -not $upgRes.TimedOut) {
            & $emitStatus '      · 检测到工具箱 AHK 占用，正在临时停止并更新 autohotkey…'
            $stopInfo = & $ahkCtrl 'stop'
            if (-not $stopInfo -or -not $stopInfo.CanUpdate) {
              $reasonText = if ($stopInfo -and $stopInfo.Reason) { [string]$stopInfo.Reason } else { '无法确认 AutoHotkey 进程归属' }
              & $emitStatus ("  [!] 无法自动更新 autohotkey：$reasonText")
            } else {
              $ahkState = @{ InstalledVer = ''; Err = '' }
              $ahkArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update', 'autohotkey')
              $ahkRes = $null
              try {
                $ahkRes = & $invokeParsed $scoop.FilePath $ahkArgs 180 {
                  param($line)
                  $prog = Parse-UpgradeProgressLine -Line $line
                  if ($prog) {
                    $bar = Format-AsciiProgressBar -Percent $prog.Percent -Detail $prog.Detail
                    & $emitStatus ("      · 下载中 $bar")
                    return $true
                  }
                  $txt = Strip-AnsiAndCollapseCr -Line $line
                  if (-not $txt) { return $false }
                  if ($txt -match "^'autohotkey' \(([^)]+)\) was installed successfully") {
                    $ahkState.InstalledVer = $Matches[1]
                    return $false
                  }
                  if ($txt -match '^(ERROR|WARN)\s+(.+)$') {
                    $ahkState.Err = $Matches[2].Trim()
                    & $emitStatus ("  [!] $txt")
                    return $true
                  }
                  return $false
                } {
                  param($errLine)
                  $txt = Strip-AnsiAndCollapseCr -Line $errLine
                  if ($txt -and $txt -notmatch '^(Remove-Item:|Line \||\s*\d+\s*\||\s*\|\s*~+|\s*\|\s*$)') {
                    $ahkState.Err = $txt
                    & $emitStatus ("  [!] $txt")
                  }
                  return $true
                } {
                  param($elapsed)
                  & $emitStatus ("      · 正在更新 autohotkey… " + (Format-DurationText $elapsed))
                }
              } finally {
                if ($stopInfo.Stopped -ne $false) {
                  $startInfo = & $ahkCtrl 'start'
                  if ($startInfo -and $startInfo.Started) {
                    $msgSuffix = if ($startInfo.Message) { " ($($startInfo.Message))" } else { '' }
                    & $emitStatus "      [✓] 已自动重启工具箱 AutoHotkey$msgSuffix"
                  } else {
                    $failMsg = if ($startInfo -and $startInfo.Message) { [string]$startInfo.Message } else { '未知原因' }
                    & $emitStatus "  [!] 自动重启工具箱 AutoHotkey 失败：$failMsg"
                  }
                }
              }

              if ($ahkRes -and -not $ahkRes.TimedOut -and $ahkRes.ExitCode -eq 0 -and -not $ahkState.Err) {
                $newVer = if ($ahkState.InstalledVer) { $ahkState.InstalledVer } elseif ($ahkSkip.To) { $ahkSkip.To } else { 'latest' }
                $verText = if ($ahkSkip.From) { "  $($ahkSkip.From) → $newVer" } else { "  $newVer" }
                $null = $scoopSkipped.Remove($ahkSkip)
                $scoopUpdated.Add(@{ Name = 'autohotkey'; From = $ahkSkip.From; To = $newVer })
                $paddedAhk = Format-DisplayPadRight -Text 'autohotkey' -TargetWidth 16
                & $emitStatus ("  [✓] $paddedAhk$verText  (已临时停用并重启 AHK)")
              } else {
                $reason = if ($ahkRes -and $ahkRes.TimedOut) {
                  '更新超时（180s）'
                } elseif ($ahkState.Err) {
                  $ahkState.Err
                } else {
                  "exit $(if ($ahkRes) { $ahkRes.ExitCode } else { -1 })"
                }
                $scoopFailed.Add(@{ Name = 'autohotkey'; Reason = $reason })
                $paddedAhk = Format-DisplayPadRight -Text 'autohotkey' -TargetWidth 16
                & $emitStatus ("  [✗] $paddedAhk  $reason")
              }
            }
          }

          if ($upgRes.TimedOut -or $upgRes.ExitCode -ne 0 -or $scoopFailed.Count -gt 0) {
            $scoopStatus = 'failed'
          } elseif ($scoopUpdated.Count -gt 0 -and $scoopSkipped.Count -gt 0) {
            $scoopStatus = 'partial-skipped'
          } elseif ($scoopUpdated.Count -gt 0) {
            $scoopStatus = 'updated'
          } elseif ($scoopSkipped.Count -gt 0) {
            $scoopStatus = 'skipped-running'
          } elseif ($sc.SawUpToDate) {
            $scoopStatus = 'up-to-date'
          } else {
            $scoopStatus = 'updated'
          }
        }
      }
    }

    # Scoop cleanup + cache purge
    if ($runCleanupStage) {
      $stepIndex++
      & $emitStatus ''
      & $emitStatus (Format-SectionHeader -Title "[$stepIndex/$totalSteps] Scoop 清理")
      if (-not $scoop) {
        $cleanupStatus = 'skipped'
        & $emitStatus '  [-] 未检测到 Scoop，已跳过'
      } elseif ($isElevated) {
        $cleanupStatus = 'skipped-elevated'
        & $emitStatus '  [-] 管理员权限下已跳过'
      } else {
        $cl = @{
          ActiveApp   = ''
          ActiveVer   = ''
          WarnedKeys  = @{}
          CacheFiles  = -1
          CacheSize   = ''
        }
        $cleanupArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('cleanup', '*')
        $cleanRes = & $invokeParsed $scoop.FilePath $cleanupArgs 300 {
          param($line)
          $txt = Strip-AnsiAndCollapseCr -Line $line
          if (-not $txt) { return $false }
          if ($txt -match '^Removing ([^:\s]+):\s*(\S+)') {
            $cl.ActiveApp = $Matches[1]
            $cl.ActiveVer = $Matches[2]
            return $false
          }
          if ($txt -match 'Access to the path|denied|拒绝访问|being used by another process') {
            $target = if ($cl.ActiveApp) { "$($cl.ActiveApp) $($cl.ActiveVer)".Trim() } else { '旧版本目录' }
            $blockedPath = ''
            if ($txt -match "Access to the path '([^']+)'") {
              $fullPath = $Matches[1]
              $appsIdx = $fullPath.IndexOf('\apps\', [StringComparison]::OrdinalIgnoreCase)
              $blockedPath = if ($appsIdx -ge 0) { $fullPath.Substring($appsIdx + 6) } else { $fullPath }
            }
            $reasonDetail = if ($blockedPath) { "拒绝访问: $blockedPath" } else { '目录被占用' }
            if (-not $cl.WarnedKeys.ContainsKey($target)) {
              $cl.WarnedKeys[$target] = $true
              $cleanupWarnings.Add("$target ($reasonDetail)")
              & $emitStatus ("  [!] 旧版跳过  $target ($reasonDetail)")
              return $true
            }
          }
          return $false
        } {
          param($errLine)
          $txt = Strip-AnsiAndCollapseCr -Line $errLine
          if (-not $txt) { return $false }
          if ($txt -match '^(Remove-Item:|Line \||\s*\d+\s*\||\s*\|\s*~+|\s*\|\s*$)') {
            return $false
          }
          if ($txt -match 'Access to the path|denied|拒绝访问|being used by another process') {
            $target = if ($cl.ActiveApp) { "$($cl.ActiveApp) $($cl.ActiveVer)".Trim() } else { '旧版本目录' }
            $blockedPath = ''
            if ($txt -match "Access to the path '([^']+)'") {
              $fullPath = $Matches[1]
              $appsIdx = $fullPath.IndexOf('\apps\', [StringComparison]::OrdinalIgnoreCase)
              $blockedPath = if ($appsIdx -ge 0) { $fullPath.Substring($appsIdx + 6) } else { $fullPath }
            }
            $reasonDetail = if ($blockedPath) { "拒绝访问: $blockedPath" } else { '目录被占用' }
            if (-not $cl.WarnedKeys.ContainsKey($target)) {
              $cl.WarnedKeys[$target] = $true
              $cleanupWarnings.Add("$target ($reasonDetail)")
              & $emitStatus ("  [!] 旧版跳过  $target ($reasonDetail)")
            }
          } else {
            & $emitStatus ("  [!] 清理错误  $txt")
          }
          return $false
        } {
          param($elapsed)
          & $emitStatus ("      · 正在清理 Scoop 旧版本… " + (Format-DurationText $elapsed))
        }

        $cacheArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('cache', 'rm', '*')
        $cacheRes = & $invokeParsed $scoop.FilePath $cacheArgs 120 {
          param($line)
          $txt = Strip-AnsiAndCollapseCr -Line $line
          if (-not $txt) { return $false }
          if ($txt -match '^Removing\s+\S+#') {
            return $false
          }
          if ($txt -match '^Deleted:\s*(\d+)\s*files?(?:,\s*([0-9.]+\s*[A-Za-z]+))?') {
            $cl.CacheFiles = [int]$Matches[1]
            $cl.CacheSize = if ($Matches[2]) { $Matches[2].Trim() } else { '' }
            if ($cl.CacheFiles -eq 0) {
              & $emitStatus '  [✓] 缓存清理  缓存为空，无需清理'
            } elseif ($cl.CacheSize) {
              & $emitStatus ("  [✓] 缓存清理  $($cl.CacheFiles) 个文件，释放 $($cl.CacheSize)")
            } else {
              & $emitStatus ("  [✓] 缓存清理  $($cl.CacheFiles) 个文件")
            }
            return $true
          }
          return $false
        } $null {
          param($elapsed)
          & $emitStatus ("      · 正在清理 Scoop 缓存… " + (Format-DurationText $elapsed))
        }

        if ($cl.CacheFiles -ge 0) {
          $cacheFreedSummary = if ($cl.CacheFiles -eq 0) {
            '0 个文件'
          } elseif ($cl.CacheSize) {
            "$($cl.CacheFiles) 个文件，$($cl.CacheSize)"
          } else {
            "$($cl.CacheFiles) 个文件"
          }
        }

        $cleanFailedTimeout = ($cleanRes.TimedOut -or $cacheRes.TimedOut)
        $cleanNonZero = ($cleanRes.ExitCode -ne 0 -or $cacheRes.ExitCode -ne 0)

        if ($resolvedMode -eq 'clean' -and $cleanFailedTimeout) {
          $cleanupStatus = 'failed'
          & $emitStatus '  [✗] Scoop 清理超时'
        } elseif ($cleanFailedTimeout -or $cleanNonZero -or $cleanupWarnings.Count -gt 0) {
          $cleanupStatus = 'warning'
          if ($cleanupWarnings.Count -eq 0) {
            & $emitStatus '  [!] 部分旧版本清理存在警告（可能有文件正在占用）'
          }
        } else {
          $cleanupStatus = 'cleaned'
          if ($cl.CacheFiles -lt 0) {
            & $emitStatus '  [✓] 旧版本与缓存已清理'
          }
        }
      }
    }

    # Winget pin check + check/upgrade
    if ($runWingetStage) {
      $stepIndex++
      & $emitStatus ''
      & $emitStatus (Format-SectionHeader -Title "[$stepIndex/$totalSteps] Winget 升级")
      if (-not $winget) {
        $wingetStatus = 'skipped'
        & $emitStatus '  [-] 未检测到 Winget，已跳过'
      } else {
        # Best-effort pin visibility (never fails the run, no raw table leakage)
        $wingetPins = [System.Collections.Generic.List[string]]::new()
        try {
          $null = & $invokeParsed $winget @('pin', 'list', '--disable-interactivity') 30 {
            param($line)
            $txt = Strip-AnsiAndCollapseCr -Line $line
            if (-not $txt) { return $false }
            if ($txt -match '^(?:名称\s+ID|Name\s+Id|-{3,}|没有配置|No pins)') {
              return $false
            }
            if ($txt -match '^.+?\s+([A-Za-z0-9][A-Za-z0-9._-]+\.[A-Za-z0-9._-]+)\s+(\S+)\s+\S+\s+(\S+)\s*$') {
              $pinId = $Matches[1]
              $pinVer = $Matches[2]
              $wingetPins.Add("$pinId ($pinVer)")
            }
            return $false
          } $null $null
          if ($wingetPins.Count -gt 0) {
            & $emitStatus ("  [i] 已锁定  " + ($wingetPins -join ', '))
          }
        } catch {}

        if ($resolvedMode -eq 'check') {
          $wgRes = & $invokeParsed $winget @('upgrade', '--accept-source-agreements', '--disable-interactivity') 120 {
            param($line)
            $txt = Format-PackageUpgradeLine -Line $line
            if ($txt) {
              & $emitStatus ("  " + $txt)
              return $true
            }
            return $false
          } $null {
            param($elapsed)
            & $emitStatus ("      · 正在检查 Winget 可升级软件… " + (Format-DurationText $elapsed))
          }
          if ($wgRes.TimedOut) {
            $wingetStatus = 'failed'
            & $emitStatus '  [✗] Winget 检查超时（120s）'
          } else {
            $cls = Get-WingetExitClassification -ExitCode ([int]$wgRes.ExitCode) -OutputText ($wgRes.OutputLines -join "`n")
            switch ($cls) {
              'ok' { $wingetStatus = 'checked' }
              'up_to_date' { $wingetStatus = 'up-to-date' }
              'partial_failure' { $wingetStatus = 'partial-failed' }
              default { $wingetStatus = 'failed' }
            }
          }
        } else {
          $wg = @{
            InPackages      = $false
            ActiveIdx       = ''
            ActiveName      = ''
            ActiveId        = ''
            ActiveVer       = ''
            Phase           = '准备中'
            PhaseStartUtc   = [DateTime]::UtcNow
            LastPct         = -1
            LastProgressUtc = [DateTime]::MinValue
            UnknownCount    = 0
            ErrorLines      = [System.Collections.Generic.List[string]]::new()
          }
          $wgArgs = @(
            'upgrade',
            '--all',
            '--silent',
            '--accept-source-agreements',
            '--accept-package-agreements',
            '--disable-interactivity'
          )
          $wgRes = & $invokeParsed $winget $wgArgs 1200 {
            param($line)
            $prog = Parse-UpgradeProgressLine -Line $line
            if ($prog) {
              if ($wg.ActiveName -or $wg.InPackages) {
                $now = [DateTime]::UtcNow
                $pctDelta = [Math]::Abs($prog.Percent - $wg.LastPct)
                $secDelta = ($now - $wg.LastProgressUtc).TotalSeconds
                $shouldEmit = ($wg.LastPct -lt 0) -or ($prog.Percent -eq 100 -and $wg.LastPct -ne 100) -or ($pctDelta -ge 20) -or ($secDelta -ge 3 -and $prog.Percent -ne $wg.LastPct)
                if ($shouldEmit) {
                  $wg.LastPct = $prog.Percent
                  $wg.LastProgressUtc = $now
                  $wg.Phase = '下载中'
                  $bar = Format-AsciiProgressBar -Percent $prog.Percent -Detail $prog.Detail
                  & $emitStatus ("      · 下载中 $bar")
                  return $true
                }
              }
              return $false
            }

            $txt = Strip-AnsiAndCollapseCr -Line $line
            if (-not $txt) { return $false }

            if ($txt -match '^(?:正在下载|Downloading)\s+https?://') {
              $wg.Phase = '下载中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              $wg.LastPct = -1
              $wg.LastProgressUtc = [DateTime]::MinValue
              & $emitStatus '      · 下载中…'
              return $true
            }

            # Suppress Winget license/hash boilerplate
            if ($txt -match '^(此应用程序由其所有者授权给你|Microsoft 对第三方程序包概不负责|This application is licensed to you by its owner|Microsoft is not responsible for|已成功验证安装程序哈希|Successfully verified installer hash)') {
              return $false
            }

            if ($txt -match '^(\d+)\s*(?:升级可用|upgrades available)') {
              & $emitStatus "  [i] 发现 $($Matches[1]) 个可用升级"
              return $true
            }
            if ($txt -match '^(\d+)\s*(?:程序包的版本号无法确定|package\(s\) have version numbers)') {
              $wg.UnknownCount = [int]$Matches[1]
              & $emitStatus "  [i] 另有 $($wg.UnknownCount) 个软件未识别版本号，已按策略跳过"
              return $true
            }

            if ($txt -match '^\((\d+/\d+)\)\s+(?:已找到|Found)\s+(.+?)\s+\[([^\]]+)\]\s+(?:版本|Version)\s+(\S+)') {
              $wg.InPackages = $true
              $wg.ActiveIdx = $Matches[1]
              $wg.ActiveName = $Matches[2].Trim()
              $wg.ActiveId = $Matches[3].Trim()
              $wg.ActiveVer = $Matches[4].Trim()
              $wg.Phase = '准备中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              $wg.LastPct = -1
              $wg.LastProgressUtc = [DateTime]::MinValue
              & $emitStatus ("  ($($wg.ActiveIdx)) $($wg.ActiveName)  $($wg.ActiveVer)")
              return $true
            }
            if ($txt -match '^(?:已找到|Found)\s+(.+?)\s+\[([^\]]+)\]\s+(?:版本|Version)\s+(\S+)') {
              $wg.InPackages = $true
              $wg.ActiveIdx = ''
              $wg.ActiveName = $Matches[1].Trim()
              $wg.ActiveId = $Matches[2].Trim()
              $wg.ActiveVer = $Matches[3].Trim()
              $wg.Phase = '准备中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              $wg.LastPct = -1
              $wg.LastProgressUtc = [DateTime]::MinValue
              & $emitStatus ("  ▸ $($wg.ActiveName)  $($wg.ActiveVer)")
              return $true
            }

            if ($txt -match '^(?:正在启动程序包卸载|Starting package uninstall)') {
              $wg.Phase = '卸载旧版中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              & $emitStatus '      · 卸载旧版中…'
              return $true
            }
            if ($txt -match '^(?:正在启动程序包安装|Starting package install)') {
              $wg.Phase = '安装中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              & $emitStatus '      · 安装中…'
              return $true
            }
            if ($txt -match '^(?:已成功安装|Successfully installed)') {
              $wingetUpdated.Add(@{ Id = $wg.ActiveId; Name = $wg.ActiveName; Version = $wg.ActiveVer })
              & $emitStatus '      [✓] 已安装'
              return $true
            }
            if ($txt -match '(?:卸载失败，退出代码为|Uninstall failed with exit code):\s*(\S+)') {
              $code = $Matches[1]
              $hint = Get-UpgradeErrorHint -Code $code
              $reason = "卸载失败 $code"
              $wingetFailed.Add(@{ Id = $wg.ActiveId; Name = $wg.ActiveName; Reason = $reason })
              $suffix = if ($hint) { " — $hint" } else { '' }
              & $emitStatus ("      [✗] $reason$suffix")
              return $true
            }
            if ($txt -match '(?:安装失败，退出代码为|Installer failed with exit code):\s*(\S+)') {
              $code = $Matches[1]
              $hint = Get-UpgradeErrorHint -Code $code
              $reason = "安装失败 $code"
              $wingetFailed.Add(@{ Id = $wg.ActiveId; Name = $wg.ActiveName; Reason = $reason })
              $suffix = if ($hint) { " — $hint" } else { '' }
              & $emitStatus ("      [✗] $reason$suffix")
              return $true
            }
            if ($txt -match '(?:参见日志|see the log|log file|日志位于|Installer log)' -or $txt -match '[A-Za-z]:\\[^\s"]+\.log\b') {
              $wg.ErrorLines.Add($txt)
              & $emitStatus ("      · 详情: $txt")
              return $true
            }
            if ($txt -match '找不到可用的升级|No applicable update found|No installed package found matching input criteria') {
              & $emitStatus '  [✓] 所有软件已是最新版本'
              return $true
            }
            # Suppress pre-upgrade table headers/separators/rows before first package header
            if (-not $wg.InPackages) {
              return $false
            }
            if ($txt -match '失败|错误|无法|拒绝访问|不匹配|failed|error|cannot|denied|mismatch|hash|timeout|cancelled|canceled|aborted|0x8[aA]15') {
              $wg.ErrorLines.Add($txt)
              & $emitStatus ("      [!] $txt")
              return $true
            }
            return $false
          } {
            param($errLine)
            $txt = Strip-AnsiAndCollapseCr -Line $errLine
            if (-not $txt) { return $false }
            $wg.ErrorLines.Add($txt)
            & $emitStatus ("      [!] $txt")
            return $true
          } {
            param($elapsed)
            $phaseElapsed = [int][Math]::Floor(([DateTime]::UtcNow - $wg.PhaseStartUtc).TotalSeconds)
            $pctNote = if ($wg.Phase -eq '下载中' -and $wg.LastPct -ge 0) { " $($wg.LastPct)%" } else { '' }
            & $emitStatus ("      · $($wg.Phase)$pctNote… " + (Format-DurationText $phaseElapsed))
          }

          if ($wgRes.TimedOut) {
            $wingetStatus = 'failed'
            & $emitStatus '  [✗] Winget 升级超时（1200s）'
          } else {
            $cls = Get-WingetExitClassification -ExitCode ([int]$wgRes.ExitCode) -OutputText ($wgRes.OutputLines -join "`n")
            switch ($cls) {
              'ok' { $wingetStatus = 'updated' }
              'up_to_date' { $wingetStatus = 'up-to-date' }
              'partial_failure' {
                $wingetStatus = 'partial-failed'
                if ($wingetFailed.Count -eq 0) {
                  $hint = Get-UpgradeErrorHint -Code "$($wgRes.ExitCode)"
                  $suffix = if ($hint) { " — $hint" } else { '' }
                  & $emitStatus ("  [!] Winget 部分包升级失败（exit $($wgRes.ExitCode)）$suffix")
                  $tail = @($wg.ErrorLines | Select-Object -Last 5)
                  foreach ($el in $tail) {
                    & $emitStatus ("      · $el")
                  }
                }
              }
              default {
                $wingetStatus = 'failed'
                $hint = Get-UpgradeErrorHint -Code "$($wgRes.ExitCode)"
                $suffix = if ($hint) { " — $hint" } else { '' }
                & $emitStatus ("  [✗] Winget 升级失败（exit $($wgRes.ExitCode)）$suffix")
                if ($wingetFailed.Count -eq 0) {
                  $tail = @($wg.ErrorLines | Select-Object -Last 5)
                  if ($tail.Count -eq 0) {
                    $tail = @($wgRes.OutputLines | ForEach-Object { Strip-AnsiAndCollapseCr -Line $_ } | Where-Object { $_ } | Select-Object -Last 5)
                  }
                  foreach ($el in $tail) {
                    & $emitStatus ("      · $el")
                  }
                }
              }
            }
          }

          # Non-elevated msiexec /quiet cannot show UAC prompts and exits 1603 on per-machine MSIs.
          # Retry those packages once without --silent / --disable-interactivity so UAC can appear.
          if ($RetryMsi1603Interactive -and -not $isElevated -and $wingetFailed.Count -gt 0) {
            $msiCandidates = @($wingetFailed | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_.Id) -and ([string]$_.Reason) -match '\b1603\b' })
            foreach ($entry in $msiCandidates) {
              & $emitStatus ("      · 检测到系统级 MSI 静默提权受限 (1603)，正在以非静默方式重试 $($entry.Id)（可能弹出 UAC）…")
              $retryArgs = @(
                'upgrade',
                '--id',
                [string]$entry.Id,
                '--exact',
                '--accept-source-agreements',
                '--accept-package-agreements'
              )
              $retryRes = & $invokeParsed $winget $retryArgs 600 {
                param($line)
                $prog = Parse-UpgradeProgressLine -Line $line
                if ($prog) { return $false }
                $txt = Strip-AnsiAndCollapseCr -Line $line
                if (-not $txt) { return $false }
                if ($txt -match '^(?:已成功安装|Successfully installed|正在启动程序包安装|Starting package install|正在启动程序包卸载|Starting package uninstall|失败|错误|无法|拒绝访问|failed|error|denied|1603|1602|1223)') {
                  & $emitStatus ("      · $txt")
                  return $true
                }
                return $false
              } {
                param($errLine)
                $txt = Strip-AnsiAndCollapseCr -Line $errLine
                if ($txt) { & $emitStatus ("      [!] $txt") }
                return $true
              } {
                param($elapsed)
                & $emitStatus ("      · 等待 $($entry.Id) 安装完成… " + (Format-DurationText $elapsed))
              }

              if ($retryRes -and -not $retryRes.TimedOut -and $retryRes.ExitCode -eq 0) {
                $null = $wingetFailed.Remove($entry)
                $wingetUpdated.Add(@{ Id = [string]$entry.Id; Name = [string]$entry.Name; Version = '' })
                & $emitStatus ("      [✓] $($entry.Id) 已通过非静默提权重试安装完成")
              } else {
                $retryExit = if ($retryRes) { $retryRes.ExitCode } else { -1 }
                & $emitStatus ("      [✗] $($entry.Id) 非静默重试仍失败（exit $retryExit）")
              }
            }
            if ($wingetFailed.Count -eq 0 -and $wingetStatus -eq 'partial-failed') {
              $wingetStatus = 'updated'
            }
          }
        }
      }
    }

    # Final summary block
    $elapsedTotal = ([DateTime]::UtcNow - $runStartUtc).TotalSeconds
    $success = switch ($resolvedMode) {
      'scoop'  { $scoopStatus -ne 'failed' }
      'winget' { $wingetStatus -notin @('failed', 'partial-failed') }
      'clean'  { $cleanupStatus -ne 'failed' }
      default  { ($scoopStatus -ne 'failed') -and ($wingetStatus -notin @('failed', 'partial-failed')) }
    }
    $exitCode = if ($success) { 0 } else { 1 }

    $scoopLabel = switch ($scoopStatus) {
      'updated'         { if ($scoopUpdated.Count -gt 0) { "[✓] 已更新 $($scoopUpdated.Count) 项" } else { '[✓] 已完成' } }
      'partial-skipped' { "[-] 已更新 $($scoopUpdated.Count) 项 / 跳过 $($scoopSkipped.Count) 项（进程占用）" }
      'skipped-running' { "[-] $($scoopSkipped.Count) 个因进程占用跳过（0 成功）" }
      'up-to-date'      { '[✓] 已是最新' }
      'checked'         { '[✓] 已检查' }
      'skipped-elevated'{ '[-] 管理员权限下已跳过' }
      'failed'          { "[✗] 失败（$($scoopFailed.Count) 项错误）" }
      default           { '[-] 已跳过' }
    }

    $cleanupLabel = switch ($cleanupStatus) {
      'cleaned'         { if ($cacheFreedSummary) { "[✓] 已清理（$cacheFreedSummary）" } else { '[✓] 已清理' } }
      'warning'         {
        $parts = @()
        if ($cacheFreedSummary) { $parts += "缓存 $cacheFreedSummary" }
        if ($cleanupWarnings.Count -gt 0) { $parts += "$($cleanupWarnings.Count) 个旧版目录被占用" }
        if ($parts.Count -gt 0) { "[!] " + ($parts -join '，') } else { '[!] 部分警告' }
      }
      'skipped-elevated'{ '[-] 管理员权限下已跳过' }
      'failed'          { '[✗] 清理失败' }
      default           { '[-] 已跳过' }
    }

    $wingetLabel = switch ($wingetStatus) {
      'updated'         { if ($wingetUpdated.Count -gt 0) { "[✓] 已安装 $($wingetUpdated.Count) 项" } else { '[✓] 已完成' } }
      'up-to-date'      { '[✓] 已是最新' }
      'checked'         { '[✓] 已检查' }
      'partial-failed'  {
        if ($wingetUpdated.Count -gt 0 -or $wingetFailed.Count -gt 0) {
          "[!] $($wingetUpdated.Count) 成功 / $($wingetFailed.Count) 失败"
        } else {
          '[!] 部分包升级失败'
        }
      }
      'failed'          { '[✗] 失败' }
      default           { '[-] 已跳过' }
    }

    & $emitStatus ''
    & $emitStatus (Format-SectionHeader -Title ("升级汇总 (" + (Format-DurationText $elapsedTotal) + ")"))
    if ($runScoopStage)   { & $emitStatus ("  " + (Format-DisplayPadRight 'Scoop' 8) + ": $scoopLabel") }
    if ($runCleanupStage) { & $emitStatus ("  " + (Format-DisplayPadRight '清理' 8) + ": $cleanupLabel") }
    if ($runWingetStage)  { & $emitStatus ("  " + (Format-DisplayPadRight 'Winget' 8) + ": $wingetLabel") }

    $failEntries = [System.Collections.Generic.List[string]]::new()
    foreach ($f in $scoopFailed)  { $failEntries.Add("$($f.Name) ($($f.Reason))") }
    foreach ($f in $wingetFailed) {
      $key = if ($f.Id) { $f.Id } else { $f.Name }
      $failEntries.Add("$key ($($f.Reason))")
    }
    if ($failEntries.Count -gt 0) {
      & $emitStatus ("  " + (Format-DisplayPadRight '失败项' 8) + ": " + ($failEntries -join ', '))
    }
    if ($scoopSkipped.Count -gt 0) {
      $skipEntries = @($scoopSkipped | ForEach-Object { "$($_.Name) ($($_.Process))" })
      & $emitStatus ("  " + (Format-DisplayPadRight '跳过项' 8) + ": " + ($skipEntries -join ', '))
    }
    if (-not [string]::IsNullOrWhiteSpace($LogFilePath)) {
      & $emitStatus ("  " + (Format-DisplayPadRight '日志' 8) + ": $LogFilePath")
    }
    & $emitStatus $ruleLine

    $summaryParts = @("mode=$resolvedMode")
    if ($runScoopStage)   { $summaryParts += "scoop=$scoopStatus" }
    if ($runCleanupStage) { $summaryParts += "cleanup=$cleanupStatus" }
    if ($runWingetStage)  { $summaryParts += "winget=$wingetStatus" }
    if ($cacheFreedSummary) { $summaryParts += "freed=$cacheFreedSummary" }
    $summary = $summaryParts -join ' | '
    & $emitLog "Finished package upgrade success=$success $summary"

    return @{
      Success           = [bool]$success
      ExitCode          = $exitCode
      Mode              = $resolvedMode
      ScoopStatus       = $scoopStatus
      CleanupStatus     = $cleanupStatus
      WingetStatus      = $wingetStatus
      ScoopUpdated      = @($scoopUpdated)
      ScoopSkipped      = @($scoopSkipped)
      ScoopFailed       = @($scoopFailed)
      CleanupWarnings   = @($cleanupWarnings)
      CacheFreedSummary = $cacheFreedSummary
      WingetUpdated     = @($wingetUpdated)
      WingetFailed      = @($wingetFailed)
      ElapsedSeconds    = [math]::Round($elapsedTotal, 2)
      Summary           = $summary
    }
  } finally {
    if ($hasHandle -and $mutex) {
      try { $mutex.ReleaseMutex() } catch {}
    }
    if ($mutex) {
      $mutex.Dispose()
    }
  }
}
