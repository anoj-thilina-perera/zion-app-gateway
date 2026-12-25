<#
.SYNOPSIS
  Builds, tests and deploys the gateway to Azure App Service: one web app for dev and QA.

.DESCRIPTION
  Creates the gateway's resource group and web app if they don't exist. The app runs on a Linux
  App Service plan that you already have, so there's no new plan to pay for. Use Basic or higher.
  The Free tier (F1) is enough for a trial: Always On stays off there, because it isn't offered.
  Then applies the settings the gateway needs, zip-deploys the build and checks /healthz.
  Every az call names the subscription, so the CLI's default subscription is never used or changed.
  Works in Windows PowerShell 5.1 and PowerShell 7, also on Linux.

  By default dev and QA are told apart by the first path segment (/dev/..., /qa/...).
  To use one host name per environment instead, bind the custom domains to the app first,
  then pass -DevHost and -QaHost.

.EXAMPLE
  .\deploy.ps1 -Subscription my-subscription -ResourceGroup rg-gateway -AppName my-gateway -PlanName asp-shared

.EXAMPLE
  .\deploy.ps1 -Subscription my-subscription -ResourceGroup rg-gateway -AppName my-gateway -PlanName asp-shared `
      -DevHost dev-gw.example.com -QaHost qa-gw.example.com
#>
param(
    [Parameter(Mandatory)] [string]$Subscription,      # name or ID
    [Parameter(Mandatory)] [string]$ResourceGroup,
    [Parameter(Mandatory)] [string]$AppName,
    [Parameter(Mandatory)] [string]$PlanName,
    [string]$PlanResourceGroup = $ResourceGroup,
    [string]$Location = 'southeastasia',
    [string]$DevHost = '',
    [string]$QaHost = ''
)

$ErrorActionPreference = 'Stop'
$env:AZURE_CORE_ONLY_SHOW_ERRORS = 'true'   # keep az warnings off stderr

function Invoke-Az {
    $out = & az @args
    if ($LASTEXITCODE -ne 0) { throw "az $($args -join ' ') failed (exit $LASTEXITCODE)" }
    return $out
}

$root    = $PSScriptRoot
$project = Join-Path $root 'src/Zion.AppGateway'
$publish = Join-Path $root 'publish'
$zip     = Join-Path $root 'gateway.zip'

Write-Host "== Test and publish" -ForegroundColor Cyan
dotnet test $root -c Release
if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish $project -c Release -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }

# Build the zip entry by entry with forward slashes. In Windows PowerShell 5.1 both Compress-Archive and
# ZipFile.CreateFromDirectory write backslashes, and Linux App Service then fails on files in subfolders.
if (Test-Path $zip) { Remove-Item $zip -Force }
foreach ($assembly in 'System.IO.Compression', 'System.IO.Compression.FileSystem', 'System.IO.Compression.ZipFile') {
    try { Add-Type -AssemblyName $assembly } catch { }
}
$archive = [System.IO.Compression.ZipFile]::Open($zip, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $base = (Resolve-Path $publish).Path.TrimEnd('\') + '\'
    foreach ($file in Get-ChildItem $publish -Recurse -File) {
        $entryName = $file.FullName.Substring($base.Length).Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entryName) | Out-Null
    }
} finally {
    $archive.Dispose()
}

Write-Host "== Resource group $ResourceGroup" -ForegroundColor Cyan
if ((Invoke-Az group exists --subscription $Subscription -n $ResourceGroup) -ne 'true') {
    Write-Host "Creating $ResourceGroup in $Location"
    Invoke-Az group create --subscription $Subscription -n $ResourceGroup -l $Location | Out-Null
}

Write-Host "== Web app $AppName" -ForegroundColor Cyan
$plan = Invoke-Az appservice plan show --subscription $Subscription -g $PlanResourceGroup -n $PlanName -o json | Out-String | ConvertFrom-Json
if (-not $plan) { throw "There's no App Service plan $PlanName in $PlanResourceGroup" }
$alwaysOn = 'true'
if ($plan.sku.tier -in 'Free', 'Shared') {
    $alwaysOn = 'false'
    Write-Host "$PlanName is on the $($plan.sku.tier) tier, so Always On stays off. Use Basic or higher for real traffic." -ForegroundColor Yellow
}
$existing = Invoke-Az webapp list --subscription $Subscription -g $ResourceGroup --query "[?name=='$AppName'].name" -o tsv
if (-not $existing) {
    Write-Host "Creating $AppName on $PlanName ($PlanResourceGroup)"
    Invoke-Az webapp create --subscription $Subscription -g $ResourceGroup -n $AppName -p $($plan.id) --runtime 'DOTNETCORE:10.0' | Out-Null
}

Invoke-Az webapp config set --subscription $Subscription -g $ResourceGroup -n $AppName `
    --always-on $alwaysOn --web-sockets-enabled true --http20-enabled true `
    --min-tls-version 1.2 --ftps-state Disabled `
    --startup-file 'dotnet Zion.AppGateway.dll' | Out-Null
Invoke-Az webapp config set --subscription $Subscription -g $ResourceGroup -n $AppName `
    --generic-configurations 'healthCheckPath=/healthz' | Out-Null
Invoke-Az webapp update --subscription $Subscription -g $ResourceGroup -n $AppName --https-only true | Out-Null

# Host names per environment: only changed when passed, so a normal redeploy keeps the current mode.
$hostSettings = @()
if ($DevHost) { $hostSettings += "Gateway__Hosts__dev=$DevHost" }
if ($QaHost)  { $hostSettings += "Gateway__Hosts__qa=$QaHost" }
if ($hostSettings.Count -gt 0) {
    Invoke-Az webapp config appsettings set --subscription $Subscription -g $ResourceGroup -n $AppName --settings @hostSettings | Out-Null
}

Write-Host "== Deploy" -ForegroundColor Cyan
Invoke-Az webapp deploy --subscription $Subscription -g $ResourceGroup -n $AppName --src-path $zip --type zip | Out-Null

$hostName = Invoke-Az webapp show --subscription $Subscription -g $ResourceGroup -n $AppName --query defaultHostName -o tsv
Write-Host "== Health check https://$hostName/healthz" -ForegroundColor Cyan
for ($i = 0; $i -lt 20; $i++) {
    try {
        $r = Invoke-WebRequest "https://$hostName/healthz" -UseBasicParsing -TimeoutSec 30
        Write-Host "Healthy: $($r.Content)" -ForegroundColor Green
        Write-Host "Dev: https://$hostName/dev/shop/app/"
        Write-Host "QA:  https://$hostName/qa/shop/app/"
        exit 0
    } catch {
        Start-Sleep -Seconds 10
    }
}
throw @"
Gateway did not answer /healthz at https://$hostName
A mistake in its configuration stops it at startup, and its log lists every problem:
  az webapp log config --subscription $Subscription -g $ResourceGroup -n $AppName --docker-container-logging filesystem
  az webapp log tail --subscription $Subscription -g $ResourceGroup -n $AppName
"@
