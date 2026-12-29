# AxionBox - Scoop & Winget package upgrade pure helpers
# Dot-sourced by package-upgrade.ps1. Compatible with Windows PowerShell 5.1 and pwsh.

function Resolve-PackageUpgradeMode {
  param(
    [string]$Mode = ''
  )
  $normalized = if ($null -eq $Mode) { '' } else { $Mode.Trim().ToLowerInvariant() }
  if (-not $normalized) {
    return 'all'
  }
  $allowed = @('all', 'check', 'scoop', 'winget', 'clean', 'terminal')
  if ($normalized -cnotin $allowed) {
    throw "无效的升级模式：'$Mode'（可选：all / check / scoop / winget / clean / terminal）"
  }
  return $normalized
}

function Strip-AnsiAndCollapseCr {
  param(
    [string]$Line = ''
  )
  if ($null -eq $Line -or $Line.Length -eq 0) {
    return ''
  }
  # Strip ANSI CSI and OSC escape sequences (use \x1b for PowerShell 5.1 compatibility)
  $clean = $Line -replace '\x1b\[[0-9;?]*[ -/]*[@-~]', ''
  $clean = $clean -replace '\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)', ''

  $segments = $clean -split '\r'
  for ($i = $segments.Length - 1; $i -ge 0; $i--) {
    $candidate = $segments[$i].Trim()
    if ($candidate.Length -gt 0) {
      return $candidate
    }
  }
  return ''
}

function ConvertTo-SizeBytes {
  param(
    [double]$Value,
    [string]$Unit
  )
  switch ($Unit.ToUpperInvariant()) {
    'B'  { return $Value }
    'KB' { return $Value * 1024.0 }
    'MB' { return $Value * 1048576.0 }
    'GB' { return $Value * 1073741824.0 }
    'TB' { return $Value * 1099511627776.0 }
    default { return $Value }
  }
}

function Parse-UpgradeProgressLine {
  param(
    [string]$Line = ''
  )
  $picked = Strip-AnsiAndCollapseCr -Line $Line
  if ($picked.Length -eq 0) {
    return $null
  }

  # Match byte transfer progress (e.g. "12.5 MB / 48.0 MB", optionally preceded by block bar/spinner)
  if ($picked -match '^[\u2580-\u259f\u2500-\u257f\s\-\\|/\[\]=#>]*?(\d+(?:\.\d+)?)\s*(B|KB|MB|GB|TB)\s*/\s*(\d+(?:\.\d+)?)\s*(B|KB|MB|GB|TB)(?:\s+.*)?$') {
    $curVal = [double]$Matches[1]
    $curUnit = $Matches[2].ToUpperInvariant()
    $totVal = [double]$Matches[3]
    $totUnit = $Matches[4].ToUpperInvariant()
    $curBytes = ConvertTo-SizeBytes -Value $curVal -Unit $curUnit
    $totBytes = ConvertTo-SizeBytes -Value $totVal -Unit $totUnit
    $pct = if ($totBytes -gt 0) {
      [int][Math]::Round([Math]::Min(100.0, [Math]::Max(0.0, ($curBytes / $totBytes) * 100.0)))
    } else {
      0
    }
    return @{
      Percent = $pct
      Detail  = "$($Matches[1]) $curUnit / $($Matches[3]) $totUnit"
    }
  }

  # Match explicit percentage progress (e.g. "42%", "[####----] 42.5% (10 MB)")
  if ($picked -match '^[\u2580-\u259f\u2500-\u257f\s\-\\|/\[\]=#>]*?(\d{1,3})(?:\.\d+)?%\s*(?:\(([^)]+)\))?\s*$') {
    $rawPct = [int]$Matches[1]
    if ($rawPct -le 100) {
      $detail = if ($Matches[2]) { $Matches[2].Trim() } else { '' }
      return @{
        Percent = $rawPct
        Detail  = $detail
      }
    }
  }

  return $null
}

function Format-AsciiProgressBar {
  param(
    [int]$Percent,
    [string]$Detail = ''
  )
  $clamped = [int][Math]::Min(100, [Math]::Max(0, $Percent))
  $filled = [int][Math]::Round($clamped / 10.0)
  $bar = ('█' * $filled) + ('░' * (10 - $filled))
  if (-not [string]::IsNullOrWhiteSpace($Detail)) {
    return "[$bar] $clamped% ($Detail)"
  }
  return "[$bar] $clamped%"
}

