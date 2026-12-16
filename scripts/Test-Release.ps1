#requires -Version 7
param(
    [string]$Parent = (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent),
    [string]$PacketDirectory,
    [string]$PacketDirectory2025
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$run = Join-Path $root "artifacts/release/$([guid]::NewGuid().ToString('N'))"
$feed = Join-Path $run "packages"
$cache = Join-Path $run "cache"
[void][IO.Directory]::CreateDirectory($feed)
$versions = [ordered]@{'CSweet.TaxFiling.Contracts'='0.1.0'; 'CSweet.TaxEngine'='0.2.2'; 'CSweet.TaxEngine.Calculations'='0.6.0'}
$old2025 = $env:CSWEET_TEST_PACKET_2025_DIR
$old = $env:CSWEET_TEST_PACKET_DIR
$env:CSWEET_TEST_PACKET_DIR = if ($PacketDirectory) { (Resolve-Path $PacketDirectory).Path } else { $null }
$env:CSWEET_TEST_PACKET_2025_DIR = if ($PacketDirectory2025) { (Resolve-Path $PacketDirectory2025).Path } else { $null }
# Prior local packages must not mask broken pins.
$flags = @('-c','Release','-p:UseLocalFilingProjects=false',"-p:RestoreAdditionalProjectSources=$feed",
    "-p:RestorePackagesPath=$cache",'-p:ShouldUnsetParentConfigurationAndPlatform=false')
function Invoke-FilingBuild {
    & dotnet @args
    if ($LASTEXITCODE) { throw 'Release verification failed' }
}
try {
    foreach ($name in $versions.Keys) {
        $version = $versions[$name]
        $repo = Join-Path $Parent ($name -replace "\.Calculations$","")
        $out = Join-Path $run $name
        # The engine solution already covers the shared calculations project.
        if ($name -ne 'CSweet.TaxEngine.Calculations') {
            Invoke-FilingBuild test "$repo/$name.slnx" @flags --artifacts-path $out --results-directory $run --logger trx
        }
        Invoke-FilingBuild pack "$repo/src/$name/$name.csproj" @flags --artifacts-path $out -o $feed
        $package = [IO.Compression.ZipFile]::OpenRead("$feed/$name.$version.nupkg")
        try {
            $reader = [IO.StreamReader]::new($package.GetEntry("$name.nuspec").Open())
            try { $info = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
            if ($info.id -ne $name -or $info.version -ne $version) { throw 'Package identity mismatch' }
            Write-Output "Verified $name $($info.version)"
        } finally { $package.Dispose() }
    }
    $service = Join-Path $root 'CSweet.TaxFilingService.slnx'
    $out = Join-Path $run 'service'
    Invoke-FilingBuild build $service @flags --artifacts-path $out
    Invoke-FilingBuild test $service @flags --artifacts-path $out --no-build --results-directory $run --logger trx
    foreach ($name in $versions.Keys) {
        $version = $versions[$name]
        $cached = Join-Path $cache "$($name.ToLowerInvariant())/$version/$($name.ToLowerInvariant()).$version.nupkg"
        if ((Get-FileHash $cached).Hash -ne (Get-FileHash "$feed/$name.$version.nupkg").Hash) { throw 'Package bytes differ' }
    }
    Write-Output "Local package checks passed. Reports in $run"
} finally {
    $env:CSWEET_TEST_PACKET_DIR = $old
    $env:CSWEET_TEST_PACKET_2025_DIR = $old2025
}
