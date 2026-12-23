<#
.SYNOPSIS
  Instala (ou atualiza) o Fan & LED Control para o usuário atual, sem exigir administrador.
.DESCRIPTION
  Copia os arquivos para %LOCALAPPDATA%\Programs\FanLedControl e cria o atalho no Menu Iniciar.
  A versão anterior fica em FanLedControl.anterior (rollback: rode este script com -Reverter).
  Perfis, vínculos e histórico ficam em %LOCALAPPDATA%\FanLedControl e não são tocados.
  Quem abria o app pela antiga tarefa elevada passa para a abertura comum com o Windows; a tarefa é apagada pelo servico.ps1.
.PARAMETER Origem
  Pasta do pacote publicado. Padrão: a pasta deste script.
.PARAMETER Reverter
  Volta para a versão anterior guardada na última atualização.
#>
param([string]$Origem = $PSScriptRoot, [switch]$Reverter)
$ErrorActionPreference = "Stop"
$dest = Join-Path $env:LOCALAPPDATA "Programs\FanLedControl"
$prev = "$dest.anterior"
$exe = Join-Path $dest "FanLedControl.exe"

$running = Get-Process FanLedControl -ErrorAction SilentlyContinue
if ($running) { throw "Feche o Fan & LED Control (ícone da bandeja → Sair) e rode de novo." }

if ($Reverter) {
  if (-not (Test-Path $prev)) { throw "Não há versão anterior guardada em $prev." }
  if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
  Move-Item $prev $dest
  Write-Host "Versão anterior restaurada em $dest" -ForegroundColor Green
  return
}

if (-not (Test-Path (Join-Path $Origem "FanLedControl.exe"))) { throw "FanLedControl.exe não encontrado em $Origem." }
if ((Resolve-Path $Origem).Path.TrimEnd('\') -ieq $dest) { throw "Rode o instalador a partir do pacote, não da pasta instalada." }

if (Test-Path $dest) {
  if (Test-Path $prev) { Remove-Item $prev -Recurse -Force }
  Move-Item $dest $prev
}
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item "$Origem\*" $dest -Recurse -Force

$menu = Join-Path ([Environment]::GetFolderPath("Programs")) "Fan & LED Control.lnk"
$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut($menu)
$lnk.TargetPath = $exe
$lnk.Arguments = "--panel"
$lnk.WorkingDirectory = $dest
$lnk.Description = "Curvas das ventoinhas e iluminação por temperatura"
$lnk.Save()

# A entrada Run grava o caminho do executável: avisa se aponta para outro lugar.
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$run = (Get-ItemProperty $runKey -ErrorAction SilentlyContinue).FanLedControl
if ($run -and $run -notlike "*$dest*") { Write-Warning "A abertura com o Windows aponta para $run. Religue-a em Configurações." }

# Até a 1.5.0 o app podia abrir como administrador por uma tarefa agendada. O serviço já lê tudo: mantém a abertura, sem elevação.
$ErrorActionPreference = "Continue" # schtasks escreve em stderr quando a tarefa não existe (caso normal)
cmd /c 'schtasks /Query /TN "FanLedControl (elevado)" >nul 2>nul'
$tarefa = $LASTEXITCODE -eq 0
$ErrorActionPreference = "Stop"
if ($tarefa) {
  if (-not $run) { Set-ItemProperty $runKey -Name FanLedControl -Value "`"$exe`" --autostart" }
  Write-Host "O app agora abre com o Windows sem administrador. A tarefa antiga sai quando o serviço for atualizado (servico.ps1 -Instalar)."
}

Write-Host "Instalado em $dest" -ForegroundColor Green
Write-Host "Atalho: Menu Iniciar → Fan & LED Control"
