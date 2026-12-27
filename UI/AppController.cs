using System.Diagnostics;
using AcerHelper.Application;
using AcerHelper.Domain;
using AcerHelper.Infrastructure;
using AcerHelper.Infrastructure.Composition;
using AcerHelper.Infrastructure.Diagnostics;
using AcerHelper.Infrastructure.Vendors.Generic;
using AcerHelper.Localization;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using AcerHelper.UI.ViewModels;

namespace AcerHelper.UI;

/// <summary>Composition root for the running app: builds the view-model from the device, owns the tray
/// (<see cref="TrayController"/>), the windows (<see cref="FlyoutCoordinator"/>) and the refresh loop, and
/// routes hotkeys + profile/fan actions to the <see cref="LaptopService"/>.</summary>
internal sealed class AppController
{
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly LaptopService _svc;
    // The moved profile-switch use case (Application/ProfileSwitch.cs). Owned through the constructor and SHARED
    // with the service: composition builds one SwitchProfile over the service and the coordinator and assigns it
    // to both, so a UI pick and the sweep's forced profile are the same operation — and the lighting announcement
    // is part of it, which is what closes the double palette flash.
    private readonly SwitchProfile _switchProfile;
    // The moved Curve-Optimizer edit use case (Application/Undervolt.cs): the controller depends on the ACTION,
    // not on the service's SetCoValues, which no longer exists. Owned through the constructor because the edit
    // also needs the tuning gate — see ApplyUndervolt.
    private readonly ApplyUndervolt _applyUndervolt;
    // The rest of the applied-edit family, injected the same way (Application/*.cs). Each owns its target through
    // its own constructor; the controller only names the ACTION, which is the whole point of moving them off the
    // service. They are handed to the view-models as the section delegates below.
    private readonly ApplyGpuOffsets _applyGpuOffsets;
    private readonly ApplyGpuPower _applyGpuPower;
    private readonly ApplyCpuPowerOverlay _applyCpuPower;
    private readonly ApplyFanCurve _applyFanCurve;
    private readonly ApplyFanSelection _applyFanSelection;
    private readonly ApplyDeclaredSetting _applyDeclaredSetting;
    // The moved QUERY family (Application/Queries.cs), grouped in one record for the same reason as _actions:
    // the controller names the READ (Queries.CurrentProfile.Run(), …) rather than a service method. Handed to
    // the view-models/assembler as needed.
    private readonly AppQueries _queries;
    // The moved ACTION family (Application/Preferences.cs, HardwareToggles.cs, ProfilePower.cs, ModeApply.cs),
    // grouped so the ctor stays short. The controller names the ACTION (Startup.Run, Turbo.Run, …) rather than a
    // service method.
    private readonly AppActions _actions;
    // The one re-apply use case (Application/ReapplySettings.cs), owned through the constructor and SHARED with
    // the service and the lighting coordinator: the refresh pass's mode-change site names the ACTION
    // (Reapply.Run(ReapplyTrigger.ModeChange)), not the executor behind it.
    private readonly ReapplySettings _reapply;
    // The string-baked UI (view-models, flyout window, tray). Not readonly: a live language switch rebuilds all
    // three from scratch in the new language (see RebuildForLanguage) — everything below this stays put.
    private MainViewModel _vm;
    private FlyoutCoordinator _windows;
    private TrayController _tray;
    // The full-refresh poll's cadence: a pool-thread timer, NOT a UI-thread DispatcherTimer (see the note where
    // it is created). It carries no localized text and survives a live language rebuild untouched.
    private readonly PollSchedule _poll;
    // The FAST half of the telemetry cadence: the battery's live power/charge/percent row, read every second
    // through the cheap OS call and posted to the UI. Deliberately separate from _poll — see RefreshBattery and
    // Infrastructure/BatteryPollSchedule for why the heavy full pass must not run at this rate.
    private readonly BatteryPollSchedule _batteryPoll;
    // The power-source row's own, SLOWER schedule (barrel vs USB-C PD vs battery). Null on a machine without the
    // EC channel — the device declares the property or it does not, and no property means no schedule and no row.
    // Deliberately not the 1 Hz battery poll: the read is an EC HID transaction, not an OS syscall — see
    // Infrastructure/AcerPowerSourceSchedule.
    private readonly AcerPowerSourceSchedule? _powerSourcePoll;
    // Owns the lighting re-apply / lid-blank / sleep-resume state machine (its timer + watchers). Built by
    // composition (where the profile switch takes it as its announcer), shared with the service, and re-pointed
    // at each fresh UI via Attach.
    private readonly LightingCoordinator _lightingCoord;
    private LightingViewModel? _lighting;              // current lighting VM (rebuilt per language); handed to _lightingCoord
    private readonly UpdateChecker _updates = new();
    // WHEN the check runs, and what has already been announced; the check and the announcement are injected
    // (Infrastructure/UpdateSchedule.cs). Started in the ctor — see the note there for why it is a schedule
    // rather than a single call.
    private readonly UpdateSchedule _updateSchedule;

    private DateTime _lastTurbo = DateTime.MinValue;
    private DateTime _lastNitro = DateTime.MinValue;
    // Touched by the background refresh pass (below) and seeded on the UI thread (ctor / language rebuild);
    // volatile for clean publication across the Task.Run barrier. The pass is single-flight (_busy), so no two
    // passes race on them.
    private volatile string? _lastModeKey;    // preset key we last loaded (Turbo shares its base mode's key)
    private volatile string? _lastProfileId;  // actual hardware profile last seen (distinct for base vs Turbo)
    // The CPU-power row is built with a PLACEHOLDER, not a read (wave 6), so it needs a real value from the first
    // pass that follows each UI build — same shape as the two seeds above, and reset in the same place. Written by
    // the background pass, cleared by RebuildForLanguage (on the UI thread) when it puts a fresh placeholder back.
    private volatile bool _cpuPrimed;
    private int _busy;                         // 0/1 single-flight guard for the refresh background pass (Interlocked)
    private int _rerun;                        // set when a Refresh() arrives mid-pass -> run exactly once more (coalesced)
    private (string version, string? changelog, Action act)? _pendingUpdate;   // found update, remembered so a UI
                                                            // rebuild can re-add the tray item (the tray is
                                                            // rebuilt empty; the notification behind the bell
                                                            // carries over by itself)
    // Set when an install could not make the module parameters live, so the reboot instruction survives a UI rebuild
    // (see ApplyHardwareAccess). Same lifetime as the condition it describes: the session.
    private bool _accessRebootPending;
    // The notification list behind the bell (hardware access, the pending reboot, an available update). SESSION
    // state and deliberately NOT built inside BuildUi with the rest of the UI: a live language switch replaces the
    // window and the view model (RebuildForLanguage), and the list has to survive that — an entry the user has
    // read must not come back unread, and a dismissed one must not come back at all. Only its TEXT is
    // string-baked, and each entry re-derives that per read, so the rebuilt window shows it in the new language.
    private readonly NotificationCenter _notifications = new();
    private bool _updating;   // a self-update download/install is in flight — both the notification and the tray
                              // item stay clickable, so without this a second click starts a second download and a
                              // second msiexec (which then trips over the Windows Installer mutex mid-upgrade)

