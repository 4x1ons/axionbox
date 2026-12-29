# This wrapper and its Python child stay inside the caller's required Windows Job.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidatePattern('^[A-Za-z0-9_-]{1,120}$')][string]$RequestId,
    [Parameter(Mandatory=$true)][string]$ResultFile,
    [Parameter(Mandatory=$true)][uint32]$BaselineSequence,
    [string]$ImageFile='',
    [string]$CliPath=''
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'OcrHost.ps1')
. (Join-Path $PSScriptRoot '..\..\AxionBoxControls.ps1')

function Invoke-OcrCli {
    param([string]$CliExe, [string[]]$CliArgs)
    if ([IO.Path]::GetExtension($CliExe) -in @('.cmd', '.bat')) {
        $cmdExe = Join-Path $env:SystemRoot 'System32\cmd.exe'
        $quoted = (@($CliExe) + $CliArgs | ForEach-Object {
            if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
        }) -join ' '
        return (& $cmdExe /c $quoted | Out-String)
    }
    return (& $CliExe @CliArgs | Out-String)
}

function Write-OcrWorkflowResult {
    param([string]$Path, [string]$Id, [string]$Status, [string]$Text = '', [string]$Kind = 'none')
    $tmp = "$Path.$PID.tmp"
    $payload = "version=1`nrequest_id=$Id`nstatus=$Status`nerror_kind=$Kind`ntext=$Text"
    try {
        [IO.File]::WriteAllText($tmp, $payload, [Text.UTF8Encoding]::new($false))
        Move-Item -LiteralPath $tmp -Destination $Path -Force
    } finally {
        if (Test-Path -LiteralPath $tmp -PathType Leaf) {
            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
        }
    }
}

$repoRoot = Split-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) -Parent
if(-not(Test-ToolboxModuleEnabled -Module ocr -RepoRoot $repoRoot)){
    Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'cancelled'
    exit 0
}

$ocrMode = 'rapidocr'
$cfgPath = Join-Path $PSScriptRoot 'config.toml'
if (Test-Path -LiteralPath $cfgPath -PathType Leaf) {
    try {
        $cfgText = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8
        if ($cfgText -match '(?m)^\s*ocr\s*=\s*"([^"]+)"') {
            $parsedMode = $Matches[1].Trim().ToLowerInvariant()
            if ($parsedMode -in @('winrt', 'auto', 'rapidocr')) {
                $ocrMode = $parsedMode
            }
        }
    } catch {
        $ocrMode = 'rapidocr'
    }
}

$cliExe = if ($CliPath) { $CliPath } else { Join-Path $repoRoot 'out\axionbox-cli.exe' }
if ($ocrMode -in @('winrt', 'auto') -and (Test-Path -LiteralPath $cliExe -PathType Leaf)) {
    $targetImage = ''
    $ownsTemp = $false
    $tmpPng = ''
    try {
        if ($ImageFile) {
            $targetImage = $ImageFile
        } else {
            if ($BaselineSequence -eq 0) {
                Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'error' -Kind 'host'
                exit 1
            }
            if (-not ([System.Management.Automation.PSTypeName]'OcrWorkflowClipSeq').Type) {
                Add-Type -TypeDefinition @"
using System.Runtime.InteropServices;
public static class OcrWorkflowClipSeq {
    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();
}
"@
            }
            $tmpPng = Join-Path ([IO.Path]::GetTempPath()) ("axionbox-ocr-wf-{0}.png" -f [guid]::NewGuid().ToString('N'))
            $baseline = $BaselineSequence
            $deadline = [DateTime]::UtcNow.AddSeconds(30)
            while ([DateTime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 60
                $seq = [OcrWorkflowClipSeq]::GetClipboardSequenceNumber()
                if ($seq -eq $baseline) { continue }
                $baseline = $seq
                $null = & $cliExe clipboard-save-image --out $tmpPng
                if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $tmpPng -PathType Leaf)) {
                    $targetImage = $tmpPng
                    $ownsTemp = $true
                    break
                }
            }
            if (-not $targetImage) {
                Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'cancelled'
                exit 0
            }
        }

        Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'recognizing'
        if ($ocrMode -eq 'winrt') {
            $raw = Invoke-OcrCli -CliExe $cliExe -CliArgs @('ocr-winrt', '--image', $targetImage)
            if ($LASTEXITCODE -ne 0) {
                Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'error' -Kind 'recognition'
                exit 1
            }
            $text = $raw.Trim()
            Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status $(if ($text) { 'ok' } else { 'empty' }) -Text $text
            exit 0
        }

        $rawJson = (Invoke-OcrCli -CliExe $cliExe -CliArgs @('ocr-tiered', '--repo', $repoRoot, '--image', $targetImage, '--fallback-rapidocr')).Trim()
        $parsed = $null
        try { if ($rawJson) { $parsed = $rawJson | ConvertFrom-Json } } catch { $parsed = $null }
        if ($parsed -and $parsed.ok) {
            $text = if ($parsed.text) { ([string]$parsed.text).Trim() } else { '' }
            Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status $(if ($text) { 'ok' } else { 'empty' }) -Text $text
            exit 0
        }
        if ($parsed -and (-not $parsed.ok) -and (-not $parsed.error)) {
            Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'empty'
            exit 0
        }
        Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'error' -Kind 'recognition'
        exit 1
    } catch {
        Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'error' -Kind 'recognition'
        exit 1
    } finally {
        if ($ownsTemp -and $tmpPng -and (Test-Path -LiteralPath $tmpPng -PathType Leaf)) {
            Remove-Item -LiteralPath $tmpPng -Force -ErrorAction SilentlyContinue
        }
    }
}

try {
    $spec=Get-OcrLaunchSpec -ModuleDirectory $PSScriptRoot
    if(-not $spec -or $spec.Kind -ne 'base-host'){throw 'Matching OCR base environment is required'}
    $python=Join-Path (Split-Path $spec.Python -Parent) 'python.exe'
    if(-not (Test-Path -LiteralPath $python -PathType Leaf)){throw 'Matching console interpreter is missing'}
    $arguments=@('-I','-S',$spec.Script,'--workflow','--request-id',$RequestId,
        '--result-file',$ResultFile,'--baseline-sequence',"$BaselineSequence")
    if($ImageFile){$arguments+=@('--image-file',$ImageFile)}
    & $python @arguments
    exit $LASTEXITCODE
} catch {
    # Deliver a fixed error protocol; no private exception/output is exported.
    Write-OcrWorkflowResult -Path $ResultFile -Id $RequestId -Status 'error' -Kind 'host'
    exit 1
}
