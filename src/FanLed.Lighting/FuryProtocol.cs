namespace FanLed.Lighting;

/// <summary>
/// Protocolo da Kingston Fury DDR5 no SMBus (neste PC: KF560C30). O endereço é 0x60 mais o índice do slot.
/// A leitura de registrador devolve o byte alto da palavra SMBus. Não passa pelo LampArray da placa.
/// </summary>
public static class FuryProtocol
{
    public const byte Ddr5Base = 0x60;
    public const int MaxSlots = 4;
    public const byte RegApply = 0x08;
    public const byte Begin = 0x53;
    public const byte End = 0x44;
    public const byte RegMode = 0x09;
    public const byte RegIndex = 0x0B;
    public const byte RegDirection = 0x0C;
    public const byte RegDelay = 0x0D;
    public const byte RegSpeed = 0x0E;
    public const byte RegBrightness = 0x20;
    public const byte RegNumSlots = 0x27;
    public const byte RegNumColors = 0x30;
    public const byte RegColorRed = 0x31;
    public const byte RegColorGreen = 0x32;
    public const byte RegColorBlue = 0x33;
    public const byte ModeStatic = 0x00;
    public const byte ModeRainbow = 0x01;
    public const byte DirectionBottomToTop = 0x01;
    public const byte BrightnessFull = 100;

    public static readonly byte[] SignatureRegisters = [0x01, 0x02, 0x03, 0x04];
    public const string Signature = "FURY";

    /// <summary>Registradores que a cor estática sobrescreve e que a devolução restaura.</summary>
    public static readonly byte[] StateRegisters =
    [
        RegMode, RegIndex, RegDirection, RegDelay, RegSpeed, RegBrightness, RegNumSlots,
        RegNumColors, RegColorRed, RegColorGreen, RegColorBlue,
    ];

    public static byte Address(int slot)
    {
        if (slot < 0 || slot >= MaxSlots) throw new ArgumentOutOfRangeException(nameof(slot));
        return (byte)(Ddr5Base + slot);
    }

    public static bool IsSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length == 4 && bytes[0] == (byte)'F' && bytes[1] == (byte)'U' && bytes[2] == (byte)'R' && bytes[3] == (byte)'Y';

    /// <summary>O valor útil vem no byte alto da palavra lida no barramento.</summary>
    public static byte ValueFromWord(int word) => (byte)((word >> 8) & 0xFF);

    /// <summary>
    /// Quadro do modo estático, na ordem em que o controlador espera.
    /// O índice de cada pente vai numa transação à parte, sempre 0: os dois acompanham o mesmo efeito.
    /// </summary>
    public static IReadOnlyList<(byte Register, byte Value)> StaticFrame(byte r, byte g, byte b, byte slotCount) =>
    [
        (RegMode, ModeStatic),
        (RegDirection, DirectionBottomToTop),
        (RegDelay, 0),
        (RegSpeed, 0),
        (RegNumColors, 1),
        (RegColorRed, r),
        (RegColorGreen, g),
        (RegColorBlue, b),
        (RegBrightness, BrightnessFull),
        (RegNumSlots, slotCount),
    ];

    public static IReadOnlyList<(byte Register, byte Value)> ColorOnly(byte r, byte g, byte b) =>
    [
        (RegColorRed, r),
        (RegColorGreen, g),
        (RegColorBlue, b),
    ];

    /// <summary>Devolve os módulos ao arco-íris. O índice vai na transação anterior, igual para os dois.</summary>
    public static IReadOnlyList<(byte Register, byte Value)> Rainbow(byte slotCount) =>
    [
        (RegMode, ModeRainbow),
        (RegDirection, DirectionBottomToTop),
        (RegDelay, 0),
        (RegSpeed, 25),
        (RegBrightness, 80),
        (RegNumSlots, slotCount),
    ];
}
