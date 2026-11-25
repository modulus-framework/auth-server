#requires -Version 7
<#
.SYNOPSIS  Verifies BRS -> spec traceability.
.DESCRIPTION
  1. Every requirement ID found in BRS-v1.0-original.md (PLT/RLM/USR/SEC/BR/AC) has a row in traceability.csv.
  2. No row is UNMAPPED; every P0 row has FR ids (or is an AC mapped to scenarios / an outline spec).
  3. Every FR id and scenario id referenced in the CSV exists in the specs.
  4. Prints a summary by release.
  Exit code 1 on errors.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$brs = Get-Content (Join-Path $root 'docs/requirements/BRS-v1.0-original.md')
$ids = New-Object System.Collections.Generic.HashSet[string]
foreach ($l in $brs) { if ($l -match '^\| ((?:PLT|RLM|USR|SEC|BR|AC)-\d{3}) \|') { [void]$ids.Add($Matches[1]) } }
$csv = Import-Csv (Join-Path $root 'docs/requirements/traceability.csv')
$errors = New-Object System.Collections.Generic.List[string]
$rowIds = $csv | ForEach-Object { $_.brs_id }
foreach ($i in $ids) { if ($i -notin $rowIds) { $errors.Add("$i is in the BRS but not in traceability.csv") } }
foreach ($r in $rowIds) { if (-not $ids.Contains($r)) { $errors.Add("$r is in traceability.csv but not in the BRS") } }

# collect FRs and scenarios from specs
$frs = New-Object System.Collections.Generic.HashSet[string]; $ass = New-Object System.Collections.Generic.HashSet[string]
$outline = New-Object System.Collections.Generic.HashSet[string]
foreach ($d in Get-ChildItem (Join-Path $root 'specs') -Directory) {
  $t = Get-Content (Join-Path $d.FullName 'spec.md') -Raw
  if ($t -match 'Status\*\*:\s*Outline') { [void]$outline.Add($d.Name.Substring(0, 3)); continue }
  foreach ($m in [regex]::Matches($t, '(?m)^- \*\*(FR-[A-Z]+-\d{3})\*\*')) { [void]$frs.Add($m.Groups[1].Value) }
  foreach ($m in [regex]::Matches($t, '(?m)^- (AS-[A-Z]+-\d{2}) \[')) { [void]$ass.Add($m.Groups[1].Value) }
}
foreach ($r in $csv) {
  if ($r.status -eq 'UNMAPPED') { $errors.Add("$($r.brs_id) is UNMAPPED") }
  if ($r.priority -eq 'P0' -and $r.status -eq 'specified' -and [string]::IsNullOrWhiteSpace($r.fr_ids) -and $r.type -ne 'AC') { $errors.Add("$($r.brs_id) (P0) has no FR") }
  if ($r.type -eq 'AC' -and $r.status -eq 'specified' -and [string]::IsNullOrWhiteSpace($r.scenario_ids)) { $errors.Add("$($r.brs_id) has no scenario") }
  if ($r.type -eq 'AC' -and $r.status -eq 'outline' -and $r.owning_spec -notin $outline) { $errors.Add("$($r.brs_id) outline spec $($r.owning_spec) not found") }
  foreach ($f in ($r.fr_ids -split ' ' | Where-Object { $_ })) { if (-not $frs.Contains($f)) { $errors.Add("$($r.brs_id) references unknown $f") } }
  foreach ($a in ($r.scenario_ids -split ' ' | Where-Object { $_ })) { if (-not $ass.Contains($a)) { $errors.Add("$($r.brs_id) references unknown $a") } }
}
# FRs with no BRS id (section-only references)
$traced = New-Object System.Collections.Generic.HashSet[string]
foreach ($r in $csv) { foreach ($f in ($r.fr_ids -split ' ' | Where-Object { $_ })) { [void]$traced.Add($f) } }
$sectionOnly = @($frs | Where-Object { -not $traced.Contains($_) } | Sort-Object)

Write-Host ("BRS requirement IDs: {0}; CSV rows: {1}; FRs: {2}; scenarios: {3}" -f $ids.Count, @($csv).Count, $frs.Count, $ass.Count)
$csv | Group-Object release | Sort-Object Name | ForEach-Object { Write-Host ("  release {0}: {1} rows" -f $_.Name, $_.Count) }
$csv | Group-Object status | ForEach-Object { Write-Host ("  status {0}: {1}" -f $_.Name, $_.Count) }
Write-Host ("FRs traced only to BRS sections/findings (no ID): {0} -> {1}" -f $sectionOnly.Count, ($sectionOnly -join ', '))
if ($errors.Count -gt 0) { $errors | ForEach-Object { Write-Host "ERROR $_" -ForegroundColor Red }; exit 1 }
Write-Host 'OK: traceability is complete.' -ForegroundColor Green
exit 0
