#requires -Version 7
param(
    [string]$Parent = (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent),
    [string]$PacketDirectory
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$run = Join-Path $root "artifacts/release/$([guid]::NewGuid().ToString('N'))"
$feed = Join-Path $run "packages"
$cache = Join-Path $run "cache"
[void][IO.Directory]::CreateDirectory($feed)
$old = $env:CSWEET_TEST_PACKET_DIR
$env:CSWEET_TEST_PACKET_DIR = if ($PacketDirectory) { (Resolve-Path $PacketDirectory).Path } else { $null }
# Use a private package cache. Prior local 0.1.0 packages must not mask broken pins.
$flags = @('-c','Release','-p:UseLocalFilingProjects=false',"-p:RestoreAdditionalProjectSources=$feed",
    "-p:RestorePackagesPath=$cache",'-p:ShouldUnsetParentConfigurationAndPlatform=false')
function Invoke-FilingBuild {
    & dotnet @args
    if ($LASTEXITCODE) { throw 'Release verification failed' }
}
try {
    foreach ($name in @('CSweet.TaxFiling.Contracts', 'CSweet.TaxEngine')) {
        $repo = Join-Path $Parent $name
        $out = Join-Path $run $name
        Invoke-FilingBuild test "$repo/$name.slnx" @flags --artifacts-path $out --results-directory $run --logger trx
        Invoke-FilingBuild pack "$repo/src/$name/$name.csproj" @flags --artifacts-path $out -o $feed
        $package = [IO.Compression.ZipFile]::OpenRead("$feed/$name.0.1.0.nupkg")
        try {
            $reader = [IO.StreamReader]::new($package.GetEntry("$name.nuspec").Open())
            try { $info = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
            if ($info.id -ne $name -or $info.version -ne '0.1.0') { throw 'Package identity mismatch' }
            Write-Output "Verified $name $($info.version)"
        } finally { $package.Dispose() }
    }
    $service = Join-Path $root 'CSweet.TaxFilingService.slnx'
    $out = Join-Path $run 'service'
    Invoke-FilingBuild build $service @flags --artifacts-path $out
    Invoke-FilingBuild test $service @flags --artifacts-path $out --no-build --results-directory $run --logger trx
    foreach ($name in @('CSweet.TaxFiling.Contracts', 'CSweet.TaxEngine')) {
        $cached = Join-Path $cache "$($name.ToLowerInvariant())/0.1.0/$($name.ToLowerInvariant()).0.1.0.nupkg"
        if ((Get-FileHash $cached).Hash -ne (Get-FileHash "$feed/$name.0.1.0.nupkg").Hash) { throw 'Package bytes differ' }
    }
    Write-Output "Local package checks passed. Reports in $run"
} finally {
    $env:CSWEET_TEST_PACKET_DIR = $old
}
