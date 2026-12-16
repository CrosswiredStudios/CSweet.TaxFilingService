#requires -Version 7
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $output = Join-Path $PWD "artifacts/bundles/$([guid]::NewGuid().ToString('N'))"
    $bundle = Join-Path $output 'simulation'
    $zip = Join-Path $output 'CSweet.FilingSimulation-0.3.2.zip'
    foreach ($project in @('CSweet.TaxFilingService', 'CSweet.TaxFiling.Cli')) {
        $sub = if ($project.EndsWith('.Cli')) {'cli'} else {'service'}
        dotnet publish "src/$project" -c Release --self-contained false -p:UseAppHost=false -o "$bundle/$sub"
        if ($LASTEXITCODE) { throw "Publish failed for $project" }
    }
    [void][IO.Directory]::CreateDirectory("$bundle/examples")
    [void][IO.Directory]::CreateDirectory("$bundle/docs")
    foreach ($file in @('README.md', 'examples/wages.txt', 'examples/family-2025.txt', 'docs/operations.md')) {
        Copy-Item -LiteralPath $file -Destination (Join-Path $bundle $file)
    }
    if (Get-ChildItem $bundle -File -Recurse | Where-Object {
        $_.Name -match '(?i)\.credential$|\.db|\.pfx$|\.key$|\.pem$|^operator.*\.json$|^appsettings.*\.json$'
    }) { throw 'Unexpected private file in output' }
    [IO.Compression.ZipFile]::CreateFromDirectory($bundle, $zip)
    Write-Output $zip
    (Get-FileHash -LiteralPath $zip).Hash
} finally { Pop-Location }
