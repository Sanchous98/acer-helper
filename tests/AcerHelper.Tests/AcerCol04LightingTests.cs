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
    public void IdleResumeModeIsSeparateFromTheImmediateCommand()
    {
        Assert.Equal(Report("0B1400CE0300008490"), Read(Field.SavedMode)[0]);
        Assert.Equal(Report("0B1400CE03000080E1"), Read(Field.ActiveMode)[0]);
        CheckFrames(RememberAnimation(Animation.Wave), "008490", "01C5", "0080E0", "01C5");
        CheckFrames(RememberStatic([Green, Green, Green, Green]),
            "008490", "01DA", "0080F2", "030C00FF0000FF0000FF0000FF00", "0080E0", "01DA");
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
}
