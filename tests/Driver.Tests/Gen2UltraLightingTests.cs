using Driver;
using Xunit;

public class Gen2UltraLightingTests
{
    private static byte[] Block()
    {
        var b = new byte[Gen2UltraSettings.BlockLength];
        b[0x04] = 0x01; b[0x06] = 0x01; b[0x07] = 0x04;           // settings bytes, must survive
        b[0x08] = 4; b[0x09] = 7; b[0x0A] = 2; b[0x0B] = 1;       // Breath, 7, speed 2, direction 1
        b[0x0C] = 0; b[0x0E] = 0x10; b[0x0F] = 0x20; b[0x10] = 0x30;
        return b;
    }

    [Fact]
    public void Decodes_lighting_bytes()
        => Assert.Equal(new Gen2UltraLighting.Values(4, 7, 2, true, 0x10, 0x20, 0x30), Gen2UltraLighting.Decode(Block()));

    [Fact]
    public void Patch_changes_only_lighting_bytes_and_keeps_direction()
    {
        var before = Block();
        var after = Gen2UltraLighting.Patch(before, new(7, 9, 0, true, 0xFF, 0x00, 0x80));
        Assert.Equal(new byte[] { 7, 9, 0, 1, 0, before[0x0D], 0xFF, 0x00, 0x80 }, after[0x08..0x11]);
        for (int i = 0; i < before.Length; i++)
            if (i < 0x08 || i > 0x10) Assert.Equal(before[i], after[i]);
    }

    [Fact]
    public void Single_colour_flag_is_inverted_and_keeps_existing_multi_value()
    {
        var b = Block(); b[0x0C] = 3;
        Assert.False(Gen2UltraLighting.Decode(b).SingleColor);
        Assert.Equal(3, Gen2UltraLighting.Patch(b, new(4, 7, 2, false, 0, 0, 0))[0x0C]);
        Assert.Equal(1, Gen2UltraLighting.Patch(Block(), new(4, 7, 2, false, 0, 0, 0))[0x0C]);
        Assert.Equal(0, Gen2UltraLighting.Patch(b, new(4, 7, 2, true, 0, 0, 0))[0x0C]);
    }

    [Theory]
    [InlineData(23, 5, 2)]  // unknown effect
    [InlineData(4, 10, 2)]  // brightness above 9
    [InlineData(4, 5, 5)]   // speed above 4
    public void Patch_rejects_out_of_range(int effect, int brightness, int speed)
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            Gen2UltraLighting.Patch(Block(), new((byte)effect, (byte)brightness, (byte)speed, true, 0, 0, 0)));
}
