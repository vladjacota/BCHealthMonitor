#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Upgrades BC Health Monitor Windows Service.

.DESCRIPTION
    This script stops the service, backs up configuration, copies new files,
    restores configuration, and starts the service.

.PARAMETER ServiceName
    Name of the Windows service. Default: BCHealthMonitor

.PARAMETER InstallPath
    Installation directory. Default: C:\Services\BCHealthMonitor

.EXAMPLE
    .\upgrade.ps1
#>

param(
    [string]$ServiceName = "BCHealthMonitor",
    [string]$InstallPath = "C:\Services\BCHealthMonitor"
)

$ErrorActionPreference = "Stop"

Write-Host "======================================" -ForegroundColor Cyan
Write-Host "BC Health Monitor - Upgrade Script" -ForegroundColor Cyan
Write-Host "======================================" -ForegroundColor Cyan
Write-Host ""

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$settingsPath = Join-Path $InstallPath "appsettings.json"
$backupPath = Join-Path $InstallPath "appsettings.backup.json"

# Verify service exists
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $service) {
    Write-Host "Service '$ServiceName' not found. Please run install.ps1 first." -ForegroundColor Red
    exit 1
}

# Stop service
Write-Host "Stopping service..." -ForegroundColor Yellow
Stop-Service -Name $ServiceName -Force
Start-Sleep -Seconds 3

# Backup configuration
if (Test-Path $settingsPath) {
    Write-Host "Backing up configuration..." -ForegroundColor Green
    Copy-Item -Path $settingsPath -Destination $backupPath -Force
}

# Copy new files (except appsettings.json)
Write-Host "Copying new files..." -ForegroundColor Green
$filesToCopy = Get-ChildItem -Path $scriptDir -File | Where-Object { $_.Name -ne "appsettings.json" -and $_.Extension -ne ".ps1" }

foreach ($file in $filesToCopy) {
    Copy-Item -Path $file.FullName -Destination $InstallPath -Force
    Write-Host "  Copied: $($file.Name)" -ForegroundColor Gray
}

# Restore configuration
if (Test-Path $backupPath) {
    Write-Host "Restoring configuration..." -ForegroundColor Green
    Copy-Item -Path $backupPath -Destination $settingsPath -Force
    Remove-Item -Path $backupPath -Force
}

# Start service
Write-Host "Starting service..." -ForegroundColor Green
Start-Service -Name $ServiceName

# Wait and verify: the service must run AND the node must become ready
Start-Sleep -Seconds 3
$service = Get-Service -Name $ServiceName

if ($service.Status -ne "Running") {
    Write-Host ""
    Write-Host "Warning: Service not running after upgrade. Status: $($service.Status)" -ForegroundColor Yellow
    Write-Host "Check the Event Log for errors." -ForegroundColor Yellow
    exit 1
}

# Since 1.2.0 readiness really checks BC (no "service running" fallback), so a configuration mismatch
# (BaseUrl, Probes:Tenant for multitenant instances, HTTPS certificate) shows up here. Upgrade one node at a time.
$port = 5080
$probeHost = "127.0.0.1"
if (Test-Path $settingsPath) {
    $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
    if ($settings.Server.Port) { $port = $settings.Server.Port }
    # Kestrel bound to one specific address does not answer on loopback: probe that address instead.
    $bind = "$($settings.Server.BindAddress)".Trim()
    if ($bind -and $bind -notin @("*", "any", "localhost")) { $probeHost = $bind }
}
if ($probeHost.Contains(":")) { $probeHost = "[$probeHost]" } # IPv6 literal
$readyUrl = "http://$($probeHost):$port/health/ready"
Write-Host "Waiting for $readyUrl (up to 90 s)..." -ForegroundColor Green
$deadline = (Get-Date).AddSeconds(90)
$last = $null
$ready = $false
while ((Get-Date) -lt $deadline) {
    try {
        $response = Invoke-WebRequest -Uri $readyUrl -UseBasicParsing -TimeoutSec 5
        if ($response.StatusCode -eq 200) { $ready = $true; break }
    }
    catch {
        $last = $_.ErrorDetails.Message
        if (-not $last) { $last = $_.Exception.Message }
    }
    Start-Sleep -Seconds 3
}

Write-Host ""
if ($ready) {
    Write-Host "======================================" -ForegroundColor Green
    Write-Host "Upgrade completed: node is READY" -ForegroundColor Green
    Write-Host "======================================" -ForegroundColor Green
}
else {
    Write-Host "======================================" -ForegroundColor Red
    Write-Host "Upgrade done, but the node is NOT READY: the load balancer will not send it traffic." -ForegroundColor Red
    Write-Host "======================================" -ForegroundColor Red
    Write-Host "Last answer from /health/ready:" -ForegroundColor Yellow
    Write-Host "  $last"
    Write-Host "Fix the configuration (see README 'Upgrading to 1.2.0') before upgrading the next node." -ForegroundColor Yellow
    exit 2
}
