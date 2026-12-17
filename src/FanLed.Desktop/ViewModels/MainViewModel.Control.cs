using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using FanLed.Control;
using FanLed.Desktop.Infrastructure;
using FanLed.Desktop.Services;
using FanLed.Engine;
using FanLed.Storage;

namespace FanLed.Desktop.ViewModels;

/// <summary>Grupo que o serviço pode controlar (só grupos com canais aprovados no ensaio supervisionado).</summary>
public sealed class ControlGroupToggle(MainViewModel owner, string id, string label, bool on) : ObservableObject
{
    private bool _on = on;
    public string Id { get; } = id;
    public string Label { get; } = label;
    public bool On { get => _on; set { if (Set(ref _on, value)) owner.OnControlGroupToggled(); } }
}

/// <summary>Configurações → Controle real (fase 3): estado do serviço, chave geral, grupos e devolução ao firmware.</summary>
public sealed partial class MainViewModel
{
    private ControlConfig _controlConfig = ControlClient.LoadConfig();
    private ControlServiceStatus? _controlStatus;
    private bool _controlPolling;
    private ICommand? _releaseAllCommand, _resetFaultsCommand, _soakReportCommand;

    public ObservableCollection<string> ControlChannelLines { get; } = [];

    public IReadOnlyList<ControlGroupToggle> ControlGroups => _controlGroups ??= BuildControlGroups();
    private List<ControlGroupToggle>? _controlGroups;

    private List<ControlGroupToggle> BuildControlGroups() =>
        QualificationPolicy.Channels.Where(c => c.Qualified).GroupBy(c => c.Group).Select(g =>
        {
            var headers = string.Join(", ", g.Select(c => ControlSupervisor.HeaderKey(c) + (c.ExternalOwner is null ? ""
                : _controlConfig.ReleasedByExternalOwner.Contains(ControlSupervisor.HeaderKey(c), StringComparer.OrdinalIgnoreCase) ? " (liberado)"
                : $" ({c.ExternalOwner} precisa ceder)")));
            return new ControlGroupToggle(this, g.Key, $"{char.ToUpper(g.Key[0])}{g.Key[1..]} — {headers}", _controlConfig.Groups.Contains(g.Key));
        }).ToList();

