<#
.SYNOPSIS
  Remove o Fan & LED Control do usuário atual.
.DESCRIPTION
  Apaga a pasta instalada, o atalho do Menu Iniciar e a entrada de inicialização comum (HKCU Run).
  A tarefa elevada "FanLedControl (elevado)" só pode ser removida por um PowerShell elevado ou pelo próprio app
  (Configurações, desligando "Iniciar com o Windows elevado").
  Dados (perfis, vínculos, histórico) em %LOCALAPPDATA%\FanLedControl só são apagados com -RemoverDados.
#>
param([switch]$RemoverDados)
$ErrorActionPreference = "Stop"
if (Get-Process FanLedControl -ErrorAction SilentlyContinue) { throw "Feche o Fan & LED Control (bandeja → Sair) e rode de novo." }

$dest = Join-Path $env:LOCALAPPDATA "Programs\FanLedControl"
foreach ($p in $dest, "$dest.anterior") { if (Test-Path $p) { Remove-Item $p -Recurse -Force } }
$menu = Join-Path ([Environment]::GetFolderPath("Programs")) "Fan & LED Control.lnk"
if (Test-Path $menu) { Remove-Item $menu -Force }
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name FanLedControl -ErrorAction SilentlyContinue

$ErrorActionPreference = "Continue" # schtasks escreve em stderr quando a tarefa não existe (caso normal)
cmd /c 'schtasks /Query /TN "FanLedControl (elevado)" >nul 2>nul'
if ($LASTEXITCODE -eq 0) {
  cmd /c 'schtasks /Delete /TN "FanLedControl (elevado)" /F >nul 2>nul'
  if ($LASTEXITCODE -ne 0) { Write-Warning "A tarefa elevada continua registrada; remova com um PowerShell elevado: schtasks /Delete /TN `"FanLedControl (elevado)`" /F" }
}
if ($RemoverDados) {
  $data = Join-Path $env:LOCALAPPDATA "FanLedControl"
  if (Test-Path $data) { Remove-Item $data -Recurse -Force }
  Write-Host "Dados removidos." -ForegroundColor Yellow
}
Write-Host "Fan & LED Control removido." -ForegroundColor Green