    public AppController(IClassicDesktopStyleApplicationLifetime desktop, LaptopService svc, bool startMinimized,
        SwitchProfile switchProfile, LightingCoordinator lightingCoordinator,
        ApplyUndervolt applyUndervolt, ApplyGpuOffsets applyGpuOffsets, ApplyGpuPower applyGpuPower,
        ApplyCpuPowerOverlay applyCpuPower,
        ApplyFanCurve applyFanCurve, ApplyFanSelection applyFanSelection, ApplyDeclaredSetting applyDeclaredSetting,
        AppActions actions, AppQueries queries, ReapplySettings reapply)
    {
        _desktop = desktop;
        _svc = svc;
        _switchProfile = switchProfile;
        _lightingCoord = lightingCoordinator;
        _applyUndervolt = applyUndervolt;
        _applyGpuOffsets = applyGpuOffsets;
        _applyGpuPower = applyGpuPower;
        _applyCpuPower = applyCpuPower;
        _applyFanCurve = applyFanCurve;
        _applyFanSelection = applyFanSelection;
        _applyDeclaredSetting = applyDeclaredSetting;
        _actions = actions;
        _queries = queries;
        _reapply = reapply;

        var d = _svc.Device;

        // Re-apply persisted device state (clamshell keep-awake, blue-light tint) NOW, before the option
        // view-models below read it — otherwise the "Stay awake when lid closed" toggle captures the pre-startup
        // default (off) and shows off after every restart even though the setting is persisted (Settings.Clamshell).
        // Timed (see GateStats): the delta is the hardware time this block spent on the UI thread, which is the
        // "before" number wave 6 exists to move. It is a delta of the gate counters, so it measures blocked-on-EC
        // time, not wall time.
        var startupHw0 = GateStats.NonPoolTicks();
        _actions.Startup.Run();
        GateStatsLog.RecordStartup(GateStats.NonPoolTicks() - startupHw0);

        // The lighting re-apply / lid-blank / resume machine is built by composition (it is also the profile
        // switch's announcer, so it has to exist before the switch does), and handed in. It persists untouched
        // across a live language rebuild — only its view-model targets are re-pointed, via Attach.

        // Read the current hardware profile ONCE, and before the UI is built, so everything that keys off the
        // current mode derives it from this one read instead of each doing its own EC round-trip: BuildUi's
        // lighting lookup and its per-mode fan/GPU/Curve-Optimizer values, the two seeds below and
        // the follow-lighting hand-off. Hoisting it above BuildUi is safe
        // because BuildUi only READS the device — the state changes live in ApplyStartupState above, which has
        // already run — and it keeps the read outside the gate-stats window below, whose subject is the time
        // BuildUi itself spends blocked on hardware.
        var cur0 = _queries.CurrentProfile.Run();

        // Build the string-baked UI (view-models, flyout window, tray). It reads all its text via Loc at
        // construction, so a live language switch simply tears this down and rebuilds it in the new language
        // (RebuildForLanguage). Everything set up AFTER this point holds no localized text and survives the swap.
        var buildHw0 = GateStats.NonPoolTicks();
        (_vm, _windows, _tray, _lighting) = BuildUi(cur0);
        GateStatsLog.RecordBuild(GateStats.NonPoolTicks() - buildHw0);   // see the startup sample above
        _lightingCoord.Attach(_vm, _lighting);
        // Fill in the option rows' placeholder values, off the UI thread: these reads used to happen right here,
        // on the UI thread, while the UI was being built (wave 6). Deliberately AFTER ApplyStartupState above —
        // the clamshell row takes its state from the device object the takeover just touched, and must see the
        // applied value, which is why that row has no deferred read at all.
        _vm.OptionsPage?.Prime();
        // ...and the battery section's three charging rows, which are built the same way and for the same reason:
        // their values come from the charge-limit, calibration and charge-mode ports (wave 4a). Called from here —
        // and not from the view-model's constructor — for the ordering guarantee above, and so that a test can
        // assert that construction alone reads no port.
        _vm.Battery?.Prime();
        // ...and the lighting section with them: the plain-backlight slider is built with a placeholder too. The
        // RGB panels' brightness is NOT deferred (its construction value is what the startup re-apply sends to the
        // device), so nothing re-reads them here — a read that is not an event must not touch state, which is what
        // Prime exists to keep separate from AdoptFromInput (docs/state-and-events.md).
        _lighting?.Prime();
        _lastModeKey = _svc.CurrentModeKey(cur0);   // VMs already seeded with this mode's presets; don't re-trigger
        _lastProfileId = cur0?.Id ?? "";
        _cpuPrimed = false;                         // the fresh CPU-power row holds a placeholder — prime it

        // On startup nothing else drives a profile-following lightbar (no switch yet), so paint the current
        // profile's palette once (and settle the keyboard's own colour on top) so it matches from launch. The
        // flash colour is read here and handed to the coordinator, which caches it; the mode's lighting is NOT
        // handed over, because the section was built with it a moment ago (BuildUi -> Attach -> this). It comes
        // from the same traits lookup the segment buttons use, so the lightbar palette and the button fill are
        // the backend's one answer for that mode.
        _lightingCoord.ApplyFollowLighting(_svc.FlashColorOf(cur0));

        // Linux (AppImage): if the udev rules aren't installed yet, offer a one-click pkexec install.
        ApplyHardwareAccess();

        // Out-of-band keyboard-brightness input: the Fn brightness key raises raw input, so brightness the app did
        // not author is adopted from there instead of from the refresh pass — the pass read the same register
        // while our own write was still in flight, took the wire's lag as the user's choice, and saved it (see
        // docs/state-and-events.md). The read is off-thread and self-coalescing, so no debounce is needed.
        if (d.Hotkeys != null)
        {
            d.Hotkeys.Pressed += OnHotkey;
            d.Hotkeys.InputActivity += OnInputActivity;
        }

        Refresh();
        // The poll is a THREAD-POOL timer, deliberately not a DispatcherTimer. A DispatcherTimer created here
        // runs at DispatcherPriority.Background, which on the GLib backend is a g_idle_add source at
        // G_PRIORITY_DEFAULT_IDLE — the LOWEST priority, below render/input. While the visible flyout has
        // rendering or input to do the tick is deferred, so the readings froze at their last value on screen and
        // only caught up once the window was hidden or minimized. The power row made this visible because it
        // changes every second (the slower rows hid it). The pass already does all its hardware I/O off the UI
        // thread and posts its own UI update, so the trigger belongs off the dispatcher; this is the same shape
        // UpdateSchedule uses. The periodic gate-stats write rides the same tick (it self-throttles to a line a
        // minute), so instrumentation costs no timer of its own; periodic and not only on exit, because a killed
        // process never reaches ExitApp and an owner's real session is exactly the one worth measuring.
        //
        // THE WAKE GAP IS THE POLL'S OWN EVIDENCE OF A WAKE the OS did not report: a timer does not fire while the
        // machine is asleep, so a tick that arrives far later than the period means the machine slept and came
        // back. The poll reports HOW LATE it came — a fact about a cadence — and the wake (the coordinator, which
        // owns it) decides what a late tick means. The lighting has to be re-applied for it: the EC defaults its
        // operating-mode slot to amber over a suspend, and a Modern-Standby session does not always deliver the
        // OS's resume event, which is what left the owner with an amber lightbar and an Eco profile.
        _poll = new PollSchedule(() => { Refresh(); GateStatsLog.MaybeWrite(); },
                                 onGap: _lightingCoord.OnPollGap);
        _poll.Start();
        // ...and the battery row on its own, faster schedule. The full pass above reads the battery too
        // (SyncPowerSource needs the state), but only once per three seconds; the reading gets the cheap
        // every-second path (RefreshBattery) without dragging the EC/WMI sweep along with it, so a change the
        // gauge does report is shown within a second rather than up to three. The gauge's own cadence is coarse —
        // see RefreshBattery for the measurement — and this path is the ONLY writer of the battery card.
        _batteryPoll = new BatteryPollSchedule(RefreshBattery);
        _batteryPoll.Start();
        // ...and the power-source row on its own, EVEN SLOWER schedule. The read is an Acer EC HID transaction
        // (SEND-then-GET on the HID-over-I2C bus), not the cheap OS gauge the fast path is, so it must not ride
        // the 1 Hz tick. Built ONLY when the device exposes the property (the EC channel is present); on any other
        // machine there is no schedule and no row — see Infrastructure/AcerPowerSourceSchedule.
        if (_vm.Battery is { HasPowerSource: true })
        {
            _powerSourcePoll = new AcerPowerSourceSchedule(RefreshPowerSource);
            _powerSourcePoll.Start();
            // Fill the row NOW rather than leaving it blank until the first five-second tick, off the UI thread
            // like every other hardware read. Wrapped the same way the battery's initial read is: a direct
            // Task.Run is not covered by PeriodicSchedule's try/catch, and an unobserved pool exception is still
            // a fault.
            _ = Task.Run(() => { try { RefreshPowerSource(); } catch { /* the 5 s tick is the retry */ } });
        }
        // Fill the battery row NOW rather than leaving it on its constructor placeholder until the first one-second
        // tick, off the UI thread like every other hardware read. From here on this is the ONLY writer of the
        // battery card: the heavy pass no longer feeds it (see the Tick remark), so a snapshot it read at the
        // start of its three-second sweep can never overwrite a fresher one-second reading.
        // Wrapped like the Autostart call below and unlike the schedule's own ticks: a direct Task.Run is not
        // covered by PeriodicSchedule's try/catch, and an unobserved pool exception is still a fault.
        _ = Task.Run(() => { try { RefreshBattery(); } catch { /* the 1 s tick is the retry */ } });

        // Heal a stale run-at-logon entry from an older build (wrong launch command, or a Linux .desktop naming the
        // temporary AppImage mount) so an in-place upgrade migrates to the current definition. Best-effort, off the
        // UI thread; only touches the entry if it is enabled and names this executable (see Autostart.EnsureCurrent).
        // The OS entry itself is the watchdog — Task Scheduler's repeating task on Windows, the user timer on
        // Linux — so there is no separate watcher process to keep alive.
        _ = Task.Run(() => { try { d.Autostart?.EnsureCurrent(); } catch { /* best-effort */ } });

        // Scheduled, not fired once: Start() checks now, then every six hours, after each resume from sleep, and
        // whenever the window is brought up onto the screen (see OnWindowShown) — the owner suspends the laptop
        // rather than shutting it down, so a start-only check could go weeks without firing. The announcement path
        // is unchanged (a notification + the tray item, see AnnounceUpdate).
        (_updateSchedule = new UpdateSchedule(CheckForUpdatesAsync, AnnounceUpdate)).Start();
        // The show/restore trigger: hooked BEFORE the launch OpenMain below, so the first bringing-up is covered
        // by the same path as every later tray/hotkey one. Start() above already ran the startup check, so on a
        // non-minimized launch the two arrive together and the single-flight guard makes the second a no-op —
        // which is exactly why this is wired before the window opens rather than after it.
        _windows.Shown += _updateSchedule.OnWindowShown;

        // Autostart (--startup) runs us resident in the tray — don't pop the flyout on every logon. The window is
        // still created (shown lazily) and opens on demand via the tray icon or the Nitro key.
        if (!startMinimized) _windows.OpenMain();
        _ = OfferDriverAsync(d, startMinimized);   // one-time consent prompt for the driver a feature needs
        _ = AskCardwireGpuAccessAsync();           // the remembered GPU-access consent, re-asked every start
    }

