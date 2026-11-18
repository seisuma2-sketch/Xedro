<#
.SYNOPSIS
  Inject / remove the RUNNING / IDLE status badge in the Claude Code extension webview.

.DESCRIPTION
  Appends badge.js to webview/index.js and badge.css to webview/index.css of every
  installed anthropic.claude-code-* extension (Antigravity and VS Code), wrapped in
  marker comments. The original file is backed up once as *.ccbadge.bak.
  Re-running Apply is idempotent (the old injected block is replaced).
  Rollback removes exactly the marker block and deletes the backup.
  After Apply / Rollback run "Developer: Reload Window" in the editor.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File cc-status-badge.ps1 -Action Apply
  powershell -NoProfile -ExecutionPolicy Bypass -File cc-status-badge.ps1 -Action Rollback
  powershell -NoProfile -ExecutionPolicy Bypass -File cc-status-badge.ps1 -Action Status
#>
[CmdletBinding()]
param(
    [ValidateSet('Apply', 'Rollback', 'Status')]
    [string]$Action = 'Status',
    [string[]]$ExtensionsRoot = @(
        (Join-Path $env:USERPROFILE '.antigravity-ide\extensions'),
        (Join-Path $env:USERPROFILE '.antigravity\extensions'),
        (Join-Path $env:USERPROFILE '.vscode\extensions')
    )
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

# Latin-1 maps every byte 1:1 to a char, so string edits never corrupt the UTF-8 bundle.
$Latin1 = [System.Text.Encoding]::GetEncoding(28591)
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$BeginMarker = "`n/*__CC_STATUS_BADGE_BEGIN__*/`n"
$EndMarker = "`n/*__CC_STATUS_BADGE_END__*/`n"
$BackupSuffix = '.ccbadge.bak'

function Read-Raw([string]$Path) {
    return $Latin1.GetString([System.IO.File]::ReadAllBytes($Path))
}

function Write-Raw([string]$Path, [string]$Text) {
    $tmp = "$Path.ccbadge.tmp"
    [System.IO.File]::WriteAllBytes($tmp, $Latin1.GetBytes($Text))
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}

function Remove-Block([string]$Text) {
    $b = $Text.LastIndexOf($BeginMarker, [System.StringComparison]::Ordinal)
    if ($b -lt 0) { return $Text }
    $e = $Text.IndexOf($EndMarker, $b, [System.StringComparison]::Ordinal)
    if ($e -lt 0) { return $Text.Substring(0, $b) }
    return $Text.Substring(0, $b) + $Text.Substring($e + $EndMarker.Length)
}

function Get-Targets {
    foreach ($root in $ExtensionsRoot) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        Get-ChildItem -LiteralPath $root -Directory -Filter 'anthropic.claude-code-*' |
            ForEach-Object {
                $wv = Join-Path $_.FullName 'webview'
                $js = Join-Path $wv 'index.js'
                $css = Join-Path $wv 'index.css'
                if ((Test-Path -LiteralPath $js) -and (Test-Path -LiteralPath $css)) {
                    [pscustomobject]@{ Name = $_.FullName; Js = $js; Css = $css }
                }
            }
    }
}

function Patch-File([string]$Path, [string]$PayloadUtf8) {
    $raw = Read-Raw $Path
    $bak = $Path + $BackupSuffix
    if (-not (Test-Path -LiteralPath $bak) -and $raw.IndexOf($BeginMarker, [System.StringComparison]::Ordinal) -lt 0) {
        Copy-Item -LiteralPath $Path -Destination $bak
    }
    $clean = Remove-Block $raw
    $payload = $Latin1.GetString($Utf8NoBom.GetBytes($PayloadUtf8))
    Write-Raw $Path ($clean + $BeginMarker + $payload + $EndMarker)
}

function Unpatch-File([string]$Path) {
    $raw = Read-Raw $Path
    $bak = $Path + $BackupSuffix
    $clean = Remove-Block $raw
    if ($clean.Length -ne $raw.Length) { Write-Raw $Path $clean }
    if (Test-Path -LiteralPath $bak) {
        $bakLen = (Get-Item -LiteralPath $bak).Length
        if ((Get-Item -LiteralPath $Path).Length -ne $bakLen) {
            Write-Warning "Size mismatch after strip, restoring backup: $Path"
            Copy-Item -LiteralPath $bak -Destination $Path -Force
        }
        Remove-Item -LiteralPath $bak -Force
    }
    return ($clean.Length -ne $raw.Length)
}

function Test-Patched([string]$Path) {
    return (Read-Raw $Path).IndexOf($BeginMarker, [System.StringComparison]::Ordinal) -ge 0
}

$targets = @(Get-Targets)
if ($targets.Count -eq 0) {
    Write-Host '[ FAIL ] No anthropic.claude-code-* extension with webview/index.js found.'
    exit 1
}

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$failed = 0

switch ($Action) {
    'Apply' {
        $jsPayload = [System.IO.File]::ReadAllText((Join-Path $here 'badge.js'), $Utf8NoBom)
        $cssPayload = [System.IO.File]::ReadAllText((Join-Path $here 'badge.css'), $Utf8NoBom)
        foreach ($t in $targets) {
            try {
                Patch-File $t.Js $jsPayload
                Patch-File $t.Css $cssPayload
                Write-Host "[ OK ] Patched  $($t.Name)"
            } catch {
                $failed++
                Write-Host "[ FAIL ] $($t.Name): $($_.Exception.Message)"
            }
        }
        Write-Host '[ INFO ] Run "Developer: Reload Window" in the editor to load the badge.'
    }
    'Rollback' {
        foreach ($t in $targets) {
            try {
                $a = Unpatch-File $t.Js
                $b = Unpatch-File $t.Css
                if ($a -or $b) { Write-Host "[ OK ] Restored $($t.Name)" }
                else { Write-Host "[ INFO ] Not patched $($t.Name)" }
            } catch {
                $failed++
                Write-Host "[ FAIL ] $($t.Name): $($_.Exception.Message)"
            }
        }
        Write-Host '[ INFO ] Run "Developer: Reload Window" in the editor to unload the badge.'
    }
    'Status' {
        foreach ($t in $targets) {
            $js = Test-Patched $t.Js
            $css = Test-Patched $t.Css
            $mark = if ($js -and $css) { '[ OK ] patched  ' } elseif ($js -or $css) { '[ WARN ] partial ' } else { '[ INFO ] original' }
            Write-Host "$mark $($t.Name)"
        }
    }
}

if ($failed -gt 0) { exit 1 }
exit 0
