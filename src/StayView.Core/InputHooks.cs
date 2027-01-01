using System.Runtime.InteropServices;
namespace StayView.Core;

// The first Esc must start in an open overview. Its normal action can dismiss
// the grid before the second key-down reaches the hook.
public sealed class EscapeSequence
{
    public const uint IntervalMs=600;
    uint? first;
    bool held;
    public void Cancel()=>first=null;
    public void Release()=>held=false;
    public bool Press(uint time,bool overview,bool plain)
    {
        if(held)return false;
        held=true;
        bool quit=plain && first is uint start && unchecked(time-start)<=IntervalMs;
        first=plain && overview && !quit ? time : null;
        return quit;
    }
}
public sealed class InputHooks : IDisposable
{
    readonly nint hwnd;
    readonly Settings settings;
    readonly Native.HookProc keyCallback;
    readonly Native.HookProc mouseCallback;
    nint hook, mouseHook;
    bool fallback, spaceHeld, escapeHeld, active;
    volatile bool winKeyDown; // Win held, tracked by the keyboard hook for Win+drag
    // Only while browsing (a real window focused in front of the overview) does the mouse
    // hook watch the focused window. Title bars shrink directly; client double-clicks
    // are checked asynchronously for empty background. Controls keep their native input.
    bool browsing;
    public bool Browsing { get => browsing; set {
        if(browsing!=value){lastDown=0; GestureVersion++; pendingClient=0;}
        if(!value && dragArmed && dragButton==2) swallowRightRelease=true;
        browsing = value;
        if (!value) { CancelRightHold(); dragArmed = false; dragging = false; dragButton=0; }
    } }
    public long GestureVersion { get; private set; }
    // Counts new user intent even while the grid is up or a focus animation is pending.
    public long InteractionVersion { get; private set; }
    bool lastWasCaption, lastWasClient;
    nint pendingClient;
    Native.POINT pendingFirst, pendingSecond;
    public event Action<nint, Native.POINT, Native.POINT, long>? ClientDoubleClick;
    long lastDown;
    nint lastDownTarget;
    bool swallowRelease;
    Native.POINT lastDownPoint;
    public Func<bool>? IsActive;
    public Func<nint,bool>? IsPinnedWindow;
    // The overview's own HWNDs. A right-hold on one resolves to the tile underneath.
    public Func<nint,bool>? IsOverviewWindow;
    public Func<Native.POINT,nint>? OverviewPinTarget;
    // The window a left-drag may move (the one currently browsed).
    public Func<nint>? BrowsedWindow;
    public Func<nint,bool>? IsBrowsedWindow;
    // Builds, once per drag, the clamp that keeps the dragged window off the desktop bar.
    public Func<nint,Func<Native.RECT,Native.RECT>?>? StripClampFor;
    Func<Native.RECT,Native.RECT>? dragClamp;
    public event Action<nint>? WindowDragged;
    // A focused-window drag passed the threshold (fires once per drag, on the hook thread).
    public event Action<nint>? WindowDragStarted;
    public bool IsDragging => dragArmed;
    static readonly nuint DragSentinel = 0x53565744; // "SVWD": marks our own replayed click
    const int DragThreshold = 6;
    nint dragTarget;
    Native.POINT dragStart;
    Native.RECT dragOrigin;
    bool dragArmed, dragging, dragLogged;
    // 1 = explicit Win+left drag, 2 = right-button hold drag. Right-drag deliberately
    // ignores the child HWND under the pointer so a focused host can still be moved while
    // the cursor is over an embedded app owned by another process.
    int dragButton;
    bool swallowRightRelease;
    // Long enough to remain distinct from an ordinary context-menu click, but short
    // enough to feel like a deliberate hold instead of an unexplained frozen button.
    const int PinHoldMilliseconds=900;
    System.Threading.Timer? rightHoldTimer;
    int rightHoldGeneration;
    volatile bool rightHoldTriggered;
    volatile bool rightDragAllowed;
    bool rightHoldMoved;
    readonly EscapeSequence escapeSequence=new();
    public event Action? Escape;
    public event Action? ExitRequested;
    public event Action? Toggle;
    public event Action<nint>? PinToggle;
    public event Action<nint>? TaskbarInvoked;
    public event Action? TaskbarPressed;
    nint taskbarPreviousForeground;
    bool taskbarPress;
    public event Action<nint>? DoubleClick; // the browsed/foreground window that was double-clicked
    public event Action<int>? DesktopDirection;
    public string HotkeyText { get; private set; } = "Ctrl + Win + Space";
    public InputHooks(nint hwnd, Settings settings)
    {
        this.hwnd = hwnd; this.settings=settings; keyCallback = Keyboard; mouseCallback = Mouse; Register(settings);
        hook = Native.SetWindowsHookEx(13, keyCallback, Native.GetModuleHandle(null), 0);
        mouseHook = Native.SetWindowsHookEx(14, mouseCallback, Native.GetModuleHandle(null), 0);
        if (hook == 0 && fallback) HotkeyText = "Use tray (hotkey unavailable)";
    }
    nint Mouse(int code, nint wp, nint lp)
    {
        if (code < 0) return Native.CallNextHookEx(mouseHook, code, wp, lp);
        uint msg = (uint)wp;
        var mouse = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lp);
        if (mouse.ExtraInfo == DragSentinel)
            return Native.CallNextHookEx(mouseHook, code, wp, lp);
        if(msg is 0x201 or 0x204 or 0x207 or 0x20B or 0x20A or 0x20E)
        { InteractionVersion++; escapeSequence.Cancel(); }
        if(msg==0x201)
        {
            var root=Native.GetAncestor(Native.WindowFromPoint(mouse.Point),2);
            taskbarPress=active && IsActive?.Invoke()==true
                && Native.Class(root) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TaskListThumbnailWnd";
            if(taskbarPress)
            {
                var before=Native.GetForegroundWindow();
                taskbarPreviousForeground=before==0?0:Native.GetAncestor(before,3);
                TaskbarPressed?.Invoke();
            }
        }
        if(msg==0x202 && taskbarPress)
        {
            taskbarPress=false;
            TaskbarInvoked?.Invoke(taskbarPreviousForeground); // observe; never swallow Windows' taskbar click
        }
        // The overview may have reopened between the second down and its up.
        // Consume the matching release even after browsing was disabled.
        if(msg==0x202 && swallowRelease){swallowRelease=false;return 1;}
        if(msg==0x200 && pinnedClickPending)
        {
            // The button-down was swallowed so the pinned window cannot start a native
            // move. Still let the cursor move, and remember a real drag so the matching
            // release is not replayed as a click into an editor.
            if(Math.Max(Math.Abs(mouse.Point.X-pinnedClickStart.X),Math.Abs(mouse.Point.Y-pinnedClickStart.Y))>=DragThreshold)
                pinnedClickMoved=true;
            return Native.CallNextHookEx(mouseHook, code, wp, lp);
        }
        if(msg==0x202 && swallowPinnedLeftRelease)
        {
            swallowPinnedLeftRelease=false;
            // A stationary press never became a move. Replay it so the app can place a
            // caret. Custom-chrome editors report that area as non-client; swallowing
            // the click outright left those windows unable to take text after a pin.
            // Never replay onto maximize or a sizing border (a pin keeps its geometry), and
            // never replay the second click of a caption double-click, which would maximize
            // or restore the pin.
            bool replay=pinnedClickPending && !pinnedClickMoved && FocusedClickPolicy.PinReplaysClick(pinnedClickHit);
            pinnedClickPending=false; pinnedClickMoved=false;
            if(replay)
            {
                long now=Environment.TickCount64;
                int tolX=Math.Max(2,Native.GetSystemMetrics(36)/2),tolY=Math.Max(2,Native.GetSystemMetrics(37)/2);
                // Compared with the last REPLAYED click, which is what Windows sees: a swallowed
                // click must not reset it, or click 3 of a triple-click pairs with click 1.
                bool secondClick=(pinnedClickHit is null or 2) && lastPinnedReplay!=0 && now-lastPinnedReplay<=Native.GetDoubleClickTime()
                    && Math.Abs(mouse.Point.X-lastPinnedReplayPoint.X)<=tolX && Math.Abs(mouse.Point.Y-lastPinnedReplayPoint.Y)<=tolY;
                if(secondClick)return 1;
                lastPinnedReplay=now;lastPinnedReplayPoint=mouse.Point;
                ReplayClick(false);
            }
            return 1;
        }
        if(msg==0x205 && swallowRightRelease){swallowRightRelease=false;return 1;}
        // Pin holds must work while the grid is up, not only while a window is focused.
        // A right-hold on a small tile or any other non-focused window is armed here.
        if(!browsing && msg!=0x204 && msg!=0x205 && !(msg==0x200 && dragArmed && dragButton==2))
            return Native.CallNextHookEx(mouseHook, code, wp, lp);
        if (msg is 0x204 or 0x207 or 0x20B or 0x20A or 0x20E)
        { GestureVersion++; lastDown = 0; pendingClient = 0; }
        if (msg == 0x200) // WM_MOUSEMOVE
        {
            if ((lastDown != 0 || pendingClient != 0)
                && Math.Max(Math.Abs(mouse.Point.X - lastDownPoint.X), Math.Abs(mouse.Point.Y - lastDownPoint.Y)) >= DragThreshold)
            { lastDown = 0; pendingClient = 0; GestureVersion++; }
            if (!dragArmed) return Native.CallNextHookEx(mouseHook, code, wp, lp);
            var mp = mouse.Point;
            int distance=Math.Max(Math.Abs(mp.X-dragStart.X),Math.Abs(mp.Y-dragStart.Y));
            if(dragButton==2&&!rightDragAllowed)
            {
                if(distance>=Math.Max(10,Native.GetSystemMetrics(68)*2)){rightHoldMoved=true;CancelRightHold();}
                return Native.CallNextHookEx(mouseHook, code, wp, lp);
            }
            if (!dragging)
            {
                if (distance < DragThreshold)
                    return Native.CallNextHookEx(mouseHook, code, wp, lp);
                if(dragButton==2)CancelRightHold();
                dragging = true;
                lastDown = 0;
                // A maximized window cannot be moved by SetWindowPos. Restore it first (as
                // Windows does when you drag a maximized window) and continue from there.
                if (Native.IsZoomed(dragTarget))
                {
                    Native.ShowWindow(dragTarget, 9); // SW_RESTORE
                    if (Native.GetWindowRect(dragTarget, out var restored))
                    { dragOrigin = new Native.RECT(mp.X - restored.Width / 2, mp.Y - 20, restored.Width, restored.Height); dragStart = mp; }
                }
                // Frame margins are measured once here; each move below only does the
                // monitor lookup inside the clamp.
                dragClamp = StripClampFor?.Invoke(dragTarget);
                WindowDragStarted?.Invoke(dragTarget);
            }
            int dx = mp.X - dragStart.X, dy = mp.Y - dragStart.Y;
            int wantX = dragOrigin.Left + dx, wantY = dragOrigin.Top + dy;
            if (dragClamp != null)
            {
                var allowed = dragClamp(new Native.RECT(wantX, wantY, dragOrigin.Width, dragOrigin.Height));
                wantX = allowed.Left; wantY = allowed.Top;
            }
            // Move only: never resize, re-order or activate.
            bool ok = Native.SetWindowPos(dragTarget, 0, wantX, wantY, 0, 0, 0x15 | 0x4000);
            // Only a failure is worth a line, once per drag (err 5 = the target is
            // elevated and we are not, so it cannot be moved).
            if (!ok && !dragLogged)
            {
                dragLogged = true;
                Log.Write($"Focused window drag failed for {dragTarget}: {Marshal.GetLastWin32Error()}");
            }
            // NEVER swallow a mouse move. A WH_MOUSE_LL hook that returns 1 for
            // WM_MOUSEMOVE blocks the movement itself, so the cursor freezes and
            // GetCursorPos stops changing - which stalls the drag it is meant to drive.
            // Blocking the button-down already stops the app from starting its own drag.
            return Native.CallNextHookEx(mouseHook, code, wp, lp);
        }
        if(msg==0x204) // WM_RBUTTONDOWN
        {
            GestureVersion++;lastDown=0;pendingClient=0;
            // The hook is installed for the app's whole life. Right-hold pin and right-drag
            // are overview gestures only: with the overview closed every right press belongs
            // to the application under the pointer.
            if(!active || IsActive?.Invoke()!=true || !TryArmRightGesture(mouse.Point))
                return Native.CallNextHookEx(mouseHook,code,wp,lp);
            // Suppress the app's right-down while the gesture is undecided. If the pointer
            // never moves past the drag threshold, replay a normal right click on release.
            return 1;
        }
        if(msg==0x205) // WM_RBUTTONUP
        {
            if(!dragArmed||dragButton!=2)
                return Native.CallNextHookEx(mouseHook,code,wp,lp);
            bool toggled=rightHoldTriggered,moved=rightHoldMoved,dragAllowed=rightDragAllowed;
            CancelRightHold();
            rightHoldTriggered=false;rightHoldMoved=false;rightDragAllowed=false;
            dragArmed=false;dragButton=0;
            if(toggled)return 1;
            if(dragging){dragging=false;WindowDragged?.Invoke(dragTarget);return 1;}
            if(moved){if(!dragAllowed)ReplayClick(true);return 1;}
            ReplayClick(true);
            return 1;
        }
        if (msg != 0x201 && msg != 0x202) return Native.CallNextHookEx(mouseHook, code, wp, lp);
        if (msg == 0x201) // WM_LBUTTONDOWN
        {
            GestureVersion++;
            pendingClient = 0;
            var p = mouse.Point;
            if(TryBlockPinnedNonClient(p))
            {
                lastDown=0;dragArmed=false;dragging=false;dragButton=0;pendingClient=0;
                pinnedClickPending=true; pinnedClickMoved=false; pinnedClickStart=p;
                swallowPinnedLeftRelease=true;
                return 1;
            }
            // Caption and client gestures never combine. Only confirmed caption clicks
            // are consumed here; empty-client classification happens outside the hook.
            bool claimed = TryArmDrag(p, out var pressed, out var canShrink, out var isClient);
            long now = Environment.TickCount64; int dt = (int)Native.GetDoubleClickTime();
            int tolX = Math.Max(2, Native.GetSystemMetrics(36) / 2), tolY = Math.Max(2, Native.GetSystemMetrics(37) / 2);
            bool doubleClick = pressed != 0 && lastDown != 0 && lastDownTarget == pressed && now - lastDown <= dt && Math.Abs(p.X - lastDownPoint.X) <= tolX && Math.Abs(p.Y - lastDownPoint.Y) <= tolY;
            if (canShrink && lastWasCaption && doubleClick && IsBrowsedWindow?.Invoke(pressed)==true)
            {
                lastDown = 0; dragArmed = false; dragging = false; dragButton=0;
                swallowRelease = true;
                DoubleClick?.Invoke(pressed); return 1;
            }
            if (isClient && lastWasClient && doubleClick && !claimed)
            {
                // Let the app receive its complete click sequence. Only after mouse-up
                // may an asynchronous accessibility check recognize empty background.
                pendingClient = pressed; pendingFirst = lastDownPoint; pendingSecond = p;
            }
            lastDown = !doubleClick && pressed != 0 && (canShrink || isClient) ? now : 0;
            lastWasCaption = canShrink; lastWasClient = isClient && !claimed;
            lastDownPoint = p; lastDownTarget = pressed;
            if (!claimed) return Native.CallNextHookEx(mouseHook, code, wp, lp);
            // A press on the focused window's title bar arms a move of it. The press is
            // swallowed so the app never starts its own drag; a press that never moves is
            // replayed on release so ordinary title-bar clicks still reach the app.
            return 1;
        }
        // WM_LBUTTONUP
        if (pendingClient != 0)
        {
            var target = pendingClient; pendingClient = 0;
            ClientDoubleClick?.Invoke(target, pendingFirst, pendingSecond, GestureVersion);
        }
        if (!dragArmed || dragButton!=1) return Native.CallNextHookEx(mouseHook, code, wp, lp);
        dragArmed = false;dragButton=0;
        if (dragging) { dragging = false; WindowDragged?.Invoke(dragTarget); return 1; }
        ReplayClick(false);
        return 1;
    }
    bool swallowPinnedLeftRelease;
    bool pinnedClickPending, pinnedClickMoved;
    Native.POINT pinnedClickStart;
    int? pinnedClickHit;
    long lastPinnedReplay;
    Native.POINT lastPinnedReplayPoint;
    bool TryBlockPinnedNonClient(Native.POINT p)
    {
        pinnedClickHit=null;
        var target=Native.GetAncestor(Native.WindowFromPoint(p),2);
        if(target==0 || IsPinnedWindow?.Invoke(target)!=true || !Native.GetWindowRect(target,out var r))return false;
        var hit=HitTest(target,p,r);
        pinnedClickHit=hit;
        bool closeButton=FocusedClickPolicy.IsSystemCaptionButton(hit)||InCloseButton(p,r);
        return FocusedClickPolicy.PinBlocksNonClient(hit,hit==null&&InFallbackCaption(p,r)&&!closeButton,closeButton);
    }
    // Arm a move of the window under the cursor, if the press landed on its title bar.
    // It must be a real top-level window of another process (never our own overlay or a
    // shell surface) and either the browsed window or the current foreground one.
    // Native hit testing determines whether a press may participate in a shrink gesture.
    bool TryArmDrag(Native.POINT p, out nint pressed, out bool canShrink, out bool isClient)
    {
        pressed = 0;
        canShrink = false;
        isClient = false;
        var target = Native.GetAncestor(Native.WindowFromPoint(p), 2); // GA_ROOT
        if (target == 0) return false;
        if(IsPinnedWindow?.Invoke(target)==true)return false;
        Native.GetWindowThreadProcessId(target, out var pid);
        if (pid == Environment.ProcessId) return false; // our overlay: leave it to XAML
        var cls = Native.Class(target);
        if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW") return false;
        var browsed = BrowsedWindow?.Invoke() ?? 0;
        var foreground = Native.GetForegroundWindow();
        if (target != browsed && target != foreground)
        {
            // Geometry alone is insufficient: an unrelated window may overlap the
            // browsed one. Hosted roots must also belong to the same process.
            Native.GetWindowThreadProcessId(browsed,out var browsedPid);
            Native.GetWindowThreadProcessId(foreground,out var foregroundPid);
            if (pid==browsedPid && PointInsideWindow(browsed, p)) target = browsed;
            else if (pid==foregroundPid && PointInsideWindow(foreground, p)) target = foreground;
            else return false;
        }
        pressed = target;
        if (!Native.GetWindowRect(target, out var r)) return false;
        // A positive client hit belongs to the app, even in the top strip: that strip
        // can contain tabs, buttons or editable text. Win+drag is the explicit override.
        bool winHeld = winKeyDown || Native.GetAsyncKeyState(0x5B) < 0 || Native.GetAsyncKeyState(0x5C) < 0;
        var hit = HitTest(target, p, r);
        // Minimize and the corner X belong to the application. Claiming them as a
        // title-bar gesture is why some windows never closed.
        if (FocusedClickPolicy.IsSystemCaptionButton(hit) || InCloseButton(p, r)) return false;
        bool fallbackCaption = hit == null && InFallbackCaption(p, r);
        isClient = !settings.NativeWindowControls && hit == 1;
        // Returning a focused window to StayView is the user's explicit double-click
        // gesture in either control mode. Native caption movement and single-click
        // behaviour remain Windows-owned; only the second caption click is consumed.
        canShrink = FocusedClickPolicy.CanShrink(hit, fallbackCaption);
        if(!canShrink && hit==1)
        {
            // Claude's Electron chrome answers HTCLIENT even on the draggable title.
            // Query the process only in the narrow top-centre fallback region.
            if(p.Y>=r.Top+8 && p.Y<=r.Top+42
                && p.X>=r.Left+r.Width*35/100 && p.X<=r.Left+r.Width*65/100)
            {
                string? processName=null;
                try
                {
                    Native.GetWindowThreadProcessId(target,out var appPid);
                    if(appPid!=0)using(var app=System.Diagnostics.Process.GetProcessById((int)appPid))
                        processName=app.ProcessName;
                }
                catch { }
                canShrink=FocusedClickPolicy.CanShrinkCustomCaption(hit,processName,r,p);
            }
        }
        // Let Windows own ordinary caption drags, snap, restore-under-pointer and capture.
        // Only the explicit Win+drag gesture needs synthetic window movement.
        bool claim = winHeld && FocusedClickPolicy.CanDrag(hit, winHeld, false);
        if (!claim) return false;
        dragTarget = target; dragStart = p; dragOrigin = r; dragArmed = true; dragging = false; dragLogged = false;dragButton=1;
        return true;
    }
    bool ArmStationaryPin(nint target, Native.POINT p)
    {
        Native.GetWindowRect(target,out var r);
        dragTarget=target;dragStart=p;dragOrigin=r;dragArmed=true;dragging=false;dragLogged=false;dragButton=2;
        // This hold only pins. It must not start a move of a window the user is not focused in.
        rightDragAllowed=false;
        rightHoldTriggered=false;rightHoldMoved=false;
        StartRightHold(target);
        return true;
    }
    bool PinShortcut(nint target)
    {
        if(Native.GetAsyncKeyState(0x11)>=0 || Native.GetAsyncKeyState(0x12)<0)return false;
        swallowRightRelease=true;
        PinToggle?.Invoke(target);
        return true;
    }
    bool TryArmRightGesture(Native.POINT p)
    {
        var hitWindow=Native.WindowFromPoint(p);
        var under=Native.GetAncestor(hitWindow,2);
        if(under==0)under=hitWindow;
        // The overview covers the real windows. A right-hold here belongs to the tile
        // under the cursor, never to the focused window whose rectangle happens to lie
        // behind that tile.
        if((under!=0 && IsOverviewWindow?.Invoke(under)==true) || (hitWindow!=0 && IsOverviewWindow?.Invoke(hitWindow)==true))
        {
            var tile=OverviewPinTarget?.Invoke(p)??0;
            if(tile!=0 && Native.IsWindow(tile))return PinShortcut(tile) || ArmStationaryPin(tile,p);
            return false;
        }
        // A secondary panel can be visible without having keyboard focus.
        // Only claim gestures on a real panel managed by this overview.
        bool panel=under!=0 && (IsPinnedWindow?.Invoke(under)==true ||
            (browsing && IsBrowsedWindow?.Invoke(under)==true));
        if(panel && PinShortcut(under))return true;
        if(settings.NativeWindowControls)
        {
            if(!panel || !Native.GetWindowRect(under,out var pinRect))return false;
            var captionHit=HitTest(under,p,pinRect);
            bool safeBand=InFallbackCaption(p,pinRect) &&
                p.X>pinRect.Left+48 && p.X<pinRect.Right-3*Math.Max(46,Native.GetSystemMetrics(30));
            if(FocusedClickPolicy.CanPinHold(captionHit,safeBand) || (captionHit==1 && safeBand))
                return ArmStationaryPin(under,p);
            return false;
        }
        var target=BrowsedWindow?.Invoke()??0;
        bool onFocused=target!=0 && PointInsideWindow(target,p) && (under==target || under==0 || Native.GetAncestor(under,3)==target);
        if(!onFocused && under!=0 && under!=target && Native.IsWindow(under) && PointInsideWindow(under,p))
        {
            Native.GetWindowThreadProcessId(under,out var otherPid);
            var cls=Native.Class(under);
            if(otherPid!=0 && otherPid!=Environment.ProcessId
                && cls is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW"))
                return ArmStationaryPin(under,p);
        }
        var foreground=Native.GetForegroundWindow();
        bool selectedFocused=target!=0&&(foreground==target||Native.GetAncestor(foreground,3)==target);
        if(!selectedFocused||!Native.IsWindow(target)||Native.IsIconic(target)||!PointInsideWindow(target,p))
        {
            // Fall back to the foreground root only when it is a real external window.
            target=foreground;
            if(target!=0)target=Native.GetAncestor(target,2);
            if(target==0||!Native.IsWindow(target)||Native.IsIconic(target)||!PointInsideWindow(target,p))return false;
            Native.GetWindowThreadProcessId(target,out var pid);
            if(pid==Environment.ProcessId)return false;
        }
        if(!Native.GetWindowRect(target,out var r))return false;
        // Right-drag remains available anywhere inside the focused host. Only a stationary
        // title-bar hold arms pin/unpin, so application content never becomes a pin gesture.
        var hit=HitTest(target,p,r);
        bool fallbackCaption=hit==null&&InFallbackCaption(p,r);
        dragTarget=target;dragStart=p;dragOrigin=r;dragArmed=true;dragging=false;dragLogged=false;dragButton=2;
        rightDragAllowed=IsPinnedWindow?.Invoke(target)!=true;
        rightHoldTriggered=false;rightHoldMoved=false;
        if(FocusedClickPolicy.CanPinHold(hit,fallbackCaption))StartRightHold(target);
        else CancelRightHold();
        return true;
    }
    void StartRightHold(nint target)
    {
        CancelRightHold();
        int generation=Interlocked.Increment(ref rightHoldGeneration);
        rightHoldTimer=new System.Threading.Timer(_=>{
            // The swallowed right-down never reaches USER32's ordinary button-state path,
            // so GetAsyncKeyState cannot be used here: it reports "up" even while the user
            // is still holding. Generation is the authority; button-up/movement increments
            // it synchronously through the same low-level hook and cancels this callback.
            if(generation!=Volatile.Read(ref rightHoldGeneration))return;
            rightHoldTriggered=true;
            rightDragAllowed=false;
            Log.Write($"[pin] stationary title-bar right hold completed for {target}");
            PinToggle?.Invoke(target);
        },null,PinHoldMilliseconds,Timeout.Infinite);
    }
    void CancelRightHold()
    {
        Interlocked.Increment(ref rightHoldGeneration);
        var timer=rightHoldTimer;rightHoldTimer=null;
        timer?.Dispose();
    }
    // Ask the window itself (WM_NCHITTEST) so each app's real chrome is respected, with a
    // short timeout so a hung app cannot stall the mouse hook. HTGROWBOX and the eight
    // border/corner codes are the resize frame; HTCAPTION is the title bar.
    static int? HitTest(nint h, Native.POINT p, Native.RECT r)
    {
        return WindowHitTest.At(h,p);
    }
    static bool InFallbackCaption(Native.POINT p, Native.RECT r)
    {
        // No answer in 30 ms. A busy console (conhost running output) is regularly flagged
        // "hung" by SMTO_ABORTIFHUNG, so this path is common, not rare — the old code fell
        // straight to the resize-frame geometry and NEVER returned Caption, which is why a
        // console window could not be dragged by its title bar. Reconstruct the standard
        // non-client bands from system metrics: a resize border around every edge, then a
        // caption strip below the top border. This is what Windows itself lets you do with
        // a not-responding window (its title bar still drags).
        int border = Math.Max(4, Native.GetSystemMetrics(32) + Native.GetSystemMetrics(92)); // SM_CXSIZEFRAME + SM_CXPADDEDBORDER
        int caption = Math.Max(1, Native.GetSystemMetrics(4)); // SM_CYCAPTION
        bool edge = p.X - r.Left < border || r.Right - p.X <= border
            || p.Y - r.Top < border || r.Bottom - p.Y <= border;
        return !edge && p.Y - r.Top < border + caption;
    }
    // The corner X is the rightmost caption button. A timed-out hit test used to call
    // this whole band the title bar, so the click never reached the application.
    static bool InCloseButton(Native.POINT p, Native.RECT r)
    {
        int border = Math.Max(4, Native.GetSystemMetrics(32) + Native.GetSystemMetrics(92));
        int caption = Math.Max(1, Native.GetSystemMetrics(4));
        int button = Math.Max(46, Native.GetSystemMetrics(30));
        return p.X >= r.Right - border - button && p.X < r.Right
            && p.Y >= r.Top && p.Y < r.Top + border + caption;
    }
    static bool PointInsideWindow(nint h, Native.POINT p)
    {
        if (h == 0 || !Native.IsWindow(h) || !Native.GetWindowRect(h, out var r)) return false;
        return p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
    }
    // The press was a click, not a drag: send it on so the app still receives it. The
    // sentinel keeps this hook from treating the replay as a fresh press.
    static void ReplayClick(bool right)
    {
        var inputs = new Native.INPUT[2];
        inputs[0].Type = 0; inputs[0].Mouse = new Native.MOUSEINPUT { DwFlags = right?0x0008u:0x0002u, ExtraInfo = DragSentinel };
        inputs[1].Type = 0; inputs[1].Mouse = new Native.MOUSEINPUT { DwFlags = right?0x0010u:0x0004u, ExtraInfo = DragSentinel };
        Native.SendInput(2, inputs, Marshal.SizeOf<Native.INPUT>());
    }
    public void Register(Settings settings)
    {
        Native.UnregisterHotKey(hwnd, 1);
        fallback = !Native.RegisterHotKey(hwnd, 1, 10 | 0x4000, 32);
        // Windows can reserve this chord. The keyboard hook handles that exact
        // chord when RegisterHotKey fails; never silently substitute another one.
    }
    public void CancelDesktopGesture()
    {
        if(dragArmed && dragButton==1)swallowRelease=true;
        Browsing=false;
        pendingClient=0;
    }
    public void SetOverview(bool value)
    {
        active = value;
        if (value || !dragArmed || dragButton != 2) return;
        // The overview closed mid right-hold/drag: end the gesture so nothing is pinned or
        // moved afterwards, and swallow the release whose press was already swallowed.
        CancelRightHold();
        swallowRightRelease = true;
        rightHoldTriggered = false; rightHoldMoved = false; rightDragAllowed = false;
        dragArmed = false; dragging = false; dragButton = 0;
    }
    // Esc belongs to a window focused in front of the overview (with native controls), so
    // it can close its own dialogs. On the grid Esc leaves; Shift+Esc always leaves.
    public static bool EscapeDismisses(bool browsing, bool nativeWindowControls, bool shift)
        => shift || !browsing || !nativeWindowControls;
    nint Keyboard(int code, nint wp, nint lp)
    {
        if (code < 0) return Native.CallNextHookEx(hook, code, wp, lp);
        int key = Marshal.ReadInt32(lp);
        bool down = wp == 0x100 || wp == 0x104, up = wp == 0x101 || wp == 0x105;
        if (down) { InteractionVersion++; GestureVersion++; lastDown = 0; pendingClient = 0; if(key!=27)escapeSequence.Cancel(); }
        // Track the Win key here (this hook sees every key up/down) so the mouse hook has
        // an authoritative held-state for Win+drag. GetAsyncKeyState proved unreliable
        // when queried from inside the mouse hook.
        if (key is 0x5B or 0x5C) { if (down) winKeyDown = true; else if (up) winKeyDown = false; }
        bool ctrl = Native.GetAsyncKeyState(0x11) < 0;
        bool win = Native.GetAsyncKeyState(0x5B) < 0 || Native.GetAsyncKeyState(0x5C) < 0;
        if (fallback && key == 32)
        {
            if (up && spaceHeld) { spaceHeld = false; return 1; }
            if (down && ctrl && win && Native.GetAsyncKeyState(0x12) >= 0)
            { if (!spaceHeld) { spaceHeld = true; Toggle?.Invoke(); } return 1; }
        }
        if(key==27 && up)
        {
            escapeSequence.Release();
            if(escapeHeld){escapeHeld=false;return 1;}
        }
        if(key==27 && down)
        {
            if(escapeHeld)return 1;
            bool plain=!ctrl && !win && Native.GetAsyncKeyState(0x10)>=0 && Native.GetAsyncKeyState(0x12)>=0;
            // KBDLLHOOKSTRUCT.time records the input time, even during a slow dismissal.
            if(escapeSequence.Press(unchecked((uint)Marshal.ReadInt32(lp,12)),active && IsActive?.Invoke()==true,plain))
            {
                escapeHeld=true;
                ExitRequested?.Invoke();
                return 1;
            }
        }
        if (active && IsActive?.Invoke() == true && down)
        {
            if (key == 27 && EscapeDismisses(browsing, settings.NativeWindowControls, Native.GetAsyncKeyState(0x10) < 0))
            { if (!escapeHeld) { escapeHeld = true; Escape?.Invoke(); } return 1; }
            if ((key == 37 || key == 39) && ctrl && win) { DesktopDirection?.Invoke(key == 37 ? -1 : 1); return 1; }
        }
        return Native.CallNextHookEx(hook, code, wp, lp);
    }
    public void Dispose() { CancelRightHold(); if (hook != 0) Native.UnhookWindowsHookEx(hook); if (mouseHook != 0) Native.UnhookWindowsHookEx(mouseHook); Native.UnregisterHotKey(hwnd, 1); GC.KeepAlive(keyCallback); GC.KeepAlive(mouseCallback); }
}