    // ---- third-party driver offer ----

    // A feature (CPU undervolt) needs a third-party kernel driver we do not ship installed. Ask ONCE, remember the
    // answer, and never nag: the port only exists on a machine where the driver is relevant and the build carries
    // its installer, so this is silent everywhere else. Declining is sticky — the user can still install it by hand,
    // and the feature appears by itself on the next launch either way, because the port probes for it.
    private async Task OfferDriverAsync(Device d, bool startMinimized)
    {
        if (d.DriverSetup is not { Installed: false } setup) return;
        // A logon start runs us into the tray with no window on screen — a modal dialog there would be an ambush, so
        // say nothing and leave the flag unset: the offer comes the next time the user actually opens the app.
        if (startMinimized) return;

        const string askedFlag = "driver.setupAsked.";
        if (_svc.GetDeviceFlag(askedFlag + setup.Name, false)) return;

        await Task.Delay(1500);   // let the flyout finish opening before stealing focus
        var yes = await _windows.ConfirmDriverAsync(setup.Name, Loc.T(setup.Purpose), setup.SourceUrl);
        _svc.SetDeviceFlag(askedFlag + setup.Name, true);
        if (!yes) return;

        // The installer blocks for seconds and self-elevates; keep it off the dispatcher and report either way.
        var error = await Task.Run(setup.Install);
        Notify(error ?? Loc.T("uv.driver_installed", setup.Name, Loc.T(setup.Purpose)));
    }

    // Assemble the localized UI: the lighting view-model, the dashboard view-model (with its UiActions), the
    // flyout window and the tray. Returns them for the caller to store — kept side-effect-free (no field writes
    // beyond what the closures capture) so it can run both at startup and on a live language rebuild.
    // <paramref name="cur"/> is the current hardware profile, already read by the caller: the lighting view-model
    // and the per-mode fan/GPU/Curve-Optimizer values all key off it, and passing it in means none of those
    // lookups costs a second EC round-trip.
    private (MainViewModel, FlyoutCoordinator, TrayController, LightingViewModel?) BuildUi(PerformanceProfile? cur)
    {
        var d = _svc.Device;

        // The Lighting window hosts RGB zones AND/OR a plain (non-RGB) keyboard-backlight brightness control,
        // so it opens whenever the device has either.
        // The "follows performance profile" flag is vendor-scoped: its key is owned by the backend (the Acer
        // lightbar) and surfaced through the neutral IRgbDevice port, so the app persists it via the generic
        // DeviceSettings bag without any vendor coupling here. Null when the device has no such zone.
        var followKey = d.Lighting?.ProfileFollowKey;
        var lighting = d.Lighting != null || d.KeyboardBrightness != null
            ? new LightingViewModel(d.Lighting, _svc.LightsForCurrentMode(cur),
                                    followKey != null && _svc.GetDeviceFlag(followKey, true),
                                    // On flip: persist the flag (AppController owns the vendor key), then have the
                                    // coordinator kick the re-apply so the lightbar repaints now (ON -> this
                                    // profile's palette; OFF -> its custom colour) instead of waiting for the next
                                    // switch. Safe: _lightingCoord is created before BuildUi and outlives rebuilds.
                                    v => { if (followKey != null) _svc.SetDeviceFlag(followKey, v);
                                           _lightingCoord.OnFollowsProfileFlipped(); },
                                    // The backlight slider verifies its write by read-back (VerifiedHwValue) and
                                    // snaps itself back when the write does not take, so it needs only the
                                    // success flag — the reason has no reader here and is deliberately dropped,
                                    // rather than starting to show a message the app never showed.
                                    d.KeyboardBrightness, lvl => _actions.KeyboardBrightness.Run(lvl).ok)
            : null;
        // The post delegate is supplied here, not resolved inside: OptionsAssembler lives in the Application
        // layer now, which must not reference a UI toolkit. ConfirmGpuAccessAsync is supplied for the same
        // reason: the cardwire row's consent is a modal dialog, so the assembler is handed the answer rather
        // than reaching for a window.
        var opts = new OptionsAssembler(_svc, _queries, _actions, _applyDeclaredSetting, Notify, ConfirmCalibrationAsync, a => Dispatcher.UIThread.Post(a),
                                        ConfirmGpuAccessAsync);
        // The three per-mode preset builds below are keyed by the CURRENT mode, and the key is derived from the
        // live profile — a PowerProfiles read, i.e. a WMI transaction on Windows. `cur` is that profile, read
        // once by the caller (the constructor and RebuildForLanguage hoist it), so all three pass it in: BuildUi
        // performs no profile read of its own. Through the parameterless forms these were three EC round-trips
        // taken on the UI thread while the UI was being built (the hazard recorded as D16 in
        // docs/hardware-actor-design.md); the values were always Settings' — only the key needed the hardware.
        // The current mode's per-mode values arrive in the DOMAIN's vocabulary rather than as the stored
        // presets, because the same view-model slots are reloaded by the re-apply outcome
        // (Application/ReapplySettings.cs, which Application may not build out of the container). The mapping
        // is the service's, and it is the one place the stored shape is read for this purpose.
        var fan0 = _queries.FanState.Run(cur);   // defaults if this mode has none
        var vm = new MainViewModel(d, new UiActions(
            new ProfileActions(TryApplyProfile, _svc.TurboToggles, SetTurbo, _svc.TraitsOf),
            new FanSection(fan0, SetFan, SetFanCurve, ShowFanCurve),
            new GpuSection(_queries.GpuOcState.Run(cur), SetGpuOc,
                           d.GpuPowerEnvelope?.Levels ?? [], SetGpuPower),
            new GpuMuxSection(ConfirmGpuMuxAsync, _svc.RequestGpuMux),
            // CPU power is the odd one out: a PLACEHOLDER, not a read. Its construction read used to run right
            // here on the UI thread, and `null` is exactly what a failed read would have given — CpuViewModel
            // maps an unknown id to Balanced. The real value arrives from the first background pass (see the
            // prime in BackgroundPass / `_cpuPrimed`). The three BATTERY rows below are deferred in the same way
            // (their ports are read to fill them), and so are the Options drawer's rows; both sets are primed off
            // the UI thread right after BuildUi returns — OptionsPage by OptionsViewModel.Prime(), the battery
            // rows by BatteryViewModel.Prime(). Nothing else in this record list is deferred, but not because
            // nothing else needed the hardware: the fan/GPU/Curve-Optimizer values come from the Settings graph
            // while their KEY came from the port, and they take `cur` for it above. A row is deferred when its
            // value is readable only from a port; these three are keyed by one.
            new CpuSection(d.CpuPower?.Modes ?? [], null, SetCpuPower),
            new CoSection(d.CurveOptimizer?.Domains ?? [], _queries.CoDomains.Run(cur), SetCo),
            new BatterySection(d.Battery, opts.BatteryLimit(), opts.BatteryCalibration(), opts.BatteryChargeMode()),
            new OptionsSection(opts.Toggles(), opts.Choices(), opts.PowerSourceProfiles(),
                _svc.TurboToggles, SetTurboToggles,
                b => _actions.Clamshell.Run(b), b => _actions.Autostart.Run(b),
                _svc.Language, SetLanguage)),
            lighting, _notifications);   // the session's notifications: handed in, not built here — see the field

        var windows = new FlyoutCoordinator(vm);
        // The desktop is going away (KDE's logout asks through XSMP, Windows through WM_QUERYENDSESSION): tear the
        // app down and exit. Nothing else would — the lifetime is OnExplicitShutdown and the tray keeps the process
        // alive with no window at all, so a process that stays behind is a process the session manager has to
        // report as refusing to quit.
        windows.SessionEnding += ExitApp;
        var tray = new TrayController(d, ApplyProfile, windows.ToggleMain, windows.OpenMain, windows.ShowLighting, () =>
        {
            SessionExit.RecordExit();
            ExitApp();
        });
        return (vm, windows, tray, lighting);
    }

    // ---- live language switch ----

