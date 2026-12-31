using AcerHelper.Domain;
using AcerHelper.Infrastructure.Vendors.Acer;
using AcerHelper.Infrastructure.Vendors.Generic;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Tests;

// Pure vectors from the AN18-61 investigation. The tests never open a HID handle.
public class AcerCol04LightingTests
{
    private static readonly AccentColor Red = new(255, 0, 0);
    private static readonly AccentColor Green = new(0, 255, 0);
    private static readonly AccentColor Blue = new(0, 0, 255);
    private static readonly AccentColor White = new(255, 255, 255);

    private static byte[] Report(string hex) => Convert.FromHexString(hex.PadRight(84, '0'));

    private static void CheckFrames(byte[][] frames, params string[] inner)
    {
        Assert.Equal(inner.Length, frames.Length);
        for (int i = 0; i < inner.Length; i++)
            Assert.Equal(Report($"0B1400CE{inner[i].Length / 2:X2}00{inner[i]}"), frames[i]);
    }

    [Fact]
    public void FeatureAndChannelBoundariesAreDifferentReports()
    {
        Assert.Equal(Convert.FromHexString("0B7041"), Signature.ToArray());
        Assert.Equal(Convert.FromHexString("0B7000"), OpenFeature());
        Assert.Equal(Report("0B1300CE"), Enter());
        Assert.Equal(Report("0B1500CE"), Leave());
        Assert.Equal(Convert.FromHexString("0B7001"), CloseFeature());
    }

    [Fact]
    public void ZonesAreLeftToRightRgbWithDistinctApplyOperations()
    {
        CheckFrames(Keyboard([Red, Green, Blue, White]),
            "0080F2", "030CFF000000FF000000FFFFFFFF", "0080E0", "01DA");
        CheckFrames(Keyboard([Blue, Blue, Blue, Blue], applyWithC2: true),
            "0080F2", "030C0000FF0000FF0000FF0000FF", "0080E0", "01C2");
        Assert.Throws<ArgumentException>(() => Keyboard([Red]));
        Assert.Throws<ArgumentException>(() => Keyboard([Red, Green, Blue, White, Red]));
    }

    [Fact]
    public void StaticPaintSavesStaticBeforeTheBrightnessApply()
    {
        CheckFrames(StaticPaint(100, [Green, Green, Green, Green]),
            "008490", "01DA",
            "0080FE", "0164",
            "0080F2", "030C00FF0000FF0000FF0000FF00", "0080E0", "01DA", "00850B", "0101");
        Assert.Throws<ArgumentOutOfRangeException>(() => StaticPaint(101, [Green, Green, Green, Green]));
        Assert.Throws<ArgumentOutOfRangeException>(() => KeyboardBrightnessValue(101));
    }

    [Fact]
    public void IdleResumeModeIsSeparateFromTheImmediateCommand()
    {
        Assert.Equal(Report("0B1400CE0300008490"), Read(Field.SavedMode)[0]);
        Assert.Equal(Report("0B1400CE03000080E1"), Read(Field.ActiveMode)[0]);
        CheckFrames(RememberAnimation(Animation.Wave), "008490", "01C5", "0080E0", "01C5", "00850B", "0101");
        CheckFrames(RememberStatic([Green, Green, Green, Green]),
            "008490", "01DA", "0080F2", "030C00FF0000FF0000FF0000FF00", "0080E0", "01DA", "00850B", "0101");
        Assert.Throws<ArgumentOutOfRangeException>(() => RememberAnimation((Animation)0xCF));
    }

    [Fact]
    public void KeyboardLevelAndPower()
    {
        CheckFrames(KeyboardBrightness(0), "0080FE", "0100", "0080E0", "01C2");
        CheckFrames(KeyboardBrightness(25), "0080FE", "0119", "0080E0", "01C2");
        CheckFrames(KeyboardBrightness(100), "0080FE", "0164", "0080E0", "01C2");
        CheckFrames(KeyboardPower(false), "0080E0", "01C0");
        CheckFrames(KeyboardPower(true), "0080E0", "01C1");
        Assert.Throws<ArgumentOutOfRangeException>(() => KeyboardBrightness(101));
    }

    [Theory]
    [InlineData(nameof(Animation.Breathing), "01C3")]
    [InlineData(nameof(Animation.Neon), "01C4")]
    [InlineData(nameof(Animation.Wave), "01C5")]
    [InlineData(nameof(Animation.Shifting), "01D7")]
    [InlineData(nameof(Animation.Zoom), "01C9")]
    [InlineData(nameof(Animation.Meteor), "01D1")]
    [InlineData(nameof(Animation.Twinkling), "01D9")]
    public void KeyboardModesUpdateBothSpeedFields(string animation, string command)
    {
        CheckFrames(Animate(Enum.Parse<Animation>(animation), 9, Direction.Left),
            "00848E", "0109", "0081FE", "0109", "0081FD", "0102", "0080E0", command);
        CheckFrames(Animate(Enum.Parse<Animation>(animation), 5, Direction.Left, remember: true),
            "00848E", "0105", "0081FE", "0105", "0081FD", "0102", "008514", "0102",
            "008490", command, "0080E0", command, "00850B", "0101");
    }

