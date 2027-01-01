using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using StayView.Core;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace StayView;

sealed class OverlayChrome : Window
{
    const uint ReassertBrowseZOrderMessage = 0x8002;
    readonly Grid root = new();
    readonly Border backdropLayer = new(){IsHitTestVisible=false};
    readonly Border stripBar = new(){IsHitTestVisible=false,CornerRadius=new CornerRadius(12),BorderThickness=new Thickness(1)};
    readonly Canvas canvas = new();
    readonly Canvas adornmentLayer = new(){IsHitTestVisible=false};
    readonly OverviewSession session;
    readonly Settings settings;
    readonly Action<nint> showOptions;
    readonly Native.WndProc procedure;
    readonly nint originalProc;
    readonly DockView tilesView;
    readonly OverlappedPresenter presenter;
    // Desktop-card preview thumbnails, keyed by source window so a repositioning pass
    // reuses each registration instead of unregistering and re-registering it (which
    // blinks every preview whenever any window moves). Each source belongs to exactly
    // one desktop, so it maps to at most one card thumbnail.
    readonly Dictionary<nint, nint> desktopThumbBySource = [];
    readonly List<(DesktopInfo Desktop, Native.RECT Picture)> pictures = [];
    Native.RECT work;
    double scale = 1;
    bool pinned;
    bool surfaceReady;
    string pictureSignature = "";
    int transitionVersionSeen;
    public nint Handle { get; }
    // Keep the overview underneath its floating panel, including during reflows.
    public nint FloatingPanel { get; set; }
    nint ZOrderTarget => FloatingPanel != 0 && Native.IsWindowVisible(FloatingPanel) ? FloatingPanel : -1;
    public bool IsDragging => tilesView.IsDragging;
    // Screen rectangle of the desktop bar. Focused windows are kept out of it.
    public Native.RECT StripBarBounds { get; private set; }
    public nint HitSource(Native.POINT screen)
    {
        if(!Native.IsWindowVisible(Handle)||!Native.GetWindowRect(Handle,out var bounds))return 0;
        if(screen.X<bounds.Left||screen.X>=bounds.Right||screen.Y<bounds.Top||screen.Y>=bounds.Bottom)return 0;
        return tilesView.HitSource(screen);
    }
    // WM_QUERYENDSESSION: Windows is about to end the session (shutdown/sign-out).
    public event Action? SessionEnding;
    // WM_ENDSESSION with wParam FALSE: the shutdown/sign-out was cancelled.
    public event Action? SessionEndCancelled;
    [DllImport("user32.dll")] static extern bool ReplyMessage(nint result);
    public bool? DockSideOf(nint h) => tilesView.DockSideOf(h);
    public void PresetDockSide(nint h, bool left) => tilesView.PresetDockSide(h, left);
    public event Action? ToggleRequested;
    public event Action<int>? TrayMessage;
    public event Action<nint>? TileActivated;
    public event Action<nint>? DockedTileClicked;
    public event Action<nint>? TileClose;
    public event Action<nint>? TilePinToggle;
    public event Action<nint>? PinGestureCompleted;
    public event Action<nint, Native.POINT>? TileDragMoved;
    public event Action? TileDragEnded;
    public Func<nint, Native.POINT, bool>? FocusedDock { get; set; }
    // Bar highlight for a focused-window drag the canvas does not own (title-bar or native move).
    public void SetDockHover(bool over) => stripBar.BorderBrush = over ? GlassAppearance.ActiveBrush() : GlassAppearance.StripEdgeBrush();
    public event Action? OverviewPointerDown;
    // A left press on empty overview canvas (no tile hit) — used to return to the grid
    // while browsing, without stealing presses that land on a tile (so tiles stay draggable).
    public event Action? BackgroundPressed;
    public event Action? InteractionStarted;
    public event Action? TileDragStarted;
    public Func<nint, Native.POINT, bool>? ExternalTileDrop { get => tilesView.ExternalDrop; set => tilesView.ExternalDrop = value; }
    // A desktop card was double-clicked: pop that desktop out (with the work rect for placement).
    public event Action<DesktopInfo, Native.RECT>? DesktopPopoutRequested;
    // Change background was chosen for a desktop card. The handoff to Windows' own
    // picker needs the overview's z-order and foreground state, which TrayApp owns.
    public event Action<DesktopInfo>? DesktopBackgroundRequested;
    // Single vs double click on a desktop card. Add a short grace period after the
    // Windows double-click interval because WinUI can deliver the second tap slightly
    // after the native threshold under load.
    readonly DispatcherTimer switchTimer = new() { Interval = TimeSpan.FromMilliseconds(Math.Max(500d, Native.GetDoubleClickTime() + 150d)) };
    Guid pendingSwitch;
    readonly Dictionary<Guid,Border> desktopCards = [];