    // The user picked a language in Options. Persist it and rebuild the UI in that language. Deferred to the
    // next UI-thread turn: we're inside the language dropdown's own change handler, on the very window we're
    // about to tear down, so let this event unwind first.
    private void SetLanguage(AppLanguage language)
    {
        if (language == _svc.Language) return;
        _actions.Language.Run(language);
        Dispatcher.UIThread.Post(RebuildForLanguage);
    }

    // Swap the whole string-baked UI for a fresh copy in the newly-selected language. The service, timers, lid/
    // resume watchers and the hotkey subscription persist untouched — they carry no localized text and keep
    // running across the swap (they read _vm/_windows/_tray/_lighting via fields, so they pick up the new ones).
    private void RebuildForLanguage()
    {
        var wasOpen = _windows.IsMainOpen;

        _tray.Dispose();       // remove the old tray icon
        _windows.Dispose();    // close + unhook the old flyout window for good

        Loc.Use(_svc.Language);
        var cur = _queries.CurrentProfile.Run();          // read once, before the UI — see the same hoist in the constructor
        (_vm, _windows, _tray, _lighting) = BuildUi(cur);
        _windows.Shown += _updateSchedule.OnWindowShown;   // the fresh coordinator needs the show trigger (see the ctor)
        _lightingCoord.Attach(_vm, _lighting);    // re-point the persistent coordinator at the fresh view-models
        _vm.OptionsPage?.Prime();                 // the rebuilt rows hold placeholders again — see the constructor
        _vm.Battery?.Prime();                     // ...and so do the battery section's three charging rows
        _lighting?.Prime();                       // ...and so does the backlight slider
        _lastModeKey = _svc.CurrentModeKey(cur);  // freshly seeded VMs; don't let Refresh re-trigger a mode reload
        _lastProfileId = cur?.Id ?? "";
        _cpuPrimed = false;                       // ...and the rebuilt CPU-power row holds a placeholder again
        _lightingCoord.ApplyFollowLighting(_svc.FlashColorOf(cur));
        // Re-state the two conditions the bell may be holding (see ApplyUpdate / ApplyHardwareAccess). The list
        // itself survives this rebuild — it is session state, built once outside BuildUi — so what these two do is
        // refresh the entries rather than put them back: an id already on the list is replaced, not stacked, and
        // its read flag is kept. The tray is the half that genuinely needs re-adding: it was rebuilt empty.
        ApplyUpdate();
        ApplyHardwareAccess();
        Refresh();                                 // push live state into the fresh view-models + tray

        // Reopen where the language switch lives so the change is immediately visible (only if it was open — the
        // switch is only reachable from the Options drawer, so in practice it always was).
        if (wasOpen) { _windows.OpenMain(); _vm.OpenOptionsCommand.Execute(null); }
    }

    // Re-state the remembered update-check result: the notification behind the bell (refreshed, never duplicated —
    // the id carries the version) and the tray item. Used by the initial check when it completes and after a UI
    // rebuild, where the tray genuinely needs it: a rebuilt tray holds no update item at all, while the
    // notification would have survived the swap on its own. No-op until an update has been found.
    //
    // The tray item OPENS the notification rather than installing (see MainViewModel.ShowUpdate): only the
    // notification's explicit Install button starts an install, wherever the user came in from. The window is
    // shown first because a tray-only (minimized) run has no window on screen for the notification to open in.
    private void ApplyUpdate()
    {
        if (_pendingUpdate is not { } u) return;
        _vm.SetUpdate(u.version, u.changelog, u.act);
        _tray.SetUpdate(Loc.T("update.available", u.version), () =>
        {
            _windows.OpenMain();
            _vm.ShowUpdate();
        });
    }

    private void ApplyHardwareAccess()
    {
        // A pending reboot outranks the offer, and it has to outlive a UI rebuild: this runs again whenever the
        // language changes, and by then RulesNeeded() is false (the files are installed — that is exactly why the
        // install could not make them live), so a notification derived from the rules alone would drop the reboot
        // instruction and leave the user with no explanation at all for the controls that never appeared. The flag
        // is remembered for the session, which is the same lifetime as the condition.
        //
        // BOTH BRANCHES HAND OVER THE RETRY, and the reboot one has to: the entry's own text promises
        // "(click to retry)", and a message whose text promises an action has to carry that action with it,
        // whoever raises it — in the one state where a retry is the only recovery short of a reboot, and with no
        // other way to reach the installer again (RulesNeeded() is false, so the offer itself never comes back).
        // The raise itself is idempotent: an entry already on the list is refreshed, not stacked, and its read
        // flag is kept (NotificationCenter.Raise).
        if (_accessRebootPending) _vm.SetHardwareAccessRebootPending(RequestHardwareAccess);
        else if (HardwareAccess.RulesNeeded()) _vm.SetHardwareAccessNeeded(RequestHardwareAccess);
    }

    /// <summary>What a click on the hardware-access notification does, named once so the offer and the
    /// pending-reboot retry cannot come to mean different things. Fire-and-forget on purpose: the install reports
    /// through the notification and the status line, and the click handler may not be awaited.</summary>
    private void RequestHardwareAccess() => _ = GrantHardwareAccessAsync();

    // ---- update check + apply ----

    private async Task CheckForUpdatesAsync()
    {
        var info = await _updates.CheckAsync();
        if (info == null) return;   // current / offline / no releases -> nothing shown
        _updateSchedule.Announce(info);   // the schedule decides whether this release is news (see its docstring)
    }

    /// <summary>Announce a found release. This is the schedule's callback and therefore the ONLY path to the
    /// notification and the tray item: if it ever stopped being called the failure is loud (nothing announced)
    /// rather than silent (nothing checked).</summary>
    private void AnnounceUpdate(UpdateInfo info)
    {
        // Real self-update where we can: the Windows MSI install upgrades in place via msiexec; a portable
        // Windows run downloads the MSI and launches the Windows Installer; a Linux AppImage self-replaces. Only
        // when none of those applies (an RPM/other install, or a release with no asset we can handle) do we fall
        // back to opening the release page. UpdateRouter owns the choice so it can be tested without the UI.
        var plan = UpdateRouter.Route(info.Assets, OperatingSystem.IsWindows(),
                                      WindowsUpdater.IsSupported, AppImageUpdater.IsAppImage);
        Action act = plan.Kind switch
        {
            UpdateAction.UpgradeWindows => () => StartUpdate(() => SelfUpdateWindowsAsync(plan.Asset!.Url)),
            UpdateAction.InstallWindows => () => StartUpdate(() => InstallWindowsAsync(plan.Asset!.Url)),
            UpdateAction.ReplaceAppImage => () => StartUpdate(() => SelfUpdateAsync(plan.Asset!.Url)),
            _ => () => OpenUrl(info.Url),
        };

        Dispatcher.UIThread.Post(() =>
        {
            _pendingUpdate = (info.Version, info.Changelog, act);   // remembered so a language rebuild can re-state it
            ApplyUpdate();
        });
    }

    /// <summary>Run one self-update body on the THREAD POOL, taking the single-flight guard HERE on the UI thread
    /// before any work exists. The download, the MSI launch and the AppImage replace are all documented "Blocking
    /// I/O — call off the UI thread", and a notification click arrives on the UI thread: running the body here is
    /// what keeps the cursor from hitching while a 20-45 MB asset is fetched and written. Because <c>_updating</c>
    /// is taken synchronously (before <c>Task.Run</c>), it stays authoritative against a second click, and the
    /// body reports through <see cref="PostNotify"/> instead of the UI-thread-only <see cref="Notify"/>.
    ///
    /// A throw is a failure report, not a wedged guard: the finally always releases, on the UI thread.</summary>
    private void StartUpdate(Func<Task> body)
    {
        if (_updating) return;   // one update at a time (see the field); failure resets so retry works
        _updating = true;
        try
        {
            _ = Task.Run(async () =>
            {
                try { await body().ConfigureAwait(false); }
                catch (Exception ex) { PostError(() => Loc.T("update.failed") + Err(ex.Message)); }
                finally { Dispatcher.UIThread.Post(() => _updating = false); }
            });
        }
        catch
        {
            // Scheduler refused (rare): release the guard here rather than wedge it, and say so off-blocking.
            _updating = false;
            PostError(() => Loc.T("update.failed"));
        }
    }

    private async Task SelfUpdateAsync(string assetUrl)
    {
        PostNotify(() => Loc.T("update.downloading"));
        var (ok, err) = await AppImageUpdater.ReplaceAsync(assetUrl).ConfigureAwait(false);
        if (!ok) { PostError(() => Loc.T("update.failed") + Err(err)); return; }
        // The AppImage is replaced in place; hand the relaunch + quit to the UI thread (the process tree and the
        // application lifetime belong there). Restart spawns the new binary detached, then we exit.
        Dispatcher.UIThread.Post(() => { AppImageUpdater.Restart(); ExitApp(); });
    }

