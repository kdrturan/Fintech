# A customer's first minutes, through the gateway, against what deploy/compose.yml started: register, sign in, open an
# account, get money from the teller, be told about it, by e-mail too. CI runs this after building the images. It leaves
# a customer behind, so it is not for a bank with real ones. An address may register five an hour: a sixth run gets 429.
$ErrorActionPreference = 'Stop'
$settings = @{}
Get-Content (Join-Path $PSScriptRoot '.env') | Where-Object { $_ -match '^([A-Z_]+)=(.+)$' } | ForEach-Object { $settings[$Matches[1]] = $Matches[2] }
$gateway = "http://localhost:$($settings.GATEWAY_PORT ?? 8080)"
$mailpit = "http://localhost:$($settings.DEPLOY_MAILPIT_PORT ?? 8026)"

function Invoke-Bank([string] $Method, [string] $Path, $Body, [string] $Token) {
    $headers = @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
    if ($Token) { $headers.Authorization = "Bearer $Token" }
    $json = if ($Body) { $Body | ConvertTo-Json -Compress }
    Invoke-RestMethod -Method $Method -Uri "$gateway$Path" -Headers $headers -Body $json -ContentType 'application/json' -TimeoutSec 30
}

function Wait-For([string] $What, [scriptblock] $Check) {
    foreach ($attempt in 1..60) {
        $found = try { & $Check } catch { $null }
        if ($found) { Write-Output "ok  $What"; return }
        Start-Sleep -Seconds 1
    }
    throw "Waited a minute for: $What"
}

$email = "smoke-$([guid]::NewGuid().ToString('N'))@example.com"
$password = "Aa1!$([Security.Cryptography.RandomNumberGenerator]::GetHexString(20, $true))"

Invoke-Bank POST '/auth/register' @{ email = $email; password = $password } | Out-Null
$customer = (Invoke-Bank POST '/auth/login' @{ email = $email; password = $password }).accessToken
Write-Output 'ok  registered and signed in'

$account = Invoke-Bank POST '/accounts' @{ currency = 'TRY' } $customer
$teller = (Invoke-Bank POST '/auth/login' @{ email = $settings.TELLER_EMAIL; password = $settings.TELLER_PASSWORD }).accessToken
Invoke-Bank POST "/accounts/$($account.id)/deposits" @{ amount = 25.5; currency = 'TRY' } $teller | Out-Null
$balance = (Invoke-Bank GET "/accounts/$($account.id)" $null $customer).balance
if ($balance -ne 25.5) { throw "The balance is $balance, not 25.5." }
Write-Output 'ok  the teller paid 25.50 in, and the balance says so'

Wait-For 'the notification is in the list' { (Invoke-Bank GET '/notifications' $null $customer).items.Count -eq 1 }
Wait-For 'the e-mail arrived' { (Invoke-RestMethod "$mailpit/api/v1/search?query=to:$email").messages_count -eq 1 }

foreach ($path in '/internal/oauth/token', '/.well-known/jwks.json', '/health/ready/x') {
    $answer = Invoke-WebRequest "$gateway$path" -SkipHttpErrorCheck
    if ($answer.StatusCode -ne 404) { throw "$path answered $($answer.StatusCode), not 404." }
}
Write-Output 'ok  what belongs inside stays inside'
