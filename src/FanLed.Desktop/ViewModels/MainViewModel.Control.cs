using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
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

/// <summary>Conector de ventoinha visto pelo serviço.</summary>
public sealed record ChannelRow(string Header, string Group, string State, Brush Brush, string Speed, string Rpm, string Reason);

/// <summary>Controle real: estado do serviço, chaves de ventoinhas e luzes, grupos e devolução à BIOS.</summary>
public sealed partial class MainViewModel
{
    private ControlConfig _controlConfig = ControlClient.LoadConfig();
    private ControlServiceStatus? _controlStatus => Live.Control;
    private ICommand? _releaseAllCommand, _resetFaultsCommand, _soakReportCommand;

    public ObservableCollection<ChannelRow> ControlChannels { get; } = [];

    public IReadOnlyList<ControlGroupToggle> ControlGroups => _controlGroups ??= BuildControlGroups();
    private List<ControlGroupToggle>? _controlGroups;

    private List<ControlGroupToggle> BuildControlGroups() =>
        QualificationPolicy.Channels.Where(c => c.Qualified).GroupBy(c => c.Group).Select(g =>
        {
            var headers = string.Join(", ", g.Select(c => ControlSupervisor.HeaderKey(c) + (c.ExternalOwner is null ? ""
                : _controlConfig.ReleasedByExternalOwner.Contains(ControlSupervisor.HeaderKey(c), StringComparer.OrdinalIgnoreCase) ? " (liberado)"
                : $" ({c.ExternalOwner} precisa ceder)")));
            return new ControlGroupToggle(this, g.Key, $"{_host.Profile.FindGroup(g.Key)?.Name ?? g.Key} · {headers}", _controlConfig.Groups.Contains(g.Key));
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
                    MessageBox.Show(Owner!, "Marque ao menos um grupo de ventoinhas em Configurações antes de ligar o controle.", "Controle das ventoinhas", MessageBoxButton.OK, MessageBoxImage.Information);
                    OnPropertyChanged();
                    return;
                }
                var ok = MessageBox.Show(Owner!,
                    $"O serviço vai aplicar as curvas do perfil em uso em: {string.Join(", ", groups)}.\n\n" +
                    "A bomba fica sempre com a BIOS. Com a CPU em 90 °C ou mais, as ventoinhas vão a 100%. " +
                    "Se o serviço parar, o PC for suspenso ou houver falha, elas voltam para a BIOS.\n\n" +
                    "Se o Windows travar, as ventoinhas podem ficar na última velocidade até o PC reiniciar.\n\nLigar o controle das ventoinhas?",
                    "Controle das ventoinhas", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (ok != MessageBoxResult.Yes) { OnPropertyChanged(); return; }
            }
            _controlConfig.Enabled = value;
            SaveControlConfig();
            // Desligar só as ventoinhas: o serviço relê o control.json e devolve os canais no ciclo seguinte (≤ 1 s).
            // "Devolver tudo ao firmware" (ReleaseAll) também desliga as luzes.
            if (!value) SendControl(ControlRequestKind.Reload);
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
                    "O serviço vai aplicar a cor do perfil em uso (página Iluminação) em todas as luzes ligadas à placa — placa, A15, " +
                    "radiador, lateral, base e traseira — e na memória RAM Kingston Fury, como uma cor única. " +
                    "Se a RAM não responder, ela continua no efeito dela.\n\n" +
                    "Arco-íris e respiração usam o efeito salvo na própria placa. Ao desligar esta opção, parar o serviço, " +
                    "suspender o PC ou em falha, as luzes voltam ao efeito da placa.\n\nLigar o controle das luzes?",
                    "Luzes", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (ok != MessageBoxResult.Yes) { OnPropertyChanged(); return; }
            }
            _controlConfig.LightingEnabled = value;
            SaveControlConfig();
            SendControl(ControlRequestKind.Reload);
            OnPropertyChanged();
        }
    }

    /// <summary>O teclado Logitech acompanha a cor do gabinete (quem escreve é o serviço).</summary>
    public bool KeyboardSyncEnabled
    {
        get => _controlConfig.KeyboardEnabled;
        set
        {
            if (value == _controlConfig.KeyboardEnabled) return;
            ReloadConfigFromDisk();
            _controlConfig.KeyboardEnabled = value;
            SaveControlConfig();
            SendControl(ControlRequestKind.Reload);
            OnPropertyChanged();
            OnPropertyChanged(nameof(KeyboardText));
        }
    }

    public IReadOnlyList<Option<double>> KeyboardBrightnessOptions { get; } =
        [new(1, "100%"), new(0.75, "75%"), new(0.5, "50%"), new(0.25, "25%")];
    public double KeyboardBrightness
    {
        get => _controlConfig.KeyboardBrightness;
        set
        {
            if (value == _controlConfig.KeyboardBrightness) return;
            ReloadConfigFromDisk();
            _controlConfig.KeyboardBrightness = value;
            SaveControlConfig();
            SendControl(ControlRequestKind.Reload);
            OnPropertyChanged();
        }
    }

    public string KeyboardText => _controlStatus switch
    {
        null => "Sem resposta do serviço",
        { KeyboardMessage: null } => "O serviço instalado ainda não controla o teclado (precisa da versão 1.7.0 ou mais nova).",
        _ when !KeyboardSyncEnabled => "Teclado com o efeito do G HUB",
        { LightingEnabled: false } => "Ligue \"Controlar as luzes\" na Visão geral para o teclado acompanhar.",
        { } s => "Teclado " + s.KeyboardMessage,
    };

    public string LightingServiceText => _controlStatus switch
    {
        null => "Serviço de controle não encontrado: as luzes ficam com o efeito da placa.",
        { LightingMessage: null } => "O serviço instalado não controla luzes (precisa da versão 1.3.0 ou mais nova).",
        { } s => s.LightingMessage + (s.LightingColorHex is { } hex ? $" ({hex})" : ""),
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
                    "Mantenha o Gigabyte Control Center (GCC) fechado: se ele abrir, também mexe nesses conectores e os dois disputam " +
                    "o controle (o app avisa quando o GCC abre). Ao desmarcar, parar o serviço ou em falha, eles voltam à curva automática do chip.\n\n" +
                    "Liberar esses conectores para o serviço?", "Controle das ventoinhas", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (ok != MessageBoxResult.Yes) { OnPropertyChanged(); return; }
                foreach (var h in ExternalHeaders)
                    if (!_controlConfig.ReleasedByExternalOwner.Contains(h, StringComparer.OrdinalIgnoreCase)) _controlConfig.ReleasedByExternalOwner.Add(h);
            }
            else _controlConfig.ReleasedByExternalOwner.RemoveAll(h => ExternalHeaders.Contains(h, StringComparer.OrdinalIgnoreCase));
            SaveControlConfig();
            SendControl(ControlRequestKind.Reload);
            _controlGroups = null;
            OnPropertyChanged(nameof(ControlGroups));
            OnPropertyChanged();
        }
    }

    private void SaveControlConfig()
    {
        try { ControlClient.SaveConfig(_controlConfig); }
        catch (Exception ex) { MessageBox.Show(Owner!, "Não foi possível gravar control.json: " + ex.Message, "Controle das ventoinhas"); }
    }

    public string ControlServiceText => Live.WaitingService ? Live.ControlDetail : _controlStatus is null
        ? "O serviço de controle não respondeu. Sem ele, a BIOS cuida das ventoinhas e das luzes. Para instalar: scripts\\servico.ps1, como administrador."
        : $"Serviço {_controlStatus.ServiceVersion} ativo desde {_controlStatus.StartedAt:dd/MM HH:mm} · {_controlStatus.Message}" +
          (_controlStatus.ProfileName is null ? "" : $" · perfil {_controlStatus.ProfileName}") +
          (_controlStatus.LastCycleAt is DateTimeOffset t && DateTimeOffset.Now - t > TimeSpan.FromSeconds(5) ? " · ATENÇÃO: ciclo parado" : "") +
          (_controlStatus.OtherFanSoftware is { Count: > 0 } other
              ? $" · ATENÇÃO: {string.Join(", ", other)} está aberto e pode disputar as ventoinhas" : "");

    public bool ControlServiceOnline => _controlStatus is not null;

    public ICommand ReleaseAllCommand => _releaseAllCommand ??= new RelayCommand(() =>
    {
        ReloadConfigFromDisk();
        _controlConfig.Enabled = false;
        _controlConfig.LightingEnabled = false;
        try { ControlClient.SaveConfig(_controlConfig); } catch { }
        SendControl(ControlRequestKind.ReleaseAll);
        OnPropertyChanged(nameof(ControlEnabled));
        OnPropertyChanged(nameof(LightingControlEnabled));
    });

    public ICommand ResetFaultsCommand => _resetFaultsCommand ??= new RelayCommand(() =>
        SendControl(ControlRequestKind.ResetFaults));

    /// <summary>
    /// Teste de estabilidade: resume as últimas 24 h a partir dos arquivos por minuto e do log que o próprio serviço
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

    /// <summary>Envia um pedido ao serviço fora da thread da interface e mostra a resposta quando chegar.</summary>
    private async void SendControl(ControlRequestKind kind)
    {
        if (await Task.Run(() => ControlClient.Send(kind)) is not { } status) return;
        Live.SetControl(status);
        ApplyControlStatus();
    }

    private void ApplyControlStatus()
    {
        var rows = (_controlStatus?.Channels ?? []).OrderBy(c => c.Group).Select(c =>
        {
            var (state, brush) = c.State switch
            {
                ChannelState.Controlled => ("Controlado", Palette.Ok),
                ChannelState.Faulted => ("Falha · com a BIOS", Palette.Bad),
                _ => ("Com a BIOS", Palette.Stale),
            };
            return new ChannelRow(c.Header, _host.Profile.FindGroup(c.Group)?.Name ?? c.Group, state, brush,
                c.State == ChannelState.Controlled ? $"{c.Commanded:0}%" : "—", c.Rpm is double r ? $"{r:N0} RPM" : "—", c.Reason);
        }).ToList();
        if (rows.Count != ControlChannels.Count) { ControlChannels.Clear(); foreach (var r in rows) ControlChannels.Add(r); }
        else for (int i = 0; i < rows.Count; i++) if (ControlChannels[i] != rows[i]) ControlChannels[i] = rows[i];
        OnPropertyChanged(nameof(ControlServiceText));
        OnPropertyChanged(nameof(ControlServiceOnline));
        OnPropertyChanged(nameof(LightingServiceText));
        OnPropertyChanged(nameof(KeyboardText));
        OnPropertyChanged(nameof(HardwareColorBrush));
        OnPropertyChanged(nameof(HardwareColorText));
    }

    /// <summary>Cor que o serviço está aplicando agora nas luzes do gabinete.</summary>
    public Brush HardwareColorBrush => _controlStatus is { LightingEnabled: true, LightingColorHex: { } hex } ? Palette.FromHex(hex) : Palette.Stale;
    public string HardwareColorText => _controlStatus switch
    {
        null => "Sem resposta do serviço",
        { LightingEnabled: false } => "Controle das luzes desligado",
        { LightingColorHex: { } hex } => $"No gabinete agora: {hex}",
        _ => "No gabinete: efeito da placa",
    };
}
