using AcerHelper.Application;
using AcerHelper.Domain;
using AcerHelper.Infrastructure.Composition;
using AcerHelper.Infrastructure.Lighting;
using AcerHelper.Tests.Fakes;
using AcerHelper.UI.ViewModels;

namespace AcerHelper.Tests;

/// <summary>
/// Wave 1 of the domain refactor: <b>discovery is not acceptance</b> (docs/state-and-events.md). A read may
/// notice that something changed outside the app, but only an EVENT changes state — and in a moment of doubt the
/// value is RE-APPLIED, not read.
///
/// THE BUG THIS PINS. Switching to a performance mode whose stored keyboard brightness is 0 left the hardware at
/// the previous mode's brightness, and switching back applied neither. Mechanism: the refresh pass read the
/// brightness register while our own write was still in flight, so it read the value the PREVIOUS profile had
/// left there, took the wire's lag for the user's choice, and persisted it — the mode being switched to lost its
/// stored brightness. The fix is not to synchronise the read (there is nothing to wait for: the write is queued,
/// and "the writer finished" is not "the EC applied it") but to take acceptance out of the read.
///
/// WHAT IS ASSERTED, at the two levels the app actually calls: the composite paths <see cref="LightingViewModel.Prime"/>
/// (startup, and the live language rebuild) and <see cref="LightingViewModel.Reapply"/> (the doubt moment — the
/// Lighting drawer opening), and the event path <see cref="LightViewModel.AdoptFromHardware"/> (a special key,
/// where a read IS an author of intent and IS persisted). A read port that keeps reporting the old value after we
/// wrote a new one cannot move the slider, the stored value or the device unless it came through the event path,
/// and the event path is the only place the guards are allowed to say no.
///
/// THE CONTROL IN EVERY CASE. "Nothing changed" passes vacuously against a panel that never wrote, or a port that
/// was never asked, so every negative assertion is paired with proof that the write really went out, that the
/// register really would have reported the stale number, and that the event really was delivered. Delivery is
/// counted through the injectable poster (see <see cref="Eventually.Poster"/>) — the same seam the option rows
/// take, and for the same measured reason: the real dispatcher is thread-affine and a bare xUnit process creates
/// it from whichever thread first touches it, so a headless test cannot pump it (see <see cref="Eventually"/>).
///
/// MUTATION-VERIFIED — each of these was run against this file, and each reddened the test named. The mutations
/// are the six ways the rule can be broken, not six spellings of one:
/// <list type="bullet">
/// <item><b>read and adopt again on the paths the app calls</b> — the two composite methods put back to the old
/// <c>Sync()</c> behaviour (<c>foreach panel: AdoptFromHardware()</c> before the re-apply). This is the closest
/// reachable stand-in for the plan's "restore the poller", and it reddens
/// <c>AStaleRead_ChangesNothing_OnEitherPathTheAppCalls</c> — the mode's stored brightness comes back as 100, the
/// register's stale value, which is the reported bug exactly;</item>
/// <item><b>drop the persistence</b> (the <c>_state = _state with { Brightness = value }; _store(_state);</c>
/// pair removed) — reddens <c>AnOutOfBandInput_IsAdopted_AndStored</c> and
/// <c>AnAdoption_NeverClaimsTheZoneAsConfigured</c>;</item>
/// <item><b>drop the spurious-zero guard</b> — reddens <c>ASpuriousZeroRead_IsIgnored_AndNotStored</c>;</item>
/// <item><b>make the flash suspicion permanent</b> (the pre-fix static capability: refuse every 0 read) — reddens
/// <c>AnFnDim_OneHundredDownToZero_ReachesZero</c>, <c>AFlashSuspicion_Expires_AndTheLaterGenuineZeroLands</c>
/// and <c>ANonZeroRead_ClearsTheFlashSuspicion_Early</c>; conversely, <b>never arming it</b> (dropping
/// <c>NoteProfileFlash</c> from the coordinator) reddens <c>ASpuriousZeroRead_IsIgnored_AndNotStored</c>;</item>
/// <item><b>drop the user-edit guard</b> (<c>_debounce.IsRunning</c>) — reddens
/// <c>AUserEditInFlight_BeatsTheEvent</c>, which also proves the guard's precondition is real without a
/// dispatcher: the debounce IS pending after a slider move, it just never ticks headless;</item>
/// <item><b>let the adoption write to the device</b> (<c>ApplyNow()</c> added after the save) — reddens the two
/// adoption tests: the key already moved the device, and re-writing it is not this path's job;</item>
/// <item><b>let the adoption claim the zone</b> (<c>_state.Configured = true</c> added) — reddens
/// <c>AnAdoption_NeverClaimsTheZoneAsConfigured</c>.</item>
/// </list>
///
/// THE GAP, NAMED. The plan's literal mutation — restore the poller in <c>AppController.UiPass</c> — is NOT
/// reachable by this suite: <c>AppController</c> needs a live desktop lifetime and a refresh loop, which is the
/// limit <c>ReconcileScheduleTests</c> and <c>CpuPrimeTests</c> already record. So what is unproven here is that
/// the PASS no longer polls; what is proven is that the two paths that pass fed (<c>Prime</c> and <c>Reapply</c>)
/// and the event path behave as the rule requires. The call-site change itself — the poller's removal from
/// <c>UiPass</c> — is covered by nothing in this suite.
///
/// One consequence of the wave was outside this file and is named rather than left implicit: opening the Lighting
/// drawer on a device whose only control is the PLAIN backlight did nothing at all for a while (the drawer path
/// re-applies RGB panels, and a backlight has no stored value to push), where it used to re-read the level. That
/// slider is primed at startup and on a rebuild, re-read on an input event, and — since the drawer was fixed —
/// settled by a read when the drawer opens; the drawer command itself is exercised by
/// <c>LightingDrawerTests</c>, which also pins the open's other duty (it must not paint while a host owns the
/// surface), and is not reached from this file.
/// </summary>
public class LightingAdoptionTests
{
    private const string ZoneName = "Keyboard";   // the settings key and the panel title

