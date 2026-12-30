param([string]$TransportEvidence, [string]$EvidenceOut)
$ErrorActionPreference = 'Stop'
$image = 'axllent/mailpit:v1.27.8@sha256:6abc8e633df15eaf785cfcf38bae48e66f64beecdc03121e249d0f9ec15f0707'
$previous = $env:CINEMA_TEST_MAILPIT
$previousPort = $env:CINEMA_MAILPIT_API_PORT
$container = docker run --rm -d -p 127.0.0.1::8025 $image
if ($LASTEXITCODE -ne 0) { throw 'Could not start disposable Mailpit.' }
try {
    $port = (docker port $container 8025/tcp).Split(':')[-1]
    $api = "http://127.0.0.1:$port/api/v1"
    $inbox = Invoke-RestMethod "$api/messages" -MaximumRetryCount 5 -RetryIntervalSec 1 -NoProxy
    if ($inbox.total -ne 0) { throw 'Mailpit must start empty.' }
    $env:CINEMA_MAILPIT_API_PORT = $port
    $env:CINEMA_TEST_MAILPIT = 'loopback'
    dotnet test "$PSScriptRoot/../Cinema.OrdersTests/Cinema.OrdersTests.csproj" -c Release --no-restore -- --filter-class '*ExpiryNotificationTests'
    if ($LASTEXITCODE -ne 0) { throw 'Notification tests failed.' }
    $inbox = Invoke-RestMethod "$api/messages" -NoProxy
    if ($inbox.total -ne 1) { throw "Expected one message, received $($inbox.total)." }
    $message = Invoke-RestMethod "$api/message/$($inbox.messages[0].ID)" -NoProxy
    if ($message.To.Count -ne 1 -or $message.To[0].Address -ne 'expiring@demo.example' -or
        $message.Text -notmatch 'Баланс: 300' -or $message.Text -notmatch '40 бонусних балів' -or $message.Text -notmatch '02\.12\.2026') {
        throw 'Unexpected notification recipient, amount or deadline.'
    }
    if ($EvidenceOut) {
        $mail = Get-Content -LiteralPath $TransportEvidence -Raw | ConvertFrom-Json -AsHashtable
        if ($null -eq $mail.stale -or $mail.stale.balance -ne 260 -or $mail.stale.skipped -ne 1 -or $mail.stale.letters -ne 0) {
            throw 'Expected a real debit and stale skip in the transport evidence.'
        }
        @{ mailpit = $mail } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $EvidenceOut
    }
    Write-Output 'Mailpit verified one local message, 40 points, stale delivery skipped.'
} finally {
    $env:CINEMA_TEST_MAILPIT = $previous
    $env:CINEMA_MAILPIT_API_PORT = $previousPort
    docker stop $container | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to stop disposable Mailpit.' }
}
