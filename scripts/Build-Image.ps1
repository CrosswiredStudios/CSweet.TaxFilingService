#requires -Version 7
param([string]$Tag = "csweet-filing:0.3.2")
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    # Only publish output goes into the Docker context. No local settings or keys.
    $context = Join-Path $PWD "artifacts/images/$([guid]::NewGuid().ToString('N'))"
    dotnet publish src/CSweet.TaxFilingService -c Release -r linux-x64 --self-contained false -o "$context/app"
    if ($LASTEXITCODE) { throw 'Publish failed' }
    if (Get-ChildItem -LiteralPath "$context/app" -Recurse -File | Where-Object {
        $_.Name -match '(?i)\.credential$|\.db|\.pfx$|\.key$|\.pem$|^operator.*\.json$|^appsettings.*\.json$'
    }) { throw 'Unexpected private file in publish output' }
    docker build -f Dockerfile -t $Tag $context
    if ($LASTEXITCODE) { throw 'Image build failed' }
} finally { Pop-Location }