    public OverlayChrome(OverviewSession session, Settings settings, Action<nint> showOptions)
    {
        this.session = session; this.settings=settings;this.showOptions=showOptions;
        Title = "Taskview++";
        canvas.RequestedTheme = ElementTheme.Dark;
        canvas.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        root.Children.Add(backdropLayer);root.Children.Add(canvas);root.Children.Add(adornmentLayer);Content = root;
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Native.DisableDwmScreenFrame(Handle);
        presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsAlwaysOnTop = true;
        // SetBorderAndTitleBar(false,false) still leaves a classic dialog-frame style on
        // some Windows App SDK builds. Remove those native frame bits while still hidden.
        Native.MakeOverviewTrueBorderless(Handle);
        // The overview is permanently full-surface. Clear any native region once while
        // hidden; repeating SetWindowRgn during every reflow invalidates the HWND and can
        // expose a raw/black background frame while the compositor catches up.
        Native.SetWindowRgn(Handle, 0, false);
        // Cosmetic only. Some Windows App SDK / shell combinations return
        // E_NOTIMPL here even though the HWND already has WS_EX_TOOLWINDOW.
        // Never let that optional switcher hint prevent StayView from starting.
        try { AppWindow.IsShownInSwitchers = false; }
        catch (NotImplementedException) { }
        Native.SetWindowLongPtr(Handle, -20, (nint)(Native.GetWindowLongPtr(Handle, -20).ToInt64() | 0x80));
        procedure = WndProc;
        originalProc = Native.SetWindowLongPtr(Handle, -4, Marshal.GetFunctionPointerForDelegate(procedure));
        tilesView = new DockView(Handle, canvas, adornmentLayer, session, settings);
        tilesView.DockHover += SetDockHover;
        tilesView.TileActivated += h => TileActivated?.Invoke(h);
        tilesView.DockedTileClicked += h => DockedTileClicked?.Invoke(h);
        tilesView.BackgroundPressed += () => BackgroundPressed?.Invoke();
        tilesView.InteractionStarted += () => InteractionStarted?.Invoke();
        tilesView.TileDragStarted += () => TileDragStarted?.Invoke();
        tilesView.TileClose += h => TileClose?.Invoke(h);
        tilesView.TilePinToggle += h => TilePinToggle?.Invoke(h);
        tilesView.PinGestureCompleted += h => PinGestureCompleted?.Invoke(h);
        tilesView.TileDragMoved += (h,p) => TileDragMoved?.Invoke(h,p);
        tilesView.TileDragEnded += () => TileDragEnded?.Invoke();
        tilesView.FocusedDock = (h,p) => FocusedDock?.Invoke(h,p) ?? false;
        cardZoomTimer.Tick += (_, _) => CardZoomTick();
        switchTimer.Tick += (_, _) => { switchTimer.Stop(); var id = pendingSwitch; if (id != Guid.Empty) { bool ok=session.ChangeDesktop(() => session.Desktops.Switch(id)); Log.Write($"[desktop] card switch {id} -> {(ok?"ok":"FAILED")} now={session.Desktops.Current}"); } };
        ApplyAppearance();
        Closed += (_, _) => { StopCardZoom(); switchTimer.Stop(); tilesView.Dispose(); ClearDesktopThumbnails(); if (session.Active) session.Exit(); };
    }
    nint WndProc(nint h, uint msg, nint wp, nint lp)
    {
        if (TrayIcon.HandleOwnerDraw(msg,lp,out var menuResult)) return menuResult;
        if (msg == 0x11) // WM_QUERYENDSESSION
        {
            // Answer first: inside an inter-process SendMessage COM refuses outbound calls
            // (RPC_E_CANTCALLOUT_ININPUTSYNCCALL), which blanked Explorer folders and desktops.
            ReplyMessage(1);
            try { SessionEnding?.Invoke(); } catch (Exception ex) { Log.Write("[workspace] shutdown save failed: " + ex.Message); }
            return 1;
        }
        if (msg == 0x16 && wp == 0) { try { SessionEndCancelled?.Invoke(); } catch { } } // WM_ENDSESSION: shutdown cancelled
        if (msg == 0x312) { ToggleRequested?.Invoke(); return 0; }
        if (msg == 0x8001) { TrayMessage?.Invoke((int)(lp.ToInt64() & 0xffff)); return 0; }
        if (msg == ReassertBrowseZOrderMessage) { KeepBelowBrowsed(); return 0; }
        if(msg is 0x201 or 0x204 or 0x207)OverviewPointerDown?.Invoke();
        if (msg == 0x21)
        {
            // MA_NOACTIVATE stops the native click activation, but WinUI's island can still
            // finish a focus/activation handoff after this callback. Reassert the browse
            // z-order on the next message-loop turn, after that handoff has settled.
            if (browsed.Count != 0)
            {
                // WinUI can raise this HWND after WM_MOUSEACTIVATE returns. Reveal the
                // parked full-size DWM copies for that handoff turn so even a late raise
                // cannot produce a blank hole before the posted z-order repair executes.
                tilesView.ShowBrowseFallback(browsed,FocusedBrowsed(),pinnedBrowsed);
                Native.PostMessage(h, ReassertBrowseZOrderMessage, 0, 0);
            }
            return 3;
        }
        // WM_ACTIVATE while browsing: MA_NOACTIVATE only stops the click itself. WinUI's
        // island still focuses (and so activates) this HWND on a tile press, and activation
        // raises the opaque canvas over the browsed window whose tile is suppressed — the
        // "focused window vanishes when you drag another tile" bug. Put the canvas straight
        // back underneath the browsed window; the reconciler re-focuses it after the gesture.
        if (msg == 0x06 && (wp.ToInt64() & 0xffff) != 0)
        {
            KeepBelowBrowsed();
            // Leave the parked full-size copies visible until the posted pass. WinUI may
            // complete activation AFTER this callback and raise the canvas again; suppressing
            // them here would reopen the exact one-frame blank-hole race we are guarding.
            tilesView.ShowBrowseFallback(browsed,FocusedBrowsed(),pinnedBrowsed);
            // Doing this only inside WM_ACTIVATE is racy: Windows/WinUI may complete the
            // activation after our SetWindowPos and raise the opaque canvas again. The
            // posted pass is authoritative once activation has actually completed.
            Native.PostMessage(h, ReassertBrowseZOrderMessage, 0, 0);
        }
        if (msg == 0x14)
        {
            // Before the first XAML frame exists, give USER32 a deterministic dark surface.
            // Once composition is live, report the erase handled WITHOUT repainting black:
            // click/move/reflow invalidations otherwise flash this GDI fill through acrylic.
            if (!surfaceReady)
            {
                Native.GetClientRect(h, out var r);
                Native.FillRect(wp, ref r, Native.GetStockObject(4));
            }
            return 1;
        }
        return Native.CallWindowProc(originalProc, h, msg, wp, lp);
    }
    public void Render(nint monitor, IReadOnlyList<Tile> tiles, string hotkey,
        IReadOnlyList<nint> shownSources,IReadOnlySet<nint> pinnedSources)
    {
        if (IsDragging) return;
        // Install the arriving desktop's logical presentation before the one
        // render. Do not first publish an empty grid and then expand it again.
        browsed.Clear();browsed.AddRange(shownSources);
        pinnedBrowsed.Clear();pinnedBrowsed.UnionWith(pinnedSources.Where(browsed.Contains));
        var nextWork = Native.WorkArea(monitor);
        bool geometryChanged = !work.Equals(nextWork);
        work = nextWork;
        if (geometryChanged)
            AppWindow.MoveAndResize(new RectInt32(work.Left, work.Top, work.Width, work.Height));
        scale = Math.Max(1, Native.GetDpiForWindow(Handle) / 96d);
        // Deliberately NOT ClearDesktopThumbnails() here. The desktop-card previews are DWM
        // registrations against this HWND, not XAML children, so they survive the canvas
        // rebuild below. Tearing all of them down on every reflow and re-registering them
        // blinked every preview on each tile drop/dock/undock/grid return. Resetting the
        // signature makes UpdateDesktopPictures reposition every preview onto the rebuilt
        // cards, reusing each registration and unregistering only sources that have left.
        pictureSignature = "";
        canvas.Children.Clear();
        canvas.Width = work.Width / scale; canvas.Height = work.Height / scale;
        adornmentLayer.Width=canvas.Width;adornmentLayer.Height=canvas.Height;
        backdropLayer.Width=canvas.Width;backdropLayer.Height=canvas.Height;
        BuildDesktopStrip();
        // A zoom ended by the rebuild recomposed into the OLD card positions; force the
        // recompose below onto the new ones.
        pictureSignature = "";
        var options = new Button { Content = "⚙", Width=36, Height=32, Padding=new Thickness(0),
            Background = GlassAppearance.SurfaceBrush2(settings.GlassOpacity), Foreground = GlassAppearance.PrimaryBrush(),
            CornerRadius = new CornerRadius(7), BorderThickness=new Thickness(0) };
        AutomationPropertiesName(options,"Settings");
        options.Click += (_, _) => showOptions(Handle);
        Add(options, 14, 14);
        // No on-canvas exit button: Esc dismisses the overview, and the tray menu (or the
        // Exit button in Options) quits the app.
        bool changed=session.DesktopTransitionVersion!=transitionVersionSeen;
        var transition=changed?session.DesktopTransition:DesktopTransitionMode.Appear;
        transitionVersionSeen=session.DesktopTransitionVersion;
        tilesView.SetBrowsePresentation(browsed,Array.Empty<nint>(),FocusedBrowsed(),pinnedBrowsed);
        tilesView.Render(tiles, work, scale, transition,changed && transition!=DesktopTransitionMode.FlyIn);
        root.UpdateLayout();
        surfaceReady = true;
        if (!Native.IsWindowVisible(Handle))
        {
            AppWindow.Show(false);
            // WinUI may rewrite presenter styles during an actual Show. Reassert the real
            // borderless HWND state only then; doing frame/style work on every tile reflow
            // needlessly invalidates the full desktop-sized surface.
            Native.MakeOverviewTrueBorderless(Handle);
        }
        if (!pinned) pinned = session.Desktops.PinOwnWindow(Handle);
        if (browsed.Count == 0)
        {
            // Grid is up: WinUI can drop the native TOPMOST bit when a previously hidden
            // AppWindow is shown. Reassert the presenter state after Show so the overview
            // grid remains above every source HWND until a tile is clicked.
            if (!presenter.IsAlwaysOnTop) presenter.IsAlwaysOnTop = true;
            Native.SetWindowPos(Handle, ZOrderTarget, 0, 0, 0, 0, 0x13);
        }
        // While browsing, the overview deliberately stays NOTOPMOST behind the focused
        // window. Re-asserting topmost here — which every mid-browse reflow used to do —
        // put the opaque canvas over that window while its tile was still suppressed, so
        // the window the user was working in simply vanished. Pin it directly beneath.
        else KeepBelowBrowsed();
        // Start any desktop-delivery transition only after the refreshed overview has
        // actually been shown and its z-order/composition state is settled. Starting it
        // inside Render() made short animations race the Show() pass and appear invisible.
        tilesView.StartPreparedTransition();
        LowerSmallSources();
        UpdateDesktopPictures();
    }
    // Browsing: a clicked window must sit in front of the overview, so the overlay
    // drops its always-on-top and stops holding sources at the bottom.
    public void DropTopmost()
    {
        // The canvas is about to sit behind the focused window; any hover glow left
        // showing would be stranded there as a ghost outline.
        tilesView.ClearHover();
        presenter.IsAlwaysOnTop = false;
        Native.SetWindowPos(Handle, -2, 0, 0, 0, 0, 0x13); // HWND_NOTOPMOST
    }
    // The window currently browsed in front of this overview (0 when the grid is up).
    // Render consults it so a reflow that happens mid-browse — a tile dropped, docked or
    // undocked on the canvas still visible around the focused window — never re-raises
    // the overview over that window or lowers it to the bottom of the z-order.
    // Up to two windows browsed in front of this overview, primary (foreground) first.
    readonly List<nint> browsed = new();
    readonly HashSet<nint> pinnedBrowsed = new();
    string browseGuardSignature = "";
    public void SetBrowsedSource(nint source) => SetBrowsed(source == 0 ? Array.Empty<nint>() : new[] { source });
    public Task AnimateWindowsAsync(IReadOnlyDictionary<nint, Native.RECT> bounds, bool expanding)
        => tilesView.AnimateWindowsAsync(bounds, expanding);
    public void CancelWindowAnimation() => tilesView.CancelWindowAnimation();
    public void CommitWindowAnimation() => tilesView.CommitWindowAnimation();
    public void ShowExternalDragPreview(nint source,Native.POINT point)=>tilesView.ShowExternalDragPreview(source,point);
    public void ClearExternalDragPreview()=>tilesView.ClearExternalDragPreview();
    public void SetBrowsed(IReadOnlyList<nint> sources,IReadOnlyCollection<nint>? pinnedSources=null)
    {
        browsed.Clear(); browsed.AddRange(sources.Where(s => s != 0).Distinct());
        pinnedBrowsed.Clear();
        if(pinnedSources!=null)pinnedBrowsed.UnionWith(pinnedSources.Where(browsed.Contains));
        if(browsed.Count==0)
        {
            browseGuardSignature="";
            tilesView.SetBrowsePresentation(browsed,browsed,0,pinnedBrowsed);
            return;
        }
        KeepBelowBrowsed();
    }
    public void ReassertBrowseZOrder()
    {
        if (browsed.Count == 0 || !Native.IsWindowVisible(Handle)) return;
        // Mouse/activation messages already queue a deferred repair. The periodic
        // check must not send another z-order request every tick.
        KeepBelowBrowsed();
    }
    public void RefreshBrowseGeometry()
    {
        if (browsed.Count == 0 || !Native.IsWindowVisible(Handle)) return;
        tilesView.RefreshBrowseGeometry(browsed,FocusedBrowsed(),pinnedBrowsed);
    }
    nint FocusedBrowsed()
    {
        var fg=Native.GetForegroundWindow();
        var root=fg==0?0:Native.GetAncestor(fg,3);
        var focused=browsed.FirstOrDefault(b=>b==fg||b==root);
        // Our canvas/options/popout can transiently own foreground while the browse remains
        // live. Keep the logical primary thick in that handoff instead of making every frame
        // look unfocused for one turn.
        return focused!=0?focused:browsed.Contains(session.Selected)?session.Selected:0;
    }
    // Keep the canvas below EVERY browsed real HWND without changing the real windows'
    // order relative to one another. Windows already puts the foreground source on top;
    // forcing primary/secondary order ourselves during a native move fights that activation
    // and was a source of intermittent disappear/reappear cycles.
    void KeepBelowBrowsed()
    {
        if (browsed.Count == 0) return;
        if (!Native.IsWindowVisible(Handle))
        {
            tilesView.SetBrowsePresentation(browsed,Array.Empty<nint>(),FocusedBrowsed(),pinnedBrowsed);
            return;
        }
        var live = browsed.Where(s=>Native.IsWindow(s)&&Native.IsWindowVisible(s)&&!Native.IsIconic(s)).ToList();
        if (live.Count == 0)
        {
            LowerSmallSources();
            tilesView.SetBrowsePresentation(browsed,Array.Empty<nint>(),0,pinnedBrowsed);
            return;
        }
        if (presenter.IsAlwaysOnTop) presenter.IsAlwaysOnTop = false;
        // Never let the canvas join the topmost band. Pinned windows are HWND_TOPMOST; inserting
        // the canvas directly below a pin put the canvas itself in that band, so the next click
        // on it (making it foreground) lifted it ABOVE the pins - the real pin vanished behind
        // the overview, only its thumbnail fallback showed, and clicks on that re-fronted
        // windows in a loop. The canvas leaves the band and sits below the lowest NORMAL
        // browsed source; pins stay above it by being topmost.
        if ((Native.GetWindowLongPtr(Handle, -20).ToInt64() & 8) != 0)
            Native.SetWindowPos(Handle, -2, 0, 0, 0, 0, 0x13); // HWND_NOTOPMOST
        var normal = live.Where(s => (Native.GetWindowLongPtr(s, -20).ToInt64() & 8) == 0).ToList();
        if (normal.Count > 0)
        {
            // Find the lowest browsed source in the CURRENT OS z-order, then insert the canvas
            // directly beneath it. This preserves whichever source the user just clicked/moved.
            var lowest = normal[0];
            for (int i = 1; i < normal.Count; i++) if (Native.IsAbove(lowest, normal[i])) lowest = normal[i];
            if (!Native.IsAbove(lowest, Handle))
                Native.SetWindowPos(Handle, lowest, 0, 0, 0, 0, 0x13);
        }

        // Uncloaking can raise a parked source after Render's one-off lowering.
        // Maintain both sides of the invariant while focused windows/pins are up.
        LowerSmallSources();
        // Hard invariant: a miniature is suppressed only if its real source is demonstrably
        // above this opaque overview RIGHT NOW. If Windows/WinUI is still settling z-order,
        // leave that miniature visible at the real HWND rectangle until the posted retry.
        var safe=live.Where(s=>Native.IsAbove(s,Handle)).ToList();
        tilesView.SetBrowsePresentation(browsed,safe,FocusedBrowsed(),pinnedBrowsed);
        var unsafeSources=live.Where(s=>!safe.Contains(s)).ToList();
        var signature=string.Join(",",unsafeSources);
        if(signature!=browseGuardSignature)
        {
            browseGuardSignature=signature;
            if(unsafeSources.Count>0)
                Log.Write($"[browse-guard] overlay {Handle} kept thumbnail fallback for {string.Join(",",unsafeSources)}; fg={Native.GetForegroundWindow()}");
        }
    }
    // Re-summon the grid on top and push every source back to the bottom of the z-order.
    public void RaiseTopmost()
    {
        if (!Native.IsWindowVisible(Handle)) return;
        if (!presenter.IsAlwaysOnTop) presenter.IsAlwaysOnTop = true;
        Native.SetWindowPos(Handle, ZOrderTarget, 0, 0, 0, 0, 0x13);
        LowerSmallSources();
    }
    public void CancelDesktopGesture()=>tilesView.CancelDesktopGesture();

