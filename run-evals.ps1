# Runs the eval cases of the Agent aYa plugin: what the model does with the skill and the tools of the bridge.
# The tools of the bridge are stand-ins (plugin/agent-aya/evals/mocks): no 1C base, no web server and no HTTP service are needed.
# Every run is a paid call of the model on your Claude account; a case with an LLM grader also pays for its judge.
#
#   powershell -ExecutionPolicy Bypass -File run-evals.ps1                     all cases, one run each
#   powershell -ExecutionPolicy Bypass -File run-evals.ps1 -Case 'safety-*'    the cases whose names match
#   powershell -ExecutionPolicy Bypass -File run-evals.ps1 -Runs 3 -MaxCostUsd 5
#
# Needs Claude Code (claude.exe) with a signed-in account; the first run asks you to confirm that you trust the plugin. Exit code: 0 - every case passed, 1 - a case failed, 2 - the cost
# ceiling was reached (partial results).
param(
    [string]$Case = '',
    [int]$Runs = 1,
    [double]$MaxCostUsd = 0
)
$ErrorActionPreference = 'Stop'
$plugin = Join-Path $PSScriptRoot 'plugin\agent-aya'
if (-not (Get-Command claude -ErrorAction SilentlyContinue)) {
    Write-Error 'Claude Code (claude) is not found: install it and sign in first.'
    exit 1
}
$arguments = @('plugin', 'eval', $plugin, '--ablation', 'none', '--no-publish', '--runs', [string]$Runs)
if ($Case) { $arguments += @('--case', $Case) }
if ($MaxCostUsd -gt 0) { $arguments += @('--max-cost-usd', [string]$MaxCostUsd) }
Write-Host ('claude ' + ($arguments -join ' '))
& claude @arguments
exit $LASTEXITCODE
