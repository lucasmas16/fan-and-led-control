# Fan & LED Control

Monitoramento térmico, curvas por componente (máximo das demandas) e iluminação térmica para a máquina
Ryzen 5 9600X · X870E AORUS MASTER · RTX 5070 Ti · NZXT H9 Elite · MSI A15 360 · hub MSI EZ120.

**Versão 1.7.0.** App em C# + .NET 10 + WPF e um serviço do Windows que controla ventoinhas e luzes, mesmo com o app
fechado. O plano original está em [`planejamento-2026-12-04/plano.html`](planejamento-2026-12-04/plano.html).

> **Segurança:** o app não escreve em hardware. Só o serviço escreve, e apenas nos conectores aprovados em ensaio e
> marcados em `control.json`. A bomba (CPU_OPT) fica sempre com a BIOS. Parar o serviço, falhar ou suspender devolve
> tudo ao modo da BIOS.

### Novidades da 1.7.0

- **Teclado sincronizado:** o teclado Logitech G915 X TKL recebe a mesma cor do gabinete e da RAM, com alerta piscante e
  brilho próprio. Liga em **Iluminação → Sincronizar teclado** (vem desligado) e depende de "Controlar as luzes".
  No arco-íris e na respiração, ou com a opção desligada, a luz volta para o G HUB.
- **Como funciona:** o serviço escreve no LampArray que a Logitech expõe ao Windows (`046D:40B6`, 93 LEDs), pelo
  `logi_lamparray_service` instalado com o G HUB. Roda em thread própria: um teclado dormindo ou sem resposta não atrasa as
  ventoinhas e é tentado de novo a cada 30 s. A cor só é reenviada quando muda ou a cada 10 s.
- **Cuidado conhecido:** o serviço nunca lê o modo autônomo do teclado; ele parou de responder logo depois dessa leitura.
- **Ainda não medido:** retorno depois de o teclado dormir ou reconectar, e gasto de bateria.

### Novidades da 1.6.1

- **Luzes presas no arco-íris:** o serviço só tirava a placa do modo autônomo ao assumir o controle. Se algo religasse
  esse modo, as escritas de cor continuavam sem erro e o app mostrava a cor térmica com o gabinete em arco-íris.
  Gatilho provável, não comprovado: trocas de sessão do Windows, como a Área de Trabalho Remota. Agora o comando é
  repetido a cada 30 s e, por 10 s, a cada ciclo depois de uma troca de sessão do Windows, que fica anotada no log.

### Novidades da 1.6.0

Versão mais enxuta. Saíram: luz "Por componente" (a placa aceita uma cor só para o gabinete), luz por "quem estiver mais
perto do limite", combinação de curvas por média, simulador de temperaturas, aviso da controladora EZ120 e a abertura do
app como administrador. Perfis antigos que usavam um desses modos abrem no modo equivalente. A combinação de curvas é
sempre pela maior demanda.

- **Abertura junto com o Windows:** o app espera o serviço ficar pronto ("Conectando ao serviço…") em vez de mostrar um
  aviso falso pedindo administrador. Esse aviso só aparece se o serviço não responder em 45 s ou não estiver instalado.
- **Pacote:** inclui as licenças dos componentes de terceiros ([TERCEIROS.md](TERCEIROS.md)).

### Novidades da 1.5.0

- **Histórico:** grava só o que mudou. O mesmo período caiu de 382 MB para 7,5 MB, sem perder leituras. O arquivo antigo
  é convertido na primeira abertura; versões anteriores do app não leem o formato novo.
- **Interface refeita:** barra superior com estado do controle, perfil e luzes; Ventoinhas e Iluminação com edição direta
  e uma barra única Desfazer/Aplicar; Sensores e Conexões separados em "Avançado"; aviso antes de perder edições.
- **Valores reais:** as telas mostram a velocidade aplicada pelo serviço, não só a calculada.
- **Consumo:** só a página aberta é recalculada; minimizado, o painel não recalcula nada.

## Instalar a versão funcional

Gerar o pacote (roda os testes, publica em Release e cria `dist\FanLedControl-<versão>-win-x64.zip`):

```powershell
.\scripts\publicar.ps1
```

Instalar para o usuário atual (sem administrador): copia para `%LOCALAPPDATA%\Programs\FanLedControl`,
cria o atalho **Menu Iniciar → Fan & LED Control** e guarda a versão anterior para rollback.

```powershell
powershell -ExecutionPolicy Bypass -File .\dist\FanLedControl-1.7.0-win-x64\instalar.ps1
```

- Voltar para a versão anterior: `instalar.ps1 -Reverter`. Remover: `desinstalar.ps1` (dados só com `-RemoverDados`).
- O pacote padrão exige o .NET 10 Desktop Runtime; `publicar.ps1 -SelfContained` inclui o runtime.
- Leitura completa sem administrador: instale o serviço (`servico.ps1 -Instalar`). O app abre com o Windows por
  **Configurações → Abrir o app com o Windows**. A tarefa `FanLedControl (elevado)`, usada até a 1.5.0, é removida.
- Suspensão/retorno: o ciclo pausa na suspensão; no retorno as amostras antigas são descartadas, os provedores
  são reabertos e filtros/rampas recomeçam (§19, "sem reutilização de amostras antigas"). Um provedor que já
  funcionou e fica indisponível por mais de 60 s também é reaberto.

## Desenvolvimento

Pré-requisito: .NET SDK 10 (`winget install Microsoft.DotNet.SDK.10`).

```powershell
dotnet build FanLedControl.slnx
```

```powershell
dotnet test tests/FanLed.Engine.Tests
```

```powershell
dotnet run --project src/FanLed.Desktop -- --panel
```

Relatório de capacidade da fase 0 (somente leitura; grava JSON em `%LOCALAPPDATA%\FanLedControl\reports`):

```powershell
dotnet run --project src/FanLed.Probe -- --seconds 5
```

**Execute como administrador** para ler CPU (Tctl/Tdie), Super I/O (VRM, RPM das fans/bomba) e RAM (SPD).
O LibreHardwareMonitor 0.9.6 usa o driver **PawnIO oficial** e só o reconhece pela chave de desinstalação
`HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO` (`winget install namazso.PawnIO`).
Um serviço PawnIO instalado por outro programa (aqui, Flydigi) não basta: a CPU continua sem leitura.
O app e o probe mostram esse diagnóstico no estado do provedor. Sem elevação o LHM devolve
`0 °C` para a CPU; o app classifica isso como **indisponível**, nunca como zero, e os grupos que dependem
da CPU entram em fallback de 100% (comportamento definido no plano, seção 17). No painel há o botão
"Reiniciar como administrador".

