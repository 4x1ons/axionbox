param(
    [string]$Title = "AxionBox",
    [string]$Message = ""
)

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$cliExe = Join-Path $repoRoot 'out\axionbox-cli.exe'
if (Test-Path -LiteralPath $cliExe -PathType Leaf) {
    try {
        & $cliExe toast --title $Title --message $Message
        if ($LASTEXITCODE -eq 0) { exit 0 }
    } catch {}
}

try {
    $appId = "AxionBox"
    $aumidKey = "HKCU:\Software\Classes\AppUserModelId\$appId"
    if (-not (Test-Path -LiteralPath $aumidKey)) {
        New-Item -Path $aumidKey -Force | Out-Null
    }
    Set-ItemProperty -Path $aumidKey -Name 'DisplayName' -Value 'AxionBox' -Type String
    Set-ItemProperty -Path $aumidKey -Name 'IconBackgroundColor' -Value '0' -Type String
    $localIcon = if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'axionbox\axionbox-logo.png' } else { '' }
    $repoIcon = Join-Path $repoRoot 'tools\ime-hud-winui\Assets\axionbox-logo.png'
    $iconUri = if ($localIcon -and (Test-Path -LiteralPath $localIcon -PathType Leaf)) { $localIcon } elseif (Test-Path -LiteralPath $repoIcon -PathType Leaf) { $repoIcon } else { '' }
    if ($iconUri) {
        Set-ItemProperty -Path $aumidKey -Name 'IconUri' -Value $iconUri -Type String
    }

    [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null
    [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null

    $escapedT = [System.Security.SecurityElement]::Escape($Title)
    $escapedM = [System.Security.SecurityElement]::Escape($Message)

    $xml = [Windows.Data.Xml.Dom.XmlDocument]::new()
    $toastXml = @"
<toast duration="short">
    <visual>
        <binding template="ToastGeneric">
            <text>$escapedT</text>
            <text>$escapedM</text>
        </binding>
    </visual>
</toast>
"@
    $xml.LoadXml($toastXml)
    $toast = [Windows.UI.Notifications.ToastNotification]::new($xml)
    # 固定 Tag/Group，新结果覆盖旧结果，避免连按把 Toast 排成一串。
    $toast.Tag = "axionbox"
    $toast.Group = "axionbox"
    try {
        [Windows.UI.Notifications.ToastNotificationManager]::History.RemoveGroup("axionbox", $appId)
    } catch {}
    $notifier = [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId)
    $notifier.Show($toast)
} catch {}
