# Makes deploy/.env from .env.example, with fresh secrets. Never overwrites: the databases already have the old passwords,
# and the audit log can be checked only with the key it was written with.
$ErrorActionPreference = 'Stop'
$target = Join-Path $PSScriptRoot '.env'
if (Test-Path $target) { throw "$target exists already. Delete it yourself if you mean to start over." }

# Hex: nothing in it needs escaping in a connection string, a URL or this file.
function New-Hex([int] $Length) { [Security.Cryptography.RandomNumberGenerator]::GetHexString($Length, $true) }

$clientSecret = New-Hex 64
$values = @{
    POSTGRES_PASSWORD                = New-Hex 32
    BANKING_OWNER_PASSWORD           = New-Hex 32
    BANKING_APP_PASSWORD             = New-Hex 32
    NOTIFICATIONS_OWNER_PASSWORD     = New-Hex 32
    NOTIFICATIONS_APP_PASSWORD       = New-Hex 32
    RABBITMQ_PASSWORD                = New-Hex 32
    JWT_SIGNING_KEY                  = [Convert]::ToBase64String([Security.Cryptography.RSA]::Create(2048).ExportPkcs8PrivateKey())
    AUDIT_CHAIN_KEY                  = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    NOTIFICATIONS_CLIENT_SECRET      = $clientSecret
    NOTIFICATIONS_CLIENT_SECRET_HASH = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($clientSecret)))
    TELLER_PASSWORD                  = "Aa1!$(New-Hex 20)"
}

$lines = Get-Content (Join-Path $PSScriptRoot '.env.example') | ForEach-Object {
    if ($_ -match '^([A-Z_]+)=$' -and $values.ContainsKey($Matches[1])) { "$($Matches[1])=$($values[$Matches[1]])" } else { $_ }
}
Set-Content -Path $target -Value $lines
Write-Output "Wrote $target. It holds every secret of this installation: keep it out of git and out of chat."