function Format-DurationText {
  param(
    [double]$Seconds
  )
  $whole = [int][Math]::Max(0, [Math]::Floor($Seconds))
  if ($whole -lt 60) {
    return "${whole}s"
  }
  $mins = [int][Math]::Floor($whole / 60)
  $rem = $whole % 60
  return "${mins}m ${rem}s"
}

function Get-DisplayWidth {
  param(
    [AllowEmptyString()]
    [string]$Text = ''
  )
  if ([string]::IsNullOrEmpty($Text)) { return 0 }
  $w = 0
  foreach ($ch in $Text.ToCharArray()) {
    $code = [int]$ch
    if (($code -ge 0x2E80 -and $code -le 0x9FFF) -or
        ($code -ge 0xF900 -and $code -le 0xFAFF) -or
        ($code -ge 0xFF00 -and $code -le 0xFFEF) -or
        ($code -ge 0x3000 -and $code -le 0x303F)) {
      $w += 2
    } else {
      $w += 1
    }
  }
  return $w
}

function Format-DisplayPadRight {
  param(
    [AllowEmptyString()]
    [string]$Text = '',
    [int]$TargetWidth = 8
  )
  $pad = $TargetWidth - (Get-DisplayWidth -Text $Text)
  if ($pad -gt 0) {
    return $Text + (' ' * $pad)
  }
  return $Text
}

function Format-SectionHeader {
  param(
    [Parameter(Mandatory = $true)]
    [string]$Title,
    [int]$Width = 54
  )
  $dashCount = [Math]::Max(3, $Width - (Get-DisplayWidth -Text $Title) - 4)
  return "── $Title " + ('─' * $dashCount)
}

function Get-UpgradeErrorHint {
  param(
    [string]$Code = ''
  )
  $key = if ($null -eq $Code) { '' } else { $Code.Trim().ToUpperInvariant() }
  switch ($key) {
    '1603'        { return 'MSI 致命错误（非管理员静默模式无法触发 MSI 提权，或旧版文件被占用）' }
    '1602'        { return '用户取消了安装或卸载' }
    '1618'        { return '另一个安装程序正在运行，请稍后重试' }
    '1619'        { return '无法打开安装包' }
    '1625'        { return '系统策略禁止此安装' }
    '1223'        { return '操作已被用户取消（UAC 拒绝）' }
    '-1978335215' { return '安装包哈希校验不匹配' }
    '0X8A150011'  { return '安装包哈希校验不匹配' }
    '-1978335191' { return '未找到适用于当前系统的安装程序' }
    '0X8A150029'  { return '未找到适用于当前系统的安装程序' }
    '-1978335216' { return '安装失败或程序正在运行' }
    '0X8A150010'  { return '安装失败或程序正在运行' }
    '-1978335188' { return '部分包升级失败或被跳过' }
    '0X8A15002C'  { return '部分包升级失败或被跳过' }
    default       { return '' }
  }
}

function Resolve-WindowsTerminalPath {
  $cmd = Get-Command -Name 'wt.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source -PathType Leaf)) {
    return $cmd.Source
  }
  if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    $aliasPath = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\wt.exe'
    if (Test-Path -LiteralPath $aliasPath -PathType Leaf) {
      return $aliasPath
    }
  }
  return $null
}

function Start-PackageUpgradeTerminal {
  param(
    [string]$TerminalScriptPath = (Join-Path $PSScriptRoot 'run-upgrade-terminal.ps1'),
    [scriptblock]$WtResolver = $null,
    [scriptblock]$ShellResolver = $null,
    [scriptblock]$ProcessStarter = $null
  )
  $resolveWt = if ($WtResolver) { $WtResolver } else { { Resolve-WindowsTerminalPath } }
  $resolveShell = if ($ShellResolver) { $ShellResolver } else {
    {
      $pwshCmd = Get-Command -Name 'pwsh.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
      if ($pwshCmd -and $pwshCmd.Source -and (Test-Path -LiteralPath $pwshCmd.Source -PathType Leaf)) {
        return $pwshCmd.Source
      }
      return (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe')
    }
  }
  $starter = if ($ProcessStarter) { $ProcessStarter } else {
    {
      param($FilePath, $Arguments)
      Start-Process -FilePath $FilePath -ArgumentList $Arguments -ErrorAction Stop | Out-Null
    }
  }

  $wtPath = & $resolveWt
  $shellExe = [string](& $resolveShell)
  if ($wtPath) {
    $argList = @('new-tab', '--title', 'AxionBox 软件升级', $shellExe, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $TerminalScriptPath)
    & $starter ([string]$wtPath) $argList
    return @{
      Launched  = $true
      Launcher  = 'wt'
      FilePath  = [string]$wtPath
      Arguments = $argList
    }
  }

  $fallbackArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $TerminalScriptPath)
  & $starter $shellExe $fallbackArgs
  return @{
    Launched  = $true
    Launcher  = 'console'
    FilePath  = $shellExe
    Arguments = $fallbackArgs
  }
}

