<#
.SYNOPSIS
  Instala, remove ou mostra o serviço de controle do Fan & LED Control (fase 3). Exige PowerShell como administrador.
.DESCRIPTION
  O serviço roda como LocalSystem a partir de %ProgramFiles%\FanLedControl\Servico (pasta só gravável por
  administradores) e lê o perfil, os vínculos e o control.json da pasta de dados do usuário que o instalou.
  Instalar NÃO liga o controle: control.json começa desligado e o controle é ligado no app
  (Configurações → Controle das ventoinhas e das luzes). Parar ou remover o serviço devolve os canais ao modo da BIOS.
.EXAMPLE
  .\servico.ps1 -Instalar          # a partir do pacote (pasta "servico" ao lado deste script)
  .\servico.ps1 -Status
  .\servico.ps1 -Remover
#>
param([switch]$Instalar, [switch]$Remover, [switch]$Status, [string]$Origem = (Join-Path $PSScriptRoot "servico"),
      [string]$Dados = (Join-Path $env:LOCALAPPDATA "FanLedControl"))
$ErrorActionPreference = "Stop"
$name = "FanLedControl"
$dest = Join-Path $env:ProgramFiles "FanLedControl\Servico"
$exe = Join-Path $dest "FanLedControlService.exe"

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (($Instalar -or $Remover) -and -not $admin) { throw "Rode este script em um PowerShell aberto como administrador." }

$svc = Get-Service $name -ErrorAction SilentlyContinue

if ($Remover) {
  if ($svc) {
    if ($svc.Status -ne "Stopped") { Stop-Service $name -Force; (Get-Service $name).WaitForStatus("Stopped", "00:00:20") }
    $ErrorActionPreference = "Continue"
    cmd /c "sc.exe delete $name" | Out-Null
    $ErrorActionPreference = "Stop"
  }
  if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
  Write-Host "Serviço removido; canais devolvidos ao modo da BIOS." -ForegroundColor Green
  return
}

if ($Instalar) {
  if (-not (Test-Path (Join-Path $Origem "FanLedControlService.exe"))) { throw "FanLedControlService.exe não encontrado em $Origem." }
  if ($svc -and $svc.Status -ne "Stopped") { Stop-Service $name -Force; (Get-Service $name).WaitForStatus("Stopped", "00:00:20") }
  New-Item -ItemType Directory -Force $dest | Out-Null
  Copy-Item "$Origem\*" $dest -Recurse -Force
  New-Item -ItemType Directory -Force $Dados | Out-Null
  $bin = "`"$exe`" --dados `"$Dados`""
  $ErrorActionPreference = "Continue"
  if (-not $svc) {
    cmd /c "sc.exe create $name binPath= `"$($bin -replace '"','\"')`" start= auto DisplayName= `"Fan & LED Control (controle)`"" | Out-Host
  } else {
    cmd /c "sc.exe config $name binPath= `"$($bin -replace '"','\"')`" start= auto" | Out-Host
  }
  cmd /c "sc.exe description $name `"Aplica as curvas do Fan & LED Control nos canais aprovados. Parar o serviço devolve as ventoinhas à BIOS.`"" | Out-Null
  # Se o processo cair, reinicia em 10 s: o novo processo reassume ou devolve os canais conforme control.json.
  cmd /c "sc.exe failure $name reset= 86400 actions= restart/10000" | Out-Null
  # Também reinicia quando o serviço termina sozinho com código de erro, não só quando o processo morre.
  cmd /c "sc.exe failureflag $name 1" | Out-Null
  # Tarefa que abria o app como administrador até a 1.5.0: desnecessária com o serviço.
  cmd /c 'schtasks /Query /TN "FanLedControl (elevado)" >nul 2>nul'
  if ($LASTEXITCODE -eq 0) {
    cmd /c 'schtasks /Delete /TN "FanLedControl (elevado)" /F >nul 2>nul'
    if ($LASTEXITCODE -eq 0) { Write-Host "Tarefa antiga de abertura como administrador removida." } else { Write-Warning "Não foi possível remover a tarefa antiga FanLedControl (elevado)." }
  }
  $ErrorActionPreference = "Stop"
  Start-Service $name
  $cfg = Join-Path $Dados "control.json"
  $ligado = (Test-Path $cfg) -and ((Get-Content $cfg -Raw | ConvertFrom-Json).Enabled -eq $true)
  if ($ligado) { Write-Host "Serviço instalado e iniciado; control.json está LIGADO: o controle real reassume os grupos marcados." -ForegroundColor Yellow }
  else { Write-Host "Serviço instalado e iniciado (controle continua desligado até ser ligado no app)." -ForegroundColor Green }
}

$svc = Get-Service $name -ErrorAction SilentlyContinue
if ($svc) { Write-Host "Serviço $name`: $($svc.Status)"; $log = Join-Path $Dados "logs\servico.log"; if (Test-Path $log) { Get-Content $log -Tail 10 } }
else { Write-Host "Serviço $name não instalado." }
