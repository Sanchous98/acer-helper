using System.Collections.Concurrent;
using System.Threading.Tasks.Sources;
using AcerHelper.Domain;
using AcerHelper.Infrastructure.Vendors.Acer;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Tests;

public class Col04SessionTests
{
    // Unlike MemoryStream, overlapped FileStream can return a pending
    // IValueTaskSource. It cannot be consumed until completion.
    private sealed class PendingStream(bool delayWrite) : MemoryStream, IValueTaskSource, IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _completion;
        public int Writes { get; private set; }
        public int Reads { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Writes++;
            return delayWrite ? new ValueTask(this, _completion.Version) : ValueTask.CompletedTask;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Reads++;
            var response = Enter();
            response[1] = 0;
            response[2] = 0x80;
            response.CopyTo(buffer);
            return delayWrite ? ValueTask.FromResult(response.Length) : new ValueTask<int>(this, _completion.Version);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _completion.GetStatus(token);
        void IValueTaskSource.GetResult(short token) => _completion.GetResult(token);
        public int GetResult(short token) => _completion.GetResult(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _completion.OnCompleted(continuation, state, token, flags);
            _completion.SetResult(ReportLength);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExchangeWaitsForPendingWindowsIo(bool delayWrite)
    {
        using var stream = new PendingStream(delayWrite);
        Col04Session.Exchange(stream, Enter());
        Assert.Equal(1, stream.Writes);
        Assert.Equal(1, stream.Reads);
    }

    [Fact]
    public void LinuxKeepsExplicitApplyWithoutBrightnessRefreshOrPalettePreparation()
    {
        using var sent = new BlockingCollection<byte[][]>();
        using var rgb = new Col04Controller(null, (_, frames, _) =>
        {
            sent.Add(frames);
            return null;
        }, true, new DirectCol04PaintStrategy());
        var green = new AccentColor(0, 255, 0);
        rgb.PrepareProfileColor(new(0, 220, 16));
        var keys = rgb.Zones[0];
        Assert.True(keys.ApplyEffect(keys.Effects[0], 75, 1, 1, green));
        Assert.True(sent.TryTake(out var first, 2000));
        Assert.Equal(StaticPaint(75, [green, green, green, green]), first);
        Assert.True(keys.ApplyEffect(keys.Effects[3], 50, 9, 2, default));
        Assert.True(sent.TryTake(out var wave, 2000));
        Assert.Equal(KeyboardBrightnessValue(50).Concat(Animate(Animation.Wave, 9, Direction.Left, true)).ToArray(), wave);
    }

    [Fact]
    public void ControllerSendsFourColoursTogetherAndRearmsOncePerChange()
    {
        using var sent = new BlockingCollection<(byte[][] Reports, byte? Level)>();
        using var rgb = new Col04Controller(() => 100,
            (_, reports, level) => { sent.Add((reports, level)); return null; }, true, new WindowsCol04PaintStrategy());
        var keys = rgb.Zones[0];
        AccentColor[] colors = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 255)];
        for (int i = 0; i < 4; i++) Assert.True(keys.ApplySubZone(i, 75, colors[i]));
        Assert.True(sent.TryTake(out var first, 2000));
        Assert.Equal((byte)75, first.Level);
        Assert.Equal(KeyboardBrightness(75).Concat(RememberStatic(colors)).ToArray(), first.Reports);
        Array.Reverse(colors);
        Assert.True(keys.ApplyColors(75, colors));
        Assert.True(sent.TryTake(out var complete, 2000));
        Assert.Equal(RememberStatic(colors), complete.Reports);
        Assert.True(keys.ApplySubZone(3, 75, colors[3]));
        Assert.False(sent.TryTake(out _, 100));
        Assert.True(keys.ApplyEffect(keys.Effects[3], 50, 9, 2, default));
        Assert.True(sent.TryTake(out var wave, 2000));
        Assert.Equal((byte)50, wave.Level);
        Assert.Equal(KeyboardBrightness(50).Concat(Animate(Animation.Wave, 9, Direction.Left, true)).ToArray(), wave.Reports);
        var bar = rgb.Zones[1];
        Assert.True(bar.Effects[1].HasColor);
        Assert.True(bar.ApplyEffect(bar.Effects[1], 25, 4, 1, colors[0]));
        Assert.True(sent.TryTake(out var breathing, 2000));
        Assert.Null(breathing.Level);
        Assert.Equal(Lightbar(BarMode.Breathing, colors[0], 25, 4, new(0, 255, 0), 100, Direction.Left), breathing.Reports);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    public void OnlyDarkKeysNeedWakeAndTheLastApplyRestoresTheSelectedMode(byte actual)
    {
        long now = 10000;
        using var sent = new BlockingCollection<(byte[][] Reports, byte? Level)>();
        using var rgb = new Col04Controller(() => 100, (_, frames, level) =>
        {
            sent.Add((frames, level));
            return actual;
        }, true, new WindowsCol04PaintStrategy(() => Interlocked.Read(ref now)));
        var keys = rgb.Zones[0];
        Assert.True(keys.ApplyEffect(keys.Effects[0], 100, 1, 1, default));
        Assert.True(sent.TryTake(out _, 2000));
        Assert.True(keys.ApplyEffect(keys.Effects[3], 100, 5, 1, default));
        Assert.True(sent.TryTake(out var wave, 2000));
        Assert.Null(wave.Level);
        Assert.Equal(Animate(Animation.Wave, 5, remember: true), wave.Reports);
        Interlocked.Add(ref now, 15000);
        Assert.True(keys.ApplyEffect(keys.Effects[1], 100, 3, 1, default));
        Assert.True(sent.TryTake(out var change, 2000));
        var effect = Animate(Animation.Breathing, 3, remember: true);
        Assert.Equal(effect.Concat(Read(Field.Brightness)).ToArray(), change.Reports);
        Assert.Null(change.Level);
        if (actual == 0)
        {
            Assert.True(sent.TryTake(out var wake, 2000));
            Assert.Equal((byte)100, wake.Level);
            Assert.Equal(KeyboardBrightness(100).Concat(effect).ToArray(), wake.Reports);
        }
        else Assert.False(sent.TryTake(out _, 100));
    }

    [Fact]
    public void PrepareQueuesJustTheDestinationIndex()
    {
        using var sent = new BlockingCollection<byte[][]>();
        using var rgb = new Col04Controller(() => 100, (_, frames, _) =>
        {
            sent.Add(frames);
            return null;
        }, true, new WindowsCol04PaintStrategy());
        var eco = new AccentColor(0, 220, 16);
        rgb.PrepareProfileColor(eco);
        Assert.True(sent.TryTake(out var index, 2000));
        var flash = ProfileFlash(AcerHelper.Infrastructure.Vendors.Generic.ProfileKind.Eco);
        Assert.Equal(flash[..2], index);
        Assert.True(rgb.SetProfileFlash(eco));
        Assert.True(sent.TryTake(out var actual, 2000));
        Assert.Equal(flash, actual);
    }

    [Fact]
    public void SwitchDropsOutgoingPaintAndDoesNotRestoreItsBrightnessAheadOfNewPalette()
    {
        using var sent = new BlockingCollection<byte[][]>();
        using var resume = new ManualResetEventSlim();
        using var rgb = new Col04Controller(() => 100, (_, frames, _) =>
        {
            sent.Add(frames);
            if (frames[^1][5] == 1) resume.Wait(2000);
            return 0;
        }, true, new WindowsCol04PaintStrategy());
        var keys = rgb.Zones[0];
        var green = new AccentColor(0, 255, 0);
        var red = new AccentColor(255, 0, 0);
        Assert.True(keys.ApplyEffect(keys.Effects[0], 100, 1, 1, green));
        Assert.True(sent.TryTake(out _, 2000));
        Assert.True(rgb.SetProfileFlash(new(0, 0xDC, 0x10)));
        Assert.True(sent.TryTake(out _, 2000));
        Assert.True(keys.ApplyEffect(keys.Effects[0], 100, 1, 1, green));
        Assert.True(sent.TryTake(out var old, 2000));
        Assert.Equal(1, old[^1][5]);
        Assert.True(keys.ApplyEffect(keys.Effects[0], 100, 1, 1, green));
        Assert.True(rgb.SetProfileFlash(new(0xC7, 9, 0x2E)));
        Assert.True(keys.ApplyEffect(keys.Effects[0], 100, 1, 1, red));
        resume.Set();
        Assert.True(sent.TryTake(out var flash, 2000));
        Assert.Equal(ProfileFlash(AcerHelper.Infrastructure.Vendors.Generic.ProfileKind.Performance), flash);
        Assert.True(sent.TryTake(out var target, 2000));
        Assert.Equal(RememberStatic([red, red, red, red]).Concat(Read(Field.Brightness)).ToArray(), target);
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
            Assert.Equal(RememberAnimation((Animation)command), reports[^6..]);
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