function Resolve-ToolboxAutoHotkeyExecutable {
  $scoopRoots = @()
  if (-not [string]::IsNullOrWhiteSpace($env:SCOOP)) { $scoopRoots += $env:SCOOP }
  if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) { $scoopRoots += (Join-Path $env:USERPROFILE 'scoop') }
  foreach ($scoopRoot in $scoopRoots) {
    foreach ($relative in @(
        'apps\autohotkey\current\v2\AutoHotkey64.exe',
        'apps\autohotkey\current\v2\AutoHotkey32.exe',
        'apps\autohotkey\current\AutoHotkey64.exe',
        'apps\autohotkey\current\AutoHotkey32.exe'
      )) {
      $candidate = Join-Path $scoopRoot $relative
      if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
  }
  if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    foreach ($engineName in @('AutoHotkey64.exe', 'AutoHotkey32.exe')) {
      $candidate = Join-Path $env:LOCALAPPDATA "Programs\AutoHotkey\v2\$engineName"
      if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
  }
  if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
    foreach ($candidate in @(
        (Join-Path $env:ProgramFiles 'AutoHotkey\v2\AutoHotkey64.exe'),
        (Join-Path $env:ProgramFiles 'AutoHotkey\v2\AutoHotkey32.exe'),
        (Join-Path $env:ProgramFiles 'AutoHotkey\v2\AutoHotkey.exe')
      )) {
      if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
  }
  $cmd = Get-Command -Name 'AutoHotkey64.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source -PathType Leaf)) {
    return $cmd.Source
  }
  return $null
}

function Invoke-ToolboxOwnedAhkStopAndCheck {
  param(
    [string]$RepoRoot = ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..')))
  )
  $mainScript = Join-Path $RepoRoot 'ahk\main.ahk'
  if (-not (Test-Path -LiteralPath $mainScript -PathType Leaf)) {
    return @{ CanUpdate = $false; Stopped = $false; Reason = "未找到仓库入口脚本: $mainScript" }
  }
  $toolboxProcessPs1 = Join-Path $RepoRoot 'tools\startup\AxionBoxProcess.ps1'
  if (-not (Test-Path -LiteralPath $toolboxProcessPs1 -PathType Leaf)) {
    return @{ CanUpdate = $false; Stopped = $false; Reason = '缺少 AxionBoxProcess.ps1 校验脚本' }
  }
  . $toolboxProcessPs1
  $resolvedMainScript = (Resolve-Path -LiteralPath $mainScript).Path

  try {
    $allAhk = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object { $_.Name -like 'AutoHotkey*.exe' })
  } catch {
    return @{ CanUpdate = $false; Stopped = $false; Reason = '无法查询 AutoHotkey 进程命令行（CIM 被拒绝）' }
  }

  $foreign = @()
  $owned = @()
  foreach ($proc in $allAhk) {
    if (-not $proc.CommandLine) {
      return @{ CanUpdate = $false; Stopped = $false; Reason = "无法确认 PID $($proc.ProcessId) 是否属于本仓库，已中止自动关闭" }
    }
    if (Test-ToolboxMainScriptCommandLine -CommandLine $proc.CommandLine -MainScript $resolvedMainScript) {
      $owned += $proc
    } else {
      $foreign += $proc
    }
  }

  if ($foreign.Count -gt 0) {
    $ids = ($foreign | ForEach-Object { $_.ProcessId }) -join ', '
    return @{ CanUpdate = $false; Stopped = $false; Reason = "检测到非本仓库 AutoHotkey 进程（PID: $ids），已保留不关闭" }
  }

  if ($owned.Count -eq 0) {
    return @{ CanUpdate = $true; Stopped = $false; Reason = '当前无运行中的 AutoHotkey 进程' }
  }

  foreach ($proc in $owned) {
    try { Stop-Process -Id $proc.ProcessId -Force -ErrorAction Stop } catch {}
  }
  Start-Sleep -Milliseconds 300
  return @{ CanUpdate = $true; Stopped = $true; Reason = ("已停止工具箱 main.ahk (PID: " + (($owned | ForEach-Object { $_.ProcessId }) -join ', ') + ")") }
}

