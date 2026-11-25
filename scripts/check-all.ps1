#requires -Version 7
# Runs every pack-level check. Exit code 1 if any fails.
$failed = 0
foreach ($s in 'check-spec-completeness.ps1', 'check-traceability.ps1') {
  Write-Host "== $s" -ForegroundColor Cyan
  & (Join-Path $PSScriptRoot $s)
  if ($LASTEXITCODE -ne 0) { $failed++ }
}
exit $(if ($failed) { 1 } else { 0 })