    // Windows: download the MSI, then hand off to the detached msiexec helper and quit so the exe unlocks —
    // the helper upgrades in place and relaunches us.
    private async Task SelfUpdateWindowsAsync(string assetUrl)
    {
        PostNotify(() => Loc.T("update.downloading"));
        var (ok, res) = await WindowsUpdater.DownloadAsync(assetUrl).ConfigureAwait(false);
        if (!ok) { PostError(() => Loc.T("update.failed") + Err(res)); return; }

        PostNotify(() => Loc.T("update.installing"));
        if (WindowsUpdater.InstallAndExit(res!)) Dispatcher.UIThread.Post(ExitApp);
        else PostError(() => Loc.T("update.failed"));
    }

    // Portable/development Windows run: download the release MSI and run it through the Windows Installer, which
    // shows its own UI and its own UAC prompt. Unlike the installed build's in-place helper there is no lock to
    // wait out, but there IS still a relaunch to do — the install is only useful once the user is in the NEW
    // build. So we WAIT for the installer, then launch the installed copy and quit this one. Leaving the portable
    // process running (the old behaviour) is what made an update look broken: it reinstalled and never restarted.
    private async Task InstallWindowsAsync(string assetUrl)
    {
        PostNotify(() => Loc.T("update.downloading"));
        var (ok, res) = await WindowsUpdater.DownloadAsync(assetUrl).ConfigureAwait(false);
        if (!ok) { PostError(() => Loc.T("update.failed") + Err(res)); return; }

        PostNotify(() => Loc.T("update.installing"));
        if (!await WindowsUpdater.InstallPortableAsync(res!).ConfigureAwait(false))
        {
            PostError(() => Loc.T("update.failed"));
            return;
        }
        // Installed: bring up the new build and step aside. The relaunch is spawned on the UI thread with the
        // shutdown because both touch the process tree and the application lifetime.
        Dispatcher.UIThread.Post(() => { WindowsUpdater.RelaunchInstalled(); ExitApp(); });
    }

    private async Task GrantHardwareAccessAsync()
    {
        // THE PROMPT COMES FIRST, and it is not a formality to click through: the install asks for the
        // administrator password, replaces files in /etc and, on an Acer, writes an options line that changes how
        // the acer-wmi driver behaves at LOAD — a consequence the notification's "Grant hardware access…" sentence
        // does not state and that a user cannot be read as having agreed to. The prompt lists exactly what the
        // install will place, from the installer's own table (see HardwareAccessConsent), so what is agreed to
        // cannot drift from what runs.
        //
        // Declining returns HERE, with nothing installed and no state touched: the files are untouched, the
        // notification stays on the bell, and the offer can be taken later. That is the whole of "cancel" — the
        // privileged mechanism below is exactly what it was, reached one answer later.
        //
        // Called before the first await, so it is on the UI thread (the entry's click) where the dialog must
        // be shown.
        if (!await _windows.ConfirmHardwareAccessAsync()) return;

        var (outcome, err, profileErr) = await Task.Run(() =>
        {
            var r = HardwareAccess.Install(out var e);
            // The install restarts TuneD only when the Bazzite overrides are part of it, and that restart can
            // write the OLD profile's platform_profile once while unloading it. The app owns that attribute now,
            // so put the live source's remembered mode back before the UI says the install is done. The installer
            // answers whether the TuneD step was part of THIS machine's install; without it nothing touched the
            // profile. Idempotent when the hardware already holds the target. A refusal is returned, not
            // swallowed: the install may have succeeded, but the mode it was supposed to leave behind did not
            // land, and the bell is where that must be visible.
            var pe = r != HardwareAccess.AccessInstall.Failed && HardwareAccess.TunedOverridesApply()
                ? ReassertRememberedProfile()
                : null;
            return (r, e, pe);
        });
        Dispatcher.UIThread.Post(() =>
        {
            switch (outcome)
            {
                // The files are in /etc and the module parameters are live: the controls exist now, and the app
                // has to restart to see the sysfs paths it cached at construction.
                case HardwareAccess.AccessInstall.Applied:
                    _accessRebootPending = false;   // a retry that took clears the reboot state for good
                    _vm.ClearHardwareAccess();      // ...and takes the entry off the bell, whichever one it was
                    Notify(Loc.T("access.granted_restart"));
                    if (profileErr != null) NotifyError(Loc.T("access.profile_failed") + Err(profileErr));
                    break;
                // The files are in /etc but the parameters are not live: acer_wmi could not be reloaded (in use,
                // or — worse — unloaded and then not loaded back, which leaves profiles, fans and temperatures
                // gone for the session; "could not be reloaded" is the honest wording for both, and the device's
                // own status line reports the missing driver). Restarting the APP cannot load a module, so the
                // "restart to use the unlocked controls" text would be a promise this case cannot keep.
                //
                // TWO places are told, each for what it is good at. The status line gives the immediate feedback
                // and is gone in seconds — the refresh timer overwrites Status from the device on every tick, and
                // on this backend that message is never empty, so an instruction that must survive has no home
                // there. The NOTIFICATION is the persistent surface, so it stays on the bell with the reboot
                // wording, and it is NOT retracted here — the raise below is what puts it there, and nothing later
                // takes it off except the user ignoring it or the install finally taking (the branch above). The
                // install is idempotent, so once the files are in /etc the offer never comes back, and a message
                // dropped here would leave the user at a dead end until the next boot.
                case HardwareAccess.AccessInstall.PendingReboot:
                    _accessRebootPending = true;   // remembered so a language rebuild re-states the condition
                    _vm.SetHardwareAccessRebootPending(RequestHardwareAccess);   // and the retry travels with it
                    Notify(Loc.T("access.granted_reboot"));
                    if (profileErr != null) NotifyError(Loc.T("access.profile_failed") + Err(profileErr));
                    break;
                default:
                    NotifyError(Loc.T("access.failed") + Err(err));
                    break;
            }
        });
    }

    /// <summary>Put the live source's remembered performance mode back after an install that reloaded TuneD.
    /// Runs OFF the UI thread, from the same <see cref="Task.Run"/> as the install.
    ///
    /// WHY THIS IS NEEDED AT ALL: TuneD's own reload unapplies the profile it had loaded, and that unapply writes
    /// the platform profile it saved on the way in. On this machine the legacy ACPI alias fans that write out to
    /// acer-wmi, so the app's remembered Eco/Performance can be replaced by Balanced at the exact moment the
    /// consent install succeeds. The overrides stop every FUTURE TuneD profile switch from doing it; this puts
    /// back the one mode the reload just disturbed. The operation is <see cref="ReassertSourceProfile"/> — apply
    /// the stored mode, do NOT re-remember it — and a port refusal is returned so the caller can put it behind
    /// the bell: the install may be complete while the profile it was supposed to leave behind is not.</summary>
    private string? ReassertRememberedProfile()
    {
        try { _actions.ReassertProfile.Run(); return null; }
        catch (PortWriteFailedException ex) { return ex.Message; }
    }

    private static void OpenUrl(string url)
    {
        try { using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { } }
        catch { /* no handler / blocked -> ignore */ }
    }

    // Any special-key input -> ADOPT the keyboard brightness the hardware now holds (no debounce), but only while
    // the Lighting panel is visible so normal typing does ZERO work here. This is the one path where a read is an
    // author of intent — the Fn key is a user like the slider is, it just delivers its value through a read
    // (docs/state-and-events.md). The read is off-thread and coalesces back-to-back requests, so rapid presses
    // track without piling up or blocking input.
    // Marshaled to the UI thread like OnHotkey: on Linux the event fires on the evdev reader thread, and
    // AdoptLighting touches UI-bound state (incl. enumerating the Panels collection the UI mutates).
    //
    // NOT GATED ON THE DRAWER BEING OPEN: the Fn key is an author of intent whether or not the user is looking
    // at the Lighting drawer, and the gate that made it so lost the intent (the next re-apply then reverted the
    // user's change). The read's cost is bounded by the panel's own rate limit.
    private void OnInputActivity() => Dispatcher.UIThread.Post(() => _vm.AdoptLighting());

    // ---- actions ----

    // Repaint the lighting from the profile we just applied, rather than waiting for the refresh pass to
    // rediscover it by polling: the firmware flashes the new palette the moment the profile byte is written, so
    // a repaint that lands ~750 ms later reads as a SECOND blink cycle of the keyboard and lightbar (and, if it
    // catches a still-running burst from the previous switch, in the PREVIOUS profile's colour). Every path that
    // changes the profile — pick, tray, hotkey, Turbo switch — goes
    // through the ONE switch use case, which owns both the write and this repaint (Application/ProfileSwitch.cs).
    // The tray's apply: the result has no reader there, so it is discarded. The section
    // (ProfilesViewModel) uses TryApplyProfile below and rolls its optimistic selection back on false.
    private void ApplyProfile(PerformanceProfile p) => ApplyProfileCore(p);

    // The section's apply. Like every profile-changing path it repaints the lighting from the profile it JUST
    // applied (rather than waiting for the refresh pass to rediscover it), and it returns whether the write
    // landed so the optimistic segment can roll back. The error is surfaced HERE, on the transient status line
    // (the app's one non-blocking failure surface, not the bell), which is why only the flag travels back.
    private bool TryApplyProfile(PerformanceProfile p) => ApplyProfileCore(p);

