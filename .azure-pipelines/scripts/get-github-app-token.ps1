# Mints a short-lived GitHub App installation token for one repository.
# The App's private key stays in Azure Key Vault, which only signs the App's JWT.
# Run inside an AzureCLI@2 task so `az` is signed in with the service connection identity.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $KeyVaultName,
    [Parameter(Mandatory)] [string] $KeyName,
    [Parameter(Mandatory)] [string] $ClientId,
    [string] $Owner = 'microsoft',
    [string] $Repository = 'azure-pipelines-agent',
    [string] $OutputVariable = 'GitHubAppToken'
)

$ErrorActionPreference = 'Stop'

# Azure Pipelines leaves $(Name) unexpanded when the pipeline variable is not defined.
foreach ($name in 'KeyVaultName', 'KeyName', 'ClientId') {
    $value = (Get-Variable -Name $name -ValueOnly).Trim()
    if (-not $value -or $value -like '$(*') {
        throw "-$name is not set. Link the ADOTA-GitHub-Release-App variable group to this job and authorize the pipeline to use it."
    }
}

function ConvertTo-Base64Url([byte[]] $Bytes) {
    [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
# Backdate iat for clock skew; GitHub rejects App JWTs that are valid for more than 10 minutes.
$header = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"RS256","typ":"JWT"}'))
$claims = @{ iat = $now - 60; exp = $now + 540; iss = $ClientId } | ConvertTo-Json -Compress
$payload = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($claims))
$digest = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::ASCII.GetBytes("$header.$payload"))

$vaultToken = az account get-access-token --resource https://vault.azure.net --query accessToken --output tsv
if ($LASTEXITCODE -ne 0 -or -not $vaultToken) {
    throw 'Could not get an Azure Key Vault access token for the service connection.'
}
# Resolve the key's current version so the sign request targets an explicit key version.
$vaultHeaders = @{ Authorization = "Bearer $vaultToken" }
$key = Invoke-RestMethod -Method Get `
    -Uri "https://$KeyVaultName.vault.azure.net/keys/$KeyName`?api-version=7.4" `
    -Headers $vaultHeaders
$keyVersion = ($key.key.kid -split '/')[-1]
if (-not $keyVersion -or $key.attributes.enabled -eq $false) {
    throw "Key Vault key '$KeyName' has no enabled current version."
}
$signature = Invoke-RestMethod -Method Post `
    -Uri "https://$KeyVaultName.vault.azure.net/keys/$KeyName/$keyVersion/sign?api-version=7.4" `
    -Headers $vaultHeaders `
    -ContentType 'application/json' `
    -Body (@{ alg = 'RS256'; value = (ConvertTo-Base64Url $digest) } | ConvertTo-Json)
Write-Host "Signed the GitHub App JWT with Key Vault key version $keyVersion."
$jwt = "$header.$payload.$($signature.value)"
Write-Host "##vso[task.setsecret]$jwt"

$gitHubHeaders = @{
    Authorization          = "Bearer $jwt"
    Accept                 = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
}
$installation = Invoke-RestMethod -Uri "https://api.github.com/repos/$Owner/$Repository/installation" -Headers $gitHubHeaders

# Request only what the release needs: push branches and releases, and read merged PRs for release notes.
$request = @{
    repositories = @($Repository)
    permissions  = @{ contents = 'write'; pull_requests = 'read' }
} | ConvertTo-Json
$token = Invoke-RestMethod -Method Post `
    -Uri "https://api.github.com/app/installations/$($installation.id)/access_tokens" `
    -Headers $gitHubHeaders -ContentType 'application/json' -Body $request

Write-Host "##vso[task.setvariable variable=$OutputVariable;issecret=true]$($token.token)"
Write-Host "Got a GitHub App token for $Owner/$Repository that expires at $($token.expires_at)."
