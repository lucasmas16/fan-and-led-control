using FanLed.Control;
using FanLed.Engine;
using LibreHardwareMonitor.Hardware;

namespace FanLed.Service;

/// <summary>
/// Acesso de escrita aos canais qualificados via LHM 0.9.6 (Super I/O). Instância própria de Computer, só placa-mãe:
/// a telemetria continua no LhmSensorProvider somente leitura. Só aceita IDs da QualificationPolicy.
/// SetSoftware grava o duty (o LHM salva os registradores originais na primeira escrita);
/// SetDefault devolve o canal ao modo original (automático do chip ou dono externo).
/// </summary>
public sealed class LhmChannelIo : IDisposable
{
    private readonly Computer _computer;
    private readonly List<IHardware> _hardware;
    private readonly Dictionary<string, (ISensor Control, ISensor? Tach)> _channels = [];
    private readonly HashSet<string> _written = [];

    public LhmChannelIo()
    {
        _computer = new Computer { IsMotherboardEnabled = true };
        _computer.Open();
        _hardware = Flatten(_computer.Hardware).ToList();
        // Alguns sensores só aparecem depois de atualizações: tenta por alguns segundos.
        for (int i = 0; i < 5 && _channels.Count < QualificationPolicy.Channels.Count; i++)
        {
            Update();
            foreach (var c in QualificationPolicy.Channels)
            {
                if (_channels.ContainsKey(c.ControlId)) continue;
                var control = Find(c.ControlId);
                if (control?.Control is not null) _channels[c.ControlId] = (control, Find(c.TachId));
            }
            if (_channels.Count < QualificationPolicy.Channels.Count) Thread.Sleep(1000);
        }
    }

    public int ChannelCount => _channels.Count;
    public IEnumerable<string> Missing => QualificationPolicy.Channels.Select(c => c.ControlId).Where(id => !_channels.ContainsKey(id));

    public void Update()
    {
        foreach (var h in _hardware) { try { h.Update(); } catch { } }
    }

    public Dictionary<string, ChannelReading> Read()
    {
        var result = new Dictionary<string, ChannelReading>();
        foreach (var (id, (control, tach)) in _channels)
            result[id] = new ChannelReading(tach?.Value is float r && float.IsFinite(r) ? r : null,
                control.Value is float d && float.IsFinite(d) ? d : null);
        return result;
    }

    public void Apply(ChannelCommand command)
    {
        if (!_channels.TryGetValue(command.ControlId, out var ch))
            throw new InvalidOperationException($"{command.Header}: canal não encontrado no LHM.");
        if (command.Duty is double duty)
        {
            ch.Control.Control!.SetSoftware((float)Math.Clamp(duty, 0, 100));
            _written.Add(command.ControlId);
        }
        else
        {
            ch.Control.Control!.SetDefault();
            _written.Remove(command.ControlId);
        }
    }

    /// <summary>Devolve ao modo original todo canal escrito nesta sessão (encerramento, falha, suspensão).</summary>
    public void ReleaseWritten()
    {
        foreach (var id in _written.ToList())
        {
            try { _channels[id].Control.Control!.SetDefault(); } catch { }
            _written.Remove(id);
        }
    }

    public void Dispose()
    {
        ReleaseWritten();
        try { _computer.Close(); } catch { }
    }

    private ISensor? Find(string id) => _hardware.SelectMany(h => h.Sensors).FirstOrDefault(s => s.Identifier.ToString() == id);

    private static IEnumerable<IHardware> Flatten(IEnumerable<IHardware> hardware)
    {
        foreach (var hw in hardware)
        {
            yield return hw;
            foreach (var sub in Flatten(hw.SubHardware)) yield return sub;
        }
    }
}