    private bool ApplyProfileCore(PerformanceProfile p)
    {
        // The switch writes the port, remembers what landed and announces it (the lighting repaint) as one
        // action — see Application/ProfileSwitch.cs. Nothing here repaints separately: doing so is what the use
        // case exists to prevent. A present port's refusal arrives as PortWriteFailedException and is caught at
        // this action boundary — the user pressed an enabled segment, so showing the reason is this path's job.
        bool applied;
        try { applied = _switchProfile.Run(p) is not null; }
        catch (PortWriteFailedException ex)
        {
            NotifyError(Loc.T("profile.set_failed", Loc.T(p.DisplayName)) + Err(ex.Reason));
            Refresh();
            return false;
        }
        if (!applied) NotifyError(Loc.T("profile.set_failed", Loc.T(p.DisplayName)));
        Refresh();
        return applied;
    }

    // Turbo used as a switch (the "Turbo toggles" mode). SetTurbo reports the profile that landed (Turbo, or the
    // remembered base when switching off) and announces it through the same switch use case; the lighting follows
    // it without a read-back. Returns whether it landed, for the section's optimistic switch. A present port's
    // refusal is a PortWriteFailedException, caught here as the action boundary.
    private bool SetTurbo(bool on)
    {
        PerformanceProfile? applied;
        try { applied = _actions.Turbo.Run(on); }
        catch (PortWriteFailedException ex)
        {
            NotifyError(Loc.T("profile.turbo_failed") + Err(ex.Reason));
            Refresh();
            return false;
        }
        if (applied is null) NotifyError(Loc.T("profile.turbo_failed"));
        Refresh();
        return applied is not null;
    }

    // Flipping "Turbo key toggles Turbo" reshapes the Performance section (Turbo becomes a switch), so
    // persist it and refresh immediately rather than waiting for the poll.
    private void SetTurboToggles(bool on)
    {
        _actions.TurboToggles.Run(on);
        Refresh();
    }

    // Fan mode + fixed speeds (and, in Custom, per-fan curves) are applied and persisted by the service. No
    // Refresh() here: nothing in the shared UI/tray depends on fan state, and this fires on every debounced
    // slider/curve drag — a full refresh each time would spam WMI reads.
    private void SetFan(FanMode mode, byte cpu, byte gpu) => _applyFanSelection.Run(mode, cpu, gpu);
    private void SetFanCurve(bool gpu, bool use, int[] points) => _applyFanCurve.Run(gpu, use, points);

    // GPU core/memory clock offsets, applied + persisted per performance mode by the service. Like SetFan:
    // no Refresh() — nothing in the shared UI/tray depends on it and it fires on every debounced slider drag.
    //
    // OFF THE UI THREAD, like SetCo: the body holds the graph lock across Save() (a whole-settings JSON write +
    // fsync) AND makes the blocking NvAPI SetPstates20 call, so running it inline froze the cursor for the
    // duration of every apply the owner dragged. The view-model still calls this synchronously; the work is what
    // is handed to the pool, and the failure is posted back (Notify is UI-thread-only). The offsets debounce in
    // the view-model, so a drag produces ONE apply — this hand-off is not a queue.
    private void SetGpuOc(int core, int mem)
    {
        _ = Task.Run(() =>
        {
            try { _applyGpuOffsets.Run(new GpuAxisState(core, mem)); }
            catch (PortWriteFailedException ex) { PostError(() => Loc.T("oc.gpu_overclock_failed") + Err(ex.Reason)); }
        });
    }

    // The GPU power level, applied + persisted per performance mode like the offsets above and for the same
    // reasons: no Refresh(), off the UI thread (same Store+Save+port shape), failure posted back. `null` is the
    // explicit "follow the profile" choice — the envelope then moves with the performance mode, which is the old
    // behaviour — and is stored as such, not written to the EC here. An ABSENT port is a returned false
    // (capability, no message); a PRESENT port's refusal is a PortWriteFailedException, caught on the pool.
    private void SetGpuPower(GpuPowerLevel? level)
    {
        _ = Task.Run(() =>
        {
            try { _applyGpuPower.Run(level); }
            catch (PortWriteFailedException ex) { PostError(() => Loc.T("oc.gpu_power_failed") + Err(ex.Reason)); }
        });
    }

    // CPU power-mode overlay, applied + persisted per performance mode by the service. Same off-the-UI-thread
    // shape as SetGpuOc/SetGpuPower: the body stores + Save()s and writes the port, so it must not run on the
    // dispatcher. An absent port returns false silently; a present port's refusal is a PortWriteFailedException,
    // caught on the pool and posted back.
    private void SetCpuPower(string id)
    {
        _ = Task.Run(() =>
        {
            try { _applyCpuPower.Run(id); }
            catch (PortWriteFailedException ex) { PostError(() => Loc.T("oc.power_mode_failed") + Err(ex.Reason)); }
        });
    }

    // CPU undervolt (all-core Curve Optimizer), applied + persisted per performance mode by the service. Unlike
    // SetGpuOc/SetCpuPower this may NOT run inline: the SMU mailbox transaction waits on a machine-wide lock that
    // other tuning tools also take, so it can block for seconds — on the dispatcher that would freeze the window
    // mid-drag. Hand it off and post the failure back, the same shape OptionsAssembler uses for its slow rows. The
    // non-ok result is the gate's busy precondition or a value refusal; a PRESENT SMU's refusal THROWS and is
    // caught here, before the post, so nothing escapes the pool task.
    private void SetCo(int[] counts)
    {
        _ = Task.Run(() =>
        {
            bool ok;
            string? reason = null;
            try { ok = _applyUndervolt.Run(counts).ok; }
            catch (PortWriteFailedException ex) { ok = false; reason = ex.Reason; }
            if (!ok) PostError(() => Loc.T("uv.failed") + Err(reason));
        });
    }

    private Task ShowFanCurve(FanCurveDialogViewModel vm) => _windows.EditFanCurveAsync(vm);

    private Task<bool> ConfirmCalibrationAsync() => _windows.ConfirmCalibrationAsync();

    // The cardwire row's consent, shown where the consent belongs (FlyoutCoordinator), with the words that belong
    // to the consent (CardwireGpuAccessConsent) — the same split as the calibration and install prompts.
    private Task<bool> ConfirmGpuAccessAsync() => _windows.ConfirmCardwireGpuAccessAsync();

    /// <summary>The shared MUX write's explicit-consent gate: a modal dialog carrying the restart + black-screen
    /// warning. The warning key comes from the shared <c>GpuMuxMessages</c>, so ASUS and any future Acer
    /// implementation prompt with the same words.</summary>
    private Task<bool> ConfirmGpuMuxAsync(string warning) => _windows.ConfirmGpuMuxAsync(warning);

    // ---- the remembered GPU-access consent (cardwire) ----

    // The user turned "Use the discrete GPU" on while a third-party daemon was hiding it from us. The CONSENT is
    // remembered (Settings.CardwireGpuAccess); the GRANT is not — it belongs to one running process and cardwire
    // has no revoke — so every start asks again, which is exactly what the consent prompt promised.
    //
    // OFF THE UI THREAD, because the ask is one busctl round trip (the same shape SetCo uses for the SMU mailbox,
    // and for the same kind of reason: a slow call must not freeze the window that is opening). A FAILURE IS
    // REPORTED AND NEVER RETRIED: the next attempt is the next start, or the user's own click on the row.
    //
    // WHAT IS SAID, AND WHAT IS NOT — both halves are the port's policy (CardwireGpuAccess.DutyFor), not this
    // method's: a machine whose GPU is already visible has nothing to ask for and is told nothing (that is the
    // ordinary state of a cardwire in Hybrid mode, not a problem), while a machine whose daemon is gone is told,
    // because a permission the user granted themselves has stopped being honoured. The message is this app's
    // usual failure line, which the refresh pass replaces in a few seconds — the same lifetime every other
    // failure report in this class has.
    private Task AskCardwireGpuAccessAsync() => Task.Run(() =>
    {
        var (ok, error) = _svc.ApplyCardwireGpuAccess();
        if (!ok) PostError(() => Loc.T("cardwire.failed") + Err(error));
    });

    // ---- hotkeys ----

    private void OnHotkey(HotkeyAction action) => Dispatcher.UIThread.Post(() =>
    {
        switch (action)
        {
            case HotkeyAction.TogglePerformance: OnTogglePerformance(); break;
            case HotkeyAction.ToggleWindow:      OnToggleWindow();      break;
        }
    });