    // ---------------------------------------------------------------- a read that is not an event

    /// <summary>
    /// THE ACCEPTANCE CRITERION OF THE WAVE. The controllable read port answers with the value the PREVIOUS mode
    /// left in the register — the wire's lag, frozen, exactly as it is when our write of 0 has been sent but not
    /// applied. Both composite paths that used to read (the prime at startup/rebuild, and the drawer opening) must
    /// leave everything where it is: the slider, the mode's stored brightness, and the device, which is
    /// re-applied with OUR value rather than questioned.
    /// </summary>
    [Fact]
    public void AStaleRead_ChangesNothing_OnEitherPathTheAppCalls()
    {
        var register = new StaleRegister(100);   // the register still holds the previous mode's brightness
        var written = new List<byte>();
        var poster = new Eventually.Poster();    // the same seam AppController builds the section with (default:
                                                 // the real dispatcher) — without it a read-and-adopt restored on
                                                 // these paths would be invisible here, which is the whole mutation
        var zone = Zone(register, written);
        var modeA = Mode(100);
        var modeB = Mode(0);
        var vm = Lighting(zone, modeA, poster.Post);

        // Controls: the construction re-apply really does write the mode's configured 100 (a configured zone
        // takes its brightness from STORAGE, so this is the stored value, not a register reading), and the wire
        // is not asked at all for a configured zone — that is the authority rule this file now also covers.
        Assert.Equal([100], written);
        Assert.Equal(0, register.Reads);

        vm.Reload(modeB);                        // the reported bug: the user switches to a mode stored at 0
        Assert.Equal([100, 0], written);         // Control: our 0 really did go out to the device
        Assert.Equal(0, register.Reads);         // ...and the switch itself asks the wire nothing

        vm.Prime();                              // startup / live language rebuild
        vm.Reapply();                            // the doubt moment: the Lighting drawer opens
        Settle();                                // a read-and-adopt restored on these paths arrives asynchronously

        Assert.Equal(0, vm.Panels[0].Brightness);       // the slider still shows OUR value
        Assert.Equal(0, modeB[ZoneName].Brightness);    // the lag was NOT persisted as the user's choice
        Assert.Empty(modeB.Writes);                     // ...and nothing was written over it either
        Assert.Equal(0, modeB.Persists);                // nothing here was an intent, so nothing was saved
        Assert.Equal(0, poster.Delivered);              // ...and no read was even delivered to the UI thread
        Assert.Equal([100, 0, 0], written);             // the doubt moment re-applied OUR value, nothing else
        Assert.Equal(0, register.Reads);                // no path asked the device: a configured zone is never read

        // Control: the register really is stale — asked directly, it reports the previous mode's 100.
        Assert.Equal(100, zone.ReadBrightness());
    }

    // ---------------------------------------------------------------- the event path: a read that IS an intent

    /// <summary>
    /// The one line of the rule where a read becomes intent: an out-of-band input (the Fn brightness key) is an
    /// author exactly like the slider is, it just delivers its value through a read instead of through the UI. The
    /// read is therefore adopted AND PERSISTED — storing is the half that used to be missing, which is why the app
    /// and the hardware disagreed until the user happened to touch the slider again. The value is NOT written back
    /// to the device: the key already did that.
    /// </summary>
    [Fact]
    public void AnOutOfBandInput_IsAdopted_AndStored()
    {
        var register = new StaleRegister(30);
        var written = new List<byte>();
        var mode = Mode(60);
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post);

