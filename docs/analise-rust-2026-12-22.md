# Reescrever o Fan & LED Control em Rust: análise e plano

Medições feitas em 22/12/2026, nesta máquina (Ryzen 5 9600X, 12 threads), com o app 1.4.3 e o serviço 1.4.0 em uso normal.

> **Situação:** a correção do histórico recomendada aqui foi feita em C# na versão 1.5.0. Os números abaixo são de antes dela.

## Conclusão

**Não vale reescrever agora.** O programa já usa cerca de 0,19% da CPU, então o Rust quase não teria o que melhorar em desempenho. O desperdício que encontrei está na forma como o histórico é gravado: cerca de 44 GB de escrita por dia. Isso se corrige em C#, e um programa em Rust com o mesmo desenho teria o mesmo problema.

O Rust traria uma redução real de memória. O preço seria reescrever o acesso às ventoinhas, a parte mais arriscada e que hoje está testada e estável.

**Recomendação:** corrigir o C# (fase 1), medir de novo e só então decidir se o *serviço* merece uma versão em Rust. A interface fica em WPF.

## O que foi medido

| | Serviço | App | Total |
|---|---|---|---|
| CPU (média de 60 s) | 0,13% | 0,06% | **0,19%** |
| Memória em uso só pelo processo | 60,5 MB | 25,3 MB | **86 MB** |
| Memória reservada (private bytes) | 116 MB | 125 MB | 241 MB |
| Escrita pedida ao Windows | 2,9 GB/dia | **44,1 GB/dia** | 47 GB/dia |

- A média do app desde que foi aberto, há 48 h, confirma a escrita: 90,3 GB acumulados, ou 45 GB/dia.
- O número é o que o programa pede ao Windows. O gasto físico no SSD pode ser um pouco diferente.
- A escrita do serviço inclui a conversa com o app. Não separei as parcelas.
- `history.db` tem 382 MB para apenas 24 h de histórico. Ele não cresce sem limite, porque a retenção de 24 h funciona.

**O .NET não é o peso principal.** Programas vazios medidos na mesma máquina:

| Programa vazio em .NET 10 | Memória em uso só pelo processo |
|---|---|
| Console | 3,6 MB |
| Janela WPF | 32,3 MB |

O serviço usa 60,5 MB, contra 3,6 MB do console vazio. A diferença vem do LibreHardwareMonitor (LHM), das outras bibliotecas e do nosso código. A divisão entre eles não foi medida.

## Onde está o desperdício

1. **O histórico grava a cada segundo.** São 41 sensores por segundo, um a um, com o nome completo do sensor repetido na tabela e no índice. Cada lote ainda abre e fecha o banco ([HistoryStore.cs](../src/FanLed.Storage/HistoryStore.cs)). Testei outros formatos com 3 h de dados reais, numa cópia:

   | Formato | Tamanho projetado para 24 h |
   |---|---|
   | Atual | 331 MB |
   | Sensor como número | 76 MB |
   | Sensor como número, gravando só mudanças (1 casa decimal, ao menos 1 ponto por minuto) | **33 MB** |

2. **O serviço lê o chip das ventoinhas duas vezes por segundo.** Há duas instâncias do LHM: uma para leitura ([LhmSensorProvider.cs](../src/FanLed.Hardware.Lhm/LhmSensorProvider.cs)) e outra para escrita ([LhmChannelIo.cs](../src/FanLed.Service/LhmChannelIo.cs)). As duas incluem a placa-mãe.
3. **O serviço reenvia a descrição de todos os sensores ao app a cada segundo**, embora ela quase nunca mude.
4. **O coletor de lixo do .NET está na configuração padrão.** Há opções que devolvem memória mais cedo. O ganho aqui precisa ser medido.

## O que o Rust mudaria

| Aspecto | Efeito esperado |
|---|---|
| CPU | Imperceptível. Mesmo com custo zero, o ganho máximo seria 0,19%. |
| Memória | Ganho real, sobretudo no serviço. O máximo teórico é perto de 86 MB; não há protótipo para dizer quanto viria. |
| Escrita em disco | Nenhum ganho por si só. Depende do desenho do histórico. |
| Instalação | Executável único, sem exigir o .NET. O pacote atual já é pequeno (15 MB, sem o runtime). |
| Pausas do coletor de lixo | Deixariam de existir, mas não fazem diferença num ciclo de 1 segundo. |
| Segurança das ventoinhas | Piora no começo: troca código testado em uso por código novo. |

## O tamanho da reescrita

| Parte | Linhas hoje | Dificuldade em Rust |
|---|---|---|
| Regras: curvas, motor, supervisor, armazenamento | 2.833 | Baixa. Há 118 métodos de teste para guiar. |
| Interface (WPF) | 6.860 | Alta. É mais da metade do código e seria refeita do zero (Slint é o candidato mais leve). |
| Serviço, luzes, NVIDIA e RAM | 2.327 | Média. Há bibliotecas prontas para serviço do Windows, NVML, HID e SQLite. |
| Ferramentas de ensaio | 703 | Podem continuar em C#. |
| **Substituir o LHM** | ~2.800 no LHM, só nos 4 arquivos principais | **Muito alta.** |

