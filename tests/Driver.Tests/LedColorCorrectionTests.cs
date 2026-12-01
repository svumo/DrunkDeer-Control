using Driver;
using Xunit;

namespace DrunkDeer.Tests;

public class LedColorCorrectionTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(255, 255)]
    [InlineData(128, 55)]
    [InlineData(1, 1)]
    public void ToLed_DecodesSrgb(byte input, byte expected) =>
        Assert.Equal(expected, LedColorCorrection.ToLed(input));

    [Fact]
    public void ToLed_IsMonotonic()
    {
        for (int i = 1; i < 256; i++)
            Assert.True(LedColorCorrection.ToLed((byte)i) >= LedColorCorrection.ToLed((byte)(i - 1)));
    }
}