function Start-ToolboxOwnedAhk {
  param(
    [string]$RepoRoot = ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..')))
  )
  $mainScript = Join-Path $RepoRoot 'ahk\main.ahk'
  if (-not (Test-Path -LiteralPath $mainScript -PathType Leaf)) {
    return @{ Started = $false; Message = "未找到入口脚本: $mainScript" }
  }
  $resolvedMainScript = (Resolve-Path -LiteralPath $mainScript).Path
  $exe = Resolve-ToolboxAutoHotkeyExecutable
  if (-not $exe) {
    return @{ Started = $false; Message = '未找到 AutoHotkey v2 可执行文件' }
  }
  $workDir = Split-Path -Path $resolvedMainScript -Parent
  $cmdLine = '"{0}" "{1}"' -f $exe, $resolvedMainScript

  $started = $false
  try {
    $createResult = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
      CommandLine      = $cmdLine
      CurrentDirectory = $workDir
    } -ErrorAction Stop
    if ($createResult.ReturnValue -eq 0) {
      $started = $true
    }
  } catch {}

  if (-not $started) {
    try {
      Start-Process -FilePath $exe -ArgumentList @((ConvertTo-PackageUpgradeArgument $resolvedMainScript)) -WorkingDirectory $workDir -ErrorAction Stop | Out-Null
      $started = $true
    } catch {
      return @{ Started = $false; Message = $_.Exception.Message }
    }
  }

  Start-Sleep -Milliseconds 500
  $toolboxProcessPs1 = Join-Path $RepoRoot 'tools\startup\AxionBoxProcess.ps1'
  if (Test-Path -LiteralPath $toolboxProcessPs1 -PathType Leaf) {
    try {
      . $toolboxProcessPs1
      $alive = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {
        $_.Name -like 'AutoHotkey*.exe' -and $_.CommandLine -and
        (Test-ToolboxMainScriptCommandLine -CommandLine $_.CommandLine -MainScript $resolvedMainScript)
      })
      if ($alive.Count -gt 0) {
        $pids = ($alive | ForEach-Object { $_.ProcessId } | Sort-Object -Unique) -join ', '
        return @{ Started = $true; Message = "PID: $pids" }
      }
    } catch {}
  }

  return @{ Started = $true; Message = [IO.Path]::GetFileName($exe) }
}

function Format-PackageUpgradeLine {
  param(
    [string]$Line = ''
  )
  $picked = Strip-AnsiAndCollapseCr -Line $Line
  if ($picked.Length -eq 0) {
    return $null
  }

  # Drop pure spinners, block progress bars, transfer counters, and lone percentages
  if ($picked -match '^[\s\-\\|/\u2580-\u259f\u2500-\u257f\.]+$') {
    return $null
  }
  if ($picked -match '^\d+(?:\.\d+)?\s*(?:B|KB|MB|GB|TB)\s*/\s*\d+(?:\.\d+)?\s*(?:B|KB|MB|GB|TB)$') {
    return $null
  }
  if ($picked -match '^\d+%$') {
    return $null
  }
  return $picked
}

function Get-WingetExitClassification {
  param(
    [Parameter(Mandatory = $true)]
    [int]$ExitCode,
    [string]$OutputText = ''
  )
  switch ($ExitCode) {
    0 { return 'ok' }
    -1978335189 { return 'up_to_date' }     # 0x8A15002B UPDATE_NOT_APPLICABLE
    -1978335212 { return 'up_to_date' }     # 0x8A150014 NO_APPLICATIONS_FOUND
    -1978335188 { return 'partial_failure' } # 0x8A15002C UPDATE_ALL_HAS_FAILURE
    default { return 'failed' }
  }
}

function Get-HeldScoopApps {
  param(
    [string]$ScoopRoot = ''
  )
  $root = if (-not [string]::IsNullOrWhiteSpace($ScoopRoot)) {
    $ScoopRoot
  } elseif (-not [string]::IsNullOrWhiteSpace($env:SCOOP)) {
    $env:SCOOP
  } elseif (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
    Join-Path $env:USERPROFILE 'scoop'
  } else {
    ''
  }

  if (-not $root) {
    return @()
  }
  $appsDir = Join-Path $root 'apps'
  if (-not (Test-Path -LiteralPath $appsDir -PathType Container)) {
    return @()
  }

  $held = [System.Collections.Generic.List[string]]::new()
  foreach ($dir in (Get-ChildItem -LiteralPath $appsDir -Directory -ErrorAction SilentlyContinue)) {
    $installJson = Join-Path $dir.FullName 'current\scoop-install.json'
    if (-not (Test-Path -LiteralPath $installJson -PathType Leaf)) {
      $installJson = Join-Path $dir.FullName 'current\install.json'
    }
    if (-not (Test-Path -LiteralPath $installJson -PathType Leaf)) {
      continue
    }
    try {
      $raw = [IO.File]::ReadAllText($installJson, [Text.Encoding]::UTF8)
      $meta = $raw | ConvertFrom-Json
      if ($meta -and $meta.hold -eq $true) {
        $held.Add($dir.Name)
      }
    } catch {
      # Ignore unreadable/corrupt individual install.json metadata
    }
  }
  $sorted = @($held | Sort-Object)
  return $sorted
}

