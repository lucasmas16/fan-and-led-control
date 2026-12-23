using FanLed.Lighting;

namespace FanLed.Engine.Tests;

public class FuryProtocolTests
{
    [Fact]
    public void Ddr5_addresses_stay_on_the_fury_range()
    {
        Assert.Equal(0x60, FuryProtocol.Address(0));
        Assert.Equal(0x63, FuryProtocol.Address(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => FuryProtocol.Address(4));
    }

    [Fact]
    public void Signature_is_the_four_ascii_bytes()
    {
        Assert.True(FuryProtocol.IsSignature("FURY"u8));
        Assert.False(FuryProtocol.IsSignature("FURX"u8));
        Assert.False(FuryProtocol.IsSignature([(byte)'F', (byte)'U']));
    }

    [Fact]
    public void Register_value_is_the_high_byte_of_the_smbus_word()
    {
        Assert.Equal((byte)'U', FuryProtocol.ValueFromWord(0x5500));
        Assert.Equal(0x10, FuryProtocol.ValueFromWord(0x10FF));
    }

    [Fact]
    public void Static_frame_sets_one_solid_color()
    {
        var frame = FuryProtocol.StaticFrame(10, 20, 30, slotCount: 2);
        Assert.Equal(FuryProtocol.RegMode, frame[0].Register);
        Assert.Contains((FuryProtocol.RegMode, FuryProtocol.ModeStatic), frame);
        Assert.DoesNotContain(frame, w => w.Register == FuryProtocol.RegIndex);
        Assert.Contains((FuryProtocol.RegNumSlots, (byte)2), frame);
        Assert.Contains((FuryProtocol.RegNumColors, (byte)1), frame);
        Assert.Contains((FuryProtocol.RegColorRed, (byte)10), frame);
        Assert.Contains((FuryProtocol.RegColorGreen, (byte)20), frame);
        Assert.Contains((FuryProtocol.RegColorBlue, (byte)30), frame);
        Assert.Contains((FuryProtocol.RegBrightness, FuryProtocol.BrightnessFull), frame);
        Assert.DoesNotContain(frame, w => w.Register == FuryProtocol.RegApply);
    }

    [Fact]
    public void Color_update_only_touches_the_three_channels()
    {
        Assert.Equal(
            [(FuryProtocol.RegColorRed, (byte)1), (FuryProtocol.RegColorGreen, (byte)2), (FuryProtocol.RegColorBlue, (byte)3)],
            FuryProtocol.ColorOnly(1, 2, 3));
    }

    [Fact]
    public void Fallback_returns_to_rainbow()
    {
        var frame = FuryProtocol.Rainbow(2);
        Assert.Contains((FuryProtocol.RegMode, FuryProtocol.ModeRainbow), frame);
        Assert.Contains((FuryProtocol.RegSpeed, (byte)25), frame);
        Assert.DoesNotContain(frame, w => w.Register == FuryProtocol.RegIndex);
    }
}
