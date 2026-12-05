# Builds self-contained packages: customers need no .NET installed to run the app.
# Usage: scripts\publish.ps1 [-Rids win-x64,linux-x64,linux-arm64]
param([string[]]$Rids = @('win-x64', 'linux-x64', 'linux-arm64'))
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')

foreach ($rid in $Rids) {
    $out = "publish/$rid"
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    foreach ($project in 'src/UltimateTests.App', 'src/UltimateTests.Cli') {
        dotnet publish $project -c Release -r $rid --self-contained true -o $out `
            -p:DebugType=none -p:PublishSingleFile=false --nologo -v:minimal
        if ($LASTEXITCODE -ne 0) { throw "publish failed for $project ($rid)" }
    }
    Write-Host "Published $rid -> $out"
}
