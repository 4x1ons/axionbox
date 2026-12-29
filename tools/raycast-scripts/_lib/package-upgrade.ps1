# AxionBox - Scoop & Winget package upgrade helpers
# Compatible with Windows PowerShell 5.1 and PowerShell 7+ (pwsh).


. (Join-Path $PSScriptRoot 'package-upgrade-helpers.ps1')
. (Join-Path $PSScriptRoot 'package-upgrade-stages.ps1')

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

    if ($runScoopStage) {
      $stepIndex++
      $scoopStatus = Invoke-PackageUpgradeScoopStage -stepIndex $stepIndex -totalSteps $totalSteps -scoop $scoop -isElevated $isElevated -resolvedMode $resolvedMode -emitStatus $emitStatus -emitLog $emitLog -invokeParsed $invokeParsed -scoopUpdated $scoopUpdated -scoopSkipped $scoopSkipped -scoopFailed $scoopFailed
    }

    if ($runCleanupStage) {
      $stepIndex++
      $cleanOut = Invoke-PackageUpgradeCleanupStage -stepIndex $stepIndex -totalSteps $totalSteps -scoop $scoop -isElevated $isElevated -resolvedMode $resolvedMode -emitStatus $emitStatus -emitLog $emitLog -invokeParsed $invokeParsed -cleanupWarnings $cleanupWarnings
      $cleanupStatus = $cleanOut.CleanupStatus
      $cacheFreedSummary = $cleanOut.CacheFreedSummary
    }

    if ($runWingetStage) {
      $stepIndex++
      $wingetStatus = Invoke-PackageUpgradeWingetStage -stepIndex $stepIndex -totalSteps $totalSteps -winget $winget -resolvedMode $resolvedMode -RetryMsi1603Interactive $RetryMsi1603Interactive -emitStatus $emitStatus -emitLog $emitLog -invokeParsed $invokeParsed -ahkCtrl $ahkCtrl -wingetUpdated $wingetUpdated -wingetFailed $wingetFailed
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
