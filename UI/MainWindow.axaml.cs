using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AcerHelper.Infrastructure;
using AcerHelper.UI.ViewModels;

namespace AcerHelper.UI;

/// <summary>The one flyout window — a fixed-size "phone frame" holding an in-window navigation stack
/// (Home / Options / Lighting push over each other; see MainWindow.axaml). It never resizes at runtime
/// (resizing on X11 is async and races with repositioning => sideways jitter), so its anchored corner is
/// set once on open. That "never resizes" is now literal: the HEIGHT is locked to the Home page's natural
/// height on the first layout pass (see <see cref="LockFrameHeight"/>), so navigating to a shorter drawer
/// page can no longer shrink the frame — which is the owner's rule ("разницы по высоте быть не должно").
/// This holds the window behaviour: tray placement and foregrounding; light-dismiss is coordinated by
/// <see cref="FlyoutCoordinator"/>.
///
/// Open/close = plain <see cref="Window.Show"/>/<see cref="Window.Hide"/> (instant — no app-level reveal).
/// The in-window Home <-> drawer swap DOES animate (a 0.24 s push), and this class makes that motion cheap:
/// see <see cref="ArmSlideCache"/> for why the two page grids carry a <see cref="BitmapCache"/> for exactly
/// the duration of a slide and not a frame longer.</summary>
public partial class MainWindow : Window
{
    public bool IsOpen { get; private set; }

    private bool _destroying;   // set by Destroy() so the Closing handler lets a real close through (see below)
    private bool _frameHeightLocked;   // the fixed height has been measured and applied (see LockFrameHeight)
    private double _heightCandidate;   // last candidate this pass (see LockFrameHeight's stability rule)
    private int _stablePasses;         // consecutive passes that agreed on the candidate

    // ---- the push slide's render cache (see ArmSlideCache) ----
    // A shared BitmapCache instance is fine: BitmapCache caches per-compositor internally and the two page
    // grids live on the same compositor. Reusing it avoids re-allocating one per slide.
    private readonly BitmapCache _slideCacheMode = new();
    // Clears the cache once the slide has settled. A ONE-SHOT use of the app's shared timer primitive —
    // Stop() on the first tick — never a raw DispatcherTimer (which the suite forbids: it defaults to the
    // starvable Background priority). Restart() on each slide is what coalesces a rapid re-switch.
    private readonly PeriodicSchedule _slideCache;
    private MainViewModel? _navVm;   // the VM whose IsDrawerOpen drives the slide; subscribed in BindNavigation

    /// <summary>Set just before we programmatically open another of our windows (the calibration dialog)
    /// so the focus change isn't treated as a click "outside". One-shot.</summary>
    public bool SuppressDismiss { get; set; }

    /// <summary>When the flyout last hid itself. Lets a tray click toggle instead of reopening.</summary>
    public DateTime LastDismissedUtc { get; private set; } = DateTime.MinValue;

