#requires -Version 7
<#
.SYNOPSIS  Verifies the spec pack is structurally complete and internally consistent.
.DESCRIPTION
  Checks (exit code 1 on any ERROR):
   1. Every non-outline spec has plan.md, tasks.md, data-model.md, quickstart.md, contracts/.
   2. Every FR has >= 1 Given/When/Then scenario; every scenario references an existing FR; every FR appears in tasks.md.
   3. Abuse cases AB-01..AB-22 are cited by at least one spec.
   4. ADR files are numbered contiguously.
   5. Relative Markdown links resolve.
   6. Reports [NEEDS CLARIFICATION] counts per spec (ERROR with -Strict).
.EXAMPLE   pwsh scripts/check-spec-completeness.ps1 [-Strict]
#>
param([switch]$Strict)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$errors = New-Object System.Collections.Generic.List[string]
$warn = New-Object System.Collections.Generic.List[string]
$specDirs = Get-ChildItem (Join-Path $root 'specs') -Directory | Sort-Object Name
$citedAb = @{}
$totalFr = 0; $totalAs = 0; $totalNc = 0

foreach ($d in $specDirs) {
  $spec = Join-Path $d.FullName 'spec.md'
  if (-not (Test-Path $spec)) { $errors.Add("$($d.Name): spec.md missing"); continue }
  $text = Get-Content $spec -Raw
  if ($text -match 'Status\*\*:\s*Outline') { continue }
  foreach ($f in 'plan.md', 'tasks.md', 'data-model.md', 'quickstart.md', 'contracts') {
    if (-not (Test-Path (Join-Path $d.FullName $f))) { $errors.Add("$($d.Name): missing $f") }
  }
  $frs = [regex]::Matches($text, '(?m)^- \*\*(FR-[A-Z]+-\d{3})\*\*') | ForEach-Object { $_.Groups[1].Value }
  $asLines = [regex]::Matches($text, '(?m)^- (AS-[A-Z]+-\d{2}) \[(FR-[A-Z]+-\d{3})\] (.+)$')
  $totalFr += @($frs).Count; $totalAs += $asLines.Count
  $covered = @($asLines | ForEach-Object { $_.Groups[2].Value })
  foreach ($f in $frs) { if ($f -notin $covered) { $errors.Add("$($d.Name): $f has no acceptance scenario") } }
  foreach ($a in $asLines) {
    if ($a.Groups[2].Value -notin $frs) { $errors.Add("$($d.Name): $($a.Groups[1].Value) references unknown $($a.Groups[2].Value)") }
    if ($a.Groups[3].Value -notmatch '(?i)given' -or $a.Groups[3].Value -notmatch '(?i)when' -or $a.Groups[3].Value -notmatch '(?i)then') { $errors.Add("$($d.Name): $($a.Groups[1].Value) is not Given/When/Then") }
  }
  $ids = $asLines | ForEach-Object { $_.Groups[1].Value }
  $dup = $ids | Group-Object | Where-Object Count -gt 1
  foreach ($x in $dup) { $errors.Add("$($d.Name): duplicate scenario id $($x.Name)") }
  $tasks = Get-Content (Join-Path $d.FullName 'tasks.md') -Raw
  foreach ($f in $frs) { if ($tasks -notmatch [regex]::Escape($f)) { $errors.Add("$($d.Name): $f missing from tasks.md") } }
  foreach ($m in [regex]::Matches($text, 'AB-\d{2}')) { $citedAb[$m.Value] = $true }
  $nc = ([regex]::Matches($text, '\[NEEDS CLARIFICATION')).Count
  $totalNc += $nc
  if ($nc -gt 0) { $msg = "$($d.Name): $nc [NEEDS CLARIFICATION] open"; if ($Strict) { $errors.Add($msg) } else { $warn.Add($msg) } }
}

foreach ($n in 1..22) { $k = 'AB-{0:00}' -f $n; if (-not $citedAb.ContainsKey($k)) { $errors.Add("$k is not cited by any spec") } }

$adrs = Get-ChildItem (Join-Path $root 'docs/architecture/adr') -Filter 'ADR-*.md' | Sort-Object Name
$expected = 1
foreach ($a in $adrs) { if ($a.Name -notmatch "^ADR-$('{0:000}' -f $expected)-") { $errors.Add("ADR numbering gap near $($a.Name) (expected $('{0:000}' -f $expected))") }; $expected++ }

$mdFiles = Get-ChildItem $root -Recurse -Filter '*.md' | Where-Object { $_.FullName -notmatch '[\\/]node_modules[\\/]' }
foreach ($f in $mdFiles) {
  $t = Get-Content $f.FullName -Raw
  $inFence = $false; $clean = New-Object System.Text.StringBuilder
  foreach ($line in ($t -split "`n")) { if ($line.TrimStart().StartsWith('```')) { $inFence = -not $inFence; continue }; if (-not $inFence) { [void]$clean.AppendLine(($line -replace '`[^`]*`', '')) } }
  foreach ($m in [regex]::Matches($clean.ToString(), '\]\(([^)\s]+)\)')) {
    $target = $m.Groups[1].Value
    if ($target -match '^(https?:|mailto:|#)') { continue }
    $path = ($target -split '#')[0]
    if ($path -eq '') { continue }
    $full = Join-Path $f.DirectoryName $path
    if (-not (Test-Path $full)) { $errors.Add("broken link in $($f.FullName.Substring($root.Length + 1)): $target") }
  }
}

Write-Host ("Specs checked: {0}; FRs: {1}; scenarios: {2}; open clarifications: {3}" -f @($specDirs).Count, $totalFr, $totalAs, $totalNc)
$warn | ForEach-Object { Write-Host "WARN  $_" -ForegroundColor Yellow }
if ($errors.Count -gt 0) { $errors | ForEach-Object { Write-Host "ERROR $_" -ForegroundColor Red }; Write-Host "$($errors.Count) error(s)"; exit 1 }
Write-Host 'OK: spec pack is complete and consistent.' -ForegroundColor Green
exit 0
