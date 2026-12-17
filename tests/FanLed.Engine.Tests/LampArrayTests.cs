using System.Buffers.Binary;
using FanLed.Lighting;
using Xunit;

namespace FanLed.Engine.Tests;

public class LampArrayTests
{
    private static LampInfo L(uint id, uint x, uint y, uint purposes = 0x02) => new(id, x, y, 0, purposes, 4000, 255, 255, 255, 1, true, 0);

    [Fact]
    public void Parses_hidp_value_caps_layout()
    {
        var b = new byte[HidValueCap.Size];
        BinaryPrimitives.WriteUInt16LittleEndian(b, 0x59);
        b[2] = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), 0x22);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), 0x59);
        b[12] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(18), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20), 1);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(44), 1_000_000);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(56), 0x23);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(58), 0x25);

        var c = HidValueCap.Parse(b);
        Assert.Equal((byte)3, c.ReportId);
        Assert.Equal((ushort)0x22, c.LinkUsage);
        Assert.Equal((ushort)2, c.LinkCollection);
        Assert.Equal(1_000_000, c.LogicalMax);
        Assert.True(c.Covers(LampUsage.PositionY));
        Assert.False(c.Covers(LampUsage.LampPurposes));
    }

    [Fact]
    public void Runs_split_on_purpose_change_and_position_jump()
    {
        var lamps = new List<LampInfo>();
        for (uint i = 0; i < 4; i++) lamps.Add(L(i, 10_000 + i * 5_000, 20_000));          // fita A, passo 5 mm
        for (uint i = 4; i < 7; i++) lamps.Add(L(i, 200_000 + (i - 4) * 5_000, 20_000));  // fita B, começa 170 mm depois
        lamps.Add(L(7, 215_000, 20_000, purposes: 0x04));                                   // logotipo

        var runs = LampLayout.Runs(lamps);
        Assert.Equal(3, runs.Count);
        Assert.Equal((0u, 3u), (runs[0].FirstId, runs[0].LastId));
        Assert.Equal(3, runs[1].Count);
        Assert.Equal(200_000u, runs[1].MinX);
        Assert.Equal(0x04u, runs[2].Purposes);
    }

    [Theory]
    [InlineData(0x02u, "destaque")]
    [InlineData(0x14u, "marca+iluminação")]
    [InlineData(0u, "nenhum")]
    public void Purpose_names(uint p, string expected) => Assert.Equal(expected, LampUsage.Purposes(p));

    [Fact]
    public void Kind_names() => Assert.Equal("gabinete", LampUsage.Kind(7));
}