    [Fact]
    public void LightbarPreservesSecondaryTripleAndUsesFirstLevel()
    {
        CheckFrames(Lightbar(BarMode.Static, Red, 25, 5, Green, 100),
            "0081F2", "030DFF000000FF0019640000000105", "0080E0", "01A0");
        CheckFrames(Lightbar(BarMode.Breathing, Red, 100, 1, Green, 100),
            "00848E", "0101", "0081F2", "030DFF000000FF0064640000000101", "0080E0", "01A1");
        CheckFrames(Lightbar(BarMode.Neon, Red, 100, 9, Green, 100),
            "00848E", "0109", "0081F2", "030DFF000000FF0064640000000109", "0080E0", "01A2");
    }

    [Theory]
    [InlineData(ProfileKind.Eco, "0101")]
    [InlineData(ProfileKind.Quiet, "0102")]
    [InlineData(ProfileKind.Balanced, "0103")]
    [InlineData(ProfileKind.Performance, "0104")]
    [InlineData(ProfileKind.Turbo, "0105")]
    public void FlashUsesPaletteIndexInsteadOfTheFcField(ProfileKind profile, string index)
        => CheckFrames(ProfileFlash(profile), "0080E6", index, "0080E0", "01CD");

    [Fact]
    public void RestrictCommandsToKnownFieldsAndModes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ProfileFlash(ProfileKind.Other));
        Assert.Throws<ArgumentOutOfRangeException>(() => Read((Field)0xFFFF));
        Assert.Throws<ArgumentOutOfRangeException>(() => Animate((Animation)0xCF, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Animate(Animation.Wave, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Animate(Animation.Wave, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => Animate(Animation.Wave, 5, (Direction)3));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lightbar((BarMode)0xB0, Red, 50, 1, Blue, 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lightbar(BarMode.Static, Red, 101, 1, Blue, 50));
    }

    [Fact]
    public void RequireTheExpectedEchoAndSeparateLateRepliesFromRejection()
    {
        var request = KeyboardBrightness(25)[1];
        var ok = Report("0B0080CE02000119");
        Assert.Equal(Reply.Accepted, Classify(request, ok));
        Assert.Equal(Reply.Unrelated, Classify(request, Report("0B0080CE0000")));
        Assert.Equal(Reply.Unrelated, Classify(request, Report("0B0080CE02000164")));
        Assert.Equal(Reply.Unrelated, Classify(Leave(), ok));
        Assert.Equal(Reply.Rejected, Classify(request, Report("0B005ACE02000119")));
        Assert.Equal(Reply.Invalid, Classify(request, ok[..^1]));
        Assert.Equal(Reply.Invalid, Classify(request, Report("0B0080CC02000119")));
        Assert.Equal(Reply.Invalid, Classify(request, Report("0B0000CE02000119")));
        Assert.Equal(Reply.Invalid, Classify(Report("0B1400CEFF00"), ok));
    }

    [Fact]
    public void ReadReturnsValueInPlaceOfTheReadOpcode()
    {
        var frames = Read(Field.SavedSpeed);
        Assert.Equal(Report("0B1400CE030000848E"), frames[0]);
        Assert.Equal(Report("0B1400CE010181"), frames[1]);
        Assert.Equal(Reply.Accepted, Classify(frames[1], Report("0B0080CE010109")));
        Assert.Equal(Reply.Unrelated, Classify(frames[1], Report("0B0080CE010081")));
    }

    [Fact]
    public void TimerUsesASeparateFeatureAndReplaysTheStoredLevel()
    {
        static byte[] Frame(string hex) => Convert.FromHexString(hex.PadRight(130, '0'));
        Assert.Equal(Frame("A000A00A000202"), AcerEcLightingTimer.Query());
        var reply = Frame("A000E00A000002000064001E00FFFFFFFF");
        Assert.Equal(Frame("A000A00A000102010064001E00"), AcerEcLightingTimer.Reapply(reply));
        reply[7] = 1;
        reply[9] = 25;
        Assert.Equal(Frame("A000A00A000102010019001E00"), AcerEcLightingTimer.Reapply(reply));
    }

    [Fact]
    public void ChangingTimeoutPreservesBrightnessAndRearmingKeepsTheNewDuration()
    {
        var reply = Convert.FromHexString("A000E00A000002010064001E00".PadRight(130, 'F'));
        foreach (byte seconds in new byte[] { 10, 20, 30 })
        {
            var frame = AcerEcLightingTimer.WithTimeout(reply, seconds);
            Assert.Equal(Convert.FromHexString($"A000A00A00010201006400{seconds:X2}00".PadRight(130, '0')), frame);
            reply[11] = seconds;
            Assert.Equal(frame, AcerEcLightingTimer.Reapply(reply));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => AcerEcLightingTimer.WithTimeout(reply, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AcerEcLightingTimer.WithTimeout(reply, 255));
        reply[11] = 0;
        Assert.Null(AcerEcLightingTimer.WithTimeout(reply, 10));
        reply[11] = 45;
        Assert.Null(AcerEcLightingTimer.Reapply(reply));
    }

    [Fact]
    public void TimerRefusesToWakeAnExplicitlyDarkOrUnknownConfiguration()
    {
        var reply = Convert.FromHexString("A000E00A000002010064001E00".PadRight(130, 'F'));
        Assert.Null(AcerEcLightingTimer.Reapply(reply[..^1]));
        foreach (int i in new[] { 0, 2, 3, 6, 9, 11 })
        {
            var bad = reply.ToArray();
            bad[i] = 0;
            Assert.Null(AcerEcLightingTimer.Reapply(bad));
        }
        Assert.Null(AcerEcLightingTimer.Reapply(Convert.FromHexString("A000E00A00".PadRight(130, 'F'))));
    }

    [Fact]
    public void LinuxDescriptorMatchesTheCol04CollectionOnTheReferenceMachine()
    {
        // The actual 612-byte report descriptor of the AN18-61's Acer 1025:174B HID device, read from
        // /sys/class/hidraw/hidraw4/device/report_descriptor on Bazzite. One Linux hidraw node carries every
        // collection of the device, so the Linux transport has to find COL04 inside this descriptor.
        var real = Convert.FromHexString(
            "0605ff0901a10185a00901150025ff7508954081000902150025ff75089540b100c00620ff0923a101850c" +
            "0620ff0a09031500250575089501b1010a0e03150026ffff751095016601105500b1020a0f03150026ffff" +
            "751095016621d1550eb1020620ff0a01021500250675089501a1020a00080a01080a02080a03080a0408" +
            "0a05080a06088101c00a02021500251075089501a1020a10080a11080a12080a13080a14080a15080a16" +
            "080a17080a18080a19080a1a080a1b080a1c080a1d080a1e080a1f080a20088101c00a0305150026ffff" +
            "751095016621d1550e8103c00685ff0902a101850d0a0903150025ff75089501b1010a0e03150026ffff" +
            "751095016601105500b10209d0150025ff750895018102096515002564750895018102096716000026ff" +
            "ff751095018102096616000026ffff751095018102096216000026ffff751095018102096b16000026ff" +
            "ff751095018102093416000026ffff75109501550d8102093016000026ffff75109501550d8102093615" +
            "0025ff750895018102c00600ff0902a101850b0a00031500250875089501b1020a000315002508750895" +
            "01b1020902150026ff007508952981020903150026ff00750895299102c005010906a1018532050719e0" +
            "29e715002501750195088102950175088103950575010508190129059102950175039103950675081500" +
            "25650507190029dd8100c005880901a1018504090195027508150026ff008100c006acff0901a1018505" +
            "090195027508150026ff008100c0050c0901a101853319002a3c021500263c02751095018100c0050109" +
            "0ca10185341500250109c695017501810675078103c0");
        Assert.Equal(612, real.Length);
        Assert.True(MatchesDescriptor(real));

        var needle = Convert.FromHexString("0600FF0902A101850B");
        var at = real.AsSpan().IndexOf(needle);
        Assert.True(at >= 0);
        var wrongId = real.ToArray();
        wrongId[at + needle.Length - 1] = 0x0C;
        Assert.False(MatchesDescriptor(wrongId));

        Assert.False(MatchesDescriptor(real[..^1]));
        Assert.False(MatchesDescriptor([]));
    }

    [Fact]
    public void DescriptorValidationRequiresTheExactFeatureInputAndOutputLengths()
    {
        var descriptor = Convert.FromHexString(
            "0600FF0902A101850B" +
            "0A00031500250875089501B102" +
            "0A00031500250875089501B102" +
            "0902150026FF00750895298102" +
            "0903150026FF00750895299102C0");
        Assert.True(MatchesDescriptor(descriptor));

        // Input 40 bytes instead of 41.
        var shortInput = descriptor.ToArray();
        var index = Array.IndexOf(shortInput, (byte)0x29, 20);
        Assert.True(index > 0);
        shortInput[index] = 0x28;
        Assert.False(MatchesDescriptor(shortInput));
    }
}