    public bool ControlEnabled
    {
        get => _controlConfig.Enabled;
        set
        {
            if (value == _controlConfig.Enabled) return;
            ReloadConfigFromDisk();
            if (value)
            {
                var groups = ControlGroups.Where(g => g.On).Select(g => g.Id).ToList();
                if (groups.Count == 0)
                {
                    MessageBox.Show(Owner!, "Marque ao menos um grupo antes de ligar o controle real.", "Controle real", MessageBoxButton.OK, MessageBoxImage.Information);
                    OnPropertyChanged();
                    return;
                }
                var ok = MessageBox.Show(Owner!,
                    $"O serviço vai aplicar as curvas do perfil ativo em: {string.Join(", ", groups)}.\n\n" +
                    "Só canais aprovados no ensaio são escritos; a bomba fica com a BIOS. Com CPU ≥ 90 °C os canais vão a 100 %. " +
                    "Ao parar o serviço, suspender o PC ou em falha, os canais voltam ao modo da BIOS.\n\n" +
                    "Se o serviço for morto ou o Windows travar, o chip pode manter o último duty até a BIOS reassumir.\n\nLigar o controle real?",
                    "Controle real", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (ok != MessageBoxResult.Yes) { OnPropertyChanged(); return; }
            }
            _controlConfig.Enabled = value;
            SaveControlConfig();
            // Desligar só as ventoinhas: o serviço relê o control.json e devolve os canais no ciclo seguinte (≤ 1 s).
            // "Devolver tudo ao firmware" (ReleaseAll) também desliga as luzes.
            if (!value) ControlClient.Send(ControlRequestKind.Reload);
            OnPropertyChanged();
        }
    }

    /// <summary>Fase 4: o serviço aplica a cor térmica do perfil nas luzes do gabinete (LampArray da placa).</summary>
    public bool LightingControlEnabled
    {
        get => _controlConfig.LightingEnabled;
        set
        {
            if (value == _controlConfig.LightingEnabled) return;
            ReloadConfigFromDisk();
            if (value)
            {
                var ok = MessageBox.Show(Owner!,
                    "O serviço vai aplicar a cor do perfil ativo (aba Iluminação) em todas as luzes ligadas à placa — placa, A15, " +
                    "radiador, lateral, base e traseira — como uma cor única. A RAM continua com o efeito dela.\n\n" +
                    "Arco-íris e respiração usam o efeito salvo na própria placa. Ao desligar esta opção, parar o serviço, " +
                    "suspender o PC ou em falha, as luzes voltam ao efeito da placa.\n\nLigar a cor térmica nas luzes?",
                    "Luzes", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (ok != MessageBoxResult.Yes) { OnPropertyChanged(); return; }
            }
            _controlConfig.LightingEnabled = value;
            SaveControlConfig();
            ControlClient.Send(ControlRequestKind.Reload);
            OnPropertyChanged();
        }
    }

    public string LightingServiceText => _controlStatus switch
    {
        null => "Serviço de controle não encontrado: as luzes ficam com o efeito da placa.",
        { LightingMessage: null } => "O serviço instalado não controla luzes (precisa da versão 1.3.0 ou mais nova).",
        { } s => (s.LightingEnabled ? "Luzes: " : "") + s.LightingMessage + (s.LightingColorHex is { } hex ? $" ({hex})" : ""),
    };

    public void OnControlGroupToggled()
    {
        ReloadConfigFromDisk();
        _controlConfig.Groups = ControlGroups.Where(g => g.On).Select(g => g.Id).ToList();
        SaveControlConfig();
    }

    /// <summary>Relê o control.json antes de cada mudança, para não gravar por cima de uma alteração feita fora do app.</summary>
    private void ReloadConfigFromDisk() => _controlConfig = ControlClient.LoadConfig();

    private static IReadOnlyList<string> ExternalHeaders =>
        QualificationPolicy.Channels.Where(c => c.Qualified && c.ExternalOwner is not null).Select(ControlSupervisor.HeaderKey).ToList();

    /// <summary>
    /// Headers do IT87952E (SYS_FAN4, SYS_FAN5): ensaio de 06/12/2026 mostrou que, com o GCC fechado, nenhum programa
    /// escreve neles (o duty que muda é a curva automática do chip). Liberar entrega esses headers ao serviço.
    /// </summary>
    public bool ExternalChannelsReleased
    {
        get => ExternalHeaders.All(h => _controlConfig.ReleasedByExternalOwner.Contains(h, StringComparer.OrdinalIgnoreCase));
        set
        {
            if (value == ExternalChannelsReleased) return;
            ReloadConfigFromDisk();
            if (value)
            {
                var ok = MessageBox.Show(Owner!,
                    $"O serviço passa a controlar também {string.Join(" e ", ExternalHeaders)} (segundo chip, IT87952E).\n\n" +
                    "Mantenha o Gigabyte Control Center (GCC) fechado: se ele abrir, também escreve nesses headers e os dois disputam " +
                    "o canal (o app avisa quando o GCC abre). Ao desmarcar, parar o serviço ou em falha, eles voltam à curva automática do chip.\n\n" +
                    "Liberar esses headers para o serviço?", "Controle real", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (ok != MessageBoxResult.Yes) { OnPropertyChanged(); return; }
                foreach (var h in ExternalHeaders)
                    if (!_controlConfig.ReleasedByExternalOwner.Contains(h, StringComparer.OrdinalIgnoreCase)) _controlConfig.ReleasedByExternalOwner.Add(h);
            }
            else _controlConfig.ReleasedByExternalOwner.RemoveAll(h => ExternalHeaders.Contains(h, StringComparer.OrdinalIgnoreCase));
            SaveControlConfig();
            ControlClient.Send(ControlRequestKind.Reload);
            _controlGroups = null;
            OnPropertyChanged(nameof(ControlGroups));
            OnPropertyChanged();
        }
    }

    private void SaveControlConfig()
    {
        try { ControlClient.SaveConfig(_controlConfig); }
        catch (Exception ex) { MessageBox.Show(Owner!, "Não foi possível gravar control.json: " + ex.Message, "Controle real"); }
        RefreshControlStatus();
    }

    public string ControlServiceText => _controlStatus is null
        ? "Serviço de controle não encontrado. Sem ele nada é escrito no hardware; instale com scripts\\servico.ps1 (administrador)."
        : $"Serviço {_controlStatus.ServiceVersion} ativo desde {_controlStatus.StartedAt:dd/MM HH:mm} · {_controlStatus.Message}" +
          (_controlStatus.ProfileName is null ? "" : $" · perfil {_controlStatus.ProfileName}") +
          (_controlStatus.LastCycleAt is DateTimeOffset t && DateTimeOffset.Now - t > TimeSpan.FromSeconds(5) ? " · ATENÇÃO: ciclo parado" : "") +
          (_controlStatus.OtherFanSoftware is { Count: > 0 } other
              ? $" · ATENÇÃO: {string.Join(", ", other)} aberto — pode reescrever as ventoinhas controladas" : "");

    public bool ControlServiceOnline => _controlStatus is not null;

    public ICommand ReleaseAllCommand => _releaseAllCommand ??= new RelayCommand(() =>
    {
        ReloadConfigFromDisk();
        _controlConfig.Enabled = false;
        _controlConfig.LightingEnabled = false;
        try { ControlClient.SaveConfig(_controlConfig); } catch { }
        _controlStatus = ControlClient.Send(ControlRequestKind.ReleaseAll) ?? _controlStatus;
        OnPropertyChanged(nameof(ControlEnabled));
        OnPropertyChanged(nameof(LightingControlEnabled));
        ApplyControlStatus();
    });

    public ICommand ResetFaultsCommand => _resetFaultsCommand ??= new RelayCommand(() =>
    {
        _controlStatus = ControlClient.Send(ControlRequestKind.ResetFaults) ?? _controlStatus;
        ApplyControlStatus();
    });

    /// <summary>
    /// Soak test (plano, §20): resume as últimas 24 h a partir dos arquivos por minuto e do log que o próprio serviço
    /// grava, salva em reports e abre no Bloco de Notas.
    /// </summary>
    public ICommand SoakReportCommand => _soakReportCommand ??= new RelayCommand(() =>
    {
        try
        {
            var to = DateTime.Now;
            var from = to.AddHours(-24);
            var csv = Enumerable.Range(0, 2).Select(d => SoakRecorder.FileFor(AppPaths.Logs, to.AddDays(-d)))
                .Where(File.Exists).Reverse().SelectMany(ReadShared);
            var log = Path.Combine(AppPaths.Logs, "servico.log");
            var text = SoakReport.Build(csv, File.Exists(log) ? ReadShared(log) : [], from, to);
            var dir = Path.Combine(AppPaths.Root, "reports");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"estabilidade-{to:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, text);
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(Owner!, "Não foi possível gerar o relatório: " + ex.Message, "Relatório de estabilidade"); }
    });

    /// <summary>Lê um arquivo que o serviço pode estar gravando ao mesmo tempo.</summary>
    private static List<string> ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    /// <summary>Consulta o serviço fora da thread da interface (chamado no ciclo lento de 2 s).</summary>
    public void RefreshControlStatus()
    {
        if (_controlPolling) return;
        _controlPolling = true;
        Task.Run(() => ControlClient.Send(ControlRequestKind.Status)).ContinueWith(t =>
        {
            _controlPolling = false;
            _controlStatus = t.Result;
            ApplyControlStatus();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ApplyControlStatus()
    {
        ControlChannelLines.Clear();
        if (_controlStatus is not null)
            foreach (var c in _controlStatus.Channels.OrderBy(c => c.Group))
            {
                var state = c.State switch
                {
                    ChannelState.Controlled => $"controlado a {c.Commanded:0} %",
                    ChannelState.Faulted => "DEVOLVIDO POR FALHA",
                    _ => "BIOS/firmware",
                };
                ControlChannelLines.Add($"{c.Header,-22} {c.Group,-9} {state,-22} {(c.Rpm is double r ? $"{r:0} RPM" : "— RPM"),-10} {c.Reason}");
            }
        OnPropertyChanged(nameof(ControlServiceText));
        OnPropertyChanged(nameof(ControlServiceOnline));
        OnPropertyChanged(nameof(LightingServiceText));
    }
}
