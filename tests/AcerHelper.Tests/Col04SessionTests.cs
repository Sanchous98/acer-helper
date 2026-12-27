using System.Collections.Concurrent;
using AcerHelper.Domain;
using AcerHelper.Infrastructure.Vendors.Acer;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Tests;

public class Col04SessionTests
{
    [Fact]
    public void ControllerSendsFourColoursTogetherAndRearmsOncePerChange()
    {
        using var sent = new BlockingCollection<(byte[][] Reports, byte? Level)>();
        using var rgb = new Col04Controller(() => 100,
            (_, reports, level) => sent.Add((reports, level)), true);
        var keys = rgb.Zones[0];
        AccentColor[] colors = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 255)];
        for (int i = 0; i < 4; i++) Assert.True(keys.ApplySubZone(i, 75, colors[i]));
        Assert.True(sent.TryTake(out var first, 2000));
        Assert.Equal((byte)75, first.Level);
        Assert.Equal(KeyboardBrightness(75).Concat(RememberStatic(colors)).ToArray(), first.Reports);
        Assert.True(keys.ApplySubZone(3, 75, colors[3]));
        Assert.True(sent.TryTake(out var repeated, 2000));
        Assert.Null(repeated.Level);
        Assert.Equal(first.Reports, repeated.Reports);
        Assert.True(keys.ApplyEffect(keys.Effects[3], 50, 9, 2, default));
        Assert.True(sent.TryTake(out var wave, 2000));
        Assert.Equal((byte)50, wave.Level);
        Assert.Equal(KeyboardBrightness(50).Concat(Animate(Animation.Wave, 9, Direction.Left, true)).ToArray(), wave.Reports);
        var bar = rgb.Zones[1];
        Assert.True(bar.Effects[1].HasColor);
        Assert.True(bar.ApplyEffect(bar.Effects[1], 25, 4, 1, colors[0]));
        Assert.True(sent.TryTake(out var breathing, 2000));
        Assert.Null(breathing.Level);
        Assert.Equal(Lightbar(BarMode.Breathing, colors[0], 25, 4, colors[1], 100, Direction.Left), breathing.Reports);
    }

    [Theory]
    [InlineData(0x13, false, "open,13,15,close")]
    [InlineData(0x14, false, "open,13,14,15,close")]
    [InlineData(0x15, true, "open,13,14,14,15,close")]
    [InlineData(0x70, true, "open,13,14,14,15,close")]
    public void LostReplyStillAttemptsCleanupAndUncertainExitBlocksFurtherWrites(
        int failure, bool faulted, string expected)
    {
        var session = new Col04Session();
        var calls = new List<string>();
        void Send() => session.Run(KeyboardPower(false), feature =>
        {
            calls.Add(feature[2] == 0 ? "open" : "close");
            if (feature[2] == 1 && failure == 0x70) throw new IOException();
        }, report =>
        {
            calls.Add(report[1].ToString("X2"));
            if (report[1] == failure) throw new IOException();
        }, _ => { });
        Assert.Throws<IOException>(Send);
        Assert.Equal(faulted, session.Faulted);
        if (faulted) Assert.Throws<IOException>(Send);
        Assert.Equal(expected, string.Join(",", calls));
    }

    private sealed class EchoStream(params byte[][] replies) : MemoryStream
    {
        private int _next;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var reply = replies[_next++];
            reply.CopyTo(buffer);
            return ValueTask.FromResult(reply.Length);
        }
    }

    [Fact]
    public void StaleSuccessIsDrainedWithoutResendingAndReadsAreBounded()
    {
        var request = KeyboardBrightness(25)[1];
        var stale = Enter();
        stale[1] = 0;
        stale[2] = 0x80;
        var echo = request.ToArray();
        echo[1] = 0;
        echo[2] = 0x80;
        using var ok = new EchoStream(stale, echo);
        Col04Session.Exchange(ok, request);
        Assert.Equal(request, ok.ToArray());
        using var missing = new EchoStream(stale, stale, stale, stale, echo);
        Assert.Throws<IOException>(() => Col04Session.Exchange(missing, request));
        Assert.Equal(request, missing.ToArray());
    }

    [Fact]
    public void ExistingModeIndicesMapToReceiverCommandsAndRememberBeforeApply()
    {
        byte[] commands = [0xC3, 0xC4, 0xC5, 0xD7, 0xC9, 0xD1, 0xD9];
        Assert.Equal(commands, RgbEffects.Keyboard.Where(e => e.IsEffect)
            .Select(e => (byte)Col04Controller.AnimationFor(e.ModeByte)).ToArray());
        foreach (var command in commands)
        {
            var reports = Animate((Animation)command, 5, Direction.Left, remember: true);
            Assert.Equal(RememberAnimation((Animation)command), reports[^4..]);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => Col04Controller.AnimationFor(0xCF));
        Assert.Null(AcerProfiles.KindForFlash(new(0, 0, 0)));
        foreach (var profile in AcerProfiles.All)
        {
            var traits = AcerProfiles.TraitsOf(profile);
            Assert.Equal(traits.Kind, AcerProfiles.KindForFlash(traits.FlashColor!.Value));
        }
    }

    [Fact]
    public void OptionsDecodeOnlyRecognisedTimeoutReplies()
    {
        Assert.Equal("0", AcerDevice.Duration(0x80000));
        Assert.Equal("10", AcerDevice.Duration(0x0A0000080000));
        Assert.Equal("20", AcerDevice.Duration(0x140000080000));
        Assert.Equal("30", AcerDevice.Duration(0x1E0000080000));
        Assert.Null(AcerDevice.Duration(ulong.MaxValue));
    }
}
