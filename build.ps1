# Builds Visor into dist\ (run dist\Visor.exe; needs the .NET 8 Desktop Runtime).
# -SelfContained : no .NET install needed on the target PC (bigger folder).
#
# Not a single-file exe: Whisper's native libraries must stay in dist\runtimes\win-x64\,
# where Whisper.net looks for them. The old dist\ is only replaced once the new build succeeded.
param([switch]$SelfContained)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$sc = if ($SelfContained) { "true" } else { "false" }
if (Test-Path dist.new) { Remove-Item dist.new -Recurse -Force }
dotnet publish Visor.csproj -c Release -r win-x64 --self-contained $sc -o dist.new
if ($LASTEXITCODE -ne 0) { Write-Host "`nBuild failed; dist\ was left as it was." -ForegroundColor Red; exit 1 }

if (Test-Path dist) { Remove-Item dist -Recurse -Force }
Rename-Item dist.new dist
Write-Host "`nDone: $PSScriptRoot\dist\Visor.exe" -ForegroundColor Green
