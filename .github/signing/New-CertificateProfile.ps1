# One-time setup, after Azure has approved the identity validation for code signing:
# creates the Public Trust certificate profile in your nmetulev-signing Artifact Signing account and turns signing on for releases
# by setting ARTIFACT_SIGNING_PROFILE on the 'release' environment. Safe to run again. The certificate names the
# publisher (Nikola Metulev), not vmlab, so other projects can sign with the same profile.
#   .\.github\signing\New-CertificateProfile.ps1 -IdentityValidationId <id from the portal's Identity validations page>
# Needs the Azure CLI signed in to the subscription that owns the account (it uses its own profile folder, so your
# usual Azure sign-in isn't touched; it asks you to sign in the first time) and the GitHub CLI signed in.
param(
  [Parameter(Mandatory)] [guid]$IdentityValidationId,
  [string]$SubscriptionId,   # defaults to the release environment's AZURE_SUBSCRIPTION_ID
  [string]$ResourceGroup = 'nmetulev-signing-rg',
  [string]$Account = 'nmetulev-signing',
  [string]$ProfileName = 'nmetulev-public',
  [string]$Repo = 'nmetulev/vmlab',
  [string]$AzureConfigDir = "$env:USERPROFILE\.azure-personal"
)
$ErrorActionPreference = 'Stop'
if (-not $SubscriptionId) {
  $SubscriptionId = gh variable get AZURE_SUBSCRIPTION_ID --env release -R $Repo
  if ($LASTEXITCODE -or -not $SubscriptionId) { throw "Pass -SubscriptionId, or set AZURE_SUBSCRIPTION_ID on $Repo's release environment." }
}
$env:AZURE_CONFIG_DIR = $AzureConfigDir
az account show -s $SubscriptionId -o none 2>$null
if ($LASTEXITCODE) { az login --use-device-code --allow-no-subscriptions -o none; if ($LASTEXITCODE) { throw 'Azure sign-in failed.' } }

$url = "https://management.azure.com/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup/providers/" +
  "Microsoft.CodeSigning/codeSigningAccounts/$Account/certificateProfiles/$ProfileName`?api-version=2025-10-13"
# City, state and country go in the certificate; the street address and postal code don't.
$body = @{ properties = @{ profileType = 'PublicTrust'; identityValidationId = "$IdentityValidationId"
    includeStreetAddress = $false; includePostalCode = $false; includeCity = $true; includeState = $true; includeCountry = $true } } |
  ConvertTo-Json -Compress -Depth 4
$bodyFile = New-TemporaryFile
try {
  Set-Content $bodyFile $body -Encoding utf8
  az rest --method put --url $url --body "@$bodyFile" -o none
  if ($LASTEXITCODE) { throw "Creating the certificate profile failed. Check the identity validation is Completed and its id is right." }
} finally { Remove-Item $bodyFile }

do {
  Start-Sleep 10
  $p = az rest --method get --url $url -o json | ConvertFrom-Json
  "Certificate profile ${ProfileName}: $($p.properties.provisioningState), $($p.properties.status)"
} while ($p.properties.provisioningState -notin 'Succeeded', 'Failed')
if ($p.properties.provisioningState -ne 'Succeeded') { throw 'The certificate profile could not be created.' }

gh variable set ARTIFACT_SIGNING_PROFILE --env release --body $ProfileName -R $Repo
if ($LASTEXITCODE) { throw 'Setting ARTIFACT_SIGNING_PROFILE on the release environment failed.' }
"Done: releases from now on are signed with '$ProfileName'."
