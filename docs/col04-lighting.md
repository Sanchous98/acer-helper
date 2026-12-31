# Acer Nitro AN18-61: lighting through the Acer EC (COL04)

**Scope:** one AN18-61, Windows 11 and Bazzite Linux, BIOS 1.53, EC 1.08.
Windows observations on 2026-12-27; the Linux transport was implemented and
validated on 2026-12-30. Hexadecimal numbers below refer to bytes unless
labelled otherwise.
The [codec](../Infrastructure/Vendors/Acer/AcerCol04Lighting.cs) builds reports
and checks replies offline. Both OSes use [Col04Controller](../Infrastructure/Vendors/Acer/Col04Controller.cs)
for `Nitro AN18-61` with BIOS `V1.53`, EC `1.08`, four zones, lightbar and
the Acer EC HID interface (Linux reads the same facts from DMI:
`bios_version=V1.53`, `ec_firmware_release=1.8`). Windows keeps the ENE
backend for other configurations; Linux removed its old ENE HID lighting
transport — the controller wedges on the first USB-C port and the EC path
is the replacement.
The [Windows transport](../Infrastructure/Vendors/Acer/Col04Session.Windows.cs)
opens COL04 exclusively, checks the descriptor and signature, and refuses
sessions while OpenRGB, SignalRGB or AcerLightingService is running. The
[Linux transport](../Infrastructure/Vendors/Acer/Col04Session.Linux.cs)
finds the `1025:174B` hidraw node by its report descriptor, shares the node
with the EC controller and the Turbo-key reader, and filters unrelated
reports by report ID.
There is no automatic switch to ENE after a COL04 failure.
[Test vectors](../tests/AcerHelper.Tests/AcerCol04LightingTests.cs) require no hardware.

