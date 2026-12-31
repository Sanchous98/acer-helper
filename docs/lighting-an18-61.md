# Acer Nitro 18 (AN18-61) — RGB lighting behaviour & control (reverse-engineered)

For the independent Acer EC route, see [COL04 lighting protocol](col04-lighting.md).
It covers the receiver firmware, zone order, timing, reply matching and the
five tested flash indices. The earlier `A4` captures below concern the ENE HID route.

**Idle wake (2026-12-31):** the stock ENE keyboard report enables saved
parameters at `850B`. A COL04 paint that saves only `8490` can look correct
until the next keypress after timeout, then revert to Wave. See the
[controlled reset, register readbacks and COL04-only fix](col04-lighting.md#native-idle-recall-through-col04).

Reverse-engineered from NitroSense 5.1.392 (OpenRGB fork + `AcerECKeyboardController.dll` /
`AcerECLightbarController.dll` disassembly), API Monitor / Frida captures of the live stack, and
direct on-device HID/WMI/SMBIOS/ACPI probing. Goal: drive per-profile lighting from **AcerHelper**
standalone (no Acer services), cross-platform.

## Device

- Lighting MCU: **ENE / Darfon**, enumerates as HID `\\?\hid#enek5130#…` (I2C-HID; the path string is
  `enek5130`, *not* `vid_0cf2&pid_5130`). Single HID collection, **feature-report length = 11 bytes**.
- Two lighting **targets** on this one device (enumerated via report `0xA1` → reply `A1 02 65 21`):
  - `0x21` = **keyboard** (4 zones, zonemask `0x0F`)
  - `0x65` = **lightbar** (5 zones per `A3` caps `a3 65 01 05 01 1b`)

## HID protocol (all `HidD_SetFeature`, 11-byte feature reports)

| Report | Purpose |
|--------|---------|
| `A1` | list targets (reply: count + target ids). Init/handshake only. |
| `A2 [tgt]` | query/select target. Init/handshake only. |
| `A3 [tgt]` | get caps (zone count etc.). Init/handshake only. |
| `A4 …` | **set colour/mode — the runtime write.** |

**`A4` layout:** `A4 [target] [mode] [bri] [speed] [flag] c0 c1 c2 [zonemask] 00`
- colour byte order is **mode-dependent** (verified on-device):
  - **arbitrary-colour writes** (keyboard STATIC `A4 21 02`, lightbar `A4 65`) render the three bytes as
    **R, G, B** — a UI red (255,0,0) must go out `FF 00 00`; sending `00 00 FF` shows blue.
  - the **OPMODE profile-flash** (`A4 21 06`) is a separate firmware handler that recognises its palette in
    **B, G, R** (e.g. amber #C7AE00 → `00 AE C7`) and whitelists it. So the flash and the arbitrary-colour
    paths use *opposite* byte orders; `EneHidController.Send` emits R,G,B and `SetProfileFlash` emits B,G,R.
- fields are placed by the plugin at offsets read from the device's own HID report descriptor
  (`HidP_GetValueCaps`); on this unit the layout matches the table above and the report is padded to
  the descriptor length (11).

**Mode byte** (OpenRGB enum → wire byte, from the plugin's translation table):
- STATIC (enum 0x00) → wire **`0x02`**
- OPMODE (enum 0x22) → wire **`0x06`**   ← "operating mode" = the profile-switch flash
- Direct (enum 0xFF) → per-LED
The plugin treats the mode byte as opaque and writes brightness/colour identically for every mode.

## Two layers & who owns what

1. **STATIC (`A4 21 02`) — keyboard steady colour.** Accepts **arbitrary RGB**; holds standalone
   (verified: magenta set with no Acer services and held).
2. **OPMODE (`A4 21 06`) — GLOBAL operating-mode "flash".** One write on target `0x21` drives BOTH
   keyboard and lightbar. This is the ONLY channel that reaches the **lightbar** flash. (Writing to
   `0x65` for the flash does nothing — the lightbar follows the global `0x21` OPMODE.)
3. **Lightbar arbitrary steady colour** is only settable via `A4 65 …` applied **after** a profile
   switch (a short window), i.e. the delayed-write approach.

## OPMODE colour is a hard firmware WHITELIST (the per-profile palette)

`A4 …06…` only renders one of these 5 values; **any other RGB → firmware forces amber**:

| Profile | wire (BGR) | RGB |
|---------|-----------|-----|
| Quiet | `FF FF FF` | white |
| Eco | `10 DC 00` | green (0,220,16) |
| Balanced | `00 AE C7` | amber #C7AE00 (199,174,0) |
| Performance | `2E 09 C7` | red (199,9,46) |
| Turbo | `C7 00 FF` | purple (255,0,199) |

All 5 render regardless of the current profile; custom colours (magenta/cyan/orange) → amber.
**A custom (non-palette) flash colour is impossible.**

## Profile-switch flash & the per-profile palette (software-driven)

- Switching the performance profile (`SetGamingMiscSetting`, gmInput `0x0B | (profileByte<<8)`;
  Quiet 0x00, Balanced 0x01, Performance 0x04, Turbo 0x05, Eco 0x06) makes the EC default the OPMODE slot to
  **amber** on keyboard + lightbar. It also **wipes** any pre-switch `A4 21 06 <colour>`.
- The destination profile's palette colour is **NOT autonomous** — it is **software-driven**: NitroSense (and
  AcerHelper) send `A4 21 06 <destination profile's palette>` right after the switch, and *that* is what turns
  the flash into the profile's colour. With no software running, every switch just shows amber. (Verified: with
  the app not driving it, the lightbar stayed amber on every profile; sending the palette per profile changes
  it correctly.)
- So per-profile lightbar colour = re-send the profile's palette on each switch. Send it **immediately** after
  the switch, else the previous colour lingers for a beat and looks like a stray flash (AcerHelper does this in
  `AppController.ApplyFollowLighting`, called the instant the profile change is seen).
- The colour set is still a hard whitelist (§ *OPMODE colour is a hard firmware WHITELIST*): only the 5
  per-profile palette colours render — a custom (non-palette) flash colour is impossible. The whitelist is
  firmware; the *timing and which palette colour* are software. So the residual amber flicker during the switch
  transition can be minimised but not fully removed (NitroSense has the same brief transition).

## Effects: which honour a chosen colour

Only **Static** (`A4 21 02`) paints an arbitrary chosen colour. **Breathing** (`A4 04`) and every other animated
effect **cycle the firmware's own built-in palette and ignore the colour bytes** — there is no single-colour
breathing on this controller. Verified on AN18-61: mode `0x04` cycles regardless of the colour bytes, regardless
of byte[5] (`0x01` vs `0x02`), and even after pre-seeding the zone colour with a Static write and then switching
to Breathing. So in `RgbEffects` only Static is `hasColor:true`; Breathing/Neon/Wave/… are `hasColor:false` (the
UI shows no colour picker for them).

## Where the palette lives

The whitelist is enforced **inside the ENE controller firmware** (the reject/accept happens when the
controller receives the `A4` report — no BIOS/OS code runs at that instant, and the controller cannot
read BIOS tables). The initial palette search did not find it in these sources:
- SMBIOS incl. OEM **type 172** (the table the lightbar driver actually reads — contains only
  capability bytes: `0E=05` lightbar zones, `05=0F` keyboard zones, type/flags — no colours).
- ACPI **DSDT** (40 KB) and all readable ACPI tables (FACP/APIC/UEFI/SDEV/PCCT/… + one SSDT).
- Not in the controller/service binaries or the NitroSense Electron `app.asar` (0 hits).

The signed BIOS 1.53 update image also bundles two ENE firmware images. Both
contain the BGR input palette at relative offset `3979` and a separate display
table at `398B`. See [the receiver analysis](col04-lighting.md#profile-flash).

## NitroSense specifics (this model)

- OEM per-model config `…\WindowsApps\ULICTekInc.NitroSenseforNotebook_*\app\win32\Nitro\Nitro AN18-61.json`
  declares `Lighting:{keyboard:true, lightbar:false, logo:false, lightbar_rear:false}`.
- That gates only the **lightbar-target (`A4 65`)** path — so there's no lightbar UI and no `A4 65` writes.
  But NitroSense STILL sends the **global** operating-mode flash `A4 21 06 <profile palette>` (keyboard target)
  on each switch, and that paints the lightbar too. So NitroSense's per-profile lightbar colour is
  software-driven via the global OPMODE write, not an autonomous EC effect.

## What AcerHelper can do (standalone, Windows HID / Linux EC COL04)

> On Linux the Nitro AN18-61 drives lighting through the Acer EC's COL04 collection; see
> [COL04 lighting protocol](col04-lighting.md). The ENE HID path described in this section is what Windows
> uses (and keeps as its fallback for other configurations); the old Linux ENE HID transport was removed.

Governed by a single vendor-scoped flag, "Lightbar follows performance profile" (stored under the backend key
`acer.lightbarFollowsProfile` in the neutral `Settings.DeviceSettings` bag; surfaced via `IRgbDevice.ProfileFollowKey`):

- **Keyboard:** always a user zone — any per-profile custom colour via `A4 21 02 64 00 01 B G R 0F 00` (STATIC).
- **Lightbar, follows-profile ON (default):** shows the destination profile's **palette** colour, sent as the
  global `A4 21 06 <palette>` re-applied immediately on each switch (exactly what NitroSense does). Limited to
  the 5 palette colours; no lightbar tab (colour is the profile's, not user-chosen).
- **Lightbar, follows-profile OFF:** a user zone — custom colour/effects via `A4 65 …` applied after the switch
  (arbitrary colour, but with the palette flash before it and less certain timing).
- **The switch transition flash can be minimised (send the palette immediately) but not fully removed** — the
  EC defaults the slot to amber on every switch; NitroSense has the same brief transition.

Implementation: `AppController.ApplyFollowLighting` sends `IRgbDevice.SetProfileFlash(<the profile's flash
colour>)` then re-applies the per-zone colours, called the instant a profile change is seen (+ a couple of safety
re-applies). The colour is looked up per profile from the backend's own table since 2026-09-22
(`LaptopService.FlashColorOf`, `ProfileTraits`) — it used to be a field on `PerformanceProfile`, which no longer
carries it or the profile's class.
Sleep/hibernate clears the EC's RGB state, so the same re-apply runs on wake too (`ResumeWatcher` →
`AppController.ReapplyLighting`; Windows `SystemEvents.PowerModeChanged`/`Resume`, more retries as the
HID/EC can be slow to wake). The keyboard-brightness read-back (`GetGamingKBBacklight`) is unreliable:
after an OPMODE flash it reports 0 while the keyboard is lit. A read is used in exactly one place — the
out-of-band Fn-key event (`LightViewModel.AdoptFromHardware` → `AdoptBrightness`), where it is an author of
intent like the slider is. Everywhere else the app's STORED value is authoritative: a CONFIGURED zone's
brightness is neither read at construction nor overridden by a read (docs/state-and-events.md — a read is not
an author of intent), and the read only seeds an UNCONFIGURED zone (a fresh install), which applies nothing.
The old construction path let the register win, which is why a zone stored at 100 could show a slider at 0 and
drive the keyboard dark, and why a profile switch appeared to apply the wrong saved look.

### A genuine Fn dim to 0, and the flash's spurious 0 (2026-09-29)

The register lying is a real hazard on a Fn-key read, but the guard must not confuse it with the user's own
action. The owner's report: **dimming the keyboard with the Fn brightness key stopped the slider at 25% and it
never reached 0.** The mechanism was that the refusal keyed on a STATIC capability predicate,
`profileFlashPossible = () => followZones.Count > 0 && FollowsProfile` — "this machine's register CAN lie".
That is permanently TRUE on the AN18-61 (it has a lightbar that follows the profile), so it refused EVERY
read-back 0 with `Brightness > 0`, including a genuine monotonic Fn dim `100 → 75 → 50 → 25 → 0` (each step is
a real read of the new level, and 0 is the final real step). The capability answers the wrong question: the
OPMODE flash zeroes the register only **at the switch**, in a short window — it is not a property of the device.

The discriminator is the flash **EVENT**, not the capability. `LightingCoordinator.Paint` calls
`LightingViewModel.NoteProfileFlash()` **immediately before** it sends the palette, arming a suspicion on every
panel, and `LightViewModel.AdoptBrightness` refuses a read-back `0` over a lit keyboard **only while that
suspicion is fresh** (a 5 s window, `FlashSuspectSeconds`; the same "short window" the coordinator already uses
for `PendingTimeoutSeconds`/`WakeTailSeconds`). A **non-zero read clears it early**, because the register only
lies at the switch and the first real Fn step proves it live again. So:

- a **monotonic Fn dim to 0** (no palette sent) lands at 0 — slider and stored value;
- a **profile-switch flash's 0** (over a lit keyboard, inside the window) is refused — the app keeps its stored
  brightness and does **not** persist the lie;
- a **later genuine dim to 0 after a flash** lands once the window has passed (or as soon as any non-zero read
  clears the suspicion), so the decrease control is never dead.

The guard is NOT deleted: the spurious-0 protection the flash needs is kept, only its trigger moved from a
permanent device fact to the event that can actually produce the lie. Pinned in `LightingAdoptionTests` (the Fn
dim table, the refused in-window 0, the window expiry, the early clear) and, for the arming order, by the source
guard `TheFlashArmsTheSpuriousZeroSuspicion_BeforeThePaletteLands` in `LightingReapplyFlashTests`.

### The Fn change is adopted even when the drawer is shut (2026-10-22)

The guard above is about WHICH read may be adopted. This is about WHETHER the read happens at all — and the
owner's report: **«меняю яркость с клавиатуры, затем переключаюсь на вкладку "Подсветка" и она
восстанавливается»**. The level was changed with the Fn key while the Lighting drawer was closed; the app
adopted such a change only while that drawer was on screen, so the app's stored value stayed stale and the next
re-apply (the drawer opening, which pushes the app's value — the doubt moment reads nothing, because a
CONFIGURED zone's stored value is the source of truth) sent the stale level back over the user's change.

The app's own rule — **«ввод вне UI (Fn, hotkey) → принять прочитанное как новое намерение, сохранить»** —
carries no visibility condition, so the gate was the deviation. What it was really for is the read's COST: the
read is a WMI transaction behind the global WMI lock, and the event that asks for it fires on every keypress
(the raw-input port reports any input). The cost is now bounded where it belongs — the **re-reads of a burst**
wait out `AdoptReadIntervalMs` inside the panel's own read loop, while a **fresh request** (the user's own key)
reads at once. Bounded cost, not a dropped intent.

Colour order on the wire is mode-dependent — **R,G,B** for arbitrary-colour writes (keyboard STATIC, lightbar),
**B,G,R** for the OPMODE profile-flash whitelist (see the `A4` layout note above). This is the Windows ENE
path; Linux no longer sends `A4` writes and uses COL04 on the Acer EC instead.

## Clamshell keep-awake: blank the backlight while the lid is shut

When "Stay awake when lid closed" (clamshell) is enabled the machine stays on with the lid shut, but the
keyboard/lightbar are then hidden — pointless light + heat. So while clamshell is enabled the app blanks the
backlight on lid-close and restores it on lid-open. `LidWatcher` (Windows: a hidden top-level window +
`RegisterPowerSettingNotification(GUID_LIDSWITCH_STATE_CHANGE)`; a message-only `HWND_MESSAGE` window does **not**
receive `WM_POWERBROADCAST`, hence a real window) raises open/closed; `AppController.OnLidChanged` (gated on
`Clamshell.Enabled`) calls `IRgbDevice.Blank()` on close and `ReapplyLighting()` on open. `Blank()` darkens the
keyboard with a STATIC write at brightness 0 (the STATIC path honours the brightness byte — unlike the OPMODE
flash, which merely zeroes the WMI read-back register while the keyboard stays lit) and the lightbar with a black
STATIC colour (`A4 65`, since the lightbar ignores the brightness byte). It writes hardware only — the stored
per-zone state is untouched, so lid-open restores the exact previous look. When clamshell is off a lid-close just
sleeps the machine, so the lid handler no-ops and the normal resume re-apply handles the wake. Linux is a no-op
(clamshell keep-awake itself is unsupported there — see `Clamshell.Linux.cs`).

### Why the lid watcher creates a real (hidden) window

`RegisterPowerSettingNotification(GUID_LIDSWITCH_STATE_CHANGE)` delivers a `WM_POWERBROADCAST` /
`PBT_POWERSETTINGCHANGE` to the registered window whenever the lid opens or closes — **and it fires even when the
lid-close power action is "do nothing"** (clamshell keep-awake), which is exactly the case we care about.

The notification is delivered **targeted** to the registered `HWND`, not via the legacy top-level power
broadcast — so it would *very likely* reach a message-only (`HWND_MESSAGE`) window too. But Windows only
**documents and guarantees** `WM_POWERBROADCAST` delivery to **top-level** windows; targeted delivery to
message-only ones is not documented. So the watcher **defensively creates an ordinary top-level window that is
never shown**:

- a top-level window receives **both** the broadcast and the targeted notification — a strict superset of a
  message-only window's behaviour;
- `WS_EX_TOOLWINDOW` keeps it out of the taskbar and Alt-Tab;
- it is created on the **UI thread** so Avalonia's Win32 message loop dispatches its messages.

The notification's `Data` is a DWORD: `0` = lid closed, `1` = lid open.

## The re-apply regime: ticks, the double blink, and the self-heal

A profile switch does two things to the lighting at once: it makes the firmware repaint the **palette flash**
across keyboard + lightbar, which clobbers the per-zone colours, and (on a contended HID-over-I2C bus) the app's
own first apply can land **corrupted** — the *"half green / half orange"* or amber-fallback failure. So a kick
schedules a **bounded burst of re-applies**, not one.

- **`ReapplyTicks = 8`** at the **400 ms** interval ≈ **3 s** of retries. Two jobs: (1) restore the per-zone
  colours the firmware's own palette repaint clobbers, and (2) **self-heal** a corrupted apply — each retry is a
  fresh chance to hit a clean bus window, and **once one lands it sticks** (the device is last-write-wins; the
  idle state isn't re-corrupted). Bounded on purpose: if the bus is corrupting **constantly** (no clean window)
  this retries for ~3 s and stops, rather than flickering forever. Re-asserting an already-correct colour is
  **visually silent** — the firmware re-latches the same value.
- **The burst never re-sends the palette.** The palette flash is a **global** write that briefly repaints the
  whole keyboard with the palette colour before the per-zone paint overrides it — one visible blink of keyboard
  **and** lightbar. Every path that wants the palette sends it **ONCE**, at the action instant (a restore paints
  at startup/resume/lid-open; the follows-profile flip paints on the flip; an out-of-band profile change paints
  from the pass). A burst tick re-asserts only the per-zone colours, which is silent when already correct. An
  earlier shape re-sent the palette on the first couple of ticks, which turned **every** restore and the
  follows-profile flip into **two** blinks — the second write landing 400 ms after the first. The rule is one
  flash per action; the per-zone self-heal is the safety net the burst keeps.
- **The follows-profile lightbar is NOT written at all.** It has **no per-zone panel** (the firmware owns it), and
  the ONE channel that reaches it is the global OPMODE write — so its colour is re-asserted by re-sending the
  palette, and never by writing the zone. The alternative was tried and reverted (0.39.1–0.39.4): a direct zone
  write (`A4 65` STATIC, the arbitrary-colour path) is a **different firmware path**, and it renders a
  **slightly different shade** of the same RGB — the owner saw the lightbar change colour the moment a profile
  was switched — and it **disturbs the EC's brightness state**, which is the brightness regression that shipped
  with it. `IRgbDevice` therefore has **no member that could write a follows-profile zone**, and the app never
  writes one in a loop either (the 0.39.4 five-second "keeper" is gone). A zone the firmware paints per profile is
  the firmware's to keep: `RgbZone.CanFollowProfile` says so, and the code now matches it.
- **A WAKE IS AN EVENT, AND IT SENDS THE PALETTE ONCE.** The owner's recurrence was the post-sleep state: the
  mode was **Eco** but the lightbar was **amber** (the firmware's default for its operating-mode slot) until the
  next profile switch. Two reasons the wake's own write did not fix it: the resume event does not always arrive
  (a Modern-Standby session), and a palette write that lands **before** the EC has finished re-initialising that
  slot is repainted by the firmware. So the wake is detected **twice over** — by the OS (`ResumeWatcher`) **and by
  the app's own poll** (`PollSchedule.WakeGap`: a pool timer does not fire while the machine sleeps, so a tick that
  arrives far later than the 3 s period IS the evidence of a wake) — and the two are coalesced into one action.
  That action re-applies the **zones** at once (the keyboard's colours and its **saved brightness** come back
  immediately) and sends the **palette once, after the EC has settled** (`WakePaletteDelay`, 5 s) — one action, one
  flash, and the lightbar's colour is the firmware's own rendering of the profile's palette.

### Why applying on the switch instant matters (the double blink)

Applying used to **wait for the refresh pass to discover the change by polling**. That produced a **double
blink**: the firmware flashes the new palette the instant the profile byte is written, and the app's own palette
write then landed **~750 ms later** as a second, separate flash cycle. Painting at the switch instant puts both
writes in the same moment so they **coincide into one** — and the burst kicked there deliberately carries **no**
further palette re-sends, only the per-zone self-heal.

### The switch instant rebinds to the LANDED mode (the stored-zero that stayed lit)

The switch instant is only correct if the paint that follows the palette flash carries the **target** mode's
stored zones. `OnProfileApplied` fires in the same instant as the port write, when the refresh poll has **not**
read the new mode's door yet — so the lighting section (`LightingViewModel`) is still bound to the **previous**
mode. The original shape repainted the section's cached `_lights` (`LightingViewModel.Repaint`), which are the
mode being LEFT, so the per-zone write that followed the flash carried the **old** brightness and the
palette-free burst kept re-asserting it. The owner's report «сейчас у меня Эко режим сохранил яркость подсветки
на нуле, но при смене профиля подсветка горит» is exactly this: the target profile (Eco) was saved at keyboard
brightness **0**, but switching to it left the keyboard **lit**, because the write after the flash sent the
previous mode's brightness and the stored 0 only reached the port a poll later — if at all.

The fix is to **rebind** rather than repaint: `OnProfileApplied` resolves the landed profile's own door
(`LaptopService.LightsForCurrentMode(applied)` — the overload that takes an already-read profile, so it costs no
EC read) and paints through it, so the sequence is **flash (palette) → zone repaint at the TARGET profile's
stored brightness** (0 → dark), and the burst that follows keeps the target's values instead of the old mode's.
The follow-up `OnStateChanged` pass that finally reports the same profile is still consumed by the `_pendingId`
claim (it clears the claim and rebinds to the same door, idempotently), and a stale pass describing the previous
profile is still dropped — so there is still exactly **one palette flash per action**. The announcer's UI-thread
marshaller is an injected delegate (`uiPost`) so a test can drive the whole path synchronously; the app passes
`Dispatcher.UIThread` (inline on the UI thread, posted from the pool).

### The burst must not clobber a brightness edit in flight (the slider that would not persist)

The owner's other report — «настройки яркости не пишутся»: moving the keyboard-zone brightness slider did not
persist, while the profile-switch memory did. A live watch of `settings.json` while switching profiles and
dragging the slider to 0 showed the source slot changing but **no `LightPresets` brightness ever**:

```
19:32:49 OnAc=1/False k0=100 k1=100 k4=100 k6=100   (Balanced; k1 should have become 0)
```

The mechanism is a **race the burst wins**, and it is NOT the read. A slider move only arms a **120 ms
debounce** (`LightViewModel.Schedule`); the value is applied and saved on the tick (`ApplyDebounced →
ApplyNow + SaveState`), and `LightingViewModel._lights[zone]` is updated only then (`Store`). The post-switch
re-apply burst (`LightingCoordinator.ReapplyTick`) runs every 400 ms for ~3 s after every switch, and the owner
was switching profiles right before editing — so a burst tick landed inside the 120 ms window. The old
`Repaint` called `LightViewModel.Rebind(_lights[panel.Title])` — the **last committed** value — which overwrote
the user's 0 on the slider and set `_loading = true`, which suppressed the edit's own `Schedule()`. The pending
tick then applied and **persisted the stale 100**: the 0 was reverted before it was ever written. `Repaint`'s
old comment ("reads nothing, so the burst is safe to run mid-edit") was false for exactly this case: it does not
*read* the graph, but it *rebinds* from the section's own copy, which is behind the user.

The fix is the same guard the read path already keeps (`AdoptBrightness`: "the hardware read raced ahead of the
apply"), moved onto the re-apply path. `LightViewModel.Repaint(state)`:

- **edit pending** (`_debounce.IsRunning`) → re-apply the panel's OWN current values (`ApplyNow`) and **leave the
  controls alone**; the pending tick applies and saves the user's value, so the burst can no longer revert it;
- **nothing pending** → `Rebind(state)` exactly as before, which re-applies a committed/adopted value and keeps
  the "a mode's first sight of a zone becomes configured" rule.

The distinction between "adopt the target mode" and "do not touch the pending edit" is made by the **call**, not
guessed from the values: a genuine mode change is `LightingViewModel.Reload` → `LightViewModel.Rebind`, which
**still adopts** the target's stored values even with an edit in flight (a mode change is a new intent), and
`Rebind` now stops the superseded debounce so the old edit cannot tick later and save its stale capture over the
target. Repaint is only ever the SAME-mode re-apply. Pinned in `LightingInFlightEditTests` (the repro plus the
mode-change differential).

### The two remaining double blinks, and how they are closed

The switch instant fixed profile switches; two paths still blinked twice, each by a different mechanism:

- **Resume.** The wake sends the palette once (after the EC has settled — see the re-apply regime above). The
  refresh pass that follows the wake re-reads the same profile and **reports it changed** — a second palette send
  ~1 s later. A pass within the wake window that carries the **same** palette the wake just painted is the wake's
  **tail**, not a second action: it binds the mode's zones and sends no palette
  (`LightingCoordinator.IsWakeTail`). A pass carrying a **different** palette is a genuine out-of-band restore and
  keeps its one flash.
- **Lightbar mode switch (the follows-profile toggle).** The flip painted the palette and then kicked a burst
  that re-sent it on its first ticks — the same second blink, 400 ms later. With the burst palette-free the flip
  is a single palette send.

### The one switch use case (the 2–3× flash)

The owner's later report — the palette flashing **2–3×** during a guided undervolt sweep and on resume — was a
third instance of the same class, with a structural cause rather than a second timing bug. The sweep temporarily
forced a performance profile for the run and restored it afterwards. It did the port write with a **private**
transient method (`LaptopService.ApplyProfileTransient`) that bypassed `LightingCoordinator.OnProfileApplied` —
the call that records `_pendingId` so the ~1 s refresh poll does not repaint the palette the firmware has already
flashed. So the sweep flashed the palette on the force, the poll repainted it (~1 s later), the restore flashed
it again, and a manual Turbo on top made three.

The port write and the lighting claim were **two separate steps the sweep could take only one of**. The fix makes
them one indivisible action: `Application/ProfileSwitch.cs` (`SwitchProfile`) now owns **both**, and every profile
switch routes through it — `ApplyProfile`, `SetTurbo`, `TogglePerformance` and the (since-removed) sweep's
force/restore alike.
The announcement is a second Application contract, `IProfileAnnouncer`, implemented by `LightingCoordinator`
(which marshals to the UI thread, since a background switch can run off it); the profile target is `IProfileTarget`,
implemented
by `LaptopService`. Because the use case owns both halves, there is no path by which a switch can write the port
and skip the claim. **2026-10-07: the guided sweep was removed outright** (it could not reliably find a stable
voltage), and with it the transient force/restore — but `SwitchProfile` remains the one door for every profile
write, so the property it protects (one write → one announcement) still holds for the paths that are left.

### The power-source change on resume (the old-profile-then-new-profile flash)

The owner's next report — **on resume from sleep, if the power source changed, the palette flashes twice: once
for the old power profile, once for the new** — was the same class again, on the last port write that still
bypassed the switch use case: the per-source restore (`LaptopService.ApplyStoredMode`), reached from
`SyncPowerSource` on any AC↔battery/USB-C change **and** from the power-source row. It had two independent
faults, and both are needed to explain the two flashes:

- **The intermediate base write.** Restoring a source whose remembered mode was **Turbo over a base** did
  `pp.Set(base)` and then `pp.Set(turbo)` as two unconditional port writes. Each Acer `Set` makes the firmware
  re-flash the palette, so the machine visibly **dropped out of Turbo and back** — the first ("old profile")
  flash, then the target's. The base under Turbo is **slot bookkeeping** (`BaseProfile` reads it to know what
  Turbo sits over); it is not a precondition the EC needs, because `AcerDevice.Windows.SetProfile` writes the
  Turbo byte directly (`SetGamingMiscSetting` selector `0x0B` with the byte, plus the EC envelope). So there was
  never a platform reason for the base write at all, and it is **removed** rather than coalesced — one write, one
  repaint, the target's.
- **The unannounced write.** Neither `pp.Set` went through `SwitchProfile`, so nothing recorded the light claim
  (`_pendingId`) and the ~1 s refresh pass repainted the palette the firmware had already flashed — the same
  second-blink mechanism already closed for picks and the sweep.

The restore now goes **through the switch use case as a TRANSIENT** (`ProfileSwitch.Run(profile, transient:
true)`): the port write and the announcement are one action, so the landing is announced (the app paints once, at
the switch instant) and the stale pass is suppressed — while `transient` keeps it from re-remembering the mode
(the slot already holds it; `SetSourceProfile` is the door that remembers a choice). The "already in that profile
→ do nothing" guard is kept, so a same-mode source change stays flash-free.

The **wake** is where the owner saw it, and `LightingCoordinator.OnWake` is part of the fix: sleep suspends the
polling, so the source may have moved over the sleep and the refresh pass would only discover it a poll later.
`OnWake` therefore **re-syncs the power source first** (through the same `SyncPowerSource` → `ApplyStoredMode`
use cases the refresh pass uses), **off the UI thread** (the restore may write the EC, which can stall right after
wake). When that restore announces a landing, `OnProfileApplied` has already painted the **new** palette and set
`_pendingId`, so the wake's own paint carries **only the per-zone colours** — no cached **old** palette is sent
over the profile the restore just painted. When the source did not change, the restore writes nothing, nothing is
announced, and the wake's own palette goes out on its own schedule, once, after the EC has settled. The wake-tail
suppression (`IsWakeTail`) that coalesces the refresh pass after a wake is unchanged. One palette repaint per wake,
whichever way the source went.

### Repeated commands to the SAME target are deduplicated at the write seam (the plug-in-then-pick flash)

The owner's next report — «подключил зарядку и быстро поменял на turbo режим и подсветка моргнула дважды. Было бы
неплохо иметь дедупликацию команд» — was a different mechanism from the four above: the palette was not flashed
by the poll, but by a **second local write of the same target**. Plugging in the charger triggers the per-source
restore, which may already switch to the remembered Turbo; a rapid manual pick of Turbo then re-sends the SAME
profile. The only dedup that existed was the "already in that profile" guard in `LaptopService.ApplyStoredMode`,
which reads the **port** — and between two local writes the ~1 s battery / 3 s full refresh pass has not caught up,
so the port still reports the old profile (the "stale read" the `_pendingId` claim already suppresses on the
*lighting* side, but which the *write* path never had a record for). Each Acer profile `Set` makes the firmware
repaint the palette, so two switches to the same target produced two flashes for one intended state.

The fix is at the profile-write seam, `Application/ProfileSwitch.cs`: `SwitchProfile.Run` records the profile it
**last WROTE** (`_lastApplied`, keyed on the resolved id the port returned) and coalesces a second switch to that
same target within **`CoalesceWindowSeconds = 5` s** — the port is not written again and **nothing is announced**,
so the palette flashes once; the caller still gets the already-applied profile as a **success** ("already in it"),
never an error. 5 s is the poll latency the local writes outrun (~3 s full pass), and it is deliberately the same
number the coordinator already uses for `WakeTailSeconds`/`PendingTimeoutSeconds`, so the write seam and the
light-claim seam agree on what "a short window" is; it is short enough that a deliberate later re-switch still
writes. The record is made **when the write is taken**, never on a read.

**The rule cannot swallow a needed write.** It is keyed on the target: a switch to a DIFFERENT profile always
writes, which is what keeps the sweep's force/restore — two different targets — intact, and a same-target restore
was already a port-guard no-op before this. An absent port stays a value (the capability gate answers before the
dedup is consulted) and a present port's refusal still throws. It covers every writer — user pick, tray, hotkey,
the Turbo switch, the sweep's transient force/restore and the per-source restore — because they all route through
the one `SwitchProfile` use case. The regression timeline (restore-to-Turbo then an immediate manual Turbo pick:
TWO `Set` calls / two flashes before, ONE after) is pinned in `ProfileWriteDedupTests`.

## How the app drives the ENE controller — implementation notes

`EneHidController` is the ENE `A4` packet codec plus the zone model. It is the **same controller OpenRGB
drives**: `VID 0x0CF2` / `PID 0x5130`, **11-byte feature reports, report id `0xA4`**.

- **Windows**: HidSharp (Win32 HID API); still the fallback for configurations other than the AN18-61 with
  the COL04 firmware.
- **Linux**: the ENE HID transport was **removed**. The Nitro AN18-61 uses COL04 on the Acer EC instead (the
  ENE controller stops accepting keyboard writes when a device is attached to the first USB-C port); see
  [COL04 lighting protocol](col04-lighting.md).

Regions are exposed as `RgbZone` bricks: `"Keyboard"` (multi sub-zone) and, on models that have it, `"Lightbar"`.
**Keyboard brightness read-back is not on this HID interface** — it is the gaming WMI's job (Windows only) — so
that reader is **injected by `AcerDevice`** on the ENE path. The stream is opened lazily; the class is
`IDisposable`.

Constants worth knowing (they are the wire, and the zone masks are per-target):

```
ReportId 0xA4   TgtKeyboard 0x21   TgtLightbar 0x65   OpMode 0x06
FlagStatic 0x01   FlagEffect 0x02   FullBright 0x64
keyboard zones 4 (mask 0x0F = all)     lightbar zones 5 (mask 0x1F = all)
```

### Report byte 5 is the effect DIRECTION

For a **directional** effect (e.g. Wave) it is the user's choice (`1`/`2`). Otherwise it is the **mode default
the firmware expects**: `0x02` for animated effects, `0x01` for static.

### The lightbar ignores the brightness byte

Unlike the keyboard, the lightbar does **not** honour the HID brightness byte. Brightness is therefore emulated
by **scaling the colour** and sending at full brightness (`0x64`). That works for colour modes; self-cycling
effects generate their own colours and are unaffected.

### `Blank()` while the lid is shut

The keyboard honours the brightness byte, so a STATIC write at **brightness 0** darkens it. The lightbar ignores
that byte, so it is darkened with a **black STATIC colour** instead. A **follows-profile** lightbar (which has no
lamp/panel of its own) is included too — its palette is repainted from the profile flash on the restore.
`Blank()` writes hardware only; **stored state is untouched**, so lid-open restores the exact previous look.

### `SetProfileFlash()` does not route through `Send()`

The performance-profile "operating mode" flash is a **global** write (keyboard target `0x21`, mode `0x06`) that
paints **both** the keyboard and the lightbar at once. Unlike the arbitrary-colour paths — which the firmware
renders **R,G,B** — the OPMODE handler recognises its per-profile palette in **B,G,R** and whitelists it; anything
else reverts to amber. So this path emits the palette colour in B,G,R **directly**, reproducing byte-for-byte what
NitroSense sends, and **is not routed through `Send()`** (which applies the R,G,B arbitrary order).

### Serialised background writer, and the 10 ms pacing

Every feature report is enqueued and written by **one long-lived worker thread**, never the caller's (UI) thread.
`WriteFeature` (the per-OS transport) is a **synchronous, no-timeout** HID write that can block hard on a contended
HID-over-I2C bus; off the UI thread that stall freezes only the worker, so the app stays responsive. **Doing it on
the UI thread froze the whole app until the bus freed** (observed when a monitor was unplugged).

- `SetFeature` is **fire-and-forget**: it only enqueues.
- Writes **coalesce by region** so a stalled worker can't accumulate — and won't *replay* — a flood of stale
  writes: when the bus frees it applies just the **latest state per region**. A superseded same-region write is
  **moved to the tail** rather than dropped in place. (There is a hard cap of 32 pending as a backstop only;
  coalescing keeps it to a handful.)
- A **single in-flight write** is also the de-facto circuit breaker — the worker cannot issue a second write while
  one blocks — which keeps the app's bus contention minimal.

**Pacing: `PacingMs = 10`** between consecutive feature reports, on the worker only (it can never stall the UI
thread). A full keyboard apply is several back-to-back reports (profile-flash + per-zone paints + lightbar). On a
HID-over-I2C bus that an externally-booted display is contending, a **tight burst tends to land some reports
corrupted** (amber fallback) and others clean — the *"half green / half orange"* failure. Spacing the reports
**decorrelates** them so they don't all fall inside one contention window.

Be honest about what that buys: pacing **cannot phase-lock** to the display's traffic, it only randomises phase —
so it **reduces the odds of a fully corrupt apply rather than guaranteeing a clean one**. `5 reports × 10 ms`
stays well under the **~120 ms** apply debounce, so a normal apply is still visually instant. `0` disables it.

This gate is **pacing and coalescing, not serialisation**, and must not be merged into the WMI EC gate (see
`docs/wmi-interop.md` and the constraints in `docs/open-decisions.md`).

### A controller that is not answering is REPORTED, never removed (2026-11-15)

The constructor of `EneHidController` used to open the transport and **return early on failure** — no zones, so
`AcerDevice.WireRgb` adopted no lighting, so `AppController.BuildUi` built no `LightingViewModel`. The lighting
page then **did not exist** for the whole session. It surfaced as the owner's «пропал экран Подсветки вообще»,
after the ENE was left wedged by a failed firmware handshake (its ACPI parent `ACPI\ENEK5130` in Code 10 with
`STATUS_DEVICE_POWER_FAILURE` = `0xC000009E`: the HID descriptor request could not power the device up). Nothing
in the app was broken — but nothing in the app could be seen either, and only a restart would re-probe.

The rule now:

- **The zones come from the MODEL, not from the probe.** A machine that has a lit keyboard still has one when
  the controller is dead. The section is built, shows the user's stored values, and is bounded by the same rules
  as always.
- **The probe is recorded, not obeyed.** `Reachable` starts as the construction probe's answer and is corrected
  by USE: the writer thread stores the outcome of every write (`_reachable = WriteFeature(report)`), so a
  controller that comes back is noticed by the next write and one that dies starts reporting itself.
- **The writer re-opens the device.** The Windows transport re-enumerates when `_device` is null, at most once
  per `ProbeBackoffMs = 5 s` — the recovery path that makes an app restart unnecessary. (Linux no longer uses
  this ENE transport; its COL04 session re-opens the EC node per operation.)
- **The section says so.** `LightingViewModel.ControllerUnavailable` (refreshed each pass by
  `MainViewModel.SyncLightingController`, no hardware read) warns that RGB is unavailable until a HID write lands.

On Windows AN18-61 with a USB-C monitor attached and ENEK5130 in Code 10, `SetGamingKBBacklight`
still accepted a brightness change (100 → 70 → 100 confirmed via `GetGamingKBBacklight`).
After a failed keyboard paint, the writer copies the 15-byte EC state into a 16-byte command,
changes brightness at offset 2 and sets the apply flag at offset 9. It skips unchanged levels,
profile flashes and lightbar writes. This covers brightness only; a HID call that never returns
also prevents the worker from reaching the fallback.

**Recovery on AN18-61 (Windows, 2026-12-27).** With the Samsung C34H89x on the affected
USB-C port, `HidD_SetFeature` returned Win32 121, then 22; the HID collection disappeared
and the I²C device failed to start (Code 10). Enabling UCSI and switching to the internal
display did not resolve this. With the cable removed from that port, restarting just the
failed ENEK5130 node restored HID writes twice. From an elevated PowerShell in the repo:
`powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\tools\restore-ene.ps1`.
Reapply the desired colour in AcerHelper afterwards. Reconnecting to the affected port
can trigger the same failure. The second port works according to the owner.

### ACPI evidence for the port-specific failure (AN18-61, BIOS 1.53, EC 1.08)

Windows exposed the DSDT and 35 SSDTs under `HKLM\HARDWARE\ACPI`. Enumerate every
binary value under `DSDT` and `SSD*`, including both revisions under `SSDT`. The SSDT
count matched `EnumSystemFirmwareTables`; all 36 lengths and checksums passed.
ACPICA iASL 20230628 disassembled them individually. Loading all tables with `-da`
ran into duplicate names, so the DSDT and relevant SSDTs were also checked using
`-e` with the other tables as external definitions. No ACPI method was executed.

- DSDT `\_SB.I2CB.HDL0` is ENEK5130, 7-bit address `0x50`, 400 kHz, HID
  descriptor register 1, active-low interrupt on GPIO `0x55`. It is the only
  declared I²C client on `I2CB` and the only PnP child of `ACPI\AMDI0010\1`.
  Its `_STA` always returns `0x0F`; `_PS0` and `_PS3` are empty. Its `_DSM`
  reports the HID descriptor location. There is no ENE-specific `_RST` here.
- `I2CB.RSET` calls `SRAD(I2A1, 0xC8)` for the AMD host controller. The controller
  also has conditional D0/D3 transitions via `DSAD`. Neither establishes a way
  to power-cycle ENE. Do not invoke these behind the Windows driver's back.
- The Samsung USB hub appeared at `\_SB.PCI0.GPPC.XHC4.RHUB.PRT1` during failure.
  Windows has also seen it on `XHC3.RHUB.PRT1`. Their `_UPC` methods pass different
  capabilities to `M602` (zero on XHC4; `0x3D` with a conditional bit clear on
  XHC3). This identifies the USB path only, not the routing of DisplayPort AUX.
- SSDX `UBTC._DEP` names `PCI0.LPC0.EC0`. EC query `_QC5` calls `UBTC.QUCM`
  and notifies UCSI. SSD5 maps the Acer gaming WMI GUID to `WMBH`; methods
  `0x06/07` and `0x14/15` forward to `WSMI`. A successful response does not
  verify that a physical RGB write reached ENE.
- SSDH contains generic I²C routines (`M4E0` and helpers) with a controller
  entry matching I2CB. No USB-C call to that bus was established. ACPI cannot
  establish the board wiring or what the EC and SMI firmware do internally.
  The timeouts establish a transport failure; saturation, shared pins and an
  address collision with a display remain unproven.

**Same-port comparison, Windows ETW (`Microsoft-Windows-SPB-HIDI2C`).** With
the Samsung C34H89x on XHC4/PRT1, restarting the failed ENE node produced event
1003 (`0xC00000B5`, I/O timeout) after about 10 seconds. After replacing the
monitor with a OnePlus 13 enumerated on that same port, the old Code 10 persisted
until restart. The restart then took 73 ms, event 1000 reported success, and
the HID collection returned. A subsequent `SetFeature` of the saved green
keyboard colour failed with the phone still connected. The HID child was
absent on the next check even though the parent briefly reported OK.

**Clean repeat without the monitor.** With XHC4 free, restarting ENE restored
two successful green writes (first: 6 ms). After the OnePlus 13 enumerated
on XHC4/PRT1 at 20:45:15, the same write at 20:45:19.823 failed after 1034 ms.
Both PnP nodes still showed OK immediately afterwards. This reproduces the
write failure without a display. The short trace did not capture event 1003
for this write; its duration alone does not establish the underlying bus error.

**Empty USB-C to USB-A adapter on the affected port.** Windows listed only the
XHC4 root hub. After ENE re-enumerated successfully, the green write failed in
1026 ms. With the adapter removed, the same write succeeded in 7 ms without a
manual restart. Reinserting the empty adapter reproduced the failure (1029 ms)
while both ENE nodes still reported OK. Neither a display nor an enumerated USB
peripheral is required. Type-C attachment, role selection and VBUS switching
remain possible factors; this experiment did not measure them individually.

**EC comparison on battery, UCSI disabled.** `tools/echid-snapshot.ps1` captured
23 replies per pass: two passes before insertion, three with the empty adapter
and two after removal. Four full snapshots spanning all three conditions matched
byte for byte. In each remaining pass one unrelated query returned the reply to
`0x0000/0x03` (GetACStatus); these mismatches also occurred with the port empty.
The WMI keyboard state and Windows-reported power states of ENE and I2CB stayed
unchanged. Green HID writes succeeded before and after (8 and 10 ms); no colour
write was attempted during this comparison with the adapter attached. These
samples cannot exclude transient events or changes internal to the EC or PD chip.

**I2CB idle policy test.** After a reboot with `IdleInWorkingState=0` on
`ACPI\AMDI0010\1` only, `DEVPKEY_Device_PowerData` still showed D3 at idle
and D0 during activity. With the empty adapter attached, one green write
succeeded in 15 ms, then blue and green failed in 1062 and 1025 ms. The
second failure started with D0 reported. After removal green succeeded in
8 ms. The registry value was restored to 1. This setting did not prevent
the fault; the experiment did not force continuous D0.

**Pin assignment check (Strix Point).** The `I2C1` entries in SSDH `M4EC`
match I2CB's MMIO base. `M4E6` selects offsets `0x93` and `0x94`, and `M4E0`
names the saved mux values `ISCL` and `ISDA` respectively. These are GPIO 147
(clock) and 148 (data), consistent with the [Strix pin definitions in coreboot](https://github.com/coreboot/coreboot/blob/ee3634cd80635645ec8364ff0d95b155bc32f9da/src/soc/amd/strix/include/soc/gpio.h)
and the [Linux AMD pin groups](https://github.com/torvalds/linux/blob/master/drivers/pinctrl/pinctrl-amd.h).
GPIO 85 is the separate ENE interrupt. The Strix definitions list I²C/I3C/GPIO
for 147–148 and FANOUT0/GPIO for 85. USB overcurrent inputs use 16/17/18/24;
these do not identify the board's VBUS enable or CC wiring.

`M4E0` temporarily changes the mux and restores it on the normal exit path.
Its byte access helpers are reached through the generic `M009`/`M010` GPIO
dispatchers. No call selecting I2C1 was found in the XHC4 or UBTC paths.
`UBTC._DSM` and `QUCM` pass commands to `EC0.ECMD`; the EC's internal actions
are outside AML. Neither an ACPI pin collision nor simultaneous use of the
bus by a second master was demonstrated. Static analysis cannot observe live
pin levels, runtime table arguments or board-level wiring.

### USB-C charger control on the affected port (2026-12-27)

The owner connected a charger directly to the same physical port used for the
empty adapter (XHC4). The port identity comes from the owner: a standalone
charger did not enumerate a USB child. UCSI stayed disabled and the I2CB
`IdleInWorkingState` registry value was back at 1 after reboot.

| Condition | EC GetACStatus | Keyboard HID result |
|---|---|---|
| Battery, port free before charging | `0x00` | Green 8 ms |
| USB-C charger, battery charging | `0x04` | Red 7 ms, blue 2 ms, green 2 ms, green again after 6 s idle 2 ms |
| Empty adapter, earlier battery test | `0x00` | Failed in 1026 and 1029 ms |

The owner confirmed all three colours and the final green. Windows reported
I2CB in D3 immediately before each charger write. Both ENE nodes remained OK;
the SPB-HIDI2C trace contained no enumeration failure events (1001–1003).
BatteryStatus reported 36.0 W shortly after attachment and 66.5 W during the
colour test. These are battery charge rates, not the negotiated PD contract.

Across three 23-query EC snapshots, the only repeatable change was feature
`0x0000`, command `0x03`, byte 7. Two unrelated queries returned a duplicate
GetACStatus reply in different passes. The WMI keyboard state was unchanged.
The charger test establishes that attachment alone is insufficient to reproduce
the failure. A role-dependent cause remains plausible; the tests did not isolate
power direction, data role, CC signalling or VBUS switching from one another.

**Barrel supply with the empty adapter on XHC4.** The EC reported `0x01`
and Windows reported active battery charging. With the adapter already in
place the HID collection disappeared. After removal, restarting the failed
ENE restored a green write (3 ms). On reinsertion, green writes succeeded
in 4 and 1 ms six seconds apart, but a later blue write failed after 1028 ms
and the following green write failed immediately. With the adapter removed,
green succeeded again in 4 ms. The fault occurs on external power as well
as battery; one successful write is insufficient to establish recovery.

**USB-C charging on XHC3 while testing XHC4.** The owner kept the charger
on XHC3 throughout. The same green write took 7 ms with XHC4 free, failed
in 1026 and 1024 ms with the empty adapter in XHC4 (7 s idle between attempts),
then succeeded in 5 ms after removal without a manual restart. Both ENE nodes
still reported OK immediately after the failures. All EC samples reported
USB-C power (`0x04`); Windows reported charging throughout, about 65 W both
during the failures and after recovery. The global power-source byte cannot
distinguish these states or predict whether an ENE write will succeed.

### Static EC inspection (AN18-61, BIOS 1.53)

Source: signed `C:\Windows\Firmware\BIOS_V1.53.fd`, SHA-256
`F700511930F89F821BFF2C2EF3AD6ACDDC0E27E2B1105BB36939527313DC1E81`.
This is the Windows firmware update image. The analysis did not read back
the live EC flash, execute the updater, or send raw commands to the hardware.

- The [Acer Lifecycle Extension Guide](https://global-download.acer.com/GDFiles/Document/Lifecycle%20Ext.%20Guide/Lifecycle%20Ext.%20Guide_Acer_1.0_A_A.pdf?acerid=638880808291490955&Step1=&Step2=&Step3=NITRO%20AN18-61&OS=ALL&LC=en&BC=ACER&SC=PA_6)
  shows both USB-C power inputs (fig. 1-1), the keyboard backlight FPC
  (fig. 1-39, G), and a board marked `DA0ZPJMB…`, Rev B (fig. 1-42).
  The photo is a reference board. SMBIOS here says `SXP / GLC_SKF`;
  the installed PCB revision was not verified. No matching electrical
  schematic or boardview was located.
- At file offset `0x267A90` the image contains 8051-style reset and interrupt
  vectors. Relative offsets `0x1000` and `0x70F1` contain `ITE EC-V14.0` /
  `QUANTA` and `ZPJ/ZPM $1.08 $2025/11/27$01$`. The first marker does not
  identify a specific ITE part. The following code addresses refer to the
  common 32 KiB plus a bank mapped from relative `0x10000` to code `0x8000`.
  The bank interpretation is inferred from dispatch stubs and call targets.
- SSDX `UBTC._DSM` / `QUCM` use `ECMD(0xF0)` / `ECMD(0xF1)`; EC query
  `_QC5` notifies UCSI. The matching command dispatcher at `A224` selects
  `9A00` via `A329` for the F group. F0 sets an internal request flag, F1
  clears a pending bit. The routine at `A855` passes `C5` to the event helper
  and sets that same bit. `AB78` consumes the request flag and dispatches
  commands 1–19 using the table at `716B`. Entry `0x12` (UCSI
  [GET_CONNECTOR_STATUS](https://github.com/torvalds/linux/blob/master/drivers/usb/typec/ucsi/ucsi.h))
  leads via `6C62` to `AB5C`, which checks the connector index against two.
- Immediately following that table at `7193` are records `04 CC 18` and
  `04 CE 18`. The indexed loads at `D50A`/`D547` and the transfer routine
  at `53C9` indicate EC channel 4 and two address bytes. The read path sets
  bit zero, consistent with 7-bit addresses `0x66` and `0x67`. This is evidence
  for two logical endpoints, not proof of two separate chips, their part
  numbers, or which endpoint corresponds to XHC4. Two additional code blocks
  at file offsets `0x27FA90` and `0x28FA90` contain Quanta version strings
  `v.45.25.04.00.1F` and `v.45.25.05.00.1F`.
  Later analysis identified both blocks as lighting-controller firmware by
  their `0CF2:5130` HID descriptors and effect tables. The `CC`/`CE` references
  beyond the first 24 KiB of the first block are in banked EC code. Those references
  cannot identify the USB-PD controller.

EC channel 4, the AMD USB controller XHC4 and AMD I2C1 are independent naming
schemes. No shared physical net, address collision with ENE (`0x50`), or
firmware instruction resetting ENE on attachment was established. The observed
timeouts with a passive adapter still warrant comparing SCL/SDA and ENE supply
at the board during attachment, or comparing another AN18-61 with the same
BIOS and adapter. The image alone cannot distinguish an electrical fault on
one board from a model-wide firmware issue.

### EC lighting and USB-C paths compared (same 1.08 image)

The addresses below use the bank mapping above. These are static observations
from the update file, not a trace of instructions executed during attachment.

| Candidate path | Channel selector | Address byte | EC address register | Pin controls | Data port and mask |
|---|---:|---:|---:|---|---|
| Lighting | 3 | `CE` | `1C38` | `1649`, `164A` | `1608`, `06` |
| USB-C record 0 | 4 | `CC` | `1CA3` | `1630`, `1637` | `1605`, `81` |
| USB-C record 1 | 4 | `CE` | `1CA3` | `1630`, `1637` | `1605`, `81` |

- **Lighting evidence.** `DDB4` and `E391` initialise four RGB triples
  `90 32 00` at `0F63`–`0F6E`, matching the four `GetGamingRgbKb` replies
  (`00329000`) on this machine. The initial level table at `63EF` starts
  with 0, 25, 50, 75, 100. `E025` builds a packet from colour and level
  fields, including `0F41` at `E083`. `E38A` loads R3 with `CE`; `E182` and
  `E199` select channel 3 for `4D91` and `4F61`. This identifies a likely
  lighting path, not proof that it is active in Windows or that the endpoint
  is ENEK5130. The AMD HID interface uses a different 7-bit address (`50`).
- **Transfer selection.** The helpers load the destination register from
  `566B + 24 * channel` (see `57A1`). The corresponding pin descriptors
  start at `56E1 + 15 * channel`. `DC83`/`DC94` in the first bank change
  `1649`/`164A`; `DCA6`/`DCB7` change `1630`/`1637`. The pin pairs correspond
  to H1/H2 and E0/E7 respectively under the [ITE family register layout](https://github.com/coreboot/chrome-ec/blob/main/chip/it83xx/registers.h).
  The same address byte on two channels is valid. No common reset pin or
  cross-channel short follows from the table.
- **USB-C event processing.** `AFF7` tests bit 5 of `1608`, then on low calls
  `B235` with index 0. This uses `18` from the third byte of the `7193` record,
  consistent with [SMBus Alert Response Address `0x0C`](https://github.com/torvalds/linux/blob/master/drivers/i2c/i2c-core-smbus.c).
  On success the code compares the reply at `9330` to `CC`, setting bit 0
  of `0B5E` on equality and bit 1 otherwise. It does not explicitly check that
  the other value is `CE`. `D194` checks the same input and pending mask.
  H5 shares a register with H1/H2 but its mask `20` does not overlap `06`.
  The two seven-byte records at `715D` and `7164` have different indices
  and identical handler pointers. No port-specific change to the lighting
  pin controls was established.
- **Static port mapping is ambiguous.** `UBTC.CR01/CR02._PLD` report group positions
  1/2. The stored Samsung USB hub locations on XHC3 and XHC4 have tokens 3/4
  but **both** have position 1 (confirmed via `DEVPKEY_Device_PhysicalDeviceLocation`).
  Matching by position or controller number cannot establish that XHC4 uses `CE`.
- **Independent historical evidence.** On 2026-12-27 the Windows
  `Microsoft-Windows-USB-UCMUCSICX/Operational` log contained 12 event 1
  failures from July–October. Eleven had `fid_UcsiCommand=18` (decimal,
  `GET_CONNECTOR_STATUS`): nine `0x102` timeouts and two `0xC0000001` failures.
  The records lack connector numbers and a contemporaneous ENE trace.
  Failures also reproduced with the Windows UCSI node disabled, so a Windows
  status query is not required to trigger the lighting failure.

### Windows connector mapping by charger swap (2026-12-27)

With UCSI temporarily enabled, Windows ETW (`Microsoft.Windows.UCM.ClassExtension`
and `Microsoft.Windows.UCM.PolicyManager`, decoded with `tracerpt`) reported:

| Charger move | Type-C detach | Type-C attach | Reported PD limits |
|---|---|---|---|
| XHC3 to XHC4 | ConnectorId 1 | ConnectorId 2 | PortId 2: 20 V, 5 A |
| XHC4 to XHC3 | ConnectorId 2 | ConnectorId 1 | PortId 1: 20 V, 5 A |

These are reported limits, not measured power draw. The affected XHC4 is
connector 2. The EC subtracts one from the connector number (`AF13`), and
the two records at `715D` and `7164` select indices 0 and 1. This suggests
XHC4 maps to EC channel 4 address byte `CE`, XHC3 to `CC`. ETW does not
directly show bus addresses. Sharing `CE` with the candidate channel 3
lighting device does not establish an electrical connection or collision.

During the first trace, `GET_CONNECTOR_STATUS` timed out (`0x102`) and UCM
unloaded and reloaded before the recorded detach/attach pair. With the charger
on XHC4 a green keyboard write still succeeded in 12 ms. On return to XHC3,
repeated `CadUpdate` changes between 0 and 20 V and a detach/re-attach coincided
with the owner reporting loss of charging. After restoring UCSI to disabled,
the EC still reported `0x04` while Windows reported `PowerOnline=False` and
battery discharge. Replugging the charger on XHC3 restored `PowerOnline=True`
and `Charging=True` across five samples (38.97 W). The EC source byte alone
is insufficient to determine whether external power is being delivered.

### Does the shared address byte select the wrong EC channel?

**No crossover was found in the ordinary transfer setup.** This check used the
same signed 1.53 image and inferred bank mapping as above, on Windows. A
temporary offline 8051 interpreter followed selected instruction sequences up
to the first store to the bus address register. It assumed successful controller
preflight (`5254`), supplied valid indices and initial scratch values, and did
not emulate the bus, scheduling, or interrupts. Counts below refer to call sites
and paths, not observed transactions on the laptop.

| Path in bank 1 | Inputs checked | Selector | Address register |
|---|---|---:|---:|
| 34 calls to `53C9` in `B1F5`–`BA1F` | Both indices, `0CFC` clear and set | 4 | `1CA3` |
| 28 lighting call paths in `DDFE`–`E37D`, including shared tails | Starting at the address setup helpers `E389/E38A` | 3 | `1C38` |

The per-connector transfers used `CC`/`CE` (or `CD`/`CF` for reads); the alert
read used `19` for either index. The lighting transfers used `CE`. The common
lookup at `57A1` indexes the register table with the channel, not the target
address. No selector in these tested paths depended on the other path's address.

**Separate dispatcher.** In bank 2, `EAEE` checks a pending request at `0C00`.
For either `CC` or `CE`, the branch at `EB13` stores selector 4 at `0CFE` if
`0CFC` is clear, and 3 if set. The handlers at `EC27` and `EC47` set and clear
the flag. Offline replay gave 4 → 3 → 4 for both addresses. In bank 1, `E070`
exits at `E1C4` when the flag is set, skipping the lighting packet. In bank 3,
`A312` also suppresses pending lighting work in this state. No ordinary USB-C
attach path setting this flag was identified. Skipping an EC lighting packet
alone does not explain a timeout reading the HID descriptor through AMD I2C1.

**Reentrancy.** The routines share temporary storage: `0784` holds an address
in `4D91` and a channel in `53C9`; preflight uses `0791`/`0792`. A separate
static traversal of direct calls and branches from the interrupt vectors and
extended vector table found no direct re-entry into those transfer routines.
This does not exclude indirect calls, indexed memory accesses or a timing
fault. The live flag and electrical bus signals were not measured. No firmware,
device settings or EC registers were modified during this check.

### Can Windows observe `0CFC` during attachment?

The evidence points to an internal **service-transfer mode** for EC channel
3. The exact OEM name and purpose are unknown. The principal evidence in
the same 1.08 image is the paired command structure and the work it inhibits:

- The table at `728A` has two parallel groups. In bank 2, `EBFB/EC07/EC1B`
  set, test for a transfer, and clear `0CFD`. `EC27/EC33/EC47` do the same
  for `0CFC`. `EC33` returns early if the flag is clear; otherwise it prepares
  a transaction and calls `53C9`. This is **not a read-only status query**.
- The first bank's periodic routine `D9F1` skips the call to `C394` for
  index 3 when `0CFC` equals 1, and for index 4 when `0CFD` equals 1. The
  ordinary lighting checks above are consistent with reserving a channel
  for another operation. A USB-C attach setting `0CFC` was not demonstrated.
- Windows HID descriptors for `1025:174B` show collection `COL04`, usage
  `FF00:0002`, report ID `0B`, input/output 42 bytes each including ID and
  feature 3 bytes. This matches the descriptor at EC-relative `21513`.
  A single read-only `GetFeature` returned `0B 70 41`, exactly the constant
  assembled at bank 3 `BB6F`. It carries no live flag value.
- Bank 3 `BB1C` and `BB58` copy 41 bytes into `0C00`; `BF58` copies 41 bytes
  back from `0C00` to `9083`. The window ends at `0C28`. `0CFC` falls outside
  it. A passive listener could see replies if another client initiated this
  exchange, but silence would not establish the flag's state. The previous
  13 EC snapshots used `COL01` report `A0`; their feature group `000B`
  is unrelated to `COL04` report ID `0B`.
- No dedicated WMI getter or ACPI field exposing `0CFC` was found. The DSDT
  field `TPVD` at offset `FC` belongs to `EROM` (`FE708900`), not this bank.
  No raw memory access, service-mode commands, driver changes or new adapter
  tests were performed. The live value is unknown. Do not use this flag
  as an attachment detector or an automatic recovery switch.

### Installed Acer lighting plug-ins and the legacy WMI path

Checked the signed `AcerECKeyboardController.dll` and `AcerECLightbarController.dll`
from the installed PredatorService driver package (both 1.0.3.10). The following
addresses are RVAs within each DLL. The DLLs were inspected offline; the test
used direct WMI calls with `AcerLightingService` stopped.

- The keyboard plug-in checks the HID lighting list first (`8817`, `10E80`)
  and looks for keyboard target `21`. The HID usage-page checks at `13A40`
  (keyboard) and `1BFC0` (lightbar) both require `FF5A`. Only ENEK5130 matched
  on this machine. Runtime writes use feature `A4` via `HidD_SetFeature`
  (`12E38` → `F300` and `1B6AE` → `17AD0`). A failed call closes the handle.
  No route from those writes to the service collection `COL04` was identified.
- `COL04` has usage page `FF00`, a 3-byte feature and 42-byte input/output
  reports with ID `0B`. The `EcHID` feature operations identified in
  `AcerLightingService.exe` 1.0.1050.7 use `A0`, matching `COL01`. No service
  transfer was sent to `COL04`.
- The keyboard plug-in also contains a WMI `SendColors` branch (`6210`).
  For the observed type 172 version bytes `02 5E`, the test reproduced the
  16-byte `SetGamingLED` request (byte 0 = 8, byte 5 = `0F`), followed by
  `SetGamingKBBacklight` (byte 2 = 100, bytes 8/9 = 3/1, others zero), then
  `SetGamingRgbKb` for zone masks 1, 2, 4, 8. Earlier tests omitted the first
  request and used a different brightness payload and order.
- With XHC4 free, each colour was held for three seconds. All calls returned
  zero and all four WMI zones read back `0000FF00` then `FF000000`. The owner
  saw continuous green. The original WMI state, including `00329000` per zone
  and mask `0F`, was restored and the saved green HID paint succeeded.
  This sequence provides no verified colour fallback. Keep WMI brightness
  separate from RGB reachability.

### COL04 lighting experiments (AN18-61, EC 1.08, 2026-12-27)

These first two colour tests used the service interface with the owner's approval. Both
USB-C ports were empty and the notebook ran on battery. No firmware was flashed.

An offline model followed the bank 1 initialisation (`DDFE`) and mode (`E025`)
paths and the bank 2/3 mailbox handlers. It compared the selected channel,
address and expected payloads at the transfer routines. The bus operations,
timing and target hardware were simulated. Explicit exit cleared the modelled
channel flag even after an injected failure at each of the six initialisation
steps. Closing the HID exchange alone left the modelled flag set.

| Live test | EC response | Owner's observation |
|---|---|---|
| Empty operation, no channel session | 42 bytes, `0B 00 5A 00` in 12 ms, as expected | No colour requested |
| Initialisation with four blue RGB triples | Entry, six transfers and exit acknowledged | Default rainbow appeared once, then HID restored green |
| Mode path with both RGB triples blue | Entry, four transfers and exit acknowledged | Keyboard stayed green for the five-second observation |

Both colour tests explicitly exited the channel session before closing the
exchange. Subsequent `A4` green writes through ENE succeeded; both ENE nodes
were healthy and the WMI keyboard and zone values matched the original state.
The internal flag itself could not be read. The rainbow is evidence of a
visible effect during the first sequence. It does not identify which step
caused it, establish a controller reset, or demonstrate recovery with XHC4
occupied. The owner subsequently noticed that the lightbar had turned blue;
the keyboard and lightbar observations must be tracked separately.

### Isolating the EC keyboard paint from the rainbow (2026-12-27)

Follow-up tests on the same AN18-61, BIOS 1.53 / EC 1.08, Windows, battery
power, UCSI disabled. `COL04` belongs to Acer `1025:174B`, not ENEK5130.
Each test used an explicit channel exit and closed the exchange. The owner
observed the physical LEDs; a mailbox acknowledgement alone is insufficient.

- The `E025` mode path with red in the first triple and yellow in the second
  made the **lightbar red** while the keyboard stayed green. Profile Eco and
  green keys were restored through ENE and confirmed visually.
- With the port free, `C2` alone caused no visible change. `CF` alone produced
  the default keyboard rainbow. Neither caused a Windows HID reset event or
  a new ENE arrival timestamp. The original open ENE handle remained usable.
  This cannot rule out an internal controller state change.
- With an empty adapter on XHC4, green via ENE succeeded in 14 ms then failed
  in 1024 ms. `CF` via EC produced the rainbow, but ENE still failed in 1026 ms.
  Green returned when the adapter was removed. The cause of that return is
  unknown (delayed write, wake, or another writer). **CF is not a verified reset.**
- Replaying the `DDFE` four-zone colour write and `C2` **without CF** turned
  the keys blue. The modelled SMBus sequence on EC channel 3 (address byte
  `CE`) was `00 80 F2`, `03 0C` followed by four RGB triples, `00 80 E0`,
  `01 C2`. Only uniform blue and green were verified in this trial. Later
  tests confirmed four independent zones. Do not append `01 CF`.

| XHC4 condition | ENE before EC test | Owner-observed EC result |
|---|---|---|
| Empty adapter | Green failed in 1039 ms | Blue for six seconds, then green with adapter still attached |
| Samsung C34H89x, first attempt | No ENE write by test | No visible change despite all acknowledgements |
| Samsung C34H89x, repeat | Green succeeded in 19 ms, later failed in 1048 ms | Blue for ten seconds, then green with display still connected |
| Samsung C34H89x, EC-only repeat | No ENE write by test; owner woke keyboard first | Blue for ten seconds, then green with display still connected |

No ENE writes by the test between the failed request and the two observed
colours. In the EC-only repeat, the test sent both colours through `COL04`
at 22:48:48 and 22:48:58, with no ENE probe write or WMI lighting call.
Both sessions acknowledged exit. AcerHelper was running in the background.
A deliberate HID timeout was unnecessary in this trial. The earlier negative
result remains unexplained. The ENE PnP nodes remained present. This is a demonstrated
static-colour bypass during a write failure, not evidence for Code 10,
independent zone addressing, animated effects or reliable unattended use.
The diagnostic exchange is not part of AcerHelper's runtime.

**Healthy ENE control, monitor disconnected.** With the keyboard awake, a
single ENE handle stayed open for red via HID (21 ms), blue via EC `COL04`
four seconds later, and green via the same HID handle after five more seconds
(3 ms). The owner saw red → blue → green. Both ENE arrival timestamps were
unchanged and the trace contained no reset or enumeration events. A previously
failed ENE write is therefore not required for EC colour control in this
configuration. This does not establish why the first monitor trial failed.

### EC-only control with Samsung attached and the keyboard asleep

The owner disabled autostart and exited AcerHelper before connecting the
Samsung to XHC4. Windows saw the hub at 22:58:43 and the display at 22:58:44.
The test checked that AcerHelper and the lighting services were absent and
used only `COL04` for colour, with no ENE test write or WMI lighting call.
The first cycle was not observed. The owner saw blue → green on the repeat
at 22:59:52 and 23:00:02. No SPB-HIDI2C enumeration failures or reset commands
were logged in the two trace windows. Both ENE nodes retained their 21:20:58
arrival time. This avoids inducing a timeout; it does not test whether a
concurrent ENE write would have succeeded.

With the same monitor and application state, the owner let the keyboard go
dark by its normal idle timeout before each of two individual EC writes:

| Time | Colour before timeout | Single EC write | Before keypress | After built-in Shift |
|---|---|---|---|---|
| 23:01:14 | Green | Blue | Dark | Blue |
| 23:02:03 | Blue | Green | Dark | Green |

Both exchanges acknowledged exit before the keypress. No repaint was sent
on wake. For static colour in this configuration, the EC kept the new colour
without waking the LEDs. This could explain an apparently ineffective test
if both colours were sent while dark. Explicit zero brightness, lid closure,
system sleep and persistence across reboot were not tested here.

