using System.Buffers.Binary;
using System.Text;
using FanLed.Lighting;
using Xunit;

namespace FanLed.Engine.Tests;

public class Fusion2ReportTests
{
    private static byte[] Info()
    {
        var b = new byte[64];
        b[0] = 0xCC; b[1] = 0x01; b[2] = 0x00; b[3] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), 0x0C080102); // 2.1.8.12 → id 0x0C, revisão 0x08
        b[8] = 0x10;   // canal 1: 32, canal 2: 64
        b[9] = 0x32;   // canal 3: 256, canal 4: 512
        b[10] = 0x74;  // canal 5: 1024, canal 6: código 7 → 1024
        b[11] = 0x03;
        Encoding.ASCII.GetBytes("IT5711-GIGABYTE V3.1.0.0").CopyTo(b, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(44), 0x00010002); // GRB
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(48), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(52), 0x00000102); // RGB
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(56), 0x00005711);
        return b;
    }

    [Fact]
    public void Decodes_info_report_fields_at_packed_offsets()
    {
        var i = Fusion2Report.DecodeInfo(Info());
        Assert.True(i.ReportIdOk);
        Assert.Equal("2.1.8.12", i.Firmware);
        Assert.Equal(0x0C, i.FirmwareId);
        Assert.Equal(0x08, i.FirmwareRevision);
        Assert.Equal([32, 64, 256, 512, 1024, 1024], i.ArgbMaxLeds);
        Assert.Equal("IT5711-GIGABYTE V3.1.0.0", i.ProductName);
        Assert.Equal("0x00005711", i.ChipId);
        Assert.Equal("RGB", i.RgbHeaderColorOrder);
        Assert.Equal("desligado", i.ColorOrders[1]);
        Assert.True(i.Gen2Capable);
    }

    [Fact]
    public void Calibration_report_fills_channels_three_to_six()
    {
        var c = new byte[64];
        c[0] = 0xCC;
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(4), 0x00010002);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(12), 0x01020001);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(16), 0x00000102);
        var i = Fusion2Report.WithCalibration(Fusion2Report.DecodeInfo(Info()), c);
        Assert.True(i.CalibrationReportIdOk);
        Assert.Equal(["GRB", "desligado", "GRB", "desligado", "inválido", "RGB"], i.ColorOrders.Select(o => o ?? "—").ToArray());
    }

    [Theory]
    // Tabela do OpenRGB em bytes, guardada como uint32 little-endian: RGB = {02,01,00,00}, BGR = {00,01,02,00}, GRB = {02,00,01,00}.
    [InlineData(0x00000102u, "RGB")]
    [InlineData(0x00020100u, "BGR")]
    [InlineData(0x00010002u, "GRB")]
    [InlineData(0u, "desligado")]
    [InlineData(0x00010101u, "inválido")]
    [InlineData(0x00030100u, "inválido")]
    public void Color_order_decoding(uint value, string expected) => Assert.Equal(expected, Fusion2Report.ColorOrder(value));

    [Fact]
    public void Short_or_misaligned_replies_are_flagged()
    {
        Assert.Throws<ArgumentException>(() => Fusion2Report.DecodeInfo(new byte[10]));
        var b = Info();
        b[0] = 0x00;
        Assert.False(Fusion2Report.DecodeInfo(b).ReportIdOk);
    }
}