    public MainWindow()
    {
        InitializeComponent();

        // THE FRAME'S HEIGHT IS FIXED TO THE HOME PAGE'S CONTENT HEIGHT. The two page grids live in the one
        // card panel and are swapped by RenderTransform only, so BOTH stay in layout. While the window was
        // SizeToContent="WidthAndHeight" it measured the taller page, and a collapse-on-disarm fix made it
        // measure the ACTIVE one — which removed the blank bottom but made the window resize on every
        // navigation (Home is taller than Options), the owner's "разницы по высоте быть не должно". Height is
        // now locked to Home's own natural CONTENT height (its body's extent plus the chrome around it) once
        // that reading is stable, and then the window stops sizing to content (SizeToContent="Width"), so
        // nothing can change the height again. See LockFrameHeight — and note WHY it is the extent, not
        // HomePage.DesiredSize: Home's body is a ScrollViewer, whose reported height is a viewport, which is
        // the trap that made the drawer scroll.
        LayoutUpdated += LockFrameHeight;

        // The push slide's render cache (see ArmSlideCache): a one-shot timer that clears the cache once
        // the 0.24 s slide has settled. A hair longer than the transition plus a frame of slack.
        _slideCache = new PeriodicSchedule(DisarmSlideCache, TimeSpan.FromMilliseconds(SlideCacheMs), UiSchedule.Normal);

        // The slide is driven by IsDrawerOpen; arm the cache when it flips (BindNavigation subscribes once
        // the DataContext arrives — FlyoutCoordinator sets it as an object initializer, so this fires here).
        DataContextChanged += (_, _) => BindNavigation();

        // Hide, never destroy (unless torn down for a rebuild) — but never refuse the SESSION either: a close the
        // desktop initiated means it is going away, and cancelling that is what made KDE report "session end
        // cancelled by an application" and refuse to switch the machine off until the app was quit by hand.
        // Which reasons hide and which must go through is FlyoutClosePolicy's single decision.
        // The flyout is a tray panel: it must NOT take a taskbar entry. ShowInTaskbar/Topmost from the XAML do not
        // reach a live X11 window (measured — see WindowFlags), and without this the owner could minimise the flyout
        // from the taskbar and never get it back.
        Opened += (_, _) => { WindowFlags.Apply(this); MakeSurfaceReadableOnWayland(); };

        Closing += (_, e) =>
        {
            if (FlyoutClosePolicy.HideInsteadOfClose(_destroying, e.CloseReason))
            {
                e.Cancel = true;             // the tray rule: a window close hides the flyout, the app stays up
                CloseFlyout();
                return;
            }
            if (_destroying) return;         // our own teardown (a UI rebuild): this close is exactly the intent

            // Posted rather than invoked here: this handler runs inside the window's own close, and the teardown
            // it leads to (AppController.ExitApp -> desktop.Shutdown) closes the windows again. Letting this close
            // finish first keeps the two apart.
            Dispatcher.UIThread.Post(() => SessionEnding?.Invoke());
        };

        // The window's width is fixed and its height is locked to Home (LockFrameHeight), so its own size does
        // not change on navigation. The re-anchor on a size change is kept for the one genuine resize path —
        // the fan-curve editor is a separate window, but a future taller content (or the notification overlay's
        // own growth) must still keep the bottom-right corner put: the window is anchored by its top-left, so
        // growth would push the bottom off-screen and it grows upward instead.
        SizeChanged += (_, _) => { if (IsOpen) Reanchor(); };

        // A display change (undock, lid, resolution, DPI) can make Windows move the window under us; while
        // it is open, take the corner back. This is also the moment Avalonia's screen cache - empty since a
        // bad first read at logon - finally refills (see Reanchor).
        Screens.Changed += OnScreensChanged;

        // A click on the transparent shadow margin around the card (the Backdrop itself, not the card) is
        // a click "outside" the flyout -> dismiss, like clicking outside it.
        Backdrop.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, Backdrop)) BackgroundClicked?.Invoke();
        };

        // The bell's list dismisses on a click outside it. The dismiss layer is a sibling UNDER the list (see
        // the XAML), so a press that reaches it cannot have landed on the list itself — no hit-testing against
        // the panel is needed, and a press on the Install button, on an expanding row or on the changelog's
        // scrollbar stays with the list. The command is a one-way close, never the bell's toggle: an outside
        // click must not open a list that is already away.
        NotificationDismissLayer.PointerPressed += (_, _) =>
        {
            if (DataContext is MainViewModel vm) vm.CloseNotificationsCommand.Execute(null);
        };
    }

    /// <summary>Raised when the user clicks the transparent margin around the card (outside the flyout).</summary>
    public event Action? BackgroundClicked;

    /// <summary>Raised when the DESKTOP is ending the session and this window is being closed for good (KDE's
    /// logout, Windows' session end) — never for a close that only hides the flyout.
    ///
    /// The app has to exit on it, and nothing else will do that for us: the lifetime is OnExplicitShutdown and the
    /// tray keeps the process alive with no window at all, so an app that merely stops showing a window stays
    /// running — which the session manager reports as the application refusing to quit.</summary>
    public event Action? SessionEnding;

    public void MarkDismissed() => LastDismissedUtc = DateTime.UtcNow;

    /// <summary>Show at the tray corner (instant — no reveal animation).</summary>
    public void Open()
    {
        IsOpen = true;
        if (!IsVisible) Show();
        UpdateLayout();          // force a layout pass so Bounds is real before we anchor
        Reanchor();

        // Grab focus AFTER the window is mapped, not synchronously inside Open(): doing it in the same call
        // as Show() loses the race (the HWND isn't ready to take foreground yet), so a hotkey-opened flyout
        // came up unfocused and thus never got Activated -> Deactivated never fired -> clicking outside
        // didn't dismiss it. Posting defers the grab to after the map completes.
        Dispatcher.UIThread.Post(ForceForeground, DispatcherPriority.Input);
        StartOutsideWatch();     // dismiss on outside click even if we never got focus (hotkey opens unfocused)
    }

    public void CloseFlyout()
    {
        if (!IsOpen) return;
        IsOpen = false;
        StopOutsideWatch();
        Hide();                  // hide instantly (no fade-out)
    }

    /// <summary>Really close and dispose the window (bypassing the hide-on-close behaviour), unhooking the
    /// low-level mouse hook first. Used when the app rebuilds its UI for a live language switch.</summary>
    public void Destroy()
    {
        Screens.Changed -= OnScreensChanged;
        CloseFlyout();           // hide + unhook the outside-click mouse hook
        _slideCache.Stop();      // a pending disarm must not fire against a torn-down tree
        _slideCache.Dispose();
        UnbindNavigation();
        _destroying = true;      // let the Closing handler perform a real close this time
        Close();
    }

    // ---- the push slide's render cache ----
    //
    // WHY. The Home <-> drawer swap is a 0.24 s RenderTransform transition over two full-card trees that carry
    // several ExperimentalAcrylicBorder cards each. Without a cache, every animated frame re-samples the acrylic
    // and re-rasterizes the clip — the owner's "переключает экран, но как-то дёргано, как-будто поводов для
    // тормозов нет" (there is no logical cost at all; the cost was the re-render). Avalonia's compositor honours
    // Visual.CacheMode: with a BitmapCache the subtree is drawn into an offscreen layer once and blitted per
    // frame (ServerCompositionVisualCache.Draw + ServerCompositionVisual.Render's PreSubgraph "draw from cache
    // and skip rendering"), and a RenderTransform change is a compositor transform that does NOT invalidate that
    // layer (ServerCompositionVisual.DirtyInputs: transform fields never set _contentChanged). So the slide
    // becomes ~2 rasterizations (arm + disarm) and ~14 texture blits instead of ~15 full re-renders.
    //
    // WHY SCOPED TO THE SLIDE, NOT ALWAYS-ON. A cache bakes its layer, so text is grayscale-antialiased and the
    // acrylic material is fixed for the frames it covers (BitmapCache.EnableClearType defaults false; the layer
    // is created at Root.Scaling, so it is still DPR-sharp — only subpixel AA is lost). That is invisible for a
    // quarter-second of motion and would be wrong for the static page the user then reads. So the cache is set
    // when the slide starts and cleared once it has settled, and the page sits at full fidelity the rest of the
    // time. The window shows/hides instantly and its content on open/close is NOT cached.
    private const int SlideCacheMs = 300;   // the 0.24 s transition plus a frame of slack

    private void BindNavigation()
    {
        UnbindNavigation();
        if (DataContext is MainViewModel vm)
        {
            _navVm = vm;
            _navVm.PropertyChanged += OnNavigationChanged;
        }
    }

    private void UnbindNavigation()
    {
        if (_navVm != null) _navVm.PropertyChanged -= OnNavigationChanged;
        _navVm = null;
    }

    /// <summary>The push began (IsDrawerOpen flipped): cache both animated page trees for the duration of the
    /// slide, then clear the cache. Restart coalesces a rapid re-switch into one fresh window — the transition
    /// itself restarts on each class change too, so clearing after the last one is exactly right.</summary>
    private void OnNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.IsDrawerOpen)) return;
        ArmSlideCache();
    }

    private void ArmSlideCache()
    {
        HomePage.CacheMode = _slideCacheMode;
        DrawerPage.CacheMode = _slideCacheMode;
        _slideCache.Restart();
    }

    private void DisarmSlideCache()
    {
        _slideCache.Stop();              // one shot: the first tick is the whole job
        HomePage.CacheMode = null;
        DrawerPage.CacheMode = null;
    }

    /// <summary>Locks the window's height to the HOME page's own CONTENT height, once that reading is stable, and
    /// then stops content-sizing the height so navigation can never change it. The frame is therefore exactly as
    /// tall as the main screen needs for the rest of the session — the owner's rule ("высота осталась как на
    /// главном экране") — and the drawer pages are laid out to fill or fit it.
    ///
    /// WHY NOT <c>HomePage.DesiredSize</c>. Home's BODY is a <c>ScrollViewer</c>, and a scroll-viewer reports the
    /// VIEWPORT it was handed, not the content it wants: the first version of this fix pinned one viewport short,
    /// so BOTH pages scrolled — measured on the owner's box, Home clipped ~87 px and the undervolt/Tuning drawer
    /// ~154 px (the owner's "у тебя скролл на экране с даунвольтом"). Home's natural height is its body's
    /// scrollable content EXTENT (<c>HomeScroll.Extent.Height</c>) plus the chrome around that body, and the
    /// chrome is exactly what the window adds beyond the body's viewport (<c>Bounds.Height − viewport</c>).
    ///
    /// WHY STABLE, THEN MONOTONIC. The sections are built and populated over the first passes and the extent grows
    /// with them, so an early reading is undercounted: the candidate must hold for two consecutive passes before
    /// it is pinned, which is what stops the initial build from pinning a half-populated Home. But some rows arrive
    /// AFTER that — the battery card's power-source row is filled by an off-thread Acer EC read that lands whenever
    /// it lands (see <c>AppController.RefreshPowerSource</c>), and it was measured appearing after the lock and
    /// clipping the bottom of Home. The hook is therefore kept and the height is allowed to GROW to a later, larger
    /// candidate; it is never allowed to SHRINK, which is what still makes navigation height-neutral (Home stays in
    /// layout while a drawer is shown, so its extent — and the candidate — is unchanged by a drawer).
    ///
    /// WHY LayoutUpdated. Home must be laid out at least once for the reading to be real (the constructor reads
    /// (0,0)). A rebuild for a live language switch builds a new window (see FlyoutCoordinator/RebuildForLanguage),
    /// so there is no second measurement on this instance.</summary>
    private void LockFrameHeight(object? sender, EventArgs e)
    {
        var extent = HomeScroll.Extent.Height;       // Home's body content — what it actually wants to show
        var viewport = HomeScroll.Viewport.Height;   // how much of that body the frame currently shows
        var frame = Bounds.Height;                   // window height this pass
        if (extent <= 0 || viewport <= 0 || frame <= 0) return;   // no real measurement yet
        // Home's natural height, capped to the working area so a tall page scrolls instead of running off
        // the bottom of the display (measured: 1399 DIP of content against a 1185 DIP Wayland work area).
        var candidate = Math.Min(frame - viewport + extent, MaxFrameHeightDip());

        if (_frameHeightLocked)
        {
            // A LATE row made Home taller than what we pinned. Grow to fit it - up to the cap - and never
            // shrink (see the summary).
            if (candidate > Height + 0.5) { Height = candidate; if (IsOpen) Reanchor(); }
            return;
        }

        if (Math.Abs(candidate - _heightCandidate) > 0.5)
        {
            _heightCandidate = candidate;   // still growing (sections loading): restart the agreement count
            _stablePasses = 0;
            return;
        }
        if (++_stablePasses < 2) return;

        _frameHeightLocked = true;
        Height = _heightCandidate;
        SizeToContent = SizeToContent.Width; // stop content-sizing HEIGHT: it can never change again
        if (IsOpen) Reanchor();              // the pinned size is what the corner should be measured against
    }

    /// <summary>The tallest the frame may be, in DIP, so it fits the screen's working area. On native
    /// Wayland the screens are already logical (the render surface is scaled separately); on X11 the area
    /// can arrive in device pixels, which PopupPlacement.SpaceOf decides between.</summary>
    private double MaxFrameHeightDip()
    {
        if (!TryGetAnchorGeometry(out var workingArea, out var screenBounds, out var scaling))
            return double.PositiveInfinity;
        var areaHeightDip = scaling != RenderScaling
            ? workingArea.Height
            : PopupPlacement.SpaceOf(workingArea, screenBounds, scaling) == PopupPlacement.AreaSpace.LogicalPixels
                ? workingArea.Height
                : workingArea.Height / (scaling > 0 ? scaling : 1.0);
        return Math.Max(320, areaHeightDip - 2 * 20);   // the same 20 DIP gap the anchoring uses
    }

    /// <summary>Native Wayland has no blur-behind the way this app's acrylic tint assumes, so the 80% surface
    /// lets a bright page show through the text. Keep the theme colour and raise its alpha on that backend only.</summary>
    private void MakeSurfaceReadableOnWayland()
    {
        if (!PlatformInfo.IsWayland(this)) return;
        if (Root.Background is ISolidColorBrush brush)
            Root.Background = new SolidColorBrush(Color.FromArgb(0xF2, brush.Color.R, brush.Color.G, brush.Color.B));
    }

    /// <summary>Put the frame's bottom-right corner where it belongs - on every open, on a height change, and
    /// when the session's screens change.
    ///
    /// THE TOOLKIT'S SCREEN LIST CAN BE EMPTY FOR THE LIFE OF THE PROCESS. Avalonia builds its screen list on
    /// the first read and rebuilds it only when the display mode changes (WM_DISPLAYCHANGE). A process the
    /// logon task starts while the desktop is still coming up can enumerate ZERO monitors; if the resolution
    /// then never changes, the cached list stays empty. This method used to return in that state, so the
    /// flyout stayed wherever Windows had put the never-placed HWND - CW_USEDEFAULT, the top-left cascade,
    /// measured at (38,38) on the owner's machine - on every open, for the whole session. A process started
    /// later, with the desktop ready, enumerates normally; that is why a dev run placed correctly while the
    /// installed instance did not.
    ///
    /// So when Avalonia reports no screen, the geometry comes from Win32 instead: the primary monitor's work
    /// and output rectangles are read live on every call (no cache), and the window's own DIP-to-device
    /// factor still comes from RenderScaling. When Avalonia does have a screen, its numbers are used
    /// unchanged.
    ///
    /// WHICH SPACE THE WORKING AREA ARRIVES IN IS MEASURED, NOT ASSUMED - because it is not a property of the
    /// display, it is a property of what the toolkit happens to report.
    ///
    /// This used to hard-code the factor. The first measurement said WorkingArea.Width comes back as 2752 on
    /// a 3440-wide output, i.e. LOGICAL units, so the area was multiplied by the scale; the unconverted
    /// arithmetic had put the flyout at x=2142 instead of 2830, a quarter of the screen short of the corner,
    /// which read as "the window sits near the middle". Then the SAME session reported the same area as 3440
    /// - DEVICE pixels - and that multiplication asked for x=3690: past the right edge, and the flyout came
    /// up off the screen. Nothing about the display, the scale or the layout had changed; only what the
    /// toolkit reported. So the space is now OBSERVED: PopupPlacement.SpaceOf compares the area against the
    /// output's own rectangle (Screen.Bounds, the one report that is the same in both spaces), and
    /// PopupPlacement.Settle places the window there, reads its position back, and falls back to the other
    /// space if the compositor moved it. A 1.0-scale session is unaffected either way (both candidates are
    /// the same corner there), and on the Windows TFM none of this differs from before.
    ///
    /// (THE SAME DISAGREEMENT IS NOT ONLY HERE: popups and the two CenterOwner modals are placed by the
    /// toolkit and land wrong on this session for the same reason - the correction for those, and the
    /// measurement it comes from, is in PopupPlacement.cs, which is the sibling of this method.)</summary>
    private void Reanchor()
    {
        // A Wayland toplevel's position belongs to the compositor: there is no protocol request to move it,
        // and the toolkit's Position setter is a no-op on that backend. Anchoring is an X11/Windows idea.
        if (PlatformInfo.IsWayland(this)) return;
        if (!TryGetAnchorGeometry(out var workingArea, out var screenBounds, out var scale)) return;
        var w = (int)(Bounds.Width * scale);
        var h = (int)(Bounds.Height * scale);
        if (w <= 0 || h <= 0) return;
        var gap = (int)(20 * scale);   // 20 DIP visual gap from the screen corner (card is no longer margined)
        Position = PopupPlacement.Settle(
            workingArea, screenBounds, new PixelSize(w, h), gap, scale,
            place: ask => { Position = ask; return Position; }).Position;
    }

    /// <summary>The working area, output rectangle and DIP-to-device factor to anchor against, or false when
    /// no usable geometry exists at all (nothing can be placed then). See <see cref="Reanchor"/> for why the
    /// Win32 fallback is not just belt-and-braces.</summary>
    private bool TryGetAnchorGeometry(out PixelRect workingArea, out PixelRect screenBounds, out double scale)
    {
        if ((Screens.Primary ?? Screens.All.FirstOrDefault()) is { } screen)
        {
            workingArea = screen.WorkingArea;
            screenBounds = screen.Bounds;
            scale = screen.Scaling;
            return true;
        }

        if (OperatingSystem.IsWindows() && TryGetPrimaryMonitor(out workingArea, out screenBounds))
        {
            // Both rectangles are already device pixels (the monitor API is physical and this process is
            // per-monitor DPI aware), so only the window's own size still needs the factor.
            scale = RenderScaling > 0 ? RenderScaling : 1.0;
            return true;
        }

        workingArea = default;
        screenBounds = default;
        scale = 1.0;
        return false;
    }

    /// <summary>The primary monitor's work and output rectangles in device pixels, read live from Win32. The
    /// primary output's origin is (0,0), so the point query names it without enumerating monitors. Internal
    /// rather than private so the tests can assert the fallback against the real machine.</summary>
    internal static bool TryGetPrimaryMonitor(out PixelRect workingArea, out PixelRect screenBounds)
    {
        workingArea = default;
        screenBounds = default;
        var monitor = MonitorFromPoint(default, MonitorDefaultToPrimary);
        if (monitor == IntPtr.Zero) return false;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info)) return false;
        workingArea = ToPixelRect(info.rcWork);
        screenBounds = ToPixelRect(info.rcMonitor);
        return workingArea.Width > 0 && workingArea.Height > 0;
    }

    private static PixelRect ToPixelRect(RECT r)
        => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        if (IsOpen) Reanchor();
    }

    private void ForceForeground()
    {
        Activate();
        if (!OperatingSystem.IsWindows()) return;
        if (TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return;

        var fg = GetForegroundWindow();
        var fgThread = GetWindowThreadProcessId(fg, out _);
        var thisThread = GetCurrentThreadId();
        var attached = fgThread != thisThread && AttachThreadInput(thisThread, fgThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            SetActiveWindow(hwnd);
            SetFocus(hwnd);
        }
        finally { if (attached) AttachThreadInput(thisThread, fgThread, false); }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    // ---- outside-click dismiss (Windows) ----
    // The flyout can open WITHOUT focus (from the Nitro global hotkey), so Deactivated never fires and a
    // click outside wouldn't dismiss it. A low-level mouse hook sees clicks anywhere while open and dismisses
    // when they land outside the window — independent of focus. Active only while the flyout is open.
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;

    private IntPtr _mouseHook;
    private LowLevelMouseProc? _mouseProc;   // keep the delegate alive so the GC can't collect the callback

    /// <summary>Suspend/resume the outside-click watch — used while we show our own modal (the fan-curve
    /// editor) so interacting with it isn't treated as a click "outside" that dismisses the flyout.</summary>
    public void SetOutsideWatch(bool on) { if (on) StartOutsideWatch(); else StopOutsideWatch(); }

    private void StartOutsideWatch()
    {
        if (!OperatingSystem.IsWindows() || _mouseHook != IntPtr.Zero) return;
        _mouseProc = MouseHookProc;
        _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, GetModuleHandleW(null), 0);
    }

    private void StopOutsideWatch()
    {
        if (_mouseHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
        _mouseProc = null;
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (int)wParam is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
        {
            int x = Marshal.ReadInt32(lParam);       // MSLLHOOKSTRUCT.pt.x (screen px, offset 0)
            int y = Marshal.ReadInt32(lParam, 4);    //                 .pt.y (offset 4)
            // "Outside" means outside EVERYTHING we own. Avalonia opens dropdowns/pickers (the colour picker,
            // combo boxes, tooltips) as separate popup HWNDs that can extend past the main window — a click
            // there must NOT dismiss. Treat any HWND belonging to our process as "inside".
            if (IsOpen && !PointInWindow(x, y) && !PointInOurProcess(x, y))
                Dispatcher.UIThread.Post(() => BackgroundClicked?.Invoke());
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private bool PointInWindow(int px, int py)
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        var s = screen?.Scaling ?? (RenderScaling > 0 ? RenderScaling : 1.0);
        int w = (int)(Bounds.Width * s), h = (int)(Bounds.Height * s);
        var p = Position;
        return px >= p.X && px < p.X + w && py >= p.Y && py < p.Y + h;
    }

    // Does the click land on a window owned by THIS process (main window OR any Avalonia popup — colour
    // picker, combo dropdown, tooltip)? Those popups are separate top-level HWNDs, so the main-window rect
    // check alone misses them and a click there would wrongly dismiss the flyout.
    private static bool PointInOurProcess(int px, int py)
    {
        var hwnd = WindowFromPoint(new POINT { X = px, Y = py });
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == GetCurrentProcessId();
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint MonitorDefaultToPrimary = 1;

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandleW(string? lpModuleName);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
}