function Test-IsElevatedProcess {
  try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
  } catch {
    return $false
  }
}

function Resolve-ScoopInvocation {
  $candidatesPs1 = [System.Collections.Generic.List[string]]::new()
  $candidatesCmd = [System.Collections.Generic.List[string]]::new()

  if (-not [string]::IsNullOrWhiteSpace($env:SCOOP)) {
    $candidatesPs1.Add((Join-Path $env:SCOOP 'shims\scoop.ps1'))
    $candidatesCmd.Add((Join-Path $env:SCOOP 'shims\scoop.cmd'))
  }
  if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
    $candidatesPs1.Add((Join-Path $env:USERPROFILE 'scoop\shims\scoop.ps1'))
    $candidatesCmd.Add((Join-Path $env:USERPROFILE 'scoop\shims\scoop.cmd'))
  }

  $ps1Cmd = Get-Command -Name 'scoop.ps1' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($ps1Cmd -and $ps1Cmd.Source) {
    $candidatesPs1.Add($ps1Cmd.Source)
  }
  $cmdShim = Get-Command -Name 'scoop.cmd' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmdShim -and $cmdShim.Source) {
    $candidatesCmd.Add($cmdShim.Source)
  }

  foreach ($path in $candidatesPs1) {
    if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
      $pwshCmd = Get-Command -Name 'pwsh.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
      $hostExe = if ($pwshCmd -and $pwshCmd.Source) {
        $pwshCmd.Source
      } else {
        Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
      }
      return @{
        FilePath   = $hostExe
        PrefixArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $path)
        ScriptPath = $path
        Kind       = 'ps1'
      }
    }
  }

  foreach ($path in $candidatesCmd) {
    if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
      return @{
        FilePath   = $path
        PrefixArgs = @()
        Kind       = 'cmd'
      }
    }
  }

  return $null
}

function Build-ScoopCommandArguments {
  param(
    [Parameter(Mandatory = $true)]
    [hashtable]$Scoop,
    [string[]]$ScoopArgs = @()
  )
  if ($Scoop.Kind -eq 'ps1' -and -not [string]::IsNullOrWhiteSpace([string]$Scoop.ScriptPath)) {
    $escapedScript = ([string]$Scoop.ScriptPath).Replace("'", "''")
    $quotedArgs = @($ScoopArgs | ForEach-Object { "'" + ([string]$_).Replace("'", "''") + "'" })
    $invokePart = if ($quotedArgs.Count -gt 0) {
      "& '$escapedScript' " + ($quotedArgs -join ' ')
    } else {
      "& '$escapedScript'"
    }
    $cmd = "[Console]::InputEncoding=[Console]::OutputEncoding=[System.Text.UTF8Encoding]::new(`$false); `$OutputEncoding=[System.Text.UTF8Encoding]::new(`$false); $invokePart; exit `$LASTEXITCODE"
    return @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $cmd)
  }
  $prefix = if ($Scoop.PrefixArgs) { @($Scoop.PrefixArgs) } else { @() }
  return @($prefix) + @($ScoopArgs)
}

function Resolve-WingetPath {
  $cmd = Get-Command -Name 'winget.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source -PathType Leaf)) {
    return $cmd.Source
  }
  if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    $aliasPath = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe'
    if (Test-Path -LiteralPath $aliasPath -PathType Leaf) {
      return $aliasPath
    }
  }
  return $null
}

function ConvertTo-PackageUpgradeArgument {
  param(
    [AllowEmptyString()]
    [string]$Value
  )
  if ($null -eq $Value -or $Value.Length -eq 0) {
    return '""'
  }
  if ($Value -notmatch '[\s"]') {
    return $Value
  }
  $escaped = $Value -replace '(\\+)"', '$1$1\"'
  $escaped = $escaped -replace '(\\+)$', '$1$1'
  $escaped = $escaped -replace '"', '\"'
  return '"' + $escaped + '"'
}

