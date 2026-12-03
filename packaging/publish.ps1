# Build a self-contained Linux bundle from Windows (cross-publish).
#
#   .\packaging\publish.ps1
#   .\packaging\publish.ps1 -Rid linux-arm64
#
# The result lands in publish\<rid>\; copy that folder to the Linux machine and
# run ./install.sh there.
param(
    [string]$Rid = "linux-x64",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "publish\$Rid"
$version = (Get-Content (Join-Path $root "VERSION") -Raw).Trim()

Write-Host "Publishing Voice Changer $version for $Rid"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
# Start from scratch: a stale obj/ would keep the old DebugType and with it the
# absolute PDB path inside the assemblies.
Get-ChildItem (Join-Path $root "src") -Directory | ForEach-Object {
    foreach ($sub in "obj", "bin") {
        $p = Join-Path $_.FullName $sub
        if (Test-Path $p) { Remove-Item $p -Recurse -Force }
    }
}

dotnet publish (Join-Path $root "src\VoiceChanger.App\VoiceChanger.App.csproj") `
    -c $Configuration -r $Rid --self-contained true `
    -p:DebugType=none -o (Join-Path $out "app")
if ($LASTEXITCODE -ne 0) { throw "app publish failed" }

dotnet publish (Join-Path $root "src\VoiceChanger.Cli\VoiceChanger.Cli.csproj") `
    -c $Configuration -r $Rid --self-contained true `
    -p:DebugType=none -o (Join-Path $out "cli")
if ($LASTEXITCODE -ne 0) { throw "cli publish failed" }

Copy-Item (Join-Path $root "packaging\voice-changer.desktop") $out
Copy-Item (Join-Path $root "packaging\voice-changer.svg") $out
Copy-Item (Join-Path $root "packaging\install.sh") $out
Copy-Item (Join-Path $root "LICENSE") $out
[System.IO.File]::WriteAllText((Join-Path $out "VERSION"), $version + "`n")

Write-Host ""
Write-Host "Built:  $out"
Write-Host "  app:  $out\app\voice-changer"
Write-Host "  cli:  $out\cli\vcvoice"
Write-Host ""
Write-Host "On the Linux machine:"
Write-Host "  chmod +x publish/$Rid/install.sh"
Write-Host "  ./publish/$Rid/install.sh"
