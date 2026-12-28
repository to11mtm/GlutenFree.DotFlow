# Runs every scenario, one after the other, and never two at a time. About 3 hours (estimated); Docker has to run.
# Nothing else should use the machine meanwhile. The engine's log goes nowhere; the results go to the folder.
param(
    [string]$Out = "benchmark-results/$(Get-Date -Format 'yyyyMMdd-HHmm')",
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
dotnet build "$root/benchmarks/Workflow.Benchmarks" -c Release -clp:ErrorsOnly -v q
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$exe = "$root/benchmarks/Workflow.Benchmarks/bin/Release/net10.0/Workflow.Benchmarks.dll"
$extra = if ($Smoke) { @('--smoke') } else { @() }
foreach ($scenario in 'shapes', 'concurrency', 'matrix', 'sustained', 'payload', 'echo', 'loop-limit', 'wal', 'logging', 'phases', 'growth', 'cluster', 'checkpoints', 'parked', 'due', 'history', 'variables', 'writes', 'api') {
    dotnet $exe $scenario --out $Out @extra 1>$null
    if ($LASTEXITCODE -ne 0) { Write-Warning "$scenario failed; going on with the next one" }
}

$job = if ($Smoke) { @('--job', 'Dry') } else { @('--job', 'Short') }
dotnet $exe micro --filter '*' --artifacts "$Out/micro" @job
