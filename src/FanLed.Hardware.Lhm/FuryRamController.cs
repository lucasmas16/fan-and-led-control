using FanLed.Lighting;
using LibreHardwareMonitor.Hardware;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.Windows.Driver;

namespace FanLed.Hardware.Lhm;

/// <summary>
/// LEDs da Kingston Fury DDR5 pelo SMBus da placa. Só fala com 0x60–0x63 e só num barramento que não seja de GPU.
/// Uma falha aqui não pode derrubar o LampArray: o chamador trata o erro.
/// </summary>
public sealed class FuryRamController
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(10);

    private SMBusInterface? _bus;
    private byte[] _addresses = [];
    private Dictionary<byte, Dictionary<byte, byte>>? _saved;
    private bool _static;
    private (byte R, byte G, byte B)? _last;

    public string BusName { get; private set; } = "";
    public IReadOnlyList<byte> Addresses => _addresses;
    public string Report { get; private set; } = "RAM ainda não procurada";
    public bool Found => _addresses.Length > 0;
    /// <summary>Há efeito original guardado que ainda não foi devolvido.</summary>
    public bool Holding => _saved is not null;

    /// <summary>Depois de uma falha: procura os pentes de novo no próximo uso, sem perder o efeito original guardado.</summary>
    public void Invalidate()
    {
        _addresses = [];
        _bus = null;
    }

    /// <summary>
    /// Abre o LibreHardwareMonitor só na memória. O pacote SMBus não traz driver próprio: quem abre o PawnIO
    /// é o LHM, o mesmo caminho que já lê a temperatura da RAM. Manter o retorno vivo até terminar o ensaio.
    /// Não liga CPU nem placa, para não disputar o Super I/O com o serviço.
    /// </summary>
    public static IDisposable OpenMemoryBus()
    {
        var computer = new Computer
        {
            IsCpuEnabled = false,
            IsGpuEnabled = false,
            IsMotherboardEnabled = false,
            IsControllerEnabled = false,
            IsStorageEnabled = false,
            IsNetworkEnabled = false,
            IsPsuEnabled = false,
            IsBatteryEnabled = false,
            IsPowerMonitorEnabled = false,
            IsMemoryEnabled = true,
        };
        computer.Open();
        return new MemoryBus(computer);
    }

    private sealed class MemoryBus(Computer computer) : IDisposable
    {
        public void Dispose()
        {
            try { computer.Close(); } catch { }
        }
    }

    /// <summary>Abre o PawnIO e varre os barramentos. Sem efeito se o driver não foi atribuído pelo LHM.</summary>
    public static void DetectBuses()
    {
        if (DriverManager.Driver is null || !DriverManager.Driver.IsOpen)
            throw new InvalidOperationException("driver PawnIO fechado; abra o barramento da memória antes");
        SMBusManager.DetectSMBuses();
    }

    public IReadOnlyList<string> ListBuses()
    {
        var lines = new List<string>();
        foreach (var bus in Buses())
            lines.Add($"{bus.GetType().Name} · {bus.DeviceName} · porta 0x{bus.PortID:X} · {bus.PCIVendor:X4}:{bus.PCIDevice:X4}" +
                      (IsDramBus(bus) ? "" : " · ignorado (não é o barramento da RAM)"));
        return lines;
    }

    /// <summary>Procura a assinatura FURY. Abre e fecha a transação do módulo; não muda modo nem cor.</summary>
    public bool Find()
    {
        _addresses = [];
        _bus = null;
        _static = false;
        _last = null;
        if (!Buses().Any())
        {
            try { DetectBuses(); }
            catch (Exception ex)
            {
                Report = "falha ao abrir o SMBus: " + ex.Message;
                return false;
            }
        }
        var notes = new List<string>();
        foreach (var bus in Buses().Where(IsDramBus))
        {
            var found = new List<byte>();
            for (int slot = 0; slot < FuryProtocol.MaxSlots; slot++)
            {
                byte addr = FuryProtocol.Address(slot);
                if (!Write(bus, addr, FuryProtocol.RegApply, FuryProtocol.Begin))
                {
                    notes.Add($"0x{addr:X2} sem resposta");
                    continue;
                }
                Thread.Sleep(Pause);
                try
                {
                    var sig = new byte[4];
                    bool ok = true;
                    for (int i = 0; i < FuryProtocol.SignatureRegisters.Length; i++)
                    {
                        if (Read(bus, addr, FuryProtocol.SignatureRegisters[i]) is not byte b) { ok = false; break; }
                        sig[i] = b;
                        Thread.Sleep(Pause);
                    }
                    if (ok && FuryProtocol.IsSignature(sig))
                    {
                        var model = Read(bus, addr, 0x06);
                        found.Add(addr);
                        notes.Add($"0x{addr:X2} FURY" + (model is byte m ? $" modelo 0x{m:X2}" : ""));
                    }
                    else notes.Add($"0x{addr:X2} respondeu sem assinatura");
                }
                finally
                {
                    Write(bus, addr, FuryProtocol.RegApply, FuryProtocol.End);
                    Thread.Sleep(Pause);
                }
            }
            if (found.Count > 0)
            {
                _bus = bus;
                _addresses = [.. found];
                BusName = bus.DeviceName;
                Report = $"{found.Count} módulo(s) em {bus.DeviceName}: " + string.Join(", ", notes);
                return true;
            }
        }
        Report = notes.Count == 0 ? "nenhum barramento SMBus da RAM" : string.Join("; ", notes);
        return false;
    }

    /// <summary>Guarda o efeito atual para a devolução. Não muda a cor.</summary>
    public void TakeControl()
    {
        if (!Found && !Find()) throw new InvalidOperationException("RAM Fury não encontrada: " + Report);
        _static = false;
        _last = null;
        // Cópia ainda não devolvida (a devolução falhou): continua valendo, para não guardar a nossa cor como original.
        if (_saved is not null) return;
        var saved = new Dictionary<byte, Dictionary<byte, byte>>();
        foreach (var addr in _addresses)
        {
            var regs = new Dictionary<byte, byte>();
            InTransaction(addr, () =>
            {
                foreach (var reg in FuryProtocol.StateRegisters)
                    if (Read(_bus!, addr, reg) is byte v) regs[reg] = v;
            });
            saved[addr] = regs;
        }
        _saved = saved;
    }

    /// <summary>Tira os pentes do estático e volta o arco-íris, os dois na mesma transação.</summary>
    public void ShowRainbow()
    {
        if (!Found) throw new InvalidOperationException("RAM Fury não encontrada: " + Report);
        var slots = SlotCount();
        ApplyShared(Enumerable.Repeat(FuryProtocol.Rainbow(slots), _addresses.Length).ToArray(), preamble: true);
        _static = false;
        _last = null;
        _saved = null;
    }

    public void SetColor(byte r, byte g, byte b, bool resend = false)
    {
        if (!Found) return;
        if (!resend && _static && _last == (r, g, b)) return;
        var slots = SlotCount();
        var entering = !_static;
        var frame = entering || resend
            ? FuryProtocol.StaticFrame(r, g, b, slots)
            : FuryProtocol.ColorOnly(r, g, b);
        ApplyShared(Enumerable.Repeat(frame, _addresses.Length).ToArray(), preamble: entering);
        _static = true;
        _last = (r, g, b);
    }

    /// <summary>Restaura os registradores guardados. Sem cópia, volta ao arco-íris.</summary>
    public void Release()
    {
        if (!Found && (!Holding || !Find())) return;
        try
        {
            var slots = SlotCount();
            var frames = _addresses.Select(addr =>
                _saved is not null && _saved.TryGetValue(addr, out var regs) && regs.Count > 0
                    ? regs.Select(p => (p.Key, p.Value)).ToArray()
                    : FuryProtocol.Rainbow(slots)).ToArray();
            ApplyShared(frames, preamble: true);
            _saved = null;
        }
        finally
        {
            _static = false;
            _last = null;
        }
    }

    /// <summary>Lê modo, índice e cor de cada pente. A transação só lê; serve para ver se a gravação ficou.</summary>
    public string ReadReport()
    {
        if (!Found || _bus is null) return "RAM ainda não procurada";
        var parts = new List<string>();
        foreach (var addr in _addresses)
        {
            if (!Write(_bus, addr, FuryProtocol.RegApply, FuryProtocol.Begin))
            {
                parts.Add($"0x{addr:X2} sem leitura");
                continue;
            }
            Thread.Sleep(Pause);
            try
            {
                string Byte(byte reg)
                {
                    Thread.Sleep(Pause);
                    return Read(_bus, addr, reg) is byte v ? v.ToString() : "?";
                }
                parts.Add(
                    $"0x{addr:X2} modo={Byte(FuryProtocol.RegMode)} índice={Byte(FuryProtocol.RegIndex)} " +
                    $"cor={Byte(FuryProtocol.RegColorRed)},{Byte(FuryProtocol.RegColorGreen)},{Byte(FuryProtocol.RegColorBlue)} " +
                    $"brilho={Byte(FuryProtocol.RegBrightness)} pentes={Byte(FuryProtocol.RegNumSlots)}");
            }
            finally
            {
                Write(_bus, addr, FuryProtocol.RegApply, FuryProtocol.End);
                Thread.Sleep(Pause);
            }
        }
        return string.Join(" | ", parts);
    }

    private byte SlotCount() => (byte)Math.Clamp(_addresses.Length, 1, FuryProtocol.MaxSlots);

    /// <summary>
    /// Abre a transação nos dois pentes, grava o mesmo registrador em todos e só então fecha.
    /// Fechar um pente antes do outro deixa o segundo no efeito anterior.
    /// O preâmbulo zera o índice dos dois para eles seguirem o mesmo efeito.
    /// </summary>
    private void ApplyShared(IReadOnlyList<(byte Register, byte Value)>[] frames, bool preamble)
    {
        if (frames.Length != _addresses.Length || frames.Length == 0)
            throw new InvalidOperationException("quadro da RAM incompleto");
        if (preamble)
        {
            InSharedTransaction(() =>
            {
                foreach (var addr in _addresses)
                    if (!Write(_bus!, addr, FuryProtocol.RegIndex, 0))
                        throw new IOException($"RAM 0x{addr:X2} não aceitou o índice");
                Thread.Sleep(Pause);
            });
        }

        InSharedTransaction(() =>
        {
            int count = frames.Max(f => f.Count);
            for (int step = 0; step < count; step++)
            {
                for (int i = 0; i < _addresses.Length; i++)
                {
                    if (step >= frames[i].Count) continue;
                    var (reg, val) = frames[i][step];
                    if (!Write(_bus!, _addresses[i], reg, val))
                        throw new IOException($"RAM 0x{_addresses[i]:X2} não aceitou o registrador 0x{reg:X2}");
                }
                Thread.Sleep(Pause);
            }
        });
    }

    /// <summary>Fecha a transação de todos os pentes mesmo quando um deles falha no meio.</summary>
    private void InSharedTransaction(Action body)
    {
        try { BeginAll(); body(); }
        finally { EndAll(); }
    }

    private void BeginAll()
    {
        foreach (var addr in _addresses)
        {
            if (!Write(_bus!, addr, FuryProtocol.RegApply, FuryProtocol.Begin))
                throw new IOException($"RAM 0x{addr:X2} não abriu transação");
        }
        Thread.Sleep(Pause);
    }

    private void EndAll()
    {
        foreach (var addr in _addresses)
            Write(_bus!, addr, FuryProtocol.RegApply, FuryProtocol.End);
        Thread.Sleep(Pause);
    }

    private void InTransaction(byte addr, Action body)
    {
        if (!Write(_bus!, addr, FuryProtocol.RegApply, FuryProtocol.Begin))
            throw new IOException($"RAM 0x{addr:X2} não abriu transação");
        Thread.Sleep(Pause);
        try { body(); }
        finally
        {
            Write(_bus!, addr, FuryProtocol.RegApply, FuryProtocol.End);
            Thread.Sleep(Pause);
        }
    }

    private static IEnumerable<SMBusInterface> Buses() => SMBusManager.RegisteredSMBuses ?? [];

    /// <summary>O barramento da GPU também aparece na detecção. Endereço 0x60 lá não é a RAM.</summary>
    private static bool IsDramBus(SMBusInterface bus)
    {
        var name = bus.GetType().Name;
        return !name.Contains("NVAPI", StringComparison.OrdinalIgnoreCase)
               && !name.Contains("Adl", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Write(SMBusInterface bus, byte addr, byte reg, byte val)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (bus.i2c_smbus_write_byte_data(addr, reg, val) >= 0) return true;
            Thread.Sleep(Pause * attempt);
        }
        return false;
    }

    private static byte? Read(SMBusInterface bus, byte addr, byte reg)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            int word = bus.i2c_smbus_read_word_data(addr, reg);
            if (word >= 0 && word != 0xFFFF) return FuryProtocol.ValueFromWord(word);
            Thread.Sleep(Pause * attempt);
        }
        return null;
    }
}
