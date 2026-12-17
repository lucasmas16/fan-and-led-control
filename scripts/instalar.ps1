<#
.SYNOPSIS
  Instala (ou atualiza) o Fan & LED Control para o usuário atual, sem exigir administrador.
.DESCRIPTION
  Copia os arquivos para %LOCALAPPDATA%\Programs\FanLedControl e cria o atalho no Menu Iniciar.
  A versão anterior fica em FanLedControl.anterior (rollback: rode este script com -Reverter).
  Perfis, vínculos e histórico ficam em %LOCALAPPDATA%\FanLedControl e não são tocados.
  A inicialização elevada com o Windows é ligada dentro do app (Configurações), já elevado.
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
$lnk.Description = "Monitoramento térmico, curvas simuladas e widget (somente leitura)"
$lnk.Save()

# A tarefa elevada e a entrada Run gravam o caminho do executável: avisa se apontam para outro lugar.
$run = (Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -ErrorAction SilentlyContinue).FanLedControl
if ($run -and $run -notlike "*$dest*") { Write-Warning "A inicialização comum aponta para $run. Religue-a em Configurações." }
$ErrorActionPreference = "Continue" # schtasks escreve em stderr quando a tarefa não existe (caso normal)
$task = cmd /c 'schtasks /Query /TN "FanLedControl (elevado)" /XML 2>nul'
if ($LASTEXITCODE -eq 0 -and ($task -join "") -notlike "*$dest*") { Write-Warning "A tarefa elevada aponta para outro executável. Religue 'Iniciar com o Windows elevado' em Configurações (app elevado)." }

Write-Host "Instalado em $dest" -ForegroundColor Green
Write-Host "Atalho: Menu Iniciar → Fan & LED Control"