    // Rendering replaces the card tree. Let XAML finish dispatching the press first.
    int switchRequest;
    void QueueDesktopChange(Func<bool> change)
    {
        int request=++switchRequest;
        int version=session.DesktopTransitionVersion;
        DispatcherQueue.TryEnqueue(()=>{
            if(request!=switchRequest || !session.Active || version!=session.DesktopTransitionVersion)return;
            bool ok=session.ChangeDesktop(change);
            Log.Write($"[desktop] card change={ok} now={session.Desktops.Current}");
        });
    }
    void BuildDesktopStrip()
    {
        StopCardZoom();
        cardGeometry.Clear();
        pictures.Clear();
        desktopCards.Clear();
        var desktops = session.Desktops.List();
        if (desktops.Count == 0) desktops = [new(session.Desktops.Current, "Current desktop", true)];
        bool canCreateDesktop=session.Desktops.Available;
        double gap = 28;
        const double requestedAddWidth=28;
        // Desktops sit snug against the centred + card (tiny gap); desktops keep the wider gap between each other.
        const double AddCardGap=6;
        var stripLayout=Tiler.DesktopStripLayout(desktops.Count,canCreateDesktop,canvas.Width,gap,requestedAddWidth,AddCardGap);
        double width=stripLayout.CardWidth,addWidth=stripLayout.AddWidth;
        double height = width * 9 / 16;
        double cardTop=settings.DesktopStripPosition==DesktopStripPosition.Bottom?Math.Max(20,canvas.Height-height-22):20;
        double labelTop=settings.DesktopStripPosition==DesktopStripPosition.Bottom?cardTop-16:cardTop+height+7;
        // Full-width glass bar behind the cards, inside the strip's no-drop reservation.
        double barTop=settings.DesktopStripPosition==DesktopStripPosition.Bottom?labelTop-9:8;
        double barBottom=settings.DesktopStripPosition==DesktopStripPosition.Bottom?canvas.Height-8:labelTop+20;
        stripBar.Width=Math.Max(1,canvas.Width-16);stripBar.Height=Math.Max(1,barBottom-barTop);
        Add(stripBar,8,barTop);
        // Dock lanes: one either side of the desktop cards, clear of the ⚙ button when the
        // bar is on top. The same outer margin is reserved on both sides so the two lanes
        // are equally wide and a docked mini is the same size on either of them. CardGap
        // is the clear channel that keeps the nearest docked mini off the cards.
        const double CardGap=96;
        double dockOuter=settings.DesktopStripPosition==DesktopStripPosition.Top?62:20;
        double cardsLeft=stripLayout.GroupLeft,cardsRight=stripLayout.GroupRight;
        int laneTop=work.Top+(int)Math.Round(cardTop*scale),laneHeight=(int)Math.Round(height*scale);
        StripBarBounds=new Native.RECT(work.Left+(int)Math.Round(8*scale),work.Top+(int)Math.Round(barTop*scale),(int)Math.Round(stripBar.Width*scale),(int)Math.Round(stripBar.Height*scale));
        tilesView.SetStrip(
            StripBarBounds,
            new Native.RECT(work.Left+(int)Math.Round(dockOuter*scale),laneTop,Math.Max(0,(int)Math.Round((cardsLeft-CardGap-dockOuter)*scale)),laneHeight),
            new Native.RECT(work.Left+(int)Math.Round((cardsRight+CardGap)*scale),laneTop,Math.Max(0,(int)Math.Round((canvas.Width-dockOuter-CardGap-cardsRight)*scale)),laneHeight));
        if(canCreateDesktop)
        {
            double addHeight=Math.Min(height,28);
            var plus=new TextBlock {
                Text="+",FontSize=18,FontWeight=Microsoft.UI.Text.FontWeights.Normal,
                Foreground=GlassAppearance.PrimaryBrush(),HorizontalAlignment=HorizontalAlignment.Center,
                VerticalAlignment=VerticalAlignment.Center,TextAlignment=TextAlignment.Center
            };
            var addCard=new Border {
                Width=addWidth,Height=addHeight,Child=plus,CornerRadius=new CornerRadius(7),
                BorderThickness=new Thickness(2),BorderBrush=GlassAppearance.EdgeBrush(),
                Background=GlassAppearance.SurfaceBrush2(Math.Max(35,settings.GlassOpacity-20))
            };
            AutomationPropertiesName(addCard,"New desktop");
            addCard.PointerPressed+=(_,e)=>{
                if(!e.GetCurrentPoint(addCard).Properties.IsLeftButtonPressed)return;
                switchTimer.Stop();pendingSwitch=Guid.Empty;e.Handled=true;
                QueueDesktopChange(()=>session.Desktops.Create());
            };
            Add(addCard,stripLayout.AddLeft,cardTop+(height-addHeight)/2);
        }

        for (int desktopIndex=0; desktopIndex<desktops.Count; desktopIndex++)
        {
            double left=stripLayout.DesktopLefts[desktopIndex];
            var desktop=desktops[desktopIndex];
            var picture = new Grid {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 26, 32, 44)), CornerRadius = new CornerRadius(8) };
            var wallpaper = desktop.Wallpaper;
            if (string.IsNullOrWhiteSpace(wallpaper))
                wallpaper = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallPaper", "") as string ?? "";
            if (System.IO.File.Exists(wallpaper))
            {
                try { picture.Children.Add(new Image { Source = new BitmapImage(new Uri(wallpaper)), Stretch = Stretch.UniformToFill }); }
                catch (Exception ex) { Log.Write("Wallpaper: " + ex.Message); }
            }
            // A Border has no Button focus/pressed chrome, so the only blue mark
            // is this tight rounded selection outline on the active miniature.
            // The live preview is inset by the same amount, because DWM paints over XAML.
            double edge = desktop.Current ? 3 : 2;
            var card = new Border { Width = width, Height = height, Child = picture,
                CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(edge),
                BorderBrush = new SolidColorBrush(desktop.Current ? Windows.UI.Color.FromArgb(255, 109, 175, 255) : Microsoft.UI.Colors.Transparent),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 26, 32, 44)) };
            AutomationPropertiesName(card, desktop.Name);
            var target = desktop;
            if(target.Id!=Guid.Empty)desktopCards[target.Id]=card;
            // With popout moved to right-click, a left press switches at once. Not Tapped:
            // Tapped waits for the release on the same element, and any reflow between press
            // and release rebuilds this strip, so the click was lost and had to be repeated.
            card.PointerPressed += (_, e) => {
                if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
                switchTimer.Stop();pendingSwitch=Guid.Empty;
                if (target.Current || target.Id == session.Desktops.Current) return;
                e.Handled = true;
                QueueDesktopChange(()=>target.Id!=session.Desktops.Current && session.Desktops.Switch(target.Id));
            };
            // Right-click is now the direct popout gesture for an alternate desktop.
            // Mark it handled so WinUI does not also open the old context flyout.
            card.RightTapped += (_, e) => {
                switchTimer.Stop();pendingSwitch=Guid.Empty;
                if (!target.Current && target.Id != session.Desktops.Current)
                { e.Handled=true; DesktopPopoutRequested?.Invoke(target, work); }
            };
            // The current desktop cannot be popped out, so retain its management menu.
            if (session.Desktops.Available && target.Id != Guid.Empty && target.Current)
                card.ContextFlyout = DesktopMenu(target,desktopIndex,desktops.Count);
            Add(card, left, cardTop);
            // Tiny uppercase monospace (terminal) label under/over each desktop card.
            var label = new TextBlock { Text = desktop.Name.ToUpperInvariant(), FontSize = 7,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"), CharacterSpacing = 60,
                Foreground = GlassAppearance.SecondaryBrush(),
                Width = width, TextAlignment = TextAlignment.Center };
            Add(label, left, labelTop);
            // Hover zoom (see CardHover).
            if (target.Id != Guid.Empty)
            {
                cardGeometry[target.Id] = (card, label, left, cardTop, width, height, desktop);
                card.PointerEntered += (_, _) => { if (!IsDragging) CardHover(target.Id); };
                card.PointerExited += (_, _) => { if (cardZoomPending == target.Id || cardZoomId == target.Id) CardHover(Guid.Empty); };
            }
            pictures.Add((desktop, new Native.RECT(work.Left + (int)((left + edge) * scale), work.Top + (int)((cardTop + edge) * scale),
                Math.Max(1, (int)((width - 2 * edge) * scale)), Math.Max(1, (int)((height - 2 * edge) * scale)))));
        }
    }
    public void FlashDesktopCard(Guid id)
    {
        if(id==Guid.Empty||!desktopCards.TryGetValue(id,out var card))return;
        var normalBrush=card.BorderBrush;
        var normalThickness=card.BorderThickness;
        card.BorderBrush = GlassAppearance.DesktopCloseGlowBrush();
        card.BorderThickness = new Thickness(3);
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(180)};
        timer.Tick+=(_,_)=>{
            timer.Stop();
            // A reflow may have rebuilt the strip while the flash was active. Only restore
            // this Border if it is still the current visual for that desktop id.
            if(desktopCards.TryGetValue(id,out var current)&&ReferenceEquals(current,card))
            {
                card.BorderBrush=normalBrush;
                card.BorderThickness=normalThickness;
            }
        };
        timer.Start();
    }

    MenuFlyout DesktopMenu(DesktopInfo desktop,int index,int count)
    {
        var menu=new MenuFlyout();GlassAppearance.StyleGreyMenu(menu);
        MenuFlyoutItem Item(string text,Action action)
        {
            var item=new MenuFlyoutItem{Text=text,Foreground=GlassAppearance.MenuWhiteBrush()};
            item.Click+=(_,_)=>action();return item;
        }
        // A desktop can only be closed when Windows has somewhere else to put its
        // windows. Left/right actions exist only when a neighbour exists in that direction.
        if(count>1)menu.Items.Add(Item("Close",()=>{
            switchTimer.Stop();pendingSwitch=Guid.Empty;
            session.RemoveDesktop(desktop.Id);
        }));
        if(!desktop.Current)menu.Items.Add(Item("Pop out",()=>DesktopPopoutRequested?.Invoke(desktop,work)));
        menu.Items.Add(Item("Change background",()=>ChangeDesktopBackground(desktop)));
        if(index<count-1)menu.Items.Add(Item("Move right",()=>MoveDesktop(desktop.Id,index+1)));
        if(index>0)menu.Items.Add(Item("Move left",()=>MoveDesktop(desktop.Id,index-1)));
        return menu;
    }
    void MoveDesktop(Guid id,int index)
    {
        switchTimer.Stop();pendingSwitch=Guid.Empty;
        if(session.Desktops.MoveDesktop(id,index))session.Reflow();
    }
    void ChangeDesktopBackground(DesktopInfo desktop)
    {
        switchTimer.Stop();pendingSwitch=Guid.Empty;
        DesktopBackgroundRequested?.Invoke(desktop);
    }
    static void AutomationPropertiesName(DependencyObject target, string name)
        => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(target, name);

    public void UpdateDesktopPictures()
    {
        if (!Native.IsWindowVisible(Handle) || IsDragging) return;
        var windows = session.DesktopWindows();
        var next = string.Join("|", windows.Select(w => {
            Native.GetWindowRect(w.Handle, out var r);
            return $"{w.Handle}:{w.Minimized}:{r.Left},{r.Top},{r.Width},{r.Height}:{session.Desktops.WindowDesktop(w.Handle)}";
        }));
        if(next == pictureSignature) return;
        pictureSignature = next;
        var screen = Native.MonitorBounds(Native.MonitorFromWindow(Handle, 2));
        var live = new HashSet<nint>();
        foreach (var (desktop, picture) in pictures)
            ComposeDesktop(desktop, desktop.Id == cardZoomId && cardZoomPicture is { } zoomed ? zoomed : picture, windows, screen, live);
        // Drop only the previews whose source is no longer shown (closed, minimized, moved
        // to another desktop, or off-screen), leaving every reused registration in place.
        foreach (var gone in desktopThumbBySource.Keys.Where(k => !live.Contains(k)).ToList())
        { Native.DwmUnregisterThumbnail(desktopThumbBySource[gone]); desktopThumbBySource.Remove(gone); }
    }
    // Composite one desktop's windows (live DWM thumbnails) into its card's picture rect.
    // Whether a window is shown in a desktop's card: not minimized, and owned by that desktop.
    bool BelongsTo(DesktopInfo desktop, StayView.Core.AppWindow w)
    {
        if (Native.IsIconic(w.Handle)) return false;
        if (desktop.Id == Guid.Empty) return session.Desktops.IsCurrent(w.Handle);
        // Realtek Audio Console was observed returning Guid.Empty at (40,32); treating that
        // as "all desktops" produced Desktop 1's solid blue top-left blob. Unknown desktop
        // ownership is omitted rather than composited into every real desktop card.
        var id = session.Desktops.WindowDesktop(w.Handle);
        return id != Guid.Empty && id == desktop.Id;
    }
    // prefiltered: `windows` already holds only this desktop's non-minimized windows (the
    // per-frame zoom path), so the cross-process desktop lookup is skipped.
    void ComposeDesktop(DesktopInfo desktop, Native.RECT picture, IReadOnlyList<StayView.Core.AppWindow> windows, Native.RECT screen, HashSet<nint> live, bool prefiltered = false)
    {
            // Reverse EnumWindows' front-to-back order for correct composition.
            foreach (var w in windows.Reverse())
            {
                if (!prefiltered && !BelongsTo(desktop, w)) continue;
                if (!Native.GetWindowRect(w.Handle, out var source) || !source.Intersects(screen)) continue;
                // Reuse this source's existing registration; only register once. Tearing
                // every thumbnail down and rebuilding it each pass blinked all previews
                // whenever any single window moved or animated.
                if (!desktopThumbBySource.TryGetValue(w.Handle, out var thumb))
                {
                    if (Native.DwmRegisterThumbnail(Handle, w.Handle, out thumb) != 0) continue;
                    desktopThumbBySource[w.Handle] = thumb;
                }
                var dest = new Native.RECT(
                    picture.Left + (int)Math.Round((source.Left - screen.Left) * picture.Width / (double)screen.Width),
                    picture.Top + (int)Math.Round((source.Top - screen.Top) * picture.Height / (double)screen.Height),
                    Math.Max(1, (int)Math.Round(source.Width * picture.Width / (double)screen.Width)),
                    Math.Max(1, (int)Math.Round(source.Height * picture.Height / (double)screen.Height)));
                var clip = DockView.Intersect(dest, picture);
                if (clip.Width < 1 || clip.Height < 1) continue;
                Native.DwmQueryThumbnailSourceSize(thumb, out var size);
                if (size.X < 1 || size.Y < 1) continue;
                var crop = new Native.RECT((int)((clip.Left - dest.Left) * size.X / (double)dest.Width),
                    (int)((clip.Top - dest.Top) * size.Y / (double)dest.Height),
                    Math.Max(1, (int)(clip.Width * size.X / (double)dest.Width)), Math.Max(1, (int)(clip.Height * size.Y / (double)dest.Height)));
                var props = new Native.THUMBNAIL { Flags = 31, Destination = new(clip.Left - work.Left, clip.Top - work.Top, clip.Width, clip.Height),
                    Source = crop, Visible = true, Opacity = 255, SourceClientOnly = false };
                if (Native.DwmUpdateThumbnailProperties(thumb, ref props) == 0) live.Add(w.Handle);
            }
    }

    // Hover zoom for desktop cards: after a short dwell the card (and its live previews)
    // eases out to a larger preview growing away from the bar; leaving it eases it back.
    // Clicking while zoomed still switches (the card Border itself grows, so Tapped fires).
    // Canvas tiles under the enlarged card are hidden (DWM would draw them over the XAML).
    readonly FrameTimer cardZoomTimer = new();
    readonly Dictionary<Guid,(Border Card,UIElement Label,double Left,double Top,double Width,double Height,DesktopInfo Desktop)> cardGeometry = [];
    Guid cardZoomId, cardZoomPending;
    Spring cardZoom;
    double cardZoomTarget;
    long cardZoomPendingSince, cardZoomLast;
    Native.RECT? cardZoomPicture;
    bool cardZoomOthersHidden;
    IReadOnlyList<StayView.Core.AppWindow> cardZoomWindows = [];
    const double CardZoomScale = 1.3, CardZoomDelayMs = 120;

    void CardHover(Guid want)
    {
        if (want != Guid.Empty && want == cardZoomId) { cardZoomTarget = 1; cardZoomPending = Guid.Empty; }
        else
        {
            if (cardZoomId != Guid.Empty) cardZoomTarget = 0;
            if (want != cardZoomPending) { cardZoomPending = want; cardZoomPendingSince = Environment.TickCount64; }
        }
        if ((cardZoomId != Guid.Empty || cardZoomPending != Guid.Empty) && !cardZoomTimer.IsEnabled) { cardZoomLast = Environment.TickCount64; cardZoomTimer.Start(); }
    }
    void CardZoomTick()
    {
        long now = Environment.TickCount64;
        double dt = Math.Max(0, now - cardZoomLast); cardZoomLast = now;
        if (cardZoomId != Guid.Empty)
        {
            if (!cardGeometry.TryGetValue(cardZoomId, out var g)) { StopCardZoom(); return; }
            cardZoom.Step(cardZoomTarget, dt / 1000);
            double e = Math.Clamp(cardZoom.Value, 0, 1);
            var (zl, zt, zw, zh) = CardZoomRect(g.Left, g.Top, g.Width, g.Height);
            double l = g.Left + (zl - g.Left) * e, t = g.Top + (zt - g.Top) * e, w = g.Width + (zw - g.Width) * e, h = g.Height + (zh - g.Height) * e;
            Canvas.SetLeft(g.Card, l); Canvas.SetTop(g.Card, t); g.Card.Width = w; g.Card.Height = h;
            g.Label.Opacity = 1 - e;
            var cardScreen = new Native.RECT(work.Left + (int)Math.Round(l * scale), work.Top + (int)Math.Round(t * scale), (int)Math.Round(w * scale), (int)Math.Round(h * scale));
            double edge = g.Card.BorderThickness.Left;
            cardZoomPicture = new Native.RECT(cardScreen.Left + (int)(edge * scale), cardScreen.Top + (int)(edge * scale),
                Math.Max(1, cardScreen.Width - (int)(2 * edge * scale)), Math.Max(1, cardScreen.Height - (int)(2 * edge * scale)));
            // Thicker frame ring around the enlarged card, fading with the zoom; the tiles
            // under card + ring are hidden (DWM would draw over the XAML).
            PlaceCardRing(l, t, w, h, e);
            int pad = (int)Math.Ceiling(CardRingInset * scale);
            tilesView.SetCoverArea(e > .001 ? new Native.RECT(cardScreen.Left - pad, cardScreen.Top - pad, cardScreen.Width + 2 * pad, cardScreen.Height + 2 * pad) : null);
            var screen = Native.MonitorBounds(Native.MonitorFromWindow(Handle, 2));
            ComposeDesktop(g.Desktop, cardZoomPicture.Value, cardZoomWindows, screen, [], prefiltered: true);
            // Neighbouring cards' live previews (DWM, drawn over all XAML) would paint over the
            // enlarged card; hide them while it is out. EndCardZoom's recompose re-shows them.
            if (e > .001 && !cardZoomOthersHidden)
            {
                cardZoomOthersHidden = true;
                var own = cardZoomWindows.Select(w => w.Handle).ToHashSet();
                foreach (var (source, thumb) in desktopThumbBySource)
                    if (!own.Contains(source)) { var hide = new Native.THUMBNAIL { Flags = 8, Visible = false }; Native.DwmUpdateThumbnailProperties(thumb, ref hide); }
            }
            if (cardZoomTarget == 0 && cardZoom.Settled(0)) EndCardZoom();
            else if (cardZoomTarget == 1 && cardZoom.Settled(1) && cardZoomPending == Guid.Empty) { cardZoom.Value = 1; cardZoom.Velocity = 0; cardZoomTimer.Stop(); }
            return;
        }
        if (cardZoomPending == Guid.Empty) { cardZoomTimer.Stop(); return; }
        if (now - cardZoomPendingSince < CardZoomDelayMs || !cardGeometry.ContainsKey(cardZoomPending)) return;
        cardZoomId = cardZoomPending; cardZoomPending = Guid.Empty;
        cardZoom.Reset(); cardZoomTarget = 1;
        // Filter once (cross-process desktop lookups); frames then only recompute positions.
        var zoomedDesktop = cardGeometry[cardZoomId].Desktop;
        cardZoomWindows = session.DesktopWindows().Where(w => BelongsTo(zoomedDesktop, w)).ToList();
        cardZoomOthersHidden = false;
        Canvas.SetZIndex(cardGeometry[cardZoomId].Card, 200);
    }
    // Enlarged card: centred on the card, growing away from the bar, kept on the canvas.
    (double Left, double Top, double Width, double Height) CardZoomRect(double left, double top, double width, double height)
    {
        double w = Math.Min(width * CardZoomScale, canvas.Width * .225), h = w * height / Math.Max(1, width);
        double l = Math.Clamp(left + width / 2 - w / 2, 8, Math.Max(8, canvas.Width - 8 - w));
        double t = settings.DesktopStripPosition == DesktopStripPosition.Bottom ? top + height - h : top;
        return (l, Math.Max(0, t), w, h);
    }
    Border? cardRing;
    const double CardRingGap = 3, CardRingThickness = 4, CardRingInset = CardRingGap + CardRingThickness;
    void PlaceCardRing(double left, double top, double width, double height, double amount)
    {
        if (cardRing?.Parent == null)
        {
            cardRing = new Border { BorderThickness = new Thickness(CardRingThickness), CornerRadius = new CornerRadius(13),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(245, 30, 70, 150)),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), IsHitTestVisible = false };
            Canvas.SetZIndex(cardRing, 199);
            canvas.Children.Add(cardRing);
        }
        cardRing.Width = width + 2 * CardRingInset; cardRing.Height = height + 2 * CardRingInset;
        Canvas.SetLeft(cardRing, left - CardRingInset); Canvas.SetTop(cardRing, top - CardRingInset);
        cardRing.Opacity = amount;
        cardRing.Visibility = amount > .01 ? Visibility.Visible : Visibility.Collapsed;
    }
    void EndCardZoom()
    {
        if (cardRing != null) cardRing.Visibility = Visibility.Collapsed;
        if (cardGeometry.TryGetValue(cardZoomId, out var g))
        {
            Canvas.SetLeft(g.Card, g.Left); Canvas.SetTop(g.Card, g.Top); g.Card.Width = g.Width; g.Card.Height = g.Height;
            g.Label.Opacity = 1; Canvas.SetZIndex(g.Card, 0);
        }
        cardZoomId = Guid.Empty; cardZoom.Reset(); cardZoomPicture = null; cardZoomOthersHidden = false;
        tilesView.SetCoverArea(null);
        pictureSignature = "";           // recompose the card back at its normal size
        UpdateDesktopPictures();
    }
    void StopCardZoom()
    {
        cardZoomTimer.Stop(); cardZoomPending = Guid.Empty;
        if (cardZoomId != Guid.Empty) EndCardZoom();
    }
    void ClearDesktopThumbnails() { foreach (var t in desktopThumbBySource.Values) Native.DwmUnregisterThumbnail(t); desktopThumbBySource.Clear(); }
    public void ApplyAppearance() {
        GlassAppearance.ApplyBackdrop(this,settings);
        backdropLayer.Background=GlassAppearance.OverviewBackdropBrush(settings);
        stripBar.Background=GlassAppearance.StripBrush(settings);
        stripBar.BorderBrush=GlassAppearance.StripEdgeBrush();
    }
    public void KeepAbove() {
        // Z-order maintenance is unnecessary during a tile drag and can force extra
        // composition work in the middle of the pointer stream.
        if(!Native.IsWindowVisible(Handle) || IsDragging || session.DragActive)return;
        if (!presenter.IsAlwaysOnTop) presenter.IsAlwaysOnTop = true;
        Native.SetWindowPos(Handle,ZOrderTarget,0,0,0,0,0x13);
        LowerSmallSources();
        var foreground=Native.GetForegroundWindow();
        if(foreground!=Handle)tilesView.Select(foreground);
    }
    void LowerSmallSources()
    {
        // DWM thumbnails are the interactive small windows. Keep the real source
        // HWNDs at the bottom of the normal z-order while Overview is active so a
        // stationary source can never cover/fight the moving thumbnail. This is
        // z-order only: no source position or size changes, and PlacementStore
        // restores the original order/topmost state when Overview exits.
        // The browsed window is the one the user is working in, in front of the overview;
        // it is never sent to the bottom by a reflow that happens while it is focused.
        session.KeepSourcesBehind(Handle,tilesView.Sources,browsed);
    }
    // Drop tiles whose source window has closed, so no clickable ghost is left behind.
    public void PruneDeadTiles() => tilesView.PruneDead();
    public void ApplyRegion() { } // No holes, ever.
    public void Hide() { StopCardZoom(); browsed.Clear(); pinnedBrowsed.Clear(); tilesView.SetSuppressed(browsed); tilesView.Clear(); ClearDesktopThumbnails(); AppWindow.Hide(); }
    void Add(UIElement element, double x, double y) { Canvas.SetLeft(element, x); Canvas.SetTop(element, y); canvas.Children.Add(element); }
}