Dados do usuário: `%LOCALAPPDATA%\FanLedControl\` (`profiles/*.json`, `settings.json`, `history.db`, `logs/`).

## O que foi implementado

| Área (plano) | Estado |
|---|---|
| Curvas por sensor, interpolação linear, validação (§8) | ✅ `FanLed.Domain/Curves.cs` |
| Combinação pela **maior demanda**, dominante (§8) | ✅ `ThermalEngine` |
| Filtro exponencial α = 1 − e^(−Δt/τ), histerese direcional, rampas assimétricas com espera (§8) | ✅ `Filters.cs` |
| Override crítico com leitura bruta (CPU 90 °C), fallback por sensor crítico ausente (§17) | ✅ |
| Políticas dos 5 grupos (radiador, base, lateral, traseira, bomba monitor-only) (§9) | ✅ `DefaultProfiles.cs` |
| Perfis Equilibrado/Silencioso/Jogo/Renderização (hipóteses pré-calibração) | ✅ |
| Qualidade explícita (Valid/Stale/Unavailable/…/MappingUnverified), idade máx. por sensor (§15) | ✅ `SensorRegistry` |
| Vínculo físico papel → sensor, sugestões sempre não confirmadas (§6, §15) | ✅ aba Sensores |
| Telemetria LHM 0.9.6 (CPU, placa, RAM, iGPU) e NVML (RTX), somente leitura (§16) | ✅ |
| Widget (§11, maquete 01): variantes expandida (linhas com sparkline, demanda, gráfico de 10 min, grupos, bomba, chips, paleta), compacta vertical e compacta horizontal; escala 100–250 %, opacidade, modo sem transparência, fixar no topo, Ctrl+Alt+Shift+F alterna "cliques atravessam" | ✅ |
| Bandeja com a temperatura da CPU desenhada no ícone, atalhos para histórico e configurações | ✅ |
| Painel (§12) com navegação lateral em 8 páginas: Visão geral (mapa do H9 Elite, aviso de configuração inicial), Curvas e ventoinhas (maquete 02: faixa de temperaturas, combinar curvas, cartões dos grupos, Simular → Validar → Aplicar com prévia das diferenças e estágios), Iluminação, Histórico, Sensores, Hardware e conexões, Perfis, Configurações | ✅ |
| Iluminação (§10, maquete 03): modo/fonte, prévia do gabinete, barra da paleta com marcador, predefinições Temperatura/Cor fixa/Respiração/Arco-íris, alerta térmico prioritário, estado sem dados | ✅ cálculo e prévia virtual |
| Histórico (§19): gráficos alinhados no tempo (temperaturas, demanda, RPM) com marcadores de eventos, resumo do período, CSV com contexto, replay do histórico no fluxo Simular | ✅ |
| Hardware e conexões (§18): ficha física por grupo (controlador, header, sinal, tach, splitter, estado) e tabela dos headers lidos no Super I/O — documentação, sem comandos | ✅ |
| Grupos com vários headers (média dos tachs), preservação de vínculos sem elevação | ✅ 0.3.2 |
| Uso diário: abertura com o Windows, recuperação após suspensão, provedor reaberto após falha, pacote Release com instalar/reverter/desinstalar | ✅ 0.3.0 |
| Perfis: duplicar, renomear, excluir (cópia `.deleted`), comparar com versão anterior/outro perfil/padrão, reverter, restaurar padrões | ✅ |
| Perfis JSON com gravação atômica, `.bak` e versão compare-and-swap (§15) | ✅ |
| Histórico SQLite WAL, fila limitada, retenção 24 h, teto 1 GB, eventos (§19) | ✅ |
| Relatório de capacidade sem escrita (fase 0) | ✅ `FanLed.Probe` |
| Mapa candidato X870 AORUS (IT8696E/IT87952E) com nomes de header, bomba pela faixa de RPM do A15 | ✅ `BoardMaps.cs` |
| Testes: exemplos numéricos da §8, falhas de sensor, rampas, histerese, armazenamento, mapa da máquina, conversão do histórico, perfis antigos | ✅ 178 testes |

## Achados na máquina real (probe de 04/12/2026)

Relatório completo elevado: [`docs/hardware-map/capacidade-elevado.txt`](docs/hardware-map/capacidade-elevado.txt) (e `.json`).

- NVML: RTX 5070 Ti com temperatura, uso, potência e % de fan (comando do firmware, não RPM).
- Sem elevação: CPU `Core (Tctl/Tdie)` = 0 °C (sem permissão), placa com 0 sensores, nenhum DIMM.
- Elevado com o serviço PawnIO do Flydigi: ainda sem CPU. **Com PawnIO 2.2.0 oficial: tudo legível.**
- CPU: Tctl/Tdie ≈ 62 °C, CCD1 57 °C, pacote 55 W.
- IT8696E: `Temperature #3` acompanha o Tctl (soquete da CPU); **`Temperature #5` ≈ 45 °C é o candidato a VRM MOS**.
  `Fan #5` ≈ 3184–3245 RPM (header CPU_OPT) cai na faixa da bomba A15 (3400 ±10%) e é o **candidato a bomba**.
  Os 5 controles do IT8696E leem *indisponível* (coerente com headers em modo DC/tensão, nota do plano).
- IT87952E: fans 1433 / 0 / 1353 RPM, controles 100 / 100 / 80%.
- RAM: `DIMM #1` ≈ 53 °C e `DIMM #3` ≈ 56 °C. O limite alto do SPD é 55 °C (crítico 85 °C): **o DIMM #3 está
  acima do limite alto em uso normal**, o que justifica a curva de RAM no grupo lateral.
- iGPU: o único sensor térmico exposto é **`GPU VR SoC`** (regulador de tensão do SoC), não o núcleo gráfico.
  Isso reforça a hipótese do plano (§3): a "temperatura da iGPU" vista no GCC provavelmente não é comparável ao Tctl/Tdie.
  O sugeridor não vincula esse sensor como iGPU; o papel fica *indisponível* até um mapeamento manual.
- Vínculos sugeridos automaticamente (todos **não confirmados**, em âmbar no painel): CPU = Tctl/Tdie, GPU = NVML,
  RAM 1/2 = DIMM #1/#3, VRM MOS = IT8696E Temperature #5, Bomba = IT8696E Fan #5. Confirme na aba Sensores
  depois de validar fisicamente (ex.: carga só na CPU deve mover o VRM; desligar a bomba no BIOS não é necessário —
  basta conferir que o RPM não muda com a carga).

## Mapa físico informado (04/12/2026)

Registrado em **Hardware e conexões** (documentação; nada é enviado ao hardware). Identificação feita pelo usuário
ajustando as curvas no Gigabyte Control Center e observando as fans.

| Grupo | Header(s) | Tach no LHM | Estado |
|---|---|---|---|
| Radiador (3 fans do A15 360, em cadeia) | CPU_FAN | IT8696E Fan #1 | confirmado |
| Bomba A15 | CPU_OPT | IT8696E Fan #5 | confirmado (vínculo do sensor também) |
| Base, entrada inferior (3 fans, 3 pinos, DC) | SYS_FAN2 + SYS_FAN3 + SYS_FAN5_PUMP | IT8696E #3, #4 e IT87952E #1 (média) | confirmado |
| Traseira, saída | SYS_FAN4 | IT87952E Fan #3 | confirmado |
| Lateral, entrada (3 fans) | hub MSI EZ120 (porta 1) em "Sincronização da motherboard", seguindo SYS_FAN1 | IT8696E Fan #2 | confirmado (04/12, após PWM) |

SYS_FAN1 lê ~1880 RPM mas não responde ao GCC: coerente com o hub EZ120 seguindo o MSI Center (USB) e só
devolvendo o tach para a placa. Isso pesa na fase 3: a lateral não seria controlável pelo header da placa, e sim
pelo hub (rota "sincronização com a placa" do plano, §13) ou ficaria com o firmware/MSI Center. SYS_FAN6_PUMP está vazio (0 RPM).

**Evidências da lateral (sessão elevada de 04/12/2026, só leitura):**

- Histórico (5.509 amostras elevadas): SYS_FAN1 fica em 1814–1891 RPM (p5–p95, mediana 1880) com CPU e GPU
  subindo e descendo; correlação com temperatura da CPU 0,04 e da GPU −0,25. Enquanto o GCC levava os controles
  do IT87952E de 10 a 100 % e zerava as fans da base, SYS_FAN1 só caiu ~3,5 % (16:16–16:30) e voltou.
  A correlação de 0,73 com SYS_FAN2 vem basicamente dessa janela de teste, não de controle comum.
- Os controles do IT8696E (inclusive o de SYS_FAN1) leem vazio em **todos** os headers, então isso não separa a
  lateral das outras; o que separa é o RPM não seguir o GCC.
- Hardware presente: USB `VID_0DB0&PID_1F1E` "MPG EZ120 ARGB" (OK), com MSI Center rodando
  (`MSI_Case_Service`, `Mystic_Light_Service`, módulo "Cube Fan" com `MPG_EZ120_x86.dll`).
- Configuração do MSI Center (registro `HKLM\SOFTWARE\WOW6432Node\MSI\MSI Center\Component\Cube Fan`):
  canal ativo com `Mode=1` e **`MBControl=1`** (o hub segue o sinal da placa), chave `Fan\Mode=Silent`.
  A curva interna gravada do hub é 35/40/50/81 °C → 28/50/70/100 %. Log do módulo: `FanModeIndex : 0`.

- Telas do usuário (04/12/2026): MSI Center mostra o EZ120 com "Sincronização da motherboard" ligada,
  Port 1 = 1875 RPM e Ports 2–4 = 0 (as 3 fans laterais provavelmente encadeadas na porta 1). No GCC, "System 1"
  usa o perfil Ultra Silent (Slope, ponto de monitoramento CPU), que vai de ~22 % a 55 °C até 100 % a 70 °C.
  No histórico, com a CPU entre 60 e 80 °C (curva pedindo 60–100 %), SYS_FAN1 ficou com mediana 1880 RPM em
  todas as faixas: o hub não segue o duty do header.

Leitura (antes da mudança): o hub estava em "seguir a placa", mas o header não mandava PWM, então a rotação ficava fixa.

**Confirmação após PWM (04/12/2026, 17:21):** o usuário colocou todos os headers em PWM na BIOS. Teste de carga
de 90 s em todos os núcleos (Tctl 54 → 75 °C), com o app elevado só lendo:

| Header | Repouso (54 °C) | Carga (75 °C) | Responde |
|---|---|---|---|
| SYS_FAN1 → hub EZ120 (lateral) | ~1060 RPM | ~1905 RPM | sim |
| CPU_FAN (radiador) | ~850 RPM | ~2045 RPM | sim |
| CPU_OPT (bomba) | ~3080 RPM | ~3400 RPM | sim |
| SYS_FAN4 (traseira) | ~495 RPM | ~1505 RPM | sim (IT87952E: 23 → 100 %) |
| SYS_FAN2 / SYS_FAN3 / SYS_FAN5 (base) | ~1515 / ~1490 / ~1445 RPM | ~1493 / ~1475 / ~1430 RPM | quase fixo (curva da base no GCC não segue a CPU) |

Com isso a lateral passa a ser controlável pelo header SYS_FAN1 (rota "sincronização com a placa", §13).
Ponto em aberto para a fase 3: mesmo em PWM, o LHM 0.9.6 continua lendo **vazio** o duty de todos os headers do
IT8696E (CPU_FAN, SYS_FAN1–3, CPU_OPT); só os do IT87952E (SYS_FAN4/5/6) têm duty legível. Escrever nesses
headers exige qualificar primeiro se o LHM consegue ler e restaurar o modo deles.

Desde a 0.3.2, vínculos de sensores e tachs gravados são preservados mesmo quando o app abre sem elevação
(o Super I/O não é enumerado): aparecem como "indisponível agora" em vez de serem apagados ou reabertos como sugestão.

## Pendências (próximas fases do plano)

1. **Fase 0 (qualificar a máquina): concluída em 04/12/2026.** Portão de saída do plano (§21): sensores críticos
   mapeados, lacunas explícitas e rota de controle escolhida.
   - Vínculos conferidos com os rótulos do GCC (System 1 35 °C, PCH 52 °C, CPU 64 °C, PCIEX16 48 °C, VRM MOS 46 °C
     ↔ IT8696E temperatura #1–#5): CPU = `Core (Tctl/Tdie)`, GPU = NVML GPU Core, RAM 1/2 = SPD dos DIMMs 2 e 4,
     VRM MOS = IT8696E temperatura #5. **iGPU:** o único sensor exposto é `GPU VR SoC` (regulador da iGPU), um
     indicador aproximado, não a temperatura do núcleo gráfico.
   - Duty vazio no IT8696E: no LHM 0.9.6 (`IT87XX.cs`) o controle fica `null` quando o bit 0x80 do registrador PWM
     está ligado, ou seja, o header está no **modo automático do chip** (curva gravada pela BIOS/GCC). Não é falha.
     `SetControl` salva os registradores originais na primeira escrita e `SetDefault` os devolve.
     O IT87952E mostra duty porque o GCC o controla em modo software (o valor muda com a curva do GCC).
   - Issue 1683 do LHM: no X870E AORUS MASTER, ventoinhas **PWM** no IT8696E são controláveis e as **DC** não.
     Todos os headers estão em PWM desde 04/12.
   - Rota escolhida por canal: radiador (CPU_FAN), lateral (SYS_FAN1 → hub EZ120 sincronizado), base (SYS_FAN2,
     SYS_FAN3, SYS_FAN5_PUMP) e traseira (SYS_FAN4) via LHM, um canal por vez após ensaio. **Bomba (CPU_OPT) fica
     no firmware.** Nos headers do IT87952E o GCC é escritor ativo: precisa ceder o canal antes do nosso controle.
2. **Fase 3 (controle qualificado): iniciada.**
   - Feito: `FanLed.Qualify`, ensaio supervisionado de **um** canal (FAN-002), separado do app (o app continua sem
     caminho de escrita). Linha de base de 10 s → degraus de duty acima do mínimo do canal (padrão 70/50/35 %, 15 s
     cada) → `SetDefault` → confirma o retorno ao modo original e ao RPM da linha de base. Aborta e restaura com
     CPU ≥ 85 °C, sensor ausente ou ventoinha parada por 5 s; Ctrl+C e encerramento também restauram. Recusa a bomba
     e canais fora do mapa confirmado (`QualificationPolicy`, coberta por testes). Relatório JSON em
     `%LOCALAPPDATA%\FanLedControl\reports\ensaio-<header>-<data>.json`.
   - Uso (pede UAC): `dotnet run --project src\FanLed.Qualify -- --canal SYS_FAN3` mostra o plano sem escrever;
     acrescente `--executar` para o ensaio real.
   - **Ensaio 1, SYS_FAN3 (04/12/2026 17:56):** o chip aceitou 70/50/35 % (leitura confirmou cada valor, sem
     conflito com o GCC) e voltou ao modo automático no fim, com o RPM da linha de base. Mas o RPM ficou em ~1478
     em todos os degraus: **a fan não obedece ao PWM.** Junto com o histórico (em DC a base variava 1150–1520 RPM
     com o GCC; desde a mudança para PWM fica presa em ~1480–1520, o máximo), a hipótese é que as fans da base
     são de 3 pinos (DC) e agora rodam sempre a 100 %. Recomendação: voltar SYS_FAN2, SYS_FAN3 e SYS_FAN5 para
     DC na BIOS. Em DC, o controle pelo LHM no IT8696E provavelmente não funciona (issue 1683): a base fica com o
     firmware/GCC até um ensaio em DC provar o contrário. A ferramenta em si funcionou: escreveu, leu de volta e restaurou.
   - **Ensaio 2, SYS_FAN1 → hub EZ120, lateral (04/12/2026 18:00): aprovado.** 70 % → ~1557 RPM, 50 % → ~1235 RPM,
     35 % → ~953 RPM, cada degrau estável em 4–5 s; a leitura confirmou todos os comandos, sem conflito com GCC ou
     MSI Center. Ao restaurar, o chip voltou ao modo automático: pico curto de ~1660 RPM por ~5 s (o modo automático
     retomando) e depois ~1170 RPM, o valor da curva para a CPU a 56 °C (a linha de base vinha caindo de 1409 para
     1230 RPM com a CPU esfriando). Primeiro canal com controle comprovado pelo nosso software.
     (Uma primeira tentativa saiu sem escrever nada porque o Super I/O não foi detectado ao abrir; a ferramenta
     agora tenta abrir até 5 vezes antes de desistir.)
   - **Ensaio 3, CPU_FAN, radiador (04/12/2026 18:03): aprovado.** 70 % → ~1573 RPM, 55 % → ~1324 RPM,
     40 % → ~1101 RPM, estável em 5–6 s; leitura confirmou todos os comandos. Ao restaurar, o mesmo padrão do
     SYS_FAN1: pico de ~1870 RPM por ~5 s e depois a curva automática (~1030 RPM a 56 °C). O pico na devolução ao
     automático é comportamento do chip e deve ser considerado no handoff do serviço (fase 3).
   - **Ensaio 4, SYS_FAN4, traseira (04/12/2026 18:06): responde, com o GCC como dono.** 70 % → ~1233 RPM,
     50 % → ~987 RPM, 35 % → ~757 RPM, estável em 2–3 s (fan PWM confirmada). Na linha de base o GCC escrevia o
     canal em modo software (54 → 44 %); durante os degraus ele não reescreveu (leitura = comando), provavelmente
     porque só escreve quando o alvo da curva dele muda. Depois da devolução a leitura ficou ~11 s em 35–37 % e
     então o GCC voltou a escrever (41 %). Ou seja: no IT87952E o "modo original" é o GCC, e o nosso controle
     contínuo desse canal exige que o GCC deixe de controlá-lo, senão ele reescreve quando a curva dele mudar.
     O veredito da ferramenta (que comparava com o RPM da linha de base) foi ajustado para esse caso: com linha de
     base em modo software, conta como retorno o outro programa voltar a escrever.
   - **Resultado da rodada:** controle comprovado em CPU_FAN (radiador) e SYS_FAN1 (lateral); SYS_FAN4 (traseira)
     responde mas é disputado com o GCC; base não obedece ao PWM (voltar para DC); bomba fica no firmware.
   - **Base em DC (04/12/2026, após o usuário voltar SYS_FAN2/3/5 para DC na BIOS):** os três respondem ao nosso
     comando, **inclusive no IT8696E**, ao contrário do relato da issue 1683:
     SYS_FAN5 (IT87952E) 70/50/35 % → ~1189/957/737 RPM, GCC retomou o canal (90 %) após a devolução;
     SYS_FAN3 (IT8696E) → ~1214/948/713 RPM, voltou ao automático; SYS_FAN2 (IT8696E) → ~1262/1001/770 RPM,
     voltou ao automático. No SYS_FAN2 a devolução em DC gerou um artefato de tach de 1 s (5400 RPM e depois
     307 RPM) antes de estabilizar em ~666 RPM no automático; a ferramenta marcou "atenção" porque a linha de base
     era ~872 RPM, mas a curva automática da base oscila (SYS_FAN3 variou 728–996 RPM na própria linha de base).
     O filtro de picos do motor precisa tratar esse artefato da devolução em DC.
   - **Mapa atualizado no app:** base marcada como DC; notas dos ensaios em cada grupo; vínculos de CPU, GPU, RAM 1/2
     e VRM marcados como verificados (conferidos com os rótulos do GCC); iGPU segue não verificada (sensor aproximado).
   - **Resultado consolidado:** controle comprovado em radiador (CPU_FAN), lateral (SYS_FAN1) e base (SYS_FAN2,
     SYS_FAN3 em DC); SYS_FAN4 (traseira) e SYS_FAN5 (base) respondem, mas o GCC é escritor ativo neles; bomba no firmware.
   - **Serviço de controle (1.1.0):** `FanLedControlService` (projeto `FanLed.Service`), serviço Windows sem pacotes
     extras (host SCM via advapi32), roda como LocalSystem a partir de `%ProgramFiles%\FanLedControl\Servico`.
     A 1 Hz lê os sensores, roda o mesmo motor com o perfil ativo e os vínculos do app, e aplica o duty pelo
     `ControlSupervisor` (`FanLed.Control`, lógica pura com 10 testes):
     - só escreve com `control.json` ligado, só nos grupos marcados e só em canais aprovados no ensaio; canais com
       dono externo (GCC: SYS_FAN4 e SYS_FAN5) só depois de o usuário confirmar que o GCC cedeu; bomba nunca;
     - duty limitado ao mínimo do canal (radiador 40 %, demais 30 %) e a 100 %; CPU ≥ 90 °C, fallback ou limite
       crítico do grupo → 100 %; motor sem decisão recente (> 5 s) → devolve ao firmware;
     - ventoinha parada (< 200 RPM por 5 ciclos), tach ausente ou leitura diferente do comando por 3 ciclos (outro
       programa escrevendo) → devolve ao firmware e trava o canal até "Reconhecer falhas"; picos de tach acima de
       4000 RPM (artefato da devolução em DC) são descartados;
     - parar o serviço, desligamento, suspensão, erro no ciclo ou exceção não tratada → `SetDefault` em todos os
       canais escritos; na retomada o hardware é reaberto e só volta a escrever com leituras novas;
     - pipe local `FanLedControl.Control` com ACL (SYSTEM/Administradores total, usuário interativo leitura e escrita):
       estado, devolver tudo ao firmware (também desliga a chave geral), recarregar e reconhecer falhas;
     - log em `%LOCALAPPDATA%\FanLedControl\logs\servico.log`.
   - **App:** Configurações → *Controle real* mostra o estado do serviço e de cada canal, os grupos permitidos, a
     chave geral (com confirmação) e os botões *Devolver tudo ao firmware* e *Reconhecer falhas*. O app continua
     sem caminho de escrita: ele só grava `control.json` e conversa com o serviço pelo pipe.
   - **Instalar o serviço** (PowerShell como administrador, a partir do pacote): `.\servico.ps1 -Instalar`;
     `-Status` mostra o estado e o fim do log; `-Remover` para, devolve os canais e apaga. Instalar não liga o controle.
     Modo supervisionado no terminal: `FanLedControlService --console --segundos 120` (Ctrl+C devolve tudo).
   - **Limite conhecido:** se o processo for morto ou o Windows travar, o chip mantém o último duty até a BIOS
     reassumir. O SCM reinicia o serviço em 10 s; como o LHM captura o "modo original" na primeira escrita, um canal
     herdado em modo software não volta ao automático pela devolução — o serviço registra um aviso e só um reinício
     do PC restaura o automático da BIOS.
   - **Primeira execução supervisionada do serviço (04/12/2026 19:02–19:04, só a lateral, modo console):** 6/6 canais
     encontrados, perfil Equilibrado v4; o serviço controlou o SYS_FAN1 por 120 ciclos com 40–41 % (curva da CPU
     dominando com a CPU a 55–59 °C), lateral estável em ~1055–1080 RPM depois da transição inicial (1383 RPM no
     automático), sem falhas nem conflitos; ao fim devolveu o canal ao firmware. `control.json` voltou a desligado.
   - **Versão 1.1.0 instalada (04/12/2026 19:06):** serviço `FanLedControl` em início automático, 6/6 canais.
     **Controle real ligado só na lateral às 19:10:** a curva do perfil levou o SYS_FAN1 de 41 % (~1075 RPM, RAM
     dominando, CPU 55 °C) a 51 % (~1220 RPM, CPU 65 °C), sem falhas; os demais canais seguiram com a BIOS.
   - **Ensaios de saída com o serviço instalado (lateral):**
     - *Devolução pelo app* (pipe `ReleaseAll`, 19:15:33): canal devolvido no mesmo segundo, chave geral gravada como
       desligada, chip de volta ao automático (pico de ~1490 RPM, depois ~1160 RPM); ao religar `control.json` o
       serviço reassumiu em 1 s (41 %, ~1075 RPM). **Aprovado.**
     - *Parar e iniciar o serviço* (19:17:25 → 19:17:51): ao parar, devolução imediata e automático do chip (pico de
       ~1790 RPM, depois ~1125 RPM); ao iniciar, encontrou o canal no automático (sem aviso de modo software herdado)
       e reassumiu a 40 % em 3 s. **Aprovado.**
     - Correção junto com o ensaio: o Windows manda dois avisos de retomada após a suspensão; o segundo, sem suspensão
       pendente e com o hardware reaberto há menos de 30 s, agora é ignorado (antes devolvia e reassumia os canais à toa).
     - *Suspensão S3 e retomada* (19:26, via `SetSuspendState`): o serviço recebeu o aviso e devolveu o SYS_FAN1 ao
       firmware antes de dormir; ao acordar, reabriu o hardware uma vez (6/6 canais, sem aviso de modo software
       herdado), ignorou o segundo aviso de retomada e reassumiu com leituras novas. Logo após acordar comandou 59 %
       (CPU aquecida pela retomada) e desceu pela rampa até 41 % (~1087 RPM) em menos de 1 min; os demais canais
       seguiram com a BIOS. O histórico do app tem uma lacuna durante a suspensão (o app também dorme); a prova da
       devolução é o log do serviço. **Aprovado.**
     - *Falha do processo* (morte forçada com `Stop-Process -Force`, 19:30:25): sem chance de devolver, o chip manteve
       o último comando (45 %, ~1150 RPM) — a ventoinha não parou nem disparou. O SCM reiniciou o serviço em 11 s; o
       novo processo achou os 6 canais, registrou o aviso de SYS_FAN1 herdado em modo software (45 %) e reassumiu a
       40 % (~1070 RPM) às 19:30:40, ~14 s após a morte. **Aprovado**, com o limite conhecido: até o próximo reinício
       do PC, devolver a lateral mantém o duty em vez de voltar ao automático da BIOS.
     - *Reinício do PC com o controle ligado* (19:31:47 → boot 19:32:20): no desligamento o serviço devolveu o SYS_FAN1
       ao firmware; no boot subiu sozinho (19:32:43), achou 6/6 canais **sem** aviso de modo software herdado (o
       reinício limpou a sobra da morte forçada) e reassumiu a lateral. **Aprovado.**
     - **Achado no reinício: o GCC também escreve no IT8696E.** O GCC abre no logon (19:32:44) e ~1 min depois
       (19:33:47) reaplicou suas configurações de ventoinha no SYS_FAN1. O serviço detectou a leitura diferente do
       comando e devolveu o canal (falha travada "outro programa reescreveu o canal"), como manda a regra de um
       escritor por canal. Mas a devolução (`SetDefault`) regravou os registradores capturados no boot por cima do
       que o GCC tinha acabado de escrever, e o canal ficou num estado misto: lateral presa em ~404 RPM com a CPU a
       65–76 °C (no automático da BIOS eram ~1160 RPM a 56 °C). Ao reconhecer a falha (19:35:44) o serviço reassumiu
       e seguiu a curva por 90 s sem novo conflito: o GCC escreve uma vez no logon, não continuamente.
     - **Decisão (04/12/2026): o nosso serviço é o dono das ventoinhas; o GCC saiu da inicialização.** O GCC abria
       pela tarefa agendada `\GCC` (logon, privilégio mais alto, `GCC.exe -b`), agora **desativada**; backup da
       definição em `%LOCALAPPDATA%\FanLedControl\backup-tarefa-GCC.xml` (reativar: `Enable-ScheduledTask -TaskName GCC`
       como administrador). O GCC continua instalado para uso manual; o `EasyTuneEngineService` segue ativo. Abrir o
       GCC à mão pode reaplicar as ventoinhas dele e disparar o mesmo conflito.
   - **1.2.0 (instalada em 04/12/2026 19:47, app e serviço): ferramentas do soak test.**
     - O serviço grava um resumo por minuto em `logs\minuto-AAAAMMDD.csv` (uma linha `_sistema` por minuto com CPU
       máxima e média, mais uma linha por canal que esteve controlado ou em falha: segundos controlado/em falha, faixa
       de duty e RPM mínimo/médio/máximo). Guarda 14 dias. Não depende do app aberto.
     - Configurações → *Controle real* → **Relatório de estabilidade (24 h)**: junta os resumos e o `servico.log`
       (cobertura do serviço e maior lacuna, CPU, cada canal, inícios/encerramentos/suspensões, devoluções por falha
       — as planejadas não contam —, avisos) e salva em `reports\estabilidade-<data>.txt`.
     - O serviço avisa no log e no app quando abre ou fecha um programa que também escreve nas ventoinhas (GCC,
       FanControl, SpeedFan, Argus Monitor). Só avisa; não fecha nada.
     - O período do relatório começa no primeiro minuto com resumo (antes disso não há como saber se o serviço
       estava ativo).
     - 100 testes (11 novos: resumo por minuto, relatório, período, classificação das devoluções e detecção).
     - Conferido após instalar: serviço 1.2.0 reassumiu a lateral, gravou o primeiro minuto e registrou
       "Programa de ventoinha aberto: GCC" (o GCC ainda estava aberto desde o logon anterior à mudança).
   - **Logon limpo confirmado (reinício 04/12/2026 19:53):** o GCC não abriu (tarefa desativada); o serviço 1.2.0
     subiu às 19:53:22, achou 6/6 canais e controlou o SYS_FAN1 sem nenhuma devolução nos primeiros 9 min
     (resumo por minuto: 60 s controlado e 0 s em falha em todos os minutos; duty 42–83 % acompanhando a CPU no
     pós-boot, 1096–1705 RPM). Nenhum programa de ventoinha aberto.
     Observação para a fase da traseira/base: mesmo sem o GCC, o IT87952E segue mostrando duty (SYS_FAN4 77 %,
     SYS_FAN5 100 %); falta descobrir se é o automático da BIOS que expõe o valor ou outro escritor (o
     `EasyTuneEngineService` continua ativo) antes de ensaiar esses canais sem o GCC.
   - **Soak test da lateral iniciado em 04/12/2026 19:53** (24 h de uso normal; ao fim, *Relatório de estabilidade*).
   - Falta: resultado do soak test, decidir com o GCC o dono de SYS_FAN4/SYS_FAN5, medir duty de
     partida/mínimo e soak test de 24–72 h (§20) antes de ampliar para radiador e base.
3. **Fase 4 (RGB):** processo separado com OpenRGB SDK local (placa 048D:5711), depois A15/fans/RAM; o hub EZ120 depende da prova do modo sync.
   - **RGB-001, inventário somente leitura (04/12/2026 23:06):** `dotnet run --project src\FanLed.Probe -- --rgb`
     (projeto `FanLed.Lighting`: enumeração HID e cliente do RGB Fusion 2 que só aceita os pedidos de leitura
     0x60/0x61; 9 testes do decodificador). Relatório em `%LOCALAPPDATA%\FanLedControl\reports\iluminacao-*.json`.
     - Placa: `IT5711-GIGABYTE V1.0.24.5`, firmware 1.0.24.5 (id 0x05, revisão 0x18), chip 0x5711C000; três coleções
       HID (0xFF89/0x10, **0xFF89/0xCC** = controle, 0x0059/0x01 = **LampArray**). Recursos 0x03: iluminação
       persistente/ARGB Gen2 e LampArray (Iluminação dinâmica do Windows, hoje desligada: `AmbientLightingEnabled=0`).
     - Seis canais ARGB (D_LED1–4 prováveis + 2 da placa), todos configurados para até 32 LEDs e ordem de cor GRB;
       RGB 12 V em BGR. A contagem real de LEDs exige a varredura Gen2 (possível, não executada).
     - Hub EZ120: uma coleção HID 0xFF72/0xA1 (só descritor lido); luzes com o Mystic Light (12 LEDs, cor fixa),
       sem suporte no OpenRGB.
     - Achado do código do OpenRGB 1.1: abrir o 5711 já escreve (reset dos efeitos 0x20–0x28/0x90–0x92, desliga
       LampArray 0x48, beat 0x31 e efeitos internos 0x32), sem gravar em flash. Testar só com aprovação.
   - **LampArray da placa, leitura (04/12/2026 23:26):** o mesmo `--rgb` lê a coleção HID 0x59 pelo protocolo padrão
     (relatório de atributos + um pedido de atributos por LED; nenhum relatório de cor ou de modo enviado; 6 testes).
     A placa se apresenta como **gabinete com 1 LED virtual** (caixa de 10 mm, posição 0/0/0, propósito "destaque",
     255 níveis por cor, atualização mínima 0,3 ms, latência 4 ms). Ou seja: pelo LampArray só existe **uma cor
     para a placa inteira**; ele não informa quantos LEDs há nem onde ficam. Relatórios presentes no descritor:
     1 atributos, 2/3 pedido e resposta por LED, 4 multi-update, 5 range-update, 6 controle (AutonomousMode).
     A contagem real continua dependendo da varredura Gen2 do 5711 ou do mapa físico.
   - **Primeiro ensaio de cor via LampArray (05/12/2026 00:13, aprovado pelo usuário):**
     `dotnet run --project src\FanLed.Probe -- --luz-teste --segundos 15 --atraso 30` (log em `logs\ensaio-luz.log`;
     `--luz-devolver` devolve o controle à placa). Sequência: AutonomousMode=0, vermelho/verde/azul 15 s cada
     (range update reenviado a cada 1 s), AutonomousMode=1. A placa aceitou todos os comandos. O relatório de controle
     só aceita escrita (leitura dá erro 31), então o estado original foi assumido como autônomo (padrão do protocolo)
     e a devolução só pode ser conferida visualmente.
     **Resultado (repetido às 00:16, observado pelo usuário): aprovado.** Todas as luzes do PC seguiram
     vermelho → verde → azul (placa, bloco do A15, fans do radiador, lateral pelo hub EZ120, base e traseira); só a
     RAM continuou no arco-íris dela. Ao devolver o modo autônomo, tudo voltou ao arco-íris anterior.
     Conclusão: o LampArray da placa comanda a iluminação inteira do gabinete como **uma cor única** (o EZ120 repassa
     o ARGB da placa); a RAM é um controlador separado (SMBus), fora desta rota. Rota escolhida para a cor térmica:
     LampArray pelo serviço, sem OpenRGB; cores por zona ficam para depois, se forem desejadas.
   - **Cor térmica pelo serviço (versão 1.3.0, instalada em 05/12/2026 às 23:17 após o soak test de 27 h sem falhas;
     luzes ligadas pelo usuário às 23:19):** `LightingSupervisor`
     (`FanLed.Control`, lógica pura, 9 testes) + `LampArrayLightOutput` (serviço). A cada ciclo de 1 s o serviço
     calcula o quadro do perfil ativo (`ThermalColorMapper`, mesmo cálculo da prévia) e envia a cor ao LampArray.
     Chave própria `LightingEnabled` no control.json, independente das ventoinhas, ligada em Configurações →
     Controle real → "Aplicar a cor térmica nas luzes do gabinete" (com confirmação). Regras: arco-íris/respiração
     ficam com o efeito salvo na placa; falha de escrita devolve à placa e tenta de novo em 30 s; parada,
     suspensão, erro no ciclo e "Devolver tudo ao firmware" devolvem as luzes; um marcador
     (`luzes-em-controle.flag`) faz o serviço devolver as luzes ao iniciar se a execução anterior foi morta.
     Falha nas luzes nunca interrompe o ciclo térmico. Desligar só o controle das ventoinhas agora usa Reload
     (as luzes não são afetadas).
   - **Faixa de temperatura e alerta piscante (versão 1.3.1, empacotada):** no modo "Temperatura de um componente"
     a aba Iluminação edita a faixa da paleta (`Ranges`, pedido do usuário: CPU 30 °C azul → 80 °C vermelho; abaixo
     fica azul, acima fica vermelho). Novo `BlinkAboveCelsius` (pedido: 85 °C): com a temperatura do componente de
     origem no limite ou acima a cor pisca 1 s acesa / 1 s apagada (um quadro por ciclo do serviço) e para 2 °C
     abaixo (histerese); sem leitura mantém o estado. Prévia do app pisca junto. 11 testes novos (134 no total).
     Instalada em 05/12/2026 às 23:27 (serviço) e 23:28 (app); perfil Equilibrado ajustado para v6 (backup em
     `profiles\equilibrado.json.antes-1.3.1`). Incidente: depois da partida das 23:27 o serviço ficou sem a
     temperatura da CPU por 3 min (lateral em fallback de 100 % e cor de alerta, comportamento seguro); reiniciar o
     serviço às 23:30 resolveu. Suspeita, não confirmada: o LHM do serviço iniciou enquanto o app elevado também
     usava o driver.
   - **Recuperação de sensores (versão 1.3.2, empacotada):** `SensorRecovery` (`FanLed.Control`, 5 testes). Se a CPU
     fica sem leitura ou um grupo entra em fallback, o serviço espera 15 s e reabre só os provedores de LEITURA
     (NVML + LHM); continuando a faltar, tenta de novo após 60 s, 120 s e depois a cada 5 min. Os canais de escrita
     (`LhmChannelIo`) não são reabertos, para não perder o modo original capturado. O fallback de segurança segue
     valendo durante a espera; tentativas e retorno ficam no `servico.log`. Ainda não exercitado com uma falha real.
     Instalada em 05/12/2026 às 23:35.
   - **Leituras pelo serviço e cor dos LEDs (versão 1.4.0, instalada em 05/12/2026 às 23:51; app sem elevação lendo CPU/RAM/VRM pelo serviço, conferido no histórico):**
     - O serviço (SYSTEM) repassa descritores e últimas amostras pelo pipe (`ControlRequestKind.Sensors` →
       `SensorFeed`; duas instâncias do pipe). O app usa `ServiceSensorProvider` quando o serviço responde: CPU,
       Super I/O e RAM sem administrador, e sem um segundo LHM disputando o driver (suspeita do incidente das 23:27).
       A idade de cada amostra é recalculada pelo UTC do serviço e projetada no relógio do app. Serviço parado por
       mais de 10 s → leitura local (LHM/NVML do app); serviço de volta → checagem a cada 30 s volta a usá-lo.
       O aviso "Reinicie como administrador" só aparece sem serviço e sem elevação.
     - Erro de leitura no app nunca afetou as ventoinhas: o app só simula; o serviço tem leitura própria.
     - Luzes: `Saturation` (0–200 %, prévia e LEDs) e `LedGamma` (1,0–3,0, só no hardware: (v/255)^γ por canal,
       porque LEDs são lineares e tons baixos "lavam" a cor). O rótulo "Gamma" virou "Curva do brilho".
     - GPU: as ventoinhas da placa de vídeo seguem o firmware da própria GPU (o app só lê); a curva "gpu" já entra no
       máximo de todos os grupos, mas só a lateral é controlada pelo serviço hoje.
     - 145 testes.
     - Ajuste escolhido pelo usuário (perfil Equilibrado v12, 05/12/2026 às 23:52): saturação 200 %, correção dos LEDs
       1,0 (sem correção), faixa da CPU 30–80 °C, piscar em 85 °C. Resultado relatado: "a cor ficou legal agora".
   - **Controle de todas as fans do gabinete, etapa 1 (06/12/2026 às 00:08, marcado pelo usuário no app):** grupos
     radiador, lateral, base e traseira no control.json. O serviço escreve CPU_FAN, SYS_FAN1, SYS_FAN2 e SYS_FAN3
     (IT8696E). SYS_FAN4 (traseira) e SYS_FAN5_PUMP (base) ficam com o dono externo ("GCC controla este header"):
     no IT87952E o duty muda sozinho mesmo com o app do GCC fechado e a tarefa dele desativada (SYS_FAN5 ~2800
     mudanças no histórico, 92–100 %; SYS_FAN4 73–77 %). Suspeito: EasyTuneEngineService (serviço automático da
     Gigabyte). Primeiros 4 min sem falhas: CPU ~57 °C, radiador 40 % ≈ 1105 RPM (antes, BIOS ≈ 1530), SYS_FAN2/3
     40 % ≈ 840/797 RPM, lateral 56 % ≈ 1342 RPM. Etapa 2 (IT87952E) depende de confirmar quem escreve lá.
   - **Teste do EasyTuneEngineService (06/12/2026, 00:14:31–00:17:41, aprovado pelo usuário):** serviço da Gigabyte
     parado por 3 min e religado. O duty do SYS_FAN5 mudou 10× nos 3 min antes, 22× com ele parado e 18× depois
     (92–100 %); SYS_FAN4 fixo em 77 % nas três janelas. Conclusão: não é ele; com o GCC fechado o que muda é a curva
     automática do próprio IT87952E (o LHM lê o duty desse chip mesmo no automático). A marca "GCC" nesses headers
     vale só com o GCC aberto.
   - **Versão 1.4.1 (só o app, empacotada):** Configurações → Controle real ganhou "Liberar SYS_FAN4 e SYS_FAN5 para o
     serviço (o GCC precisa ficar fechado)", que grava `ReleasedByExternalOwner` com confirmação. O app agora relê o
     control.json antes de cada mudança (não grava por cima de alteração feita fora dele).
     Instalada em 06/12/2026 às 00:24. **Etapa 2 ativa às 00:25:43** (usuário marcou a opção): os 6 headers do
     gabinete com o serviço, bomba com a BIOS. 4 min sem falhas, duty lido = comando (sem disputa), SYS_FAN5
     ≈ 1450 → ≈ 850 RPM e SYS_FAN4 ≈ 1285 → ≈ 880 RPM, CPU média 57 °C. **Devolução conferida às 00:53:34**
     (opção desmarcada): em 1 s SYS_FAN5 voltou a 92 → 98 → 100 % e SYS_FAN4 a 79 %, RPM ≈ 1464/1321, ou seja, a
     curva automática do chip reassume sozinha.
   - **Versão 1.4.2 (só o app, empacotada):** o usuário trocou para o perfil Silencioso (modo de luz "Demanda
     combinada") e os campos da faixa em °C sumiram — eles só existem no modo "Temperatura de um componente" e a
     iluminação é por perfil. A aba Iluminação agora explica isso quando a faixa está escondida e ganhou "Copiar esta
     iluminação para os outros perfis" (com confirmação; curvas e grupos não mudam).
   - **Versão 1.4.3 (app e serviço): a RAM acompanha a cor do gabinete.** Os dois pentes Kingston Fury Beast DDR5
     (KF560C30, SMBus 0x61 e 0x63) recebem a mesma cor térmica do LampArray. O controlador só aplica o efeito quando
     a transação abre nos dois, grava o mesmo registrador nos dois e fecha os dois; o índice dos dois fica 0. Ensaio
     das 21:29 de 17/12/2026 (horário de Brasília): os dois foram juntos de vermelho a verde e azul e os registradores
     lidos de volta bateram (modo estático, índice 0, 255,0,0). Se a RAM não responder, o gabinete continua. Parar o
     serviço, desligar a opção, suspender ou falhar devolve o efeito que a RAM tinha ao assumir o controle. Arco-íris
     e respiração continuam com o efeito da placa. 6 testes do protocolo.
4. Agregados de histórico de 5 s/1 min, exportação de sessão, perfil por aplicativo, instalador assinado (MSIX) e soak test de 24–72 h com ciclos de suspensão (§20).

## Estrutura

```
src/
  FanLed.Domain            sensores, qualidade, curvas, perfis, validação, perfis padrão
  FanLed.Contracts         ISensorProvider (somente leitura) e capacidades
  FanLed.Engine            motor determinístico, filtros, registro de sensores, cores, simulação
  FanLed.Storage           perfis/configurações JSON e histórico SQLite
  FanLed.Hardware.Lhm      LibreHardwareMonitor 0.9.6 (MPL-2.0)
  FanLed.Hardware.Nvidia   NVML via P/Invoke
  FanLed.Lighting          iluminação: enumeração HID e leitura da configuração do RGB Fusion 2 (fase 4)
  FanLed.Qualify           ensaio supervisionado de um canal
  FanLed.Control           regras do controle real (ControlSupervisor) e protocolo do pipe
  FanLed.Service           serviço Windows de controle (escreve só nos canais aprovados e com control.json ligado)
  FanLed.Desktop           app WPF: widget, bandeja, painel
  FanLed.Probe             relatório de capacidade (fase 0)
tests/FanLed.Engine.Tests  xUnit
scripts/                   publicar.ps1, instalar.ps1 (atualizar/reverter), desinstalar.ps1
dist/                      pacotes gerados (fora do controle de versão)
planejamento-2026-12-04/   investigação, plano, imagens e evidências (sessão anterior)
```

## Licença

Este repositório está sob a licença MIT. Veja [LICENSE](LICENSE). Copyright (c) 2026 Lucas Santos.

O LibreHardwareMonitor, usado em `FanLed.Hardware.Lhm`, continua sob MPL-2.0. Os componentes incluídos no pacote estão em [TERCEIROS.md](TERCEIROS.md). Os trechos em `planejamento-2026-12-04/referencias/` são cópias de referência e mantêm a licença original de cada um.
