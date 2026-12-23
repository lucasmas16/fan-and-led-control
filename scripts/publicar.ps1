<#
.SYNOPSIS
  Gera o pacote de release do Fan & LED Control (testes + publish Release + zip).
.EXAMPLE
  .\scripts\publicar.ps1                 # dependente do .NET 10 Desktop Runtime (menor)
  .\scripts\publicar.ps1 -SelfContained  # inclui o runtime (não exige .NET instalado)
#>
param([switch]$SelfContained)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content (Join-Path $root "Directory.Build.props"))).Project.PropertyGroup.Version
$flavor = if ($SelfContained) { "win-x64-sc" } else { "win-x64" }
$name = "FanLedControl-$version-$flavor"
$out = Join-Path $root "dist\$name"

Write-Host "Testes..." -ForegroundColor Cyan
dotnet test (Join-Path $root "tests\FanLed.Engine.Tests") -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Testes falharam; pacote não gerado." }

Write-Host "Publicando $name..." -ForegroundColor Cyan
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish (Join-Path $root "src\FanLed.Desktop\FanLed.Desktop.csproj") -c Release -r win-x64 `
  --self-contained:$($SelfContained.IsPresent.ToString().ToLower()) -p:DebugType=none -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou." }

dotnet publish (Join-Path $root "src\FanLed.Service\FanLed.Service.csproj") -c Release -r win-x64 `
  --self-contained:$($SelfContained.IsPresent.ToString().ToLower()) -p:DebugType=none -o (Join-Path $out "servico") --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish do serviço falhou." }

Copy-Item (Join-Path $root "README.md"), (Join-Path $root "LICENSE"), (Join-Path $root "TERCEIROS.md") $out
Copy-Item (Join-Path $PSScriptRoot "instalar.ps1"), (Join-Path $PSScriptRoot "desinstalar.ps1"), (Join-Path $PSScriptRoot "servico.ps1") $out

$zip = "$out.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path "$out\*" -DestinationPath $zip
$size = "{0:N1} MB" -f ((Get-Item $zip).Length / 1MB)
Write-Host "Pacote: $zip ($size)" -ForegroundColor Green
Write-Host "Instalar: powershell -ExecutionPolicy Bypass -File `"$out\instalar.ps1`""
