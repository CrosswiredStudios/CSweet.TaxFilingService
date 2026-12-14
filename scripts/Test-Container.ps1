#requires -Version 7
param([string]$Python='python')
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
$project = 'cstest' + [guid]::NewGuid().ToString('N')
$testRoot = Join-Path ([IO.Path]::GetTempPath()) $project
$server = Join-Path $testRoot "server"
$previous = $env:FILING_SECRETS, $env:FILING_BIND, $env:FILING_PORT
$started = $false
try {
    $svc = 'src/CSweet.TaxFilingService/bin/Release/net10.0/CSweet.TaxFilingService.dll'
    dotnet $svc init $testRoot
    if ($LASTEXITCODE) { throw 'Build the service in Release before running this smoke test.' }
    [void][IO.Directory]::CreateDirectory($server)
    Copy-Item -LiteralPath "$testRoot/operator.json" -Destination $server
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost',$rsa,
            [Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $san.AddIpAddress([Net.IPAddress]::Loopback)
        $request.CertificateExtensions.Add($san.Build())
        $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddHours(1))
        [IO.File]::WriteAllText("$server/server.crt", $cert.ExportCertificatePem())
        [IO.File]::WriteAllText("$server/server.key", $rsa.ExportPkcs8PrivateKeyPem())
        $cert.Dispose()
    } finally { $rsa.Dispose() }
    $env:FILING_SECRETS = $server
    $env:FILING_BIND = '127.0.0.1'
    $env:FILING_PORT = '0'
    $started = $true
    docker compose -f compose.yaml -p $project up -d
    if ($LASTEXITCODE) { throw 'Container startup failed' }
    foreach ($action in @('submit','recover')) {
        if ($action -eq 'recover') {
            docker compose -f compose.yaml -p $project restart filing
            if ($LASTEXITCODE) { throw 'Restart failed' }
        }
        $listener = docker compose -f compose.yaml -p $project port filing 8443
        if ($listener -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Unexpected bind address' }
        & $Python scripts/container-probe.py $testRoot $Matches[1] $action
        if ($LASTEXITCODE) {
            docker compose -f compose.yaml -p $project logs --tail 10 filing
            throw 'Container check failed'
        }
    }
} finally {
    if ($started) { docker compose -f compose.yaml -p $project down --volumes }
    $env:FILING_SECRETS, $env:FILING_BIND, $env:FILING_PORT = $previous
    Pop-Location
    if ($project -match '^cstest[a-f0-9]{32}$' -and (Test-Path -LiteralPath $testRoot) -and
        (Resolve-Path -LiteralPath $testRoot).Path -ceq [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) $project))) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
