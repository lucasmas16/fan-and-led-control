# Investigacao somente leitura. Grava evidencias apenas nesta pasta.
$ErrorActionPreference = 'Continue'
$evidenceDir = Join-Path $PSScriptRoot 'evidencias'
New-Item -ItemType Directory -Force -Path $evidenceDir | Out-Null
$inventory = [ordered]@{
  collectedAt = (Get-Date).ToString('o')
  scope = 'CIM, consultas NVIDIA e plano de energia; nenhum comando de controle de hardware'
  os = Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber,OSArchitecture,LastBootUpTime
  motherboard = Get-CimInstance Win32_BaseBoard | Select-Object Manufacturer,Product,Version
  bios = Get-CimInstance Win32_BIOS | Select-Object Manufacturer,SMBIOSBIOSVersion,ReleaseDate
  cpu = Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors,MaxClockSpeed,CurrentClockSpeed,LoadPercentage
  ram = @(Get-CimInstance Win32_PhysicalMemory | Select-Object Manufacturer,PartNumber,Capacity,Speed,ConfiguredClockSpeed,DeviceLocator)
  gpu = @(Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion,DriverDate,VideoProcessor,CurrentHorizontalResolution,CurrentVerticalResolution,CurrentRefreshRate)
  relevantUsbDevices = @(Get-CimInstance Win32_PnPEntity | Where-Object { $_.PNPDeviceID -match '^USB\\VID_(0DB0|048D)' } | Select-Object Name,Manufacturer,@{n='DeviceTypeId';e={($_.PNPDeviceID -split '\\')[1]}})
  services = @(Get-CimInstance Win32_Service | Where-Object { $_.Name -match 'EasyTune|GIGABYTE|MSI_Case|MSI_Center|FanControl|OpenRGB|HWiNFO' } | Select-Object Name,DisplayName,State,StartMode)
  gccVersion = (Get-Item -LiteralPath 'C:\Program Files\GIGABYTE\Control Center\GCC.exe').VersionInfo.ProductVersion
  powerPlan = (powercfg /getactivescheme | Out-String).Trim()
  powerCpuSettings = (powercfg /query SCHEME_CURRENT SUB_PROCESSOR | Out-String).Trim()
}
$inventory | ConvertTo-Json -Depth 8 | Set-Content -Encoding utf8 -LiteralPath (Join-Path $evidenceDir 'inventario.json')
$sampleList = @()
$logicalCount = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
for($sampleNumber=0; $sampleNumber -lt 12; $sampleNumber++) {
  $load = Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'"
  $processes = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process | Where-Object { $_.Name -notin @('_Total','Idle') } | Sort-Object PercentProcessorTime -Descending | Select-Object -First 5 Name,@{n='TotalCpuPercent';e={[math]::Round($_.PercentProcessorTime / $logicalCount,2)}}
  $gpuCsv = nvidia-smi --query-gpu=temperature.gpu,utilization.gpu,power.draw,fan.speed,clocks.gr,clocks.mem --format=csv,noheader,nounits
  $parts = $gpuCsv -split ',\s*'
  $sampleList += [pscustomobject]@{
    at=(Get-Date).ToString('o'); cpuLoadPercent=$load.PercentProcessorTime
    cpuTemperatureC=$null; igpuTemperatureC=$null; ramTemperatureC=$null; vrmTemperatureC=$null
    gpuTemperatureC=$parts[0]; gpuLoadPercent=$parts[1]; gpuPowerW=$parts[2]; gpuFanReportedPercent=$parts[3]; gpuClockMHz=$parts[4]; gpuMemoryClockMHz=$parts[5]
    topCpuProcesses=$processes
    context='Uso normal nao controlado; atualizacao GCC observada anteriormente; nao e teste de repouso nem de estresse'
  }
  Start-Sleep -Seconds 2
}
$sampleList | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 -LiteralPath (Join-Path $evidenceDir 'amostras-observacionais.json')
$summary = [ordered]@{
  samples=$sampleList.Count; first=$sampleList[0].at; last=$sampleList[-1].at
  cpuLoadMin=($sampleList.cpuLoadPercent | Measure-Object -Minimum).Minimum
  cpuLoadMax=($sampleList.cpuLoadPercent | Measure-Object -Maximum).Maximum
  cpuLoadAverage=($sampleList.cpuLoadPercent | Measure-Object -Average).Average
  gpuTemperatureMin=($sampleList.gpuTemperatureC | ForEach-Object {[double]::Parse($_,[Globalization.CultureInfo]::InvariantCulture)} | Measure-Object -Minimum).Minimum
  gpuTemperatureMax=($sampleList.gpuTemperatureC | ForEach-Object {[double]::Parse($_,[Globalization.CultureInfo]::InvariantCulture)} | Measure-Object -Maximum).Maximum
  noCpuTemperatureMeasurement=$true
}
$summary | ConvertTo-Json | Set-Content -Encoding utf8 -LiteralPath (Join-Path $evidenceDir 'resumo-amostras.json')
$summary | ConvertTo-Json