        // Controls: the panel is built from the STORED 60 (a configured zone is not read at construction), and
        // the startup re-apply sends that stored value.
        Assert.Equal(60, panel.Brightness);
        Assert.Equal([60], written);

        register.Value = 20;                     // the Fn key dims it out-of-band; nothing told the app
        panel.AdoptFromHardware();

        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the event was never delivered");
        Assert.Equal(20, panel.Brightness);
        Assert.Equal(20, mode[ZoneName].Brightness);   // stored — the half that used to be dropped
        Assert.Equal(1, mode.Persists);
        Assert.Equal([60], written);             // an adoption reads; it never writes
    }

    /// <summary>
    /// An adoption writes ONE field and claims nothing else. <c>Configured</c> stays off, so a special key that
    /// moves the brightness of a zone the user never configured (a fresh install) cannot hand us that zone and
    /// make the app start driving what it does not own — the reason the adoption path moves only the brightness
    /// of the state it is bound to (<c>with</c>, one field) and leaves the rest of it to <c>SaveState()</c> on the
    /// user-edit path.
    ///
    /// MUTATION THAT REDDENS IT: writing the panel's whole state on the adoption path (the capture
    /// <c>SaveState</c> uses) — <c>Configured</c> would come back true.
    /// </summary>
    [Fact]
    public void AnAdoption_NeverClaimsTheZoneAsConfigured()
    {
        var register = new StaleRegister(10);
        var written = new List<byte>();
        var mode = FakeLightZones.Of(ZoneName, new LightZoneState(false, 0, 10, 5, 1, 0xFF0000, []));
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post);

        Assert.Empty(written);                   // Control: an unconfigured zone writes nothing at all

        register.Value = 40;
        panel.AdoptFromHardware();
        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the event was never delivered");

        Assert.Equal(40, panel.Brightness);
        Assert.Equal(40, mode[ZoneName].Brightness);
        Assert.False(mode[ZoneName].Configured);
        Assert.Empty(written);                   // ...and it still writes nothing
    }

    // ---------------------------------------------------------------- the guards the event path keeps

    /// <summary>
    /// The spurious zero, still refused: the OPMODE profile flash zeroes the EC's brightness register while the
    /// keyboard stays lit, so a 0 read over a non-zero brightness IN THE FLASH'S WINDOW is the register lying, not
    /// the user dimming. It is ignored, and — the half that matters here — the lie is not STORED either. The
    /// delivery count is the control: the read happened (the register was really asked, and answered 0) and was
    /// refused.
    ///
    /// THE DIFFERENCE FROM THE OLD SHAPE is only the discriminator: the refusal now keys on the flash EVENT
    /// (<c>NoteProfileFlash</c>, which the coordinator arms at the palette write) instead of on the static
    /// capability "this machine's register can lie", which was permanently true here. The behaviour on this page
    /// is unchanged.
    /// </summary>
    [Fact]
    public void ASpuriousZeroRead_IsIgnored_AndNotStored()
    {
        var register = new StaleRegister(30);
        var written = new List<byte>();
        var mode = Mode(60);
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post);

        Assert.Equal(0, register.Reads);         // a configured zone is not read at construction

        panel.NoteProfileFlash();                // the app just drove a palette flash (the register now lies)
        register.Value = 0;                      // the flash zeroes the register under a lit keyboard
        panel.AdoptFromHardware();

        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the event was never delivered");
        Assert.Equal(1, register.Reads);         // Control: the register WAS asked, and answered 0
        Assert.Equal(60, panel.Brightness);      // the slider is not snapped to 0 (where it would stick)
        Assert.Equal(60, mode[ZoneName].Brightness);   // ...and the stored value is not overwritten with the lie
        Assert.Empty(mode.Writes);
        Assert.Equal(0, mode.Persists);
    }

    /// <summary>
    /// THE OWNER'S REPORT, reproduced at the panel level and fixed: a monotonic Fn-key dim 100 -> 75 -> 50 -> 25
    /// -> 0 is a real out-of-band change, and the final real read is 0 — it must be adopted, so the slider reaches
    /// 0. Before the fix the static flash-capability predicate was permanently true on the AN18-61, so the 0 was
    /// refused and the slider stopped at 25 (the reported "slider stops at 25%").
    ///
    /// NOTE there is NO <c>NoteProfileFlash</c> here: a pure Fn dim never sends a palette, so no flash is in play,
    /// which is exactly the situation the old guard got wrong. Each row is a distinct register read, so the table
    /// is the sequence, not one value asserted four times. The regression is meaningful only because the OLD code
    /// refused this same sequence — see the class docs' mutation note.
    /// </summary>
    [Fact]
    public void AnFnDim_OneHundredDownToZero_ReachesZero()
    {
        var register = new StaleRegister(100);
        var written = new List<byte>();
        var mode = Mode(100);
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post);

        var delivered = 0;
        foreach (var level in new[] { 75, 50, 25, 0 })
        {
            var expected = ++delivered;
            register.Value = level;
            panel.AdoptFromHardware();
            Assert.True(Eventually.Until(() => poster.Delivered >= expected), $"raw={level} was never delivered");
            Assert.Equal(level, panel.Brightness);              // the slider follows every real step...
            Assert.Equal(level, mode[ZoneName].Brightness);     // ...and each is stored
        }

        Assert.Equal(0, panel.Brightness);       // ...down to a genuine off
        Assert.Equal(0, mode[ZoneName].Brightness);
        Assert.Equal([100], written);            // the only write was the construction re-apply: adoptions read
    }

    /// <summary>
    /// The flash suspicion is a WINDOW, not a latch: a 0 read while a flash is fresh is the lie (refused), but the
    /// same 0 read once the window has passed is the user dimming (adopted). The clock is injected so the test
    /// steps across the boundary rather than sleeping the production 5 s. This is what keeps the guard correct on
    /// a machine that also uses the Fn key after a switch: a real dim to 0 is not refused forever.
    ///
    /// MUTATION THAT REDDENS IT: making the suspicion permanent (refuse the second read), i.e. the pre-fix bug.
    /// </summary>
    [Fact]
    public void AFlashSuspicion_Expires_AndTheLaterGenuineZeroLands()
    {
        var now = new DateTime(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc);
        var register = new StaleRegister(30);
        var written = new List<byte>();
        var mode = Mode(60);
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post, clock: () => now);

        panel.NoteProfileFlash();                // the flash lands at `now`
        register.Value = 0;
        panel.AdoptFromHardware();               // inside the window -> refused
        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the read was never delivered");
        Assert.Equal(60, panel.Brightness);
        Assert.Equal(60, mode[ZoneName].Brightness);

        now = now.AddSeconds(6);                 // the window has passed; the register reads 0 genuinely
        panel.AdoptFromHardware();
        Assert.True(Eventually.Until(() => poster.Delivered >= 2), "the second read was never delivered");
        Assert.Equal(0, panel.Brightness);              // the real dim to off now lands...
        Assert.Equal(0, mode[ZoneName].Brightness);     // ...and is stored
    }

    /// <summary>
    /// A NON-ZERO read proves the register live again, so it clears the flash suspicion early — the next 0 read
    /// is then trusted even though the production window has not elapsed. This is the mechanism that keeps the
    /// guard honest: the OPMODE flash zeroes the register only at the switch, so the first real Fn step (a
    /// non-zero read) is itself the evidence that the lie is over. See docs/lighting-an18-61.md.
    /// </summary>
    [Fact]
    public void ANonZeroRead_ClearsTheFlashSuspicion_Early()
    {
        var now = new DateTime(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc);
        var register = new StaleRegister(30);
        var written = new List<byte>();
        var mode = Mode(60);
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post, clock: () => now);

        panel.NoteProfileFlash();
        register.Value = 75;                     // a real Fn step down: non-zero, so the register is live
        panel.AdoptFromHardware();
        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the non-zero read was never delivered");
        Assert.Equal(75, panel.Brightness);

        now = now.AddSeconds(1);                 // still inside the production window...
        register.Value = 0;                      // ...but the suspicion was cleared by the 75 above
        panel.AdoptFromHardware();
        Assert.True(Eventually.Until(() => poster.Delivered >= 2), "the zero read was never delivered");
        Assert.Equal(0, panel.Brightness);              // so this 0 is trusted
        Assert.Equal(0, mode[ZoneName].Brightness);
    }

    /// <summary>
    /// A genuine dim to 0 IS an intent and must be adopted when no flash is in play. The reported bug: every 0
    /// read used to be refused (for the OPMODE-flash lie, keyed on a static capability that is permanently true
    /// on this hardware), so a keyboard dimmed to off could not be adopted — the state stayed non-zero and the
    /// DECREASE control was dead until an increase made the register non-zero again. With no flash event, the 0
    /// lands: slider, stored value and the next re-apply all follow.
    ///
    /// THE DIFFERENTIAL IS <see cref="ASpuriousZeroRead_IsIgnored_AndNotStored"/>: the same 0 read, but inside a
    /// flash's fresh window, is refused.
    /// </summary>
    [Fact]
    public void AGenuineDimToZero_IsAdopted_WhenNoFlashIsInPlay()
    {
        var register = new StaleRegister(30);
        var written = new List<byte>();
        var mode = Mode(60);
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post);

        register.Value = 0;                      // the Fn key dims the keyboard to off; no palette was sent
        panel.AdoptFromHardware();

        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the event was never delivered");
        Assert.Equal(0, panel.Brightness);             // the slider reaches 0...
        Assert.Equal(0, mode[ZoneName].Brightness);    // ...the mode stores the dim-to-off...
        Assert.Equal(1, mode.Persists);
        Assert.Equal([60], written);                   // ...and the adoption reads, never writes
    }

    /// <summary>
    /// The decrease control keeps working after a profile stored at 0: the state is 0 (off), an increase adopts
    /// the new level, and a decrease adopts its way back to 0 — no dead-end, because a reliable register's 0 is
    /// no longer refused. This is the "state stays in sync with hardware" half of the reported bug.
    /// </summary>
    [Fact]
    public void AnIncreaseAndThenADecrease_AfterAProfileStoredAtZero_StayInSync()
    {
        var register = new StaleRegister(0);
        var written = new List<byte>();
        var mode = Mode(0);                      // this profile's stored keyboard brightness is 0
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post);

        Assert.Equal(0, panel.Brightness);
        Assert.Equal([0], written);              // Control: the construction re-apply really did turn it off

        register.Value = 40;                     // Fn-up: an out-of-band increase
        panel.AdoptFromHardware();
        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the increase was never delivered");
        Assert.Equal(40, panel.Brightness);
        Assert.Equal(40, mode[ZoneName].Brightness);

        register.Value = 0;                      // Fn-down: back to off, and it must land
        panel.AdoptFromHardware();
        Assert.True(Eventually.Until(() => poster.Delivered >= 2), "the decrease was never delivered");
        Assert.Equal(0, panel.Brightness);
        Assert.Equal(0, mode[ZoneName].Brightness);
    }

    /// <summary>
    /// A user edit in flight wins over the event: the read raced ahead of the apply we have not sent yet, so what
    /// it carries is the value the user is in the middle of replacing. Accepting it would yank the slider back
    /// mid-drag, and the pending debounce tick would then apply and persist the stale value over the user's
    /// choice. The differential control for this one is
    /// <see cref="AnOutOfBandInput_IsAdopted_AndStored"/>: the same shape WITHOUT the edit in flight does land.
    /// </summary>
    [Fact]
    public void AUserEditInFlight_BeatsTheEvent()
    {
        var register = new StaleRegister(30);
        var written = new List<byte>();
        var mode = Mode(60);
        var poster = new Eventually.Poster();
        var panel = Panel(mode, written, register, poster.Post);

        panel.Brightness = 80;                   // the user drags the slider: the 120 ms debounce is now pending
        register.Value = 50;                     // the hardware read lags behind that edit
        panel.AdoptFromHardware();

        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the event was never delivered");
        Assert.Equal(80, panel.Brightness);      // the user's value stands
        Assert.Equal(60, mode[ZoneName].Brightness);   // ...and nothing was persisted over it
        Assert.Empty(mode.Writes);
    }

    // ---------------------------------------------------------------- the re-apply the burst runs

    /// <summary>
    /// <see cref="LightingViewModel.Repaint"/> — the third composite path, and the one
    /// <c>LightingCoordinator</c> runs on every tick of its post-switch burst, on a resume, on a lid-open and on
    /// a host hand-back. It is the ONLY one of the three that takes no state from the graph at all.
    ///
    /// THE NON-READ IS THE POINT, and it is asserted as a COUNT because it is invisible in the values: a repaint
    /// that re-read the mode every tick would write exactly the same bytes and differ only in the lock it took
    /// and the graph it walked. The coordinator itself cannot be driven here (it needs a desktop lifetime — the
    /// limit <c>ReconcileScheduleTests</c> records), so this method is pinned at its own level.
    ///
    /// WHAT THIS TEST DOES NOT COVER, and is covered by <c>LightingInFlightEditTests</c>: the non-read alone does
    /// NOT make the burst safe mid-edit. <c>_lights</c> holds the last COMMITTED value, so rebinding from it
    /// during a pending debounce reverted the user's edit — the owner's «настройки яркости не пишутся». Here
    /// there is no edit in flight, which is exactly the case in which the rebind is correct.
    ///
    /// MUTATION THAT REDDENS IT: making <c>Repaint</c> rebind from the door (<c>Reload(_mode)</c>) — the value
    /// assertions stay green and only the read counter moves, which is exactly why the counter exists.
    /// </summary>
    [Fact]
    public void ARepaint_ReappliesTheSectionsOwnValues_AndReadsNothing()
    {
        var register = new StaleRegister(40);
        var written = new List<byte>();
        var mode = Mode(40);
        var poster = new Eventually.Poster();
        var vm = Lighting(Zone(register, written), mode, poster.Post);

        Assert.Equal([40], written);                  // Control: the construction re-apply did write
        var readsBefore = mode.StoredCalls;

        vm.Repaint();

        Assert.Equal([40, 40], written);              // the burst re-applied OUR value...
        Assert.Equal(readsBefore, mode.StoredCalls);  // ...without asking the mode again: the values are the section's
        Assert.Equal(0, register.Reads);              // ...and without asking the device either (a configured zone is not read)
    }

    /// <summary>
    /// THE OTHER HALF OF WHAT MAKES THE BURST SAFE, and the reason <c>LightingCoordinator</c> no longer caches
    /// the mode's lighting at all: an edit the section made is kept LOCALLY as well as written through the door,
    /// so a tick that lands after it re-applies the user's own value. The version this replaced re-read the live
    /// stored dictionary on every tick — the same values, because the UI had written into it — and the copy is
    /// now here.
    ///
    /// MUTATION THAT REDDENS IT: dropping the local mirror in <c>LightingViewModel.Store</c> (the repaint then
    /// rebinds from the value the section was BUILT with and puts 60 back on the device over the user's 20).
    /// </summary>
    [Fact]
    public void ARepaint_AfterAnAdoption_ReappliesTheAdoptedValue_NotTheOneTheModeWasBuiltWith()
    {
        var register = new StaleRegister(30);
        var written = new List<byte>();
        var mode = Mode(60);
        var poster = new Eventually.Poster();
        var vm = Lighting(Zone(register, written), mode, poster.Post);

        register.Value = 20;                     // the Fn key dims it out-of-band; the read is the new intent
        vm.AdoptFromInput();
        Assert.True(Eventually.Until(() => poster.Delivered >= 1), "the event was never delivered");
        Assert.Equal(20, mode[ZoneName].Brightness);   // Control: the adoption really did change the mode

        vm.Repaint();

        Assert.Equal(20, vm.Panels[0].Brightness);     // the burst re-applied the ADOPTED value...
        Assert.Equal([60, 20], written);               // ...and that is what the device was told
    }

    // ---------------------------------------------------------------- the mode switch

    /// <summary>
    /// A mode the user has never configured does not snap to a bare default when it is switched to: it INHERITS
    /// the look the panel is leaving, and REMEMBERS it — so the switch stays coherent instead of the keyboard
    /// jumping to the schema's colours the one time nobody asked for them. The rule lives in
    /// <c>LightViewModel.Rebind</c>'s unconfigured branch, and this change re-routed the write it makes: the
    /// inherited look is now captured as a value and handed to the contract, where it used to be written into
    /// the stored object the panel was holding.
    ///
    /// MUTATION THAT REDDENS IT: dropping the <c>_store(state)</c> from that branch (the new mode keeps its
    /// unconfigured defaults and nothing is persisted), or dropping the capture (the mode gets the DEFAULTS
    /// marked configured — brightness 100 rather than the 70 we were leaving).
    /// </summary>
    [Fact]
    public void AModeThatWasNeverConfigured_InheritsTheLookItsPanelIsLeaving_AndRemembersIt()
    {
        var register = new StaleRegister(70);
        var written = new List<byte>();
        var modeA = Mode(70);
        var modeB = FakeLightZones.Of(ZoneName, LightZoneState.Default);   // never configured
        var poster = new Eventually.Poster();
        var vm = Lighting(Zone(register, written), modeA, poster.Post);

        Assert.Equal([70], written);                  // Control: the mode we are leaving really was applied

        vm.Reload(modeB);

        Assert.True(modeB[ZoneName].Configured);      // the switch claimed the new mode...
        Assert.Equal(70, modeB[ZoneName].Brightness); // ...with the look it was leaving, not the schema default
        Assert.Equal(1, modeB.Persists);              // and it is REMEMBERED, not only applied
        Assert.Equal([70, 70], written);              // Control: the inherited look is what went out
    }

    // ---------------------------------------------------------------- the follow switch

    /// <summary>
    /// The follow-flip handler (<c>LightingViewModel.OnFollowsProfileChanged</c>), which nothing exercised
    /// before this test: the delegate the <c>Lighting</c> helper below passes for it is <c>_ =&gt; { }</c>, so
    /// dropping the persist, or transposing the two branches that add and remove a panel, was invisible to the
    /// whole suite.
    ///
    /// WHAT THE HANDLER OWES, and both halves are asserted because they fail independently. Flipping the switch
    /// OFF takes the follow-capable zone over from the firmware: a panel is built for it — from the current
    /// mode's stored state, through the same <c>BuildPanel</c> the constructor uses — so the user can drive it.
    /// Flipping it back ON hands the zone back, and the panel goes away so the app stops sending it anything
    /// while the firmware's per-profile palette shows. Either way the choice is PERSISTED through the
    /// follow-save delegate, which is the half that had no witness.
    ///
    /// MUTATION-VERIFIED, each named: dropping <c>_saveFollowsProfile(value)</c> reddens the two flip
    /// assertions; transposing the branches inside <c>OnFollowsProfileChanged</c> (so ON builds a panel and OFF
    /// removes it) reddens the two panel assertions. The zone is arranged as a lightbar is
    /// (<c>canFollowProfile: true</c>), and the switch is only offered at all when such a zone exists
    /// (<c>ShowFollowsProfile</c>) — asserted first, so the test cannot pass by having nothing to flip.
    /// </summary>
    [Fact]
    public void FlippingTheFollowSwitch_HandsTheZoneBackAndForth_AndPersistsTheChoice()
    {
        var flips = new List<bool>();
        var mode = FakeLightZones.Of("Lightbar", LightZoneState.Default);
        var vm = new LightingViewModel(new RgbDevice(new FakeRgbController { Zones = [FollowZone()] }),
                                       mode, followsProfile: true, saveFollowsProfile: flips.Add);

        Assert.True(vm.ShowFollowsProfile);
        Assert.Empty(vm.Panels);              // Control: while following, the firmware owns the zone — no panel

        vm.FollowsProfile = false;            // the user takes it over
        Assert.Equal("Lightbar", Assert.Single(vm.Panels).Title);   // a panel for THAT zone, and only it
        Assert.Equal([false], flips);

        vm.FollowsProfile = true;             // ...and hands it back to the firmware
        Assert.Empty(vm.Panels);
        Assert.Equal([false, true], flips);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A lightbar: the one zone shape the follow switch exists for (<c>canFollowProfile: true</c>),
    /// with the single "Static" effect the other helpers use and no brightness read — this test never reads it,
    /// and the zone writes nothing on its own while the mode it is bound to has no stored state to apply.</summary>
    private static RgbZone FollowZone()
        => new("Lightbar", 1, [new RgbModeInfo("Static", HasColor: true, HasSpeed: false, Handle: new object())],
               (_, _, _, _, _) => true,
               canFollowProfile: true);

    /// <summary>A mode whose one zone the user has configured. One door per mode is what
    /// <c>LaptopService.LightsForCurrentMode</c> hands the view-model, and <see cref="LightingViewModel.Reload"/>
    /// is the switch between them.</summary>
    private static FakeLightZones Mode(int brightness)
        => FakeLightZones.Of(ZoneName, new LightZoneState(true, 0, brightness, 5, 1, 0xFF0000, []));

    [Fact]
    public void PostedBrightnessFromPreviousModeCannotOverwriteDestination()
    {
        using var posts = new System.Collections.Concurrent.BlockingCollection<Action>();
        var destination = Mode(75);
        var vm = Lighting(Zone(new StaleRegister(25), []), Mode(100), a => posts.Add(a));
        vm.AdoptFromInput();
        Assert.True(posts.TryTake(out var delayed, 2000));
        vm.Reload(destination);
        delayed();
        Assert.Equal(75, destination[ZoneName].Brightness);
        Assert.Empty(destination.Writes);
    }

    /// <summary>The composite: one RGB zone over the given mode, whose brightness read is the controllable
    /// register. Built the way <c>AppController.BuildUi</c> builds it — no poster is passed for the panels, so
    /// nothing here can reach the event path (that is the point of the first test).</summary>
    private static LightingViewModel Lighting(RgbZone zone, FakeLightZones mode, Action<Action> post)
        => new(new RgbDevice(new FakeRgbController { Zones = [zone] }),
               mode, followsProfile: false, _ => { }, post: post);

    /// <summary>Give an asynchronous read-and-adopt — the shape a restored poll has — its chance to land before a
    /// NEGATIVE assertion is made. The event-path tests below need no window: their adoption arrives through a
    /// counted poster, which is an event.
    ///
    /// THIS ONE HAS NO SIGNAL TO WAIT FOR, AND THAT IS A GAP RATHER THAN A STYLE. The adoption is a
    /// <c>Task.Run</c> with no join handle, and the only thing it ever produces is a post — which the CORRECT
    /// code must never make, so there is nothing to wait for that is not also the failure. Unlike the prime in
    /// <c>LightingPrimeTests.ABacklightsPrime_DoesNotWrite_EvenWhenItChangesTheSlider</c> (which is settled
    /// through the counted poster) there is no serial worker here to ask for a draining read either. So this
    /// window is bounded by time and can only ever be too short: it cannot make the test fail, because correct
    /// code leaves nothing in flight, but a mutation that DOES leave a read in flight can slip past it on a busy
    /// machine. Closing it needs a completion signal the production code does not have — reported, not papered
    /// over with a longer wait.</summary>
    private static void Settle() => Thread.Sleep(50);

    /// <summary>One static zone whose apply records every brightness it is sent
    /// (<paramref name="written"/>), and whose brightness read is the register.</summary>
    private static RgbZone Zone(StaleRegister register, List<byte> written)
        => new(ZoneName, 1, [new RgbModeInfo("Static", HasColor: true, HasSpeed: false, Handle: new object())],
               (_, brightness, _, _, _) => { written.Add(brightness); return true; },
               readBrightness: register.Read);

    /// <summary>One panel over the given mode, built the way <c>LightingViewModel.BuildPanel</c> builds it —
    /// with the poster injected so the event path can be observed without a dispatcher (see the class docs), and
    /// with the panel's write wired to the REAL store the section uses (<c>LightingViewModel.Store</c> is
    /// <see cref="ApplyLightZone"/> plus the local copy), so a test can see whether the adoption stored anything
    /// and whether it reached the file — not only whether it applied.</summary>
    private static LightViewModel Panel(FakeLightZones mode, List<byte> written, StaleRegister register,
                                        Action<Action> post, Func<DateTime>? clock = null)
        => new(ZoneName, [new RgbModeInfo("Static", HasColor: true, HasSpeed: false, Handle: new object())],
               zones: 1,
               applyAll: (_, _, brightness, _, _) => written.Add(brightness),
               applyZone: null, mode[ZoneName], s => new ApplyLightZone(mode).Run(ZoneName, s), register.Read, post,
               clock);

    /// <summary>
    /// THE OUT-OF-BAND CHANGE IS ADOPTED WHETHER OR NOT THE DRAWER IS ON SCREEN. The owner's report: «меняю
    /// яркость с клавиатуры, затем переключаюсь на вкладку "Подсветка" и она восстанавливается» — the Fn key
    /// changed the level, the app never learned it (its adoption was gated on the Lighting drawer being open),
    /// and the next re-apply pushed the stale stored value back over the user's change.
    ///
    /// The app's own rule — «ввод вне UI (Fn, hotkey) → принять прочитанное как новое намерение, сохранить» —
    /// carries NO visibility condition, so the gate was the deviation and it is gone. What replaced it is a
    /// bound on the READ's COST (the re-reads of a typing burst wait out an interval), never a refusal of the
    /// user's own key.
    ///
    /// A source guard, because the wiring lives in <c>AppController</c> and <c>MainViewModel</c>, which need a
    /// desktop lifetime and a live input hook — the same limit the rest of this file records.
    ///
    /// MUTATION THAT REDDENS IT: putting the visibility check back, or refusing the request instead of the
    /// re-read (which would drop the user's own key again).
    /// </summary>
    [Fact]
    public void TheOutOfBandChangeIsAdopted_EvenWhileTheDrawerIsShut()
    {
        var controller = Source("UI/AppController.cs");
        var main = Source("UI/ViewModels/MainViewModel.cs");
        var panel = Source("UI/ViewModels/LightingViewModel.cs");

        // The event path adopts UNCONDITIONALLY.
        Assert.Contains("_vm.AdoptLighting()", controller, StringComparison.Ordinal);
        Assert.DoesNotContain("IsLightingVisible", controller, StringComparison.Ordinal);
        Assert.DoesNotContain("IsLightingVisible", main, StringComparison.Ordinal);

        // And the COST is bounded by the re-read's interval, not by refusing the request: a fresh request (the
        // user's own key) reads at once, and only the loop's re-read waits.
        Assert.Contains("AdoptReadIntervalMs", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("TotalMilliseconds < AdoptReadIntervalMs) return;", panel, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The repository root, from the COMPILER's path: the test host's working directory is its output
    /// folder, where a relative path finds nothing.</summary>
    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static string Source(string relative)
    {
        var path = Path.Combine(Root(), relative);
        Assert.True(File.Exists(path), $"expected a source file at {relative} — a guard that reads nothing passes for the wrong reason");
        return File.ReadAllText(path);
    }

    /// is the wire's lag after a profile switch — the write is sent, the EC has not applied it, and the register
    /// still holds the previous value. <see cref="Reads"/> is counted so "this path never asked the device" is an
    /// assertion rather than a claim about the source.</summary>
    private sealed class StaleRegister(int value)
    {
        /// <summary>What a read reports. A test moves it to model the Fn key (a real out-of-band change) or the
        /// profile flash (a spurious zero).</summary>
        public int Value { get; set; } = value;

        /// <summary>How many times the register was read. A path that must not read is checked against this.</summary>
        public int Reads { get; private set; }

        public int? Read()
        {
            Reads++;
            return Value;
        }
    }
}
