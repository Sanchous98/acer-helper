using AcerHelper.Infrastructure.Vendors.Acer;

namespace AcerHelper.Tests;

public class KeyboardBrightnessFallbackTests
{
    [Theory]
    [InlineData(0x21, 0x02, 0, 0)]
    [InlineData(0x21, 0x07, 70, 70)]
    [InlineData(0x21, 0x06, 0, null)]
    [InlineData(0x65, 0x02, 100, null)]
    public void OnlyKeyboardPaintCarriesBrightness(byte target, byte mode, byte level, int? expected)
    {
        byte[] report = [0xA4, target, mode, level, 0, 1, 0, 0, 0, 1, 0];
        Assert.Equal<int?>(expected, EneHidController.KeyboardBrightness(report));
    }

    [Fact]
    public void PreservesFirmwareStateWhenChangingBrightness()
    {
        byte[] state = [0, 5, 100, 0, 1, 144, 50, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] expected = [0, 5, 70, 0, 1, 144, 50, 0, 0, 1, 0, 0, 0, 0, 0, 0];
        Assert.Equal(expected, AcerDevice.BrightnessCommand(state, 70));
        Assert.Null(AcerDevice.BrightnessCommand(state, 100));
    }

    [Fact]
    public void UnknownStateOrInvalidPercentageSkipsWrite()
    {
        Assert.Null(AcerDevice.BrightnessCommand(null, 70));
        Assert.Null(AcerDevice.BrightnessCommand(new byte[14], 70));
        Assert.Null(AcerDevice.BrightnessCommand(new byte[16], 70));
        Assert.Null(AcerDevice.BrightnessCommand(new byte[15], 101));
        Assert.Null(AcerDevice.BrightnessCommand(new byte[15] { 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, 70));
    }
}