The EC can change keyboard colour while the ENE HID path is failing on USB-C.
The owner saw blue → green with the Samsung on XHC4, including a run with
AcerHelper closed and no direct ENE commands. The first monitor trial had no
visible change. Two tests with the LEDs dark showed that the EC keeps a new
colour until the next keypress without waking the keyboard. See the
[monitor and idle tests](lighting-an18-61.md#ec-only-control-with-samsung-attached-and-the-keyboard-asleep).
The other effects were tested with USB-C ports free. Code 10, concurrent
writers, suspend, Linux operation and long-term reliability remain unverified.

## Transport and session

Select Acer `1025:174B`, usage page `FF00`, usage `0002`. Windows collection
`COL04` has report ID `0B` in all three directions. Feature reports are 3
bytes, Output and Input reports are 42 bytes each, **including the ID**.
This path still uses HID to reach the EC. It needs no handle to `0CF2:5130`,
the ENE lighting HID. `COL01` / `A0` is a separate EC protocol.

| Order | API | Report or action |
|---|---|---|
| 1 | GetFeature | Request `0B 00 00`, verify constant `0B 70 41`. This is not a status read. |
| 2 | SetFeature | `0B 70 00` opens the exchange. |
| 3 | Output → Input | `13` enter; wait for matching acknowledgement. |
| 4 | Output → Input | One `14` per inner transfer, in order. Check every reply. |
| 5 | Output → Input | `15` leave; require a matching acknowledgement. |
| 6 | SetFeature | `0B 70 01` closes the exchange. Dispose the handle. |

One complete operation per session. Serialize the entire session, including
cleanup. The Windows worker uses the EC writer's I/O lock and coalesces pending
paints by target. Never interleave a pointer selection and its data.
Prebuild and validate all reports before opening. On failure stop the payload,
attempt `15` in a `finally` even if the enter reply was lost, then close the
feature in an outer `finally`. Closing the collection alone left `0CFC` set
in the offline model. A missing exit acknowledgement leaves the state
uncertain: surface a fault and stop automated writes. Do not queue blind retries.

### Output and Input layout

| Offset | Output | Input |
|---|---|---|
| 0 | `0B` | `0B` |
| 1 | `13`, `14` or `15` | `00` on completion |
| 2 | `00` | `80` success; `5A` negative completion |
| 3 | `CE` (EC channel 3 address byte, 7-bit `67`) | Echo |
| 4 | Transmit length | Echo |
| 5 | Receive length | Echo |
| 6–41 | Transmit payload then zero padding | Echo for writes; returned data begins at 6 for reads |

Length fields are zero for `13` and `15`. A 41-byte mailbox leaves 36 payload
bytes; lighting uses at most 15 bytes. No sequence number was observed. An
example transfer selecting the keyboard colour block is
`0B 14 00 CE 03 00 00 80 F2` padded to 42 bytes. The corresponding reply
starts `0B 00 80 CE 03 00 00 80 F2`. A successful reply confirms exchange
completion; physical effects were checked separately.

**Observed delivery hazard:** a previous zero-length acknowledgement sometimes
arrived before the expected nonempty echo. Once an apparent transfer reply
arrived during exit. Match length, address, status and write echo. Ignore
unrelated successes only within a bounded receive deadline; never assume a
second identical write is needed. `13` and `15` success replies are
indistinguishable. Read replies also cannot identify their pointer. The
experiments used one outstanding request, a 1.5 s deadline, at most four
input attempts per exchange, 30 ms after open and 20 ms between transfers.
These are test settings, not guarantees. A read timed out once; an independent
repeat succeeded. No assumption about safe sustained polling follows.

## Inner transfers

Each group below is a **separate** `14` payload. An address is sent high
byte first. Names in this section denote observed register access, not
arbitrary raw EC RAM. The codec restricts operations to lighting fields.

| Operation | Payload | Receive length |
|---|---|---|
| Select register `HHLL` | `00 HH LL` | 0 |
| Write one byte | `01 VV` | 0 |
| Write block | `03 NN` followed by NN bytes | 0 |
| Read selected byte | `81` | 1 |

`Read` returns a pair of requests. Validate both inputs before taking byte 6
of the second. For example, selecting `80 FE` then reading `81` returned
`64` (100%). The read convention also appears in
[OpenRGB's ENE interface](https://github.com/CalcProgrammer1/OpenRGB/blob/master/Controllers/ENESMBusController/ENESMBusInterface/ENESMBusInterface_i2c_smbus.cpp);
addresses and meanings here come from the AN18-61 experiments.

`apply XX` below abbreviates `00 80 E0` then `01 XX`. Individual control
bytes are meaningful only with their associated parameter writes.

### Keyboard

| Intent | Sequence | Observed result |
|---|---|---|
| Select static colour | `00 80 F2` → `03 0C` + four RGB triples → apply `DA` | Four independent zones, left to right. Returns from animated effects to static. |
| EC colour refresh | Same block → apply `C2` | Four independent colours; blue/green verified with the monitor. Can restore cached mode, so not equivalent to `DA`. |
| Brightness | `00 80 FE` → `01 level` → apply `C2` | Decimal 0–100; 25 dim, 100 bright. EC level table: 0, 25, 50, 75, 100. |
| Off / on | apply `C0` / `C1` | Off, then on **white**. Repaint the zones after `C1`. |
| Initialisation | EC `DDFE` appends `CF` after colour refresh | `CF` alone launched the default rainbow. It did not recover stalled HID. Excluded from the codec. |

On the AN18-61, rearming the timer via COL01 feature `000A` was observed
to select `C5` before the following COL04 frames arrived. Linux therefore
uses `DirectCol04PaintStrategy` without timer writes on lighting changes.

`StaticPaint` writes the saved mode (`8490=DA`), brightness (`80FE`), the
colour block, a single `DA` apply and finally `850B=01`. The explicit apply
uses the new level without an intermediate `C2`. Earlier measurements of
`C2` restoring Wave despite `8490=DA` are explained by the
[idle recall flag](#native-idle-recall-through-col04).

The observed red/green/blue/white block was
`03 0C FF 00 00 00 FF 00 00 00 FF FF FF FF`. There is no zone mask in
this block. Keep all four colours when editing just one zone. The first
triple read back as `00 FF 00` after restoring green.

The alternate `E1C5` procedure first zeros `80FE`, writes a parameter to
`80EF`, then applies `C2`. With `80EF=19` the keys went dark; do not treat
`80EF` as a second keyboard brightness control. Its other effects are unknown.

### Keyboard animations

The first column is the ENE HID mode for comparison only. Send the second
column via `apply`, never the HID mode byte. All seven effects and static
were identified visually. The handler addresses are relative to the bundled
lighting images, not to the EC dispatcher.

| ENE mode | EC apply | Effect | Setup / render |
|---|---|---|---|
| `02` | `DA` | Static | `15AE` / `16C5` |
| `04` | `C3` | Breathing | `125B` / `16C8` |
| `05` | `C4` | Neon, gradual colour cycle | `1279` / `17CF` |
| `07` | `C5` | Wave | `129D` / `1845` |
| `08` | `D7` | Shifting | `154B` / `2509` |
| `09` | `C9` | Zoom | `12F8` / `1B33` |
| `0A` | `D1` | Meteor | `14AF` / `2037` |
| `0B` | `D9` | Twinkling | `158C` / `28A6` |

`D7` starts a colour in a pseudorandom zone. The fade starts at counter
`40` and transitions at `7F`. The next phase has eight steps at an edge
or four in the centre. The long stationary intervals at minimum speed
resembled a stalled meteor; the owner subsequently identified Shifting.

### Speed, direction and shared state

| Register | Meaning | Evidence |
|---|---|---|
| `80E0` | Immediate command | Receiver dispatches it and clears the request to `AA`. |
| `80E1` | Active keyboard mode | `DA` static, `C5` wave, `C0` observed while dark. |
| `81FD` | Active direction: `01` right, `02` left | Wave verified in both directions at the same speed (5). |
| `81FE` | Active speed, decimal 1–9 | Receiver clamps the value; read back 1 and 9. |
| `848E` | Saved speed | Initially 0. Setting 9 gave active speed 9. |
| `8490` | Saved keyboard mode in volatile RAM | Read `DA` while dark. Saving `C5` restored the wave after Shift. |
| `8514` | Saved direction | `02` restored leftward Wave after idle; `01` restored at the end. |
| `850B` | Use saved parameters on refresh | `00` selects Wave on `C2`; `01` enables native idle recall. |

At `10DB` a nonzero latch causes the receiver to overwrite active speed
with saved speed, then clamp to 1–9. Saved zero therefore produces speed 1.
This explains why changing only the last byte of the mode block did not
visibly affect `A1`, `A2` or `D7`. With the saved speed set, wave, bar
breathing and bar colour cycling were faster at 9 than at 1. The application
must not assume simultaneous independent speeds for the two surfaces.

For a persistent Wave, write speed to `848E` and `81FE`, direction to
`81FD` and `8514`, mode `C5` to `8490` and `80E0`, then enable recall
with `850B=01`. In the tests the original `848E=00`,
`81FE=01`, `81FD=01`, `850B=01` were verified again after restoration.
The `C2` branch at `1181` depends on the latch and brightness; prefer `DA`
to explicitly select static after an effect.

### Does a change of effect wake the keyboard?

On 2026-12-28 with AcerHelper closed, the keyboard initially showed static
green. Only `00 80 E0` → `01 C5` was sent through COL04 after the keyboard
had gone dark by idle timeout. The EC acknowledged the command. The keys
stayed dark, and pressing Shift revealed green. No level, speed, direction
or profile command was sent.

In the control run, green `DA` was followed three seconds later by the same
`C5` with the keys awake. The owner saw the wave immediately. No further
write was made until after the next timeout and Shift: green returned again.
This shows that an active wave can be lost across an idle timeout. It does
not distinguish an ignored command while dark from an override on wake.
The saved green was reapplied only after that observation.

### Remembering the effect across idle

Both receiver images store the mode at internal `0490` on the direct HID
path (`4363`). Dispatching `C5` alone through COL04 leaves it untouched.
With `850B=01`, the lit branch of `C2` restores speed and direction at
`11EC` and reads the saved mode at `1202`. For `DA` it issues a static
repaint, otherwise it restores the active mode. The flash tail at `1EE2`
also reads the saved mode. Both images reproduced the `DA` vs `C5` difference
in the offline model with simulated level transitions.

On the laptop, the owner let the wave go dark and pressed Shift. No app or
test command was sent between setting the wave and observing the result.

| Observation | `8490` saved | `80E1` active | `80FE` level |
|---|---|---|---|
| Before the test, dark by timeout | `DA` | `C0` | `00` |
| Awake, green static | `DA` | `DA` | `64` |
| After `00 84 90` → `01 C5` → `00 80 E0` → `01 C5` | `C5` | `C5` | `64` |
| After timeout and Shift, wave visible | `C5` | `C5` | Not sampled |
| After restoring `8490=DA` and repainting four green zones with `DA` | `DA` | `DA` | Not sampled |

This confirms recall of Wave without a host repaint. `RememberAnimation`
sets the saved and immediate modes without changing speed, direction or level.
`RememberStatic` restores the static selector as well as the zone colours.
Use immediate-only operations for temporary previews. A saved effect does
not establish that writing **while dark** wakes the keys or that changes
survive a power cycle. See the follow-up below for the missing condition
in this early test: `850B` was already set.

### Idle wake with the saved-parameter latch clear (2026-12-31)

On Windows with AcerHelper closed, the receiver returned `850B=00`,
`8490=DA` and first RGB `00 FF 00` both before and after pressing Shift.
Brightness `80FE` went from `00` to `64`. Active mode `80E1` was `C5`
in **both** samples and the owner saw Wave. Replaying `RememberStatic`
after wake changed active mode to `DA` at the same level. The owner saw
green until the next timeout. This first trial left `850B` untouched.

An experimental Windows probe using the application worker and the last-input fallback
observed `C5` at +276 ms and 100% at +429 ms, closed the green paint at
+633 ms and verified `DA`. The owner confirmed green. Times start at input
detection. This corrects an already visible Wave; it cannot prevent the
firmware's first frames. This workaround was discarded.

### Native idle recall through COL04

**Finding (2026-12-31): saving `8490` alone is insufficient. End a
configured keyboard paint with `00 85 0B` → `01 01`.** The receiver then
restores the effect itself on keyboard activity. No running application,
input listener, periodic repaint or direct ENE HID access is required.
This concerns keyboard inactivity, not system suspend or the boot animation.

**Firmware evidence.** Nitro AN18-61, BIOS V1.53, EC 1.08. The local
update image SHA-256 was unchanged:
`F700511930F89F821BFF2C2EF3AD6ACDDC0E27E2B1105BB36939527313DC1E81`.
The following code offsets are relative to each embedded receiver image.
The register names in the table above use the COL04 address window.

- Initialisation at `48A0` clears internal `050B` (`850B` through COL04).
- The ENE keyboard handler saves mode, speed and direction at `4363`–`4374`,
  dispatches the immediate command, then sets `050B=01` at `439D`.
- Dispatch at `10DB` reads the flag. For `C2`, the clear path from `1181`
  reaches `1254`, which requests `C5` regardless of the saved mode. With
  the flag set and nonzero brightness, `11EC`–`1202` restores saved speed,
  direction and mode. The offline model reproduced both paths for static
  and all seven animations in both images. Only static green and leftward
  Wave were visually checked in this follow-up.

**Control and reproduction.** AcerHelper was closed. One ordinary ENE
Feature report `A4 21 02 64 00 01 00 FF 00 0F 00` selected static green.
The following values were read through COL04. `80F2`–`80F4` remained
`00 FF 00` throughout. Pairs in the last two columns are active/saved.

| Observation | `80FE` | `80E1` | `8490` | `850B` | Speed `81FE/848E` | Direction `81FD/8514` |
|---|---|---|---|---|---|---|
| Before ENE, Wave visible | `64` | `C5` | `DA` | `00` | `09/09` | `01/00` |
| After ENE, static green | `64` | `DA` | `DA` | `01` | `01/00` | `01/01` |
| ENE control, dark | `00` | `C0` | `DA` | `01` | `01/00` | `01/01` |
| ENE control, Shift | `64` | `DA` | `DA` | `01` | `01/00` | `01/01` |
| Clear **only** `850B` via COL04 while dark | `00` | `C0` | `DA` | `00` | `01/00` | `01/01` |
| Shift: Wave reproduced | `64` | `C5` | `DA` | `00` | `01/00` | `01/01` |
| COL04 green sequence below | `64` | `DA` | `DA` | `01` | `01/00` | `01/01` |
| Next full timeout | `00` | `C0` | `DA` | `01` | `01/00` | `01/01` |
| Shift: immediately green | `64` | `DA` | `DA` | `01` | `01/00` | `01/01` |

**COL04-only sequence after the controlled reset.** Each bracket is one
`14` payload, with matching acknowledgements, inside a single normal
session. The keyboard was already lit at 100%. Neither the timer nor
brightness was written. Clearing `850B` was a diagnostic control only;
the application never clears it.

```text
[00 84 90] [01 DA]
[00 80 F2] [03 0C 00 FF 00 00 FF 00 00 FF 00 00 FF 00]
[00 80 E0] [01 DA]
[00 85 0B] [01 01]
```

**Direction control.** The following COL04 sequence selected leftward
Wave at speed 5. The owner confirmed the same direction after timeout
and Shift; both reads showed `80E1/8490=C5/C5`, `81FE/848E=05/05`,
`81FD/8514=02/02`, `850B=01`. Wave alone would be a poor test of mode
recall because it is also the fallback. The green control above distinguishes
the two paths. Static green and the original post-ENE timing were restored.

```text
[00 84 8E] [01 05] [00 81 FE] [01 05]
[00 81 FD] [01 02] [00 85 14] [01 02]
[00 84 90] [01 C5] [00 80 E0] [01 C5]
[00 85 0B] [01 01]
```

The shared [codec](../Infrastructure/Vendors/Acer/AcerCol04Lighting.cs)
uses this sequence for saved keyboard paints on both platforms. Immediate
previews, profile flashes and lightbar writes do not set the flag.
[Report tests](../tests/AcerHelper.Tests/AcerCol04LightingTests.cs) pin
the ordering. Hardware observations here were made on Windows.

### Lightbar

Select `81F2`, write `03 0D` plus the 13-byte block below, then apply
`A0` (static), `A1` (breathing with chosen colour) or `A2` (colour cycling).
For animated modes set `848E` first, as above. An example red bar at 25%
with green in the second slot is `03 0D FF 00 00 00 FF 00 19 64 00 00 00 01 05`.

| Block offsets, decimal | Content |
|---|---|
| 0–2 | Lightbar R, G, B. Red in slot one and yellow in slot two produced red. |
| 3–5 | Secondary RGB. `B0`, `B1`, `B2` produced no visible change on this unit. |
| 6 | Lightbar brightness, decimal 0–100. Compared 100 → 25 → 100. |
| 7 | Secondary level. Reducing it did not dim the bar. |
| 8–10 | Zero in EC template; offset 10 also occupies `81FC`. |
| 11 | Direction (`81FD`). No independent lightbar direction established. |
| 12 | Speed (`81FE`), subject to the latch above. |

`E025` maps `0F52=0..5` to `A0 A1 A2 B0 B1 B2`. Arguments 1 and 2
force `B0`, 3–5 force `A0`; 2 and 4 black out the corresponding triple.
Argument 5 supplies a profile-dependent first triple. The second surface
has no verified visible target. No individual five-segment bar addressing
was established. The full block overwrites shared fields; preserve values
when known. The codec leaves the secondary triple and level explicit.

## Profile flash

**Select `80E6`, write the palette index, then apply `CD`.** This triggers
the visual flash without requesting a power profile change. The sequences
5 → 4 → 1 and 2 → 3 → 1 were verified visually on the keys. The flash also
affects the bar. The profile readback remained Eco. Do not confuse the
index with Acer's performance-profile ID or an RGB byte.

| Index | Appearance | Profile | HID input BGR at `3979` | Receiver intensity triple at `398B` |
|---|---|---|---|---|
| `01` | Green | Eco | `10 DC 00` | `10 FF 10` |
| `02` | White | Quiet | `FF FF FF` | `E0 D0 68` |
| `03` | Amber/orange | Balanced | `00 AE C7` | `D7 26 00` |
| `04` | Red | Performance | `2E 09 C7` | `FF 04 00` |
| `05` | Purple | Turbo | `C7 00 FF` | `C7 00 FF` |

The receiver reads index `E6` at `1EB0` and uses the table at `398B`
(three 16-bit values per entry, not measured LED output). On the ENE HID
path the receiver sets `01FC=A0` and matches the input against the BGR table.
The branch at `13A9` only recomputes `E6` for this sentinel. The EC's own
`E2A8` recipe selects `81FC`, writes a length-one block and applies `CD`.
Trying `01 02 05 06 07` there produced identical flashes. A different
`81FC` value does not itself select the palette index. A previous direct HID
flash can leave different state; switching transports was not exhaustively tested.
Arbitrary flash RGB is not supported by the verified sequence.

### Idle timeout and restoring the target profile

With AcerHelper closed and the keys dark after their idle timeout, a purple
`CD` flash was visible, then the keys went dark again. In the second trial
the Eco flash was followed three seconds later by a green `DA` paint. The
keys remained dark. Neither test switched the actual power profile or
rewrote the brightness. The last commands restored the Eco index and green
zone data. These observations do not establish that COL04 cannot wake the
keys when the level is explicitly reapplied.

The owner observed immediate brightness restoration on a normal AcerHelper
profile change. In `UI/LightingCoordinator.cs`, `ApplyProfileApplied` calls
`Paint` with the target profile, then `KickReapply`. When following the
profile, `Paint` sends one flash and immediately reloads the target zones.
The current ENE keyboard report carries brightness together with colour.
The coordinator schedules up to eight further zone paints at 400 ms intervals.
`DA` carries only colours. On first paint or a level change, the Windows COL04 worker
sets the level explicitly. At unchanged nonzero brightness it sends the
new mode first. After a flash or four seconds since the last rearm, it also
checks `80FE` in that session. A mismatch triggers the full wake sequence;
otherwise the current timer is left alone. COL01 preparation must precede
the saved mode and the final apply, since it can restore Wave. A new profile
flash drops queued paints and invalidates duplicate suppression. Identical
keyboard and bar repaints within four seconds are skipped on this transport.
Do not assume that sending `CD` alone reproduces a profile switch.

### EC countdown: a second collection on the Acer device

The host EC owns the keyboard inactivity timer. In EC bank 2, `E17D`
checks the timeout policy and decrements `0A0A`. On expiry it calls the
off path through `E021`. Keyboard activity can reload `0A0A` from `05F2`.
These offsets are in the host EC, separate from the lighting receiver's
`80FE` active level. Writing a colour or a mode to the receiver does not
by itself write this countdown.

The command handler at EC-relative `22EFC` handles feature `000A` on
`1025:174B` **COL01**, not COL04. For subfunction 2 and apply flag 1 it
updates the stored level, calls the brightness helper, then copies the
timeout into both `05F2` and `0A0A` (`22FBF`). The brightness helper in
bank 1 (`DF74`) checks the *old* timer before forwarding a level.
The periodic expiry path, entry conditions and immediate brightness
behaviour therefore need separate tests.

Windows test frames (65-byte Feature reports, zero-padded requests):

| Operation | Prefix |
|---|---|
| Read current settings | `A0 00 A0 0A 00 02 02` |
| Settings reply, 100%, 30 seconds | `A0 00 E0 0A 00 00 02 xx 00 64 00 1E 00` |
| Reapply those settings | `A0 00 A0 0A 00 01 02 01 00 64 00 1E 00` |
| Observed apply reply | `A0 00 E0 0A 00 FF FF FF FF FF FF FF FF` |

The getter also requires sending its request before reading the reply.
Byte 7 in its reply changed from 0 to 1 after applying settings. Bytes
9 and 11 (decimal offsets) remained 100 and 30. This is a combined
settings write: never use the sample as a generic reset for a different
brightness, a disabled timer or a different timeout. Verify by reading
back settings; the apply reply alone carries no level or timeout.

Starting dark, the settings write alone left `80FE=00`, `80E1=C0`
through 32 seconds. Reapplying the settings, then immediately sending
the same 100% level via COL04 (`80FE` + `C2`), lit the keys without input.
They were still lit at 28 s and dark at 32 s, confirmed by the owner.

Control: after the same wake sequence, a single `C5` at +12 s changed
`80E1` to `C5`. At +27 s the receiver still reported level 100 and Wave.
At +32 s it reported 0 and `C0`, only 20 s after the effect change.
Thus `C5` alone did not start a fresh 30-second interval in this run.
The time samples report receiver state via COL04. They do not read the
countdown memory directly. Windows last-input time also includes external
pointing devices and is not the keyboard controller's idle timer.

**Rearm trial, 2026-12-28.** Same initial dark state, on battery, AcerHelper
closed. The owner confirmed no built-in keyboard input during the wave and
flash interval. The test used only the Acer EC collections for lighting.

| Seconds from initial wake | Action or observation |
|---|---|
| 0 | Reapply 100% / 30 s on COL01, then set 100% on COL04. |
| 2 | Level 100, static green (`DA`). |
| 12 | Reapply on COL01, then select Wave (`C5`) via COL04. |
| 15, 27, 32 | Level 100, Wave. The control was dark by 32 s. |
| 34 | Reapply on COL01, then send the Eco palette index and `CD` via COL04. |
| 38, 46, 62 | Level 100, saved static mode (`DA`). |
| 66 | Level 0, active `C0`, saved `DA`. |

The final expiry was bracketed at 28–32 seconds after the last rearm.
The actual performance profile stayed Eco throughout. This verifies the
lighting sequence, not a real power-profile transition. The model also
reloaded a full 30 ticks with 0, 1, 18 or 30 ticks remaining. After the
trial both the COL01 getter and APGeAction confirmed the 30-second policy.
Rearm once per intentional change, never on periodic repaint or polling:
repeatedly reloading the countdown would prevent idle blanking.

The [offline timer codec](../Infrastructure/Vendors/Acer/AcerEcLightingTimer.cs)
accepts only recognised COL01 replies, a tested duration and a nonzero level
from the EC level table. Only level 100 was tested on hardware in this series.
Windows exposes Off (APGeAction), 10, 20 and 30 seconds in Options. The
duration setter verifies COL01 writes with a fresh query. When switching
from Off, APGeAction first enables the normal 30-second policy.

### Changing the timeout

The same COL01 request sets the duration in **seconds** at decimal byte 11.
`WithTimeout` preserves brightness; `Reapply` preserves both settings. The
EC copies the full byte without an apparent range check in this path. Only
the three nonzero durations below are allowed in the codec. A value of zero
takes a different branch; it is not a request for immediate blanking.

On 2026-12-28, on battery, with AcerHelper closed, each settings write was
verified by a new COL01 query. The test then applied 100% via COL04 to wake
the dark keys. Time was measured from the settings acknowledgement. Read
samples show the actual keyboard level (`80FE`) and mode (`80E1`).

| Duration | Reply byte 11 | Last lit sample (`64`, `DA`) | First dark sample (`00`, `C0`) |
|---|---|---|---|
| 10 s | `0A` | +8.02 s | +11.02 s |
| 20 s | `14` | +18.00 s | +21.01 s |
| 30 s (earlier control) | `1E` | +28.00 s | +32.01 s |

The original 100% / 30 s settings were restored in `finally`. COL01 read
back `64 00 1E 00` at offsets 9–12 and APGeAction returned `1E0000080000`.
Changing the duration for this session is established. Persistence across
reboot is unknown; the host EC initialises `05F2` to `1E` at `AAE6`.

## Power-on lighting before the OS

Static analysis of the same two receiver images and offline replay only.
No reboot or firmware write was performed. The owner's observed wave and
steady orange bar match the following sequence:

1. The reset vector jumps to `5A69` or `5A6D`. The startup loop clears
   internal data addresses `0000`–`07FF`, including `0490`, the mode saved
   across an idle timeout. It then jumps to `477F`.
2. Host EC call sites `B351` (conditional) and `BDE2` reach `DDFE` through
   `6A2E`. That routine sends its initial colour block, `C2`, then `CF`.
   An isolated `CF` previously produced the rainbow on the running laptop.
3. In both receiver images the `CF` handler at `143F` sets brightness to
   100, saved keyboard mode `0490=C5`, speed `01FE=09` and palette
   `00E6=06`. Renderer `1654` takes entry 6 at `398B + 6*6 = 39AF`:
   `00 D7 00 26 00 00`, the same orange intensities as entry 3. It calls
   the startup wave routine at `4907`. At `4A73` the receiver writes `C5`
   to both active and saved modes and reasserts speed 9.
4. In each image the model started with five different saved modes (`DA`,
   `C3`, `C5`, `D7`, `D9`) and a green palette. All led to the same
   startup defaults. The test covers the `CF` setup, palette load and
   final assignments, not the entire boot process.

No user-selectable pre-OS lighting setting was identified in the inspected
paths. Changing volatile COL04 state before shutdown cannot override these
assignments. A program can paint a different effect once the OS exposes
the EC device. That does not change what is displayed before the program runs.

## Evidence and unresolved commands

Source: the signed `BIOS_V1.53.fd` described in the [EC investigation](lighting-an18-61.md#static-ec-inspection-an18-61-bios-153).
Two embedded images at file offsets `27FA90` and `28FA90` have the identifying
HID descriptor `0CF2:5130` at `5384`, lengths and lighting targets matching
the device. The controller's running revision was not independently dumped.
Both images have matching keyboard/bar/secondary translation entries at
`1044/1063/1082`, setup dispatch at `110D`, render dispatch at `1611`, and
palette data. An offline partial 8051 model reproduced the five palette lookups
and the speed override for both images. The EC sender model generated the
seven paths `DDFE`, `DEE0`, `DF2A`, `DF74`, `E025`, `E1C5`, `E2A8`;
the receiver analysis also exposed commands beyond that sender's templates.

The following additional dispatch entries lack a verified user-facing meaning.
They are deliberately excluded from the codec and were not probed live.

| Selector | Setup / render | Static observation |
|---|---|---|
| `A9` | `148D` / direct jump `16C5` | No separate animation established |
| `C7` | `12C1` / `19A7` | Uses direction and speed |
| `CA` | `1317` / `1CDF` | Calls the output-control helper and uses speed |
| `CB` | `1340` / `1D97` | Uses an additional bounded parameter `01FF` |
| `CC` | `135F` / `1E33` | Uses speed table `3A5C` |
| `D0` | `1490` / `1F5E` | Shares a timing table with `D1` |
| `D2` | `14D0` / `21CD` | Separate phase counter |
| `D3` | `14EF` / `22B9` | Calls the renderer near `53A2` |
| `D4` | `150E` / `22D3` | Scales a timing-table value by five |

## Linux mapping (validated on Bazzite, 2026-12-30)

Linux has one hidraw node per physical HID device, not one per collection, so
the node is found by its parent `HID_ID` (`1025:174B`) and then matched by the
report descriptor: application collection usage page `FF00` / usage `02`,
report ID `0B`, 2-byte feature payload (3 bytes with the report ID) and
41-byte input/output payloads (42 bytes with the ID). The descriptor parser
is pinned by the real 612-byte AN18-61 descriptor.

`Col04Session.Linux.cs` uses `HIDIOCGFEATURE` / `HIDIOCSFEATURE` for the
three-byte feature reports and raw `write` / `read` for the 42-byte messages.
Reads wait on `poll` with the same 1.5 s deadline as Windows; unrelated
report IDs (the same node also carries hotkeys and EC replies) are skipped
without being treated as an acknowledgement. The node is opened shared with
the EC controller and the Turbo-key reader (`FileShare.ReadWrite`); the EC
controller's old exclusive open made both of those fail. The existing COL01
transport uses 65-byte feature reports and still serves the lighting timer
(90 ms post-set delay on feature `000A`).

The Linux backend wires `Col04Controller` for the Nitro AN18-61 with BIOS
`V1.53`, EC `1.8`, four zones and a lightbar; the old Linux ENE HID
transport was deleted rather than kept as a fallback. Testing on the
reference machine: `Col04Session.Send` read and wrote brightness, static
green (four zones, `100%`) through the EC, `SetLightingTimer` succeeded, and
the process opened only `/dev/hidraw4` — no ENE `0CF2:5130` node.

## Windows timing trial (0.41.3 local build)

With the app closed, six lighting reads (12 transfers) took about 551 ms
including session setup and cleanup with 20 ms pauses, 346 ms with 5 ms
pauses and 243 ms without pauses. The last run also saw delayed echoes.
These are individual read trials, not measured times for visible changes.
The worker now waits 5 ms after each matching acknowledgement before the
next payload, retaining 30 ms on open and 20 ms before leave.

When following the profile, queue the destination `80E6` index before the
profile port write. This preparation is best-effort: the profile writer
does not block on HID and a newer flash can supersede it. Only the normal
post-switch sequence sends `CD`, reasserting the index in case firmware
reset it. Whether staging removes the outgoing colour needs visual testing.

### ACK-only follow-up

With AcerHelper closed, read `8490`, `80F2`–`80F4`, `81FE` and `81FD` in
each session (12 transfers). All nine 5 ms sessions and three 2 ms sessions
returned `DA 00 FF 00 09 01` without discarded replies. At zero gap one
session hit the 1.5 s read timeout; a separate run returned the expected
values but discarded two unmatched replies. Exit and feature close succeeded.
Keep the 5 ms gap for general use. A matching echo cannot recover a lost reply.

One keyboard-only trial sent `00 80 E0` then `01 C5` with no gap after
acknowledgements. The mode ACK arrived 70 ms into the session; the owner saw
an immediate wave without flicker. After four seconds `DA` with the normal
5 ms gap restored static green. Before and after: `80FE=64`, `80E1=DA`,
`8490=DA`, first RGB `00 FF 00`. This tests only the immediate command,
not a full animation configuration, a profile change or a lightbar write.
