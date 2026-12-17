[CmdletBinding()]
param(
    [ValidateSet('flash-sale', 'load', 'stress', 'idempotency', 'all')]
    [string]$Scenario = 'flash-sale',

    [string]$TargetUrl = 'http://host.docker.internal:18081',

    [switch]$UseLocalK6,

    [int]$Buyers = 200,

    [int]$TicketStock = 100
)

$ErrorActionPreference = 'Stop'

$PerfDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$K6Dir = Join-Path $PerfDir 'k6'
$ResultsDir = Join-Path $PerfDir 'results'

if (-not (Test-Path -Path $ResultsDir)) {
    New-Item -ItemType Directory -Path $ResultsDir -Force | Out-Null
}

$NormalizedTargetUrl = $TargetUrl.TrimEnd('/')
$HealthBaseUrl = $NormalizedTargetUrl -replace '://host\.docker\.internal', '://127.0.0.1'
$HealthUrl = "$HealthBaseUrl/health"

Write-Host "==> Checking target health: $HealthUrl" -ForegroundColor Cyan
try {
    $healthRes = Invoke-WebRequest -Uri $HealthUrl -UseBasicParsing -TimeoutSec 5
    if ($healthRes.StatusCode -ne 200) {
        throw "HTTP $($healthRes.StatusCode)"
    }
    Write-Host "    Health OK ($($healthRes.Content.Trim()))" -ForegroundColor Green
}
catch {
    Write-Host "    [ERROR] Cannot reach $HealthUrl ($($_.Exception.Message))" -ForegroundColor Red
    Write-Host "    Hint:" -ForegroundColor Yellow
    Write-Host "      - Testing VPS: open SSH tunnel first: ssh -N -L 18081:127.0.0.1:8081 root@<VPS_IP>" -ForegroundColor Yellow
    Write-Host "      - Testing Local: start stack first: docker compose -p ticketing-perf-local -f perf/docker-compose.perf.yml up -d --build" -ForegroundColor Yellow
    exit 1
}

if (-not $UseLocalK6) {
    $dockerCmd = Get-Command docker -ErrorAction SilentlyContinue
    if ($null -eq $dockerCmd) {
        Write-Host "[ERROR] 'docker' command not found. Install Docker Desktop or pass -UseLocalK6." -ForegroundColor Red
        exit 1
    }
}
else {
    $k6Cmd = Get-Command k6 -ErrorAction SilentlyContinue
    if ($null -eq $k6Cmd) {
        Write-Host "[ERROR] 'k6' command not found. Install k6 or omit -UseLocalK6 to run via grafana/k6." -ForegroundColor Red
        exit 1
    }
}

$scenarioMap = @{
    'flash-sale'  = '01-flash-sale-spike.js'
    'load'        = '02-full-checkout-load.js'
    'stress'      = '03-stress-breakpoint.js'
    'idempotency' = '04-idempotency-storm.js'
}

if ($Scenario -eq 'all') {
    $selectedScenarios = @('idempotency', 'flash-sale', 'load', 'stress')
}
else {
    $selectedScenarios = @($Scenario)
}

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$hasFailures = $false

foreach ($key in $selectedScenarios) {
    $scriptFile = $scenarioMap[$key]
    $reportName = "$key-$timestamp.json"
    $hostReportPath = Join-Path $ResultsDir $reportName

    Write-Host ""
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host "Running scenario: $key ($scriptFile)" -ForegroundColor Cyan
    Write-Host "Target BASE_URL : $NormalizedTargetUrl" -ForegroundColor Cyan
    Write-Host "Report output   : $hostReportPath" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor Cyan

    $extraEnv = @{}
    if ($key -eq 'flash-sale') {
        $extraEnv['BUYERS'] = "$Buyers"
        $extraEnv['TICKET_STOCK'] = "$TicketStock"
    }
    elseif ($PSBoundParameters.ContainsKey('TicketStock')) {
        $extraEnv['TICKET_STOCK'] = "$TicketStock"
    }

    if ($UseLocalK6) {
        $env:BASE_URL = $NormalizedTargetUrl
        foreach ($envKey in $extraEnv.Keys) {
            Set-Item -Path "Env:$envKey" -Value $extraEnv[$envKey]
        }

        $localScriptPath = Join-Path $K6Dir $scriptFile
        & k6 run --summary-export="$hostReportPath" "$localScriptPath"
        $exitCode = $LASTEXITCODE

        Remove-Item Env:BASE_URL -ErrorAction SilentlyContinue
        foreach ($envKey in $extraEnv.Keys) {
            Remove-Item -Path "Env:$envKey" -ErrorAction SilentlyContinue
        }
    }
    else {
        $dockerArgs = @(
            'run', '--rm',
            '-v', "${K6Dir}:/scripts",
            '-v', "${ResultsDir}:/results",
            '-e', "BASE_URL=$NormalizedTargetUrl"
        )
        foreach ($envKey in $extraEnv.Keys) {
            $dockerArgs += @('-e', "$envKey=$($extraEnv[$envKey])")
        }
        $dockerArgs += @(
            'grafana/k6',
            'run',
            "--summary-export=/results/$reportName",
            "/scripts/$scriptFile"
        )

        & docker @dockerArgs
        $exitCode = $LASTEXITCODE
    }

    if ($exitCode -eq 0) {
        Write-Host "[PASS] Scenario '$key' succeeded. Report: $hostReportPath" -ForegroundColor Green
    }
    else {
        Write-Host "[FAIL] Scenario '$key' exited with code $exitCode. Report: $hostReportPath" -ForegroundColor Red
        $hasFailures = $true
    }
}

Write-Host ""
if ($hasFailures) {
    Write-Host "==> Finished with threshold/execution failures. Inspect reports in: $ResultsDir" -ForegroundColor Red
    exit 1
}

Write-Host "==> All selected performance scenarios passed! Reports saved in: $ResultsDir" -ForegroundColor Green
exit 0