O LHM é o obstáculo. Ele conhece os dois chips de ventoinha da placa (IT8696E e IT87952E), a temperatura do Ryzen e o controlador próprio da Gigabyte. Não encontrei biblioteca em Rust que controle esses chips. A mais próxima, `chromatic-hardware`, só monitora e é muito nova. Seria preciso portar esse código e conversar direto com o driver PawnIO.

O que pode dar errado nessa parte:

- Uma ventoinha não voltar ao automático da BIOS quando o serviço para.
- Conflito com o controlador da Gigabyte, que também escreve nesses chips.
- Refazer toda a qualificação: 6 canais, suspensão, morte forçada, reinício e teste de 24 h.

**Licença:** código portado do LHM continua sob MPL-2.0 nos arquivos correspondentes. É compatível com o MIT do projeto, desde que fique separado e identificado.

## Opções

| | A. Corrigir o C# | B. Só o serviço em Rust | C. Tudo em Rust |
|---|---|---|---|
| Escrita em disco | Resolve | Não muda, o histórico é do app | Resolve, se redesenhar |
| Memória | Melhora, a medir | Melhora mais | Melhora mais |
| Risco nas ventoinhas | Baixo | Alto | Alto |
| Interface atual | Mantida | Mantida | Refeita |
| Ensaios físicos | Curtos | Todos de novo | Todos de novo |

A opção B é viável porque app e serviço já conversam por JSON num pipe local. Dá para trocar o serviço sem mexer na interface.

## Plano

### Fase 1: corrigir em C# (recomendada)

1. **Histórico novo:** sensor como número, só mudanças, gravação em lotes de 30 a 60 s e conexão mantida aberta. O histórico atual é convertido ou descartado, à sua escolha. *Meta: menos de 1 GB/dia e banco abaixo de 50 MB.*
2. **Uma só leitura da placa-mãe por ciclo no serviço.** Precisa preservar a regra atual: reabrir os sensores nunca reabre os canais de escrita.
3. **Descrição dos sensores enviada só quando mudar.**
4. **Ajuste do coletor de lixo**, medindo antes e depois. *Meta: serviço abaixo de 40 MB.*
5. **Validação:** testes, 30 min lado a lado e o relatório de estabilidade de 24 h que o app já gera.

O item 1 só mexe no app e não toca nas ventoinhas; pode sair primeiro. Os itens 2 a 4 pedem reinstalar o serviço.

As metas são objetivos, não resultados medidos.

### Fase 2: decidir sobre o Rust com os números novos

O serviço em Rust só se justifica se pelo menos um destes for verdade:

- o serviço continuar acima de 40 MB e isso incomodar;
- o LHM virar um problema (instável, sem manutenção ou sem suporte à placa);
- você quiser o projeto em Rust pelo aprendizado ou para distribuir sem .NET. É um motivo legítimo, mas não é desempenho.

### Fase 3: se a decisão for Rust, por etapas

1. **Prova só de leitura:** programa pequeno em Rust que lê CPU, RPM e duty pelo PawnIO, comparado com o LHM por 24 h. *Se divergir, para aqui, sem nada perdido.*
2. **Regras portadas:** os mesmos cenários de teste, com resultados idênticos aos do C#.
3. **Serviço em modo sombra:** calcula tudo e não escreve; compara com o serviço em C#.
4. **Escrita, um canal por vez:** começa pela lateral, com você presente, e repete toda a qualificação.
5. **Troca:** o serviço em C# fica guardado para reverter com um comando.
6. **Interface:** só depois, e só se houver motivo próprio.

## Prazo

- **Fase 1:** menos de uma hora de trabalho meu no código, mais as 24 h do teste de estabilidade.
- **Fase 3:** quem dita o prazo são os ensaios. São pelo menos duas rodadas de 24 h (leitura e estabilidade), mais as sessões por canal com você presente. Não estimo o tempo de depuração do acesso aos chips antes da prova de leitura.

O Rust ainda não está instalado nesta máquina. O compilador C++ de que ele precisa já está.

## O que esta análise não cobre

- Nenhum protótipo em Rust foi feito, então não há número medido de memória para ele.
- O serviço instalado é o 1.4.0, não o 1.4.3. As medições do serviço são dessa versão, sem o controle da RAM.
- Não medi o consumo durante jogos nem com o painel aberto nos gráficos.

## Fontes

- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
- [Módulos do PawnIO](https://github.com/namazso/PawnIO.Modules) e [driver PawnIO](https://github.com/namazso/PawnIO)
- [chromatic-hardware](https://crates.io/crates/chromatic-hardware), [windows-service](https://crates.io/crates/windows-service), [nvml-wrapper](https://crates.io/crates/nvml-wrapper), [hidapi](https://crates.io/crates/hidapi), [rusqlite](https://crates.io/crates/rusqlite), [slint](https://crates.io/crates/slint)