    private void OnTogglePerformance()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastTurbo).TotalMilliseconds < 800) return;
        _lastTurbo = now;

        PerformanceProfile? applied;
        try { applied = _actions.TogglePerformance.Run(); }
        catch (PortWriteFailedException) { applied = null; }   // the hotkey has never shown a refusal; just do not let it escape
        // TogglePerformance reaches ApplyProfile/SetTurbo, which now announce the landed profile through the
        // switch use case themselves — so there is no lighting call here any more. Only the status line is this
        // path's own. The hotkey is a user action, so a present port's refusal is caught here; it was already
        // silent about a refusal (it reported nothing on a null landing), so the message is deliberately not shown
        // and the throw simply must not escape the dispatcher.
        if (applied != null) Notify(Loc.T("profile.status", Loc.T(applied.DisplayName)));
        Refresh();
    }

    private void OnToggleWindow()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastNitro).TotalMilliseconds < 600) return;
        _lastNitro = now;
        if (_windows.IsMainOpen) _windows.HideAll();
        else _windows.OpenMain();
    }
    
    // ---- refresh ----

    // One poll's worth of state, read on the background pass and consumed on the UI pass. Immutable snapshot so
    // the UI thread never re-touches the hardware (that's what used to freeze the app when the ACPI-EC stalled
    // during a display connect). Lights is the current mode's DOOR, not its contents: the panels rebind through
    // it, and its values are read under the graph lock by whoever asks (LaptopService's per-mode lighting).
    // CpuPrimed says the CPU-power row has a value to take and is NOT a mode change (wave 6): its row is built
    // with a placeholder, so without this the first pass's value would be dropped and the row would sit on
    // Balanced until the user switched profile.
    // NOTE: no battery snapshot here. The battery card is written only by the fast RefreshBattery path (see
    // MainViewModel.Refresh and the split's rationale); the heavy pass still READS the battery, but only for
    // SyncPowerSource's AC<->battery decision, and that value never reaches the UI from this pass.
    private readonly record struct Tick(
        PerformanceProfile? Current, IReadOnlyList<PerformanceProfile> Selectable, PerformanceProfile? Base,
        SensorSnapshot Sensors, string? Status, bool TurboToggles,
        bool ModeChanged, FanAxisState? Fan, GpuAxisState? Gpu, string? CpuId, int[]? Co,
        bool ProfileChanged, bool CpuPrimed, AccentColor? Flash,
        ILightZoneMode? Lights);

    // Kick a refresh. All hardware I/O runs on a pool thread (BackgroundPass) so a stalled EC/WMI read can never
    // freeze the UI; the VM/tray updates are posted back to the UI thread (UiPass). Single-flight: if a pass is
    // still running (e.g. blocked on a contended EC), DON'T drop this request — mark _rerun so exactly one more
    // pass runs when the current one finishes. That matters for user actions (profile/Turbo/hotkey) which call
    // Refresh() right after their synchronous hardware Set: the follow-up pass reflects the new state (chip/tray,
    // lightbar palette, the new mode's fan/GPU/CPU presets) on the very next pass instead of waiting for the 3s tick.
    private void Refresh()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _rerun, 1);
            // The in-flight pass may have finished (and read _rerun==0) between our failed CAS above and this
            // write, leaving _rerun==1 with nothing scheduled. Re-check: if the guard is now free, adopt the run
            // ourselves so a user action isn't deferred to the next 3s tick. Still busy -> its finally sees _rerun.
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        }
        try { _ = Task.Run(BackgroundPass); }
        catch { Interlocked.Exchange(ref _busy, 0); }   // scheduler refused (rare) -> release, don't wedge the guard
    }

    // The fast battery row's read, on the BatteryPollSchedule's pool thread (one second). It reads ONLY the
    // battery — the cheap OS call behind percent/state/power (BatteryInfo.Read; health and cycle count are cached
    // at construction, and Windows' power read uses CallNtPowerInformation, not WMI) — and posts the snapshot to
    // the UI thread. Crucially it does NOT run BackgroundPass: that pass reads profiles and sensors over the
    // EC/WMI gate, drives the fans and can restore a power-source mode, so it stays on the slower PollSchedule.
    // Nothing here touches shared state, so it cannot corrupt a concurrent user write; the schedule's
    // single-flight guard means a slow read skips a second rather than overlapping it, and PeriodicSchedule
    // swallows a throw so a transient failure is retried next second.
    //
    // WHAT ONE SECOND DOES AND DOES NOT BUY, measured on the AN18-61: the schedule really does fire at 1 Hz
    // (every ~1.00 s), but the OS fuel gauge behind the reading is COARSE — CallNtPowerInformation's Rate and
    // the percent move in ~0.1 Wh steps, so in steady state the same value is returned for ten to twenty
    // seconds at a time (a 20 s trace showed the Rate constant at -40.3 W throughout). No poll rate can make
    // such a value change every second; the 1 s cadence only bounds the LATENCY to the next real change at
    // ≤1 s, where the full pass would show it up to 3 s late. This is the sole writer of the battery card
    // (MainViewModel.Refresh deliberately does not carry the battery), so a fresh reading here is never
    // overwritten by the heavy pass's older one.
    private void RefreshBattery()
    {
        // No telemetry port (a desktop, or an OS that reports no battery): there is no fast-changing reading to
        // poll, so skip the per-second call rather than post the "unknown" snapshot forever.
        if (_svc.Device.Battery.Telemetry == null) return;
        var battery = _queries.Battery.Run();
        // Re-resolve _vm at POST time so a live language rebuild — which swaps the view-model on the UI thread —
        // is picked up. The UI thread owns _vm and the post runs there, so the read is race-free.
        Dispatcher.UIThread.Post(() => _vm.Battery?.Update(battery), DispatcherPriority.Normal);
    }

    // The power-source row's read, on the AcerPowerSourceSchedule's pool thread (five seconds). Like RefreshBattery
    // it reads on the pool and posts on the UI thread; unlike it, the read is an Acer EC HID transaction, which is
    // why it has its own slower schedule and does NOT run on the 1 Hz tick. The op is null on a machine without the
    // EC channel (then no schedule exists either). A failed read yields PowerSource.Unknown, which SetPowerSource
    // turns into "hide the row" — never a guessed value. Re-resolves _vm.Battery at POST time for the same
    // live-language-rebuild reason as RefreshBattery.
    //
    // THE SAME READING ALSO TYPES THE SOURCE FOR THE REST OF THE APP. The OS alone calls USB-C Power Delivery
    // "AC"; this is the one place the app learns it is really USB-C, so it is handed to the service
    // (SetPowerAdapter) as well as to the card. That is what makes a USB-C machine show the battery profile set
    // (see LaptopService.RecomputeOnAc). SetPowerAdapter ignores Unknown, so a
    // transient failed read neither flaps the profiles nor hides a last-good type.
    private void RefreshPowerSource()
    {
        if (_svc.Device.Battery.PowerSource is not { } read) return;
        var source = read();
        _svc.SetPowerAdapter(source);
        Dispatcher.UIThread.Post(() => _vm.Battery?.SetPowerSource(source), DispatcherPriority.Normal);
    }

    // Pool thread: every blocking hardware read/write lives here. LaptopService guards its shared Settings state
    // with its own lock, and the WMI layer serializes EC access process-wide, so this never corrupts a
    // concurrent user-initiated write — they just serialize.
    private void BackgroundPass()
    {
        try
        {
            _actions.EvaluateClamshell.Run();         // QueryDisplayConfig can hitch during a topology change

            var battery = _queries.Battery.Run();
            _actions.SyncPowerSource.Run(battery);    // re-apply the per-source remembered mode on AC<->battery change

            var current = _queries.CurrentProfile.Run();      // the ONE hardware profile read this pass
            var modeKey = _svc.CurrentModeKey(current);
            var profileId = current?.Id ?? "";
            var selectable = _queries.SelectableProfiles.Run();
            var sensors = _queries.Sensors.Run();
            // null (not "") when the device has no diagnostic message, so MainViewModel.Refresh's `if (status != null)`
            // guard leaves the status line alone and a transient Notify() survives (a device StatusMessage, when
            // present, is a latched startup diagnostic — localized and shown; it never reverts to null).
            var status = _svc.Device.StatusMessage is { } m ? Loc.T(m) : null;
            var turbo = _svc.TurboToggles;

            bool modeChanged = modeKey != _lastModeKey;
            bool profileChanged = profileId != _lastProfileId;
            // The current mode's per-zone lights, read once and shared by both the mode- and profile-change paths
            // (same dict). Only read when something changed — the coordinator caches it for its re-paints. Keyed
            // off the profile read above rather than re-read: until this passed `current` in, the "ONE hardware
            // profile read this pass" claim two lines up was not true — this lookup did its own, inside the lock.
            var lights = (modeChanged || profileChanged) ? _svc.LightsForCurrentMode(current) : null;

            FanAxisState? fan = null; GpuAxisState? gpu = null; string? cpu = null; int[]? co = null;
            AccentColor? flash = null;
            // Performance mode changed (user pick / hotkey / power-source restore)? Apply that mode's saved fan +
            // GPU/CPU presets to the hardware here (background); reflect them in the UI on the UI pass.
            if (modeChanged)
            {
                _lastModeKey = modeKey;
                // The mode's axes come from ONE place — the domain's schedule, executed by the reconciler — which
                // drives the fans, the GPU offsets and the CPU power overlay on THIS thread (a mode switch is the
                // only trigger that touches the fans: ApplyModeFan is the one axis that takes _state while calling
                // its port, and it does that inside LaptopService) and hands the Curve Optimizer to the pool. Its
                // SMU mailbox waits on the machine-wide PCI lock other tuning tools also take, so inline it would
                // delay the Tick post below (chip/tray/presets) and hold the single-flight guard behind it. What
                // comes back is what this pass reflects in the UI — including the Curve Optimizer's stored
                // domains, read here rather than from the deferred apply, which has no value on this thread.
                var applied = _reapply.Run(ReapplyTrigger.ModeChange);
                fan = applied.Fan; gpu = applied.GpuOc; cpu = applied.CpuPower; co = applied.Co;
            }
            // On a HARDWARE profile change (incl. base<->Turbo, which shares its base's preset KEY so the block
            // above won't fire) repaint the lighting on the UI pass (immediately, then a couple of retries).
            if (profileChanged)
            {
                _lastProfileId = profileId;
                flash = _svc.FlashColorOf(current);
            }

            // ---- the CPU-power row's prime (wave 6) ----
            // The row is built with a placeholder because its read used to run on the UI thread during BuildUi;
            // this is that read, moved here, once per UI build. Deliberately NOT ApplyModeCpuPower: the app does
            // not write an overlay at startup and must not start — the mode-change block above is the only place
            // that applies, and it wins when it fired (it hands back what the hardware holds after applying).
            // Two independent sources can produce a value, and the UI pass must be told about either, because a
            // first pass after a UI build is not a mode change. `_cpuPrimed` is "this row already holds a real
            // value": RebuildForLanguage clears it, since a rebuild puts a fresh placeholder back.
            // Keyed on modeChanged and NOT on `cpu != null`, so the mode-change path reloads the row even when
            // the overlay came back unreadable — that is what it did before the prime existed, and `null` has a
            // meaning there (Balanced) rather than being a reason to skip the reload.
            var cpuPrimed = modeChanged || !_cpuPrimed;
            if (cpu == null && !_cpuPrimed) cpu = _queries.CpuPower.Run();
            _cpuPrimed = true;   // the prime has run; an unreadable overlay stays unreadable, so no per-tick retry

            _actions.ApplyCustom.Run(sensors);   // Custom mode: drive each fan from its curve (or fixed speed) using live temps
            var baseP = _queries.BaseProfile.Run(current);

            var t = new Tick(current, selectable, baseP, sensors, status, turbo,
                             modeChanged, fan, gpu, cpu, co, profileChanged, cpuPrimed, flash, lights);
            // Posted at Normal, ABOVE the render priority (Default is below it on some backends): the reflected
            // values are applied before the next paint, so a continuously-rendering window cannot keep a stale
            // reading on screen behind a backlog of render jobs.
            Dispatcher.UIThread.Post(() => UiPass(t), DispatcherPriority.Normal);
        }
        // A hardware throw aborts the WHOLE pass, not just the axis it came from: the reads above, the
        // mode-change re-apply and the UI post are all inside this try. Swallowed because a stalled ACPI-EC is
        // routine and the poll comes round again in 3 s — but the next pass does NOT retry what this one skipped,
        // and the comment here used to say it did. _lastModeKey is latched at the top of the mode-change block,
        // BEFORE any axis is applied, so a throw leaves the key recorded and the next pass computes
        // modeChanged == false: the axis that never ran is never run, until some other event changes the mode
        // again. Whether the axes SHOULD be retried is a question about hardware this machine cannot settle, so
        // it is recorded as the owner's call rather than decided here — docs/domain-refactoring-plan.md §7.
        catch { }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);   // release even on throw, or every future tick wedges
            // A tick/user action arrived while we were busy -> run exactly one more pass to reflect it now.
            if (Interlocked.Exchange(ref _rerun, 0) == 1) Refresh();
        }
    }

    // UI thread: reflect the snapshot into the view-models / tray / lighting coordinator. Order matches the old
    // inline Refresh exactly. No hardware reads here — everything is pre-read in the Tick.
    private void UiPass(Tick t)
    {
        if (t.ModeChanged)
        {
            if (t.Fan is { } fan) _vm.ReloadFans(fan);
            if (t.Gpu is { } gpu) _vm.ReloadGpuOc(gpu);
            if (t.Co is { } co) _vm.ReloadCo(co);
        }
        // CPU power is reloaded on its OWN flag rather than under the mode change above, because the two are
        // independent: a mode change does not fill the row's placeholder (a fresh UI's first pass does, and is
        // not a mode change), and the prime does not need a mode change to have happened. CpuId is null when the
        // overlay was unreadable, and is still loaded: `Load` maps it to Balanced, which is what this row has
        // always shown for an overlay it cannot read.
        if (t.CpuPrimed) _vm.ReloadCpuPower(t.CpuId);
        // ONE lighting hand-off for both kinds of change (Lights is non-null whenever either fired). Two separate
        // calls made the coordinator paint twice per switch and let a mode change repaint from a flash colour the
        // profile hand-off had not updated yet.
        if (t.ModeChanged || t.ProfileChanged)
            _lightingCoord.OnStateChanged(t.ProfileChanged, t.Current?.Id, t.Flash, t.Lights!);

        // The device's own diagnostic is a CONDITION of the machine, not a transient status: it goes behind the
        // bell (wrapped text, persistent) instead of into the footer, where a paragraph used to cover the UI.
        //
        // RAISED READ, and deliberately not opening the bell. On the Acer Linux backend this sentence is true at
        // every start (it describes which driver interfaces are live), so treating it as unread news left the badge
        // on permanently and reopened the list on launch — and, worse, a dismissed entry was re-raised by every
        // refresh pass because "not on the list" is also true after the user's own ✕. A real failure still raises
        // unread and opens the list (see NotifyError).
        if (t.Status is { } deviceStatus)
            _notifications.Raise(NotificationCenter.DeviceStatus, () => deviceStatus, unread: false);
        else
            _notifications.Retract(NotificationCenter.DeviceStatus);

        _vm.Refresh(t.Current, t.Selectable, t.TurboToggles, t.Base, t.Sensors, status: null);
        // The lighting section's own honesty line: is the RGB transport answering? It reads what the writer
        // thread recorded on its last write, not the hardware — so a controller that comes back (or one that
        // dies) is reflected here within a pass, with no extra bus traffic.
        _vm.SyncLightingController();
        // No lighting sync on the UI pass: a read taken here carries whatever the wire last held, so the pass
        // used to ADOPT the previous profile's brightness (and persist it) while our own write was still in
        // flight. The Fn-key read on OnInputActivity is the event path; everything else re-applies instead.
        _tray.Update(t.Current, t.Selectable);
    }

    /// <summary>Set by the first <see cref="ExitApp"/>: it is reachable from the tray's Exit item and from a
    /// session end, and those can arrive together (the tray exit while the desktop is logging out). The teardown
    /// below disposes the service, the tray and the lighting coordinator — running it twice is not something to
    /// find out about at logout.</summary>
    private bool _exiting;

    private void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _poll.Dispose();
        _batteryPoll.Dispose();
        _powerSourcePoll?.Dispose();
        _updateSchedule.Dispose();   // stops the periodic check and unsubscribes the wake hook (its Linux half owns a gdbus child)
        GateStatsLog.Write();   // inline, not queued: a task started here might never get to run
        _lightingCoord.Dispose();
        _tray.Dispose();
        _svc.Dispose();
        _desktop.Shutdown();
    }

    // ---- helpers ----

    private void Notify(string text) => _vm.Status = text;

    /// <summary>A failed operation: persistent, behind the bell, and the bell opens on the first one — a hidden
    /// badge is not a report. UI-thread only; use <see cref="PostError"/> from a pool task.</summary>
    private void NotifyError(string text)
    {
        _notifications.Raise(NotificationCenter.OperationError, () => text);
        _vm.IsNotificationsOpen = true;
    }

    /// <summary>As <see cref="NotifyError"/>, for a body running on the thread pool.</summary>
    private void PostError(Func<string> text)
        => Dispatcher.UIThread.Post(() =>
        {
            _notifications.Raise(NotificationCenter.OperationError, text);
            _vm.IsNotificationsOpen = true;
        });

    /// <summary>Progress from a body running on the thread pool (see <see cref="StartUpdate"/>): the string is
    /// BUILT on the UI thread (Loc may be swapped by a live language rebuild there) and applied there too, so the
    /// pool thread never touches <c>_vm</c> or the localization table. <c>_vm</c> is resolved at post time, so a
    /// rebuild between queueing and running picks up the fresh view-model.</summary>
    private void PostNotify(Func<string> text) => Dispatcher.UIThread.Post(() => _vm.Status = text());

    private static string Err(string? e) => e != null ? $": {e}" : string.Empty;
}
