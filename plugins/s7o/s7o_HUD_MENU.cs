// s7o HUD MENU - FREEHUD in-game manager for plugin controls,
// macros, visual helpers, hotkeys, and persistent global plugin states.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using SharpDX.DirectInput;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    // s7o HUD MENU - FREEHUD in-game manager for plugin controls,
    // macros, visual helpers, hotkeys, and persistent global plugin states.
    public class s7o_HUD_MENU : BasePlugin, IKeyEventHandler, IAfterCollectHandler, IInGameWorldPainter, IInGameTopPainter, IMouseClickHandler, IMouseClickBlocker, INewAreaHandler
    {
        // Update this to the new GitHub release version when packaging the plugin pack.
        private const string DefaultS7oVersion = "1.6.6";

        public bool MouseWheelScrollingEnabled = true;
        // Consume vertical wheel input over the HUD window. Set false to use the DirectInput-only reader.
        public bool BlockGameWheelOverMenu = true;
        private MenuWheelReader _menuWheelReader;
        private MenuWheelHook _menuWheelHook;
        private IntPtr _menuWheelGameWindow;
        private int _menuWheelHookRetryAt = int.MinValue;
        private int _menuWheelRetryAt=int.MinValue, _menuWheelRemainder, _menuWheelLastTarget;
        private bool _menuCursorEnabled = true;
        private IBrush _bMenuPointerCenter, _bMenuPointerIcon, _bMenuPointerRing;
        private RectangleF _autoGemSpecificWheelRect=RectangleF.Empty;
        private enum MenuWheelTarget { None, Main, Plugins, Visual, Macros, Tts, GemList }

        private sealed class MenuWheelReader : IDisposable
        {
            private NativeWindow _window;
            private DirectInput _input;
            private SharpDX.DirectInput.Mouse _mouse;
            public MenuWheelReader(IntPtr window)
            {
                try
                {
                    // FreeHUD may expose no main HWND. This unshown, process-owned window
                    // satisfies DirectInput's cooperative-level requirement; it installs no hooks.
                    if(window==IntPtr.Zero)
                    {
                        _window=new NativeWindow();
                        _window.CreateHandle(new CreateParams { Caption="s7o HUD menu wheel",Style=0 });
                        window=_window.Handle;
                    }
                    _input=new DirectInput();
                    _mouse=new SharpDX.DirectInput.Mouse(_input);
                    _mouse.SetCooperativeLevel(window,CooperativeLevel.NonExclusive|CooperativeLevel.Background);
                    _mouse.Acquire();
                    _mouse.GetCurrentState(); // Discard history from before menu acquisition.
                }
                catch { Dispose(); throw; }
            }
            public int ReadDelta() { return _mouse.GetCurrentState().Z; }
            public void Dispose()
            {
                if(_mouse!=null)
                {
                    try { _mouse.Unacquire(); } catch { }
                    try { _mouse.Dispose(); } catch { }
                    _mouse=null;
                }
                if(_input!=null) { try { _input.Dispose(); } catch { } _input=null; }
                if(_window!=null) { try { _window.DestroyHandle(); } catch { } _window=null; }
            }
        }

        private struct MenuWheelScope
        {
            public readonly IntPtr GameWindow;
            public readonly Rectangle ClientScreen;
            public readonly Size Viewport;
            public readonly RectangleF Window, Pane, GemList;
            public readonly MenuWheelTarget BaseTarget;

            public MenuWheelScope(IntPtr gameWindow, Rectangle clientScreen, Size viewport,
                RectangleF window, RectangleF pane, RectangleF gemList, MenuWheelTarget baseTarget)
            {
                GameWindow = gameWindow;
                ClientScreen = clientScreen;
                Viewport = viewport;
                Window = window;
                Pane = pane;
                GemList = gemList;
                BaseTarget = baseTarget;
            }

            public bool TryCapture(int screenX, int screenY, out MenuWheelTarget target)
            {
                target = MenuWheelTarget.None;
                if (!ClientScreen.Contains(screenX,screenY) || Viewport.Width <= 0 || Viewport.Height <= 0)
                    return false;

                float x = (screenX - ClientScreen.Left) * ((float)Viewport.Width / ClientScreen.Width);
                float y = (screenY - ClientScreen.Top) * ((float)Viewport.Height / ClientScreen.Height);
                if (!Window.Contains(x,y)) return false;
                if (Pane.Contains(x,y))
                    target = GemList.Contains(x,y) ? MenuWheelTarget.GemList : BaseTarget;
                return true;
            }

            public bool SameBounds(MenuWheelScope other)
            {
                return GameWindow == other.GameWindow && ClientScreen.Equals(other.ClientScreen)
                    && Viewport.Equals(other.Viewport) && Window.Equals(other.Window)
                    && Pane.Equals(other.Pane) && GemList.Equals(other.GemList) && BaseTarget == other.BaseTarget;
            }
        }

        private sealed class MenuWheelHook : IDisposable
        {
            private const int LowLevelMouseHook = 14, VerticalWheel = 0x020A;
            private const uint QuitMessage = 0x0012;
            private const int CaptureExpiryMs = 750, QueueLimit = 64;
            private readonly HookProc _callback;
            private readonly ConcurrentQueue<WheelEvent> _events = new ConcurrentQueue<WheelEvent>();
            private volatile Capture _capture;
            private volatile bool _stopping, _running, _stopped;
            private int _threadId, _lastPublish, _queued;

            private sealed class Capture
            {
                public readonly MenuWheelScope Scope;
                public Capture(MenuWheelScope scope) { Scope = scope; }
            }

            private struct WheelEvent
            {
                public readonly Capture Owner;
                public readonly MenuWheelTarget Target;
                public readonly int Delta;
                public WheelEvent(Capture owner, MenuWheelTarget target, int delta)
                {
                    Owner = owner;
                    Target = target;
                    Delta = delta;
                }
            }

            public MenuWheelHook()
            {
                _callback = OnMouseEvent;
                var thread = new Thread(Run) { IsBackground = true, Name = "s7o HUD wheel capture" };
                thread.Start();
            }

            public bool Running { get { return _running; } }
            public bool Stopped { get { return _stopped; } }

            public void Publish(MenuWheelScope scope, int now)
            {
                if (_stopping || scope.GameWindow == IntPtr.Zero || scope.Window.Width <= 0 || scope.Window.Height <= 0)
                {
                    _capture = null;
                    return;
                }

                var previous = _capture;
                if (previous == null || !previous.Scope.SameBounds(scope))
                    _capture = new Capture(scope);
                Volatile.Write(ref _lastPublish,now);
            }

            public bool TryRead(out MenuWheelTarget target, out int delta)
            {
                WheelEvent input;
                while (_events.TryDequeue(out input))
                {
                    Interlocked.Decrement(ref _queued);
                    if (!ReferenceEquals(input.Owner,_capture)) continue;
                    target = input.Target;
                    delta = input.Delta;
                    return true;
                }
                target = MenuWheelTarget.None;
                delta = 0;
                return false;
            }

            public void Dispose()
            {
                _stopping = true;
                _capture = null;
                int id = Volatile.Read(ref _threadId);
                if (id != 0) PostThreadMessage(unchecked((uint)id),QuitMessage,UIntPtr.Zero,IntPtr.Zero);
            }

            private void Run()
            {
                IntPtr hook = IntPtr.Zero;
                try
                {
                    // Create the worker's message queue before publishing its thread ID.
                    NativeMessage message;
                    PeekMessage(out message,IntPtr.Zero,0,0,0);
                    Volatile.Write(ref _threadId,unchecked((int)GetCurrentThreadId()));
                    if (_stopping) return;
                    hook = SetWindowsHookEx(LowLevelMouseHook,_callback,GetModuleHandle(null),0);
                    if (hook == IntPtr.Zero) return;
                    _running = true;
                    while (!_stopping && GetMessage(out message,IntPtr.Zero,0,0) > 0) { }
                }
                catch { } // Fall back to DirectInput if the native hook cannot run.
                finally
                {
                    _capture = null;
                    if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
                    _running = false;
                    Volatile.Write(ref _threadId,0);
                    _stopped = true;
                }
            }

            private bool QueueWheel(IntPtr foreground,int now,int screenX,int screenY,int delta)
            {
                var current = _capture;
                if (_stopping || current == null || delta == 0 || foreground != current.Scope.GameWindow
                    || unchecked(now - Volatile.Read(ref _lastPublish)) > CaptureExpiryMs)
                    return false;
                MenuWheelTarget target;
                if (!current.Scope.TryCapture(screenX,screenY,out target) || !ReferenceEquals(current,_capture))
                    return false;
                // Headers, borders and the category rail consume the wheel without scrolling a list.
                if (target == MenuWheelTarget.None) return true;
                if (Interlocked.Increment(ref _queued) > QueueLimit)
                {
                    Interlocked.Decrement(ref _queued);
                    // Drop excess menu deltas rather than let them move the hero during a HUD stall.
                    return true;
                }
                _events.Enqueue(new WheelEvent(current,target,delta));
                return true;
            }

            private IntPtr OnMouseEvent(int code, IntPtr message, IntPtr data)
            {
                if (code == 0 && message == (IntPtr)VerticalWheel && _capture != null)
                {
                    try
                    {
                        var wheel = Marshal.PtrToStructure<MouseHookData>(data);
                        int delta = unchecked((short)(wheel.MouseData >> 16));
                        if (QueueWheel(GetForegroundWindow(),Environment.TickCount,wheel.Point.X,wheel.Point.Y,delta))
                            return (IntPtr)1;
                    }
                    catch { } // Leave the game's input alone if the hook cannot resolve it.
                }
                return CallNextHookEx(IntPtr.Zero,code,message,data);
            }

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
            [StructLayout(LayoutKind.Sequential)]
            private struct NativePoint { public int X, Y; }
            [StructLayout(LayoutKind.Sequential)]
            private struct NativeRect { public int Left, Top, Right, Bottom; }
            [StructLayout(LayoutKind.Sequential)]
            private struct MouseHookData
            {
                public NativePoint Point;
                public uint MouseData, Flags, Time;
                public UIntPtr ExtraInfo;
            }
            [StructLayout(LayoutKind.Sequential)]
            private struct NativeMessage
            {
                public IntPtr Window;
                public uint Message;
                public UIntPtr WParam;
                public IntPtr LParam;
                public uint Time;
                public NativePoint Point;
                public uint Private;
            }

            [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
            private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint thread);
            [DllImport("user32.dll")]
            private static extern bool UnhookWindowsHookEx(IntPtr hook);
            [DllImport("user32.dll")]
            private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
            [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
            private static extern bool PeekMessage(out NativeMessage message, IntPtr window, uint min, uint max, uint remove);
            [DllImport("user32.dll", EntryPoint = "GetMessageW")]
            private static extern int GetMessage(out NativeMessage message, IntPtr window, uint min, uint max);
            [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
            private static extern bool PostThreadMessage(uint thread, uint message, UIntPtr wParam, IntPtr lParam);
            [DllImport("kernel32.dll")]
            private static extern uint GetCurrentThreadId();
            [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
            private static extern IntPtr GetModuleHandle(string module);
            [DllImport("user32.dll")]
            public static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
            [DllImport("user32.dll")]
            private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
            [DllImport("user32.dll")]
            private static extern bool ClientToScreen(IntPtr window, ref NativePoint origin);

            public static bool IsDiabloWindow(IntPtr window)
            {
                if (window == IntPtr.Zero) return false;
                uint processId;
                if (GetWindowThreadProcessId(window,out processId) == 0 || processId == 0) return false;
                using (var process = Process.GetProcessById((int)processId))
                {
                    return string.Equals(process.ProcessName,"Diablo III64",StringComparison.OrdinalIgnoreCase)
                        || string.Equals(process.ProcessName,"Diablo III",StringComparison.OrdinalIgnoreCase);
                }
            }

            public static bool TryReadClientScreenRect(IntPtr window, out Rectangle bounds)
            {
                bounds = Rectangle.Empty;
                NativeRect client;
                var origin = new NativePoint();
                if (!GetClientRect(window,out client) || client.Right <= 0 || client.Bottom <= 0
                    || !ClientToScreen(window,ref origin)) return false;
                bounds = new Rectangle(origin.X,origin.Y,client.Right,client.Bottom);
                return true;
            }
        }

        private void DisposeMenuWheelHook()
        {
            var hook = _menuWheelHook;
            _menuWheelHook = null;
            _menuWheelGameWindow = IntPtr.Zero;
            if (hook != null) hook.Dispose();
        }

        private void DisposeMenuWheelReader()
        {
            var reader = _menuWheelReader;
            _menuWheelReader = null;
            if (reader != null) reader.Dispose();
        }

        private void DisposeMenuWheel()
        {
            DisposeMenuWheelHook();
            DisposeMenuWheelReader();
            _menuWheelRemainder = _menuWheelLastTarget = 0;
        }
        private void OnMenuWheelExit(object sender,EventArgs e) { DisposeMenuWheel(); }

        private bool MenuWheelDragging()
        {
            return _draggingWindow || _draggingDot || _draggingScrollThumb || _draggingMainThumb
                || _draggingVisualThumb || _draggingMacrosThumb || _draggingTtsScrollThumb
                || _draggingAutoGemSpecificScrollThumb || _draggingGlobalTtsSlider;
        }
        private MenuWheelTarget GetMenuWheelTarget(MenuLayout layout,float x,float y)
        {
            if(layout==null)return MenuWheelTarget.None;
            RectangleF pane=_activePage==MenuPageTab.Main?layout.ContentPane:layout.MainPane;
            if(!Contains(pane,x,y))return MenuWheelTarget.None;
            if (_activePage == MenuPageTab.Main && _autoGemExpanded && _autoGemSpecificExpanded
                && Contains(_autoGemSpecificWheelRect,x,y)) return MenuWheelTarget.GemList;
            return GetMainMenuWheelTarget();
        }

        private MenuWheelTarget GetMainMenuWheelTarget()
        {
            if(_activePage==MenuPageTab.Main)return MenuWheelTarget.Main;
            if(_activePage==MenuPageTab.Plugins)return MenuWheelTarget.Plugins;
            return _activeToggleCategory==ToggleCategory.Visual?MenuWheelTarget.Visual
                :_activeToggleCategory==ToggleCategory.Macros?MenuWheelTarget.Macros:MenuWheelTarget.Tts;
        }
        private bool ApplyMenuWheelDelta(MenuLayout layout,int delta,float x,float y)
        {
            return ApplyMenuWheelTarget(layout,delta,GetMenuWheelTarget(layout,x,y));
        }

        private bool ApplyMenuWheelTarget(MenuLayout layout,int delta,MenuWheelTarget target)
        {
            if(!Enabled || !_visible || !MouseWheelScrollingEnabled || MenuWheelDragging()
                || target==MenuWheelTarget.None)
            { _menuWheelRemainder=_menuWheelLastTarget=0; return false; }
            if((int)target!=_menuWheelLastTarget)_menuWheelRemainder=0;
            _menuWheelLastTarget=(int)target;
            long total=(long)_menuWheelRemainder+delta;
            int lines=-(int)(total/120); // One existing list step per wheel notch; high-resolution deltas accumulate.
            _menuWheelRemainder=(int)(total%120);
            if(lines!=0)
            {
                switch(target)
                {
                    case MenuWheelTarget.Main: ScrollMainBy(lines); break;
                    case MenuWheelTarget.Plugins: ScrollBy(lines,layout); break;
                    case MenuWheelTarget.Visual: ScrollVisualBy(lines); break;
                    case MenuWheelTarget.Macros: ScrollMacrosBy(lines); MarkLayoutDirty(); break;
                    case MenuWheelTarget.Tts: ScrollTtsAlertsBy(lines*TtsScrollStepPx); break;
                    case MenuWheelTarget.GemList:
                        _autoGemSpecificScroll=ClampAutoGemSpecificScroll(_autoGemSpecificScroll+lines);
                        MarkLayoutDirty(); break;
                }
            }
            return true;
        }
        private bool UpdateMenuWheelHook(int now)
        {
            if (!BlockGameWheelOverMenu)
            {
                DisposeMenuWheelHook();
                return false;
            }
            if (_menuWheelHook != null && _menuWheelHook.Stopped)
            {
                DisposeMenuWheelHook();
                _menuWheelHookRetryAt = unchecked(now + 5000);
            }

            try
            {
                if (_menuWheelHook == null)
                {
                    if (_menuWheelHookRetryAt != int.MinValue && unchecked(now - _menuWheelHookRetryAt) < 0)
                        return false;
                    _menuWheelHook = new MenuWheelHook();
                }
                if (!_menuWheelHook.Running) return false;
                IntPtr foreground = MenuWheelHook.GetForegroundWindow();
                if (foreground != _menuWheelGameWindow)
                    _menuWheelGameWindow = MenuWheelHook.IsDiabloWindow(foreground) ? foreground : IntPtr.Zero;
                Rectangle client;
                var viewport = Hud.Window.Size;
                if (_menuWheelGameWindow == IntPtr.Zero || viewport.Width <= 0 || viewport.Height <= 0
                    || !MenuWheelHook.TryReadClientScreenRect(_menuWheelGameWindow,out client))
                {
                    _menuWheelHook.Publish(default(MenuWheelScope),now);
                    return false;
                }

                var layout = GetLayout();
                bool main = _activePage == MenuPageTab.Main;
                bool dragging = MenuWheelDragging();
                var pane = dragging ? RectangleF.Empty : (main ? layout.ContentPane : layout.MainPane);
                var gemList = !dragging && main && _autoGemExpanded && _autoGemSpecificExpanded
                    ? _autoGemSpecificWheelRect : RectangleF.Empty;
                var scope = new MenuWheelScope(_menuWheelGameWindow,client,viewport,layout.Window,
                    pane,gemList,dragging ? MenuWheelTarget.None : GetMainMenuWheelTarget());
                DisposeMenuWheelReader();
                _menuWheelHook.Publish(scope,now);

                MenuWheelTarget target;
                int delta;
                for (int i = 0; i < 64 && _menuWheelHook.TryRead(out target,out delta); i++)
                    ApplyMenuWheelTarget(layout,delta,target);
                return true;
            }
            catch
            {
                DisposeMenuWheelHook();
                _menuWheelHookRetryAt = unchecked(now + 5000);
                return false;
            }
        }

        private void UpdateMenuMouseWheel()
        {
            // Background cooperative mode keeps HUD's overlay unfocused. Our own foreground
            // and visibility gates stop polling whenever the user leaves the game/menu.
            if(!Enabled || !MouseWheelScrollingEnabled || !_visible || Hud==null || Hud.Game==null
                || Hud.Window==null || Hud.Render==null || !Hud.Window.IsForeground
                || Hud.Render.UiHidden || !Hud.Game.IsInGame || Hud.Game.IsLoading || _showUpdateChangelog)
            { DisposeMenuWheel(); return; }
            int now=Environment.TickCount;
            if (UpdateMenuWheelHook(now)) return;
            if(_menuWheelRetryAt!=int.MinValue && unchecked(now-_menuWheelRetryAt)<0)return;
            try
            {
                if(_menuWheelReader==null)
                {
                    IntPtr window;
                    using(var process=Process.GetCurrentProcess())window=process.MainWindowHandle;
                    _menuWheelReader=new MenuWheelReader(window);
                    _menuWheelRetryAt=int.MinValue;
                }
                int delta=_menuWheelReader.ReadDelta();
                if(delta!=0)ApplyMenuWheelDelta(GetLayout(),delta,Hud.Window.CursorX,Hud.Window.CursorY);
            }
            catch
            {
                DisposeMenuWheelReader();
                _menuWheelRetryAt=unchecked(now+5000); // No acquisition loops; existing scrollbar controls stay usable.
            }
        }

        private const string SettingsFileName = "s7o_HUD_MENU.ini";
        private const string LegacySettingsFileName = "s7o_HUD_MENU.settings.txt";
        private const string DebugLogFileName = "s7o_HUD_MENU.debug.log";
        private const int VisiblePluginRefreshMs = 2000;
        private const int StartupPluginRefreshMs = 500;
        private const int StartupPluginRefreshDurationMs = 6000;
        private const int HotkeyDebounceMs = 220;
        private const int AutoLootToastDurationMs = 1100;
        private const int AutoLootToastPopMs = 320;
        private const int AutoLootToastFadeMs = 520;
        private const float AutoLootIndicatorBaseX = 450f;
        private const float AutoLootIndicatorBaseY = 1027f;
        private const float AutoLootIndicatorBaseSize = 17f;

        private const int SettingsVersion = 22;

        // Legacy launcher coordinates retained for settings written before DOT_AUTO.
        private const float DefaultDotBaseX = 1452f;
        private const float DefaultDotBaseY = 1018f;
        private const float DefaultDotBaseW = 1920f;
        private const float DefaultDotBaseH = 1080f;

        private const int GlobalTtsVolumeMin = 0;
        private const int GlobalTtsVolumeMax = 100;
        private const int GlobalTtsVolumeStep = 1;
        private const float ReservedScrollbarGutterW = 22f;

        // Default menu hotkey. Can be changed from the in-game header button.
        public Key MenuHotkey = Key.F8;
        private string _s7oInstalledVersion = DefaultS7oVersion;
        private readonly object _settingsWriteGate = new object();

        public string S7oInstalledVersion
        {
            get { return _s7oInstalledVersion; }
        }

        public bool TrySetS7oInstalledVersion(string version)
        {
            if (!Version.TryParse(version, out Version parsed))
                return false;

            lock (_settingsWriteGate)
            {
                try
                {
                    WriteInstalledVersion(SettingsPath(), parsed.ToString());
                    _s7oInstalledVersion = parsed.ToString();
                    return true;
                }
                catch (Exception ex)
                {
                    LogDebug("Version save failed: " + ex.Message);
                    return false;
                }
            }
        }

        private static void WriteInstalledVersion(string path, string version)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(Path.GetDirectoryName(Path.GetFullPath(path))) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot save the installed version through a linked settings file or directory.");

            string text;
            Encoding encoding;
            using (var reader = new StreamReader(path, new UTF8Encoding(false), true))
            {
                text = reader.ReadToEnd();
                encoding = reader.CurrentEncoding;
            }

            const string versionKey = @"(?im)^[ \t]*S7O_VERSION[ \t]*=[^\r\n]*";
            string line = "S7O_VERSION=" + version;
            string updated = System.Text.RegularExpressions.Regex.Replace(text, versionKey, line);
            if (updated == text)
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(text, versionKey))
                    return;

                string newline = text.Contains("\r\n") ? "\r\n" :
                    text.IndexOf('\n') >= 0 ? "\n" : Environment.NewLine;
                updated = text + (text.Length == 0 || text.EndsWith("\n", StringComparison.Ordinal) ? "" : newline) +
                    line + newline;
            }

            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, updated, encoding);
                File.Replace(temporary, path, null);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }

        private enum MenuPageTab
        {
            Main = 0,
            Toggles = 1,
            Plugins = 2,
        }

        private static readonly MenuPageTab[] MenuPageOrder =
        {
            MenuPageTab.Main,
            MenuPageTab.Toggles,
            MenuPageTab.Plugins,
        };

        private enum ManagerTab
        {
            Favorites = 0,
            Combat = 1,
            Rift = 2,
            Items = 3,
            Other = 4,
            All = 5,
        }

        private enum ToggleCategory
        {
            Visual = 0,     // Overlays, world markers, party inspector
            Macros = 1,     // DH Strafe, Archon, Autocast Conditional Rules
            TtsAlerts = 2,  // Pylon Alerts, Banner Sound
        }

        private static readonly ToggleCategory[] ToggleCategoryOrder =
        {
            ToggleCategory.Visual,
            ToggleCategory.Macros,
            ToggleCategory.TtsAlerts,
        };

        private enum HotkeyInputType
        {
            Keyboard = 0,
            MouseLeft = 1,
            MouseRight = 2,
            MouseMiddle = 3,
            MouseX1 = 4,
            MouseX2 = 5,
        }


        private sealed class FavoriteEntry
        {
            public string TypeName;
            public string DisplayName;
        }

        private sealed class PluginRow
        {
            public IPlugin Plugin;
            public string TypeName;
            public string FullName;
            public string DisplayName;
            public ManagerTab Category;
            public bool IsFavorite;
            public bool HiddenFromList;
        }

        private struct ToggleHitRect
        {
            public string Action;
            public RectangleF Rect;

            public ToggleHitRect(string action, RectangleF rect)
            {
                Action = action;
                Rect = rect;
            }
        }

        private sealed class MenuLayout
        {
            public RectangleF Dot;
            public RectangleF Window;
            public RectangleF Title;
            public RectangleF DotButton;
            public RectangleF HotkeyLabel;
            public RectangleF HotkeyButton;
            public RectangleF MoveButton;
            public RectangleF DebugButton;
            public RectangleF HideButton;
            public RectangleF CloseHudButton;

            public RectangleF PageTabBand;
            public RectangleF StatusBar;
            public RectangleF TopControlBar;
            public RectangleF ContentPane;
            public RectangleF HoverTipsCheck;
            public RectangleF HoverTipsLabel;
            public RectangleF MenuCursorCheck;
            public RectangleF MenuCursorIcon;

            public RectangleF LeftPane;
            public RectangleF MainPane;
            public RectangleF ListRect;
            public RectangleF ScrollUp;
            public RectangleF ScrollDown;
            public RectangleF ScrollTrack;
            public RectangleF ScrollThumb;
            public RectangleF Footer;

            public readonly Dictionary<MenuPageTab, RectangleF> PageTabRects = new Dictionary<MenuPageTab, RectangleF>();
            public readonly Dictionary<ManagerTab, RectangleF> TabRects = new Dictionary<ManagerTab, RectangleF>();

            // Content-pane scrollbar (used by MAIN and TOGGLES pages)
            public RectangleF ContentScrollUp;
            public RectangleF ContentScrollDown;
            public RectangleF ContentScrollTrack;
        }

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private const uint KEYEVENTF_KEYUP_SIMPLE = 0x0002;
        private const byte VK_RETURN = 0x0D;
        private const byte VK_CONTROL = 0x11;
        private const byte VK_V = 0x56;

        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;

        private readonly List<FavoriteEntry> _favorites = new List<FavoriteEntry>();
        private readonly List<PluginRow> _plugins = new List<PluginRow>();
        private readonly Dictionary<string, RectangleF> _lastHitRects = new Dictionary<string, RectangleF>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _localizedPowerNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private readonly MenuLayout _layout = new MenuLayout();
        private readonly List<PluginRow> _activeRows = new List<PluginRow>();

        private bool _layoutDirty = true;
        private bool _activeRowsDirty = true;

        public bool HoverTipsEnabled { get; private set; } = true;
        public Action<string,string,string,RectangleF> HoverTipsPainter;
        public bool HoverTipsMenuVisible { get { return _visible; } }
        public int HoverTipsContext
        {
            get { unchecked { return ((((((int)_activePage*31+(int)_activeToggleCategory)*31+_mainScroll)*31
                +_visualScroll)*31+_macrosScroll)*31+_ttsAlertsScrollPx)*31+_autoGemSpecificScroll; } }
        }
        public bool HoverTipsBlocked
        {
            get { return _editMode || _capturingHotkey || _draggingWindow || _draggingDot
                || _draggingScrollThumb || _draggingMacrosThumb || _draggingVisualThumb
                || _draggingMainThumb || _draggingTtsScrollThumb || _draggingGlobalTtsSlider
                || _draggingAutoGemSpecificScrollThumb || _playerBuffsHotkeyCapture
                || _genMonkMeleeHotkeyCapture || _genMonkTargetControlCapture || _zbarbAutoSnapHotkeyCapture || _waveOfLightAssistCapture || _zoomAwareKeyCapture >= 0
                || _playerCoeHotkeyCapture || _playerCoeElementHotkeyCapture || _minimapHotkeyCapture
                || _partyInspectorHotkeyCapture || _tipsPlayerMarkerHotkeyCapture
                || _autoLootPauseHotkeyCapture || _pestilenceRgkJuggerHotkeyCapture
                || _pestilenceRgkOculusHotkeyCapture || _inariusRgkJuggerHotkeyCapture
                || _autoSkillKeybindCaptureSlot>=0 || _ttsCustomMessageHotkeyCaptureIndex>=0
                || _asHotkeyCaptureActive.Any(x=>x) || _capturingHudHotkeyIdx>=0; }
        }
        private struct HoverHelpRegion
        {
            public string Action, Parent, Title; public RectangleF Rect;
        }
        private readonly List<HoverHelpRegion> _hoverHelpRegions = new List<HoverHelpRegion>(256);
        private string _hoverHelpParent="", _hoverHelpTitle="";
        private RectangleF _hoverHelpClip;
        private bool _visible = false;
        private bool _showDot = true;
        private bool _showUpdateChangelog;
        private int _updateChangelogScrollOffset;
        private string _updateChangelogSource;
        private float _updateChangelogWidth = -1f;
        private string[] _updateChangelogLines = new string[0];
        private volatile MenuClickRegions _menuClickRegions;

        private sealed class MenuClickRegions
        {
            public readonly RectangleF Window, Dot;
            public readonly bool ModalOpen;
            public MenuClickRegions(RectangleF window, RectangleF dot, bool modalOpen)
            {
                Window = window;
                Dot = dot;
                ModalOpen = modalOpen;
            }
        }
        private bool _editMode = false;

        private bool _draggingWindow = false;
        private bool _draggingDot = false;
        private bool _draggingScrollThumb = false;
        private bool _menuConsumedLeftMouseDown = false;
        private bool _hideButtonMouseDown = false;
        private int _lastMenuBoundaryLeftUpTick = int.MinValue;

        private float _dragOffsetX;
        private float _dragOffsetY;
        private float _scrollDragOffsetY;

        private RectangleF _windowRect = new RectangleF(430f, 100f, 980f, 770f);
        private RectangleF _dotRect = new RectangleF(DefaultDotBaseX, DefaultDotBaseY, 60f, 60f);
        private bool _dotAuto = true;
        private IUiElement _menuResourceOrb;

        private ManagerTab _activeTab = ManagerTab.All;
        private MenuPageTab _activePage = MenuPageTab.Main;
        private ToggleCategory _activeToggleCategory = ToggleCategory.Visual;
        private int _toggleDetailScroll = 0;
        private int _macrosScroll = 0;
        private int _macrosTotalItems = 0;
        private int _macrosVisibleItems = 1;
        private bool _draggingMacrosThumb = false;
        private float _macrosScrollDragOffsetY = 0f;
        private RectangleF _macrosScrollUpRect = RectangleF.Empty;
        private RectangleF _macrosScrollDownRect = RectangleF.Empty;
        private RectangleF _macrosScrollTrackRect = RectangleF.Empty;
        private RectangleF _macrosScrollThumbRect = RectangleF.Empty;
        private readonly HashSet<string> _macroFavorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _collapsedMacroSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private const string MacroFavoritesSection = "Favorites";
        private const string MacroSectionAction = "macro:section:expand:";
        private static readonly string[] MacroSectionNames = {
            "Automation", "Barbarian", "Crusader", "Demon Hunter", "Monk", "Necromancer", "Witch Doctor", "Wizard"
        };
        private readonly HashSet<string> _visualFavorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Key _waveOfLightAssistKey = Key.Unknown;
        private bool _waveOfLightAssistEnabled = true;
        private bool _waveOfLightAssistCapture;
        private bool _zoomAwareExpanded;
        private int _zoomAwareKeyCapture = -1;
        private const string WaveOfLightAssistToggle = "macro:wol:toggle";
        private const string WaveOfLightAssistHotkey = "macro:wol:hotkey";
        private Key _zbarbAutoSnapHotkey = Key.Space;
        private bool _zbarbAutoSnapHotkeyCapture = false;
        private bool _zbarbAutoSnapExpanded = false;
        private bool _zdhHelperExpanded = false;
        private bool _genMonkExpanded = false;
        private const string MonkDashPluginType = "MonkDashingStrikeHoldPlugin";
        private bool _monkDashExpanded;
        private readonly Dictionary<string, bool> _monkDashOverrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private bool _impaleExpanded = false;
        private bool _genMonkMeleeHotkeyCapture, _genMonkTargetControlCapture;
        private int _zbarbAutoSnapConeDegrees = 30;
        private const int ZBarbAutoSnapConeMin = 8;
        private const int ZBarbAutoSnapConeMax = 45;
        private const int ZBarbAutoSnapConeDefault = 30;
        private static readonly string[] ZBarbAutoSnapPluginTypeNames =
        {
            "s7o_ZB_AutoSnap",
            "s7o_ZBarbAutoSnap",
            "ZBarb_SpearSnap"
        };

        // ── VISUAL / HUD language ─────────────────────────────────────────────────────
        private bool _mapViewerExpanded;
        private IPlugin _mapViewerPlugin;
        private Func<string,object[],object> _mapViewerGet;
        private int _mapViewerLookupTick=int.MinValue;
        private bool _minimapExpanded, _minimapHotkeyCapture;
        private IPlugin _minimapPlugin;
        private Action<bool, Key, Color, float> _configureMinimap;
        private FieldInfo[] _minimapFields;
        private int _minimapProbeAt = int.MinValue;
        private Key _minimapHotkey = Key.Grave;
        private Color _minimapColor = Color.FromArgb(80,185,220);
        private float _minimapOpacity = 100f;
        private bool _minimapEnabled;

        private bool _hudLanguageExpanded = false;
        private string _hudLanguageCode = "enUS";
        private readonly bool[] _hudLanguageAvailable = new bool[HudLanguageCodes.Length];

        private static readonly string[] HudLanguageCodes =
        {
            "deDE", "enUS", "esES", "esMX", "frFR", "itIT", "koKR",
            "plPL", "ptBR", "ptPT", "ruRU", "zhTW", "zhCN"
        };

        private static readonly string[] HudLanguageNames =
        {
            "Deutsch", "English", "Español (Europa)", "Español (Latinoamérica)",
            "Français", "Italiano", "한국어", "Polski", "Português (Brasil)",
            "Português (Portugal)", "Русский", "繁體中文", "简体中文"
        };

        private static readonly string[] HudLanguageButtonNames =
        {
            "DEUTSCH", "ENGLISH", "ESPAÑOL EU", "ESPAÑOL MX", "FRANÇAIS", "ITALIANO",
            "한국어", "POLSKI", "PORTUGUÊS BR", "PORTUGUÊS PT", "РУССКИЙ",
            "繁體中文", "简体中文"
        };

        // ── VISUAL / movable player Convention of Elements overlay ────────────────────
        private const float PlayerCoeDefaultOpacity = 0.70f;
        private const float PlayerCoeDefaultSizeMultiplier = 0.75f;
        private bool _visPlayerCoeEnabled = true;
        private bool _visPlayerCoeExpanded = false;
        private float _playerCoeOpacity = PlayerCoeDefaultOpacity;
        private float _playerCoeSizeMultiplier = PlayerCoeDefaultSizeMultiplier;
        private Key _playerCoeHotkey = Key.F2;
        private Key _playerCoeElementHotkey = Key.F3;
        private bool _playerCoeHotkeyCapture = false;
        private bool _playerCoeElementHotkeyCapture = false;

        // ── VISUAL overlay state ───────────────────────────────────────────────────────
        private bool _visPlayerCircleEnabled = false;    private bool _visPlayerCircleExpanded = false;
        private float _visPlayerCircleYards = 25f;       private int  _visPlayerCircleColorIdx = 3;
        private int   _visPlayerCircleTone  = 5;         private float _visPlayerCircleThickness = 2f;

        private bool  _visMouseCircleEnabled = false;    private bool  _visMouseCircleExpanded = false;
        private float _visMouseCircleYards = 10f;        private int   _visMouseCircleColorIdx = 3;
        private int   _visMouseCircleTone   = 5;         private float _visMouseCircleThickness = 2f;

        private bool  _visLineToTargetEnabled = false;   private bool  _visLineToTargetExpanded = false;
        private int   _visLineToTargetColorIdx = 3;      private int   _visLineToTargetTone = 5;
        private float _visLineToTargetThickness = 2f;

        private bool  _visTargetReticleEnabled = false;  private bool  _visTargetReticleExpanded = false;
        private int   _visTargetReticleColorIdx = 0;     private int   _visTargetReticleTone = 5;
        private float _visTargetReticleSize = 1.0f;

        private bool  _visReticleOutlineEnabled = false; private bool  _visReticleOutlineExpanded = false;
        private int   _visReticleOutlineColorIdx = 3;    private int   _visReticleOutlineTone = 5;
        private float _visReticleOutlineThickness = 2.0f;

        private bool  _visClickAnimEnabled = true;
        private bool  _visClickAnimExpanded = false;
        private const float VisualClickAnimationDurationMs = 480f;

        // Default for new users: orange, normal tone, size 1.0, line 1.5.
        private int   _visClickAnimColorIdx = 1;       // orange
        private int   _visClickAnimTone = 5;
        private float _visClickAnimSize = 1.0f;
        private float _visClickAnimThickness = 1.5f;

        // VISUAL / Menu Button.  Fresh-install defaults mirror the release INI
        // menu-button style only: lower-right position, large closed/open sizes,
        // red closed tone 3 and green open tone 3.
        private bool  _visMenuButtonExpanded = false;
        private int   _menuButtonClosedColorIdx = 0;
        private int   _menuButtonClosedTone = 3;
        private float _menuButtonClosedSize = 60f;
        private int   _menuButtonOpenColorIdx = 3;
        private int   _menuButtonOpenTone = 3;
        private float _menuButtonOpenSize = 70f;

        private long  _visClickAnimStartTicks = 0L;
        private float _visClickAnimX = 0f;
        private float _visClickAnimY = 0f;

        private bool  _visMinionCirclesEnabled = false;  private bool  _visMinionCirclesExpanded = false;
        private int   _visMinionColorIdx = 6;            private int   _visMinionTone = 5;
        private float _visMinionThickness = 1.8f;

        private bool  _visSiphonEnabled = false;         private bool  _visSiphonExpanded = false;
        private int   _visSiphonColorIdx = 5;            private int   _visSiphonTone = 5;
        private float _visSiphonDotSize = 3.35f;

        private const int VisualRemoteSiphonConfirmSamples = 2;
        private const int VisualRemoteSiphonActivityHoldMs = 500;
        private static readonly uint[] VisualRemoteSiphonIdentityModifiers =
        {
            0u, 0xFFFFFu, 0xFFFFFFFFu, 2147483647u
        };

        private sealed class VisualRemoteSiphonState
        {
            public uint CandidateIdentity;
            public int CandidateSamples;
            public uint TargetIdentity;
            public long ActivityUntilMs;
            public long TargetUntilMs;
            public int LastPlayerSeenTick;
            public int LastSampleTick;
            public bool IsDeathNovaRole;
        }

        private sealed class VisualRemoteSiphonRenderEntry
        {
            public ulong PlayerKey;
            public bool IsDeathNovaRole;
            public uint TargetIdentity;
            public IMonster Target;
        }

        private readonly Dictionary<ulong, VisualRemoteSiphonState> _visualRemoteSiphonStates =
            new Dictionary<ulong, VisualRemoteSiphonState>();
        private readonly List<VisualRemoteSiphonRenderEntry> _visualRemoteSiphonRenderEntries =
            new List<VisualRemoteSiphonRenderEntry>();
        private readonly Dictionary<uint, int> _visualRemoteSiphonTargetRoles =
            new Dictionary<uint, int>();
        private readonly List<ulong> _visualRemoteSiphonRemovalKeys = new List<ulong>();

        private bool  _visGuardianSentryEnabled = false; private bool  _visGuardianSentryExpanded = false;
        private int   _visGuardianSentryColorIdx = 0;    private int   _visGuardianSentryTone = 10;
        private float _visGuardianSentryThickness = 4.0f;
        private const float VisualGuardianSentryYards = 16f;

        private bool  _visValleyOfDeathEnabled = false;  private bool  _visValleyOfDeathExpanded = false;
        private int   _visValleyOfDeathColorIdx = 5;     private int   _visValleyOfDeathTone = 5;
        private float _visValleyOfDeathThickness = 4.0f;
        private const float VisualValleyOfDeathYards = 15f;
        private const float VisualValleyOfDeathSeconds = 15f;

        // VISUAL / standalone s7o_Simulacrum_HP_Bars controls.
        // Drawing/color ramp stays in the standalone plugin so it remains shareable.
        private bool  _visSimHpBarsEnabled = true;
        private bool  _visSimHpBarsExpanded = false;
        private bool  _simHpShowOwn = true;
        private bool  _simHpShowOther = true;
        private float _simHpOwnWidthScale = 0.80f;
        private float _simHpOwnHeightScale = 1.50f;
        private float _simHpOtherWidthScale = 0.80f;
        private float _simHpOtherHeightScale = 1.50f;

        // VISUAL / standalone s7o_EliteHealthBars controls.
        // Bars and RadiusBottom circles share one renderer but are independent features.
        private const float EliteHpBarDefaultWidth = 270.0f;
        private const float EliteHpBarDefaultHeight = 22.0f;
        private const float EliteGroundCircleDefaultThickness = 3.0f;
        private const float EliteGroundCircleOutlineExtraThickness = 3.5f;
        private bool  _visEliteHpBarsEnabled = true;
        private bool  _visEliteHpBarsExpanded = false;
        private float _eliteHpBarWidth = EliteHpBarDefaultWidth;
        private float _eliteHpBarHeight = EliteHpBarDefaultHeight;
        private bool  _visEliteGroundCirclesEnabled = false;
        private bool  _visEliteGroundCirclesExpanded = false;
        private float _eliteGroundCircleThickness = EliteGroundCircleDefaultThickness;

        private const uint VisualSiphonDebuffSno = 453563u;

        // ── HUD-controlled default monster visual toggles ─────────────────────────────
        // These are runtime controls for existing FreeHUD default plugins.
        // Plagued is intentionally OFF by default because it creates too much clutter.
        private bool _visDangerousAffixVisualsEnabled = true;
        private bool _visDangerousAffixVisualsExpanded = false;
        private bool _affixPlagued = false;
        private bool _affixArcaneSpawn = true;
        private bool _affixMoltenExplosion = true;
        private bool _affixDesecrator = true;
        private bool _affixThunderstorm = true;
        private bool _affixFrozen = true;
        private bool _affixFrozenPulse = true;
        private bool _affixGhomGas = true;
        private bool _explosiveGrotesque = true;
        private bool _affixOrbiter = true;
        private bool _affixWaller = true;
        private bool _affixWormholeMines = true;

        private bool _affixBossFallingRocks = true;
        private bool _affixBossLeapTelegraphs = true;
        private bool _affixBossMeteors = true;
        private bool _affixEchoingNightmareMeteors = true;
        private bool _affixBossKulleHazards = true;
        private bool _affixBossBlighterHazards = true;
        private bool _affixBossRatKingHazards = true;
        private bool _affixBossAdriaGeysers = true;
        private bool _affixBossButcherFire = true;
        private bool _affixBossRimeHazards = true;
        private bool _affixShockTowerHazards = true;
        private bool _affixBossSandmonsterTurretHazards = true;

        private bool _eliteAffixLabelsEnabled = true;
        private bool _dangerousMonsterLabelsEnabled = true;

        // ── VISUAL / Party Inspector ─────────────────────────────────────────────────
        private bool _visPartyInspectorExpanded = false;
        private bool _partyInspectorHotkeyCapture = false;
        private Key _partyInspectorHotkey = Key.F12;

        // ── VISUAL / Tips Helper ─────────────────────────────────────────────────────
        private bool _visTipsHelperEnabled = true;
        private bool _visTipsHelperExpanded = false;
        private bool _visMinimapCursorEnabled = true;
        private bool _tipsUnscathedEnabled = true;
        private bool _visMapCursorExpanded = false;
        private int _visMapCursorColorIdx = 6;
        private float _visMapCursorSize = 1.0f;
        private float _visMapCursorThickness = 1.0f;
        private bool _tipsPrimalEnabled = true;
        private bool _tipsPrimalArrows = true;
        private bool _tipsPrimalText = true;
        private int _tipsPrimalTextColorIdx = 0;
        private int _tipsPrimalTextTone = 5;
        private float _tipsPrimalTextSize = 9.0f;
        private int _tipsPrimalDurationSec = 5;
        private bool _tipsAncientEnabled = true;
        private bool _tipsAncientArrows = true;
        private bool _tipsAncientText = true;
        private int _tipsAncientTextColorIdx = 5;
        private int _tipsAncientTextTone = 5;
        private float _tipsAncientTextSize = 9.0f;
        private int _tipsAncientDurationSec = 5;
        private bool _tipsHealthGlobes = true;
        private int _riftInfoOffsetY;
        private bool _tipsProgressOrbs = true;
        private bool _tipsBloodIsPowerTracker = true;
        private float _tipsHealthDotSize = 0.80f;
        private float _tipsProgressDotSize = 1.05f;
        private bool _tipsPlayerMarkers = true;
        private bool _tipsPlayerMarkerHotkeyCapture = false;
        private Key _tipsPlayerMarkerHotkey = Key.F7;
        private int _tipsPlayer1ColorIdx = 5;
        private int _tipsPlayer1Tone = 5;
        private int _tipsPlayer2ColorIdx = 0;
        private int _tipsPlayer2Tone = 5;
        private int _tipsPlayer3ColorIdx = 3;
        private int _tipsPlayer3Tone = 5;
        private int _tipsPlayer4ColorIdx = 4;
        private int _tipsPlayer4Tone = 5;
        private float _tipsPlayerGroundSize = 30.0f;
        private float _tipsPlayerMinimapDotSize = 7.0f;

        // ── HUD-controlled OpenGR map selector ───────────────────────────────────────
        // Default true + empty set means HUD MENU intentionally leaves all normal maps
        // unchecked. Orek's Dream remains hardcoded inside RiftFishing.
        private bool _openGrMapsExpanded = false;
        private bool _riftMapSelectionHasOverride = true;
        private readonly HashSet<uint> _riftEnabledMapIds = new HashSet<uint>();

        // VISUAL scrollbar state (index-based, same pattern as MACROS)
        private int _visualScroll = 0;
        private int _visualVisibleItems = 0;
        private int _visualTotalItems = 0;
        private bool _draggingVisualThumb = false;
        private float _visualScrollDragOffsetY = 0f;
        private RectangleF _visualScrollUpRect = RectangleF.Empty;
        private RectangleF _visualScrollDownRect = RectangleF.Empty;
        private RectangleF _visualScrollTrackRect = RectangleF.Empty;
        private RectangleF _visualScrollThumbRect = RectangleF.Empty;
        private int _lastVisualScrollUpTick   = int.MinValue;
        private int _lastVisualScrollDownTick = int.MinValue;
        private const float VisualListSlotH = 84f; // 76px row + 8px gap

        // FreeHUD default plugin that draws Focus/Restraint/Taeguk near screen center.
        // Disabled by default via the existing plugin-override system, but users can
        // still enable it from the Plugins page if they prefer it.
        private static readonly string[] DefaultDisabledPluginTypeNames =
        {
            // Stock overlays intentionally disabled by the s7o pack. Users can still
            // override any of these from the Plugins page and the choice is persisted.
            "MiniMapLeftBuffListPlugin",
            "PlayerBottomBuffListPlugin",
            "ExperienceOverBarPlugin",
            "PlayerLeftBuffListPlugin",
            "PlayerRightBuffListPlugin",
            "PlayerTopBuffListPlugin",
            "TopLeftBuffListPlugin",
            "TopRightBuffListPlugin",

            // Redundant or low-value stock overlays. Keep Default source untouched;
            // users can still override these choices from the Plugins page.
            "AttributeLabelListPlugin",
            "DamageBonusPlugin",
            "PortraitBottomStatsPlugin",
            "BannerPlugin",
            "CheatDeathBuffFeederPlugin",
            "CosmeticItemsPlugin",
            "PickupRangePlugin",

            // HUD_MENU supplies a smaller cooldown-only painter for the native skill bar.
            "OriginalSkillBarPlugin",
            "OriginalHealthPotionSkillPlugin",

            // Build-specific helpers remain opt-in.
            "s7o_Pestilence_RGK",
            "s7o_Inarius_RGK",
        };

        private readonly Dictionary<string, bool> _pluginEnabledOverrides =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _macroToggleFlashTicks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private s7o_AutoSkill _autoSkillPlugin = null;
        private s7o_Pestilence_RGK _pestilenceRgkPlugin = null;
        private s7o_Inarius_RGK _inariusRgkPlugin = null;
        private s7o_InventoryAdjustments _inventoryPlugin = null;
        private s7o_AutoLoot _autoLootPlugin = null;
        private s7o_TipsHelper _tipsHelperPlugin = null;
        private bool _autoSkillKeybindsExpanded = false;
        private int _autoSkillKeybindCaptureSlot = -1;
        private bool _autoLootExpanded = false;
        private bool _autoLootEnabled = false;
        private bool _autoLootPaused = false;
        private bool _autoLootPauseHotkeyCapture = false;
        private Key _autoLootPauseHotkey = Key.F7;
        private int _lastAutoLootPauseHotkeyTick = int.MinValue;
        private int _autoLootToastStartTick = int.MinValue;
        private string _autoLootToastText = string.Empty;
        private bool _autoLootPrimals = true;
        private bool _autoLootAncients = true;
        private bool _autoLootLegendaries = true;
        private bool _autoLootGems = true;
        private bool _autoLootGifts = true;
        private bool _autoLootScreams = true;
        private bool _autoLootTrash = false;
        private bool _autoLootMaterials = true;
        private bool _autoLootDeathsBreath = false;
        private bool _autoLootTalkToUrshi = false;
        private int _autoLootNormalRangeYards = s7o_AutoLoot.DefaultNormalPickupRangeYards;
        private int _autoLootEventRangeYards = s7o_AutoLoot.DefaultEventPickupRangeYards;
        private bool _inventoryDropExpanded = false;
        private bool _inventoryDropEnabled = true;
        private bool _inventoryDropNonAccountLegendaries = false;
        private bool _inventoryDropTrash = true;
        private bool _inventoryDropGifts = true;
        private bool _inventoryDropScreams = false;
        private bool _inventoryDropGems = false;
        private bool _pestilenceRgkExpanded = false;
        private int _pestilenceRgkNormalStacks = 8;
        private int _pestilenceRgkPowerStacks = 6;
        private bool _pestilenceRgkAutoSnap = true;
        private bool _pestilenceRgkAutoSiphon = true;
        private bool _pestilenceRgkWeave = true;
        private bool _pestilenceRgkTravel = true;
        private bool _pestilenceRgkAutoAssist = true;
        private bool _pestilenceRgkLateRefreshAssist = true;
        private bool _pestilenceRgkPrioritizeDebuffed = true;
        private bool _pestilenceRgkIncludeTrash = true;
        private bool _pestilenceRgkCursorRestore = true;
        private int _pestilenceRgkTargetRange = 70;
        private bool _pestilenceRgkJuggerHotkeyEnabled = true;
        private ushort _pestilenceRgkJuggerHotkeyVk = 0x11;
        private bool _pestilenceRgkJuggerHotkeyCapture = false;
        private ushort _pestilenceRgkOculusHotkeyVk = 0x20;
        private bool _pestilenceRgkOculusHotkeyCapture = false;
        private bool _pestilenceRgkRgAssist = false;
        private bool _pestilenceRgkShowTargetLineReticle = true;
        private bool _pestilenceRgkZeiCircle = false;
        private bool _pestilenceRgkZeiExpanded = false;
        private int _pestilenceRgkZeiColorIdx = 5;
        private int _pestilenceRgkZeiTone = 2;
        private float _pestilenceRgkZeiThickness = 2.4f;
        private bool _inariusRgkExpanded = false;
        private int _inariusRgkNormalStacks = 8;
        private int _inariusRgkPowerStacks = 6;
        private bool _inariusRgkAutoSnap = true;
        private bool _inariusRgkAutoSiphon = true;
        private bool _inariusRgkLateRefreshAssist = true;
        private bool _inariusRgkPrioritizeDebuffed = true;
        private bool _inariusRgkAggressiveScan = false;
        private bool _inariusRgkIncludeTrash = true;
        private bool _inariusRgkCursorRestore = true;
        private bool _inariusRgkShowRangeIndicator = true;
        private bool _inariusRgkShowTargetLineReticle = true;
        private bool _inariusRgkJuggerHotkeyEnabled = true;
        private ushort _inariusRgkJuggerHotkeyVk = 0x20;
        private bool _inariusRgkJuggerHotkeyCapture = false;
        private bool _inariusRgkRgAssist = false;
        private readonly ActionKey[] _autoSkillBindActions =
        {
            ActionKey.Skill1,
            ActionKey.Skill2,
            ActionKey.Skill3,
            ActionKey.Skill4,
            ActionKey.Heal
        };
        private readonly string[] _autoSkillBindSlotLabels = { "1", "2", "3", "4", "POT" };
          // pixel scroll offset inside MACROS detail pane
        private int _lastMacrosScrollUpTick   = int.MinValue;
        private int _lastMacrosScrollDownTick = int.MinValue;
        private bool _globalTtsEnabled = true;
        private int _globalTtsVolume = 50;
        private bool _ttsBroadcastExpanded = false;
        private int _ttsCustomMessageHotkeyCaptureIndex = -1;
        private int _ttsCustomMessageEditIndex = -1;
        private bool _ttsCustomDefaultsSeeded = false;
        private int _ttsCustomDefaultsSeedVersion = 0;
        private bool _ttsPendingKeyboardAutoScroll = false;

        private const int MaxTtsCustomMessages = 12;
        private const int TtsCustomDefaultsCurrentVersion = 3;
        private const int MaxTtsCustomMessageChars = 64;
        private const char TtsKeyboardFakeSpaceChar = '\u00A0'; // legacy editor-space marker from prior builds
        private const string TtsDuplicateLineSalt = "\u00A0";
        private const int TtsScrollStepPx = 42;

        private string _lastTtsBroadcastNormalizedPayload = string.Empty;
        private bool _ttsBroadcastDuplicateSaltOn = false;

        private int _ttsAlertsScrollPx = 0;
        private int _ttsAlertsContentHeightPx = 0;
        private int _ttsAlertsViewportHeightPx = 0;

        private RectangleF _ttsScrollUpRect = RectangleF.Empty;
        private RectangleF _ttsScrollDownRect = RectangleF.Empty;
        private RectangleF _ttsScrollTrackRect = RectangleF.Empty;
        private RectangleF _ttsScrollThumbRect = RectangleF.Empty;
        private bool _draggingTtsScrollThumb = false;
        private float _ttsScrollDragOffsetY = 0f;
        private int _lastTtsScrollUpTick = int.MinValue;
        private int _lastTtsScrollDownTick = int.MinValue;

        private bool _ttsKeyboardCaps = false;
        private bool _ttsKeyboardShiftOnce = false;

        private sealed class TtsCustomMessage
        {
            public string Text = string.Empty;
            public Key Hotkey = Key.Unknown;
        }

        private readonly List<TtsCustomMessage> _ttsCustomMessages = new List<TtsCustomMessage>();
        private readonly List<bool> _ttsCustomHotkeyDownLatch = new List<bool>();
        private readonly Dictionary<string, int> _ttsButtonFlashTicks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _visualButtonFlashTicks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private RectangleF _globalTtsSliderTrack = RectangleF.Empty;
        private RectangleF _globalTtsSliderThumb = RectangleF.Empty;
        private bool _draggingGlobalTtsSlider = false;
        private int _lastTtsVolMinusTick = int.MinValue;
        private int _lastTtsVolPlusTick = int.MinValue;
        private int _loadedSettingsVersion = 0;

        private int _scroll = 0;
        private int _lastRefreshTick = int.MinValue;
        private bool _pluginCacheRefreshRequested = false;
        private int _nextVisiblePluginRefreshTick = int.MinValue;
        private int _startupPluginRefreshUntilTick = int.MinValue;
        private int _nextStartupPluginRefreshTick = int.MinValue;
        private string _status = "READY";
        private bool _resourcesReady = false;
        // Independent XP tracker: the local player's raw cumulative Paragon XP is the
        // only XP source; rate and elapsed time are owned entirely by this resettable tracker.
        // Sampling is intentionally low-rate and persistence is batched.
        private const int XpSampleIntervalMs = 250;
        private const int XpPersistIntervalMs = 60000;
        // Retain each source's high-water mark across same-hero transitions. Lower
        // stale samples cannot manufacture XP when corrected, and combat needs no quiet window.
        private bool _xpTrackerEnabled = true;
        private bool _xpTrackerExpanded = false;
        private bool _playerBuffsExpanded, _playerBuffsHotkeyCapture;
        public bool PlayerBuffsEditingBlocked { get { return _visible || IsChatEntryOpen(); } }
        private s7o_buffs GetPlayerBuffsPlugin() { return FindPluginByTypeName("s7o_buffs") as s7o_buffs; }
        private bool _xpTrackerPersist = true;
        private double _xpAllGained, _xpAllSeconds, _xpGrGained, _xpGrSeconds;
        private double _xpLastAll = -1d, _xpLastGr = -1d;
        private uint _xpSourceHeroId;
        private long _xpLastWallTicks;
        private bool _xpAllSourceSettling = true;
        private int _xpAllStableSinceTick = int.MinValue;
        private bool _xpAllContextKnown;
        private uint _xpAllAreaSno;
        private bool _xpAllWasInTown;
        private int _xpNextSampleTick = int.MinValue;
        private int _xpGrStartTick = int.MinValue;
        private int _xpGrLastGameTick = int.MinValue;
        private bool _xpGrComplete;
        private bool _xpGrRewardPending;
        private int _xpGrRewardClosingTick = int.MinValue;
        private double _xpGrRewardBuffered;
        private bool _xpDirty;
        private int _xpLastSaveTick = int.MinValue;
        private IBrush _xpPanelBrush, _xpPanelBorder, _xpRowBrush, _xpResetBrush;
        private IFont _xpLabelFont, _xpValueFont, _xpResetFont;
        private bool _capturingHotkey = false;
        private bool _debugLogging = false;
        private int _lastHotkeyTick = int.MinValue;
        private string _debugLogPath = string.Empty;
        private IKeyEvent _menuKeyEvent;

        private const string AutoGemUiOwnerName = "s7o_HUD_MENU";

        // ── HUD Hotkeys panel (MAIN page) ─────────────────────────────────────────────
        private bool _hotkeysExpanded = true;
        private int _lastHotkeyResetTick = int.MinValue;

        // Per-hotkey capture state
        private int _capturingHudHotkeyIdx = -1; // -1 = not capturing

        // Hotkey definitions (from config/hotkeys.xml)
        private static readonly string[] HotkeyIds    = { "exit",  "hide_hud", "reload_pickit", "capture", "capture_with_overlay", "stat_tracker", "debug_overlay", "save_debug_data", "reset_session" };
        private static readonly string[] HotkeyLabels = { "Exit TurboHUD", "Hide HUD", "Reload PickIt", "Screenshot", "Screenshot+Overlay", "Stat Tracker", "Debug Overlay", "Save Debug Data", "Reset Session" };
        private static readonly string[] HotkeyDefMod = { "Ctrl",  "",   "",    "Alt",  "Ctrl+Alt",  "",    "",     "Ctrl+Alt",  "Ctrl+Alt" };
        private static readonly string[] HotkeyDefKey = { "End",   "F4", "F3",  "C",    "C",         "F5",  "F11",  "D",         "R" };

        // Current runtime hotkey values (may differ from defaults after user edits)
        private string[] _hudHotkeyMod;
        private string[] _hudHotkeyKey;

        // ── Content-pane scrollbar flash ticks ────────────────────────────────────────
        private int _lastPluginsScrollUpTick   = int.MinValue;
        private int _lastPluginsScrollDownTick = int.MinValue;

        private bool _autoGemExpanded = true;
        private bool _autoGemSpecificExpanded = false;
        private int _autoGemSpecificScroll = 0;

        private RectangleF _autoGemSpecificScrollTrack = RectangleF.Empty;
        private RectangleF _autoGemSpecificScrollThumb = RectangleF.Empty;
        private bool _draggingAutoGemSpecificScrollThumb = false;
        private float _autoGemSpecificScrollDragOffsetY = 0f;
        private int _autoGemSpecificVisibleRows = 1;
        private int _autoGemSpecificMaxScroll = 0;
        private int _lastAutoGemSpecificScrollUpTick = int.MinValue;
        private int _lastAutoGemSpecificScrollDownTick = int.MinValue;
        private int _lastAutoGemSpecificScrollTrackTick = int.MinValue;

        // ── MAIN / AutoSnap ────────────────────────────────────────────────────────
        private bool _autoSnapExpanded = true;

        private readonly string[] _autoSnapLabels = { "1", "2", "3", "4", "L", "R" };
        private readonly int[] _autoSnapSlots = { 0, 1, 2, 3, 4, 5 };

        // UI order: 0-3 = Skill1-4, 4 = LeftSkill, 5 = RightSkill
        private bool[] _asEnabled = new bool[6];

        private int _autoSnapMode = 0; // 0 = Near Me, 1 = Cursor
        private int _autoSnapMeleeRangeYards = 80;
        private int _autoSnapRangedRangeYards = 25;

        private bool _autoSnapLeftClickForceStandStill = true;
        private bool _autoSnapRestoreCursor = false;
        private bool _autoSnapIgnoreJuggernauts = true;
        private bool _autoSnapIgnoreMinions = false;

        // AutoSnap UI safety master toggle.
        // When true, AutoSnap refuses screen targets inside explicit no-click UI masks.
        public bool AutoSnapAvoidUiRegions = true;

        // Use the user-provided red-mask regions instead of a broad bottom-screen band.
        // This avoids blocking large usable/clickable parts of the lower playfield.
        public bool AutoSnapUseExplicitNoClickMask = true;

        // Legacy broad bottom band is intentionally OFF by default.
        // Enable manually only if the explicit mask is not enough for a user.
        public bool AutoSnapUseLegacyBottomBand = false;

        // AutoSnap safety: Orlash clone/helper actors can expose elite/minion-like metadata.
        // Ignore them as AutoSnap targets so they do not steal targeting from the real boss.
        public bool AutoSnapIgnoreOrlashClones = true;

        // Kept for optional legacy fallback only. Not used unless AutoSnapUseLegacyBottomBand = true.
        public float AutoSnapUnsafeBottomFrac = 0.24f;
        public float AutoSnapUnsafeBottomMinPx = 210f;
        public float AutoSnapUnsafeBottomMaxPx = 300f;

        // Optional padding around the explicit red-mask rectangles.
        // Keep 0 by default because the user hand-marked the intended no-click areas.
        public float AutoSnapNoClickMaskPaddingPx = 0f;

        // AutoSnap safety: avoid clicking directly on player/party portrait face icons.
        // Uses IPlayer.PortraitUiElement instead of guessed raw UI paths.
        // This intentionally does NOT block the whole portrait frame or minimap.
        public bool AutoSnapAvoidPlayerPortraitFaces = true;

        // Keep this 0 by default so the clickable portrait frame around the face remains usable.
        // If testing shows the icon rect is slightly too tight, set to 1-3 px.
        public float AutoSnapPortraitFacePaddingPx = 0f;

        private bool _asHotkeysEnabled = false;
        private bool _asHotkeysOnly = false;
        private bool _autoSnapHotkeysExpanded = false;

        private HotkeyInputType[] _asHotkeyInputTypes =
        {
            HotkeyInputType.Keyboard,
            HotkeyInputType.Keyboard,
            HotkeyInputType.Keyboard,
            HotkeyInputType.Keyboard,
            HotkeyInputType.Keyboard,
            HotkeyInputType.Keyboard
        };

        private Key[] _asHotkeyKeys =
        {
            Key.Space,
            Key.Space,
            Key.Space,
            Key.Space,
            Key.Space,
            Key.Space
        };

        private Keys[] _asHotkeyWinKeys =
        {
            Keys.Space,
            Keys.Space,
            Keys.Space,
            Keys.Space,
            Keys.Space,
            Keys.Space
        };

        private string[] _asHotkeyLabels =
        {
            "[Space]",
            "[Space]",
            "[Space]",
            "[Space]",
            "[Space]",
            "[Space]"
        };

        private bool[] _asHotkeyCaptureActive = new bool[6];

        // Skill cache used by AutoSnap.
        private IPlayerSkill[] _asSkills = new IPlayerSkill[6];
        // AutoSnap transient runtime state.
        private uint _asLockedAcdId = 0u;
        private int _asLastMoveTick = 0;
        private bool _asLeftStandStillOwned = false;

        private bool _asRestoreTrackActive = false;
        private bool _asRestoreWasMoved = false;
        private int _asRestoreStartTick = 0;
        private float _asRestoreSavedX = 0f;
        private float _asRestoreSavedY = 0f;
        private ActionKey _asRestoreKey = ActionKey.Unknown;

        private bool _asHotkeyRequestPending = false;
        private int _asHotkeyRequestSlot = -1;
        private int _asHotkeyRequestTick = 0;
        private float _asHotkeyRequestCursorX = 0f;
        private float _asHotkeyRequestCursorY = 0f;
        private float _asHotkeySavedX = 0f;
        private float _asHotkeySavedY = 0f;

        private bool _asHotkeyCastPending = false;
        private int _asHotkeyCastTick = 0;
        private ActionKey _asHotkeyCastAction = ActionKey.Unknown;

        // Synthetic hotkey taps are released asynchronously on a later collect pass.
        // This preserves the short key/mouse hold without blocking FreeHUD's main thread.
        private bool _asSyntheticReleasePending = false;
        private ActionKey _asSyntheticReleaseAction = ActionKey.Unknown;
        private int _asSyntheticReleaseAtMs = int.MinValue;
        private const int AnySnapSyntheticHoldMs = 8;

        private bool _asHotkeyRestorePending = false;
        private int _asHotkeyRestoreTick = 0;

        private bool _asReleaseRestorePending = false;
        private int _asReleaseRestoreSlot = -1;
        private int _asReleaseRestorePressStartTick = 0;
        private float _asReleaseRestoreX = 0f;
        private float _asReleaseRestoreY = 0f;

        private int _asHotkeyActiveSlot = -1;
        private int _asHotkeyPressStartTick = 0;
        private float _asHotkeyAimX = 0f;
        private float _asHotkeyAimY = 0f;

        private bool[] _asHotkeyDownPrev = new bool[6];
        private const int AnySnapHotkeyHoldRepeatStartTicks    = 12;
        private const int AnySnapHotkeyHoldRepeatIntervalTicks = 2;

        private int[] _asHotkeyHoldStartTick =
        {
            -1000000, -1000000, -1000000, -1000000, -1000000, -1000000
        };

        private int[] _asHotkeyLastRepeatTick =
        {
            0, 0, 0, 0, 0, 0
        };

        // About 2 seconds at 60 game ticks/sec.
        // Quick tap restores cursor. Long hold/channel does not.
        private const int AnySnapRestoreCursorMaxHoldTicks = 120;
        private const float AnySnapRestoreMinMovePxSq = 16f;
        private const int AnySnapHotkeyPreCastDelayTicks = 1;

        // Suppress the normal held-action AutoSnap path for a few ticks after
        // this plugin injects an AutoSnap hotkey cast. Without this, synthetic
        // 1/2/3/4/L/R taps can echo through Hud.Input and be mistaken for a
        // physical held skill, which can start an unintended held-action loop.
        private ActionKey _asSuppressHeldActionKey = ActionKey.Unknown;
        private int _asSuppressHeldActionUntilTick = 0;
        private const int AnySnapSyntheticActionEchoSuppressTicks = 6;


        // ── MAIN content scrollbar ───────────────────────────────────────────────
        private int _mainScroll = 0;
        private int _mainTotalItems = 0;
        private int _mainVisibleItems = 1;

        private bool _draggingMainThumb = false;
        private float _mainScrollDragOffsetY = 0f;

        private RectangleF _mainScrollUpRect = RectangleF.Empty;
        private RectangleF _mainScrollDownRect = RectangleF.Empty;
        private RectangleF _mainScrollTrackRect = RectangleF.Empty;
        private RectangleF _mainScrollThumbRect = RectangleF.Empty;

        private int _lastMainScrollUpTick = int.MinValue;
        private int _lastMainScrollDownTick = int.MinValue;

        private readonly Dictionary<string, RectangleF> _mainHitRects =
            new Dictionary<string, RectangleF>(StringComparer.OrdinalIgnoreCase);

        private readonly List<ToggleHitRect> _togglesHitRects =
            new List<ToggleHitRect>();

        private readonly Dictionary<string, RectangleF> _globalHitRects =
            new Dictionary<string, RectangleF>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] AutoGemNames =
        {
            "Bane of the Powerful",
            "Bane of the Stricken",
            "Bane of the Trapped",
            "Boon of the Hoarder",
            "Boyarsky's Chip",
            "Enforcer",
            "Esoteric Alteration",
            "Gem of Ease",
            "Gem of Efficacious Toxin",
            "Gogok of Swiftness",
            "Iceblink",
            "Invigorating Gemstone",
            "Legacy of Dreams",
            "Mirinae, Teardrop of the Starweaver",
            "Molten Wildebeest's Gizzard",
            "Moratorium",
            "Mutilation Guard",
            "Pain Enhancer",
            "Simplicity's Strength",
            "Taeguk",
            "Wreath of Lightning",
            "Whisper of Atonement",
            "Zei's Stone of Vengeance",
        };

        private string GetAutoGemDisplayName(int index)
        {
            if (index < 0 || index >= AutoGemNames.Length)
                return string.Empty;

            try
            {
                ISnoItem snoItem = null;
                switch (index)
                {
                    case 0:  snoItem = Hud.Sno.SnoItems.Unique_Gem_001_x1; break;
                    case 1:  snoItem = Hud.Sno.SnoItems.Unique_Gem_018_x1; break;
                    case 2:  snoItem = Hud.Sno.SnoItems.Unique_Gem_002_x1; break;
                    case 3:  snoItem = Hud.Sno.SnoItems.Unique_Gem_014_x1; break;
                    case 4:  snoItem = Hud.Sno.SnoItems.Unique_Gem_020_x1; break;
                    case 5:  snoItem = Hud.Sno.SnoItems.Unique_Gem_010_x1; break;
                    case 6:  snoItem = Hud.Sno.SnoItems.Unique_Gem_016_x1; break;
                    case 7:  snoItem = Hud.Sno.SnoItems.Unique_Gem_003_x1; break;
                    case 8:  snoItem = Hud.Sno.SnoItems.Unique_Gem_005_x1; break;
                    case 9:  snoItem = Hud.Sno.SnoItems.Unique_Gem_008_x1; break;
                    case 10: snoItem = Hud.Sno.SnoItems.Unique_Gem_021_x1; break;
                    case 11: snoItem = Hud.Sno.SnoItems.Unique_Gem_009_x1; break;
                    case 12: snoItem = Hud.Sno.SnoItems.Unique_Gem_023_x1; break;
                    case 13: snoItem = Hud.Sno.SnoItems.Unique_Gem_007_x1; break;
                    case 14: snoItem = Hud.Sno.SnoItems.Unique_Gem_017_x1; break;
                    case 15: snoItem = Hud.Sno.SnoItems.Unique_Gem_011_x1; break;
                    case 16: snoItem = Hud.Sno.SnoItems.Unique_Gem_019_x1; break;
                    case 17: snoItem = Hud.Sno.SnoItems.Unique_Gem_006_x1; break;
                    case 18: snoItem = Hud.Sno.SnoItems.Unique_Gem_013_x1; break;
                    case 19: snoItem = Hud.Sno.SnoItems.Unique_Gem_015_x1; break;
                    case 20: snoItem = Hud.Sno.SnoItems.Unique_Gem_004_x1; break;
                    case 21: snoItem = Hud.Sno.SnoItems.P73_Unique_Gem_150; break;
                    case 22: snoItem = Hud.Sno.SnoItems.Unique_Gem_012_x1; break;
                }

                if (snoItem != null && !string.IsNullOrWhiteSpace(snoItem.NameLocalized))
                    return snoItem.NameLocalized;
            }
            catch { }

            return DisplayText(AutoGemNames[index]);
        }

        private string GetAutoGemDisplayName(string englishName)
        {
            if (s7o_AutoGemUpgradeState.IsManualSpecificGem(englishName))
                return s7o_Localization.Get("overlay.autogem.manual_mode", "Manual Mode");

            for (int i = 0; i < AutoGemNames.Length; i++)
                if (string.Equals(AutoGemNames[i], englishName, StringComparison.OrdinalIgnoreCase))
                    return GetAutoGemDisplayName(i);

            return DisplayText(englishName ?? string.Empty);
        }

        private IUiElement _chatEditLine;

        private IBrush _bShadow, _bFrame, _bFrameBorder, _bInner, _bTitle, _bPane, _bPaneBorder;
        private IBrush _bRow, _bRowAlt, _bBtnGloss, _bBtnEdge;

        private IBrush _bBtnNormalTop, _bBtnNormalBottom;
        private IBrush _bBtnActiveTop, _bBtnActiveBottom;
        private IBrush _bBtnDangerTop, _bBtnDangerBottom;
        private IBrush _bBtnDangerFlashTop, _bBtnDangerFlashBottom;

        private IBrush _bToggleEdge;
        private IBrush _bToggleOffTop, _bToggleOffBottom;
        private IBrush _bToggleOnTop, _bToggleOnBottom;

        private IBrush _bStarOnTop, _bStarOnBottom;
        private IBrush _bStarOffTop, _bStarOffBottom;

        private IBrush _bScrollTrackSolid, _bScrollThumbGreen, _bScrollThumbGreenActive, _bScrollBorder;
        private IBrush _bGlowOuter;     // outer glow ring on flash
        private IBrush _bGlowInner;     // inner glow ring on flash
        private IBrush _bPaneCover;     // opaque pane color for scroll edge masking

        // Cached VISUAL color-picker brushes: 8 colors x 11 tone levels.
        // This avoids creating swatch/menu-button brushes every frame.
        private readonly IBrush[,] _visualPickerFillBrushes = new IBrush[8, 11];
        private readonly IBrush[,] _visualPickerShadowBrushes = new IBrush[8, 11];
        private IBrush _visualPickerEdgeSelected;
        private IBrush _visualPickerEdgeNormal;
        private readonly Dictionary<string, IBrush> _visualBrushCache =
            new Dictionary<string, IBrush>(StringComparer.Ordinal);
        private GroundTimerDecorator _visGuardianSentryTimer;
        private GroundLabelDecorator _visGuardianSentryLabel;
        private IFont _visGuardianSentryFont;
        private int _visGuardianSentryFontColorIdx = -1, _visGuardianSentryFontTone = -1;
        private readonly Dictionary<IWorldDecorator, bool> _guardianSentryDefaultDecoratorStates = new Dictionary<IWorldDecorator, bool>();

        private IBrush _bDotHalo, _bDotFill, _bDotFillOpen, _bDotShadow, _bDotShadowOpen, _bDotRim, _bDotSpec, _bDotHot, _bEditDash, _bTextDimBg, _bChangelogDim;
        private IBrush _bPreviewBlack;
        private IBrush _bPreviewBorder;
        private IBrush _bPrevGreenDash;
        private IBrush _bPrevRedDash;
        private IBrush _bPrevOrangeDash;
        private IBrush _bPrevBlueDash;
        private IBrush _bPrevPurpleDash;
        private IBrush _bPrevGrey;
        private IBrush _bPrevYellow;
        private IBrush _bPlayerCoePreviewCold;
        private IBrush _bPlayerCoePreviewFire;
        private IBrush _bPlayerCoePreviewPhysical;
        private IBrush _bPlayerCoePreviewPoison;
        private IBrush _bPlayerCoePreviewBorder;
        private IBrush _bPlayerCoePreviewHighlight;
        private readonly ITexture[] _playerCoePreviewTextures = new ITexture[4];
        private BuffRuleCalculator _playerCoePreviewRules;
        private IFont _fTitle, _fLabel, _fSection, _fText, _fSmall, _fButton, _fButtonActive;
        private IFont _fSkillCooldown;
        private OriginalSkillBarPlugin _originalSkillBarPlugin;
        private OriginalHealthPotionSkillPlugin _originalPotionSkillPlugin;
        private IFont _fSmallShadow, _fButtonShadow;
        private IFont _fButtonLarge, _fButtonLargeActive, _fButtonLargeShadow;
        private IFont _fButtonTiny, _fButtonTinyActive, _fButtonTinyShadow;
        private IFont[] _fAutoLootToastGreenFade, _fAutoLootToastRedFade, _fAutoLootToastShadowFade;
        private IFont[] _fAutoLootToastGreenPop, _fAutoLootToastRedPop, _fAutoLootToastShadowPop;
        // Larger outlined row fonts for TOGGLES detail rows only.
        private IFont _fRowTitle, _fRowTitleShadow;
        private IFont _fRowText, _fRowTextShadow;
        private IFont _fStar, _fStarShadow;

        public s7o_HUD_MENU()
        {
            Enabled = true;
            Order = 95000;
        }

        private static string T(string key, string fallback)
        {
            return s7o_Localization.Get(key, fallback);
        }

        private static string TF(string key, string fallback, params object[] args)
        {
            return s7o_Localization.Format(key, fallback, args);
        }

        private static string DisplayText(string englishText)
        {
            return s7o_Localization.Display(englishText);
        }

        private void BuildLocalizedPowerNameCache()
        {
            _localizedPowerNames.Clear();

            try
            {
                if (Hud == null || Hud.Sno == null || Hud.Sno.AllSnoPower == null)
                    return;

                foreach (ISnoPower power in Hud.Sno.AllSnoPower)
                {
                    if (power == null || string.IsNullOrWhiteSpace(power.NameEnglish) || string.IsNullOrWhiteSpace(power.NameLocalized))
                        continue;

                    if (!_localizedPowerNames.ContainsKey(power.NameEnglish))
                        _localizedPowerNames.Add(power.NameEnglish, power.NameLocalized);
                }
            }
            catch
            {
                _localizedPowerNames.Clear();
            }
        }

        public override void Load(IController hud)
        {
            base.Load(hud);
            AppDomain.CurrentDomain.ProcessExit+=OnMenuWheelExit;
            AppDomain.CurrentDomain.DomainUnload+=OnMenuWheelExit;
            s7o_Localization.Load();
            BuildLocalizedPowerNameCache();
            ResetTurboHudLogsDirectory();
            LoadSettings();
            LoadXpTracker();
            RefreshHudLanguageAvailability();
            RefreshHudLanguageSetting();
            ApplyGlobalTtsSettings();
            ClaimAutoGemUiOwnership();
            InitHudHotkeyState();

            try { _chatEditLine = Hud.Render.RegisterUiElement("Root.NormalLayer.chatentry_dialog_backgroundScreen.chatentry_content.chat_editline", null, null); }
            catch { _chatEditLine = null; }
            try
            {
                _menuResourceOrb = Hud.Render.RegisterUiElement(
                    "Root.NormalLayer.game_dialog_backgroundScreenPC.game_progressBar_manaBall", null, null);
            }
            catch { _menuResourceOrb = null; }

            _visible = false;
            _editMode = false;
            _capturingHotkey = false;
            _tipsPlayerMarkerHotkeyCapture = false;
            _playerCoeHotkeyCapture = false; _playerBuffsHotkeyCapture = false;
            _playerCoeElementHotkeyCapture = false;

            _menuKeyEvent = Hud.Input.CreateKeyEvent(true, MenuHotkey, false, false, false);
            _debugLogPath = DebugLogPath();
            ClampRectsToScreen();
            MarkRowsDirty();
            RefreshPluginCache(true);
            _pluginCacheRefreshRequested = false;
            _lastRefreshTick = Environment.TickCount;
            _nextVisiblePluginRefreshTick = unchecked(_lastRefreshTick + VisiblePluginRefreshMs);
            _startupPluginRefreshUntilTick = unchecked(_lastRefreshTick + StartupPluginRefreshDurationMs);
            _nextStartupPluginRefreshTick = int.MinValue;
            LogDebug("s7o_HUD_MENU loaded. Hotkey=" + MenuHotkey + ", debug=" + _debugLogging + ".");
        }

        public void OnNewArea(bool newGame, ISnoArea area)
        {
            EndWaveOfLightAssistCapture();
            DisposeMenuWheel();
            if (!newGame) return;
            // Unavailable/loading frames are not proof that the game session ended.
            _xpGrRewardPending = false;
            _xpGrRewardClosingTick = int.MinValue;
            _xpGrRewardBuffered = 0d;
            _xpGrComplete = false;
            _xpGrStartTick = int.MinValue;
            _xpGrLastGameTick = int.MinValue;
            _xpLastWallTicks = 0L;
            _xpNextSampleTick = int.MinValue;
        }

        public void AfterCollect()
        {
            int now = Environment.TickCount;
            SampleXpTracker(now);

            ClaimAutoGemUiOwnership();

            RefreshAutoSnapSkillCache();

            try
            {
                RunAnyAutoSnapHotkeys();
                RunAnyAutoSnap();
            }
            catch { }

            bool startupPluginRefreshDue =
                _startupPluginRefreshUntilTick != int.MinValue &&
                unchecked(now - _startupPluginRefreshUntilTick) < 0 &&
                (_nextStartupPluginRefreshTick == int.MinValue ||
                 unchecked(now - _nextStartupPluginRefreshTick) >= 0);

            if (_pluginCacheRefreshRequested)
            {
                RefreshPluginCache(true);
                _pluginCacheRefreshRequested = false;
                _lastRefreshTick = now;
                _nextVisiblePluginRefreshTick = unchecked(now + VisiblePluginRefreshMs);
                _nextStartupPluginRefreshTick = unchecked(now + StartupPluginRefreshMs);
            }
            else if (startupPluginRefreshDue)
            {
                RefreshPluginCache(true);
                _lastRefreshTick = now;
                _nextStartupPluginRefreshTick = unchecked(now + StartupPluginRefreshMs);
            }
            else if (_visible &&
                     (_nextVisiblePluginRefreshTick == int.MinValue ||
                      unchecked(now - _nextVisiblePluginRefreshTick) >= 0))
            {
                RefreshPluginCache(false);
                _lastRefreshTick = now;
                _nextVisiblePluginRefreshTick = unchecked(now + VisiblePluginRefreshMs);
            }
            else if (_startupPluginRefreshUntilTick != int.MinValue &&
                     unchecked(now - _startupPluginRefreshUntilTick) >= 0)
            {
                _startupPluginRefreshUntilTick = int.MinValue;
                _nextStartupPluginRefreshTick = int.MinValue;
            }

            RunCustomTtsBroadcastHotkeys();
            UpdateMenuMouseWheel();

            bool active = CanBlockMenuClicks();
            if (_waveOfLightAssistCapture && (!active || IsChatEntryOpen()))
                EndWaveOfLightAssistCapture();
            if (_zoomAwareKeyCapture >= 0 && (!active || !_visible || IsChatEntryOpen() || _showUpdateChangelog))
                EndZoomAwareKeyCapture();
            if (!active)
            {
                _menuClickRegions = null;
                _menuConsumedLeftMouseDown = false;
                _hideButtonMouseDown = false;
            }
            // The native blocker can prevent the OS button state from changing.
            // FreeHUD still delivers MouseDown/MouseUp for a captured menu drag.
            bool leftDown = active && _menuConsumedLeftMouseDown;
            if (active && !leftDown)
                try { leftDown = Hud.Input.IsKeyDown(Keys.LButton); } catch { }

            if (!leftDown)
            {
                bool wasPositionDrag = _draggingWindow || _draggingDot;
                bool wasAutoGemSpecificDrag = _draggingAutoGemSpecificScrollThumb;
                bool wasGlobalTtsDrag = _draggingGlobalTtsSlider;
                bool wasMacrosDrag = _draggingMacrosThumb;
                bool wasVisualDrag = _draggingVisualThumb;
                bool wasMainDrag = _draggingMainThumb;
                bool wasTtsDrag = _draggingTtsScrollThumb;
                bool wasAnyDrag = wasPositionDrag || _draggingScrollThumb || wasAutoGemSpecificDrag || wasGlobalTtsDrag || wasMacrosDrag || wasVisualDrag || wasMainDrag || wasTtsDrag;

                if (wasAnyDrag)
                {
                    _draggingWindow = false;
                    _draggingDot = false;
                    _draggingMacrosThumb = false;
                    _draggingVisualThumb = false;
                    _draggingMainThumb = false;
                    _draggingTtsScrollThumb = false;
                    _draggingScrollThumb = false;
                    _draggingAutoGemSpecificScrollThumb = false;
                    _draggingGlobalTtsSlider = false;

                    if (wasPositionDrag)
                    {
                        ClampRectsToScreen();
                        MarkLayoutDirty();
                        SaveSettings();
                    }

                    if (wasAutoGemSpecificDrag || wasGlobalTtsDrag)
                    {
                        if (wasGlobalTtsDrag)
                        {
                            ApplyGlobalTtsSettings();
                            RequestPluginCacheRefresh();
                        }
                        SaveSettings();
                    }
                }

                return;
            }

            if (_editMode && _draggingWindow)
            {
                try
                {
                    _windowRect.X = Hud.Window.CursorX - _dragOffsetX;
                    _windowRect.Y = Hud.Window.CursorY - _dragOffsetY;
                    ClampWindowOnly();
                    MarkLayoutDirty();
                }
                catch { }
            }
            else if (_editMode && _draggingDot)
            {
                try
                {
                    float size = _visible ? ViClampF(_menuButtonOpenSize, 18f, 70f) : ViClampF(_menuButtonClosedSize, 18f, 60f);
                    float newLeft = Hud.Window.CursorX - _dragOffsetX;
                    float newTop = Hud.Window.CursorY - _dragOffsetY;
                    float cx = newLeft + size * 0.5f;
                    float cy = newTop + size * 0.5f;

                    if (_dotAuto)
                    {
                        var current = CurrentMenuButtonRect();
                        if (Math.Abs(cx - (current.Left + current.Width * 0.5f)) < 1f &&
                            Math.Abs(cy - (current.Top + current.Height * 0.5f)) < 1f)
                            return;
                        _dotAuto = false;
                    }

                    _dotRect.X = cx - _dotRect.Width * 0.5f;
                    _dotRect.Y = cy - _dotRect.Height * 0.5f;
                    var clamped = CurrentMenuButtonRect();
                    _dotRect.X = clamped.Left + (clamped.Width - _dotRect.Width) * 0.5f;
                    _dotRect.Y = clamped.Top + (clamped.Height - _dotRect.Height) * 0.5f;
                    MarkLayoutDirty();
                }
                catch { }
            }
            else if (_draggingGlobalTtsSlider)
            {
                try
                {
                    if (SetGlobalTtsVolumeFromCursorX(Hud.Window.CursorX))
                    {
                        ApplyGlobalTtsSettings();
                        RequestPluginCacheRefresh();
                        _status = "GLOBAL TTS VOLUME: " + _globalTtsVolume.ToString(CultureInfo.InvariantCulture);
                        MarkLayoutDirty();
                    }
                }
                catch { }
            }
            else if (_draggingAutoGemSpecificScrollThumb)
            {
                try
                {
                    if (_activePage == MenuPageTab.Main && _autoGemSpecificExpanded)
                    {
                        SetAutoGemSpecificScrollFromCursorY(Hud.Window.CursorY);
                    }
                    else
                    {
                        _draggingAutoGemSpecificScrollThumb = false;
                    }
                }
                catch { }
            }
            else if (_draggingScrollThumb)
            {
                try
                {
                    var layout = GetLayout();
                    DragScrollThumbToCursor(layout, Hud.Window.CursorY);
                }
                catch { }
            }
            else if (_draggingMacrosThumb)
            {
                try
                {
                    if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Macros)
                        DragMacrosScrollThumbToCursor(Hud.Window.CursorY);
                    else
                        _draggingMacrosThumb = false;
                }
                catch { }
            }
            else if (_draggingMainThumb)
            {
                try
                {
                    if (_activePage == MenuPageTab.Main)
                        DragMainScrollThumbToCursor(Hud.Window.CursorY);
                    else
                        _draggingMainThumb = false;
                }
                catch { }
            }
            else if (_draggingVisualThumb)
            {
                try
                {
                    if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Visual)
                        DragVisualScrollThumbToCursor(Hud.Window.CursorY);
                    else
                        _draggingVisualThumb = false;
                }
                catch { }
            }
            else if (_draggingTtsScrollThumb)
            {
                try
                {
                    if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.TtsAlerts)
                        DragTtsAlertsScrollThumbToCursor(Hud.Window.CursorY);
                    else
                        _draggingTtsScrollThumb = false;
                }
                catch { }
            }
        }

        public void OnKeyEvent(IKeyEvent keyEvent)
        {
            if (keyEvent == null || !keyEvent.IsPressed) return;

            if (IsChatEntryOpen())
                return;

            if (_showUpdateChangelog)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _showUpdateChangelog = false;
                    _updateChangelogScrollOffset = 0;
                }
                return;
            }

            if (_zoomAwareKeyCapture >= 0)
            {
                CaptureZoomAwareKey(keyEvent);
                return;
            }

            if (_waveOfLightAssistCapture)
            {
                CaptureWaveOfLightAssistKey(keyEvent);
                return;
            }

            if (_minimapHotkeyCapture)
            {
                _minimapHotkeyCapture = false;
                if (IsCaptureCancelKey(keyEvent.Key))
                    _status = T("minimap.key_cancelled", "Minimap hotkey assignment cancelled.");
                else if (keyEvent.Key != Key.Unknown && RefreshMinimapControls())
                {
                    _minimapHotkey = keyEvent.Key;
                    ApplyMinimapMenuSettings();
                    _status = TF("minimap.key_set", "Minimap hotkey set to {0}.", MinimapHotkeyLabel());
                }
                return;
            }

            if (_ttsCustomMessageHotkeyCaptureIndex >= 0)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _ttsCustomMessageHotkeyCaptureIndex = -1;
                    _status = "TTS HOTKEY CAPTURE CANCELLED";
                    return;
                }

                int idx = _ttsCustomMessageHotkeyCaptureIndex;
                _ttsCustomMessageHotkeyCaptureIndex = -1;

                if (idx >= 0 && idx < _ttsCustomMessages.Count)
                {
                    _ttsCustomMessages[idx].Hotkey = keyEvent.Key;
                    _status = "TTS HOTKEY SET TO " + CaptureKeyLabel(keyEvent.Key);
                    SaveSettings();
                }

                return;
            }

            if (_zbarbAutoSnapHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _zbarbAutoSnapHotkeyCapture = false;
                    _status = "Z-BARB AUTOSNAP HOTKEY CAPTURE CANCELLED";
                    return;
                }

                _zbarbAutoSnapHotkey = keyEvent.Key;
                _zbarbAutoSnapHotkeyCapture = false;

                ApplyZBarbAutoSnapSettingsToPlugin();
                RequestPluginCacheRefresh();

                _status = "Z-BARB AUTOSNAP HOTKEY SET TO " + CaptureKeyLabel(_zbarbAutoSnapHotkey);
                SaveSettings();
                return;
            }

            if (_autoLootPauseHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _autoLootPauseHotkeyCapture = false;
                    _status = "AUTO LOOT PAUSE HOTKEY CAPTURE CANCELLED";
                    return;
                }

                _autoLootPauseHotkey = keyEvent.Key;
                _autoLootPauseHotkeyCapture = false;
                _status = "AUTO LOOT PAUSE HOTKEY SET TO " + CaptureKeyLabel(_autoLootPauseHotkey);
                SaveSettings();
                return;
            }

            if (_tipsPlayerMarkerHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _tipsPlayerMarkerHotkeyCapture = false;
                    _status = "PLAYER MARKER HOTKEY CAPTURE CANCELLED";
                    return;
                }

                _tipsPlayerMarkerHotkey = keyEvent.Key;
                _tipsPlayerMarkerHotkeyCapture = false;
                ApplyTipsHelperSettingsToPlugin();
                _status = "PLAYER MARKER HOTKEY SET TO " + CaptureKeyLabel(_tipsPlayerMarkerHotkey);
                SaveSettings();
                return;
            }

            if (_playerBuffsHotkeyCapture)
            {
                _playerBuffsHotkeyCapture=false;
                if(IsCaptureCancelKey(keyEvent.Key))return;
                var buffs=GetPlayerBuffsPlugin();
                if(buffs!=null){buffs.MoveHotkey=keyEvent.Key;buffs.SaveSettings();}
                return;
            }

            if (_playerCoeHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _playerCoeHotkeyCapture = false; _playerBuffsHotkeyCapture = false;
                    _status = "PLAYER COE PLACEMENT HOTKEY CAPTURE CANCELLED";
                    return;
                }

                _playerCoeHotkey = keyEvent.Key;
                _playerCoeHotkeyCapture = false; _playerBuffsHotkeyCapture = false;
                ApplyPlayerCoeSettingsToPlugin();
                _status = "PLAYER COE PLACE / MOVE HOTKEY SET TO " + CaptureKeyLabel(_playerCoeHotkey);
                SaveSettings();
                return;
            }

            if (_playerCoeElementHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _playerCoeElementHotkeyCapture = false;
                    _status = "PLAYER COE ELEMENT HOTKEY CAPTURE CANCELLED";
                    return;
                }

                _playerCoeElementHotkey = keyEvent.Key;
                _playerCoeElementHotkeyCapture = false;
                ApplyPlayerCoeSettingsToPlugin();
                _status = "PLAYER COE ELEMENT HOTKEY SET TO " + CaptureKeyLabel(_playerCoeElementHotkey);
                SaveSettings();
                return;
            }

            if (_partyInspectorHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _partyInspectorHotkeyCapture = false;
            _minimapHotkeyCapture = false;
                    _status = "PARTY INSPECTOR HOTKEY CAPTURE CANCELLED";
                    return;
                }

                _partyInspectorHotkey = keyEvent.Key;
                _partyInspectorHotkeyCapture = false;
            _minimapHotkeyCapture = false;
                ApplyPartyInspectorHotkeyToPlugin();
                RequestPluginCacheRefresh();
                _status = "PARTY INSPECTOR HOTKEY SET TO " + CaptureKeyLabel(_partyInspectorHotkey);
                SaveSettings();
                return;
            }

            if (_autoSkillKeybindCaptureSlot >= 0)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _autoSkillKeybindCaptureSlot = -1;
                    _status = "AUTOSKILL KEYBIND CAPTURE CANCELLED";
                    return;
                }

                int slot = _autoSkillKeybindCaptureSlot;
                _autoSkillKeybindCaptureSlot = -1;
                if (keyEvent.ControlPressed && !keyEvent.AltPressed && !keyEvent.ShiftPressed && keyEvent.Key == Key.Back)
                {
                    var autoSkill = GetAutoSkillPlugin();
                    if (autoSkill != null && autoSkill.UseNativeCastVirtualKey(_autoSkillBindActions[slot]))
                        _status = "AUTOSKILL " + AutoSkillBindSlotName(slot) + " SET TO AUTO";
                    return;
                }
                ApplyAutoSkillKeybindFromCapturedKey(slot, keyEvent.Key);
                return;
            }


            if (_genMonkMeleeHotkeyCapture || _genMonkTargetControlCapture)
            {
                bool targetControl=_genMonkTargetControlCapture;
                bool cancelled=IsCaptureCancelKey(keyEvent.Key);
                ushort vk=0;
                bool valid=!cancelled && TryGetVirtualKeyFromDirectInputKey(keyEvent.Key,out vk);
                try
                {
                    var monk=FindPluginByTypeName("s7o_GenMonk");
                    if (valid && monk!=null)
                    {
                        if (targetControl)
                            valid=monk.GetType().GetMethod("TrySetTargetControlVirtualKey")?.Invoke(monk,new object[]{vk}) is bool accepted
                                && accepted;
                        else
                        {
                            monk.GetType().GetMethod("SetMeleeAssistVirtualKey")?.Invoke(monk,new object[]{vk});
                            valid=GenMonkOptionNumber(monk,"MeleeAssistVirtualKey",0)==vk;
                        }
                    }
                    else valid=false;
                }
                catch { valid=false; }
                finally { EndGenMonkHotkeyCapture(); }
                _status=cancelled ? T("hud.text.hotkey_capture_cancelled","Hotkey capture cancelled.")
                    : valid ? string.Format(CultureInfo.CurrentCulture,T("status.hotkey_set_to","Hotkey set to {0}."),AutoSkillVirtualKeyLabel(vk))
                    : T("sanctified.monk.target_control_key.invalid","Choose a supported key different from the other GenMonk hotkey.");
                return;
            }

            if (_pestilenceRgkJuggerHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _pestilenceRgkJuggerHotkeyCapture = false;
                    _status = "PESTILENCE JUGGER HOTKEY CAPTURE CANCELLED";
                    return;
                }

                ushort vk;
                if (!TryGetVirtualKeyFromDirectInputKey(keyEvent.Key, out vk))
                {
                    _pestilenceRgkJuggerHotkeyCapture = false;
                    _status = "UNSUPPORTED PESTILENCE JUGGER HOTKEY";
                    return;
                }

                ushort oldVk = _pestilenceRgkJuggerHotkeyVk;
                bool swapped = vk == _pestilenceRgkOculusHotkeyVk;
                _pestilenceRgkJuggerHotkeyVk = vk;
                if (swapped)
                    _pestilenceRgkOculusHotkeyVk = oldVk;
                _pestilenceRgkJuggerHotkeyCapture = false;
                ApplyPestilenceRgkSettingsToPlugin();
                _status = swapped
                    ? T("hud.pattern.pestilence_hotkeys_swapped_elite_arg0_oculus_arg1", "Elite {0} / Auto Assist hotkey {1}").Replace("{0}", AutoSkillVirtualKeyLabel(_pestilenceRgkJuggerHotkeyVk)).Replace("{1}", AutoSkillVirtualKeyLabel(_pestilenceRgkOculusHotkeyVk))
                    : "PESTILENCE JUGGER HOTKEY SET TO " + AutoSkillVirtualKeyLabel(vk);
                SaveSettings();
                return;
            }

            if (_pestilenceRgkOculusHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _pestilenceRgkOculusHotkeyCapture = false;
                    _status = T("hud.text.pestilence_oculus_hotkey_capture_cancelled", "Auto Assist hotkey — Cancelled");
                    return;
                }

                ushort vk;
                if (!TryGetVirtualKeyFromDirectInputKey(keyEvent.Key, out vk))
                {
                    _pestilenceRgkOculusHotkeyCapture = false;
                    _status = T("hud.text.unsupported_pestilence_oculus_hotkey", "Auto Assist hotkey — Unsupported key");
                    return;
                }

                ushort oldVk = _pestilenceRgkOculusHotkeyVk;
                bool swapped = vk == _pestilenceRgkJuggerHotkeyVk;
                _pestilenceRgkOculusHotkeyVk = vk;
                if (swapped)
                    _pestilenceRgkJuggerHotkeyVk = oldVk;
                _pestilenceRgkOculusHotkeyCapture = false;
                ApplyPestilenceRgkSettingsToPlugin();
                _status = swapped
                    ? T("hud.pattern.pestilence_hotkeys_swapped_elite_arg0_oculus_arg1", "Elite {0} / Auto Assist hotkey {1}").Replace("{0}", AutoSkillVirtualKeyLabel(_pestilenceRgkJuggerHotkeyVk)).Replace("{1}", AutoSkillVirtualKeyLabel(_pestilenceRgkOculusHotkeyVk))
                    : T("hud.pattern.pestilence_oculus_hotkey_set_to_arg0", "Auto Assist hotkey — {0}").Replace("{0}", AutoSkillVirtualKeyLabel(vk));
                SaveSettings();
                return;
            }

            if (_inariusRgkJuggerHotkeyCapture)
            {
                if (IsCaptureCancelKey(keyEvent.Key))
                {
                    _inariusRgkJuggerHotkeyCapture = false;
                    _status = "INARIUS ELITE HOTKEY CAPTURE CANCELLED";
                    return;
                }

                ushort vk;
                if (!TryGetVirtualKeyFromDirectInputKey(keyEvent.Key, out vk))
                {
                    _inariusRgkJuggerHotkeyCapture = false;
                    _status = "UNSUPPORTED INARIUS ELITE HOTKEY";
                    return;
                }

                _inariusRgkJuggerHotkeyVk = vk;
                _inariusRgkJuggerHotkeyCapture = false;
                ApplyInariusRgkSettingsToPlugin();
                _status = "INARIUS ELITE HOTKEY SET TO " + AutoSkillVirtualKeyLabel(vk);
                SaveSettings();
                return;
            }
            for (int i = 0; i < _asHotkeyCaptureActive.Length; i++)
            {
                if (_asHotkeyCaptureActive[i])
                {
                    if (IsCaptureCancelKey(keyEvent.Key))
                    {
                        ClearAnySnapHotkeyCapture();
                        _status = "AUTOSNAP HOTKEY CAPTURE CANCELLED";
                        return;
                    }

                    SetAnySnapHotkey(i, keyEvent.Key);
                    ClearAnySnapHotkeyCapture();
                    SaveSettings();
                    return;
                }
            }

            // Per-hotkey capture mode (HUD Hotkeys panel)
            if (_capturingHudHotkeyIdx >= 0)
            {
                if (keyEvent.Key == Key.Escape)
                {
                    _capturingHudHotkeyIdx = -1;
                    _status = "HOTKEY CAPTURE CANCELLED";
                    return;
                }

                string keyStr = KeyToHotkeyString(keyEvent.Key);
                if (keyStr == null) return; // modifier key alone — ignore

                // Detect held modifiers via input state
                string modStr = string.Empty;
                try
                {
                    bool ctrl  = Hud.Input.IsKeyDown(Keys.ControlKey) || Hud.Input.IsKeyDown(Keys.LControlKey) || Hud.Input.IsKeyDown(Keys.RControlKey);
                    bool alt   = Hud.Input.IsKeyDown(Keys.Menu)       || Hud.Input.IsKeyDown(Keys.Alt);
                    bool shift = Hud.Input.IsKeyDown(Keys.ShiftKey)   || Hud.Input.IsKeyDown(Keys.LShiftKey)   || Hud.Input.IsKeyDown(Keys.RShiftKey);

                    if (ctrl && alt) modStr = "ctrl+alt";
                    else if (ctrl)   modStr = "ctrl";
                    else if (alt)    modStr = "alt";
                    else if (shift)  modStr = "shift";
                }
                catch { }

                int idx = _capturingHudHotkeyIdx;
                _capturingHudHotkeyIdx = -1;

                _hudHotkeyMod[idx] = modStr;
                _hudHotkeyKey[idx] = keyStr;

                SaveHotkeyToXml(idx);
                _status = "HOTKEY SET: " + (string.IsNullOrEmpty(modStr) ? keyStr : modStr.ToUpperInvariant() + "+" + keyStr.ToUpperInvariant());
                return;
            }

            if (_capturingHotkey)
            {
                if (keyEvent.Key == Key.Escape)
                {
                    _capturingHotkey = false;
                    _status = "HOTKEY CAPTURE CANCELLED";
                    LogDebug("Hotkey capture cancelled.");
                    SaveSettings();
                    return;
                }

                MenuHotkey = keyEvent.Key;
                _menuKeyEvent = Hud.Input.CreateKeyEvent(true, MenuHotkey, false, false, false);
                _capturingHotkey = false;
                _status = "HOTKEY SET TO " + MenuHotkey;
                SaveSettings();
                LogDebug("Menu hotkey changed to " + MenuHotkey + ".");
                return;
            }

            if (_autoLootEnabled && _autoLootPauseHotkey != Key.Unknown && keyEvent.Key == _autoLootPauseHotkey)
            {
                ToggleAutoLootPausedFromHotkey();
                return;
            }

            int anySnapHotkeySlot;
            if (AnySnapHotkeysCanHandle() && AnySnapTryGetHotkeySlotByPressedKey(keyEvent.Key, out anySnapHotkeySlot))
            {
                int tick = Hud.Game != null ? Hud.Game.CurrentGameTick : Environment.TickCount;
                AnySnapHotkeyOnPress(anySnapHotkeySlot, tick);
                return;
            }

            if (_menuKeyEvent == null)
                _menuKeyEvent = Hud.Input.CreateKeyEvent(true, MenuHotkey, false, false, false);

            if (_menuKeyEvent.Matches(keyEvent))
            {
                int now = Environment.TickCount;
                if (_lastHotkeyTick == int.MinValue || unchecked(now - _lastHotkeyTick) >= HotkeyDebounceMs)
                {
                    _lastHotkeyTick = now;
                    if (_visible) CloseMenu();
                    else OpenMenu();

                    SaveSettings();
                    LogDebug("Menu toggled by hotkey. Visible=" + _visible + ".");
                }
                return;
            }

            if (!_visible) return;

            if (keyEvent.Key == Key.Escape || keyEvent.Key == Key.Space)
            {
                CloseMenu();
                SaveSettings();
                return;
            }

            if (keyEvent.Key == Key.Tab)
            {
                StepPage(+1);
                return;
            }

            if (keyEvent.Key == Key.Up)
            {
                if (_activePage == MenuPageTab.Main)
                {
                    ScrollMainBy(-1);
                    return;
                }

                if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Macros)
                {
                    ScrollMacrosBy(-1);
                    return;
                }

                ScrollBy(-1, GetLayout());
                return;
            }

            if (keyEvent.Key == Key.Down)
            {
                if (_activePage == MenuPageTab.Main)
                {
                    ScrollMainBy(+1);
                    return;
                }

                if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Macros)
                {
                    ScrollMacrosBy(+1);
                    return;
                }

                ScrollBy(+1, GetLayout());
                return;
            }

            if (keyEvent.Key == Key.PageUp)
            {
                if (_activePage == MenuPageTab.Main)
                {
                    ScrollMainBy(-Math.Max(1, _mainVisibleItems - 1));
                    return;
                }

                if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Macros)
                {
                    ScrollMacrosBy(-Math.Max(1, _macrosVisibleItems - 1));
                    return;
                }

                var layout = GetLayout();
                ScrollBy(-Math.Max(1, VisibleRowCount(layout) - 1), layout);
                return;
            }

            if (keyEvent.Key == Key.PageDown)
            {
                if (_activePage == MenuPageTab.Main)
                {
                    ScrollMainBy(+Math.Max(1, _mainVisibleItems - 1));
                    return;
                }

                if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Macros)
                {
                    ScrollMacrosBy(+Math.Max(1, _macrosVisibleItems - 1));
                    return;
                }

                var layout = GetLayout();
                ScrollBy(+Math.Max(1, VisibleRowCount(layout) - 1), layout);
                return;
            }
        }

        private bool ConsumeLeftMouseDown()
        {
            _menuConsumedLeftMouseDown = true;
            return true;
        }

        private void ReleaseLeftMouseForMenuBoundary()
        {
            try
            {
                int now = Environment.TickCount;

                if (_lastMenuBoundaryLeftUpTick != int.MinValue &&
                    unchecked(now - _lastMenuBoundaryLeftUpTick) >= 0 &&
                    unchecked(now - _lastMenuBoundaryLeftUpTick) < 40)
                {
                    return;
                }

                _lastMenuBoundaryLeftUpTick = now;
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            }
            catch { }

            _menuConsumedLeftMouseDown = false;
        }

        // Generic overlay hit-test for synthetic LMB producers. No optional-module dependency.
        public bool IsAutomationLeftClickBlocked(float x, float y)
        {
            if (!Enabled) return false;
            try
            {
                if (_visible) return true; // Give the open manager exclusive left-click interaction.
                var layout = GetLayout();
                RectangleF button = layout.Dot;
                button.Inflate(2f, 2f);
                if (_showDot && Contains(button, x, y)) return true;
                if (_autoLootEnabled && GetAutoLootPlugin() != null)
                {
                    RectangleF indicator = GetAutoLootIndicatorRect();
                    indicator.Inflate(5f, 5f); // Matches its real MouseDown hit rectangle.
                    if (Contains(indicator, x, y)) return true;
                }
                return ShowXpTracker() && Contains(GetXpTrackerRect(), x, y);
            }
            catch { return true; }
        }

        private bool CanBlockMenuClicks()
        {
            return Enabled && Hud != null && Hud.Game != null && Hud.Game.IsInGame && !Hud.Game.IsLoading
                && Hud.Window != null && Hud.Window.IsForeground && Hud.Render != null && !Hud.Render.UiHidden;
        }

        private void PublishMenuClickRegions(MenuLayout layout)
        {
            if (!CanBlockMenuClicks())
            {
                _menuClickRegions = null;
                return;
            }

            var window = _visible ? layout.Window : RectangleF.Empty;
            var dot = _showDot ? layout.Dot : RectangleF.Empty;
            var previous = _menuClickRegions;
            if (previous == null || !previous.Window.Equals(window) || !previous.Dot.Equals(dot)
                || previous.ModalOpen != _showUpdateChangelog)
                _menuClickRegions = new MenuClickRegions(window,dot,_showUpdateChangelog);
        }

        public bool MouseClickShouldBeBlocked(MouseButtons button, int x, int y)
        {
            var regions = _menuClickRegions;
            if (!Enabled || regions == null || button == MouseButtons.None) return false;
            if (regions.ModalOpen) return true;
            return regions.Window.Contains(x,y)
                || (button == MouseButtons.Left && regions.Dot.Contains(x,y));
        }

        public bool MouseDown(MouseButtons button)
        {
            if (button != MouseButtons.Left) return false;

            _menuConsumedLeftMouseDown = false;

            float x, y;
            try { x = Hud.Window.CursorX; y = Hud.Window.CursorY; }
            catch { return false; }

            if (_showUpdateChangelog)
            {
                HandleUpdateChangelogClick(x, y);
                return ConsumeLeftMouseDown();
            }

            var layout = GetLayout();
            if (_visible && Contains(layout.Window, x, y))
                TryStartVisualClickAnimation(x, y);

            if (_showDot && Contains(layout.Dot, x, y))
            {
                if (_editMode)
                {
                    _draggingDot = true;
                    _dragOffsetX = x - layout.Dot.X;
                    _dragOffsetY = y - layout.Dot.Y;
                }
                else
                {
                    if (_visible) CloseMenu();
                    else OpenMenu();

                    SaveSettings();
                }
                return ConsumeLeftMouseDown();
            }

            if (TryHandleXpTrackerClick(x, y))
                return ConsumeLeftMouseDown();

            if (TryHandleAutoLootRuntimeIndicatorClick(x, y))
                return ConsumeLeftMouseDown();

            if (!_visible) return false;
            if (!Contains(layout.Window, x, y)) return false;

            if (_visible && Contains(layout.HideButton, x, y))
            {
                _hideButtonMouseDown = true;
                return ConsumeLeftMouseDown();
            }

            if (_editMode && Contains(layout.Title, x, y)
                && !Contains(layout.DotButton, x, y)
                && !Contains(layout.HotkeyLabel, x, y)
                && !Contains(layout.HotkeyButton, x, y)
                && !Contains(layout.MoveButton, x, y)
                && !Contains(layout.HideButton, x, y)
                && !Contains(layout.CloseHudButton, x, y))
            {
                _draggingWindow = true;
                _dragOffsetX = x - _windowRect.X;
                _dragOffsetY = y - _windowRect.Y;
                return ConsumeLeftMouseDown();
            }

            if (TryBeginScrollInteraction(layout, x, y))
                return ConsumeLeftMouseDown();

            HandleMenuClick(layout, x, y);
            return ConsumeLeftMouseDown();
        }

        public bool MouseUp(MouseButtons button)
        {
            if (button != MouseButtons.Left) return false;

            if (_hideButtonMouseDown)
            {
                bool releaseOnHide = false;

                try
                {
                    float x = Hud.Window.CursorX;
                    float y = Hud.Window.CursorY;
                    var layout = GetLayout();
                    releaseOnHide = _visible && Contains(layout.HideButton, x, y);
                }
                catch
                {
                    releaseOnHide = false;
                }

                _hideButtonMouseDown = false;
                _menuConsumedLeftMouseDown = false;

                if (releaseOnHide)
                {
                    ReleaseLeftMouseForMenuBoundary();
                    CloseMenu();
                    SaveSettings();
                }

                return true;
            }

            bool wasPositionDrag = _draggingWindow || _draggingDot;
            bool wasScrollDrag = _draggingScrollThumb;
            bool wasAutoGemSpecificDrag = _draggingAutoGemSpecificScrollThumb;
            bool wasGlobalTtsDrag = _draggingGlobalTtsSlider;
            bool wasMacrosDrag = _draggingMacrosThumb;
            bool wasVisualDrag = _draggingVisualThumb;
            bool wasMainDrag = _draggingMainThumb;
            bool wasTtsDrag = _draggingTtsScrollThumb;

            if (wasPositionDrag || wasScrollDrag || wasAutoGemSpecificDrag || wasGlobalTtsDrag || wasMacrosDrag || wasVisualDrag || wasMainDrag || wasTtsDrag)
            {
                _draggingWindow = false;
                _draggingDot = false;
                _draggingScrollThumb = false;
                _draggingAutoGemSpecificScrollThumb = false;
                _draggingGlobalTtsSlider = false;
                _draggingMacrosThumb = false;
                _draggingVisualThumb = false;
                _draggingMainThumb = false;
                _draggingTtsScrollThumb = false;
                _menuConsumedLeftMouseDown = false;

                if (wasPositionDrag)
                {
                    ClampRectsToScreen();
                    MarkLayoutDirty();
                    SaveSettings();
                }

                if (wasAutoGemSpecificDrag || wasGlobalTtsDrag || wasMainDrag)
                {
                    if (wasGlobalTtsDrag)
                    {
                        ApplyGlobalTtsSettings();
                        RequestPluginCacheRefresh();
                    }
                    SaveSettings();
                }

                return true;
            }

            bool consumeMouseUp = _menuConsumedLeftMouseDown;
            _menuConsumedLeftMouseDown = false;
            return consumeMouseUp;
        }

        public void PaintWorld(WorldLayer layer)
        {
            if (layer != WorldLayer.Ground) return;
            if (Hud == null || Hud.Game == null || !Hud.Game.IsInGame || Hud.Game.Me == null) return;
            try { DrawVisualWorldOverlays(); } catch { }
        }

        public void PaintTopInGame(ClipState clipState)
        {
            if (clipState == ClipState.BeforeClip)
            {
                EnsureResources();
                try { DrawNativeSkillCooldowns(); } catch { }
                try { DrawVisualSiphonDebuffRing(); } catch { }
                try { DrawVisualRemoteSiphonPrimaryTargetRings(); } catch { }
                return;
            }

            if (clipState != ClipState.AfterClip)
                return;

            EnsureResources();

            try
            {
                DrawVisualTopOverlays();
            }
            catch { }

            try { DrawAutoLootRuntimeIndicator(); } catch { }
            try { DrawXpTracker(); } catch { }

            var layout = GetLayout();
            PublishMenuClickRegions(layout);

            if (_showUpdateChangelog)
            {
                DrawUpdateChangelogPopup();
                return;
            }

            if (_showDot)
                DrawDot(layout.Dot);

            if (!_visible) return;

            DrawWindow(layout);
            PaintHoverHelp();

            // Menu-only click animation. Draw last so it appears above the HUD Manager overlay.
            try
            {
                DrawVisualClickAnimation();
            }
            catch { }

            DrawMenuPrecisionPointer(layout);
        }

        private void DrawMenuPrecisionPointer(MenuLayout layout)
        {
            if (!_menuCursorEnabled || _menuClickRegions == null || !Hud.Window.IsForeground) return;

            float x = Hud.Window.CursorX, y = Hud.Window.CursorY;
            if (!layout.Window.Contains(x,y)) return;

            float scale = ViClampF(Hud.Window.Size.Height / 1080f,.85f,1.5f);
            float radius = 31f * scale;
            _bMenuPointerRing.DrawEllipse(x,y,radius,radius);
            _bMenuPointerCenter.DrawEllipse(x,y,2.8f * scale,2.8f * scale);
        }

        private void HandleMenuClick(MenuLayout layout, float x, float y)
        {
            if (_zoomAwareKeyCapture >= 0) EndZoomAwareKeyCapture();
            if (_waveOfLightAssistCapture && !string.Equals(FindToggleHit(x, y), WaveOfLightAssistHotkey, StringComparison.Ordinal))
                EndWaveOfLightAssistCapture();

            if (HandleHeaderClick(layout, x, y))
                return;

            if (HandleHoverTipsClick(layout, x, y))
                return;

            if (Contains(layout.MenuCursorCheck, x, y) || Contains(layout.MenuCursorIcon, x, y))
            {
                _menuCursorEnabled = !_menuCursorEnabled;
                SaveSettings();
                return;
            }

            if (HandlePageTabClick(layout, x, y))
                return;

            if (HandleGlobalTopControlClick(layout, x, y))
                return;

            switch (_activePage)
            {
                case MenuPageTab.Main:
                    HandleMainClick(layout, x, y);
                    break;

                case MenuPageTab.Toggles:
                    HandleTogglesClick(layout, x, y);
                    break;

                case MenuPageTab.Plugins:
                    HandlePluginsClick(layout, x, y);
                    break;

                default:
                    _activePage = MenuPageTab.Main;
                    MarkRowsDirty();
                    SaveSettings();
                    break;
            }
        }

        private bool HandleHeaderClick(MenuLayout layout, float x, float y)
        {
            if (Contains(layout.HotkeyButton, x, y))
            {
                _capturingHotkey = true;
                _status = "PRESS NEW MENU HOTKEY OR ESC";
                SaveSettings();
                LogDebug("Hotkey capture started.");
                return true;
            }

            if (Contains(layout.MoveButton, x, y))
            {
                _editMode = !_editMode;
                _status = _editMode ? "MOVE MODE ON" : "MOVE MODE OFF";
                SaveSettings();
                LogDebug("Move mode changed. EditMode=" + _editMode + ".");
                return true;
            }

            if (Contains(layout.HideButton, x, y))
            {
                // HIDE is committed on MouseUp so it behaves like a real button.
                return true;
            }

            if (Contains(layout.CloseHudButton, x, y))
            {
                _status = "CLOSING TURBOHUD";
                SaveSettings();
                LogDebug("Close HUD requested.");
                TryCloseTurboHud();
                return true;
            }

            return false;
        }

        private bool HandleHoverTipsClick(MenuLayout layout, float x, float y)
        {
            if (Contains(layout.HoverTipsCheck,x,y) || Contains(layout.HoverTipsLabel,x,y))
            {
                HoverTipsEnabled=!HoverTipsEnabled;
                try {if(HoverTipsPainter!=null)HoverTipsPainter(null,null,null,RectangleF.Empty);}catch { }
                SaveSettings();return true;
            }
            return false;
        }

        private bool HandlePageTabClick(MenuLayout layout, float x, float y)
        {
            foreach (MenuPageTab page in MenuPageOrder)
            {
                RectangleF r;
                if (!layout.PageTabRects.TryGetValue(page, out r))
                    continue;

                if (!Contains(r, x, y))
                    continue;

                EndGenMonkHotkeyCapture();
                _minimapHotkeyCapture = false;
                _activePage = page;
                if (_activePage == MenuPageTab.Plugins)
                    _activeTab = DefaultPluginsTabForPageEntry();
                _scroll = 0;
                MarkRowsDirty();
                RequestPluginCacheRefresh();
                _status = "PAGE: " + PageLabel(_activePage);
                SaveSettings();
                return true;
            }

            return false;
        }

        private bool HandleGlobalTopControlClick(MenuLayout layout, float x, float y)
        {
            string action = FindGlobalHit(x, y);
            if (string.IsNullOrWhiteSpace(action))
                return false;

            if (action == "global:tts-toggle")
            {
                _globalTtsEnabled = !_globalTtsEnabled;
                ApplyGlobalTtsSettings();
                RequestPluginCacheRefresh();
                _status = _globalTtsEnabled ? "GLOBAL TTS ENABLED" : "GLOBAL TTS DISABLED";
                SaveSettings();
                return true;
            }

            if (action == "global:tts-vol-")
            {
                _globalTtsVolume = ClampGlobalTtsVolume(_globalTtsVolume - GlobalTtsVolumeStep);
                _lastTtsVolMinusTick = Environment.TickCount;
                ApplyGlobalTtsSettings();
                RequestPluginCacheRefresh();
                _status = "GLOBAL TTS VOLUME: " + _globalTtsVolume.ToString(CultureInfo.InvariantCulture);
                SaveSettings();
                return true;
            }

            if (action == "global:tts-vol+")
            {
                _globalTtsVolume = ClampGlobalTtsVolume(_globalTtsVolume + GlobalTtsVolumeStep);
                _lastTtsVolPlusTick = Environment.TickCount;
                ApplyGlobalTtsSettings();
                RequestPluginCacheRefresh();
                _status = "GLOBAL TTS VOLUME: " + _globalTtsVolume.ToString(CultureInfo.InvariantCulture);
                SaveSettings();
                return true;
            }

            if (action == "global:tts-slider" || action == "global:tts-slider-thumb")
            {
                bool changed = SetGlobalTtsVolumeFromCursorX(x);

                // Allow click-and-drag from either the thumb or the track.
                _draggingGlobalTtsSlider = true;

                if (changed)
                {
                    ApplyGlobalTtsSettings();
                    RequestPluginCacheRefresh();
                }

                _status = "GLOBAL TTS VOLUME: " + _globalTtsVolume.ToString(CultureInfo.InvariantCulture);

                if (changed)
                    SaveSettings();

                return true;
            }

            return false;
        }

        private int ClampGlobalTtsVolume(int value)
        {
            if (value < GlobalTtsVolumeMin) return GlobalTtsVolumeMin;
            if (value > GlobalTtsVolumeMax) return GlobalTtsVolumeMax;
            return value;
        }

        private bool SetGlobalTtsVolumeFromCursorX(float cursorX)
        {
            if (_globalTtsSliderTrack.Width <= 0f)
                return false;

            int oldVolume = _globalTtsVolume;

            float t = (cursorX - _globalTtsSliderTrack.Left) / _globalTtsSliderTrack.Width;
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;

            _globalTtsVolume = ClampGlobalTtsVolume((int)Math.Round(t * 100f));

            return _globalTtsVolume != oldVolume;
        }


        private void ApplyGlobalTtsSettings()
        {
            try
            {
                _globalTtsVolume = ClampGlobalTtsVolume(_globalTtsVolume);

                if (Hud != null && Hud.Sound != null)
                {
                    Hud.Sound.IsSpeakEnabled = _globalTtsEnabled;
                    Hud.Sound.VolumeMode = global::Turbo.Plugins.VolumeMode.Constant;
                    Hud.Sound.ConstantVolume = _globalTtsVolume;
                }

                ApplyGlobalTtsSettingsToPlugins();
            }
            catch
            {
                _status = "GLOBAL TTS APPLY FAILED";
            }
        }

        private void ApplyGlobalTtsSettingsToPlugins()
        {
            try
            {
                if (Hud == null || Hud.AllPlugins == null)
                    return;

                foreach (var plugin in Hud.AllPlugins)
                {
                    if (plugin == null || object.ReferenceEquals(plugin, this))
                        continue;

                    try
                    {
                        var method = plugin.GetType().GetMethod(
                            "SetGlobalTtsSettings",
                            BindingFlags.Public | BindingFlags.Instance,
                            null,
                            new Type[] { typeof(bool), typeof(int) },
                            null);

                        if (method != null)
                            method.Invoke(plugin, new object[] { _globalTtsEnabled, _globalTtsVolume });
                    }
                    catch { }
                }
            }
            catch { }
        }

        private IPlugin GetZBarbAutoSnapPlugin()
        {
            return FindPluginByTypeName(ZBarbAutoSnapPluginTypeNames);
        }

        private void ApplyZBarbAutoSnapHotkeyToPlugin()
        {
            try
            {
                IPlugin plugin = GetZBarbAutoSnapPlugin();
                if (plugin == null)
                    return;

                var type = plugin.GetType();

                var method = type.GetMethod(
                    "SetHotkey",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(Key) },
                    null);

                if (method != null)
                {
                    method.Invoke(plugin, new object[] { _zbarbAutoSnapHotkey });
                    return;
                }

                var prop = type.GetProperty(
                    "Hotkey",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (prop != null && prop.CanWrite && prop.PropertyType == typeof(Key))
                    prop.SetValue(plugin, _zbarbAutoSnapHotkey, null);
            }
            catch
            {
            }
        }

        private void ApplyZBarbAutoSnapSettingsToPlugin()
        {
            ApplyZBarbAutoSnapHotkeyToPlugin();
            ApplyZBarbAutoSnapConeToPlugin();
        }

        private void ApplyZBarbAutoSnapConeToPlugin()
        {
            try
            {
                IPlugin plugin = GetZBarbAutoSnapPlugin();
                if (plugin == null)
                    return;

                _zbarbAutoSnapConeDegrees = ClampZBarbAutoSnapCone(_zbarbAutoSnapConeDegrees);

                var type = plugin.GetType();
                var method = type.GetMethod(
                    "ConfigureAimCone",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(float) },
                    null);

                if (method != null)
                {
                    method.Invoke(plugin, new object[] { (float)_zbarbAutoSnapConeDegrees });
                    return;
                }

                SetFloatPluginProperty(type, plugin, "MaxSnapAngleDegrees", _zbarbAutoSnapConeDegrees);
                SetFloatPluginProperty(type, plugin, "LinearTrashMaxAngleDegrees", Math.Max(ZBarbAutoSnapConeMin, _zbarbAutoSnapConeDegrees - 2));
            }
            catch { }
        }

        private void SetFloatPluginProperty(Type type, object plugin, string propertyName, float value)
        {
            try
            {
                if (type == null || plugin == null || string.IsNullOrWhiteSpace(propertyName))
                    return;

                var prop = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null && prop.CanWrite && prop.PropertyType == typeof(float))
                    prop.SetValue(plugin, value, null);
            }
            catch { }
        }

        private int ClampZBarbAutoSnapCone(int value)
        {
            if (value < ZBarbAutoSnapConeMin) return ZBarbAutoSnapConeMin;
            if (value > ZBarbAutoSnapConeMax) return ZBarbAutoSnapConeMax;
            return value;
        }

        private string GetZBarbAutoSnapHotkeyLabel()
        {
            return CaptureKeyLabel(_zbarbAutoSnapHotkey);
        }

        private void InitHudHotkeyState()
        {
            _hudHotkeyMod = (string[])HotkeyDefMod.Clone();
            _hudHotkeyKey = (string[])HotkeyDefKey.Clone();

            // Try to load current values from hotkeys.xml
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config", "hotkeys.xml");
                if (!File.Exists(path)) return;

                string content = File.ReadAllText(path);
                for (int i = 0; i < HotkeyIds.Length; i++)
                {
                    // Find <action_name modifier="..." key="..." />
                    string tag = "<" + HotkeyIds[i] + " ";
                    int tagIdx = content.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
                    if (tagIdx < 0) continue;

                    int end = content.IndexOf("/>", tagIdx);
                    if (end < 0) continue;

                    string elem = content.Substring(tagIdx, end - tagIdx + 2);

                    string mod = ExtractXmlAttr(elem, "modifier");
                    string key = ExtractXmlAttr(elem, "key");

                    if (key != null) _hudHotkeyKey[i] = key;
                    if (mod != null) _hudHotkeyMod[i] = mod;
                }
            }
            catch { }
        }

        private static string ExtractXmlAttr(string elem, string attr)
        {
            // Use (char)34 for literal double-quote to avoid Python string-escape issues
            char q = (char)34;
            string search = attr + "=" + q;
            int idx = elem.IndexOf(search, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            int start = idx + search.Length;
            int end   = elem.IndexOf(q, start);
            if (end < 0) return null;
            return elem.Substring(start, end - start);
        }

        private static string KeyToHotkeyString(Key k)
        {
            // Map SharpDX.DirectInput.Key to TurboHUD hotkeys.xml key names
            string name = k.ToString();
            // Handle letter keys: D0..D9, A..Z
            if (name.Length == 2 && name[0] == 'D' && char.IsDigit(name[1]))
                return name.Substring(1); // "D5" → "5"
            // Function keys pass through as-is: F1..F12
            // Letter keys pass through as-is: A..Z
            // Special keys
            switch (k)
            {
                case Key.Return:     return "Return";
                case Key.Escape:     return null; // means cancel
                case Key.Space:      return "Space";
                case Key.Back:       return "BackSpace";
                case Key.Tab:        return "Tab";
                case Key.Home:       return "Home";
                case Key.End:        return "End";
// Key.Prior / Key.Next not present in this SharpDX build — handled by default case
                case Key.Insert:     return "Insert";
                case Key.Delete:     return "Delete";
                case Key.Up:         return "Up";
                case Key.Down:       return "Down";
                case Key.Left:       return "Left";
                case Key.Right:      return "Right";
                case Key.LeftShift:
                case Key.RightShift:
                case Key.LeftControl:
                case Key.RightControl:
                case Key.LeftAlt:
                case Key.RightAlt:
                    return null; // modifiers alone don't count as the key
                default:
                    // For letter/function keys the ToString() is already correct
                    if (name.Length == 1 && char.IsLetter(name[0]))
                        return name.ToUpperInvariant();
                    if (name.StartsWith("F") && name.Length <= 3)
                        return name; // F1..F12
                    return name; // best effort
            }
        }

        private void ClaimAutoGemUiOwnership()
        {
            try
            {
                s7o_AutoGemUpgradeState.ClaimUiOwnership(AutoGemUiOwnerName);
                LogDebug("Auto Gem UI ownership claimed by HUD Menu.");
            }
            catch { }
        }

        private void SaveAutoGemState()
        {
            try
            {
                s7o_AutoGemUpgradeState.AutoGemTPDelayMs =
                    s7o_AutoGemUpgradeState.ClampTPDelayMs(s7o_AutoGemUpgradeState.AutoGemTPDelayMs);

                s7o_AutoGemUpgradeState.AutoGemTPAnchorRemaining =
                    s7o_AutoGemUpgradeState.ClampTPAnchorRemaining(s7o_AutoGemUpgradeState.AutoGemTPAnchorRemaining);

                if (s7o_AutoGemUpgradeState.AutoGemMode < 0)
                    s7o_AutoGemUpgradeState.AutoGemMode = 0;

                if (s7o_AutoGemUpgradeState.AutoGemMode > 4)
                    s7o_AutoGemUpgradeState.AutoGemMode = 4;

                if (s7o_AutoGemUpgradeState.AutoGemSpecificSubMode < 0)
                    s7o_AutoGemUpgradeState.AutoGemSpecificSubMode = 0;

                if (s7o_AutoGemUpgradeState.AutoGemSpecificSubMode > 1)
                    s7o_AutoGemUpgradeState.AutoGemSpecificSubMode = 1;

                if (string.IsNullOrWhiteSpace(s7o_AutoGemUpgradeState.AutoGemSpecificName))
                    s7o_AutoGemUpgradeState.AutoGemSpecificName = "Bane of the Trapped";

                s7o_AutoGemUpgradeState.RequestSettingsSave();
            }
            catch { }

            SaveSettings();
        }

        private void SetHoverHelpContext(string id,string title)
        { _hoverHelpParent=id??"";_hoverHelpTitle=title??""; }
        private void RegisterHoverHelp(string action,RectangleF rect)
        {
            if(!HoverTipsEnabled || string.IsNullOrEmpty(action) || rect.Width<=0 || rect.Height<=0)return;
            if(!_hoverHelpClip.IsEmpty)
            {
                float x=Math.Max(rect.Left,_hoverHelpClip.Left),y=Math.Max(rect.Top,_hoverHelpClip.Top);
                float right=Math.Min(rect.Right,_hoverHelpClip.Right),bottom=Math.Min(rect.Bottom,_hoverHelpClip.Bottom);
                if(right<=x || bottom<=y)return;
                rect=new RectangleF(x,y,right-x,bottom-y);
            }
            _hoverHelpRegions.Add(new HoverHelpRegion{Action=action,Parent=_hoverHelpParent,Title=_hoverHelpTitle,Rect=rect});
        }
        private void PaintHoverHelp()
        {
            var paint=HoverTipsPainter;if(paint==null)return;
            if(!HoverTipsEnabled || HoverTipsBlocked || !Hud.Window.IsForeground)
            {try {paint(null,null,null,RectangleF.Empty);}catch { } return;}
            float x=Hud.Window.CursorX,y=Hud.Window.CursorY;
            int best=-1;float area=float.MaxValue;
            for(int i=_hoverHelpRegions.Count-1;i>=0;i--)
            {
                var h=_hoverHelpRegions[i];float a=h.Rect.Width*h.Rect.Height;
                if(Contains(h.Rect,x,y) && a<area){best=i;area=a;}
            }
            try
            {
                if(best<0)paint(null,null,null,RectangleF.Empty);
                else {var h=_hoverHelpRegions[best];paint(h.Action,h.Parent,h.Title,h.Rect);}
            }
            catch { } // An optional help overlay cannot interrupt the menu.
        }

        private void RegisterMainHit(string action, RectangleF rect)
        {
            RegisterHoverHelp(action,rect);
            if (string.IsNullOrWhiteSpace(action)) return;
            _mainHitRects[action] = rect;
        }

        private string FindMainHit(float x, float y)
        {
            // The Auto Gem specific-list thumb overlaps the scroll track,
            // so prioritize it before the generic dictionary scan.
            RectangleF priorityRect;
            if (_mainHitRects.TryGetValue("autogem:specific-scroll-thumb", out priorityRect) &&
                Contains(priorityRect, x, y))
            {
                return "autogem:specific-scroll-thumb";
            }

            foreach (var kv in _mainHitRects)
            {
                if (Contains(kv.Value, x, y))
                    return kv.Key;
            }

            return null;
        }

        private void RegisterToggleHit(string action, RectangleF rect)
        {
            if(_macroPaintClip.Width>0&&_macroPaintClip.Height>0)
            {rect=RectangleF.Intersect(rect,_macroPaintClip);if(rect.Width<=0||rect.Height<=0)return;}

            RegisterHoverHelp(action,rect);
            if (string.IsNullOrWhiteSpace(action))
                return;

            _togglesHitRects.Add(new ToggleHitRect(action, rect));
        }

        private string FindToggleHit(float x, float y)
        {
            // Search from last to first so the most recently drawn / top-most control wins.
            for (int i = _togglesHitRects.Count - 1; i >= 0; i--)
            {
                ToggleHitRect hit = _togglesHitRects[i];

                if (Contains(hit.Rect, x, y))
                    return hit.Action;
            }

            return null;
        }


        private void RegisterGlobalHit(string action, RectangleF rect)
        {
            RegisterHoverHelp(action,rect);
            if (string.IsNullOrWhiteSpace(action)) return;
            _globalHitRects[action] = rect;
        }

        private string FindGlobalHit(float x, float y)
        {
            RectangleF thumb;
            if (_globalHitRects.TryGetValue("global:tts-slider-thumb", out thumb) &&
                Contains(thumb, x, y))
            {
                return "global:tts-slider-thumb";
            }

            foreach (var kv in _globalHitRects)
            {
                if (Contains(kv.Value, x, y))
                    return kv.Key;
            }

            return null;
        }


        private bool HandleSharedPluginToggleAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
                return false;

            if (action == "main:plugin:itemsalvage" || action == "toggles:plugin:itemsalvage")
                return TogglePluginByTypeName("ITEM SALVAGE", "s7o_ItemSalvage");

            if (action == "toggles:plugin:armorybugfix")
                return TogglePluginByTypeName("ARMORY BUG FIX", "s7o_ArmoryBugFix");

            if (action == "toggles:plugin:paragonbuilds")
                return TogglePluginByTypeName("PARAGON BUILDS", "s7o_Paragon_Builds");

            if (action == "main:plugin:mystic" || action == "toggles:plugin:mystic")
                return TogglePluginByTypeName("MYSTIC ENCHANT", "s7o_MysticEnchantPlugin");

            if (action == "main:plugin:turbocube" || action == "toggles:plugin:turbocube" || action == "main:plugin:kanaicube" || action == "toggles:plugin:kanaicube")
                return TogglePluginByTypeName("KANAI CUBE", "s7o_KanaiCube");

            if (action == "main:plugin:autoskill" || action == "toggles:plugin:autoskill")
                return TogglePluginByTypeName("AUTOSKILL", "s7o_AutoSkill");

            if (action == "toggles:plugin:pestilencergk")
            {
                bool ok = TogglePluginByTypeName("PESTILENCE RGK", "s7o_Pestilence_RGK");
                ApplyPestilenceRgkSettingsToPlugin();
                return ok;
            }

            if (action == "toggles:plugin:inariusrgk")
            {
                bool ok = TogglePluginByTypeName("INARIUS RGK", "s7o_Inarius_RGK");
                ApplyInariusRgkSettingsToPlugin();
                return ok;
            }

            if (action == "sanctifiedimpale:expand")
            {
                _impaleExpanded=!_impaleExpanded; SaveSettings(); return true;
            }
            if (action.StartsWith("sanctifiedimpale:cadence:", StringComparison.Ordinal))
            {
                var plugin=FindPluginByTypeName("s7o_Impale");
                int delta;
                if(plugin!=null && int.TryParse(action.Substring("sanctifiedimpale:cadence:".Length),out delta))
                    try
                    {
                        int current=(int)plugin.GetType().GetField("CombatGeneratorIntervalMs").GetValue(plugin);
                        var setter=plugin.GetType().GetMethod("SetCombatCastInterval");
                        if(setter!=null)setter.Invoke(plugin,new object[]{current+(delta<0?-50:50)});
                    } catch { }
                return true;
            }
            if (action == "sanctifiedimpale:bolasaim")
            {
                IPlugin plugin = FindPluginByTypeName("s7o_Impale");
                try
                {
                    if (plugin != null)
                    {
                        var setter = plugin.GetType().GetMethod("SetAutoAimBolas");
                        if (setter != null) setter.Invoke(plugin,
                            new object[] { !GetOptionalMacroBool(plugin, "AutoAimBolas", true) });
                    }
                }
                catch { }
                return true;
            }

            if (action == "toggles:plugin:sanctifiedimpale")
                return TogglePluginByTypeName("IMPALE", "s7o_Impale");

            if (action == "toggles:plugin:raimentdash")
                return TogglePluginByTypeName(T("help.macro.raiment_dash.title", "Raiment Monk Dash"), MonkDashPluginType);

            if (action == "toggles:plugin:sanctifiedmonk")
                return TogglePluginByTypeName("GEN MONK", "s7o_GenMonk");
            if (action == "main:plugin:dhstrafe" || action == "toggles:plugin:dhstrafe")
                return TogglePluginByTypeName("DH STRAFE", "s7o_DHStrafePrimaryPlugin", "s7o_DHStrafe");

            if (action == "toggles:plugin:zbarbautosnap")
            {
                bool ok = TogglePluginByTypeName("Z-BARB AUTOSNAP", ZBarbAutoSnapPluginTypeNames);
                ApplyZBarbAutoSnapSettingsToPlugin();
                return ok;
            }

            if (action == "main:plugin:exitarchon" || action == "toggles:plugin:exitarchon")
                return TogglePluginByTypeName("EXIT ARCHON", "s7o_ExitArchon");

            if (action == "main:plugin:pylons" || action == "toggles:plugin:pylons" )
                return TogglePluginByTypeName("PYLON ALERTS", "s7o_PylonAlerts", "PylonAlerts", "PylonAlertsPlugin", "OtherShrinePlugin");

            if (action == "main:plugin:banner" || action == "toggles:plugin:banner" )
                return TogglePluginByTypeName("BANNER SOUND", "s7o_BannerSoundPlugin", "BannerSoundPlugin");

            if (action == "main:plugin:ttsbroadcast" || action == "toggles:plugin:ttsbroadcast")
                return TogglePluginByTypeName("TTS BROADCAST", "s7o_TTS_Broadcast");

            if (action == "main:plugin:party" || action == "toggles:plugin:party")
                return TogglePluginByTypeName("PARTY INSPECTOR", "s7o_PartyInspector");

            if (action == "toggles:plugin:elitebars" || action == "toggles:plugin:elitehp")
                return TogglePluginByTypeName("ELITE HEALTH BARS", "s7o_EliteHealthBars");

            if (action == "toggles:plugin:oculus")
                return TogglePluginByTypeName("OCULUS / TRIUNE", "s7o_Oculus", "s7o_Oculus_Triune", "OculusTriune", "OculusTriunePlugin");

            return false;
        }

        private bool HandleMainNavigationAction(string action)
        {
            if (action == "main:go:toggles")
            {
                _activePage = MenuPageTab.Toggles;
                _scroll = 0;
                MarkRowsDirty();
                RequestPluginCacheRefresh();
                _status = "PAGE: TOGGLES";
                SaveSettings();
                return true;
            }

            if (action == "main:go:plugins")
            {
                _activePage = MenuPageTab.Plugins;
                _activeTab = DefaultPluginsTabForPageEntry();
                _scroll = 0;
                MarkRowsDirty();
                RequestPluginCacheRefresh();
                _status = "PAGE: PLUGINS";
                SaveSettings();
                return true;
            }

            return false;
        }


        private void HandleMainClick(MenuLayout layout, float x, float y)
        {
            string action = FindMainHit(x, y);
            if (string.IsNullOrWhiteSpace(action))
                return;

            if (action == "updates:check")
            {
                var updater = FindS7oAutoUpdater();
                if (updater != null)
                    updater.RequestUpdateFromMenu();
                else
                    _status = "UPDATER NOT AVAILABLE";
                return;
            }

            if (action == "updates:force")
            {
                var updater = FindS7oAutoUpdater();
                if (updater != null)
                    updater.RequestUpdateFromMenu(true);
                else
                    _status = "UPDATER NOT AVAILABLE";
                return;
            }

            if (action == "updates:confirm")
            {
                var updater = FindS7oAutoUpdater();
                if (updater != null)
                    updater.ConfirmUpdateFromMenu();
                return;
            }

            if (action == "updates:cancel")
            {
                var updater = FindS7oAutoUpdater();
                if (updater != null)
                    updater.CancelUpdateFromMenu();
                return;
            }

            if (action == "updates:changelog")
            {
                _showUpdateChangelog = true;
                _updateChangelogScrollOffset = 0;
                return;
            }

            if (HandleMainNavigationAction(action))
                return;

            if (HandleSharedPluginToggleAction(action))
                return;

            if (action.StartsWith("autosnap:", StringComparison.OrdinalIgnoreCase))
            {
                HandleAutoSnapMainAction(action);
                return;
            }

            if (action.StartsWith("hotkeys:", StringComparison.OrdinalIgnoreCase))
            {
                HandleHotkeysMainAction(action);
                return;
            }

            HandleAutoGemMainAction(action, x, y);
        }

        private void HandleHotkeysMainAction(string action)
        {
            if (action == "hotkeys:expand")
            {
                _hotkeysExpanded = !_hotkeysExpanded;
                _status = _hotkeysExpanded ? "HOTKEYS PANEL OPEN" : "HOTKEYS PANEL CLOSED";
                SaveSettings();
                return;
            }

            if (action == "hotkeys:reset")
            {
                // Reset runtime values to defaults then write xml
                if (_hudHotkeyMod != null) for (int i = 0; i < _hudHotkeyMod.Length && i < HotkeyDefMod.Length; i++) _hudHotkeyMod[i] = HotkeyDefMod[i];
                if (_hudHotkeyKey != null) for (int i = 0; i < _hudHotkeyKey.Length && i < HotkeyDefKey.Length; i++) _hudHotkeyKey[i] = HotkeyDefKey[i];
                WriteDefaultHotkeysXml();
                return;
            }

            // hotkeys:key:N — start capture for hotkey slot N
            if (action.StartsWith("hotkeys:key:", StringComparison.OrdinalIgnoreCase))
            {
                string raw = action.Substring("hotkeys:key:".Length);
                int idx;
                if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out idx)
                    && idx >= 0 && idx < HotkeyIds.Length)
                {
                    _capturingHudHotkeyIdx = idx;
                    _status = "PRESS KEY FOR: " + HotkeyLabels[idx] + "  (ESC to cancel)";
                }
                return;
            }
        }

        private void HandleAutoSnapMainAction(string action)
        {
            string[] p = action.Split(':');

            if (p.Length < 2)
                return;

            if (action == "autosnap:expand")
            {
                _autoSnapExpanded = !_autoSnapExpanded;
                SaveSettings();
                return;
            }

            if (action == "autosnap:restore")
            {
                _autoSnapRestoreCursor = !_autoSnapRestoreCursor;

                if (!_autoSnapRestoreCursor)
                    AnySnapClearAllRestoreState();

                SaveSettings();
                return;
            }

            if (action == "autosnap:ignore-jug")
            {
                _autoSnapIgnoreJuggernauts = !_autoSnapIgnoreJuggernauts;
                SaveSettings();
                return;
            }

            if (action == "autosnap:ignore-minion")
            {
                _autoSnapIgnoreMinions = !_autoSnapIgnoreMinions;
                SaveSettings();
                return;
            }

            if (action == "autosnap:hotkeys-enabled")
            {
                _asHotkeysEnabled = !_asHotkeysEnabled;
                SaveSettings();
                return;
            }

            if (action == "autosnap:hotkeys-only")
            {
                _asHotkeysOnly = !_asHotkeysOnly;
                SaveSettings();
                return;
            }

            if (action == "autosnap:hotkeys-expand")
            {
                _autoSnapHotkeysExpanded = !_autoSnapHotkeysExpanded;
                SaveSettings();
                return;
            }

            if (action == "autosnap:left-stand")
            {
                _autoSnapLeftClickForceStandStill = !_autoSnapLeftClickForceStandStill;
                SaveSettings();
                return;
            }

            if (p.Length >= 3 && p[1] == "slot")
            {
                int idx;

                if (int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                    ToggleAnyAutoSnapSlot(idx);

                SaveSettings();
                return;
            }

            if (p.Length >= 3 && p[1] == "hotkey")
            {
                int idx;

                if (int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                    idx >= 0 && idx < _asHotkeyCaptureActive.Length)
                {
                    ClearAnySnapHotkeyCapture();
                    _asHotkeyCaptureActive[idx] = true;
                    _status = "PRESS AUTOSNAP HOTKEY FOR " + _autoSnapLabels[idx];
                }

                return;
            }

            if (p.Length >= 3 && p[1] == "mode")
            {
                int mode;

                if (int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out mode))
                    _autoSnapMode = Math.Max(0, Math.Min(1, mode));

                SaveSettings();
                return;
            }

            if (p.Length >= 3 && p[1] == "melee")
            {
                int delta = p[2] == "-1" ? -5 : 5;
                _autoSnapMeleeRangeYards = Math.Max(0, Math.Min(80, _autoSnapMeleeRangeYards + delta));
                SaveSettings();
                return;
            }

            if (p.Length >= 3 && p[1] == "ranged")
            {
                int delta = p[2] == "-1" ? -5 : 5;
                _autoSnapRangedRangeYards = Math.Max(0, Math.Min(80, _autoSnapRangedRangeYards + delta));
                SaveSettings();
                return;
            }
        }

        private bool IsCaptureCancelKey(Key key)
        {
            return key == Key.Escape;
        }

        private void HandleAutoGemMainAction(string action, float x, float y)
        {
            if (string.IsNullOrWhiteSpace(action))
                return;

            try
            {
                if (action == "autogem:toggle")
                {
                    s7o_AutoGemUpgradeState.AutoGemUpgradeEnabled = !s7o_AutoGemUpgradeState.AutoGemUpgradeEnabled;
                    _status = s7o_AutoGemUpgradeState.AutoGemUpgradeEnabled ? "AUTO GEM ENABLED" : "AUTO GEM DISABLED";
                    SaveAutoGemState();
                    return;
                }

                if (action == "autogem:expand")
                {
                    _autoGemExpanded = !_autoGemExpanded;
                    _status = _autoGemExpanded ? "AUTO GEM PANEL EXPANDED" : "AUTO GEM PANEL COLLAPSED";
                    SaveSettings();
                    return;
                }

                if (action.StartsWith("autogem:mode:", StringComparison.OrdinalIgnoreCase))
                {
                    string raw = action.Substring("autogem:mode:".Length);
                    int mode;
                    if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out mode))
                    {
                        if (mode < 0) mode = 0;
                        if (mode > 4) mode = 4;

                        s7o_AutoGemUpgradeState.AutoGemMode = mode;

                        if (mode != 4)
                        {
                            _autoGemSpecificExpanded = false;  // always collapse when switching away from SPECIFIC
                        }

                        _status = "AUTO GEM MODE: " + AutoGemModeText(mode);
                        SaveAutoGemState();
                    }
                    return;
                }

                if (action == "autogem:anchor3")
                {
                    s7o_AutoGemUpgradeState.AutoGemTPAnchorRemaining = 3;
                    _status = "AUTO GEM TP ANCHOR: 3RD GEM";
                    SaveAutoGemState();
                    return;
                }

                if (action == "autogem:anchor4")
                {
                    s7o_AutoGemUpgradeState.AutoGemTPAnchorRemaining = 4;
                    _status = "AUTO GEM TP ANCHOR: 4TH GEM";
                    SaveAutoGemState();
                    return;
                }

                if (action == "autogem:delay-")
                {
                    int step = s7o_AutoGemUpgradeState.AutoGemTPDelayStep;
                    s7o_AutoGemUpgradeState.AutoGemTPDelayMs =
                        Math.Max(
                            s7o_AutoGemUpgradeState.AutoGemTPDelayMin,
                            s7o_AutoGemUpgradeState.AutoGemTPDelayMs - step);

                    _status = "AUTO GEM TP DELAY: " + s7o_AutoGemUpgradeState.AutoGemTPDelayMs.ToString(CultureInfo.InvariantCulture) + "MS";
                    SaveAutoGemState();
                    return;
                }

                if (action == "autogem:delay+")
                {
                    int step = s7o_AutoGemUpgradeState.AutoGemTPDelayStep;
                    s7o_AutoGemUpgradeState.AutoGemTPDelayMs =
                        Math.Min(
                            s7o_AutoGemUpgradeState.AutoGemTPDelayMax,
                            s7o_AutoGemUpgradeState.AutoGemTPDelayMs + step);

                    _status = "AUTO GEM TP DELAY: " + s7o_AutoGemUpgradeState.AutoGemTPDelayMs.ToString(CultureInfo.InvariantCulture) + "MS";
                    SaveAutoGemState();
                    return;
                }

                if (action == "autogem:lag")
                {
                    s7o_AutoGemUpgradeState.AutoGemTPLagBoost = !s7o_AutoGemUpgradeState.AutoGemTPLagBoost;
                    _status = s7o_AutoGemUpgradeState.AutoGemTPLagBoost ? "AUTO GEM LAG BOOST ON" : "AUTO GEM LAG BOOST OFF";
                    SaveAutoGemState();
                    return;
                }

                if (action == "autogem:specific-list")
                {
                    // Opening the gem name list also switches to SPECIFIC mode
                    if (!_autoGemSpecificExpanded)
                    {
                        _autoGemSpecificExpanded = true;
                        s7o_AutoGemUpgradeState.AutoGemMode = 4;  // force SPECIFIC mode
                        EnsureAutoGemSpecificScrollIncludesCurrentGem();
                        _status = "AUTO GEM: SPECIFIC MODE";
                        SaveSettings();
                    }
                    else
                    {
                        // Already open — clicking again closes it
                        _autoGemSpecificExpanded = false;
                        _status = "AUTO GEM SPECIFIC LIST CLOSED";
                        SaveSettings();
                    }
                    return;
                }

                if (action == "autogem:specific-list-button")
                {
                    // [+/-] expand button: toggles the list
                    _autoGemSpecificExpanded = !_autoGemSpecificExpanded;
                    _status = _autoGemSpecificExpanded ? "AUTO GEM SPECIFIC LIST OPEN" : "AUTO GEM SPECIFIC LIST CLOSED";
                    if (_autoGemSpecificExpanded) EnsureAutoGemSpecificScrollIncludesCurrentGem();
                    SaveSettings();
                    return;
                }

                if (action == "autogem:specific-submode")
                {
                    if (s7o_AutoGemUpgradeState.IsManualSpecificGem(s7o_AutoGemUpgradeState.AutoGemSpecificName))
                        return;

                    s7o_AutoGemUpgradeState.AutoGemSpecificSubMode =
                        s7o_AutoGemUpgradeState.AutoGemSpecificSubMode == 1 ? 0 : 1;

                    _status = s7o_AutoGemUpgradeState.AutoGemSpecificSubMode == 1
                        ? "AUTO GEM SPECIFIC: HIGHEST"
                        : "AUTO GEM SPECIFIC: AUTO";

                    SaveAutoGemState();
                    return;
                }

                if (action == "autogem:specific-scroll-up")
                {
                    _autoGemSpecificScroll = ClampAutoGemSpecificScroll(_autoGemSpecificScroll - 1);
                    _lastAutoGemSpecificScrollUpTick = Environment.TickCount;
                    SaveSettings();
                    return;
                }

                if (action == "autogem:specific-scroll-down")
                {
                    _autoGemSpecificScroll = ClampAutoGemSpecificScroll(_autoGemSpecificScroll + 1);
                    _lastAutoGemSpecificScrollDownTick = Environment.TickCount;
                    SaveSettings();
                    return;
                }

                if (action == "autogem:specific-scroll-track")
                {
                    JumpAutoGemSpecificScrollToCursorY(y);
                    _lastAutoGemSpecificScrollTrackTick = Environment.TickCount;
                    SaveSettings();
                    return;
                }

                if (action == "autogem:specific-scroll-thumb")
                {
                    _draggingAutoGemSpecificScrollThumb = true;
                    _autoGemSpecificScrollDragOffsetY = y - _autoGemSpecificScrollThumb.Top;
                    _lastAutoGemSpecificScrollTrackTick = Environment.TickCount;
                    return;
                }

                if (action.StartsWith("autogem:specific:", StringComparison.OrdinalIgnoreCase))
                {
                    string raw = action.Substring("autogem:specific:".Length);
                    string selection;
                    if (raw == "manual")
                        selection = s7o_AutoGemUpgradeState.ManualSpecificGem;
                    else if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                        && idx >= 0 && idx < AutoGemNames.Length)
                        selection = AutoGemNames[idx];
                    else
                        return;

                    s7o_AutoGemUpgradeState.AutoGemSpecificName = selection;
                    s7o_AutoGemUpgradeState.AutoGemMode = 4;
                    _autoGemSpecificExpanded = false;
                    _status = "AUTO GEM SPECIFIC: " + GetAutoGemDisplayName(selection);
                    SaveAutoGemState();
                    return;
                }

            }
            catch
            {
                _status = "AUTO GEM ACTION FAILED";
            }
        }

        private void HandleTogglesClick(MenuLayout layout, float x, float y)
        {
            string action = FindToggleHit(x, y);
            if (string.IsNullOrWhiteSpace(action))
                return;

            if (action != "visual:minimap:hotkey") _minimapHotkeyCapture = false;
            if (action!="sanctifiedmonk:option:hotkey" && action!="sanctifiedmonk:option:12")
                EndGenMonkHotkeyCapture();
            if (action == WaveOfLightAssistToggle || action == WaveOfLightAssistHotkey)
            {
                HandleWaveOfLightAssistAction(action);
                return;
            }
            if (action.StartsWith("toggles:cat:", StringComparison.OrdinalIgnoreCase))
            {
                string raw = action.Substring("toggles:cat:".Length);
                int iv;
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv) &&
                    Enum.IsDefined(typeof(ToggleCategory), iv))
                {
                    _activeToggleCategory = (ToggleCategory)iv;
                    if (_activeToggleCategory != ToggleCategory.Macros)
                        _openGrMapsExpanded = false;
                    _toggleDetailScroll = 0;
                    _macrosScroll = 0;
                    _visualScroll = 0;
                    _ttsAlertsScrollPx = 0;
                    _draggingTtsScrollThumb = false;
                    _autoSkillPlugin = null;
                    _autoLootPlugin = null;
                    _inventoryPlugin = null;
                    _tipsHelperPlugin = null;
                    _status = "TOGGLES: " + ToggleCategoryLabel(_activeToggleCategory);
                    MarkRowsDirty();
                    RequestPluginCacheRefresh();
                    SaveSettings();
                }
                return;
            }


            if (action.StartsWith("affix:", StringComparison.OrdinalIgnoreCase))
            {
                HandleAffixVisualAction(action);
                return;
            }

            if (action.StartsWith("riftmap:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("riftmaps:", StringComparison.OrdinalIgnoreCase))
            {
                HandleRiftMapAction(action);
                return;
            }

            if (action.StartsWith("visual:", StringComparison.OrdinalIgnoreCase))
            {
                if (IsVisualButtonFlashAction(action))
                    _visualButtonFlashTicks[action] = Environment.TickCount;

                HandleVisualAction(action);
                return;
            }

            if (action.StartsWith("tts:", StringComparison.OrdinalIgnoreCase))
            {
                HandleTtsCustomMessageAction(action);
                return;
            }

            if (action == "autoskill:keybinds:expand")
            {
                _autoSkillKeybindsExpanded = !_autoSkillKeybindsExpanded;
                _autoSkillKeybindCaptureSlot = -1;
                _status = _autoSkillKeybindsExpanded ? "AUTOSKILL KEYBINDS EXPANDED" : "AUTOSKILL KEYBINDS COLLAPSED";
                SaveSettings();
                return;
            }

            if (action.StartsWith("autoskill:keybind:", StringComparison.OrdinalIgnoreCase))
            {
                int slot;
                if (int.TryParse(action.Substring("autoskill:keybind:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out slot))
                    BeginAutoSkillKeybindCapture(slot);

                return;
            }

            if (action.Equals("zbarb:expand", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("zbarb:cone:", StringComparison.OrdinalIgnoreCase))
            {
                HandleZBarbAutoSnapOptionAction(action);
                return;
            }

            if (action == "macro:hotkey:zbarbautosnap")
            {
                _zbarbAutoSnapHotkeyCapture = true;
                _status = "PRESS Z-BARB AUTOSNAP HOTKEY";
                return;
            }

            if (action.StartsWith("raimentdash:", StringComparison.Ordinal))
            {
                HandleMonkDashOptionAction(action);
                return;
            }

            if (action.Equals("sanctifiedmonk:expand", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("sanctifiedmonk:option:", StringComparison.OrdinalIgnoreCase))
            {
                HandleGenMonkOptionAction(action);
                return;
            }

            if (action.Equals("zdh:expand", StringComparison.OrdinalIgnoreCase)
                || action.Equals("zdh:toggle", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("zdh:option:", StringComparison.OrdinalIgnoreCase))
            {
                HandleZdhHelperOptionAction(action);
                return;
            }

            if (action.Equals("autoloot:expand", StringComparison.OrdinalIgnoreCase)
                || action.Equals("autoloot:toggle", StringComparison.OrdinalIgnoreCase)
                || action.Equals("autoloot:hotkey", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("autoloot:option:", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("autoloot:range:", StringComparison.OrdinalIgnoreCase))
            {
                HandleAutoLootOptionAction(action);
                return;
            }

            if (action.Equals("inventorydrop:expand", StringComparison.OrdinalIgnoreCase)
                || action.Equals("inventorydrop:toggle", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("inventorydrop:option:", StringComparison.OrdinalIgnoreCase))
            {
                HandleInventoryDropOptionAction(action);
                return;
            }

            if (action.Equals("pestilence:expand", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("pestilence:option:", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("pestilence:zei:", StringComparison.OrdinalIgnoreCase))
            {
                HandlePestilenceRgkOptionAction(action);
                return;
            }

            if (action.Equals("inarius:expand", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("inarius:option:", StringComparison.OrdinalIgnoreCase))
            {
                HandleInariusRgkOptionAction(action);
                return;
            }

            if (action.StartsWith("macro:toggle:", StringComparison.OrdinalIgnoreCase))
            {
                string rest = action.Substring("macro:toggle:".Length);
                // Format: "conditional:CODE" or "buff:CODE"
                bool isBuff = rest.StartsWith("buff:", StringComparison.OrdinalIgnoreCase);
                string code = isBuff ? rest.Substring(5) : (rest.StartsWith("conditional:", StringComparison.OrdinalIgnoreCase) ? rest.Substring(12) : rest);
                ToggleMacro(code, isBuff);
                return;
            }

            if (action.StartsWith(MacroSectionAction, StringComparison.OrdinalIgnoreCase))
            {
                string section = action.Substring(MacroSectionAction.Length);
                if (_activeToggleCategory != ToggleCategory.Macros || !IsMacroSection(section)) return;
                if (!_collapsedMacroSections.Remove(section))
                    _collapsedMacroSections.Add(section);
                // Rebuild the hit rectangles before accepting clicks on the changed list.
                _togglesHitRects.Clear();
                MarkLayoutDirty();
                SaveSettings();
                return;
            }

            if (action.StartsWith("macro:star:", StringComparison.OrdinalIgnoreCase))
            {
                string code = action.Substring("macro:star:".Length);
                if (!_macroFavorites.Remove(code))
                    _macroFavorites.Add(code);
                SaveSettings();
                return;
            }

            // Flash for plugin toggles triggered from macros rows
            if (action.StartsWith("toggles:plugin:", StringComparison.OrdinalIgnoreCase))
                _macroToggleFlashTicks[action] = Environment.TickCount;

            HandleSharedPluginToggleAction(action);
        }



                private void HandleAffixVisualAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
                return;

            _visualButtonFlashTicks[action] = Environment.TickCount;

            switch (action)
            {
                case "affix:plagued":
                    _affixPlagued = !_affixPlagued;
                    break;

                case "affix:arcanespawn":
                    _affixArcaneSpawn = !_affixArcaneSpawn;
                    break;

                case "affix:moltenexplosion":
                    _affixMoltenExplosion = !_affixMoltenExplosion;
                    break;

                case "affix:desecrator":
                    _affixDesecrator = !_affixDesecrator;
                    break;

                case "affix:thunderstorm":
                    _affixThunderstorm = !_affixThunderstorm;
                    break;

                case "affix:frozen":
                    _affixFrozen = !_affixFrozen;
                    break;

                case "affix:frozenpulse":
                    _affixFrozenPulse = !_affixFrozenPulse;
                    break;

                case "affix:ghom":
                    _affixGhomGas = !_affixGhomGas;
                    break;

                case "affix:grotesque":
                    _explosiveGrotesque = !_explosiveGrotesque;
                    break;

                case "affix:orbiter":
                    _affixOrbiter = !_affixOrbiter;
                    break;

                case "affix:waller":
                    _affixWaller = !_affixWaller;
                    break;

                case "affix:wormholemines":
                    _affixWormholeMines = !_affixWormholeMines;
                    break;

                case "affix:bossfallingrocks":
                    _affixBossFallingRocks = !_affixBossFallingRocks;
                    break;

                case "affix:bossleaptelegraphs":
                    _affixBossLeapTelegraphs = !_affixBossLeapTelegraphs;
                    break;

                case "affix:bossmeteors":
                    _affixBossMeteors = !_affixBossMeteors;
                    break;

                case "affix:echoingmeteors":
                    _affixEchoingNightmareMeteors = !_affixEchoingNightmareMeteors;
                    break;

                case "affix:bosskullehazards":
                    _affixBossKulleHazards = !_affixBossKulleHazards;
                    break;

                case "affix:bossblighterhazards":
                    _affixBossBlighterHazards = !_affixBossBlighterHazards;
                    break;

                case "affix:bossratkinghazards":
                    _affixBossRatKingHazards = !_affixBossRatKingHazards;
                    break;

                case "affix:bossadriageysers":
                    _affixBossAdriaGeysers = !_affixBossAdriaGeysers;
                    break;

                case "affix:bossbutcherfire":
                    _affixBossButcherFire = !_affixBossButcherFire;
                    break;

                case "affix:bossrimehazards":
                    _affixBossRimeHazards = !_affixBossRimeHazards;
                    break;

                case "affix:shocktowerhazards":
                    _affixShockTowerHazards = !_affixShockTowerHazards;
                    break;

                case "affix:bosssandmonsterturret":
                    _affixBossSandmonsterTurretHazards = !_affixBossSandmonsterTurretHazards;
                    break;

                case "affix:labels":
                    _eliteAffixLabelsEnabled = !_eliteAffixLabelsEnabled;
                    break;

                case "affix:dangerlabels":
                    _dangerousMonsterLabelsEnabled = !_dangerousMonsterLabelsEnabled;
                    break;

                default:
                    return;
            }

            ApplyMonsterVisualToggles();
            SaveSettings();
        }



        private void HandleRiftMapAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
                return;

            if (action == "riftmaps:expand")
            {
                _openGrMapsExpanded = !_openGrMapsExpanded;
                _status = _openGrMapsExpanded ? "OPEN GR MAPS EXPANDED" : "OPEN GR MAPS COLLAPSED";
                return;
            }

            if (action.StartsWith("riftmap:", StringComparison.OrdinalIgnoreCase))
            {
                string key = action.Substring("riftmap:".Length);
                RiftMapGroup group = null;

                for (int i = 0; i < RiftMapGroups.Length; i++)
                {
                    if (RiftMapGroups[i] != null &&
                        string.Equals(RiftMapGroups[i].Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        group = RiftMapGroups[i];
                        break;
                    }
                }

                if (group == null)
                    return;

                bool enabled = !RiftMapGroupEnabled(group);
                SetRiftMapGroupEnabled(group, enabled);
                _status = "OPEN GR: " + group.Title + (enabled ? " selected" : " unselected");
            }
        }

        private void HandleTtsCustomMessageAction(string action)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(action))
                    return;

                if (action == "tts:expand")
                {
                    _ttsBroadcastExpanded = !_ttsBroadcastExpanded;
                    SeedDefaultTtsCustomMessagesIfNeeded();
                    EnsureAtLeastOneTtsCustomMessageRowIfExpanded();
                    if (!_ttsBroadcastExpanded)
                    {
                        _ttsCustomMessageEditIndex = -1;
                        _ttsCustomMessageHotkeyCaptureIndex = -1;
                        _draggingTtsScrollThumb = false;
                    }
                    SaveSettings();
                    return;
                }

                if (action == "tts:add")
                {
                    _ttsButtonFlashTicks["tts:add"] = Environment.TickCount;

                    if (_ttsCustomMessages.Count < MaxTtsCustomMessages)
                    {
                        _ttsCustomMessages.Add(new TtsCustomMessage());
                        SyncTtsCustomRuntimeLists();
                        // ADD only adds a row. It must not open the keyboard.
                        // The keyboard opens only when the user clicks the message text box.
                        _ttsCustomMessageHotkeyCaptureIndex = -1;
                        SaveSettings();
                    }
                    return;
                }

                if (action.StartsWith("tts:delete:", StringComparison.OrdinalIgnoreCase))
                {
                    int idx;
                    if (int.TryParse(action.Substring("tts:delete:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                        idx >= 0 && idx < _ttsCustomMessages.Count)
                    {
                        string deleteAction = "tts:delete:" + idx.ToString(CultureInfo.InvariantCulture);
                        _ttsButtonFlashTicks[deleteAction] = Environment.TickCount;

                        _ttsCustomMessages.RemoveAt(idx);
                        SyncTtsCustomRuntimeLists();
                        if (_ttsCustomMessageEditIndex == idx) _ttsCustomMessageEditIndex = -1;
                        else if (_ttsCustomMessageEditIndex > idx) _ttsCustomMessageEditIndex--;
                        if (_ttsCustomMessageHotkeyCaptureIndex == idx) _ttsCustomMessageHotkeyCaptureIndex = -1;
                        else if (_ttsCustomMessageHotkeyCaptureIndex > idx) _ttsCustomMessageHotkeyCaptureIndex--;
                        EnsureAtLeastOneTtsCustomMessageRowIfExpanded();
                        SyncTtsCustomRuntimeLists();
                        SaveSettings();
                    }
                    return;
                }

                if (action.StartsWith("tts:edit:", StringComparison.OrdinalIgnoreCase))
                {
                    int idx;
                    if (int.TryParse(action.Substring("tts:edit:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                        idx >= 0 && idx < _ttsCustomMessages.Count)
                    {
                        string editAction = "tts:edit:" + idx.ToString(CultureInfo.InvariantCulture);
                        _ttsButtonFlashTicks[editAction] = Environment.TickCount;

                        if (_ttsCustomMessageEditIndex == idx)
                        {
                            // Clicking the active message box again closes the keyboard, like DONE.
                            _ttsCustomMessageEditIndex = -1;
                            _ttsKeyboardShiftOnce = false;
                            _ttsPendingKeyboardAutoScroll = false;
                            SaveSettings();
                            return;
                        }

                        _ttsCustomMessageEditIndex = idx;
                        _ttsCustomMessageHotkeyCaptureIndex = -1;
                        _ttsPendingKeyboardAutoScroll = true;
                        SaveSettings();
                        return;
                    }
                    return;
                }

                if (action.StartsWith("tts:reset:", StringComparison.OrdinalIgnoreCase))
                {
                    int idx;
                    if (int.TryParse(action.Substring("tts:reset:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                        idx >= 0 && idx < _ttsCustomMessages.Count)
                    {
                        string resetAction = "tts:reset:" + idx.ToString(CultureInfo.InvariantCulture);
                        _ttsButtonFlashTicks[resetAction] = Environment.TickCount;
                        _ttsCustomMessages[idx].Hotkey = Key.Unknown;
                        if (_ttsCustomMessageHotkeyCaptureIndex == idx)
                            _ttsCustomMessageHotkeyCaptureIndex = -1;

                        _status = "TTS HOTKEY RESET";
                        SaveSettings();
                    }
                    return;
                }

                if (action.StartsWith("tts:hotkey:", StringComparison.OrdinalIgnoreCase))
                {
                    int idx;
                    if (int.TryParse(action.Substring("tts:hotkey:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                        idx >= 0 && idx < _ttsCustomMessages.Count)
                    {
                        string hotkeyAction = "tts:hotkey:" + idx.ToString(CultureInfo.InvariantCulture);
                        _ttsButtonFlashTicks[hotkeyAction] = Environment.TickCount;
                        _ttsCustomMessageHotkeyCaptureIndex = idx;
                        _ttsCustomMessageEditIndex = -1;
                        _status = "PRESS TTS MESSAGE HOTKEY";
                    }
                    return;
                }

                if (action.StartsWith("tts:key:", StringComparison.OrdinalIgnoreCase))
                {
                    _ttsButtonFlashTicks[action] = Environment.TickCount;
                    string token = action.Substring("tts:key:".Length);
                    HandleTtsKeyboardToken(token);
                    return;
                }
            }
            catch
            {
                _status = "TTS MESSAGE ACTION FAILED";
            }
        }

        private void HandleTtsKeyboardToken(string token)
        {
            if (_ttsCustomMessageEditIndex < 0 || _ttsCustomMessageEditIndex >= _ttsCustomMessages.Count)
                return;

            TtsCustomMessage msg = _ttsCustomMessages[_ttsCustomMessageEditIndex];
            if (msg == null)
                return;

            if (string.Equals(token, "DONE", StringComparison.OrdinalIgnoreCase))
            {
                _ttsCustomMessageEditIndex = -1;
                _ttsKeyboardShiftOnce = false;
                SaveSettings();
                return;
            }

            if (string.Equals(token, "SPACE", StringComparison.OrdinalIgnoreCase))
            {
                AppendTtsKeyboardText(msg, " ");
                if (_ttsKeyboardShiftOnce)
                    _ttsKeyboardShiftOnce = false;

                SaveSettings();
                return;
            }

            if (string.Equals(token, "CAPS", StringComparison.OrdinalIgnoreCase))
            {
                _ttsKeyboardCaps = !_ttsKeyboardCaps;
                return;
            }

            if (string.Equals(token, "SHIFT", StringComparison.OrdinalIgnoreCase))
            {
                _ttsKeyboardShiftOnce = true;
                return;
            }

            if (string.Equals(token, "BKSP", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(msg.Text))
                    msg.Text = msg.Text.Substring(0, msg.Text.Length - 1);
                SaveSettings();
                return;
            }

            if (string.Equals(token, "CLR", StringComparison.OrdinalIgnoreCase))
            {
                msg.Text = string.Empty;
                SaveSettings();
                return;
            }

            bool upper = _ttsKeyboardCaps || _ttsKeyboardShiftOnce;
            string add = TtsKeyboardTokenToText(token, upper);
            if (_ttsKeyboardShiftOnce)
                _ttsKeyboardShiftOnce = false;

            if (string.IsNullOrEmpty(add))
                return;

            AppendTtsKeyboardText(msg, add);
            SaveSettings();
        }

        private void AppendTtsKeyboardText(TtsCustomMessage msg, string add)
        {
            if (msg == null || string.IsNullOrEmpty(add))
                return;

            string current = msg.Text ?? string.Empty;

            if (current.Length >= MaxTtsCustomMessageChars)
                return;

            msg.Text = current + add;

            if (msg.Text.Length > MaxTtsCustomMessageChars)
                msg.Text = msg.Text.Substring(0, MaxTtsCustomMessageChars);
        }

        private void HandlePluginsClick(MenuLayout layout, float x, float y)
        {
            foreach (var kv in layout.TabRects)
            {
                if (Contains(kv.Value, x, y))
                {
                    _activeTab = kv.Key;
                    _scroll = 0;
                    MarkRowsDirty();
                    SaveSettings();
                    return;
                }
            }

            string clickedKey = null;
            foreach (var kv in _lastHitRects)
            {
                if (Contains(kv.Value, x, y))
                {
                    clickedKey = kv.Key;
                    break;
                }
            }

            if (string.IsNullOrEmpty(clickedKey))
                return;

            string[] parts = clickedKey.Split('|');
            if (parts.Length != 2)
                return;

            string action = parts[0];
            string typeName = parts[1];

            var row = _plugins.FirstOrDefault(p =>
                string.Equals(p.TypeName, typeName, StringComparison.OrdinalIgnoreCase));

            if (row == null || row.Plugin == null)
                return;

            if (action == "toggle")
            {
                bool target = !SafePluginEnabled(row.Plugin);
                SetPluginEnabledPersistentWithBoundCompanions(row.Plugin, target);
                _status = (target ? "ENABLED " : "DISABLED ") + row.DisplayName;
                SaveSettings();
                LogDebug("Plugin toggle requested. Plugin=" + row.FullName + ", target=" + target + ".");
                RefreshPluginCache(true);
                ApplyGlobalTtsSettings();
                return;
            }

            if (action == "star")
            {
                ToggleFavorite(row);
                _status = IsFavorite(row.TypeName)
                    ? "FAVORITED " + row.DisplayName
                    : "REMOVED FAVORITE " + row.DisplayName;

                SaveSettings();
                LogDebug("Favorite toggled. Plugin=" + row.FullName + ", favorite=" + IsFavorite(row.TypeName) + ".");
                RefreshPluginCache(true);
            }
        }

        private bool TryBeginScrollInteraction(MenuLayout layout, float x, float y)
        {
            if (layout == null) return false;

            // ── MAIN page: PLUGINS-style content scrollbar ───────────────────────
            if (_activePage == MenuPageTab.Main)
            {
                if (!_mainScrollUpRect.IsEmpty && Contains(_mainScrollUpRect, x, y))
                {
                    _lastMainScrollUpTick = Environment.TickCount;
                    ScrollMainBy(-1);
                    return true;
                }

                if (!_mainScrollDownRect.IsEmpty && Contains(_mainScrollDownRect, x, y))
                {
                    _lastMainScrollDownTick = Environment.TickCount;
                    ScrollMainBy(+1);
                    return true;
                }

                if (!_mainScrollThumbRect.IsEmpty && Contains(_mainScrollThumbRect, x, y))
                {
                    _draggingMainThumb = true;
                    _mainScrollDragOffsetY = y - _mainScrollThumbRect.Top;
                    return true;
                }

                if (!_mainScrollTrackRect.IsEmpty &&
                    _mainTotalItems > _mainVisibleItems &&
                    Contains(_mainScrollTrackRect, x, y))
                {
                    JumpIndexScrollToCursor(ref _mainScroll, _mainScrollTrackRect, _mainTotalItems, _mainVisibleItems, y);
                    return true;
                }
            }

            // ── TOGGLES/VISUAL page scrollbar ────────────────────────────────────
            if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Visual)
            {
                if (!_visualScrollUpRect.IsEmpty && Contains(_visualScrollUpRect, x, y))
                {
                    _lastVisualScrollUpTick = Environment.TickCount;
                    ScrollVisualBy(-1);
                    return true;
                }
                if (!_visualScrollDownRect.IsEmpty && Contains(_visualScrollDownRect, x, y))
                {
                    _lastVisualScrollDownTick = Environment.TickCount;
                    ScrollVisualBy(+1);
                    return true;
                }
                if (!_visualScrollThumbRect.IsEmpty && Contains(_visualScrollThumbRect, x, y))
                {
                    _draggingVisualThumb = true;
                    _visualScrollDragOffsetY = y - _visualScrollThumbRect.Top;
                    return true;
                }
                if (!_visualScrollTrackRect.IsEmpty &&
                    _visualTotalItems > _visualVisibleItems &&
                    Contains(_visualScrollTrackRect, x, y))
                {
                    JumpIndexScrollToCursor(ref _visualScroll, _visualScrollTrackRect, _visualTotalItems, _visualVisibleItems, y);
                    return true;
                }
                return false;
            }

            // ── TOGGLES/TTS ALERTS page: pixel scrollbar ────────────────────────
            if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.TtsAlerts)
            {
                if (!_ttsScrollUpRect.IsEmpty && Contains(_ttsScrollUpRect, x, y))
                {
                    _lastTtsScrollUpTick = Environment.TickCount;
                    ScrollTtsAlertsBy(-TtsScrollStepPx);
                    return true;
                }

                if (!_ttsScrollDownRect.IsEmpty && Contains(_ttsScrollDownRect, x, y))
                {
                    _lastTtsScrollDownTick = Environment.TickCount;
                    ScrollTtsAlertsBy(+TtsScrollStepPx);
                    return true;
                }

                if (!_ttsScrollThumbRect.IsEmpty && Contains(_ttsScrollThumbRect, x, y))
                {
                    _draggingTtsScrollThumb = true;
                    _ttsScrollDragOffsetY = y - _ttsScrollThumbRect.Top;
                    return true;
                }

                if (!_ttsScrollTrackRect.IsEmpty && MaxTtsAlertsScroll() > 0 && Contains(_ttsScrollTrackRect, x, y))
                {
                    JumpTtsAlertsScrollToCursor(y);
                    return true;
                }

                return false;
            }

            // ── TOGGLES/MACROS page: PLUGINS-style index scrollbar ───────────────
            if (_activePage == MenuPageTab.Toggles && _activeToggleCategory == ToggleCategory.Macros)
            {
                if (!_macrosScrollUpRect.IsEmpty && Contains(_macrosScrollUpRect, x, y))
                {
                    _lastMacrosScrollUpTick = Environment.TickCount;
                    ScrollMacrosBy(-1);
                    return true;
                }

                if (!_macrosScrollDownRect.IsEmpty && Contains(_macrosScrollDownRect, x, y))
                {
                    _lastMacrosScrollDownTick = Environment.TickCount;
                    ScrollMacrosBy(+1);
                    return true;
                }

                if (!_macrosScrollThumbRect.IsEmpty && Contains(_macrosScrollThumbRect, x, y))
                {
                    _draggingMacrosThumb = true;
                    _macrosScrollDragOffsetY = y - _macrosScrollThumbRect.Top;
                    return true;
                }

                if (!_macrosScrollTrackRect.IsEmpty &&
                    _macrosTotalItems > _macrosVisibleItems &&
                    Contains(_macrosScrollTrackRect, x, y))
                {
                    JumpMacrosScrollToCursor(y);
                    return true;
                }

                return false;
            }

            // ── PLUGINS page: list scrollbar ───────────────────────────────────────
            if (_activePage != MenuPageTab.Plugins) return false;

            int max = MaxScroll(layout);

            if (Contains(layout.ScrollUp, x, y))
            {
                _lastPluginsScrollUpTick = Environment.TickCount;
                ScrollBy(-1, layout);
                return true;
            }

            if (Contains(layout.ScrollDown, x, y))
            {
                _lastPluginsScrollDownTick = Environment.TickCount;
                ScrollBy(+1, layout);
                return true;
            }

            if (max <= 0) return false;

            RectangleF thumb = GetScrollThumbRect(layout, GetActiveRowsCached().Count, VisibleRowCount(layout));

            if (!thumb.IsEmpty && Contains(thumb, x, y))
            {
                _draggingScrollThumb = true;
                _scrollDragOffsetY = y - thumb.Top;
                return true;
            }

            if (Contains(layout.ScrollTrack, x, y))
            {
                JumpScrollToCursor(layout, y);
                return true;
            }

            return false;
        }


        private void RefreshPluginCache(bool force)
        {
            try
            {
                var source = Hud.AllPlugins == null
                    ? new List<IPlugin>()
                    : Hud.AllPlugins.Where(p => p != null && !object.ReferenceEquals(p, this)).ToList();

                _plugins.Clear();
                foreach (var plugin in source.OrderBy(p => ClassifyPlugin(p.GetType().Name)).ThenBy(p => p.GetType().Name))
                {
                    var type = plugin.GetType();
                    string typeName = type.Name ?? string.Empty;
                    string fullName = type.FullName ?? typeName;
                    var row = new PluginRow
                    {
                        Plugin = plugin,
                        TypeName = typeName,
                        FullName = fullName,
                        DisplayName = CleanDisplayName(typeName),
                        Category = ClassifyPlugin(typeName + " " + fullName),
                        IsFavorite = IsFavorite(typeName) || IsFavorite(fullName),
                        HiddenFromList = IsHiddenPluginListRow(typeName, fullName),
                    };
                    _plugins.Add(row);
                }

                SetPluginFloatProperty(FindPluginByTypeName("s7o_RiftInfo"), "NearbyRpOffsetY", _riftInfoOffsetY);
                ReconcileFavoritesWithPlugins();
                ApplyPersistedPluginStates();
                ApplyDefaultPluginPerformancePolicy();
                ApplyBoundPluginStatesFromPrimary();
                ApplyMonkDashMenuSettings();
                ApplyGlobalTtsSettings();
                ApplyZBarbAutoSnapSettingsToPlugin();
                ApplyHudMenuRuntimeControlledSettings(force);
                MarkRowsDirty();
                ClampScroll();
            }
            catch { }
        }

        private ManagerTab DefaultPluginsTabForPageEntry()
        {
            return _favorites.Count > 0 ? ManagerTab.Favorites : ManagerTab.All;
        }

        private void NormalizePluginsTabForEmptyFavorites()
        {
            if (_activeTab == ManagerTab.Favorites && _favorites.Count == 0)
                _activeTab = ManagerTab.All;
        }

        private void ReconcileFavoritesWithPlugins()
        {
            foreach (var fav in _favorites)
            {
                if (fav == null || string.IsNullOrWhiteSpace(fav.TypeName)) continue;
                var row = _plugins.FirstOrDefault(p =>
                    string.Equals(p.TypeName, fav.TypeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.FullName, fav.TypeName, StringComparison.OrdinalIgnoreCase));
                if (row != null)
                {
                    row.IsFavorite = true;
                    if (string.IsNullOrWhiteSpace(fav.DisplayName)) fav.DisplayName = row.DisplayName;
                }
            }
        }

        private void MarkLayoutDirty()
        {
            _layoutDirty = true;
        }

        private void MarkRowsDirty()
        {
            _activeRowsDirty = true;
            _layoutDirty = true;
        }

        private void RequestPluginCacheRefresh()
        {
            _pluginCacheRefreshRequested = true;
        }


        private List<PluginRow> GetActiveRowsCached()
        {
            if (!_activeRowsDirty)
                return _activeRows;

            _activeRows.Clear();

            if (_activePage != MenuPageTab.Plugins)
            {
                _activeRowsDirty = false;
                return _activeRows;
            }

            if (_activeTab == ManagerTab.Favorites)
            {
                foreach (var fav in _favorites)
                {
                    if (fav == null) continue;

                    var row = _plugins.FirstOrDefault(p =>
                        string.Equals(p.TypeName, fav.TypeName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.FullName, fav.TypeName, StringComparison.OrdinalIgnoreCase));

                    if (row != null && !row.HiddenFromList && !_activeRows.Any(o =>
                        string.Equals(o.TypeName, row.TypeName, StringComparison.OrdinalIgnoreCase)))
                    {
                        _activeRows.Add(row);
                    }
                }

                _activeRowsDirty = false;
                return _activeRows;
            }

            IEnumerable<PluginRow> rows = _plugins.Where(r => r != null && !r.HiddenFromList);

            if (_activeTab != ManagerTab.All)
                rows = rows.Where(r => r.Category == _activeTab);

            foreach (var row in rows.OrderByDescending(r => r.IsFavorite).ThenBy(r => r.DisplayName))
                _activeRows.Add(row);

            _activeRowsDirty = false;
            return _activeRows;
        }


        private void ToggleFavorite(PluginRow row)
        {
            if (row == null) return;
            for (int i = _favorites.Count - 1; i >= 0; i--)
            {
                var fav = _favorites[i];
                if (fav == null) continue;
                if (string.Equals(fav.TypeName, row.TypeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fav.TypeName, row.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    _favorites.RemoveAt(i);
                    MarkRowsDirty();
                    return;
                }
            }
            _favorites.Add(new FavoriteEntry { TypeName = row.TypeName, DisplayName = row.DisplayName });
            MarkRowsDirty();
        }

        private bool IsFavorite(string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName)) return false;
            return _favorites.Any(f => f != null && string.Equals(f.TypeName, typeName, StringComparison.OrdinalIgnoreCase));
        }

        private static ManagerTab ClassifyPlugin(string raw)
        {
            string s = (raw ?? string.Empty).ToLowerInvariant();
            // Items / crafting
            if (ContainsAny(s, "salvage", "item", "inventory", "kanai", "cube", "loot", "pickit", "stash", "mystic", "enchant")) return ManagerTab.Items;
            // Rift content
            if (ContainsAny(s, "rift", "greatrift", "urshi", "gem", "pylon", "boss", "timer", "progress")) return ManagerTab.Rift;
            // Combat + world overlays (oculus, triune merged here)
            if (ContainsAny(s, "autoskill", "autocast", "skill", "snap", "zbarb", "barb", "monster", "elite", "healthbar", "buff", "cooldown", "sentry", "archon", "strafe", "oculus", "triune", "pestilence", "inarius", "rgk")) return ManagerTab.Combat;
            return ManagerTab.Other;
        }

        private static bool ContainsAny(string s, params string[] needles)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (var n in needles)
                if (!string.IsNullOrEmpty(n) && s.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        private void SeedDefaultDisabledPluginOverrides()
        {
            try
            {
                for (int i = 0; i < DefaultDisabledPluginTypeNames.Length; i++)
                {
                    string typeName = DefaultDisabledPluginTypeNames[i];
                    if (!string.IsNullOrWhiteSpace(typeName) && !_pluginEnabledOverrides.ContainsKey(typeName))
                        _pluginEnabledOverrides[typeName] = false;
                }
            }
            catch
            {
            }
        }

        private void ApplyDefaultPluginPolicyMigrationV22()
        {
            try
            {
                for (int i = 0; i < DefaultDisabledPluginTypeNames.Length; i++)
                {
                    string typeName = DefaultDisabledPluginTypeNames[i];
                    if (string.IsNullOrWhiteSpace(typeName) || typeName.StartsWith("s7o_", StringComparison.OrdinalIgnoreCase))
                        continue;

                    _pluginEnabledOverrides[typeName] = false;
                }
            }
            catch
            {
            }
        }

        private IPlugin FindPluginByTypeName(params string[] typeNames)
        {
            if (typeNames == null || typeNames.Length == 0)
                return null;

            try
            {
                foreach (var row in _plugins)
                {
                    if (row == null || row.Plugin == null)
                        continue;

                    string typeName = row.TypeName ?? string.Empty;
                    string fullName = row.FullName ?? string.Empty;
                    string displayName = row.DisplayName ?? string.Empty;

                    for (int i = 0; i < typeNames.Length; i++)
                    {
                        string wanted = typeNames[i] ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(wanted))
                            continue;

                        if (string.Equals(typeName, wanted, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fullName, wanted, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(displayName, wanted, StringComparison.OrdinalIgnoreCase) ||
                            fullName.EndsWith("." + wanted, StringComparison.OrdinalIgnoreCase) ||
                            displayName.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return row.Plugin;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private string[] GetBoundCompanionPluginTypeNames(IPlugin primary)
        {
            if (primary == null)
                return new string[0];

            string typeName = string.Empty;
            string fullName = string.Empty;

            try
            {
                typeName = primary.GetType().Name ?? string.Empty;
                fullName = primary.GetType().FullName ?? typeName;
            }
            catch
            {
            }

            if (IsPluginNameMatch(typeName, fullName, "s7o_AutoGemUpgradeMenu"))
                return new[] { "s7o_AutoGemUpgradeNavigator" };

            if (IsPluginNameMatch(typeName, fullName, "s7o_DHStrafePrimaryPlugin")
                || IsPluginNameMatch(typeName, fullName, "s7o_DHStrafe"))
            {
                return new[] { "s7o_DHStrafePrimaryCustomizer" };
            }

            if (IsPluginNameMatch(typeName, fullName, "s7o_MysticEnchantPlugin"))
                return new[] { "s7o_MysticEnchantCustomizer" };

            if (IsPluginNameMatch(typeName, fullName, "s7o_KanaiCube"))
            {
                return new[] { "s7o_KanaiCubeCustomizer" };
            }

            return new string[0];
        }

        private IEnumerable<IPlugin> FindPluginsByTypeNames(params string[] typeNames)
        {
            if (typeNames == null || typeNames.Length == 0)
                yield break;

            foreach (var row in _plugins)
            {
                if (row == null || row.Plugin == null)
                    continue;

                string typeName = row.TypeName ?? string.Empty;
                string fullName = row.FullName ?? string.Empty;
                string displayName = row.DisplayName ?? string.Empty;

                for (int i = 0; i < typeNames.Length; i++)
                {
                    string wanted = typeNames[i] ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(wanted))
                        continue;

                    if (string.Equals(typeName, wanted, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fullName, wanted, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(displayName, wanted, StringComparison.OrdinalIgnoreCase)
                        || fullName.EndsWith("." + wanted, StringComparison.OrdinalIgnoreCase)
                        || displayName.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        yield return row.Plugin;
                        break;
                    }
                }
            }
        }

        private bool TogglePluginByTypeName(string statusName, params string[] typeNames)
        {
            IPlugin plugin = FindPluginByTypeName(typeNames);

            if (plugin == null)
            {
                _status = statusName + " NOT INSTALLED";
                return false;
            }

            bool target = !SafePluginEnabled(plugin);
            if(!target&&plugin is s7o_AutoSkill)((s7o_AutoSkill)plugin).StopMacroInputs();
            SetPluginEnabledPersistentWithBoundCompanions(plugin, target);
            SetPluginAliasOverrides(target, typeNames);

            _status = statusName + (target ? " ENABLED" : " DISABLED");

            SaveSettings();
            RefreshPluginCache(true);
            ApplyGlobalTtsSettings();
            return true;
        }

        private void TryPreparePluginForDisable(IPlugin plugin)
        {
            if (plugin == null) return;

            // Banner/Pylon alert plugins own their live alert state and primarily route
            // speech through s7o_TTS_Broadcast, with native Hud.Sound only as fallback.
            // Keep generic disable preparation from invoking alert-specific force-stop
            // hooks so toggling one alert plugin cannot disturb another alert plugin.
            if (IsBannerOrPylonAlertPlugin(plugin))
                return;

            try
            {
                var method = plugin.GetType().GetMethod(
                    "ForceStopForDisable",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);

                if (method != null)
                    method.Invoke(plugin, null);
            }
            catch { }
        }

        private bool IsBannerOrPylonAlertPlugin(IPlugin plugin)
        {
            if (plugin == null)
                return false;

            string typeName = string.Empty;
            string fullName = string.Empty;

            try
            {
                typeName = plugin.GetType().Name ?? string.Empty;
                fullName = plugin.GetType().FullName ?? typeName;
            }
            catch { }

            return IsPluginNameMatch(typeName, fullName, "s7o_BannerSoundPlugin")
                || IsPluginNameMatch(typeName, fullName, "BannerSoundPlugin")
                || IsPluginNameMatch(typeName, fullName, "s7o_PylonAlerts")
                || IsPluginNameMatch(typeName, fullName, "PylonAlerts")
                || IsPluginNameMatch(typeName, fullName, "PylonAlertsPlugin")
                || IsPluginNameMatch(typeName, fullName, "OtherShrinePlugin");
        }

        private void TryResetBannerOrPylonAfterEnable(IPlugin plugin)
        {
            if (!IsBannerOrPylonAlertPlugin(plugin))
                return;

            try
            {
                var methods = plugin.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance);

                for (int i = 0; i < methods.Length; i++)
                {
                    var method = methods[i];
                    if (method == null || method.Name != "OnNewArea")
                        continue;

                    var parameters = method.GetParameters();
                    if (parameters == null || parameters.Length != 2 || parameters[0].ParameterType != typeof(bool))
                        continue;

                    method.Invoke(plugin, new object[] { true, null });
                    break;
                }
            }
            catch { }

            try
            {
                var method = plugin.GetType().GetMethod(
                    "SetGlobalTtsSettings",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new Type[] { typeof(bool), typeof(int) },
                    null);

                if (method != null)
                    method.Invoke(plugin, new object[] { _globalTtsEnabled, _globalTtsVolume });
            }
            catch { }
        }

        private void TryTogglePlugin(IPlugin plugin, bool enabled)
        {
            if (plugin == null) return;

            if (!enabled && SafePluginEnabled(plugin))
                TryPreparePluginForDisable(plugin);

            try
            {
                foreach (var m in Hud.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name == "TogglePlugin" && m.IsGenericMethodDefinition)
                    {
                        m.MakeGenericMethod(plugin.GetType()).Invoke(Hud, new object[] { enabled });
                        return;
                    }
                }
            }
            catch { }

            try { plugin.Enabled = enabled; } catch { }
        }

        private static string PluginStateKey(IPlugin plugin)
        {
            try { return plugin == null ? string.Empty : plugin.GetType().Name; }
            catch { return string.Empty; }
        }

        private void SetPluginAliasOverrides(bool enabled, params string[] typeNames)
        {
            if (typeNames == null)
                return;

            for (int i = 0; i < typeNames.Length; i++)
            {
                string name = typeNames[i];
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                _pluginEnabledOverrides[name] = enabled;
            }
        }

        private void SetPluginEnabledPersistent(IPlugin plugin, bool enabled)
        {
            if (plugin == null) return;

            string key = PluginStateKey(plugin);
            if (!string.IsNullOrWhiteSpace(key))
                _pluginEnabledOverrides[key] = enabled;

            TryTogglePlugin(plugin, enabled);

            if (enabled)
                TryResetBannerOrPylonAfterEnable(plugin);
        }

        private void SetPluginEnabledPersistentWithBoundCompanions(IPlugin primary, bool enabled)
        {
            if (primary == null)
                return;

            SetPluginEnabledPersistent(primary, enabled);

            string[] companions = GetBoundCompanionPluginTypeNames(primary);

            for (int i = 0; i < companions.Length; i++)
            {
                foreach (IPlugin companion in FindPluginsByTypeNames(companions[i]))
                {
                    if (companion == null || object.ReferenceEquals(companion, primary))
                        continue;

                    SetPluginEnabledPersistent(companion, enabled);
                }
            }
        }

        private void ApplyPersistedPluginStates()
        {
            if (_pluginEnabledOverrides.Count == 0 || _plugins == null || _plugins.Count == 0) return;
            foreach (PluginRow row in _plugins)
            {
                if (row == null || row.Plugin == null || string.IsNullOrWhiteSpace(row.TypeName)) continue;
                bool desired;
                if (!_pluginEnabledOverrides.TryGetValue(row.TypeName, out desired)) continue;
                if (SafePluginEnabled(row.Plugin) != desired)
                    TryTogglePlugin(row.Plugin, desired);
            }
        }


        private void ApplyBoundPluginStatesFromPrimary()
        {
            try
            {
                foreach (var row in _plugins)
                {
                    if (row == null || row.Plugin == null || row.HiddenFromList)
                        continue;

                    string[] companions = GetBoundCompanionPluginTypeNames(row.Plugin);
                    if (companions == null || companions.Length == 0)
                        continue;

                    bool desired = SafePluginEnabled(row.Plugin);

                    for (int i = 0; i < companions.Length; i++)
                    {
                        foreach (IPlugin companion in FindPluginsByTypeNames(companions[i]))
                        {
                            if (companion == null || object.ReferenceEquals(companion, row.Plugin))
                                continue;

                            if (SafePluginEnabled(companion) != desired)
                                SetPluginEnabledPersistent(companion, desired);
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static bool SafePluginEnabled(IPlugin plugin)
        {
            try { return plugin != null && plugin.Enabled; } catch { return false; }
        }


        private static void SetWorldDecoratorCollectionEnabled(WorldDecoratorCollection collection, bool enabled)
        {
            try
            {
                if (collection != null)
                    collection.Enabled = enabled;
            }
            catch { }
        }

        private static readonly MonsterAffix[] ImportantEliteAffixLabelTypes =
        {
            MonsterAffix.Arcane,
            MonsterAffix.Desecrator,
            MonsterAffix.Electrified,
            MonsterAffix.Frozen,
            MonsterAffix.FrozenPulse,
            MonsterAffix.Jailer,
            MonsterAffix.Juggernaut,
            MonsterAffix.Molten,
            MonsterAffix.Mortar,
            MonsterAffix.Orbiter,
            MonsterAffix.Plagued,
            MonsterAffix.Poison,
            MonsterAffix.Reflect,
            MonsterAffix.Thunderstorm,
            MonsterAffix.Waller,
        };

        private static void SetEliteAffixLabelsEnabled(EliteMonsterAffixPlugin plugin, bool enabled)
        {
            try
            {
                if (plugin == null || plugin.AffixDecorators == null)
                    return;

                for (int i = 0; i < ImportantEliteAffixLabelTypes.Length; i++)
                {
                    WorldDecoratorCollection collection;
                    if (plugin.AffixDecorators.TryGetValue(ImportantEliteAffixLabelTypes[i], out collection))
                        SetWorldDecoratorCollectionEnabled(collection, enabled);
                }

                // WeakDecorator is shared by the less dangerous/default-grey affixes.
                SetWorldDecoratorCollectionEnabled(plugin.WeakDecorator, enabled);
            }
            catch { }
        }


        private static void SetPluginBoolProperty(IPlugin plugin, string propertyName, bool value)
        {
            if (plugin == null || string.IsNullOrWhiteSpace(propertyName))
                return;

            try
            {
                var prop = plugin.GetType().GetProperty(
                    propertyName,
                    BindingFlags.Instance | BindingFlags.Public);

                if (prop == null || !prop.CanWrite || prop.PropertyType != typeof(bool))
                    return;

                prop.SetValue(plugin, value, null);
            }
            catch
            {
            }
        }

        private static void SetPluginFloatProperty(IPlugin plugin, string propertyName, float value)
        {
            if (plugin == null || string.IsNullOrWhiteSpace(propertyName))
                return;

            try
            {
                var prop = plugin.GetType().GetProperty(
                    propertyName,
                    BindingFlags.Instance | BindingFlags.Public);

                if (prop == null || !prop.CanWrite || prop.PropertyType != typeof(float))
                    return;

                prop.SetValue(plugin, value, null);
            }
            catch
            {
            }
        }
                private void ApplyMonsterVisualToggles()
        {
            bool master = _visDangerousAffixVisualsEnabled;

            try
            {
                Hud.RunOnPlugin<EliteMonsterSkillPlugin>(plugin =>
                {
                    if (plugin == null)
                        return;

                    // User-exposed controls.
                    SetWorldDecoratorCollectionEnabled(plugin.PlaguedDecorator,         master && _affixPlagued);
                    SetWorldDecoratorCollectionEnabled(plugin.ArcaneSpawnDecorator,     master && _affixArcaneSpawn);
                    SetWorldDecoratorCollectionEnabled(plugin.MoltenExplosionDecorator, master && _affixMoltenExplosion);
                    SetWorldDecoratorCollectionEnabled(plugin.DesecratorDecorator,      master && _affixDesecrator);
                    SetWorldDecoratorCollectionEnabled(plugin.ThunderstormDecorator,    master && _affixThunderstorm);
                    SetWorldDecoratorCollectionEnabled(plugin.FrozenBallDecorator,      master && _affixFrozen);
                    SetWorldDecoratorCollectionEnabled(plugin.FrozenPulseDecorator,     master && _affixFrozenPulse);
                    SetWorldDecoratorCollectionEnabled(plugin.GhomDecorator,            master && _affixGhomGas);

                    // Removed as individual toggles, but still controlled by the master row.
                    SetWorldDecoratorCollectionEnabled(plugin.ArcaneDecorator,          master);
                    SetWorldDecoratorCollectionEnabled(plugin.MoltenDecorator,          master);
                });
            }
            catch
            {
            }

            try
            {
                Hud.RunOnPlugin<ExplosiveMonsterPlugin>(plugin =>
                {
                    if (plugin == null)
                        return;

                    SetWorldDecoratorCollectionEnabled(plugin.GrotesqueDecorator, master && _explosiveGrotesque);

                    // Removed as individual toggle, but still follows the master row.
                    SetWorldDecoratorCollectionEnabled(plugin.FastMummyDecorator, master);
                });
            }
            catch
            {
            }

            try
            {
                Hud.RunOnPlugin<DangerousMonsterPlugin>(plugin =>
                {
                    if (plugin == null)
                        return;

                    SetWorldDecoratorCollectionEnabled(plugin.Decorator, master && _dangerousMonsterLabelsEnabled);
                });
            }
            catch
            {
            }

            try
            {
                Hud.RunOnPlugin<EliteMonsterAffixPlugin>(plugin =>
                {
                    if (plugin == null)
                        return;

                    SetEliteAffixLabelsEnabled(plugin, master && _eliteAffixLabelsEnabled);
                });
            }
            catch
            {
            }

            try
            {
                IPlugin dangerousOverlay = FindPluginByTypeName("s7o_DangerousSkillOverlays");
                if (dangerousOverlay != null)
                {
                    SetPluginBoolProperty(dangerousOverlay, "ShowOrbiterProjectiles", master && _affixOrbiter);
                    SetPluginBoolProperty(dangerousOverlay, "ShowOrbiterFocalPoints", master && _affixOrbiter);
                    SetPluginBoolProperty(dangerousOverlay, "ShowWallerWalls", master && _affixWaller);
                    SetPluginBoolProperty(dangerousOverlay, "ShowWormholeMines", master && _affixWormholeMines);

                    // Poison Enchanted trail/pustule overlays are intentionally not exposed in HUD Menu.
                    SetPluginBoolProperty(dangerousOverlay, "ShowPoisonEnchantedProjectiles", false);

                    SetPluginBoolProperty(dangerousOverlay, "ShowBossFallingRocks", master && _affixBossFallingRocks);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossLeapTelegraphs", master && _affixBossLeapTelegraphs);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossMeteors", master && _affixBossMeteors);
                    SetPluginBoolProperty(dangerousOverlay, "ShowEchoingNightmareMeteors", master && _affixEchoingNightmareMeteors);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossKulleHazards", master && _affixBossKulleHazards);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossBlighterHazards", master && _affixBossBlighterHazards);

                    // Keep noisy Rat King dome/proxy visuals disabled. The HUD row controls the useful rat-cloud overlay.
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossRatKingHazards", false);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossRatKingDomeHazards", false);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossRatKingRatBallHazards", master && _affixBossRatKingHazards);

                    SetPluginBoolProperty(dangerousOverlay, "ShowBossAdriaGeysers", master && _affixBossAdriaGeysers);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossButcherFire", master && _affixBossButcherFire);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossRimeHazards", master && _affixBossRimeHazards);
                    SetPluginBoolProperty(dangerousOverlay, "ShowShockTowerHazards", master && _affixShockTowerHazards);
                    SetPluginBoolProperty(dangerousOverlay, "ShowBossSandmonsterTurretHazards", master && _affixBossSandmonsterTurretHazards);
                }
            }
            catch
            {
            }
        }



        private IPlugin GetRiftFishingPlugin()
        {
            return FindPluginByTypeName("s7o_RiftFishing");
        }

        private bool InvokeRiftFishingEnableMap(IPlugin plugin, uint id, bool enabled)
        {
            try
            {
                if (plugin == null)
                    return false;

                var method = plugin.GetType().GetMethod(
                    "EnableMap",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(uint), typeof(bool) },
                    null);

                if (method == null)
                    return false;

                method.Invoke(plugin, new object[] { id, enabled });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void ApplyRiftFishingMapSettings()
        {
            if (!_riftMapSelectionHasOverride)
                return;

            IPlugin plugin = GetRiftFishingPlugin();
            if (plugin == null)
                return;

            try
            {
                for (int gi = 0; gi < RiftMapGroups.Length; gi++)
                {
                    var group = RiftMapGroups[gi];
                    if (group == null || group.Ids == null)
                        continue;

                    for (int ii = 0; ii < group.Ids.Length; ii++)
                    {
                        uint id = group.Ids[ii];
                        InvokeRiftFishingEnableMap(plugin, id, _riftEnabledMapIds.Contains(id));
                    }
                }
            }
            catch { }
        }

        private bool RiftMapGroupEnabled(RiftMapGroup group)
        {
            if (group == null || group.Ids == null || group.Ids.Length == 0)
                return false;

            for (int i = 0; i < group.Ids.Length; i++)
            {
                if (!_riftEnabledMapIds.Contains(group.Ids[i]))
                    return false;
            }

            return true;
        }

        private void SetRiftMapGroupEnabled(RiftMapGroup group, bool enabled)
        {
            if (group == null || group.Ids == null)
                return;

            _riftMapSelectionHasOverride = true;

            for (int i = 0; i < group.Ids.Length; i++)
            {
                if (enabled)
                    _riftEnabledMapIds.Add(group.Ids[i]);
                else
                    _riftEnabledMapIds.Remove(group.Ids[i]);
            }

            ApplyRiftFishingMapSettings();
            SaveSettings();
        }

        private IPlugin FindPartyInspectorPlugin()
        {
            return FindPluginByTypeName("s7o_PartyInspector");
        }

        private s7o_PartyInspector GetPartyInspectorPlugin()
        {
            return FindPartyInspectorPlugin() as s7o_PartyInspector;
        }

        private bool IsPlayerCoeOverlayEnabled()
        {
            s7o_PartyInspector plugin = GetPartyInspectorPlugin();
            return plugin != null && _visPlayerCoeEnabled &&
                plugin.ShowMovableCoELayers && SafePluginEnabled(plugin);
        }

        private void ApplyPlayerCoeSettingsToPlugin()
        {
            try
            {
                s7o_PartyInspector plugin = GetPartyInspectorPlugin();
                if (plugin == null)
                    return;

                _playerCoeOpacity = ViClampF(_playerCoeOpacity, 0.10f, 1.00f);
                _playerCoeSizeMultiplier = ViClampF(_playerCoeSizeMultiplier, 0.20f, 1.50f);

                if (_visPlayerCoeEnabled && !SafePluginEnabled(plugin))
                    SetPluginEnabledPersistent(plugin, true);

                plugin.ShowMovableCoELayers = _visPlayerCoeEnabled;
                plugin.MovableCoEHotkey = _playerCoeHotkey;
                plugin.MovableCoEElementHotkey = _playerCoeElementHotkey;
                plugin.MovableCoEOpacity = _playerCoeOpacity;
                plugin.MovableCoESizeMultiplier = _playerCoeSizeMultiplier;
            }
            catch
            {
            }
        }

        private bool IsPartyInspectorEnabled()
        {
            IPlugin plugin = FindPartyInspectorPlugin();
            return plugin != null && SafePluginEnabled(plugin);
        }

        private void ApplyPartyInspectorHotkeyToPlugin()
        {
            try
            {
                IPlugin plugin = FindPartyInspectorPlugin();
                if (plugin == null || Hud == null || Hud.Input == null)
                    return;

                Type type = plugin.GetType();
                IKeyEvent keyEvent = Hud.Input.CreateKeyEvent(true, _partyInspectorHotkey, false, false, false);

                PropertyInfo prop = type.GetProperty(
                    "ToggleKeyEvent",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (prop != null && prop.CanWrite && typeof(IKeyEvent).IsAssignableFrom(prop.PropertyType))
                {
                    prop.SetValue(plugin, keyEvent, null);
                    return;
                }

                FieldInfo field = type.GetField(
                    "ToggleKeyEvent",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (field != null && typeof(IKeyEvent).IsAssignableFrom(field.FieldType))
                    field.SetValue(plugin, keyEvent);
            }
            catch
            {
            }
        }

        private s7o_EliteHealthBars GetEliteHealthBarsPlugin()
        {
            return FindPluginByTypeName("s7o_EliteHealthBars") as s7o_EliteHealthBars;
        }

        private bool IsEliteHealthBarsFeatureEnabled()
        {
            s7o_EliteHealthBars plugin = GetEliteHealthBarsPlugin();
            return plugin != null && _visEliteHpBarsEnabled &&
                plugin.ShowEliteHealthBars && SafePluginEnabled(plugin);
        }

        private bool IsEliteGroundCirclesFeatureEnabled()
        {
            s7o_EliteHealthBars plugin = GetEliteHealthBarsPlugin();
            return plugin != null && _visEliteGroundCirclesEnabled &&
                plugin.ShowEliteGroundCircles && SafePluginEnabled(plugin);
        }

        private void ApplyEliteHealthBarsSettingsToPlugin()
        {
            try
            {
                s7o_EliteHealthBars plugin = GetEliteHealthBarsPlugin();
                if (plugin == null)
                    return;

                bool rendererNeeded = _visEliteHpBarsEnabled ||
                    _visEliteGroundCirclesEnabled;
                if (SafePluginEnabled(plugin) != rendererNeeded)
                    SetPluginEnabledPersistent(plugin, rendererNeeded);

                plugin.ShowEliteHealthBars = _visEliteHpBarsEnabled;
                plugin.BarWidth = _eliteHpBarWidth;
                plugin.BarHeight = _eliteHpBarHeight;
                plugin.ShowEliteGroundCircles = _visEliteGroundCirclesEnabled;
                plugin.EliteGroundCircleThickness = _eliteGroundCircleThickness;
            }
            catch
            {
            }
        }

        private IPlugin GetSimHpBarsPlugin()
        {
            return FindPluginByTypeName("s7o_Simulacrum_HP_Bars");
        }

        private bool IsSimHpBarsFeatureEnabled()
        {
            IPlugin plugin = GetSimHpBarsPlugin();
            return plugin != null && _visSimHpBarsEnabled && SafePluginEnabled(plugin);
        }

        private void ApplySimHpBarsSettingsToPlugin()
        {
            try
            {
                IPlugin plugin = GetSimHpBarsPlugin();
                if (plugin == null)
                    return;

                if (SafePluginEnabled(plugin) != _visSimHpBarsEnabled)
                    SetPluginEnabledPersistent(plugin, _visSimHpBarsEnabled);

                SetPluginBoolProperty(plugin, "ShowOwnSimulacrums", _simHpShowOwn);
                SetPluginBoolProperty(plugin, "ShowOtherSimulacrums", _simHpShowOther);
                SetPluginFloatProperty(plugin, "OwnWidthScale", _simHpOwnWidthScale);
                SetPluginFloatProperty(plugin, "OwnHeightScale", _simHpOwnHeightScale);
                SetPluginFloatProperty(plugin, "OtherWidthScale", _simHpOtherWidthScale);
                SetPluginFloatProperty(plugin, "OtherHeightScale", _simHpOtherHeightScale);
            }
            catch
            {
            }
        }

        private s7o_TipsHelper GetTipsHelperPlugin()
        {
            _tipsHelperPlugin = FindPluginByTypeName("s7o_TipsHelper") as s7o_TipsHelper;
            return _tipsHelperPlugin;
        }

        private void ApplyTipsHelperSettingsToPlugin()
        {
            try
            {
                var tips = GetTipsHelperPlugin();
                if (tips == null)
                    return;

                Color primalText = GetVisualPickerColorToned(_tipsPrimalTextColorIdx, _tipsPrimalTextTone);
                Color ancientText = GetVisualPickerColorToned(_tipsAncientTextColorIdx, _tipsAncientTextTone);
                Color p1 = GetVisualPickerColorToned(_tipsPlayer1ColorIdx, _tipsPlayer1Tone);
                Color p2 = GetVisualPickerColorToned(_tipsPlayer2ColorIdx, _tipsPlayer2Tone);
                Color p3 = GetVisualPickerColorToned(_tipsPlayer3ColorIdx, _tipsPlayer3Tone);
                Color p4 = GetVisualPickerColorToned(_tipsPlayer4ColorIdx, _tipsPlayer4Tone);

                tips.VisualHelpersEnabled = _visTipsHelperEnabled;
                tips.ShowUnscathedMonsters = _tipsUnscathedEnabled;

                tips.ShowPrimalItems = _tipsPrimalEnabled;
                tips.ShowPrimalItemArrows = _tipsPrimalArrows;
                tips.ShowPrimalItemAlertText = _tipsPrimalText;
                tips.PrimalTextColorR = primalText.R;
                tips.PrimalTextColorG = primalText.G;
                tips.PrimalTextColorB = primalText.B;
                tips.PrimalAlertTextSize = _tipsPrimalTextSize;
                tips.PrimalAlertTextHoldMs = ViClamp(_tipsPrimalDurationSec, 0, 10) * 1000;

                tips.ShowAncientItems = _tipsAncientEnabled;
                tips.ShowAncientItemArrows = _tipsAncientArrows;
                tips.ShowAncientItemAlertText = _tipsAncientText;
                tips.AncientTextColorR = ancientText.R;
                tips.AncientTextColorG = ancientText.G;
                tips.AncientTextColorB = ancientText.B;
                tips.AncientAlertTextSize = _tipsAncientTextSize;
                tips.AncientAlertTextHoldMs = ViClamp(_tipsAncientDurationSec, 0, 10) * 1000;

                tips.ShowItemScreenEdgeArrows = _tipsPrimalArrows || _tipsAncientArrows;
                tips.ShowItemAlertDirectionArrow = _tipsPrimalArrows || _tipsAncientArrows;
                tips.ShowItemAlertText = _tipsPrimalText || _tipsAncientText;

                tips.ShowHealthGlobeDots = _tipsHealthGlobes;
                tips.ShowRiftProgressOrbDots = _tipsProgressOrbs;
                tips.ShowBloodIsPowerTracker = _tipsBloodIsPowerTracker;
                tips.HealthGlobeDotRadius = _tipsHealthDotSize;
                tips.RiftOrbDotRadius = _tipsProgressDotSize;

                tips.ShowPlayerMarkers = _tipsPlayerMarkers;
                tips.EnablePlayerMarkerHotkey = _tipsPlayerMarkers;
                tips.SetPlayerMarkerHotkey(_tipsPlayerMarkerHotkey);
                tips.Player1ColorR = p1.R; tips.Player1ColorG = p1.G; tips.Player1ColorB = p1.B;
                tips.Player2ColorR = p2.R; tips.Player2ColorG = p2.G; tips.Player2ColorB = p2.B;
                tips.Player3ColorR = p3.R; tips.Player3ColorG = p3.G; tips.Player3ColorB = p3.B;
                tips.Player4ColorR = p4.R; tips.Player4ColorG = p4.G; tips.Player4ColorB = p4.B;

                tips.PlayerCircleScreenRadiusX = _tipsPlayerGroundSize;
                tips.PlayerCircleScreenRadiusY = Math.Max(4.0f, _tipsPlayerGroundSize * 0.283f);
                tips.PlayerMinimapDotRadius = _tipsPlayerMinimapDotSize;

                Color valley = GetVisualPickerColorToned(_visValleyOfDeathColorIdx, _visValleyOfDeathTone);
                tips.ShowValleyOfDeathCircle = _visValleyOfDeathEnabled;
                tips.ValleyOfDeathColorR = valley.R;
                tips.ValleyOfDeathColorG = valley.G;
                tips.ValleyOfDeathColorB = valley.B;
                tips.ValleyOfDeathLineThickness = _visValleyOfDeathThickness;
                tips.ValleyOfDeathRadiusYards = VisualValleyOfDeathYards;
                tips.ValleyOfDeathTimerSeconds = VisualValleyOfDeathSeconds;
            }
            catch
            {
            }
        }

        private void ApplyMinimapCursorSettingsToPlugin()
        {
            try
            {
                MapCursor plugin = FindPluginByTypeName("MapCursor") as MapCursor;
                if (plugin == null)
                    return;

                bool enabled = _visTipsHelperEnabled && _visMinimapCursorEnabled;
                if (SafePluginEnabled(plugin) != enabled)
                    SetPluginEnabledPersistent(plugin, enabled);

                // Preserve the original proportions and pure-white default. Brushes
                // are cached by style; no new drawing or projection work is needed.
                plugin.PlusRadius = 10.0f * _visMapCursorSize;
                plugin.CircleRadius = 5.0f * _visMapCursorSize;
                Color color = _visMapCursorColorIdx == 6 ? Color.White : GetVisualPickerColorToned(_visMapCursorColorIdx, 5);
                plugin.Brush = GetVisualBrush(255, color.R, color.G, color.B, _visMapCursorThickness);
                plugin.ShadowBrush = GetVisualBrush(230, 0, 0, 0, _visMapCursorThickness + 2.0f);
            }
            catch
            {
            }
        }

        private void DrawNativeSkillCooldowns()
        {
            if (_fSkillCooldown == null || Hud == null || Hud.Game == null || Hud.Game.Me == null || Hud.Render == null)
                return;
            if (Hud.Render.UiHidden)
                return;
            if (Hud.Game.MapMode == MapMode.WaypointMap || Hud.Game.MapMode == MapMode.ActMap || Hud.Game.MapMode == MapMode.Map)
                return;

            // If the user explicitly re-enables either stock painter from HUD_MENU, do not
            // double-draw that cooldown. The s7o defaults keep both stock painters disabled.
            bool stockSkillBarEnabled = _originalSkillBarPlugin != null && _originalSkillBarPlugin.Enabled;
            bool stockPotionEnabled = _originalPotionSkillPlugin != null && _originalPotionSkillPlugin.Enabled;

            if (!stockSkillBarEnabled)
            {
                var skills = Hud.Game.Me.Powers != null ? Hud.Game.Me.Powers.CurrentSkills : null;
                if (skills != null)
                {
                    IUiElement uiSkill1 = null;

                    foreach (var skill in skills)
                    {
                        if (skill == null || !skill.IsOnCooldown)
                            continue;

                        if (uiSkill1 == null)
                            uiSkill1 = Hud.Render.GetPlayerSkillUiElement(ActionKey.Skill1);

                        var ui = Hud.Render.GetPlayerSkillUiElement(skill.Key);
                        if (ui == null || uiSkill1 == null)
                            continue;

                        var rect = new RectangleF(
                            (float)Math.Round(ui.Rectangle.X) + 0.5f,
                            (float)Math.Round(uiSkill1.Rectangle.Y) + 0.5f,
                            (float)Math.Round(ui.Rectangle.Width),
                            (float)Math.Round(uiSkill1.Rectangle.Height));

                        DrawNativeCooldownForSkill(skill, rect);
                    }
                }
            }

            if (!stockPotionEnabled && Hud.Game.Me.Powers != null)
            {
                var potion = Hud.Game.Me.Powers.HealthPotionSkill;
                if (potion != null && potion.IsOnCooldown)
                {
                    var ui = Hud.Render.GetPlayerSkillUiElement(ActionKey.Heal);
                    if (ui != null)
                    {
                        var rect = new RectangleF(
                            (float)Math.Round(ui.Rectangle.X) + 0.5f,
                            (float)Math.Round(ui.Rectangle.Y) + 0.5f,
                            (float)Math.Round(ui.Rectangle.Width),
                            (float)Math.Round(ui.Rectangle.Height));

                        DrawNativeCooldownForSkill(potion, rect);
                    }
                }
            }
        }

        private void DrawNativeCooldownForSkill(IPlayerSkill skill, RectangleF rect)
        {
            if (skill == null || !skill.IsOnCooldown || rect.Width <= 0.0f || rect.Height <= 0.0f)
                return;

            double remainingSeconds = (skill.CooldownFinishTick - Hud.Game.CurrentGameTick) / 60.0d;
            string text = remainingSeconds > 1.0d
                ? remainingSeconds.ToString("F0", CultureInfo.InvariantCulture)
                : remainingSeconds.ToString("F1", CultureInfo.InvariantCulture);

            var layout = _fSkillCooldown.GetTextLayout(text);
            float x = rect.X + ((rect.Width - (float)Math.Ceiling(layout.Metrics.Width)) * 0.5f);
            float y = rect.Y + ((rect.Height - layout.Metrics.Height) * 0.5f);
            _fSkillCooldown.DrawText(layout, x, y);
        }

        private void ApplyDefaultPluginPerformancePolicy()
        {
            try
            {
                // Safety for users who explicitly re-enable either stock painter: keep it
                // cooldown-only rather than restoring the expensive DPS/tooltip branch.
                Hud.RunOnPlugin<OriginalSkillBarPlugin>(plugin =>
                {
                    _originalSkillBarPlugin = plugin;
                    if (plugin != null && plugin.SkillPainter != null)
                    {
                        plugin.SkillPainter.EnableSkillDpsBar = false;
                        plugin.SkillPainter.EnableDetailedDpsHint = false;
                    }
                });

                Hud.RunOnPlugin<OriginalHealthPotionSkillPlugin>(plugin =>
                {
                    _originalPotionSkillPlugin = plugin;
                    if (plugin != null && plugin.SkillPainter != null)
                    {
                        plugin.SkillPainter.EnableSkillDpsBar = false;
                        plugin.SkillPainter.EnableDetailedDpsHint = false;
                    }
                });

                // s7o_RiftInfo already provides a richer nearby-RP breakdown. Keep the
                // stock progression-colored monster dots, but remove RiftPlugin's second
                // AliveMonsters traversal for the simple "progression within 40 yd" label.
                Hud.RunOnPlugin<RiftPlugin>(plugin =>
                {
                    if (plugin != null)
                        plugin.NearMonsterProgressionEnabled = false;
                });

                // Keep only the useful XP/hour label. The first stock label owns the
                // expandable current-paragon/time-to-level calculator.
                Hud.RunOnPlugin<TopExperienceStatistics>(plugin =>
                {
                    if (plugin == null || plugin.LabelList == null || plugin.LabelList.LabelDecorators == null)
                        return;

                    var labels = plugin.LabelList.LabelDecorators;
                    if (labels.Count > 1)
                    {
                        var xpPerHour = labels[labels.Count - 1];
                        labels.Clear();
                        labels.Add(xpPerHour);
                    }
                });
            }
            catch
            {
            }
        }

        private void ApplyHudMenuRuntimeControlledSettings(bool force)
        {
            ApplyWaveOfLightAssistSettings();
            ApplyMonsterVisualToggles();
            ApplyRiftFishingMapSettings();
            ApplyPlayerCoeSettingsToPlugin();
            ApplyPartyInspectorHotkeyToPlugin();
            ApplyTipsHelperSettingsToPlugin();
            ApplyMinimapCursorSettingsToPlugin();
            ApplyEliteHealthBarsSettingsToPlugin();
            ApplySimHpBarsSettingsToPlugin();
            ApplyAutoLootSettingsToPlugin();
            ApplyInventoryDropSettingsToPlugin();
            ApplyPestilenceRgkSettingsToPlugin();
            ApplyInariusRgkSettingsToPlugin();
        }


        private void TryCloseTurboHud()
        {
            try
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(120);
                    try { Application.Exit(); } catch { }
                    try { Environment.Exit(0); } catch { }
                    try { Process.GetCurrentProcess().Kill(); } catch { }
                });
            }
            catch
            {
                try { Process.GetCurrentProcess().Kill(); } catch { }
            }
        }

        private MenuLayout GetLayout()
        {
            if (_layoutDirty)
                return BuildLayout();

            // Resizing and native HUD visibility can change between menu layout rebuilds.
            _layout.Dot = CurrentMenuButtonRect();
            return _layout;
        }

        private RectangleF CurrentMenuButtonRect()
        {
            float closedSize = ViClampF(_menuButtonClosedSize, 18f, 60f);
            float openSize = ViClampF(_menuButtonOpenSize, 18f, 70f);
            var viewport = Hud?.Window?.Size ?? new SizeF(DefaultDotBaseW, DefaultDotBaseH);
            RectangleF orb = RectangleF.Empty;
            if (_dotAuto && _menuResourceOrb != null)
            {
                try { if (_menuResourceOrb.Visible) orb = _menuResourceOrb.Rectangle; }
                catch { }
            }

            return ResolveMenuButtonRect(viewport, orb, _dotRect, _dotAuto,
                _visible ? openSize : closedSize, Math.Max(closedSize, openSize));
        }

        private static RectangleF ResolveMenuButtonRect(SizeF viewport, RectangleF orb, RectangleF saved,
            bool automatic, float size, float maxSize)
        {
            const float margin = 2f;
            float viewportLimit = Math.Min(viewport.Width, viewport.Height) - margin * 2f;
            if (viewportLimit <= 0f)
                return RectangleF.Empty;

            size = Math.Min(size, viewportLimit);
            float radius = Math.Min(maxSize, viewportLimit) * 0.5f;
            float x = saved.Left + saved.Width * 0.5f;
            float y = saved.Top + saved.Height * 0.5f;
            if (automatic)
            {
                bool validOrb = orb.Width > 0f && orb.Height > 0f && orb.Left >= viewport.Width * 0.5f &&
                    orb.Right <= viewport.Width && orb.Bottom >= viewport.Height * 0.75f && orb.Top < viewport.Height;
                x = validOrb ? orb.Right + Math.Max(4f, viewport.Height * 0.008f) + radius
                    : viewport.Width * 0.5f + viewport.Height * 0.5f;
                y = viewport.Height - radius - margin;
            }

            x = ViClampF(x, radius + margin, viewport.Width - radius - margin);
            y = ViClampF(y, radius + margin, viewport.Height - radius - margin);
            return new RectangleF(x - size * 0.5f, y - size * 0.5f, size, size);
        }

        private MenuLayout BuildLayout()
        {
            ClampRectsToScreen();

            var l = _layout;
            l.PageTabRects.Clear();
            l.TabRects.Clear();

            l.Dot = CurrentMenuButtonRect();
            l.Window = _windowRect;

            l.Title = new RectangleF(
                _windowRect.Left + 6f,
                _windowRect.Top + 6f,
                _windowRect.Width - 12f,
                34f);

            l.HideButton = new RectangleF(
                _windowRect.Right - 72f,
                _windowRect.Top + 12f,
                58f,
                20f);

            l.CloseHudButton = new RectangleF(
                l.HideButton.Left - 8f - 106f,
                _windowRect.Top + 12f,
                106f,
                20f);

            l.DebugButton = RectangleF.Empty;

            l.MoveButton = new RectangleF(
                l.CloseHudButton.Left - 8f - 80f,
                _windowRect.Top + 12f,
                80f,
                20f);

            l.DotButton = RectangleF.Empty;

            l.HotkeyButton = new RectangleF(
                l.MoveButton.Left - 8f - 78f,
                _windowRect.Top + 12f,
                78f,
                20f);

            l.HotkeyLabel = new RectangleF(
                l.HotkeyButton.Left - 66f,
                _windowRect.Top + 12f,
                62f,
                20f);

            l.PageTabBand = new RectangleF(
                _windowRect.Left + 18f,
                _windowRect.Top + 50f,
                _windowRect.Width - 36f,
                28f);

            float pageX = l.PageTabBand.Left;
            float pageY = l.PageTabBand.Top;
            float pageW = 108f;
            float pageGap = 8f;

            // Four fixed top-level pages.
            foreach (MenuPageTab page in MenuPageOrder)
            {
                l.PageTabRects[page] = new RectangleF(pageX, pageY, pageW, 24f);
                pageX += pageW + pageGap;
            }

            l.MenuCursorIcon = new RectangleF(l.PageTabBand.Right - 16f,l.PageTabBand.Top + 3f,16f,18f);
            l.MenuCursorCheck = new RectangleF(l.MenuCursorIcon.Left - 16f,l.PageTabBand.Top + 6f,12f,12f);
            l.HoverTipsCheck = new RectangleF(l.MenuCursorCheck.Left - 136f,l.PageTabBand.Top + 6f,12f,12f);
            l.HoverTipsLabel = new RectangleF(l.HoverTipsCheck.Right + 6f,l.PageTabBand.Top + 3f,112f,18f);

            float statusY = l.PageTabBand.Bottom + 5f;
            l.StatusBar = new RectangleF(
                _windowRect.Left + 18f,
                statusY,
                _windowRect.Width - 36f,
                24f);

            l.TopControlBar = new RectangleF(
                _windowRect.Left + 18f,
                l.StatusBar.Bottom + 5f,
                _windowRect.Width - 36f,
                30f);

            float paneTop = l.TopControlBar.Bottom + 8f;
            float paneHeight = Math.Max(120f, _windowRect.Bottom - paneTop - 20f);

            l.ContentPane = new RectangleF(
                _windowRect.Left + 14f,
                paneTop,
                _windowRect.Width - 28f,
                paneHeight);

            l.LeftPane = new RectangleF(
                _windowRect.Left + 14f,
                paneTop,
                164f,
                paneHeight);

            l.MainPane = new RectangleF(
                _windowRect.Left + 188f,
                paneTop,
                _windowRect.Width - 202f,
                paneHeight);

            l.ListRect = new RectangleF(
                l.MainPane.Left + 10f,
                l.MainPane.Top + 46f,
                l.MainPane.Width - 20f,
                l.MainPane.Height - 92f);

            l.ScrollUp = new RectangleF(
                l.ListRect.Right - 18f,
                l.ListRect.Top,
                16f,
                18f);

            l.ScrollDown = new RectangleF(
                l.ListRect.Right - 18f,
                l.ListRect.Bottom - 18f,
                16f,
                18f);

            l.ScrollTrack = new RectangleF(
                l.ScrollUp.Left,
                l.ScrollUp.Bottom + 2f,
                l.ScrollUp.Width,
                Math.Max(8f, l.ScrollDown.Top - l.ScrollUp.Bottom - 4f));

            if (_activePage == MenuPageTab.Plugins)
            {
                int total = GetActiveRowsCached().Count;
                int visible = VisibleRowCount(l);
                l.ScrollThumb = GetScrollThumbRect(l, total, visible);
            }
            else
            {
                l.ScrollThumb = RectangleF.Empty;
            }

            if (_activePage == MenuPageTab.Plugins)
            {
                l.Footer = new RectangleF(
                    l.MainPane.Left + 10f,
                    l.MainPane.Bottom - 36f,
                    l.MainPane.Width - 20f,
                    26f);
            }
            else
            {
                l.Footer = new RectangleF(
                    l.ContentPane.Left + 10f,
                    l.ContentPane.Bottom - 36f,
                    l.ContentPane.Width - 20f,
                    26f);
            }

            float y = l.LeftPane.Top + 14f;
            foreach (ManagerTab tab in Enum.GetValues(typeof(ManagerTab)))
            {
                l.TabRects[tab] = new RectangleF(
                    l.LeftPane.Left + 10f,
                    y,
                    l.LeftPane.Width - 20f,
                    30f);

                y += 36f;
            }

            // Content-pane scrollbar (right edge of ContentPane, for MAIN and TOGGLES)
            {
                float csW = 20f;
                float csLeft = l.ContentPane.Right - csW;

                l.ContentScrollUp = new RectangleF(csLeft, l.ContentPane.Top + 4f, csW - 2f, 22f);
                l.ContentScrollDown = new RectangleF(csLeft, l.ContentPane.Bottom - 26f, csW - 2f, 22f);
                l.ContentScrollTrack = new RectangleF(
                    csLeft,
                    l.ContentScrollUp.Bottom + 2f,
                    csW - 2f,
                    Math.Max(8f, l.ContentScrollDown.Top - l.ContentScrollUp.Bottom - 4f));
            }

            _layoutDirty = false;
            return l;
        }

        private int VisibleRowCount(MenuLayout layout)
        {
            if (layout == null) return 1;
            return Math.Max(1, (int)Math.Floor((layout.ListRect.Height - 8f) / 34f));
        }

        private void ClampScroll()
        {
            var layout = GetLayout();
            ClampScroll(layout, GetActiveRowsCached().Count);
        }

        private void ClampScroll(MenuLayout layout, int rowCount)
        {
            _scroll = ClampIndexScrollValue(_scroll, rowCount, VisibleRowCount(layout));
        }

        private int MaxScroll(MenuLayout layout)
        {
            if (_activePage != MenuPageTab.Plugins) return 0;
            if (layout == null) layout = GetLayout();

            int total = GetActiveRowsCached().Count;
            int visible = VisibleRowCount(layout);

            return Math.Max(0, total - visible);
        }

        private void ScrollBy(int delta, MenuLayout layout)
        {
            if (layout == null) layout = GetLayout();

            int max = MaxScroll(layout);
            int old = _scroll;
            _scroll = Math.Max(0, Math.Min(max, _scroll + delta));
            if (_scroll != old)
                MarkLayoutDirty();
        }

        private RectangleF GetScrollThumbRect(MenuLayout layout, int total, int visible)
        {
            return layout == null
                ? RectangleF.Empty
                : GetIndexScrollThumbRect(layout.ScrollTrack, total, visible, _scroll);
        }

        private void JumpScrollToCursor(MenuLayout layout, float cursorY)
        {
            if (layout == null) layout = GetLayout();
            JumpIndexScrollToCursor(ref _scroll, layout.ScrollTrack, GetActiveRowsCached().Count, VisibleRowCount(layout), cursorY);
        }

        private void DragScrollThumbToCursor(MenuLayout layout, float cursorY)
        {
            if (layout == null) layout = GetLayout();

            int total = GetActiveRowsCached().Count;
            int visible = VisibleRowCount(layout);
            if (MaxIndexScroll(total, visible) <= 0)
            {
                if (_scroll != 0)
                {
                    _scroll = 0;
                    MarkLayoutDirty();
                }
                return;
            }

            DragIndexScrollThumbToCursor(ref _scroll, layout.ScrollTrack, total, visible, cursorY, _scrollDragOffsetY);
        }

        private static float Clamp01(float value)
        {
            if (value < 0f) return 0f;
            if (value > 1f) return 1f;
            return value;
        }

        private static int MaxIndexScroll(int total, int visible)
        {
            return Math.Max(0, total - Math.Max(0, visible));
        }

        private static int ClampIndexScrollValue(int value, int total, int visible)
        {
            return Math.Max(0, Math.Min(MaxIndexScroll(total, visible), value));
        }

        private void ScrollIndexBy(ref int value, int delta, int total, int visible)
        {
            int old = value;
            value = ClampIndexScrollValue(value + delta, total, visible);
            if (value != old)
                MarkLayoutDirty();
        }

        private static RectangleF GetIndexScrollThumbRect(RectangleF track, int total, int visible, int scroll)
        {
            if (total <= visible || visible <= 0 || track.Height <= 0f)
                return RectangleF.Empty;

            float trackH = Math.Max(8f, track.Height);
            float thumbH = Math.Max(18f, trackH * (visible / (float)Math.Max(visible, total)));
            float maxScroll = Math.Max(1f, total - visible);
            float thumbY = track.Top + (trackH - thumbH) * (ClampIndexScrollValue(scroll, total, visible) / maxScroll);

            return new RectangleF(track.Left + 2f, thumbY, Math.Max(4f, track.Width - 4f), thumbH);
        }

        private void JumpIndexScrollToCursor(ref int value, RectangleF track, int total, int visible, float cursorY)
        {
            int max = MaxIndexScroll(total, visible);
            if (max <= 0)
            {
                if (value != 0)
                {
                    value = 0;
                    MarkLayoutDirty();
                }
                return;
            }

            RectangleF thumb = GetIndexScrollThumbRect(track, total, visible, value);
            float thumbH = thumb.IsEmpty ? 18f : thumb.Height;
            float travel = Math.Max(1f, track.Height - thumbH);
            float ratio = Clamp01((cursorY - thumbH * 0.5f - track.Top) / travel);

            int old = value;
            value = ClampIndexScrollValue((int)Math.Round(ratio * max), total, visible);
            if (value != old)
                MarkLayoutDirty();
        }

        private void DragIndexScrollThumbToCursor(ref int value, RectangleF track, int total, int visible, float cursorY, float dragOffsetY)
        {
            int max = MaxIndexScroll(total, visible);
            if (max <= 0 || track.Height <= 0f)
                return;

            RectangleF thumb = GetIndexScrollThumbRect(track, total, visible, value);
            float thumbH = thumb.IsEmpty ? 18f : thumb.Height;
            float travel = Math.Max(1f, track.Height - thumbH);
            float ratio = Clamp01((cursorY - dragOffsetY - track.Top) / travel);

            int old = value;
            value = ClampIndexScrollValue((int)Math.Round(ratio * max), total, visible);
            if (value != old)
                MarkLayoutDirty();
        }


        private int GetTtsAlertsViewportHeightEstimate()
        {
            return Math.Max(1, _ttsAlertsViewportHeightPx);
        }

        private int MaxTtsAlertsScroll()
        {
            int viewport = GetTtsAlertsViewportHeightEstimate();
            return Math.Max(0, _ttsAlertsContentHeightPx - viewport);
        }

        private int MaxTtsAlertsScrollForContentHeight(int contentHeightPx)
        {
            int viewport = GetTtsAlertsViewportHeightEstimate();
            return Math.Max(0, contentHeightPx - viewport);
        }

        private void ClampTtsAlertsScroll()
        {
            int max = MaxTtsAlertsScroll();
            if (_ttsAlertsScrollPx < 0) _ttsAlertsScrollPx = 0;
            if (_ttsAlertsScrollPx > max) _ttsAlertsScrollPx = max;
        }

        private void ClampTtsAlertsScrollForContentHeight(int contentHeightPx)
        {
            int max = MaxTtsAlertsScrollForContentHeight(contentHeightPx);

            if (_ttsAlertsScrollPx < 0)
                _ttsAlertsScrollPx = 0;

            if (_ttsAlertsScrollPx > max)
                _ttsAlertsScrollPx = max;
        }

        private void ScrollTtsAlertsBy(int deltaPx)
        {
            int old = _ttsAlertsScrollPx;
            _ttsAlertsScrollPx += deltaPx;
            ClampTtsAlertsScroll();
            if (_ttsAlertsScrollPx != old)
                MarkLayoutDirty();
        }

        private RectangleF GetTtsAlertsScrollThumbRect(RectangleF track)
        {
            int max = MaxTtsAlertsScroll();
            if (max <= 0 || track.Width <= 0f || track.Height <= 0f)
                return RectangleF.Empty;

            float trackH = Math.Max(8f, track.Height);
            float viewport = Math.Max(1f, GetTtsAlertsViewportHeightEstimate());
            float total = Math.Max(viewport, _ttsAlertsContentHeightPx);
            float thumbH = Math.Max(18f, trackH * (viewport / total));
            float thumbY = track.Top + (trackH - thumbH) * (_ttsAlertsScrollPx / (float)Math.Max(1, max));

            return new RectangleF(track.Left + 2f, thumbY, Math.Max(4f, track.Width - 4f), thumbH);
        }

        private void JumpTtsAlertsScrollToCursor(float cursorY)
        {
            int max = MaxTtsAlertsScroll();
            if (max <= 0)
            {
                if (_ttsAlertsScrollPx != 0)
                {
                    _ttsAlertsScrollPx = 0;
                    MarkLayoutDirty();
                }
                return;
            }

            RectangleF thumb = GetTtsAlertsScrollThumbRect(_ttsScrollTrackRect);
            float thumbH = thumb.IsEmpty ? 18f : thumb.Height;
            float travel = Math.Max(1f, _ttsScrollTrackRect.Height - thumbH);
            float ratio = Clamp01((cursorY - _ttsScrollTrackRect.Top - thumbH * 0.5f) / travel);
            int old = _ttsAlertsScrollPx;
            _ttsAlertsScrollPx = Math.Max(0, Math.Min(max, (int)Math.Round(ratio * max)));
            if (_ttsAlertsScrollPx != old)
                MarkLayoutDirty();
        }

        private void DragTtsAlertsScrollThumbToCursor(float cursorY)
        {
            int max = MaxTtsAlertsScroll();
            if (max <= 0)
            {
                if (_ttsAlertsScrollPx != 0)
                {
                    _ttsAlertsScrollPx = 0;
                    MarkLayoutDirty();
                }
                return;
            }

            RectangleF thumb = GetTtsAlertsScrollThumbRect(_ttsScrollTrackRect);
            float thumbH = thumb.IsEmpty ? 18f : thumb.Height;
            float travel = Math.Max(1f, _ttsScrollTrackRect.Height - thumbH);
            float targetTop = cursorY - _ttsScrollDragOffsetY;
            float ratio = Clamp01((targetTop - _ttsScrollTrackRect.Top) / travel);
            int old = _ttsAlertsScrollPx;
            _ttsAlertsScrollPx = Math.Max(0, Math.Min(max, (int)Math.Round(ratio * max)));
            if (_ttsAlertsScrollPx != old)
                MarkLayoutDirty();
        }

        private bool AutoScrollTtsRectIntoView(RectangleF targetR, RectangleF viewport, int anticipatedContentHeightPx)
        {
            bool changed = false;

            if (targetR.Bottom > viewport.Bottom)
            {
                _ttsAlertsScrollPx += (int)Math.Ceiling(targetR.Bottom - viewport.Bottom + 8f);
                changed = true;
            }

            if (targetR.Top < viewport.Top)
            {
                _ttsAlertsScrollPx -= (int)Math.Ceiling(viewport.Top - targetR.Top + 8f);
                changed = true;
            }

            if (changed)
            {
                ClampTtsAlertsScrollForContentHeight(anticipatedContentHeightPx);
                MarkLayoutDirty();
            }

            return changed;
        }

        private void DrawTtsAlertsScrollbar(RectangleF detail, RectangleF viewport)
        {
            const float sbW = 18f;
            const float btnH = 20f;

            float left = detail.Right - sbW - 2f;
            _ttsScrollUpRect = RectangleF.Empty;
            _ttsScrollDownRect = RectangleF.Empty;
            _ttsScrollTrackRect = RectangleF.Empty;
            _ttsScrollThumbRect = RectangleF.Empty;

            if (_ttsAlertsContentHeightPx <= viewport.Height + 1f)
            {
                _draggingTtsScrollThumb = false;
                _ttsAlertsScrollPx = 0;
                return;
            }

            _ttsScrollUpRect = new RectangleF(left, viewport.Top, sbW - 2f, btnH);
            _ttsScrollDownRect = new RectangleF(left, viewport.Bottom - btnH, sbW - 2f, btnH);
            _ttsScrollTrackRect = new RectangleF(
                left,
                _ttsScrollUpRect.Bottom + 2f,
                sbW - 2f,
                Math.Max(8f, _ttsScrollDownRect.Top - _ttsScrollUpRect.Bottom - 4f));

            _bScrollTrackSolid.DrawRectangle(
                _ttsScrollTrackRect.Left - 2f,
                _ttsScrollUpRect.Top,
                _ttsScrollTrackRect.Width + 4f,
                _ttsScrollDownRect.Bottom - _ttsScrollUpRect.Top);

            DrawFlashButton(_ttsScrollUpRect, "^", _lastTtsScrollUpTick, true);
            DrawFlashButton(_ttsScrollDownRect, "v", _lastTtsScrollDownTick, true);
            DrawSolidScrollbarRect(_ttsScrollTrackRect, _bScrollTrackSolid, _bScrollBorder);

            _ttsScrollThumbRect = GetTtsAlertsScrollThumbRect(_ttsScrollTrackRect);
            if (_ttsScrollThumbRect.IsEmpty)
                return;

            bool active =
                _draggingTtsScrollThumb ||
                IsFlashActive(_lastTtsScrollUpTick) ||
                IsFlashActive(_lastTtsScrollDownTick);

            DrawSolidScrollbarRect(
                _ttsScrollThumbRect,
                active ? _bScrollThumbGreenActive : _bScrollThumbGreen,
                _bScrollBorder);

            if (active)
                DrawGlowRings(_ttsScrollThumbRect);
        }

        private void DrawDottedRect(RectangleF r, IBrush brush)
        {
            if (brush == null) return;

            const float dash = 5f;
            const float gap = 4f;

            for (float x = r.Left; x < r.Right; x += dash + gap)
            {
                brush.DrawLine(x, r.Top, Math.Min(x + dash, r.Right), r.Top);
                brush.DrawLine(x, r.Bottom, Math.Min(x + dash, r.Right), r.Bottom);
            }

            for (float y = r.Top; y < r.Bottom; y += dash + gap)
            {
                brush.DrawLine(r.Left, y, r.Left, Math.Min(y + dash, r.Bottom));
                brush.DrawLine(r.Right, y, r.Right, Math.Min(y + dash, r.Bottom));
            }
        }

        private IBrush GetMenuButtonFillBrush(bool open)
        {
            try
            {
                EnsureVisualPickerBrushes();
                int idx = open ? _menuButtonOpenColorIdx : _menuButtonClosedColorIdx;
                int tone = open ? _menuButtonOpenTone : _menuButtonClosedTone;
                idx = ViClamp(idx, 0, 7);
                tone = ViClamp(tone, 0, 10);

                IBrush brush = _visualPickerFillBrushes[idx, tone];
                if (brush != null)
                    return brush;
            }
            catch { }

            return open ? _bDotFillOpen : _bDotFill;
        }

        private IBrush GetMenuButtonShadowBrush(bool open)
        {
            try
            {
                EnsureVisualPickerBrushes();
                int idx = open ? _menuButtonOpenColorIdx : _menuButtonClosedColorIdx;
                int tone = open ? _menuButtonOpenTone : _menuButtonClosedTone;
                idx = ViClamp(idx, 0, 7);
                tone = ViClamp(tone, 0, 10);

                IBrush brush = _visualPickerShadowBrushes[idx, tone];
                if (brush != null)
                    return brush;
            }
            catch { }

            return open ? _bDotShadowOpen : _bDotShadow;
        }

        private void DrawDot(RectangleF r)
        {
            float size = Math.Max(18f, Math.Min(r.Width, r.Height));

            float cx = r.Left + r.Width * 0.5f;
            float cy = r.Top + r.Height * 0.5f;

            float rx = size * 0.5f;
            float ry = size * 0.5f;

            // No green halo: keep the button compact and use a stronger black rim for contrast.
            _bDotRim.DrawEllipse(cx, cy, rx, ry);
            GetMenuButtonFillBrush(_visible).DrawEllipse(cx, cy, rx * 0.91f, ry * 0.91f);
            GetMenuButtonShadowBrush(_visible).DrawEllipse(cx, cy + ry * 0.28f, rx * 0.72f, ry * 0.52f);
            _bDotSpec.DrawEllipse(cx - rx * 0.24f, cy - ry * 0.24f, rx * 0.54f, ry * 0.37f);
            _bDotHot.DrawEllipse(cx - rx * 0.30f, cy - ry * 0.30f, rx * 0.19f, ry * 0.13f);

            if (_editMode)
                DrawDottedRect(new RectangleF(r.Left - 6f, r.Top - 6f, r.Width + 12f, r.Height + 12f), _bEditDash);
        }

        private void DrawWindow(MenuLayout l)
        {
            _hoverHelpRegions.Clear();_hoverHelpClip=RectangleF.Empty;
            _hoverHelpParent=_hoverHelpTitle="";
            RegisterHoverHelp("cat:shared.menu_key",l.HotkeyButton);
            RegisterHoverHelp("cat:shared.move",l.MoveButton);
            RegisterHoverHelp("cat:shared.close",l.CloseHudButton);
            RegisterHoverHelp("cat:shared.hide",l.HideButton);
            foreach(var page in l.PageTabRects)
                RegisterHoverHelp("cat:shared."+page.Key.ToString().ToLowerInvariant(),page.Value);
            _lastHitRects.Clear();

            _bShadow.DrawRectangle(l.Window.Left + 5f, l.Window.Top + 5f, l.Window.Width, l.Window.Height);
            _bFrame.DrawRectangle(l.Window.Left, l.Window.Top, l.Window.Width, l.Window.Height);
            _bFrameBorder.DrawRectangle(l.Window.Left, l.Window.Top, l.Window.Width, l.Window.Height);
            _bInner.DrawRectangle(l.Window.Left + 6f, l.Window.Top + 6f, l.Window.Width - 12f, l.Window.Height - 12f);
            if (_editMode) DrawDottedRect(new RectangleF(l.Window.Left - 4f, l.Window.Top - 4f, l.Window.Width + 8f, l.Window.Height + 8f), _bEditDash);
            _bTitle.DrawRectangle(l.Title.Left, l.Title.Top, l.Title.Width, l.Title.Height);
            _bFrameBorder.DrawRectangle(l.Title.Left, l.Title.Top, l.Title.Width, l.Title.Height);

            _fTitle.DrawText(DisplayText("s7o HUD Manager"), l.Window.Left + 18f, l.Window.Top + 14f);

            DrawCenteredText(_fSmall, "HOTKEY =", l.HotkeyLabel);
            DrawGlossButton(l.HotkeyButton, _capturingHotkey ? "PRESS..." : MenuHotkey.ToString(), _capturingHotkey, false, true);
            DrawGlossButton(l.MoveButton, "MOVE", _editMode, false, true);
            DrawGlossButton(l.CloseHudButton, "CLOSE HUD", false, true, true);
            DrawGlossButton(l.HideButton, "HIDE", false, false, true);

            DrawPageTabs(l);
            DrawHoverTipsToggle(l);
            DrawMenuCursorToggle(l);
            DrawStatusBar(l);
            DrawTopControlBar(l);
            DrawPageContent(l);

            if (_editMode)
            {
                _fSmall.DrawText(DisplayText("MOVE MODE: drag the title bar or menu dot; click MOVE again or close the menu to finish."), l.Window.Left + 20f, l.Window.Bottom - 18f);
            }
        }

        private void DrawStatusBar(MenuLayout l)
        {
            if (l == null) return;

            _bTextDimBg.DrawRectangle(l.StatusBar.Left, l.StatusBar.Top, l.StatusBar.Width, l.StatusBar.Height);
            _bPaneBorder.DrawRectangle(l.StatusBar.Left, l.StatusBar.Top, l.StatusBar.Width, l.StatusBar.Height);

            _fSmall.DrawText(
                TF("common.status", "Status: {0}", Trim(DisplayText(_status), 120)),
                l.StatusBar.Left + 8f,
                l.StatusBar.Top + 6f);
        }

        private void DrawTopControlBar(MenuLayout l)
        {
            _globalHitRects.Clear();

            _bTextDimBg.DrawRectangle(l.TopControlBar.Left, l.TopControlBar.Top, l.TopControlBar.Width, l.TopControlBar.Height);
            _bPaneBorder.DrawRectangle(l.TopControlBar.Left, l.TopControlBar.Top, l.TopControlBar.Width, l.TopControlBar.Height);

            float x = l.TopControlBar.Left + 10f;
            float cy = l.TopControlBar.Top + l.TopControlBar.Height * 0.5f;
            float btnH = 22f;
            float btnTop = cy - btnH * 0.5f;

            RectangleF check = new RectangleF(x, cy - 7f, 14f, 14f);
            DrawSquareCheck(check, _globalTtsEnabled);
            RegisterGlobalHit("global:tts-toggle", new RectangleF(x, l.TopControlBar.Top, 130f, l.TopControlBar.Height));

            _fText.DrawText(DisplayText("Global TTS"), x + 22f, cy - 8f);

            x += 140f;

            _fText.DrawText(DisplayText("Volume"), x, cy - 8f);
            x += 68f;

            RectangleF minus = new RectangleF(x, btnTop, 28f, btnH);
            RectangleF value = new RectangleF(minus.Right + 5f, btnTop, 52f, btnH);
            RectangleF plus  = new RectangleF(value.Right + 5f, btnTop, 28f, btnH);

            DrawFlashButton(minus, "-", _lastTtsVolMinusTick, true);
            DrawGlossButton(value, _globalTtsVolume.ToString(CultureInfo.InvariantCulture), false, false, false);
            DrawFlashButton(plus,  "+", _lastTtsVolPlusTick,  true);

            RegisterGlobalHit("global:tts-vol-", minus);
            RegisterGlobalHit("global:tts-vol+", plus);

            x = plus.Right + 16f;

            float sliderH = 12f;
            _globalTtsSliderTrack = new RectangleF(x, cy - sliderH * 0.5f, 190f, sliderH);
            _globalTtsSliderThumb = GetSimpleSliderThumb(
                _globalTtsSliderTrack,
                _globalTtsVolume,
                GlobalTtsVolumeMin,
                GlobalTtsVolumeMax);

            DrawSolidScrollbarRect(_globalTtsSliderTrack, _bScrollTrackSolid, _bScrollBorder);
            DrawSolidScrollbarRect(
                _globalTtsSliderThumb,
                _draggingGlobalTtsSlider ? _bScrollThumbGreenActive : _bScrollThumbGreen,
                _bScrollBorder);

            RegisterGlobalHit("global:tts-slider", _globalTtsSliderTrack);
            RegisterGlobalHit("global:tts-slider-thumb", _globalTtsSliderThumb);

            float labelLeft = _globalTtsSliderTrack.Right + 12f;
            if (labelLeft < l.TopControlBar.Right - 10f)
                _fSmall.DrawText(DisplayText("TTS speech volume"), labelLeft, cy - 7f);
        }

        private RectangleF GetSimpleSliderThumb(RectangleF track, int value, int min, int max)
        {
            if (max <= min) max = min + 1;

            int v = value;
            if (v < min) v = min;
            if (v > max) v = max;

            float t = (v - min) / (float)(max - min);
            float thumbW = 14f;
            float x = track.Left + (track.Width - thumbW) * t;

            return new RectangleF(x, track.Top - 5f, thumbW, track.Height + 10f);
        }

        private void DrawPageContent(MenuLayout l)
        {
            switch (_activePage)
            {
                case MenuPageTab.Main:
                    DrawMainPage(l);
                    break;

                case MenuPageTab.Toggles:
                    DrawTogglesPage(l);
                    break;

                case MenuPageTab.Plugins:
                    DrawPluginsPage(l);
                    break;

                default:
                    _activePage = MenuPageTab.Main;
                    DrawMainPage(l);
                    break;
            }
        }

        private void DrawContentPane(MenuLayout l)
        {
            _bPane.DrawRectangle(l.ContentPane.Left, l.ContentPane.Top, l.ContentPane.Width, l.ContentPane.Height);
            _bPaneBorder.DrawRectangle(l.ContentPane.Left, l.ContentPane.Top, l.ContentPane.Width, l.ContentPane.Height);
        }


        private void DrawMainPage(MenuLayout l)
        {
            _autoGemSpecificWheelRect=RectangleF.Empty;
            _mainHitRects.Clear();

            DrawContentPane(l);

            const float margin = 12f;
            const float sbW = 18f;

            float x = l.ContentPane.Left + margin;
            float w = l.ContentPane.Width - margin * 2f - sbW - 10f;

            float paneTop = l.ContentPane.Top + 8f;
            float paneBot = l.ContentPane.Bottom - 8f;

            float listTop = paneTop + 4f;
            RectangleF listRect = new RectangleF(x, listTop, w, Math.Max(1f, paneBot - listTop));

            _hoverHelpClip=listRect;
            List<MainPanelItem> panels = BuildMainPanelItems();

            _mainTotalItems = panels.Count;

            // MAIN panels have variable heights, so visible count must be calculated from real panel heights.
            int provisionalStart = Math.Max(0, Math.Min(_mainScroll, Math.Max(0, panels.Count - 1)));
            _mainVisibleItems = CountVisibleMainPanels(panels, provisionalStart, listRect.Height - 4f);
            ClampMainScroll();

            int correctedStart = Math.Max(0, Math.Min(_mainScroll, Math.Max(0, panels.Count - 1)));
            _mainVisibleItems = CountVisibleMainPanels(panels, correctedStart, listRect.Height - 4f);
            ClampMainScroll();

            DrawPluginsStyleMainScrollbar(l.ContentPane);

            int start = Math.Max(0, Math.Min(_mainScroll, MaxMainScroll()));
            int end = Math.Min(panels.Count, start + _mainVisibleItems);

            float y = listRect.Top + 2f;

            for (int i = start; i < end; i++)
            {
                MainPanelItem item = panels[i];
                float h = GetMainPanelHeight(item.Kind);

                RectangleF r = new RectangleF(listRect.Left, y, listRect.Width, h);

                if (r.Bottom > listRect.Bottom)
                    break;

                DrawMainPanelItem(r, item.Kind);

                y += h + 8f;
            }

            if (_bPaneCover != null)
            {
                float coverRight = _mainScrollUpRect.IsEmpty
                    ? l.ContentPane.Right - 1f
                    : Math.Max(l.ContentPane.Left + 1f, _mainScrollUpRect.Left - 4f);

                float coverW = Math.Max(1f, coverRight - (l.ContentPane.Left + 1f));

                _bPaneCover.DrawRectangle(l.ContentPane.Left + 1f, l.ContentPane.Top + 1f, coverW, 4f);
                _bPaneCover.DrawRectangle(l.ContentPane.Left + 1f, l.ContentPane.Bottom - 5f, coverW, 4f);
            }

            _bPaneBorder.DrawRectangle(l.ContentPane.Left, l.ContentPane.Top, l.ContentPane.Width, l.ContentPane.Height);
                    _hoverHelpClip=RectangleF.Empty;
        }


        private enum MainPanelKind
        {
            Updates = 0,
            AutoGem = 1,
            AutoSnap = 2,
            Hotkeys = 3
        }

        private struct MainPanelItem
        {
            public MainPanelKind Kind;
        }

        private List<MainPanelItem> BuildMainPanelItems()
        {
            return new List<MainPanelItem>
            {
                new MainPanelItem { Kind = MainPanelKind.Updates },
                new MainPanelItem { Kind = MainPanelKind.AutoGem },
                new MainPanelItem { Kind = MainPanelKind.AutoSnap },
                new MainPanelItem { Kind = MainPanelKind.Hotkeys }
            };
        }

        private float GetMainPanelHeight(MainPanelKind kind)
        {
            if (kind == MainPanelKind.Updates)
                return 88f;

            if (kind == MainPanelKind.AutoGem)
                return _autoGemExpanded ? (_autoGemSpecificExpanded ? 420f : 212f) : 72f;

            if (kind == MainPanelKind.AutoSnap)
            {
                bool showHotkeyBindRow = _autoSnapHotkeysExpanded;
                return _autoSnapExpanded ? (showHotkeyBindRow ? 236f : 176f) : 72f;
            }

            if (kind == MainPanelKind.Hotkeys)
            {
                // Compact 5-column layout: 9 hotkeys + inline reset cell = 10 cells / 2 rows.
                return _hotkeysExpanded ? 142f : 46f;
            }

            return 72f;
        }

        private void DrawMainPanelItem(RectangleF r, MainPanelKind kind)
        {
            if (kind == MainPanelKind.Updates)
                DrawUpdatesPanel(r);
            else if (kind == MainPanelKind.AutoGem)
                DrawAutoGemMainPanel(r);
            else if (kind == MainPanelKind.AutoSnap)
                DrawAutoSnapPanel(r);
            else if (kind == MainPanelKind.Hotkeys)
                DrawHotkeysPanel(r);
        }

        private void DrawUpdatesPanel(RectangleF r)
        {
            SetHoverHelpContext("cat:updates.overview", DisplayText("s7o Updates"));
            RegisterHoverHelp("row", r);
            _bTextDimBg.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            _bPaneBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            var updater = FindS7oAutoUpdater();
            var status = updater == null
                ? T("updates.status.unavailable", "Updater unavailable")
                : updater.UpdateStatusText;
            bool updateAvailable = updater != null && updater.IsUpdateAvailable;
            bool busy = updater != null && updater.IsBusy;
            bool confirmation = updater != null && updater.IsAwaitingConfirmation;
            var primaryButton = new RectangleF(r.Right - 198f, r.Top + 54f, 86f, 25f);
            var secondaryButton = new RectangleF(r.Right - 104f, r.Top + 54f, 94f, 25f);
            var changelogButton = new RectangleF(r.Left + 10f, r.Top + 54f, 112f, 25f);

            _fSection.DrawText(T("updates.title", "s7o Updates"), r.Left + 10f, r.Top + 8f);
            DrawLeftFittedText(
                _fSmall,
                _fButtonTiny,
                status,
                new RectangleF(r.Left + 10f, r.Top + 29f, r.Width - 22f, 18f));

            DrawGlossButton(changelogButton, T("updates.button.changelog", "CHANGELOG"), false, false, true);
            RegisterMainHit("updates:changelog", changelogButton);

            if (confirmation)
            {
                DrawGlossButton(primaryButton, T("updates.button.yes", "YES"), true, false, true);
                DrawGlossButton(secondaryButton, T("updates.button.no", "NO"), false, false, true);
                RegisterMainHit("updates:confirm", primaryButton);
                RegisterMainHit("updates:cancel", secondaryButton);
            }
            else
            {
                string primaryText = updater == null ? "N/A" : busy
                    ? T("updates.button.wait", "WAIT")
                    : updateAvailable ? T("updates.button.update", "UPDATE") : T("updates.button.check", "CHECK");
                DrawGlossButton(primaryButton, primaryText, updateAvailable, false, true);
                DrawGlossButton(secondaryButton, busy
                    ? T("updates.button.wait", "WAIT")
                    : T("updates.button.force", "FORCE"), false, false, true);
                if (!busy && updater != null)
                {
                    RegisterMainHit("updates:check", primaryButton);
                    RegisterMainHit("updates:force", secondaryButton);
                }
            }
        }

        private RectangleF GetUpdateChangelogPopupRect()
        {
            float screenWidth = Hud.Window.Size.Width;
            float screenHeight = Hud.Window.Size.Height;
            float width = Math.Min(820f, Math.Max(360f, screenWidth - 60f));
            float height = Math.Min(620f, Math.Max(360f, screenHeight - 60f));
            return new RectangleF((screenWidth - width) * 0.5f, (screenHeight - height) * 0.5f, width, height);
        }

        private void HandleUpdateChangelogClick(float x, float y)
        {
            RectangleF popup = GetUpdateChangelogPopupRect();
            RectangleF closeButton = new RectangleF(popup.Right - 116f, popup.Top + 12f, 92f, 27f);
            if (Contains(closeButton, x, y))
            {
                _showUpdateChangelog = false;
                _updateChangelogScrollOffset = 0;
                return;
            }

            RectangleF body = new RectangleF(popup.Left + 22f, popup.Top + 58f, popup.Width - 44f, popup.Height - 112f);
            int visibleLines = GetUpdateChangelogVisibleLineCount(body);
            int maxOffset = Math.Max(0, _updateChangelogLines.Length - visibleLines);
            RectangleF previousButton = new RectangleF(popup.Right - 318f, popup.Bottom - 42f, 88f, 27f);
            RectangleF nextButton = new RectangleF(popup.Right - 222f, popup.Bottom - 42f, 88f, 27f);

            if (Contains(previousButton, x, y))
                _updateChangelogScrollOffset = Math.Max(0, _updateChangelogScrollOffset - visibleLines);
            else if (Contains(nextButton, x, y))
                _updateChangelogScrollOffset = Math.Min(maxOffset, _updateChangelogScrollOffset + visibleLines);
        }

        private void DrawUpdateChangelogPopup()
        {
            if (Hud == null || Hud.Window == null) return;

            float screenWidth = Hud.Window.Size.Width;
            float screenHeight = Hud.Window.Size.Height;
            _bChangelogDim.DrawRectangle(0f, 0f, screenWidth, screenHeight);

            RectangleF popup = GetUpdateChangelogPopupRect();
            _bShadow.DrawRectangle(popup.Left + 5f, popup.Top + 6f, popup.Width, popup.Height);
            _bFrame.DrawRectangle(popup.Left, popup.Top, popup.Width, popup.Height);
            _bFrameBorder.DrawRectangle(popup.Left, popup.Top, popup.Width, popup.Height);
            _bInner.DrawRectangle(popup.Left + 5f, popup.Top + 5f, popup.Width - 10f, popup.Height - 10f);
            _bTitle.DrawRectangle(popup.Left + 8f, popup.Top + 8f, popup.Width - 16f, 38f);

            var updater = FindS7oAutoUpdater();
            string version = updater == null ? null : updater.LatestReleaseVersion;
            string title = string.IsNullOrWhiteSpace(version)
                ? T("updates.changelog.title", "Latest release notes")
                : TF("updates.changelog.title_version", "Release notes - v{0}", version);
            _fSection.DrawText(title, popup.Left + 18f, popup.Top + 16f);

            RectangleF closeButton = new RectangleF(popup.Right - 116f, popup.Top + 12f, 92f, 27f);
            RectangleF body = new RectangleF(popup.Left + 22f, popup.Top + 58f, popup.Width - 44f, popup.Height - 112f);
            _bPane.DrawRectangle(body.Left, body.Top, body.Width, body.Height);
            _bPaneBorder.DrawRectangle(body.Left, body.Top, body.Width, body.Height);

            string notes = updater == null ? null : updater.LatestReleaseNotes;
            if (notes == null)
            {
                string message = updater == null
                    ? T("updates.changelog.unavailable", "Updater unavailable.")
                    : updater.IsBusy
                        ? T("updates.changelog.loading", "Loading release notes...")
                        : T("updates.changelog.unavailable", "Release notes are unavailable. Check for updates and try again.");
                _fSmall.DrawText(message, body.Left + 10f, body.Top + 12f);
            }
            else if (string.IsNullOrWhiteSpace(notes))
            {
                _fSmall.DrawText(
                    T("updates.changelog.empty", "This release has no changelog."),
                    body.Left + 10f,
                    body.Top + 12f);
            }
            else
            {
                bool notesTruncated = notes.Length > 12000;
                string[] lines = GetUpdateChangelogLines(notes, body.Width - 20f);
                int visibleLines = GetUpdateChangelogVisibleLineCount(body);
                int maxOffset = Math.Max(0, lines.Length - visibleLines);
                _updateChangelogScrollOffset = Math.Max(0, Math.Min(_updateChangelogScrollOffset, maxOffset));

                float textY = body.Top + 8f;
                int end = Math.Min(lines.Length, _updateChangelogScrollOffset + visibleLines);
                for (int i = _updateChangelogScrollOffset; i < end; i++)
                {
                    if (!string.IsNullOrEmpty(lines[i]))
                        _fSmall.DrawText(lines[i], body.Left + 10f, textY);
                    textY += 18f;
                }

                if (notesTruncated)
                    _fButtonTiny.DrawText(
                        T("updates.changelog.truncated", "Release notes truncated."),
                        body.Left + 10f,
                        body.Bottom - 18f);

                RectangleF previousButton = new RectangleF(popup.Right - 318f, popup.Bottom - 42f, 88f, 27f);
                RectangleF nextButton = new RectangleF(popup.Right - 222f, popup.Bottom - 42f, 88f, 27f);
                DrawGlossButton(
                    previousButton,
                    T("updates.changelog.previous", "PREVIOUS"),
                    _updateChangelogScrollOffset > 0,
                    false,
                    true);
                DrawGlossButton(
                    nextButton,
                    T("updates.changelog.next", "NEXT"),
                    _updateChangelogScrollOffset < maxOffset,
                    false,
                    true);
                int totalPages = Math.Max(1, (int)Math.Ceiling((double)lines.Length / visibleLines));
                int currentPage = maxOffset > 0 && _updateChangelogScrollOffset == maxOffset
                    ? totalPages
                    : _updateChangelogScrollOffset / visibleLines + 1;
                _fButtonTiny.DrawText(
                    TF("updates.changelog.page", "Page {0}/{1}", currentPage, totalPages),
                    popup.Left + 22f,
                    popup.Bottom - 34f);
            }

            DrawGlossButton(closeButton, T("updates.changelog.close", "CLOSE"), false, false, true);
        }

        private int GetUpdateChangelogVisibleLineCount(RectangleF body)
        {
            var updater = FindS7oAutoUpdater();
            string notes = updater == null ? null : updater.LatestReleaseNotes;
            float reservedHeight = notes != null && notes.Length > 12000 ? 36f : 16f;
            return Math.Max(1, (int)((body.Height - reservedHeight) / 18f));
        }

        private string[] GetUpdateChangelogLines(string notes, float width)
        {
            if (_updateChangelogSource == notes && Math.Abs(_updateChangelogWidth - width) < 0.5f)
                return _updateChangelogLines;

            var result = new List<string>();
            string displayNotes = notes.Length > 12000 ? notes.Substring(0, 12000) : notes;
            string normalized = displayNotes.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] paragraphs = normalized.Split('\n');
            for (int i = 0; i < paragraphs.Length; i++)
            {
                string paragraph = paragraphs[i].Trim();
                if (paragraph.Length == 0)
                {
                    result.Add(string.Empty);
                    continue;
                }

                string currentLine = string.Empty;
                string[] words = paragraph.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                for (int wordIndex = 0; wordIndex < words.Length; wordIndex++)
                {
                    string word = words[wordIndex];
                    string candidate = currentLine.Length == 0 ? word : currentLine + " " + word;
                    if (TextFitsWidth(_fSmall, candidate, width))
                    {
                        currentLine = candidate;
                        continue;
                    }

                    if (currentLine.Length > 0)
                    {
                        result.Add(currentLine);
                        currentLine = string.Empty;
                    }

                    while (word.Length > 0 && !TextFitsWidth(_fSmall, word, width))
                    {
                        int fittingLength = FindFittingChangelogPrefix(word, width);
                        result.Add(word.Substring(0, fittingLength));
                        word = word.Substring(fittingLength);
                    }
                    currentLine = word;
                }

                if (currentLine.Length > 0)
                    result.Add(currentLine);
            }

            _updateChangelogSource = notes;
            _updateChangelogWidth = width;
            _updateChangelogLines = result.ToArray();
            return _updateChangelogLines;
        }

        private int FindFittingChangelogPrefix(string text, float width)
        {
            int low = 1;
            int high = text.Length;
            while (low < high)
            {
                int middle = low + (high - low + 1) / 2;
                if (TextFitsWidth(_fSmall, text.Substring(0, middle), width))
                    low = middle;
                else
                    high = middle - 1;
            }
            return low;
        }

        private s7o_AutoUpdater FindS7oAutoUpdater()
        {
            if (Hud == null || Hud.AllPlugins == null)
                return null;

            foreach (var plugin in Hud.AllPlugins)
            {
                var updater = plugin as s7o_AutoUpdater;
                if (updater != null)
                    return updater;
            }

            return null;
        }

        private int CountVisibleMainPanels(List<MainPanelItem> panels, int start, float viewportHeight)
        {
            if (panels == null || panels.Count <= 0)
                return 1;

            if (start < 0)
                start = 0;

            if (start >= panels.Count)
                start = panels.Count - 1;

            float used = 2f;
            int count = 0;

            for (int i = start; i < panels.Count; i++)
            {
                float h = GetMainPanelHeight(panels[i].Kind);
                float need = h + (count > 0 ? 8f : 0f);

                // Always allow at least one panel, even if the panel itself is taller than the viewport.
                if (count > 0 && used + need > viewportHeight)
                    break;

                used += need;
                count++;

                if (used >= viewportHeight)
                    break;
            }

            return Math.Max(1, count);
        }

        private int MaxMainScroll()
        {
            return MaxIndexScroll(_mainTotalItems, _mainVisibleItems);
        }

        private void ClampMainScroll()
        {
            _mainScroll = ClampIndexScrollValue(_mainScroll, _mainTotalItems, _mainVisibleItems);
        }

        private void ScrollMainBy(int delta)
        {
            ScrollIndexBy(ref _mainScroll, delta, _mainTotalItems, _mainVisibleItems);
        }

        private void DragMainScrollThumbToCursor(float cursorY)
        {
            DragIndexScrollThumbToCursor(ref _mainScroll, _mainScrollTrackRect, _mainTotalItems, _mainVisibleItems, cursorY, _mainScrollDragOffsetY);
        }

        private void DrawPluginsStyleMainScrollbar(RectangleF detail)
        {
            LayoutPluginsStyleScrollbar(detail, ref _mainScrollUpRect, ref _mainScrollDownRect, ref _mainScrollTrackRect);
            DrawPluginsStyleIndexScrollbar(
                _mainScrollUpRect, _mainScrollDownRect, _mainScrollTrackRect, ref _mainScrollThumbRect,
                _mainTotalItems, _mainVisibleItems, _mainScroll, _draggingMainThumb,
                _lastMainScrollUpTick, _lastMainScrollDownTick);
        }

        private void DrawAutoSnapPanel(RectangleF r)
        {
            SetHoverHelpContext("cat:autosnap.overview",DisplayText("AutoSnap"));
            RegisterHoverHelp("row",r);
            _bTextDimBg.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            _bPaneBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float pad = 10f;
            float y = r.Top + 7f;
            float rowH = 26f;

            _fSection.DrawText(DisplayText("AutoSnap"), r.Left + pad, y + 4f);
            _fSmall.DrawText(DisplayText("Experimental auto targeting for selected skill slots."), r.Left + 118f, y + 10f);

            RectangleF expand = new RectangleF(r.Right - 34f, y + 4f, 24f, 24f);
            DrawGlossButton(expand, _autoSnapExpanded ? "-" : "+", _autoSnapExpanded, false, true);
            RegisterMainHit("autosnap:expand", expand);

            if (!_autoSnapExpanded)
                return;

            y += 34f;

            RectangleF slotRow = new RectangleF(r.Left + pad, y, r.Width - pad * 2f, rowH);
            DrawMainSubRow(slotRow, 0);
            DrawAutoSnapSlotRow(slotRow);
            y += rowH + 6f;

            RectangleF behaviorRow = new RectangleF(r.Left + pad, y, r.Width - pad * 2f, rowH);
            DrawMainSubRow(behaviorRow, 1);
            DrawAutoSnapBehaviorRow(behaviorRow);
            y += rowH + 6f;

            RectangleF hotkeyToggleRow = new RectangleF(r.Left + pad, y, r.Width - pad * 2f, rowH);
            DrawMainSubRow(hotkeyToggleRow, 2);
            DrawAutoSnapHotkeyToggleRow(hotkeyToggleRow);
            y += rowH + 6f;

            if (_autoSnapHotkeysExpanded)
            {
                RectangleF hotkeyRow = new RectangleF(r.Left + pad, y, r.Width - pad * 2f, 46f);
                DrawMainSubRow(hotkeyRow, 3);
                DrawAutoSnapHotkeyBindRow(hotkeyRow);
                y += 52f;
            }

            RectangleF rangeRow = new RectangleF(r.Left + pad, y, r.Width - pad * 2f, rowH);
            DrawMainSubRow(rangeRow, 4);
            DrawAutoSnapRangeRow(rangeRow);
        }

        private void DrawMainSubRow(RectangleF r, int idx)
        {
            (idx % 2 == 0 ? _bRow : _bRowAlt).DrawRectangle(r.Left, r.Top, r.Width, r.Height);
        }

        private void DrawAutoSnapSlotRow(RectangleF row)
        {
            float x = row.Left + 10f;
            float y = row.Top + 3f;

            for (int i = 0; i < _autoSnapLabels.Length; i++)
            {
                RectangleF btn = new RectangleF(x, y, 34f, 22f);
                bool on = GetAnyAutoSnapSlotEnabled(_autoSnapSlots[i]);

                DrawGlossButton(btn, _autoSnapLabels[i], on, false, true);
                RegisterMainHit("autosnap:slot:" + i.ToString(CultureInfo.InvariantCulture), btn);

                x = btn.Right + 8f;
            }

            RectangleF restore = new RectangleF(x + 8f, y + 5f, 13f, 13f);
            DrawSquareCheck(restore, _autoSnapRestoreCursor);
            RegisterMainHit("autosnap:restore", new RectangleF(restore.Left, row.Top, 140f, row.Height));

            _fText.DrawText(DisplayText("Cursor Restore"), restore.Right + 6f, row.Top + 6f);
        }

        private void DrawAutoSnapBehaviorRow(RectangleF row)
        {
            float x = row.Left + 10f;
            float y = row.Top + 6f;

            RectangleF jug = new RectangleF(x, y, 13f, 13f);
            DrawSquareCheck(jug, _autoSnapIgnoreJuggernauts);
            RegisterMainHit("autosnap:ignore-jug", new RectangleF(jug.Left, row.Top, 160f, row.Height));
            _fText.DrawText(DisplayText("Ignore Juggernauts"), jug.Right + 6f, row.Top + 6f);

            x += 180f;

            RectangleF min = new RectangleF(x, y, 13f, 13f);
            DrawSquareCheck(min, _autoSnapIgnoreMinions);
            RegisterMainHit("autosnap:ignore-minion", new RectangleF(min.Left, row.Top, 140f, row.Height));
            _fText.DrawText(DisplayText("Ignore Minions"), min.Right + 6f, row.Top + 6f);
        }

        private void DrawAutoSnapHotkeyToggleRow(RectangleF row)
        {
            float x = row.Left + 10f;
            float y = row.Top + 6f;

            RectangleF use = new RectangleF(x, y, 13f, 13f);
            DrawSquareCheck(use, _asHotkeysEnabled);
            RegisterMainHit("autosnap:hotkeys-enabled", new RectangleF(use.Left, row.Top, 105f, row.Height));
            _fText.DrawText(DisplayText("Use Hotkeys"), use.Right + 6f, row.Top + 6f);

            x += 130f;

            RectangleF only = new RectangleF(x, y, 13f, 13f);
            DrawSquareCheck(only, _asHotkeysOnly);
            RegisterMainHit("autosnap:hotkeys-only", new RectangleF(only.Left, row.Top, 105f, row.Height));
            _fText.DrawText(DisplayText("Hotkey Only"), only.Right + 6f, row.Top + 6f);

            RectangleF expand = new RectangleF(row.Right - 26f, row.Top + 3f, 22f, 20f);
            DrawGlossButton(expand, _autoSnapHotkeysExpanded ? "-" : "+", _autoSnapHotkeysExpanded, false, true);
            RegisterMainHit("autosnap:hotkeys-expand", expand);
        }

        private void DrawAutoSnapHotkeyBindRow(RectangleF row)
        {
            const int count = 6;
            float gap = 6f;
            float cellW = (row.Width - gap * (count - 1) - 12f) / count;
            float x = row.Left + 6f;

            for (int i = 0; i < count; i++)
            {
                RectangleF labelR = new RectangleF(x, row.Top + 3f, cellW, 16f);
                RectangleF btnR = new RectangleF(x, row.Top + 21f, cellW, 20f);

                _fSmall.DrawText(DisplayText(_autoSnapLabels[i]), labelR.Left + 2f, labelR.Top);
                DrawGlossButton(btnR, _asHotkeyCaptureActive[i] ? "..." : _asHotkeyLabels[i], _asHotkeyCaptureActive[i], false, true);
                RegisterMainHit("autosnap:hotkey:" + i.ToString(CultureInfo.InvariantCulture), btnR);

                x += cellW + gap;
            }
        }

        private void DrawAutoSnapRangeRow(RectangleF row)
        {
            float x = row.Left + 8f;
            float y = row.Top + 3f;
            float h = 22f;

            RectangleF melee = new RectangleF(x, y, 74f, h);
            DrawGlossButton(melee, "NEAR ME", _autoSnapMode == 0, false, true);
            RegisterMainHit("autosnap:mode:0", melee);
            x = melee.Right + 6f;

            DrawMainStepper(ref x, y, 94f, h, _autoSnapMeleeRangeYards.ToString(CultureInfo.InvariantCulture) + "y",
                "autosnap:melee:-1", "autosnap:melee:+1");

            x += 10f;

            RectangleF cursor = new RectangleF(x, y, 74f, h);
            DrawGlossButton(cursor, "CURSOR", _autoSnapMode == 1, false, true);
            RegisterMainHit("autosnap:mode:1", cursor);
            x = cursor.Right + 6f;

            DrawMainStepper(ref x, y, 94f, h, _autoSnapRangedRangeYards.ToString(CultureInfo.InvariantCulture) + "y",
                "autosnap:ranged:-1", "autosnap:ranged:+1");

            x += 12f;

            RectangleF stand = new RectangleF(x, y + 4f, 13f, 13f);
            DrawSquareCheck(stand, _autoSnapLeftClickForceStandStill);
            RegisterMainHit("autosnap:left-stand", new RectangleF(stand.Left, row.Top, row.Right - stand.Left, row.Height));
            _fText.DrawText(DisplayText("Force Stand Still (L only)"), stand.Right + 6f, row.Top + 6f);
        }

        private void DrawMainStepper(ref float x, float y, float w, float h, string label, string minusAction, string plusAction)
        {
            RectangleF minus = new RectangleF(x, y, 22f, h);
            RectangleF val = new RectangleF(minus.Right + 3f, y, w - 50f, h);
            RectangleF plus = new RectangleF(val.Right + 3f, y, 22f, h);

            DrawGlossButton(minus, "-", false, false, true);
            DrawGlossButton(val, label, false, false, true);
            DrawGlossButton(plus, "+", false, false, true);

            RegisterMainHit(minusAction, minus);
            RegisterMainHit(plusAction, plus);

            RegisterHoverHelp(plusAction,val);
            x = plus.Right;
        }

        private void DrawAutoGemMainPanel(RectangleF r)
        {
            SetHoverHelpContext("cat:autogem.enable",DisplayText("Auto Gem Upgrade"));
            RegisterHoverHelp("row",r);
            _bTextDimBg.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            _bPaneBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float pad = 10f;
            float headerH = 36f;
            float rowH = 34f;
            float rowGap = 6f;
            float buttonH = 26f;
            float y = r.Top + 8f;

            string modeText = s7o_Localization.DisplayButton(AutoGemModeText(s7o_AutoGemUpgradeState.AutoGemMode));
            string tpTimingLabel =
                s7o_Localization.DisplayButton(AutoGemAnchorText(s7o_AutoGemUpgradeState.GetConfiguredPortalAnchorRemaining()))
                + "+"
                + s7o_AutoGemUpgradeState.AutoGemTPDelayMs.ToString(CultureInfo.InvariantCulture)
                + T("hud.ui.milliseconds", "ms")
                + (s7o_AutoGemUpgradeState.AutoGemTPLagBoost ? " " + s7o_Localization.DisplayButton("LAG") : string.Empty);

            var enableRect = new RectangleF(r.Left + pad, y + (headerH - 16f) * 0.5f, 16f, 16f);
            DrawSquareCheck(enableRect, s7o_AutoGemUpgradeState.AutoGemUpgradeEnabled);
            RegisterMainHit("autogem:toggle", enableRect);

            var expandRect = new RectangleF(r.Right - 36f, y + 4f, 26f, buttonH);
            RectangleF titleRect = new RectangleF(r.Left + pad + 24f, y + 2f, 174f, headerH - 4f);
            RectangleF statusRect = new RectangleF(titleRect.Right + 8f, y + 2f, Math.Max(40f, expandRect.Left - titleRect.Right - 16f), headerH - 4f);

            DrawLeftFittedText(_fSection, _fText, DisplayText("Auto Gem Upgrade"), titleRect);

            string status = TF(
                "hud.main.auto_gem.status",
                "{0}  Mode: {1}  TP: {2}",
                DisplayText(s7o_AutoGemUpgradeState.AutoGemUpgradeEnabled ? "Enabled" : "Disabled"),
                modeText,
                tpTimingLabel);

            DrawLeftFittedText(_fLabel, _fSmall, status, statusRect);

            DrawGlossButton(expandRect, _autoGemExpanded ? "-" : "+", _autoGemExpanded, false, true);
            RegisterMainHit("autogem:expand", expandRect);

            y += headerH;

            if (!_autoGemExpanded)
                return;

            float rowX = r.Left + pad;
            float rowW = r.Width - pad * 2f;

            var modeRow = new RectangleF(rowX, y, rowW, rowH);
            _bRow.DrawRectangle(modeRow.Left, modeRow.Top, modeRow.Width, modeRow.Height);

            float gap = 6f;
            float btnY = modeRow.Top + 3f;
            float btnW = (modeRow.Width - 12f - gap * 4f) / 5f;
            float bx = modeRow.Left + 6f;

            DrawAutoGemModeButton("AUTO", 0, new RectangleF(bx, btnY, btnW, buttonH));
            bx += btnW + gap;
            DrawAutoGemModeButton("FAST", 3, new RectangleF(bx, btnY, btnW, buttonH));
            bx += btnW + gap;
            DrawAutoGemModeButton("HIGH", 2, new RectangleF(bx, btnY, btnW, buttonH));
            bx += btnW + gap;
            DrawAutoGemModeButton("LOW", 1, new RectangleF(bx, btnY, btnW, buttonH));
            bx += btnW + gap;
            DrawAutoGemModeButton("SPECIFIC", 4, new RectangleF(bx, btnY, btnW, buttonH));

            y += rowH + rowGap;

            var anchorRow = new RectangleF(rowX, y, rowW, rowH);
            _bRowAlt.DrawRectangle(anchorRow.Left, anchorRow.Top, anchorRow.Width, anchorRow.Height);
            int anchor = s7o_AutoGemUpgradeState.GetConfiguredPortalAnchorRemaining();

            var anchor3 = new RectangleF(anchorRow.Left + 100f, anchorRow.Top + 4f, 80f, buttonH);
            DrawLeftFittedText(
                _fText,
                _fSmall,
                DisplayText("TP Anchor"),
                new RectangleF(anchorRow.Left + 8f, anchorRow.Top + 3f, Math.Max(20f, anchor3.Left - anchorRow.Left - 16f), rowH - 6f));
            var anchor4 = new RectangleF(anchor3.Right + 6f, anchorRow.Top + 4f, 80f, buttonH);

            DrawGlossButton(anchor3, "3RD", anchor == 3, false, false);
            DrawGlossButton(anchor4, "4TH", anchor == 4, false, false);
            RegisterMainHit("autogem:anchor3", anchor3);
            RegisterMainHit("autogem:anchor4", anchor4);

            DrawLeftFittedText(
                _fSmall,
                _fButtonTiny,
                DisplayText("Timer starts when that upgrade begins"),
                new RectangleF(anchor4.Right + 10f, anchorRow.Top + 3f, Math.Max(20f, anchorRow.Right - anchor4.Right - 18f), rowH - 6f));

            y += rowH + rowGap;

            var delayRow = new RectangleF(rowX, y, rowW, rowH);
            _bRow.DrawRectangle(delayRow.Left, delayRow.Top, delayRow.Width, delayRow.Height);
            int delay = s7o_AutoGemUpgradeState.AutoGemTPDelayMs;

            var delayMinus = new RectangleF(delayRow.Left + 100f, delayRow.Top + 4f, 28f, buttonH);
            DrawLeftFittedText(
                _fText,
                _fSmall,
                DisplayText("TP Delay"),
                new RectangleF(delayRow.Left + 8f, delayRow.Top + 3f, Math.Max(20f, delayMinus.Left - delayRow.Left - 16f), rowH - 6f));
            var delayValue = new RectangleF(delayMinus.Right + 6f, delayRow.Top + 4f, 82f, buttonH);
            var delayPlus  = new RectangleF(delayValue.Right + 6f, delayRow.Top + 4f, 28f, buttonH);
            var lagBtn     = new RectangleF(delayPlus.Right + 6f,  delayRow.Top + 4f, 54f, buttonH);

            DrawGlossButton(delayMinus, "-", false, false, true);
            DrawGlossButton(delayValue, delay.ToString(CultureInfo.InvariantCulture) + "ms", false, false, false);
            DrawGlossButton(delayPlus, "+", false, false, true);
            DrawGlossButton(lagBtn, "LAG", s7o_AutoGemUpgradeState.AutoGemTPLagBoost, false, false);

            RegisterHoverHelp("autogem:delay+",delayValue);
            RegisterMainHit("autogem:delay-", delayMinus);
            RegisterMainHit("autogem:delay+", delayPlus);
            RegisterMainHit("autogem:lag", lagBtn);

            DrawLeftFittedText(
                _fSmall,
                _fButtonTiny,
                DisplayText("0-1500ms after anchor; default = 3RD + 1000ms"),
                new RectangleF(lagBtn.Right + 10f, delayRow.Top + 3f, Math.Max(20f, delayRow.Right - lagBtn.Right - 18f), rowH - 6f));

            y += rowH + rowGap;

            var specificRow = new RectangleF(rowX, y, rowW, rowH);
            _bRowAlt.DrawRectangle(specificRow.Left, specificRow.Top, specificRow.Width, specificRow.Height);
            var listBtn    = new RectangleF(specificRow.Right - 34f, specificRow.Top + 4f, 26f, buttonH);
            var subModeBtn = new RectangleF(listBtn.Left - 64f, specificRow.Top + 4f, 58f, buttonH);
            bool subHighest = s7o_AutoGemUpgradeState.AutoGemSpecificSubMode == 1;
            bool manual = s7o_AutoGemUpgradeState.IsManualSpecificGem(s7o_AutoGemUpgradeState.AutoGemSpecificName);

            var gemValueBtn = new RectangleF(
                specificRow.Left + 100f,
                specificRow.Top + 4f,
                Math.Max(100f, subModeBtn.Left - (specificRow.Left + 100f) - 6f),
                buttonH);

            DrawLeftFittedText(
                _fText,
                _fSmall,
                DisplayText("Specific Gem"),
                new RectangleF(specificRow.Left + 8f, specificRow.Top + 3f, Math.Max(20f, gemValueBtn.Left - specificRow.Left - 16f), rowH - 6f));

            DrawGlossButton(gemValueBtn, GetAutoGemDisplayName(s7o_AutoGemUpgradeState.AutoGemSpecificName), false, false, false, true);
            DrawGlossButton(subModeBtn, manual ? "PICK" : subHighest ? "HIGH" : "AUTO", true, false, false);
            DrawGlossButton(listBtn, _autoGemSpecificExpanded ? "-" : "+", _autoGemSpecificExpanded, false, true);

            RegisterMainHit("autogem:specific-list", gemValueBtn);
            if (manual)
                RegisterHoverHelp("cat:autogem.manual_pick", subModeBtn);
            else
            {
                RegisterMainHit("autogem:specific-submode", subModeBtn);
                RegisterHoverHelp(subHighest ? "cat:autogem.specific_high" : "cat:autogem.specific_auto", subModeBtn);
            }
            RegisterMainHit("autogem:specific-list-button", listBtn);

            y += rowH + rowGap;

            if (_autoGemSpecificExpanded)
            {
                float specificListH = 188f;
                DrawAutoGemSpecificList(new RectangleF(rowX, y, rowW, specificListH));
                y += specificListH + rowGap;
            }

        }

        private void DrawAutoGemModeButton(string label, int mode, RectangleF rect)
        {
            DrawGlossButton(rect, label, s7o_AutoGemUpgradeState.AutoGemMode == mode, false, false);
            RegisterMainHit("autogem:mode:" + mode.ToString(CultureInfo.InvariantCulture), rect);
        }

        private void DrawAutoGemSpecificList(RectangleF r)
        {
            _autoGemSpecificWheelRect=r;
            _bTextDimBg.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            _bPaneBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float itemH = 24f;
            float itemGap = 4f;
            float scrollW = 24f;
            float btnH = 22f;
            float pad = 6f;

            var up = new RectangleF(r.Right - scrollW - 4f, r.Top + 4f, scrollW, btnH);
            var down = new RectangleF(r.Right - scrollW - 4f, r.Bottom - btnH - 4f, scrollW, btnH);

            _autoGemSpecificScrollTrack = new RectangleF(
                up.Left,
                up.Bottom + 4f,
                scrollW,
                Math.Max(20f, down.Top - up.Bottom - 8f));

            _autoGemSpecificVisibleRows = Math.Max(1, (int)((r.Height - 10f) / (itemH + itemGap)));
            int optionCount = AutoGemNames.Length + 1;
            _autoGemSpecificMaxScroll = Math.Max(0, optionCount - _autoGemSpecificVisibleRows);
            _autoGemSpecificScroll = ClampAutoGemSpecificScroll(_autoGemSpecificScroll);

            _autoGemSpecificScrollThumb = GetAutoGemSpecificScrollThumb(
                _autoGemSpecificScrollTrack,
                optionCount,
                _autoGemSpecificVisibleRows,
                _autoGemSpecificScroll);

            DrawFlashButton(up,   "^", _lastAutoGemSpecificScrollUpTick,   true);
            DrawFlashButton(down, "v", _lastAutoGemSpecificScrollDownTick, true);

            DrawSolidScrollbarRect(_autoGemSpecificScrollTrack, _bScrollTrackSolid, _bScrollBorder);

            bool thumbActive = _draggingAutoGemSpecificScrollThumb
                || IsFlashActive(_lastAutoGemSpecificScrollTrackTick)
                || IsFlashActive(_lastAutoGemSpecificScrollUpTick)
                || IsFlashActive(_lastAutoGemSpecificScrollDownTick);

            if (!_autoGemSpecificScrollThumb.IsEmpty)
            {
                DrawSolidScrollbarRect(
                    _autoGemSpecificScrollThumb,
                    thumbActive ? _bScrollThumbGreenActive : _bScrollThumbGreen,
                    _bScrollBorder);
            }

            RegisterMainHit("autogem:specific-scroll-up", up);
            RegisterMainHit("autogem:specific-scroll-down", down);
            RegisterMainHit("autogem:specific-scroll-track", _autoGemSpecificScrollTrack);
            if (!_autoGemSpecificScrollThumb.IsEmpty)
                RegisterMainHit("autogem:specific-scroll-thumb", _autoGemSpecificScrollThumb);

            float y = r.Top + 5f;
            for (int i = _autoGemSpecificScroll; i < optionCount && y + itemH <= r.Bottom - 5f; i++)
            {
                var opt = new RectangleF(r.Left + pad, y, r.Width - scrollW - 20f, itemH);
                bool manual = i == 0;
                int gemIndex = i - 1;
                string name = manual ? s7o_AutoGemUpgradeState.ManualSpecificGem : AutoGemNames[gemIndex];
                string displayName = manual ? GetAutoGemDisplayName(name) : GetAutoGemDisplayName(gemIndex);

                DrawGlossButton(
                    opt,
                    displayName,
                    string.Equals(name, s7o_AutoGemUpgradeState.AutoGemSpecificName, StringComparison.OrdinalIgnoreCase),
                    false,
                    false);

                string option = manual ? "manual" : gemIndex.ToString(CultureInfo.InvariantCulture);
                RegisterMainHit("autogem:specific:" + option, opt);
                if (manual)
                    RegisterHoverHelp("cat:autogem.manual_pick", opt);

                y += itemH + itemGap;
            }
        }

        private bool IsRecentTick(int tick, int durationMs)
        {
            if (tick == 0 || tick == int.MinValue) return false;
            int e = unchecked(Environment.TickCount - tick);
            return e >= 0 && e <= durationMs;
        }

        // Green emanation flash — 100ms duration, safe at any frame rate.
        private bool IsFlashActive(int tick)
        {
            if (tick == 0 || tick == int.MinValue) return false;
            int e = unchecked(Environment.TickCount - tick);
            return e >= 0 && e < 150;
        }

        private bool IsTtsButtonFlashActive(string action)
        {
            try
            {
                int tick;
                if (string.IsNullOrWhiteSpace(action))
                    return false;

                if (!_ttsButtonFlashTicks.TryGetValue(action, out tick))
                    return false;

                return IsFlashActive(tick);
            }
            catch
            {
                return false;
            }
        }

        private bool IsVisualButtonFlashAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
                return false;

            return
                action.StartsWith("visual:tone:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:yards:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:thick:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:size:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:dot:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:seconds:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:simhp:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:playercoe:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:elitehp:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:tipstoggle:", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("visual:reset:partyinspector", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsVisualButtonFlashActive(string action)
        {
            try
            {
                int tick;
                if (!_visualButtonFlashTicks.TryGetValue(action, out tick))
                    return false;

                return IsFlashActive(tick);
            }
            catch
            {
                return false;
            }
        }

        // Draw green emanation glow rings around a rect.
        private void DrawGlowRings(RectangleF r)
        {
            if (_bGlowOuter != null) _bGlowOuter.DrawRectangle(r.Left - 3f, r.Top - 3f, r.Width + 6f, r.Height + 6f);
            if (_bGlowInner != null) _bGlowInner.DrawRectangle(r.Left - 1f, r.Top - 1f, r.Width + 2f, r.Height + 2f);
        }

        // Draw a button with green emanation flash. Returns whether flashing.
        private bool DrawFlashButton(RectangleF r, string text, int flashTick, bool compact)
        {
            bool flashing = IsFlashActive(flashTick);
            DrawGlossButton(r, text, flashing, false, compact);
            if (flashing) DrawGlowRings(r);
            return flashing;
        }


        private int ClampAutoGemSpecificScroll(int value)
        {
            int max = Math.Max(0, _autoGemSpecificMaxScroll);
            if (value < 0) return 0;
            if (value > max) return max;
            return value;
        }

        private RectangleF GetAutoGemSpecificScrollThumb(RectangleF track, int totalRows, int visibleRows, int scroll)
        {
            if (track.Width <= 0f || track.Height <= 0f)
                return RectangleF.Empty;

            if (totalRows <= visibleRows || visibleRows <= 0)
                return RectangleF.Empty;

            float thumbH = Math.Max(24f, track.Height * (visibleRows / (float)Math.Max(visibleRows, totalRows)));
            float maxScroll = Math.Max(1f, totalRows - visibleRows);
            float thumbY = track.Top + (track.Height - thumbH) * (scroll / maxScroll);

            return new RectangleF(
                track.Left + 2f,
                thumbY,
                Math.Max(4f, track.Width - 4f),
                thumbH);
        }

        private int VisibleMacroItemCount(RectangleF listRect)
        {
            if(_macroCurrentItems==null)return Math.Max(1,(int)Math.Floor((listRect.Height-4)/MacroListSlotH));
            float used=0;int count=0,start=Math.Max(0,Math.Min(_macrosScroll,_macroCurrentItems.Count-1));
            for(int i=start;i<_macroCurrentItems.Count;i++)
            {float h=GetMacroListItemSlotHeight(_macroCurrentItems[i]);if(used+h>listRect.Height-4)break;used+=h;count++;}
            return Math.Max(1,count);
        }


        private int MaxMacroScroll()
        {
            if(_macroCurrentItems==null||_macroViewportHeight<=0)return MaxIndexScroll(_macrosTotalItems,_macrosVisibleItems);
            float used=0,available=Math.Max(1,_macroViewportHeight-4);
            for(int i=_macroCurrentItems.Count-1;i>=0;i--)
            {float h=GetMacroListItemSlotHeight(_macroCurrentItems[i]);if(used+h>available&&used>0)return i+1;used+=h;}
            return 0;
        }

        private void ClampMacroScroll(){_macrosScroll=Math.Max(0,Math.Min(_macrosScroll,MaxMacroScroll()));}

        private void ScrollMacrosBy(int delta){_macrosScroll+=delta;ClampMacroScroll();}


        private void JumpMacrosScrollToCursor(float cursorY)
        {
            JumpIndexScrollToCursor(ref _macrosScroll, _macrosScrollTrackRect, _macrosTotalItems, _macrosVisibleItems, cursorY);
        }

        private void DragMacrosScrollThumbToCursor(float cursorY)
        {
            if (MaxMacroScroll() <= 0)
            {
                if (_macrosScroll != 0)
                {
                    _macrosScroll = 0;
                    MarkLayoutDirty();
                }
                return;
            }

            DragIndexScrollThumbToCursor(ref _macrosScroll, _macrosScrollTrackRect, _macrosTotalItems, _macrosVisibleItems, cursorY, _macrosScrollDragOffsetY);
        }



        private s7o_AutoLoot GetAutoLootPlugin()
        {
            if (_autoLootPlugin != null) return _autoLootPlugin;
            _autoLootPlugin = FindPluginByTypeName("s7o_AutoLoot") as s7o_AutoLoot;
            return _autoLootPlugin;
        }

        private void ApplyAutoLootSettingsToPlugin()
        {
            var plugin = GetAutoLootPlugin();
            if (plugin == null)
                return;

            try
            {
                if (!_autoLootEnabled)
                    _autoLootPaused = false;

                plugin.ConfigureAutoLoot(
                    _autoLootEnabled,
                    _autoLootPrimals,
                    _autoLootAncients,
                    _autoLootLegendaries,
                    _autoLootGems,
                    _autoLootGifts,
                    _autoLootScreams,
                    _autoLootTrash,
                    _autoLootMaterials,
                    _autoLootDeathsBreath,
                    _autoLootTalkToUrshi,
                    _autoLootNormalRangeYards,
                    _autoLootEventRangeYards);
                plugin.SetPaused(_autoLootEnabled && _autoLootPaused);
            }
            catch { }
        }

        private void SetAutoLootPaused(bool paused, bool showStatus)
        {
            _autoLootPaused = paused && _autoLootEnabled;
            try
            {
                var plugin = GetAutoLootPlugin();
                if (plugin != null)
                    plugin.SetPaused(_autoLootEnabled && _autoLootPaused);
            }
            catch { }

            if (showStatus)
            {
                _status = _autoLootEnabled
                    ? (_autoLootPaused ? "AUTO LOOT PAUSED (" : "AUTO LOOT ENABLED (") + CaptureKeyLabel(_autoLootPauseHotkey) + ")"
                    : "AUTO LOOT PICKUP: OFF";
                StartAutoLootToast();
            }
        }

        private void ToggleAutoLootPausedFromHotkey()
        {
            if (!_autoLootEnabled)
                return;

            int now = Environment.TickCount;
            if (_lastAutoLootPauseHotkeyTick != int.MinValue && unchecked(now - _lastAutoLootPauseHotkeyTick) < HotkeyDebounceMs)
                return;

            _lastAutoLootPauseHotkeyTick = now;
            SetAutoLootPaused(!_autoLootPaused, true);
            _macroToggleFlashTicks["auto_loot_pickup"] = now;
        }

        private void BeginAutoLootPauseHotkeyCapture()
        {
            if (GetAutoLootPlugin() == null)
            {
                _status = "AUTO LOOT PLUGIN NOT FOUND";
                return;
            }

            _autoLootPauseHotkeyCapture = true;
            _status = "PRESS AUTO LOOT PAUSE HOTKEY";
        }

        private void StartAutoLootToast()
        {
            if (!_autoLootEnabled)
                return;

            _autoLootToastText = _autoLootPaused ? "AutoLoot Paused" : "AutoLoot Enabled";
            _autoLootToastStartTick = Environment.TickCount;
        }

        private void HandleAutoLootOptionAction(string action)
        {
            if (string.Equals(action, "autoloot:expand", StringComparison.OrdinalIgnoreCase))
            {
                _autoLootExpanded = !_autoLootExpanded;
                _macroToggleFlashTicks["auto_loot_pickup"] = Environment.TickCount;
                _status = _autoLootExpanded ? "AUTO LOOT OPTIONS: EXPANDED" : "AUTO LOOT OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }

            if (string.Equals(action, "autoloot:toggle", StringComparison.OrdinalIgnoreCase))
            {
                _autoLootEnabled = !_autoLootEnabled;
                if (!_autoLootEnabled) _autoLootPaused = false;
                _macroToggleFlashTicks["auto_loot_pickup"] = Environment.TickCount;
                _status = "AUTO LOOT PICKUP: " + (_autoLootEnabled ? "ON" : "OFF");
                ApplyAutoLootSettingsToPlugin();
                SaveSettings();
                return;
            }

            if (string.Equals(action, "autoloot:hotkey", StringComparison.OrdinalIgnoreCase))
            {
                BeginAutoLootPauseHotkeyCapture();
                return;
            }

            const string rangePrefix = "autoloot:range:";
            if (action.StartsWith(rangePrefix, StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = action.Substring(rangePrefix.Length).Split(':');
                int direction;
                if (parts.Length != 2
                    || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out direction)
                    || direction == 0)
                    return;

                if (string.Equals(parts[0], "normal", StringComparison.OrdinalIgnoreCase))
                {
                    _autoLootNormalRangeYards = ClampAutoLootNormalRange(_autoLootNormalRangeYards + (direction < 0 ? -1 : 1));
                    _status = "AUTO LOOT NORMAL RADIUS: " + _autoLootNormalRangeYards.ToString(CultureInfo.InvariantCulture) + "y";
                }
                else if (string.Equals(parts[0], "event", StringComparison.OrdinalIgnoreCase))
                {
                    _autoLootEventRangeYards = ClampAutoLootEventRange(_autoLootEventRangeYards + (direction < 0 ? -5 : 5));
                    _status = "AUTO LOOT EVENT/BOSS RADIUS: " + _autoLootEventRangeYards.ToString(CultureInfo.InvariantCulture) + "y";
                }
                else
                {
                    return;
                }

                _visualButtonFlashTicks[action] = Environment.TickCount;
                _macroToggleFlashTicks["auto_loot_pickup"] = Environment.TickCount;
                ApplyAutoLootSettingsToPlugin();
                SaveSettings();
                return;
            }

            const string prefix = "autoloot:option:";
            if (!action.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;

            int kind;
            if (!int.TryParse(action.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out kind))
                return;

            if (kind == 0)
            {
                BeginAutoLootPauseHotkeyCapture();
                return;
            }

            switch (kind)
            {
                case 1: _autoLootPrimals = !_autoLootPrimals; _status = "AUTO LOOT PRIMALS: " + (_autoLootPrimals ? "ON" : "OFF"); break;
                case 2: _autoLootAncients = !_autoLootAncients; _status = "AUTO LOOT ANCIENTS: " + (_autoLootAncients ? "ON" : "OFF"); break;
                case 3: _autoLootLegendaries = !_autoLootLegendaries; _status = "AUTO LOOT LEGENDARIES: " + (_autoLootLegendaries ? "ON" : "OFF"); break;
                case 4: _autoLootGems = !_autoLootGems; _status = "AUTO LOOT GEMS: " + (_autoLootGems ? "ON" : "OFF"); break;
                case 5: _autoLootGifts = !_autoLootGifts; _status = "AUTO LOOT GIFTS: " + (_autoLootGifts ? "ON" : "OFF"); break;
                case 6: _autoLootScreams = !_autoLootScreams; _status = "AUTO LOOT SCREAMS: " + (_autoLootScreams ? "ON" : "OFF"); break;
                case 7: _autoLootTrash = !_autoLootTrash; _status = "AUTO LOOT TRASH ITEMS: " + (_autoLootTrash ? "ON" : "OFF"); break;
                case 8: _autoLootMaterials = !_autoLootMaterials; _status = "AUTO LOOT MATERIALS: " + (_autoLootMaterials ? "ON" : "OFF"); break;
                case 9: _autoLootDeathsBreath = !_autoLootDeathsBreath; _status = "AUTO LOOT DEATH'S BREATH: " + (_autoLootDeathsBreath ? "ON" : "OFF"); break;
                case 10: _autoLootTalkToUrshi = !_autoLootTalkToUrshi; _status = "AUTO LOOT TALK TO URSHI: " + (_autoLootTalkToUrshi ? "ON" : "OFF"); break;
                default: return;
            }

            _macroToggleFlashTicks["auto_loot_pickup"] = Environment.TickCount;
            ApplyAutoLootSettingsToPlugin();
            SaveSettings();
        }

        private static int ClampAutoLootNormalRange(int value)
        {
            return Math.Max(s7o_AutoLoot.MinNormalPickupRangeYards,
                Math.Min(s7o_AutoLoot.MaxNormalPickupRangeYards, value));
        }

        private static int ClampAutoLootEventRange(int value)
        {
            return Math.Max(s7o_AutoLoot.MinEventPickupRangeYards,
                Math.Min(s7o_AutoLoot.MaxEventPickupRangeYards, value));
        }

        private string GetAutoLootOptionLabel(int kind, bool installed)
        {
            if (!installed)
                return "NOT INSTALLED";
            if (kind == 0)
                return _autoLootPauseHotkeyCapture ? "PRESS" : CaptureKeyLabel(_autoLootPauseHotkey);
            return GetAutoLootOptionEnabled(kind) ? "ON" : "OFF";
        }

        private bool GetAutoLootOptionEnabled(int kind)
        {
            switch (kind)
            {
                case 0: return _autoLootPauseHotkeyCapture;
                case 1: return _autoLootPrimals;
                case 2: return _autoLootAncients;
                case 3: return _autoLootLegendaries;
                case 4: return _autoLootGems;
                case 5: return _autoLootGifts;
                case 6: return _autoLootScreams;
                case 7: return _autoLootTrash;
                case 8: return _autoLootMaterials;
                case 9: return _autoLootDeathsBreath;
                case 10: return _autoLootTalkToUrshi;
                default: return false;
            }
        }

        private s7o_InventoryAdjustments GetInventoryPlugin()
        {
            if (_inventoryPlugin != null) return _inventoryPlugin;
            _inventoryPlugin = FindPluginByTypeName("s7o_InventoryAdjustments") as s7o_InventoryAdjustments;
            return _inventoryPlugin;
        }

        private void ApplyInventoryDropSettingsToPlugin()
        {
            var plugin = GetInventoryPlugin();
            if (plugin == null)
                return;

            try
            {
                plugin.ConfigureItemDropFeature(
                    _inventoryDropEnabled,
                    _inventoryDropNonAccountLegendaries,
                    _inventoryDropTrash,
                    _inventoryDropGifts,
                    _inventoryDropScreams,
                    _inventoryDropGems);
            }
            catch { }
        }

        private void HandleInventoryDropOptionAction(string action)
        {
            if (string.Equals(action, "inventorydrop:expand", StringComparison.OrdinalIgnoreCase))
            {
                _inventoryDropExpanded = !_inventoryDropExpanded;
                _macroToggleFlashTicks["inventory_drop_feature"] = Environment.TickCount;
                _status = _inventoryDropExpanded ? "ITEM DROP OPTIONS: EXPANDED" : "ITEM DROP OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }

            if (string.Equals(action, "inventorydrop:toggle", StringComparison.OrdinalIgnoreCase))
            {
                _inventoryDropEnabled = !_inventoryDropEnabled;
                _macroToggleFlashTicks["inventory_drop_feature"] = Environment.TickCount;
                _status = "ITEM DROP: " + (_inventoryDropEnabled ? "ON" : "OFF");
                ApplyInventoryDropSettingsToPlugin();
                SaveSettings();
                return;
            }

            const string prefix = "inventorydrop:option:";
            if (!action.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;

            int kind;
            if (!int.TryParse(action.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out kind))
                return;

            switch (kind)
            {
                case 2: _inventoryDropNonAccountLegendaries = !_inventoryDropNonAccountLegendaries; _status = "ITEM DROP NON-BOUND LEGENDARIES: " + (_inventoryDropNonAccountLegendaries ? "ON" : "OFF"); break;
                case 3: _inventoryDropTrash = !_inventoryDropTrash; _status = "ITEM DROP TRASH: " + (_inventoryDropTrash ? "ON" : "OFF"); break;
                case 4: _inventoryDropGifts = !_inventoryDropGifts; _status = "ITEM DROP GIFTS: " + (_inventoryDropGifts ? "ON" : "OFF"); break;
                case 5: _inventoryDropScreams = !_inventoryDropScreams; _status = "ITEM DROP SCREAMS: " + (_inventoryDropScreams ? "ON" : "OFF"); break;
                case 6: _inventoryDropGems = !_inventoryDropGems; _status = "ITEM DROP GEMS: " + (_inventoryDropGems ? "ON" : "OFF"); break;
                default: return;
            }

            _macroToggleFlashTicks["inventory_drop_feature"] = Environment.TickCount;
            ApplyInventoryDropSettingsToPlugin();
            SaveSettings();
        }

        private s7o_Pestilence_RGK GetPestilenceRgkPlugin()
        {
            if (_pestilenceRgkPlugin != null) return _pestilenceRgkPlugin;
            _pestilenceRgkPlugin = FindPluginByTypeName("s7o_Pestilence_RGK") as s7o_Pestilence_RGK;
            return _pestilenceRgkPlugin;
        }

        private void NormalizePestilenceRgkHotkeys()
        {
            if (_pestilenceRgkJuggerHotkeyVk == 0 ||
                _pestilenceRgkJuggerHotkeyVk != _pestilenceRgkOculusHotkeyVk)
                return;

            if (_pestilenceRgkOculusHotkeyVk == 0x20)
                _pestilenceRgkJuggerHotkeyVk = 0x11;
            else
                _pestilenceRgkOculusHotkeyVk = 0x20;
        }

        private void ApplyPestilenceRgkSettingsToPlugin()
        {
            NormalizePestilenceRgkHotkeys();
            var plugin = GetPestilenceRgkPlugin();
            if (plugin == null)
                return;

            try
            {
                plugin.Configure(
                    _pestilenceRgkNormalStacks,
                    _pestilenceRgkPowerStacks,
                    _pestilenceRgkAutoSnap,
                    _pestilenceRgkAutoSiphon,
                    _pestilenceRgkLateRefreshAssist,
                    _pestilenceRgkPrioritizeDebuffed,
                    false, // Retired scan-mode argument; RGK uses unified targeting.
                    _pestilenceRgkIncludeTrash,
                    _pestilenceRgkCursorRestore,
                    _pestilenceRgkTargetRange,
                    _pestilenceRgkJuggerHotkeyEnabled,
                    _pestilenceRgkJuggerHotkeyVk,
                    _pestilenceRgkRgAssist);

                plugin.ConfigureHotkeys(
                    _pestilenceRgkJuggerHotkeyVk,
                    _pestilenceRgkOculusHotkeyVk);

                plugin.FuneraryPickWeaving = _pestilenceRgkWeave;
                plugin.BloodRushPortalAssist = _pestilenceRgkTravel;
                plugin.SpaceCombatEnabled = _pestilenceRgkAutoAssist;
                plugin.ShowTargetLineReticle = _pestilenceRgkShowTargetLineReticle;
                // HUD Menu owns this shared visual so it remains available on every local class.
                plugin.ShowRemoteSiphonPrimaryTargetRing = false;

                plugin.ConfigureZeiCircle(
                    _pestilenceRgkZeiCircle,
                    _pestilenceRgkZeiColorIdx,
                    _pestilenceRgkZeiTone,
                    _pestilenceRgkZeiThickness);
            }
            catch { }
        }

        private void HandleZBarbAutoSnapOptionAction(string action)
        {
            if (string.Equals(action, "zbarb:expand", StringComparison.OrdinalIgnoreCase))
            {
                _zbarbAutoSnapExpanded = !_zbarbAutoSnapExpanded;
                _macroToggleFlashTicks["zbarb_autosnap_plugin"] = Environment.TickCount;
                _status = _zbarbAutoSnapExpanded ? "Z-BARB AUTOSNAP OPTIONS: EXPANDED" : "Z-BARB AUTOSNAP OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }

            if (string.Equals(action, "zbarb:cone:-1", StringComparison.OrdinalIgnoreCase))
            {
                _zbarbAutoSnapConeDegrees = ClampZBarbAutoSnapCone(_zbarbAutoSnapConeDegrees - 1);
            }
            else if (string.Equals(action, "zbarb:cone:+1", StringComparison.OrdinalIgnoreCase))
            {
                _zbarbAutoSnapConeDegrees = ClampZBarbAutoSnapCone(_zbarbAutoSnapConeDegrees + 1);
            }
            else if (string.Equals(action, "zbarb:cone:reset", StringComparison.OrdinalIgnoreCase))
            {
                _zbarbAutoSnapConeDegrees = ZBarbAutoSnapConeDefault;
            }
            else
            {
                return;
            }

            _macroToggleFlashTicks["zbarb_autosnap_plugin"] = Environment.TickCount;
            _status = "Z-BARB AUTOSNAP CONE: " + _zbarbAutoSnapConeDegrees.ToString(CultureInfo.InvariantCulture) + "°";
            ApplyZBarbAutoSnapSettingsToPlugin();
            SaveSettings();
        }


        private void HandlePestilenceRgkOptionAction(string action)
        {
            if (string.Equals(action, "pestilence:expand", StringComparison.OrdinalIgnoreCase))
            {
                _pestilenceRgkExpanded = !_pestilenceRgkExpanded;
                _macroToggleFlashTicks["pestilence_rgk_plugin"] = Environment.TickCount;
                _status = _pestilenceRgkExpanded ? "PESTILENCE RGK OPTIONS: EXPANDED" : "PESTILENCE RGK OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }

            if (string.Equals(action, "pestilence:zei:expand", StringComparison.OrdinalIgnoreCase))
            {
                _pestilenceRgkZeiExpanded = !_pestilenceRgkZeiExpanded;
                _macroToggleFlashTicks["pestilence_rgk_plugin"] = Environment.TickCount;
                _status = _pestilenceRgkZeiExpanded ? "ZEI 50Y CIRCLE OPTIONS: EXPANDED" : "ZEI 50Y CIRCLE OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }

            if (HandlePestilenceZeiStyleAction(action))
                return;

            const string prefix = "pestilence:option:";
            if (!action.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;

            int kind;
            if (!int.TryParse(action.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out kind))
                return;

            switch (kind)
            {
                case 15:
                    _pestilenceRgkAutoSnap = !_pestilenceRgkAutoSnap;
                    _status = "PESTILENCE AUTOSNAP: " + (_pestilenceRgkAutoSnap ? "ON" : "OFF");
                    break;
                case 21:
                    _pestilenceRgkWeave = !_pestilenceRgkWeave;
                    _status = T("help.macro.pestilence_rgk_weave.title", "Funerary Pick weaving") + " " + DisplayText(_pestilenceRgkWeave ? "ON" : "OFF");
                    break;
                case 23:
                    _pestilenceRgkTravel = !_pestilenceRgkTravel;
                    _status = T("help.macro.pestilence_rgk_travel.title", "Blood Rush travel") + " " + DisplayText(_pestilenceRgkTravel ? "ON" : "OFF");
                    break;
                case 22:
                    _pestilenceRgkAutoAssist = !_pestilenceRgkAutoAssist;
                    _status = T("help.macro.pestilence_rgk_auto_assist.title", "Auto Assist") + " " + DisplayText(_pestilenceRgkAutoAssist ? "ON" : "OFF");
                    break;
                case 1:
                    _pestilenceRgkAutoSiphon = !_pestilenceRgkAutoSiphon;
                    _status = "PESTILENCE AUTOSIPHON: " + (_pestilenceRgkAutoSiphon ? "ON" : "OFF");
                    break;
                case 2:
                    _pestilenceRgkNormalStacks = CyclePestilenceRgkStackTarget(_pestilenceRgkNormalStacks);
                    _status = "PESTILENCE NORMAL STACKS: " + _pestilenceRgkNormalStacks.ToString(CultureInfo.InvariantCulture);
                    break;
                case 3:
                    _pestilenceRgkPowerStacks = CyclePestilenceRgkStackTarget(_pestilenceRgkPowerStacks);
                    _status = "PESTILENCE POWER STACKS: " + _pestilenceRgkPowerStacks.ToString(CultureInfo.InvariantCulture);
                    break;
                case 4:
                    _pestilenceRgkLateRefreshAssist = !_pestilenceRgkLateRefreshAssist;
                    _status = "PESTILENCE LATE REFRESH: " + (_pestilenceRgkLateRefreshAssist ? "ON" : "OFF");
                    break;
                case 5:
                    _pestilenceRgkPrioritizeDebuffed = !_pestilenceRgkPrioritizeDebuffed;
                    _status = "PESTILENCE DEBUFF PRIORITY: " + (_pestilenceRgkPrioritizeDebuffed ? "ON" : "OFF");
                    break;
                case 7:
                    _pestilenceRgkIncludeTrash = !_pestilenceRgkIncludeTrash;
                    _status = "PESTILENCE TRASH FALLBACK: " + (_pestilenceRgkIncludeTrash ? "ON" : "OFF");
                    break;
                case 8:
                    _pestilenceRgkTargetRange = CyclePestilenceRgkTargetRange(_pestilenceRgkTargetRange);
                    _status = "PESTILENCE TARGET RANGE: " + _pestilenceRgkTargetRange.ToString(CultureInfo.InvariantCulture) + "y";
                    break;
                case 9:
                    _pestilenceRgkCursorRestore = !_pestilenceRgkCursorRestore;
                    _status = "PESTILENCE CURSOR RESTORE: " + (_pestilenceRgkCursorRestore ? "ON" : "OFF");
                    break;
                case 10:
                    _pestilenceRgkJuggerHotkeyEnabled = !_pestilenceRgkJuggerHotkeyEnabled;
                    _status = "PESTILENCE ELITE CYCLING: " + (_pestilenceRgkJuggerHotkeyEnabled ? "ON" : "OFF");
                    break;
                case 11:
                    BeginPestilenceJuggerHotkeyCapture();
                    return;
                case 20:
                    BeginPestilenceOculusHotkeyCapture();
                    return;
                case 12:
                    _pestilenceRgkRgAssist = !_pestilenceRgkRgAssist;
                    _status = "PESTILENCE RG ASSIST: " + (_pestilenceRgkRgAssist ? "ON" : "OFF");
                    break;
                case 13:
                    _pestilenceRgkShowTargetLineReticle = !_pestilenceRgkShowTargetLineReticle;
                    _status = "PESTILENCE TARGET LINE: " + (_pestilenceRgkShowTargetLineReticle ? "ON" : "OFF");
                    break;
                case 16:
                    _pestilenceRgkZeiCircle = !_pestilenceRgkZeiCircle;
                    _status = "ZEI 50Y CIRCLE: " + (_pestilenceRgkZeiCircle ? "ON" : "OFF");
                    break;
            }

            _macroToggleFlashTicks["pestilence_rgk_plugin"] = Environment.TickCount;
            ApplyPestilenceRgkSettingsToPlugin();
            SaveSettings();
        }


        private bool HandlePestilenceZeiStyleAction(string action)
        {
            const string colorPrefix = "pestilence:zei:color:";
            if (action.StartsWith(colorPrefix, StringComparison.OrdinalIgnoreCase))
            {
                int idx;
                if (!int.TryParse(action.Substring(colorPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                    return false;

                _pestilenceRgkZeiColorIdx = ViClamp(idx, 0, 7);
                _status = "ZEI CIRCLE COLOR: " + PestilenceZeiColorLabel(_pestilenceRgkZeiColorIdx);
            }
            else if (action.StartsWith("pestilence:zei:tone:", StringComparison.OrdinalIgnoreCase))
            {
                int delta = action.EndsWith(":-1", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
                _pestilenceRgkZeiTone = ViClamp(_pestilenceRgkZeiTone + delta, 0, 10);
                _status = "ZEI CIRCLE TONE: " + _pestilenceRgkZeiTone.ToString(CultureInfo.InvariantCulture);
            }
            else if (action.StartsWith("pestilence:zei:thickness:", StringComparison.OrdinalIgnoreCase))
            {
                int delta = action.EndsWith(":-1", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
                _pestilenceRgkZeiThickness = ViClampF(_pestilenceRgkZeiThickness + delta * 0.2f, 0.5f, 8.0f);
                _status = "ZEI CIRCLE THICKNESS: " + FormatVisualFloat(_pestilenceRgkZeiThickness);
            }
            else
            {
                return false;
            }

            _macroToggleFlashTicks["pestilence_rgk_plugin"] = Environment.TickCount;
            ApplyPestilenceRgkSettingsToPlugin();
            SaveSettings();
            return true;
        }

        private void BeginPestilenceJuggerHotkeyCapture()
        {
            if (GetPestilenceRgkPlugin() == null)
            {
                _status = "PESTILENCE RGK PLUGIN NOT FOUND";
                return;
            }

            _pestilenceRgkOculusHotkeyCapture = false;
            _pestilenceRgkJuggerHotkeyCapture = true;
            _status = "PRESS PESTILENCE ELITE CYCLING HOTKEY";
        }

        private void BeginPestilenceOculusHotkeyCapture()
        {
            if (GetPestilenceRgkPlugin() == null)
            {
                _status = "PESTILENCE RGK PLUGIN NOT FOUND";
                return;
            }

            _pestilenceRgkJuggerHotkeyCapture = false;
            _pestilenceRgkOculusHotkeyCapture = true;
            _status = T("hud.text.press_pestilence_oculus_teleport_hotkey", "Auto Assist hotkey — Press a key");
        }

        private string GetInventoryDropOptionLabel(int kind, bool installed)
        {
            if (!installed)
                return "NOT INSTALLED";
            return GetInventoryDropOptionEnabled(kind) ? "ON" : "OFF";
        }

        private bool GetInventoryDropOptionEnabled(int kind)
        {
            switch (kind)
            {
                case 2: return _inventoryDropNonAccountLegendaries;
                case 3: return _inventoryDropTrash;
                case 4: return _inventoryDropGifts;
                case 5: return _inventoryDropScreams;
                case 6: return _inventoryDropGems;
                default: return false;
            }
        }

        private string GetPestilenceOptionLabel(int kind, bool installed)
        {
            if (!installed)
                return "NOT INSTALLED";

            switch (kind)
            {
                case 15: return _pestilenceRgkAutoSnap ? "ON" : "OFF";
                case 1: return _pestilenceRgkAutoSiphon ? "ON" : "OFF";
                case 21: return _pestilenceRgkWeave ? "ON" : "OFF";
                case 23: return _pestilenceRgkTravel ? "ON" : "OFF";
                case 22: return _pestilenceRgkAutoAssist ? "ON" : "OFF";
                case 2: return _pestilenceRgkNormalStacks.ToString(CultureInfo.InvariantCulture);
                case 3: return _pestilenceRgkPowerStacks.ToString(CultureInfo.InvariantCulture);
                case 4: return _pestilenceRgkLateRefreshAssist ? "ON" : "OFF";
                case 5: return _pestilenceRgkPrioritizeDebuffed ? "ON" : "OFF";
                case 7: return _pestilenceRgkIncludeTrash ? "ON" : "OFF";
                case 8: return _pestilenceRgkTargetRange.ToString(CultureInfo.InvariantCulture) + "y";
                case 9: return _pestilenceRgkCursorRestore ? "ON" : "OFF";
                case 10: return _pestilenceRgkJuggerHotkeyEnabled ? "ON" : "OFF";
                case 11: return _pestilenceRgkJuggerHotkeyCapture ? "PRESS" : AutoSkillVirtualKeyLabel(_pestilenceRgkJuggerHotkeyVk);
                case 20: return _pestilenceRgkOculusHotkeyCapture ? "PRESS" : AutoSkillVirtualKeyLabel(_pestilenceRgkOculusHotkeyVk);
                case 12: return _pestilenceRgkRgAssist ? "ON" : "OFF";
                case 13: return _pestilenceRgkShowTargetLineReticle ? "ON" : "OFF";
                case 16: return _pestilenceRgkZeiCircle ? "ON" : "OFF";
                case 17: return PestilenceZeiColorLabel(_pestilenceRgkZeiColorIdx);
                case 18: return _pestilenceRgkZeiTone.ToString(CultureInfo.InvariantCulture);
                case 19: return FormatVisualFloat(_pestilenceRgkZeiThickness);
            }

            return "";
        }

        private string PestilenceZeiColorLabel(int idx)
        {
            switch (ViClamp(idx, 0, 7))
            {
                case 0: return "Red";
                case 1: return "Orange";
                case 2: return "Yellow";
                case 3: return "Green";
                case 4: return "Blue";
                case 5: return "Purple";
                case 6: return "White";
                case 7: return "Black";
            }
            return "Purple";
        }

        private bool GetPestilenceOptionEnabled(int kind)
        {
            switch (kind)
            {
                case 15: return _pestilenceRgkAutoSnap;
                case 1: return _pestilenceRgkAutoSiphon;
                case 21: return _pestilenceRgkWeave;
                case 23: return _pestilenceRgkTravel;
                case 22: return _pestilenceRgkAutoAssist;
                case 4: return _pestilenceRgkLateRefreshAssist;
                case 5: return _pestilenceRgkPrioritizeDebuffed;
                case 7: return _pestilenceRgkIncludeTrash;
                case 9: return _pestilenceRgkCursorRestore;
                case 10: return _pestilenceRgkJuggerHotkeyEnabled;
                case 11: return _pestilenceRgkJuggerHotkeyCapture;
                case 20: return _pestilenceRgkOculusHotkeyCapture;
                case 12: return _pestilenceRgkRgAssist;
                case 13: return _pestilenceRgkShowTargetLineReticle;
                case 16: return _pestilenceRgkZeiCircle;
                case 17:
                case 18:
                case 19: return true;
            }
            return true;
        }

        private string GetPestilenceRgkStackLabel(int kind)
        {
            int stacks = kind == 2 ? _pestilenceRgkPowerStacks : _pestilenceRgkNormalStacks;
            return stacks.ToString(CultureInfo.InvariantCulture);
        }

        private int CyclePestilenceRgkStackTarget(int current)
        {
            current = ClampPestilenceRgkStackTarget(current);
            return current >= 10 ? 1 : current + 1;
        }

        private int ClampPestilenceRgkStackTarget(int value)
        {
            if (value < 1) return 1;
            if (value > 10) return 10;
            return value;
        }

        private int CyclePestilenceRgkTargetRange(int current)
        {
            current = ClampPestilenceRgkTargetRange(current);
            current += 5;
            return current > 90 ? 15 : current;
        }

        private int ClampPestilenceRgkTargetRange(int value)
        {
            if (value < 15) return 15;
            if (value > 90) return 90;
            return ((value + 2) / 5) * 5;
        }

        private s7o_Inarius_RGK GetInariusRgkPlugin()
        {
            if (_inariusRgkPlugin != null) return _inariusRgkPlugin;
            _inariusRgkPlugin = FindPluginByTypeName("s7o_Inarius_RGK") as s7o_Inarius_RGK;
            return _inariusRgkPlugin;
        }

        private void ApplyInariusRgkSettingsToPlugin()
        {
            var plugin = GetInariusRgkPlugin();
            if (plugin == null)
                return;

            try
            {
                plugin.Configure(
                    _inariusRgkNormalStacks,
                    _inariusRgkPowerStacks,
                    _inariusRgkAutoSnap,
                    _inariusRgkAutoSiphon,
                    _inariusRgkLateRefreshAssist,
                    _inariusRgkPrioritizeDebuffed,
                    _inariusRgkAggressiveScan,
                    _inariusRgkIncludeTrash,
                    _inariusRgkCursorRestore,
                    17,
                    _inariusRgkJuggerHotkeyEnabled,
                    _inariusRgkJuggerHotkeyVk,
                    _inariusRgkRgAssist);

                plugin.ShowRangeIndicator = _inariusRgkShowRangeIndicator;
                plugin.ShowTargetLineReticle = _inariusRgkShowTargetLineReticle;
                // HUD Menu owns this shared visual so it remains available on every local class.
                plugin.ShowRemoteSiphonPrimaryTargetRing = false;
            }
            catch { }
        }

        private void HandleInariusRgkOptionAction(string action)
        {
            if (string.Equals(action, "inarius:expand", StringComparison.OrdinalIgnoreCase))
            {
                _inariusRgkExpanded = !_inariusRgkExpanded;
                _macroToggleFlashTicks["inarius_rgk_plugin"] = Environment.TickCount;
                _status = _inariusRgkExpanded ? "INARIUS RGK OPTIONS: EXPANDED" : "INARIUS RGK OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }

            const string prefix = "inarius:option:";
            if (!action.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;

            int kind;
            if (!int.TryParse(action.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out kind))
                return;

            switch (kind)
            {
                case 15:
                    _inariusRgkAutoSnap = !_inariusRgkAutoSnap;
                    _status = "INARIUS AUTOSNAP: " + (_inariusRgkAutoSnap ? "ON" : "OFF");
                    break;
                case 1:
                    _inariusRgkAutoSiphon = !_inariusRgkAutoSiphon;
                    _status = "INARIUS AUTOSIPHON: " + (_inariusRgkAutoSiphon ? "ON" : "OFF");
                    break;
                case 2:
                    _inariusRgkNormalStacks = CyclePestilenceRgkStackTarget(_inariusRgkNormalStacks);
                    _status = "INARIUS NORMAL STACKS: " + _inariusRgkNormalStacks.ToString(CultureInfo.InvariantCulture);
                    break;
                case 3:
                    _inariusRgkPowerStacks = CyclePestilenceRgkStackTarget(_inariusRgkPowerStacks);
                    _status = "INARIUS POWER STACKS: " + _inariusRgkPowerStacks.ToString(CultureInfo.InvariantCulture);
                    break;
                case 4:
                    _inariusRgkLateRefreshAssist = !_inariusRgkLateRefreshAssist;
                    _status = "INARIUS LATE REFRESH: " + (_inariusRgkLateRefreshAssist ? "ON" : "OFF");
                    break;
                case 5:
                    _inariusRgkPrioritizeDebuffed = !_inariusRgkPrioritizeDebuffed;
                    _status = "INARIUS DEBUFF PRIORITY: " + (_inariusRgkPrioritizeDebuffed ? "ON" : "OFF");
                    break;
                case 6:
                    _inariusRgkAggressiveScan = !_inariusRgkAggressiveScan;
                    _status = "INARIUS AGGRESSIVE SCAN: " + (_inariusRgkAggressiveScan ? "ON" : "OFF");
                    break;
                case 7:
                    _inariusRgkIncludeTrash = !_inariusRgkIncludeTrash;
                    _status = "INARIUS TRASH FALLBACK: " + (_inariusRgkIncludeTrash ? "ON" : "OFF");
                    break;
                case 9:
                    _inariusRgkCursorRestore = !_inariusRgkCursorRestore;
                    _status = "INARIUS CURSOR RESTORE: " + (_inariusRgkCursorRestore ? "ON" : "OFF");
                    break;
                case 13:
                    _inariusRgkShowRangeIndicator = !_inariusRgkShowRangeIndicator;
                    _status = "INARIUS RANGE INDICATOR: " + (_inariusRgkShowRangeIndicator ? "ON" : "OFF");
                    break;
                case 14:
                    _inariusRgkShowTargetLineReticle = !_inariusRgkShowTargetLineReticle;
                    _status = "INARIUS TARGET LINE: " + (_inariusRgkShowTargetLineReticle ? "ON" : "OFF");
                    break;
                case 10:
                    _inariusRgkJuggerHotkeyEnabled = !_inariusRgkJuggerHotkeyEnabled;
                    _status = "INARIUS ELITE CYCLING: " + (_inariusRgkJuggerHotkeyEnabled ? "ON" : "OFF");
                    break;
                case 11:
                    BeginInariusJuggerHotkeyCapture();
                    return;
                case 12:
                    _inariusRgkRgAssist = !_inariusRgkRgAssist;
                    _status = "INARIUS RG ASSIST: " + (_inariusRgkRgAssist ? "ON" : "OFF");
                    break;
            }

            _macroToggleFlashTicks["inarius_rgk_plugin"] = Environment.TickCount;
            ApplyInariusRgkSettingsToPlugin();
            SaveSettings();
        }

        private void BeginInariusJuggerHotkeyCapture()
        {
            if (GetInariusRgkPlugin() == null)
            {
                _status = "INARIUS RGK PLUGIN NOT FOUND";
                return;
            }

            _inariusRgkJuggerHotkeyCapture = true;
            _status = "PRESS INARIUS ELITE CYCLING HOTKEY";
        }

        private string GetInariusOptionLabel(int kind, bool installed)
        {
            if (!installed)
                return "NOT INSTALLED";

            switch (kind)
            {
                case 15: return _inariusRgkAutoSnap ? "ON" : "OFF";
                case 1: return _inariusRgkAutoSiphon ? "ON" : "OFF";
                case 2: return _inariusRgkNormalStacks.ToString(CultureInfo.InvariantCulture);
                case 3: return _inariusRgkPowerStacks.ToString(CultureInfo.InvariantCulture);
                case 4: return _inariusRgkLateRefreshAssist ? "ON" : "OFF";
                case 5: return _inariusRgkPrioritizeDebuffed ? "ON" : "OFF";
                case 6: return _inariusRgkAggressiveScan ? "ON" : "OFF";
                case 7: return _inariusRgkIncludeTrash ? "ON" : "OFF";
                case 9: return _inariusRgkCursorRestore ? "ON" : "OFF";
                case 13: return _inariusRgkShowRangeIndicator ? "ON" : "OFF";
                case 14: return _inariusRgkShowTargetLineReticle ? "ON" : "OFF";
                case 10: return _inariusRgkJuggerHotkeyEnabled ? "ON" : "OFF";
                case 11: return _inariusRgkJuggerHotkeyCapture ? "PRESS" : AutoSkillVirtualKeyLabel(_inariusRgkJuggerHotkeyVk);
                case 12: return _inariusRgkRgAssist ? "ON" : "OFF";
            }

            return "";
        }

        private bool GetInariusOptionEnabled(int kind)
        {
            switch (kind)
            {
                case 15: return _inariusRgkAutoSnap;
                case 1: return _inariusRgkAutoSiphon;
                case 4: return _inariusRgkLateRefreshAssist;
                case 5: return _inariusRgkPrioritizeDebuffed;
                case 6: return _inariusRgkAggressiveScan;
                case 7: return _inariusRgkIncludeTrash;
                case 9: return _inariusRgkCursorRestore;
                case 13: return _inariusRgkShowRangeIndicator;
                case 14: return _inariusRgkShowTargetLineReticle;
                case 10: return _inariusRgkJuggerHotkeyEnabled;
                case 11: return _inariusRgkJuggerHotkeyCapture;
                case 12: return _inariusRgkRgAssist;
            }
            return true;
        }

        private s7o_AutoSkill GetAutoSkillPlugin()
        {
            if (_autoSkillPlugin != null) return _autoSkillPlugin;
            _autoSkillPlugin = FindPluginByTypeName("s7o_AutoSkill") as s7o_AutoSkill;
            return _autoSkillPlugin;
        }

        private bool GetMacroEnabled(string code, bool isBuff)
        {
            var ask = GetAutoSkillPlugin();
            if (ask == null) return false;
            try { return isBuff ? ask.GetBuffProfileEnabled(code) : ask.GetConditionalProfileEnabled(code); }
            catch { return false; }
        }

        private void ToggleMacro(string code, bool isBuff)
        {
            var ask = GetAutoSkillPlugin();
            if (ask == null) { _status = "AUTOSKILL PLUGIN NOT FOUND"; return; }
            try
            {
                bool newState = isBuff ? ask.ToggleBuffProfile(code) : ask.ToggleConditionalProfile(code);
                _macroToggleFlashTicks[code] = Environment.TickCount;
                _status = code + ": " + (newState ? "ENABLED" : "DISABLED");
            }
            catch (Exception ex) { _status = "MACRO TOGGLE ERROR: " + ex.Message; }
        }

        private void BeginAutoSkillKeybindCapture(int slot)
        {
            if (slot < 0 || _autoSkillBindActions == null || slot >= _autoSkillBindActions.Length)
                return;

            if (GetAutoSkillPlugin() == null)
            {
                _status = "AUTOSKILL PLUGIN NOT FOUND";
                return;
            }

            ActionKey action = _autoSkillBindActions[slot];
            if (action == ActionKey.LeftSkill || action == ActionKey.RightSkill)
            {
                _status = AutoSkillBindSlotName(slot) + " USES MOUSE CLICK";
                return;
            }

            _autoSkillKeybindCaptureSlot = slot;
            _status = "PRESS AUTOSKILL KEY FOR " + AutoSkillBindSlotName(slot) + " (CTRL+BACKSPACE FOR AUTO)";
        }

        private void ApplyAutoSkillKeybindFromCapturedKey(int slot, Key key)
        {
            if (slot < 0 || _autoSkillBindActions == null || slot >= _autoSkillBindActions.Length)
                return;

            var ask = GetAutoSkillPlugin();
            if (ask == null)
            {
                _status = "AUTOSKILL PLUGIN NOT FOUND";
                return;
            }

            ushort virtualKey;
            if (!TryGetVirtualKeyFromDirectInputKey(key, out virtualKey))
            {
                _status = "UNSUPPORTED AUTOSKILL KEY";
                return;
            }

            ActionKey action = _autoSkillBindActions[slot];
            try
            {
                if (ask.SetCastVirtualKey(action, virtualKey))
                {
                    _status = "AUTOSKILL " + AutoSkillBindSlotName(slot) + " SET TO " + AutoSkillVirtualKeyLabel(virtualKey);
                    SaveSettings();
                    RequestPluginCacheRefresh();
                }
                else
                {
                    _status = "AUTOSKILL KEYBIND NOT SET";
                }
            }
            catch (Exception ex)
            {
                _status = "AUTOSKILL KEYBIND ERROR: " + ex.Message;
            }
        }

        private bool TryGetVirtualKeyFromDirectInputKey(Key key, out ushort virtualKey)
        {
            virtualKey = 0;

            Keys winKey = KeyToWinKeys(key);
            if (winKey == Keys.None)
                return false;

            int value = (int)winKey;
            if (value <= 0 || value > ushort.MaxValue)
                return false;

            virtualKey = (ushort)value;
            return true;
        }

        private string GetAutoSkillKeybindButtonLabel(int slot)
        {
            if (slot < 0 || _autoSkillBindActions == null || slot >= _autoSkillBindActions.Length)
                return "?";

            ActionKey action = _autoSkillBindActions[slot];
            if (action == ActionKey.LeftSkill)
                return "LMB";

            if (action == ActionKey.RightSkill)
                return "RMB";

            var ask = GetAutoSkillPlugin();
            ushort vk = 0;

            try
            {
                if (ask != null)
                    vk = ask.GetCastVirtualKey(action);
            }
            catch { }

            if (vk == 0)
                vk = AutoSkillDefaultVirtualKeyForSlot(slot);

            return AutoSkillVirtualKeyLabel(vk);
        }

        private ushort AutoSkillDefaultVirtualKeyForSlot(int slot)
        {
            switch (slot)
            {
                case 0: return 0x31;
                case 1: return 0x32;
                case 2: return 0x33;
                case 3: return 0x34;
                case 4: return 0x51;
                default: return 0;
            }
        }

        private string AutoSkillBindSlotName(int slot)
        {
            if (_autoSkillBindSlotLabels != null && slot >= 0 && slot < _autoSkillBindSlotLabels.Length)
                return _autoSkillBindSlotLabels[slot];

            return "SLOT " + slot.ToString(CultureInfo.InvariantCulture);
        }

        private string AutoSkillVirtualKeyLabel(ushort virtualKey)
        {
            if (virtualKey == 0)
                return "NONE";

            Keys key = (Keys)virtualKey;

            if (key >= Keys.D0 && key <= Keys.D9)
                return ((int)key - (int)Keys.D0).ToString(CultureInfo.InvariantCulture);

            if (key >= Keys.A && key <= Keys.Z)
                return key.ToString();

            if (key >= Keys.F1 && key <= Keys.F12)
                return key.ToString();

            switch (key)
            {
                case Keys.NumPad0: return "NUM0";
                case Keys.NumPad1: return "NUM1";
                case Keys.NumPad2: return "NUM2";
                case Keys.NumPad3: return "NUM3";
                case Keys.NumPad4: return "NUM4";
                case Keys.NumPad5: return "NUM5";
                case Keys.NumPad6: return "NUM6";
                case Keys.NumPad7: return "NUM7";
                case Keys.NumPad8: return "NUM8";
                case Keys.NumPad9: return "NUM9";
                case Keys.Multiply: return "NUM*";
                case Keys.Divide: return "NUM/";
                case Keys.Subtract: return "NUM-";
                case Keys.Add: return "NUM+";
                case Keys.Decimal: return "NUM.";
                case Keys.Space: return "SPACE";
                case Keys.Tab: return "TAB";
                case Keys.Return: return "ENTER";
                case Keys.Back: return "BACK";
                case Keys.Insert: return "INS";
                case Keys.Delete: return "DEL";
                case Keys.Home: return "HOME";
                case Keys.End: return "END";
                case Keys.Up: return "UP";
                case Keys.Down: return "DOWN";
                case Keys.Left: return "LEFT";
                case Keys.Right: return "RIGHT";
                case Keys.OemOpenBrackets: return "[";
                case Keys.OemCloseBrackets: return "]";
                case Keys.OemMinus: return "-";
                case Keys.Oemplus: return "=";
                case Keys.Oemcomma: return ",";
                case Keys.OemPeriod: return ".";
                case Keys.OemQuestion: return "/";
                case Keys.OemSemicolon: return ";";
                case Keys.OemQuotes: return "'";
                case Keys.Oemtilde: return "`";
                case Keys.OemPipe: return "\\";
                case Keys.ShiftKey: return "SHIFT";
                case Keys.ControlKey: return "CTRL";
                case Keys.Menu: return "ALT";
                default: return CompactKeyName(key.ToString()).ToUpperInvariant();
            }
        }

        private void SetAutoGemSpecificScrollFromCursorY(float cursorY)
        {
            if (_autoGemSpecificScrollTrack.Height <= 0f || _autoGemSpecificMaxScroll <= 0)
                return;

            RectangleF track = _autoGemSpecificScrollTrack;
            RectangleF thumb = _autoGemSpecificScrollThumb;

            float thumbH = thumb.IsEmpty ? 24f : thumb.Height;
            float movable = Math.Max(1f, track.Height - thumbH);

            float local = cursorY - track.Top - _autoGemSpecificScrollDragOffsetY;
            float t = local / movable;

            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;

            int old = _autoGemSpecificScroll;
            _autoGemSpecificScroll = ClampAutoGemSpecificScroll((int)Math.Round(t * _autoGemSpecificMaxScroll));
            if (_autoGemSpecificScroll != old)
                MarkLayoutDirty();
        }

        private void JumpAutoGemSpecificScrollToCursorY(float cursorY)
        {
            if (_autoGemSpecificScrollTrack.Height <= 0f || _autoGemSpecificMaxScroll <= 0)
                return;

            RectangleF track = _autoGemSpecificScrollTrack;
            RectangleF thumb = _autoGemSpecificScrollThumb;

            float thumbH = thumb.IsEmpty ? 24f : thumb.Height;
            float movable = Math.Max(1f, track.Height - thumbH);

            float local = cursorY - track.Top - (thumbH * 0.5f);
            float t = local / movable;

            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;

            int old = _autoGemSpecificScroll;
            _autoGemSpecificScroll = ClampAutoGemSpecificScroll((int)Math.Round(t * _autoGemSpecificMaxScroll));
            if (_autoGemSpecificScroll != old)
                MarkLayoutDirty();
        }

        private void EnsureAutoGemSpecificScrollIncludesCurrentGem()
        {
            try
            {
                string selected = s7o_AutoGemUpgradeState.AutoGemSpecificName ?? string.Empty;

                int idx = 0;
                if (!s7o_AutoGemUpgradeState.IsManualSpecificGem(selected))
                {
                    int gemIndex = Array.FindIndex(AutoGemNames, name => string.Equals(name, selected, StringComparison.OrdinalIgnoreCase));
                    if (gemIndex < 0)
                        return;
                    idx = gemIndex + 1;
                }

                // Approximate visible rows with enlarged list.
                const int visibleRows = 6;

                if (idx < _autoGemSpecificScroll)
                    _autoGemSpecificScroll = idx;
                else if (idx >= _autoGemSpecificScroll + visibleRows)
                    _autoGemSpecificScroll = Math.Max(0, idx - visibleRows + 1);
            }
            catch { }
        }

        private static string AutoGemModeText(int mode)
        {
            switch (mode)
            {
                case 0: return "AUTO";
                case 1: return "LOWEST";
                case 2: return "HIGHEST";
                case 3: return "FAST 150";
                case 4: return "SPECIFIC";
                default: return "AUTO";
            }
        }

        private static string AutoGemAnchorText(int remaining)
        {
            return remaining == 4 ? "4TH" : "3RD";
        }

        private void DrawTogglesPage(MenuLayout l)
        {
            _togglesHitRects.Clear();

            // Match PLUGINS page structure: left nav pane + right detail pane.
            // Do not draw the outer content pane here; it creates an unwanted extra layer.
            RectangleF nav    = l.LeftPane;
            RectangleF detail = l.MainPane;

            _bPane.DrawRectangle(nav.Left, nav.Top, nav.Width, nav.Height);
            _bPaneBorder.DrawRectangle(nav.Left, nav.Top, nav.Width, nav.Height);

            _bPane.DrawRectangle(detail.Left, detail.Top, detail.Width, detail.Height);
            _bPaneBorder.DrawRectangle(detail.Left, detail.Top, detail.Width, detail.Height);

            float y = nav.Top + 14f;
            for (int i = 0; i < ToggleCategoryOrder.Length; i++)
            {
                RectangleF btn = new RectangleF(nav.Left + 10f, y, nav.Width - 20f, 30f);
                DrawTogglesCategoryButton(btn, ToggleCategoryOrder[i]);
                y += 36f;
            }

            DrawToggleCategoryDetail(detail);
        }

        private void DrawTogglesCategoryButton(RectangleF r, ToggleCategory cat)
        {
            bool active = _activeToggleCategory == cat;
            DrawGlossButton(r, ToggleCategoryLabel(cat), active, false, false); // compact=false = same large font as Plugins nav
            RegisterToggleHit("toggles:cat:" + ((int)cat).ToString(CultureInfo.InvariantCulture), r);
        }

        private void DrawToggleCategoryDetail(RectangleF detail)
        {
            switch (_activeToggleCategory)
            {
                case ToggleCategory.Visual:    DrawToggleVisualCategory(detail);    break;
                case ToggleCategory.Macros:    DrawToggleMacrosCategory(detail);    break;
                case ToggleCategory.TtsAlerts: DrawToggleTtsAlertsCategory(detail); break;
                default: DrawToggleVisualCategory(detail); break;
            }
        }


        private void DrawTogglePluginButtonRow(RectangleF r, string title, string description, string actionKey, params string[] typeNames)
        {
            SetHoverHelpContext(actionKey,DisplayText(title));
            RegisterHoverHelp("row",r);
            IPlugin plugin = FindPluginByTypeName(typeNames);
            bool installed = plugin != null;
            bool enabled   = installed && SafePluginEnabled(plugin);

            (enabled ? _bRow : _bRowAlt).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float stateW = 146f;
            RectangleF stateR = new RectangleF(
                r.Right - stateW - 8f, r.Top + 6f, stateW, Math.Max(34f, r.Height - 12f));

            float textX = r.Left + 12f;
            float textRight = stateR.Left - 12f;
            float textW = Math.Max(40f, textRight - textX);

            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                title, textX, r.Top + 8f, textW);

            if (!string.IsNullOrWhiteSpace(description))
            {
                string[] lines = WrapToggleDescription(description, ApproxCharsForToggleDescription(textW), 3);
                if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 29f);
                if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
                if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);
            }

            string state = installed ? (enabled ? "ON" : "OFF") : "NOT INSTALLED";
            DrawGlossButton(stateR, state, enabled, false, false);

            // Only the right-side button is clickable.
            if (installed && !string.IsNullOrWhiteSpace(actionKey))
                RegisterToggleHit(actionKey, stateR);
        }


        // ── VISUAL page index scrollbar helpers (mirrors MACROS pattern) ──────────

        private void ClampVisualScroll()
        {
            _visualScroll = ClampIndexScrollValue(_visualScroll, _visualTotalItems, _visualVisibleItems);
        }

        private void ScrollVisualBy(int delta)
        {
            ScrollIndexBy(ref _visualScroll, delta, _visualTotalItems, _visualVisibleItems);
        }

        private void DragVisualScrollThumbToCursor(float cursorY)
        {
            if (MaxIndexScroll(_visualTotalItems, _visualVisibleItems) <= 0 || _visualScrollTrackRect.Height <= 0f)
                return;

            RectangleF thumb = GetIndexScrollThumbRect(_visualScrollTrackRect, _visualTotalItems, _visualVisibleItems, _visualScroll);
            if (_visualScrollTrackRect.Height - thumb.Height <= 0f)
                return;

            DragIndexScrollThumbToCursor(ref _visualScroll, _visualScrollTrackRect, _visualTotalItems, _visualVisibleItems, cursorY, _visualScrollDragOffsetY);
        }

        private void DrawPluginsStyleVisualScrollbar(RectangleF detail)
        {
            LayoutPluginsStyleScrollbar(detail, ref _visualScrollUpRect, ref _visualScrollDownRect, ref _visualScrollTrackRect);
            DrawPluginsStyleIndexScrollbar(
                _visualScrollUpRect, _visualScrollDownRect, _visualScrollTrackRect, ref _visualScrollThumbRect,
                _visualTotalItems, _visualVisibleItems, _visualScroll, _draggingVisualThumb,
                _lastVisualScrollUpTick, _lastVisualScrollDownTick);
        }


        // ════════════════════════════════════════════════════════════════════════
        // VISUAL COLOR PALETTE
        // ════════════════════════════════════════════════════════════════════════

        private static readonly Color[] VisualPicker8 =
        {
            Color.FromArgb(255, 220,  48,  42),
            Color.FromArgb(255, 255, 142,  36),
            Color.FromArgb(255, 255, 214,  42),
            Color.FromArgb(255,  60, 220,  70),
            Color.FromArgb(255,  50, 160, 255),
            Color.FromArgb(255, 150,  85, 255),
            Color.FromArgb(255, 235, 235, 235),
            Color.FromArgb(255,  15,  18,  20)
        };

        private static int ViClamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static float ViClampF(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static float NextPlayerCircleYards(float current, int direction)
        {
            if (direction > 0)
            {
                if (current < 25f)
                    return Math.Min(25f, current + 1f);

                return current + 5f;
            }

            if (direction < 0)
            {
                if (current <= 25f)
                    return Math.Max(1f, current - 1f);

                float next = current - 5f;
                if (next < 25f)
                    next = 25f;

                return next;
            }

            return current;
        }

        private static byte ViClampByte(int value)
        {
            if (value < 0)   return 0;
            if (value > 255) return 255;
            return (byte)value;
        }

        private Color GetVisualPickerColorToned(int idx, int tone)
        {
            idx  = ViClamp(idx,  0, VisualPicker8.Length - 1);
            tone = ViClamp(tone, 0, 10);
            Color c = VisualPicker8[idx];
            float factor = 0.45f + tone * 0.11f;
            return Color.FromArgb(255,
                ViClampByte((int)(c.R * factor)),
                ViClampByte((int)(c.G * factor)),
                ViClampByte((int)(c.B * factor)));
        }

        private void EnsureVisualPickerBrushes()
        {
            try
            {
                if (_visualPickerFillBrushes[0, 0] != null && _visualPickerShadowBrushes[0, 0] != null)
                    return;

                for (int colorIdx = 0; colorIdx < 8; colorIdx++)
                {
                    for (int tone = 0; tone <= 10; tone++)
                    {
                        Color col = GetVisualPickerColorToned(colorIdx, tone);
                        Color shadowCol = GetVisualPickerColorToned(colorIdx, Math.Max(0, tone - 4));
                        _visualPickerFillBrushes[colorIdx, tone] = Hud.Render.CreateBrush(245, col.R, col.G, col.B, 0);
                        _visualPickerShadowBrushes[colorIdx, tone] = Hud.Render.CreateBrush(185, shadowCol.R, shadowCol.G, shadowCol.B, 0);
                    }
                }

                _visualPickerEdgeSelected = Hud.Render.CreateBrush(255, 220, 255, 220, 2.2f);
                _visualPickerEdgeNormal   = Hud.Render.CreateBrush(255, 20, 20, 20, 1.0f);
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════════════════
        // VISUAL OUTLINED DRAW HELPERS
        // ════════════════════════════════════════════════════════════════════════

        private IBrush GetVisualBrush(int alpha, int r, int g, int b, float width)
        {
            width = ViClampF(width, 0f, 32f);

            string key =
                alpha.ToString(CultureInfo.InvariantCulture) + ":" +
                r.ToString(CultureInfo.InvariantCulture) + ":" +
                g.ToString(CultureInfo.InvariantCulture) + ":" +
                b.ToString(CultureInfo.InvariantCulture) + ":" +
                width.ToString("0.00", CultureInfo.InvariantCulture);

            IBrush brush;
            if (!_visualBrushCache.TryGetValue(key, out brush) || brush == null)
            {
                brush = Hud.Render.CreateBrush(alpha, r, g, b, width);
                _visualBrushCache[key] = brush;
            }

            return brush;
        }

        private void DrawWorldEllipseOutlined(IWorldCoordinate world, float yards, Color color, float thickness, int alpha, float outlineExtra = 2.2f)
        {
            if (world == null) return;

            yards        = ViClampF(yards,        1f, 120f);
            thickness    = ViClampF(thickness,    0.5f, 12f);
            outlineExtra = ViClampF(outlineExtra, 1.0f, 6.0f);

            try
            {
                GetVisualBrush(Math.Min(240, alpha), 0, 0, 0, thickness + outlineExtra)
                    .DrawWorldEllipse(yards, -1, world);

                GetVisualBrush(alpha, color.R, color.G, color.B, thickness)
                    .DrawWorldEllipse(yards, -1, world);
            }
            catch { }
        }

        private void DrawScreenLineOutlined(float x1, float y1, float x2, float y2, Color color, float thickness, int alpha)
        {
            thickness = ViClampF(thickness, 0.5f, 12f);

            try
            {
                GetVisualBrush(Math.Min(245, alpha), 0, 0, 0, thickness + 2.4f)
                    .DrawLine(x1, y1, x2, y2);

                GetVisualBrush(alpha, color.R, color.G, color.B, thickness)
                    .DrawLine(x1, y1, x2, y2);
            }
            catch { }
        }

        private void DrawScreenEllipseOutlined(float cx, float cy, float rx, float ry, Color color, float thickness, int alpha)
        {
            rx        = Math.Max(1f, rx);
            ry        = Math.Max(1f, ry);
            thickness = ViClampF(thickness, 0.5f, 12f);

            try
            {
                GetVisualBrush(Math.Min(245, alpha), 0, 0, 0, thickness + 2.2f)
                    .DrawEllipse(cx, cy, rx, ry);

                GetVisualBrush(alpha, color.R, color.G, color.B, thickness)
                    .DrawEllipse(cx, cy, rx, ry);
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════════════════
        // VISUAL WORLD OVERLAYS (PaintWorld)
        // ════════════════════════════════════════════════════════════════════════

        private void DrawVisualWorldOverlays()
        {
            if (_visGuardianSentryEnabled || _guardianSentryDefaultDecoratorStates.Count != 0)
                UpdateDefaultSentryTimerSuppression();

            if (!_visPlayerCircleEnabled &&
                !_visMouseCircleEnabled &&
                !_visMinionCirclesEnabled &&
                !_visGuardianSentryEnabled)
            {
                return;
            }

            if (_visPlayerCircleEnabled && Hud.Game.Me != null && Hud.Game.Me.FloorCoordinate != null)
            {
                DrawWorldEllipseOutlined(
                    Hud.Game.Me.FloorCoordinate,
                    _visPlayerCircleYards,
                    GetVisualPickerColorToned(_visPlayerCircleColorIdx, _visPlayerCircleTone),
                    _visPlayerCircleThickness, 230);
            }

            if (_visMouseCircleEnabled)
            {
                try
                {
                    var sc = Hud.Window.CreateScreenCoordinate(Hud.Window.CursorX, Hud.Window.CursorY);
                    var wc = sc.ToWorldCoordinate();
                    if (wc != null)
                        DrawWorldEllipseOutlined(wc, _visMouseCircleYards,
                            GetVisualPickerColorToned(_visMouseCircleColorIdx, _visMouseCircleTone),
                            _visMouseCircleThickness, 230);
                }
                catch { }
            }

            if (_visMinionCirclesEnabled && Hud.Game.AliveMonsters != null)
            {
                Color mc = GetVisualPickerColorToned(_visMinionColorIdx, _visMinionTone);
                foreach (IMonster m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || !m.IsElite || m.FloorCoordinate == null) continue;
                    if (m.Rarity == ActorRarity.Champion || m.Rarity == ActorRarity.Rare) continue;
                    DrawWorldEllipseOutlined(m.FloorCoordinate, 3.0f, mc, _visMinionThickness, 210);
                }
            }

            DrawGuardianSentryCircles();
        }

        private void DrawGuardianSentryCircles()
        {
            if (!_visGuardianSentryEnabled || Hud.Game.Actors == null) return;
            Color c = GetVisualPickerColorToned(_visGuardianSentryColorIdx, _visGuardianSentryTone);
            EnsureGuardianSentryTimer(c);

            foreach (var actor in Hud.Game.Actors)
            {
                if (actor == null || actor.SnoActor == null || actor.FloorCoordinate == null) continue;
                if (actor.SnoActor.Sno != ActorSnoEnum._dh_sentry_addsshield) continue;

                DrawWorldEllipseOutlined(actor.FloorCoordinate, VisualGuardianSentryYards, c, _visGuardianSentryThickness, 230, 3.6f);
                PaintGuardianSentryTimer(actor);
            }
        }

        private void PaintGuardianSentryTimer(IActor actor)
        {
            if (_visGuardianSentryTimer == null || _visGuardianSentryLabel == null || actor == null || actor.FloorCoordinate == null) return;
            float seconds = GetGuardianSentryDurationSeconds(actor);
            _visGuardianSentryTimer.CountDownFrom = seconds;
            _visGuardianSentryLabel.CountDownFrom = seconds;
            _visGuardianSentryTimer.Paint(actor, actor.FloorCoordinate, null);
            _visGuardianSentryLabel.Paint(actor, actor.FloorCoordinate, null);
        }

        private void EnsureGuardianSentryTimer(Color c)
        {
            if (_visGuardianSentryTimer == null)
                _visGuardianSentryTimer = new GroundTimerDecorator(Hud)
                {
                    Radius = 30f,
                    CountDownFrom = 30f,
                    StepCount = 5,
                    BackgroundBrushEmpty = GetVisualBrush(55, 18, 20, 22, 0),
                    BackgroundBrushFill = GetVisualBrush(95, 64, 64, 64, 0),
                    BorderBrush = GetVisualBrush(115, 0, 0, 0, 1.4f),
                };

            if (_visGuardianSentryLabel == null)
                _visGuardianSentryLabel = new GroundLabelDecorator(Hud)
                {
                    CenterBaseLine = true,
                    ForceOnScreen = false,
                    CountDownFrom = 30f,
                };

            if (_visGuardianSentryFont == null || _visGuardianSentryFontColorIdx != _visGuardianSentryColorIdx || _visGuardianSentryFontTone != _visGuardianSentryTone)
            {
                _visGuardianSentryFont = Hud.Render.CreateFont("tahoma", 9f, 185, c.R, c.G, c.B, true, false, 120, 0, 0, 0, true);
                _visGuardianSentryFontColorIdx = _visGuardianSentryColorIdx;
                _visGuardianSentryFontTone = _visGuardianSentryTone;
            }
            _visGuardianSentryLabel.TextFont = _visGuardianSentryFont;
        }

        private float GetGuardianSentryDurationSeconds(IActor sentry)
        {
            try
            {
                if (Hud.Game.Players != null)
                {
                    foreach (var player in Hud.Game.Players)
                    {
                        if (player == null || player.Powers == null || player.SummonerId != sentry.SummonerAcdDynamicId) continue;
                        foreach (var passive in player.Powers.UsedPassives)
                            if (passive != null && passive.Sno == 208610) return 60f;
                        break;
                    }
                }
            }
            catch { }

            return 30f;
        }

        private void UpdateDefaultSentryTimerSuppression()
        {
            try
            {
                var p = Hud.GetPlugin<PlayerSkillPlugin>();
                if (p == null) return;
                SetDefaultSentryTimerSuppressed(p.SentryDecorator, _visGuardianSentryEnabled);
                SetDefaultSentryTimerSuppressed(p.SentryWithCustomEngineeringDecorator, _visGuardianSentryEnabled);
                if (!_visGuardianSentryEnabled) _guardianSentryDefaultDecoratorStates.Clear();
            }
            catch { }
        }

        private void SetDefaultSentryTimerSuppressed(WorldDecoratorCollection collection, bool suppress)
        {
            if (collection == null || collection.Decorators == null) return;
            foreach (var d in collection.Decorators)
            {
                if (!(d is GroundLabelDecorator) && !(d is GroundTimerDecorator)) continue;
                if (suppress)
                {
                    if (!_guardianSentryDefaultDecoratorStates.ContainsKey(d)) _guardianSentryDefaultDecoratorStates[d] = d.Enabled;
                    d.Enabled = false;
                }
                else
                {
                    bool old;
                    if (_guardianSentryDefaultDecoratorStates.TryGetValue(d, out old)) d.Enabled = old;
                }
            }
        }

        // ════════════════════════════════════════════════════════════════════════
        // VISUAL TOP-SCREEN OVERLAYS (PaintTopInGame)
        // ════════════════════════════════════════════════════════════════════════

        private string XpTrackerPath()
        {
            return Path.Combine(S7oSettingsDirectory(), "s7o_XP_Tracker.ini");
        }

        private void LoadXpTracker()
        {
            if (!_xpTrackerPersist)
            {
                ClearXpTrackerPersistence();
                return;
            }

            try
            {
                string path = XpTrackerPath();
                if (!File.Exists(path)) return;
                foreach (string raw in File.ReadAllLines(path))
                {
                    int eq = raw.IndexOf('=');
                    if (eq < 1) continue;
                    string key = raw.Substring(0, eq).Trim();
                    double value;
                    if (!double.TryParse(raw.Substring(eq + 1), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out value)
                        || double.IsNaN(value) || double.IsInfinity(value) || value < 0d)
                        continue;
                    if (key == "ALL_XP") _xpAllGained = value;
                    else if (key == "ALL_SECONDS") _xpAllSeconds = value;
                    else if (key == "GR_XP") _xpGrGained = value;
                    else if (key == "GR_SECONDS") _xpGrSeconds = value;
                }
            }
            catch { }
        }

        private void SaveXpTracker(int now)
        {
            if (!_xpTrackerPersist) return;

            try
            {
                string path = XpTrackerPath();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path,
                    "ALL_XP=" + _xpAllGained.ToString("R", CultureInfo.InvariantCulture) + Environment.NewLine
                    + "ALL_SECONDS=" + _xpAllSeconds.ToString("R", CultureInfo.InvariantCulture) + Environment.NewLine
                    + "GR_XP=" + _xpGrGained.ToString("R", CultureInfo.InvariantCulture) + Environment.NewLine
                    + "GR_SECONDS=" + _xpGrSeconds.ToString("R", CultureInfo.InvariantCulture) + Environment.NewLine);
                _xpDirty = false;
                _xpLastSaveTick = now;
            }
            catch { }
        }

        private void ClearXpTrackerPersistence()
        {
            try
            {
                string path = XpTrackerPath();
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private bool TryGetIndependentExperience(out double xp, out uint heroId)
        {
            xp = 0d;
            heroId = 0u;
            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Me == null)
                    return false;

                heroId = Hud.Game.Me.HeroId;
                if (heroId == 0u || !Hud.Game.Me.HasValidActor) return false;

                // A zero total on an established Paragon character is an unpublished
                // source, not an earned-XP baseline. Keep the last valid total instead.
                long total = Hud.Game.Me.ParagonTotalExp;
                if (total < 0L || (total == 0L && Hud.Game.Me.CurrentLevelParagon > 0u)) return false;
                xp = total;
                return true;
            }
            catch { return false; }
        }

        private uint XpGreaterRiftStep()
        {
            try
            {
                if (Hud.Game.Quests == null) return 0u;
                uint fallback = 0u;
                foreach (var quest in Hud.Game.Quests)
                {
                    if (quest == null || quest.SnoQuest == null) continue;
                    if (quest.SnoQuest.Sno == 382695) return quest.QuestStepId;
                    if (quest.SnoQuest.Sno == 337492) fallback = quest.QuestStepId;
                }
                return fallback;
            }
            catch { return 0u; }
        }

        private bool XpGreaterRiftRewardClosed()
        {
            // Native quest state also covers a completed quest retaining its final step.
            IQuest fallback=null;
            if(Hud.Game.Quests==null)return false;
            foreach(var quest in Hud.Game.Quests)
            {
                if(quest==null || quest.SnoQuest==null)continue;
                if(quest.SnoQuest.Sno==382695)return quest.State==QuestState.completed;
                if(quest.SnoQuest.Sno==337492)fallback=quest;
            }
            // A valid collection without either rift quest confirms removal; null remains unknown.
            return fallback==null || fallback.State==QuestState.completed;
        }

        private static bool XpTickPending(int now, int due)
        {
            return due != int.MinValue && unchecked(now - due) < 0;
        }

        private bool XpInGreaterRift()
        {
            // SpecialArea clears at guardian death; the player GR flag survives until town.
            return Hud.Game.Me!=null && !Hud.Game.Me.IsInTown
                && (Hud.Game.Me.InGreaterRift || Hud.Game.SpecialArea==SpecialArea.GreaterRift);
        }

        private void SampleXpTracker(int now)
        {
            try
            {
                if (Hud == null || Hud.Game == null || !Hud.Game.IsInGame
                    || Hud.Game.IsLoading || Hud.Game.Me == null)
                {
                    _xpLastWallTicks = 0L;
                    // Preserve pending rewards through incomplete area-transition snapshots.
                    // A native new-game event, hero change or new GR resets the lifecycle.
                    // Loading can republish a lower XP total. Do not forget a valid
                    // same-hero baseline and later count its correction as earnings.
                    _xpAllSourceSettling = _xpLastAll < 0d;
                    _xpAllContextKnown = false;
                    _xpAllAreaSno = 0u;
                    _xpAllWasInTown = false;
                    _xpGrLastGameTick = int.MinValue;
                    _xpNextSampleTick = int.MinValue;
                    if (_xpDirty && _xpTrackerPersist) SaveXpTracker(now);
                    return;
                }

                if (XpTickPending(now, _xpNextSampleTick)) return;
                _xpNextSampleTick = unchecked(now + XpSampleIntervalMs);

                long wallTicks = DateTime.UtcNow.Ticks;
                double sampleSeconds = _xpLastWallTicks > 0L && wallTicks > _xpLastWallTicks
                    ? (wallTicks - _xpLastWallTicks) / (double)TimeSpan.TicksPerSecond : 0d;
                // Both counters start their clocks only after their first earned XP.
                if (_xpAllGained > 0d && sampleSeconds > 0d)
                {
                    _xpAllSeconds += sampleSeconds;
                    _xpDirty = true;
                }
                _xpLastWallTicks = wallTicks;

                double xp;
                uint heroId;
                bool xpValid = TryGetIndependentExperience(out xp, out heroId);
                if (xpValid)
                {
                    bool inTown = false;
                    uint areaSno = 0u;
                    try
                    {
                        inTown = Hud.Game.Me.IsInTown;
                        if (Hud.Game.Me.SnoArea != null) areaSno = Hud.Game.Me.SnoArea.Sno;
                    }
                    catch { }

                    bool heroChanged = _xpSourceHeroId != heroId;
                    bool contextChanged = !_xpAllContextKnown
                        || areaSno != _xpAllAreaSno
                        || inTown != _xpAllWasInTown;

                    if (heroChanged)
                    {
                        // Hero switches are a baseline handoff, never earned XP.
                        _xpSourceHeroId = heroId;
                        _xpLastAll = xp;
                        _xpLastGr = xp;
                        _xpAllSourceSettling = false;
                        _xpAllStableSinceTick = now;
                        _xpGrStartTick = int.MinValue;
                        _xpGrLastGameTick = int.MinValue;
                        _xpGrComplete = false;
                        _xpGrRewardPending = false;
                        _xpGrRewardClosingTick = int.MinValue;
                    }

                    if (contextChanged)
                    {
                        // Context changes update metadata only. The same hero's cumulative
                        // XP baseline remains monotonic through floors, town and loading.
                        _xpAllContextKnown = true;
                        _xpAllAreaSno = areaSno;
                        _xpAllWasInTown = inTown;
                    }

                    if (_xpLastAll >= 0d)
                    {
                        if (xp >= _xpLastAll)
                        {
                            if (xp > _xpLastAll)
                            {
                                _xpAllGained += xp - _xpLastAll;
                                _xpDirty = true;
                            }
                            _xpLastAll = xp;
                        }
                        // Ignore lower samples even after a context change. Correcting
                        // back to the high-water mark is not newly earned experience.
                        _xpAllSourceSettling = false;
                    }
                    else
                    {
                        _xpLastAll = xp;
                        _xpAllSourceSettling = false;
                        _xpAllStableSinceTick = now;
                    }
                }

                bool inGr = XpInGreaterRift();
                bool closingReward = _xpGrRewardPending && XpGreaterRiftRewardClosed();
                if (inGr)
                {
                    int startTick = Hud.Game.CurrentTimedEventStartTick;
                    int gameTick = Hud.Game.CurrentGameTick;
                    if (!closingReward && (_xpGrStartTick != startTick
                        || (_xpGrComplete && Hud.Game.RiftPercentage < 100d)
                        || (_xpGrLastGameTick != int.MinValue
                            && gameTick < _xpGrLastGameTick)))
                    {
                        _xpGrStartTick = startTick;
                        _xpGrComplete = false;
                        _xpGrRewardPending = false;
                        _xpGrRewardClosingTick = int.MinValue;
                        _xpGrLastGameTick = int.MinValue;
                    }

                    uint step = XpGreaterRiftStep();
                    bool dead = step == 5u || step == 10u || step == 34u || step == 46u;
                    // Use the same interval as overall XP while physically in the GR.
                    // Completion controls reward accounting; town/loading controls the timer.
                    if (_xpGrGained > 0d && _xpGrLastGameTick != int.MinValue
                        && gameTick >= _xpGrLastGameTick && sampleSeconds > 0d)
                    {
                        _xpGrSeconds += sampleSeconds;
                        _xpDirty = true;
                    }
                    if (!_xpGrComplete)
                    {
                        if (xpValid && _xpLastGr >= 0d)
                        {
                            if (xp >= _xpLastGr)
                            {
                                if (xp > _xpLastGr)
                                {
                                    _xpGrGained += xp - _xpLastGr;
                                    _xpDirty = true;
                                }
                                _xpLastGr = xp;
                            }
                        }
                        if (dead)
                        {
                            _xpGrComplete = true;
                            _xpGrRewardPending = true;
                            _xpGrRewardBuffered=0;
                            _xpGrRewardClosingTick = int.MinValue;
                        }
                    }
                    _xpGrLastGameTick = gameTick;
                }
                else
                {
                    _xpGrLastGameTick = int.MinValue;
                }

                // Completion XP is credited separately: never add town/reward time.
                if (_xpGrRewardPending)
                {
                    uint rewardStep = XpGreaterRiftStep();
                    bool rewardPhase = rewardStep == 5u || rewardStep == 10u
                        || rewardStep == 34u || rewardStep == 46u;
                    bool inTown = Hud.Game.Me.IsInTown;
                    // A party turn-in can arrive before this client reaches town.
                    bool questClosed = closingReward || XpGreaterRiftRewardClosed();
                    if (rewardPhase && !questClosed) _xpGrRewardClosingTick = int.MinValue;
                    // Missing quest data is unknown; retain only a previously confirmed closure.
                    bool closed = questClosed || (rewardStep != 0u && !rewardPhase)
                        || (rewardStep == 0u && _xpGrRewardClosingTick != int.MinValue);
                    if (!inGr && (inTown || closed) && xpValid && xp > _xpLastGr && _xpLastGr >= 0d)
                    {
                        _xpGrRewardBuffered += xp-_xpLastGr;
                    }
                    if (closed && _xpGrRewardClosingTick == int.MinValue)
                        _xpGrRewardClosingTick = now;
                    // Retain closure and XP evidence until credited or the existing run/hero/game reset.
                    // Reward publication and the trip to Orek are not limited to two seconds.
                    if (_xpGrRewardPending && closed && _xpGrRewardBuffered>0)
                    {
                        _xpGrGained += _xpGrRewardBuffered;
                        _xpGrRewardBuffered=0;
                        _xpDirty=true;
                        _xpGrRewardPending=false;
                    }
                    else if (_xpGrRewardPending && inGr && xpValid && _xpLastGr>=0d && xp>_xpLastGr)
                    {
                        _xpGrGained += xp-_xpLastGr;
                        _xpDirty=true;
                    }
                }

                if (xpValid && (_xpLastGr < 0d || xp > _xpLastGr)) _xpLastGr = xp;

                if (_xpDirty && _xpTrackerPersist
                    && (_xpLastSaveTick == int.MinValue
                        || unchecked(now - _xpLastSaveTick) >= XpPersistIntervalMs))
                    SaveXpTracker(now);
            }
            catch { }
        }

        private void ResetXpTracker(bool gr)
        {
            int now = Environment.TickCount;
            double xp;
            uint heroId;
            bool xpValid = TryGetIndependentExperience(out xp, out heroId);
            bool sameHero = xpValid && _xpSourceHeroId == heroId;
            if (xpValid && !sameHero)
            {
                // Resetting one counter after a hero switch must also hand off the
                // other counter's source without charging it another hero's total XP.
                _xpSourceHeroId = heroId;
                _xpLastAll = xp;
                _xpLastGr = xp;
                _xpGrStartTick = int.MinValue;
                _xpGrLastGameTick = int.MinValue;
                _xpGrComplete = false;
                _xpGrRewardPending = false;
                _xpGrRewardClosingTick = int.MinValue;
            }
            if (gr)
            {
                _xpGrGained = 0d;
                _xpGrSeconds = 0d;
                _xpLastGr = xpValid
                    ? (sameHero && _xpLastGr > xp ? _xpLastGr : xp)
                    : _xpLastGr;
                try
                {
                    _xpGrLastGameTick = XpInGreaterRift()
                        ? Hud.Game.CurrentGameTick : int.MinValue;
                }
                catch { _xpGrLastGameTick = int.MinValue; }
            }
            else
            {
                _xpAllGained = 0d;
                _xpAllSeconds = 0d;
                _xpLastAll = xpValid
                    ? (sameHero && _xpLastAll > xp ? _xpLastAll : xp)
                    : _xpLastAll;
                _xpAllSourceSettling = _xpLastAll < 0d;
                _xpAllStableSinceTick = now;
                _xpAllContextKnown = false;
                _xpAllAreaSno = 0u;
                _xpAllWasInTown = false;
                try
                {
                    _xpAllWasInTown = Hud.Game.Me.IsInTown;
                    if (Hud.Game.Me.SnoArea != null) _xpAllAreaSno = Hud.Game.Me.SnoArea.Sno;
                    _xpAllContextKnown = true;
                }
                catch { }
                _xpLastWallTicks = DateTime.UtcNow.Ticks;
            }
            _xpDirty = true;
            SaveXpTracker(now);
        }

        private bool ShowXpTracker()
        {
            try
            {
                return _xpTrackerEnabled && !_visible && Hud.Window.IsForeground
                    && Hud.Game.IsInGame && Hud.Inventory != null
                    && Hud.Inventory.InventoryMainUiElement != null
                    && Hud.Inventory.InventoryMainUiElement.Visible;
            }
            catch { return false; }
        }

        private RectangleF GetXpTrackerRect()
        {
            var size = Hud.Window.Size;
            float scale = Math.Max(0.78f, Math.Min(1.05f, size.Height / 1080f));
            float width = 150f * scale;
            float height = 44f * scale;
            RectangleF inventory = Hud.Inventory.InventoryMainUiElement.Rectangle;

            // Keep the compact panel in the empty lower-inventory strip, left of the
            // native bottom-right controls while keeping reset clicks safely on inventory UI.
            float x = inventory.Right - width - 166f * scale;
            float y = inventory.Bottom - height - 25f * scale;
            x = Math.Max(inventory.Left + 6f * scale, x);
            y = Math.Max(inventory.Top + 6f * scale, y);
            x = Math.Max(6f, Math.Min(size.Width - width - 6f, x));
            y = Math.Max(6f, Math.Min(size.Height - height - 6f, y));
            return new RectangleF(x, y, width, height);
        }

        private RectangleF XpResetRect(RectangleF panel, bool gr)
        {
            float scale = panel.Height / 44f;
            return new RectangleF(panel.Left + 4f * scale,
                panel.Top + (gr ? 25f : 5f) * scale, 11f * scale, 11f * scale);
        }

        private bool TryHandleXpTrackerClick(float x, float y)
        {
            if (!ShowXpTracker()) return false;
            RectangleF panel = GetXpTrackerRect();
            if (!Contains(panel, x, y)) return false;
            if (Contains(XpResetRect(panel, false), x, y)) ResetXpTracker(false);
            else if (Contains(XpResetRect(panel, true), x, y)) ResetXpTracker(true);
            return true;
        }

        private void DrawXpTracker()
        {
            if (!ShowXpTracker()) return;
            RectangleF panel = GetXpTrackerRect();
            float scale = panel.Height / 44f;
            _xpPanelBrush.DrawRectangle(panel.Left, panel.Top, panel.Width, panel.Height);
            _xpPanelBorder.DrawRectangle(panel.Left, panel.Top, panel.Width, panel.Height);
            _xpRowBrush.DrawRectangle(panel.Left + 2f * scale, panel.Top + 22f * scale,
                panel.Width - 4f * scale, 20f * scale);
            for (int i = 0; i < 2; i++)
            {
                bool gr = i == 1;
                RectangleF reset = XpResetRect(panel, gr);
                _xpResetBrush.DrawRectangle(reset.Left, reset.Top, reset.Width, reset.Height);
                var resetLayout = _xpResetFont.GetTextLayout("X");
                _xpResetFont.DrawText(resetLayout,
                    reset.Left + (reset.Width - resetLayout.Metrics.Width) * 0.5f,
                    reset.Top + (reset.Height - resetLayout.Metrics.Height) * 0.5f);
                string label = gr ? T("xp.tracker.gr", "XP/HR GR")
                    : T("xp.tracker.all", "XP/HR");
                double gained = gr ? _xpGrGained : _xpAllGained;
                double seconds = gr ? _xpGrSeconds : _xpAllSeconds;
                double rate = seconds > 0d ? gained * 3600d / seconds : 0d;
                string value = ValueToString(rate, ValueFormat.ShortNumber);
                float textY = panel.Top + (gr ? 25f : 5f) * scale;
                _xpLabelFont.DrawText(label, panel.Left + 22f * scale, textY);
                var layout = _xpValueFont.GetTextLayout(value);
                _xpValueFont.DrawText(layout, panel.Right - 5f * scale - layout.Metrics.Width, textY);
            }
        }

        private void DrawAutoLootRuntimeIndicator()
        {
            if (!_autoLootEnabled || GetAutoLootPlugin() == null)
            {
                _autoLootToastStartTick = int.MinValue;
                return;
            }

            RectangleF dot = GetAutoLootIndicatorRect();
            float cx = dot.Left + dot.Width * 0.5f;
            float cy = dot.Top + dot.Height * 0.5f;
            float rx = dot.Width * 0.5f;
            float ry = dot.Height * 0.5f;

            _bDotRim.DrawEllipse(cx, cy, rx, ry);
            (_autoLootPaused ? _bDotFill : _bDotFillOpen).DrawEllipse(cx, cy, rx * 0.86f, ry * 0.86f);
            (_autoLootPaused ? _bDotShadow : _bDotShadowOpen).DrawEllipse(cx, cy + ry * 0.25f, rx * 0.62f, ry * 0.44f);
            _bDotSpec.DrawEllipse(cx - rx * 0.22f, cy - ry * 0.25f, rx * 0.43f, ry * 0.28f);

            DrawAutoLootPauseToast(dot);

            float mx = Hud.Window.CursorX;
            float my = Hud.Window.CursorY;
            if (mx >= dot.Left - 3f && mx <= dot.Right + 3f && my >= dot.Top - 3f && my <= dot.Bottom + 3f)
                DrawAutoLootIndicatorTooltip(dot);
        }

        private RectangleF GetAutoLootIndicatorRect()
        {
            float sw = 1920f;
            float sh = 1080f;
            try
            {
                sw = Hud.Window.Size.Width;
                sh = Hud.Window.Size.Height;
            }
            catch { }

            float scale = Math.Max(0.65f, Math.Min(sw / 1920f, sh / 1080f));
            float size = AutoLootIndicatorBaseSize * scale;
            float x = sw * (AutoLootIndicatorBaseX / 1920f) - size * 0.5f;
            float y = sh * (AutoLootIndicatorBaseY / 1080f) - size * 0.5f;
            return new RectangleF(x, y, size, size);
        }

        private bool TryHandleAutoLootRuntimeIndicatorClick(float x, float y)
        {
            if (!_autoLootEnabled || GetAutoLootPlugin() == null)
                return false;

            RectangleF dot = GetAutoLootIndicatorRect();
            RectangleF hit = new RectangleF(dot.Left - 5f, dot.Top - 5f, dot.Width + 10f, dot.Height + 10f);
            if (!Contains(hit, x, y))
                return false;

            SetAutoLootPaused(!_autoLootPaused, true);
            return true;
        }

        private void DrawAutoLootIndicatorTooltip(RectangleF dot)
        {
            string hotkey = CaptureKeyLabel(_autoLootPauseHotkey);
            if (hotkey.Length >= 2 && hotkey[0] == '[' && hotkey[hotkey.Length - 1] == ']')
                hotkey = hotkey.Substring(1, hotkey.Length - 2);

            string text = _autoLootPaused
                ? TF("hud.tooltip.autoloot_paused", "AutoLoot: Paused ({0} to Activate)", hotkey)
                : TF("hud.tooltip.autoloot_active", "AutoLoot: Active ({0} to Pause)", hotkey);
            float w = 210f;
            float h = 24f;
            RectangleF tip = new RectangleF(dot.Right + 8f, dot.Top - 4f, w, h);

            try
            {
                float sw = Hud.Window.Size.Width;
                if (tip.Right > sw - 4f)
                    tip.X = dot.Left - w - 8f;
            }
            catch { }

            _bTextDimBg.DrawRectangle(tip.Left, tip.Top, tip.Width, tip.Height);
            _bBtnEdge.DrawRectangle(tip.Left, tip.Top, tip.Width, tip.Height);
            DrawCenteredOutlinedTextExact(_fButton, _fButtonShadow, text, tip);
        }

        private void DrawAutoLootPauseToast(RectangleF targetDot)
        {
            if (_autoLootToastStartTick == int.MinValue || string.IsNullOrEmpty(_autoLootToastText))
                return;

            int now = Environment.TickCount;
            int age = unchecked(now - _autoLootToastStartTick);
            if (age < 0 || age > AutoLootToastDurationMs)
            {
                _autoLootToastStartTick = int.MinValue;
                _autoLootToastText = string.Empty;
                return;
            }

            bool pausedToast = string.Equals(_autoLootToastText, "AutoLoot Paused", StringComparison.OrdinalIgnoreCase);
            IFont main = GetAutoLootToastFont(pausedToast, age, false);
            IFont shadow = GetAutoLootToastFont(pausedToast, age, true);
            if (main == null && shadow == null)
                return;

            float scale = 1f;
            try
            {
                float sw = Hud.Window.Size.Width;
                float sh = Hud.Window.Size.Height;
                scale = Math.Max(0.65f, Math.Min(sw / 1920f, sh / 1080f));
            }
            catch { }

            float w = 210f * scale;
            float h = 32f * scale;

            float dotX = targetDot.Left + targetDot.Width * 0.5f;
            float dotY = targetDot.Bottom - 2f + h * 0.5f;
            RectangleF dotToast = new RectangleF(dotX - w * 0.5f, dotY - h * 0.5f, w, h);
            DrawCenteredOutlinedTextExact(main, shadow, _autoLootToastText, dotToast);

            try
            {
                if (Hud.Game != null && Hud.Game.Me != null && Hud.Game.Me.FloorCoordinate != null)
                {
                    var me = Hud.Game.Me.FloorCoordinate.ToScreenCoordinate();
                    float playerX = me.X;
                    float playerY = me.Y - (150f * scale);
                    RectangleF playerToast = new RectangleF(playerX - w * 0.5f, playerY - h * 0.5f, w, h);
                    DrawCenteredOutlinedTextExact(main, shadow, _autoLootToastText, playerToast);
                }
            }
            catch { }
        }

        private IFont GetAutoLootToastFont(bool pausedToast, int age, bool shadow)
        {
            if (age >= 0 && age <= AutoLootToastPopMs)
            {
                IFont[] pop = shadow
                    ? _fAutoLootToastShadowPop
                    : (pausedToast ? _fAutoLootToastRedPop : _fAutoLootToastGreenPop);
                return PickAutoLootPopFont(pop, age);
            }

            int bucket = GetAutoLootToastAlphaBucket(age);
            if (bucket <= 0) return null;

            IFont[] fade = shadow
                ? _fAutoLootToastShadowFade
                : (pausedToast ? _fAutoLootToastRedFade : _fAutoLootToastGreenFade);
            if (fade == null || bucket >= fade.Length) return null;
            return fade[bucket];
        }

        private static int GetAutoLootToastAlphaBucket(int age)
        {
            int fadeStart = AutoLootToastDurationMs - AutoLootToastFadeMs;
            if (age < fadeStart) return 10;
            if (age >= AutoLootToastDurationMs) return 0;

            float p = ViClampF((age - fadeStart) / (float)AutoLootToastFadeMs, 0f, 1f);
            return Math.Max(1, Math.Min(10, (int)Math.Ceiling((1f - p) * 10f)));
        }

        private static IFont PickAutoLootPopFont(IFont[] fonts, int age)
        {
            if (fonts == null || fonts.Length == 0) return null;
            if (fonts.Length == 1 || AutoLootToastPopMs <= 0) return fonts[0];

            float t = ViClampF(age / (float)AutoLootToastPopMs, 0f, 1f);
            float u = t < 0.5f ? AutoLootSmooth(t / 0.5f) : 1f - AutoLootSmooth((t - 0.5f) / 0.5f);
            int idx = Math.Max(0, Math.Min(fonts.Length - 1, (int)Math.Round(u * (fonts.Length - 1))));
            return fonts[idx];
        }

        private static float AutoLootSmooth(float t)
        {
            t = ViClampF(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private void DrawVisualTopOverlays()
        {
            if (Hud == null || Hud.Game == null || !Hud.Game.IsInGame)
                return;

            if (!_visLineToTargetEnabled &&
                !_visTargetReticleEnabled &&
                !_visReticleOutlineEnabled)
            {
                return;
            }

            DrawVisualLineToTarget();
            DrawVisualTargetReticle();
        }

        private IMonster GetSelectedVisualMonster()
        {
            try
            {
                IMonster t = Hud.Game.SelectedMonster2;
                if (t == null || !t.IsAlive || !t.IsOnScreen) return null;
                return t;
            }
            catch { return null; }
        }

        private void DrawVisualLineToTarget()
        {
            if (!_visLineToTargetEnabled || Hud.Game.Me == null || Hud.Game.Me.FloorCoordinate == null) return;
            try
            {
                IMonster target = GetSelectedVisualMonster();
                if (target == null || target.FloorCoordinate == null) return;
                var p = Hud.Game.Me.FloorCoordinate.ToScreenCoordinate();
                var t = target.FloorCoordinate.ToScreenCoordinate();
                DrawScreenLineOutlined(p.X, p.Y - 4f, t.X, t.Y - 4f,
                    GetVisualPickerColorToned(_visLineToTargetColorIdx, _visLineToTargetTone),
                    _visLineToTargetThickness, 230);
            }
            catch { }
        }

        private void DrawVisualTargetReticle()
        {
            if (!_visTargetReticleEnabled && !_visReticleOutlineEnabled)
                return;

            IMonster target = GetSelectedVisualMonster();
            if (target == null || target.FloorCoordinate == null) return;
            try
            {
                var screen = target.FloorCoordinate.ToScreenCoordinate();
                float cx = screen.X;
                float cy = screen.Y - 4f;

                if (_visTargetReticleEnabled)
                {
                    float pulse = (float)Math.Sin(Hud.Game.CurrentGameTick * 0.34f) * 1.2f;
                    float r     = Math.Max(2.5f, 5.0f * _visTargetReticleSize + pulse);
                    Color c     = GetVisualPickerColorToned(_visTargetReticleColorIdx, _visTargetReticleTone);
                    DrawScreenEllipseOutlined(cx, cy, r, r, c, 4.8f * _visTargetReticleSize, 245);
                    DrawScreenEllipseOutlined(cx, cy, r * 0.72f, r * 0.72f, c, 3.4f * _visTargetReticleSize, 235);
                    DrawScreenEllipseOutlined(cx, cy, r * 0.46f, r * 0.46f, c, 2.5f * _visTargetReticleSize, 225);
                }

                if (_visReticleOutlineEnabled)
                {
                    float pulse   = (float)Math.Sin(Hud.Game.CurrentGameTick * 0.34f) * 1.5f;
                    float outlineR = 14f * _visTargetReticleSize + pulse;
                    DrawScreenEllipseOutlined(cx, cy, outlineR, outlineR,
                        GetVisualPickerColorToned(_visReticleOutlineColorIdx, _visReticleOutlineTone),
                        _visReticleOutlineThickness, 230);
                }
            }
            catch { }
        }

        private void DrawVisualSiphonDebuffRing()
        {
            if (!_visSiphonEnabled || Hud == null || Hud.Game == null || !Hud.Game.IsInGame || Hud.Game.IsInTown || Hud.Game.AliveMonsters == null)
                return;

            try
            {
                int gameTick     = Hud.Game.CurrentGameTick;
                float pulse      = (float)Math.Sin(gameTick * 0.22f) * 0.70f;
                float ringRadius = Math.Max(18f, 50f + pulse * 5.0f);
                float rotation   = gameTick * 0.52f;
                const int dots   = 16;

                Color debuff300Color = GetVisualPickerColorToned(_visSiphonColorIdx, _visSiphonTone);
                Color debuff600Color = Color.FromArgb(0, 230, 0);

                foreach (IMonster m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || !m.IsElite || m.FloorCoordinate == null)
                        continue;

                    double hasDebuff;
                    try { hasDebuff = m.GetAttributeValue(Hud.Sno.Attributes.Power_Buff_9_Visual_Effect_D, VisualSiphonDebuffSno); }
                    catch { continue; }
                    if (hasDebuff != 1.0) continue;

                    bool is600 = false;
                    try { is600 = m.GetAttributeValue(Hud.Sno.Attributes.Power_Buff_11_Visual_Effect_D, VisualSiphonDebuffSno) == 1.0; }
                    catch { }

                    Color c = is600 ? debuff600Color : debuff300Color;
                    IBrush dotBrush = GetVisualBrush(is600 ? 242 : 245, c.R, c.G, c.B, is600 ? 3.2f : 3.8f);
                    if (dotBrush == null) continue;

                    var sc = m.FloorCoordinate.ToScreenCoordinate();
                    for (int i = 0; i < dots; i++)
                    {
                        float angle = rotation + (float)(Math.PI * 2.0 * i / dots);
                        float x = sc.X + (float)Math.Cos(angle) * ringRadius;
                        float y = sc.Y + (float)Math.Sin(angle) * ringRadius * 0.74f;
                        dotBrush.DrawEllipse(x, y, _visSiphonDotSize, _visSiphonDotSize);
                    }
                }
            }
            catch { }
        }

        private void DrawVisualRemoteSiphonPrimaryTargetRings()
        {
            if (!_visSiphonEnabled || Hud == null || Hud.Game == null || !Hud.Game.IsInGame
                || Hud.Game.IsInTown || Hud.Game.Players == null || Hud.Game.AliveMonsters == null)
            {
                ClearVisualRemoteSiphonStates();
                return;
            }

            int tick = Hud.Game.CurrentGameTick;
            long now = Hud.Game.CurrentRealTimeMilliseconds;
            try
            {
                List<IPlayer> remoteNecromancers = Hud.Game.Players
                    .Where(IsVisualRemoteSiphonNecromancer)
                    .OrderBy(GetVisualRemoteSiphonRoleOrder)
                    .ThenBy(GetVisualRemoteSiphonPortraitIndex)
                    .ThenBy(GetVisualRemoteSiphonHeroId)
                    .ToList();

                foreach (IPlayer player in remoteNecromancers)
                {
                    ulong playerKey = GetVisualRemoteSiphonPlayerKey(player);
                    if (playerKey == 0UL)
                        continue;

                    VisualRemoteSiphonState state;
                    if (!_visualRemoteSiphonStates.TryGetValue(playerKey, out state))
                    {
                        state = new VisualRemoteSiphonState();
                        _visualRemoteSiphonStates[playerKey] = state;
                    }

                    state.IsDeathNovaRole = IsVisualRemoteSiphonDeathNovaRole(player);
                    state.LastPlayerSeenTick = tick;
                    if (state.LastSampleTick == tick)
                        continue;

                    state.LastSampleTick = tick;
                    if (HasVisualRemoteSiphonActivity(player))
                        state.ActivityUntilMs = now + VisualRemoteSiphonActivityHoldMs;

                    uint identity = 0u;
                    if (state.ActivityUntilMs > 0L && now <= state.ActivityUntilMs)
                    {
                        identity = ReadVisualRemoteSiphonIdentity(player);
                        IMonster candidate = FindVisualRemoteSiphonMonster(identity);
                        if (!IsVisualRemoteSiphonTarget(candidate))
                            identity = 0u;
                    }

                    UpdateVisualRemoteSiphonState(state, identity, now);
                }
            }
            catch { }

            _visualRemoteSiphonRenderEntries.Clear();
            _visualRemoteSiphonTargetRoles.Clear();
            _visualRemoteSiphonRemovalKeys.Clear();

            foreach (KeyValuePair<ulong, VisualRemoteSiphonState> pair in _visualRemoteSiphonStates)
            {
                VisualRemoteSiphonState state = pair.Value;
                if (state == null)
                {
                    _visualRemoteSiphonRemovalKeys.Add(pair.Key);
                    continue;
                }

                if (state.LastPlayerSeenTick != tick)
                {
                    state.CandidateIdentity = 0u;
                    state.CandidateSamples = 0;
                }

                if (state.TargetIdentity == 0u || now > state.TargetUntilMs)
                {
                    state.TargetIdentity = 0u;
                    state.TargetUntilMs = 0L;
                    if (state.LastPlayerSeenTick != tick)
                        _visualRemoteSiphonRemovalKeys.Add(pair.Key);
                    continue;
                }

                IMonster target = FindVisualRemoteSiphonMonster(state.TargetIdentity);
                if (!IsVisualRemoteSiphonTarget(target))
                {
                    state.TargetIdentity = 0u;
                    state.TargetUntilMs = 0L;
                    continue;
                }

                uint drawIdentity = target.AcdId != 0u ? target.AcdId : target.AnnId;
                if (drawIdentity == 0u)
                    continue;

                _visualRemoteSiphonRenderEntries.Add(new VisualRemoteSiphonRenderEntry
                {
                    PlayerKey = pair.Key,
                    IsDeathNovaRole = state.IsDeathNovaRole,
                    TargetIdentity = drawIdentity,
                    Target = target,
                });
            }

            // One ring per role per target. Death Nova owns the bright outer ring;
            // the other Siphon role owns the dark inner ring. Separate targets each
            // receive only their role's single ring.
            foreach (VisualRemoteSiphonRenderEntry entry in _visualRemoteSiphonRenderEntries
                .OrderByDescending(e => e.IsDeathNovaRole)
                .ThenBy(e => e.PlayerKey))
            {
                int roleBit = entry.IsDeathNovaRole ? 1 : 2;
                int renderedRoles;
                if (!_visualRemoteSiphonTargetRoles.TryGetValue(entry.TargetIdentity, out renderedRoles))
                    renderedRoles = 0;

                if ((renderedRoles & roleBit) != 0)
                    continue;

                _visualRemoteSiphonTargetRoles[entry.TargetIdentity] = renderedRoles | roleBit;
                DrawVisualRemoteSiphonPrimaryTargetRing(entry.Target, tick, entry.IsDeathNovaRole);
            }

            for (int i = 0; i < _visualRemoteSiphonRemovalKeys.Count; i++)
                _visualRemoteSiphonStates.Remove(_visualRemoteSiphonRemovalKeys[i]);
        }

        private bool IsVisualRemoteSiphonDeathNovaRole(IPlayer player)
        {
            try
            {
                return player != null
                    && player.Powers != null
                    && player.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_DeathNova) != null;
            }
            catch { return false; }
        }

        private int GetVisualRemoteSiphonRoleOrder(IPlayer player)
        {
            return IsVisualRemoteSiphonDeathNovaRole(player) ? 0 : 1;
        }

        private static int GetVisualRemoteSiphonPortraitIndex(IPlayer player)
        {
            try { return player != null ? player.PortraitIndex : int.MaxValue; }
            catch { return int.MaxValue; }
        }

        private static uint GetVisualRemoteSiphonHeroId(IPlayer player)
        {
            try { return player != null ? player.HeroId : uint.MaxValue; }
            catch { return uint.MaxValue; }
        }

        private bool IsVisualRemoteSiphonNecromancer(IPlayer player)
        {
            try
            {
                return player != null
                    && !player.IsMe
                    && player.IsInGame
                    && player.HeroClassDefinition != null
                    && player.HeroClassDefinition.HeroClass == HeroClass.Necromancer
                    && player.Powers != null
                    && player.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_SiphonBlood) != null;
            }
            catch { return false; }
        }

        private bool HasVisualRemoteSiphonActivity(IPlayer player)
        {
            try
            {
                if (player == null)
                    return false;

                AnimSnoEnum animation = player.Animation;
                return animation == AnimSnoEnum._p6_necro_male_hth_cast_bloodsiphon
                    || animation == AnimSnoEnum._p6_necro_female_hth_cast_bloodsiphon
                    || player.AnimationState == AcdAnimationState.Channeling;
            }
            catch { return false; }
        }

        private ulong GetVisualRemoteSiphonPlayerKey(IPlayer player)
        {
            try
            {
                if (player != null && player.HeroId != 0u)
                    return 0x100000000UL | player.HeroId;

                if (player != null)
                    return (ulong)(uint)Math.Max(0, player.Index) + 1UL;
            }
            catch { }

            return 0UL;
        }

        private uint ReadVisualRemoteSiphonIdentity(IActor actor)
        {
            if (actor == null || Hud == null || Hud.Sno == null || Hud.Sno.Attributes == null)
                return 0u;

            IAttribute attribute = Hud.Sno.Attributes.Last_ACD_Attacked;
            if (attribute == null)
                return 0u;

            for (int i = 0; i < VisualRemoteSiphonIdentityModifiers.Length; i++)
            {
                try
                {
                    uint value = actor.GetAttributeValueAsUInt(
                        attribute,
                        VisualRemoteSiphonIdentityModifiers[i],
                        0u);

                    if (value != 0u && value != uint.MaxValue)
                        return value;
                }
                catch { }
            }

            return 0u;
        }

        private IMonster FindVisualRemoteSiphonMonster(uint identity)
        {
            if (identity == 0u || Hud == null || Hud.Game == null || Hud.Game.AliveMonsters == null)
                return null;

            try
            {
                foreach (IMonster monster in Hud.Game.AliveMonsters)
                {
                    if (monster != null && (monster.AnnId == identity || monster.AcdId == identity))
                        return monster;
                }
            }
            catch { }

            return null;
        }

        private bool IsVisualRemoteSiphonTarget(IMonster monster)
        {
            // Player activity plus two exact Last_ACD_Attacked samples is the
            // authority here; target-side visual attributes vary by rune.
            return monster != null && monster.IsAlive && monster.FloorCoordinate != null;
        }

        private void UpdateVisualRemoteSiphonState(VisualRemoteSiphonState state, uint identity, long now)
        {
            if (state == null)
                return;

            if (identity == 0u)
            {
                if (now > state.ActivityUntilMs)
                {
                    state.CandidateIdentity = 0u;
                    state.CandidateSamples = 0;
                }
                return;
            }

            if (state.CandidateIdentity == identity)
                state.CandidateSamples = Math.Min(99, state.CandidateSamples + 1);
            else
            {
                state.CandidateIdentity = identity;
                state.CandidateSamples = 1;
            }

            if (identity == state.TargetIdentity
                || state.CandidateSamples >= VisualRemoteSiphonConfirmSamples)
            {
                state.TargetIdentity = identity;
                state.TargetUntilMs = state.ActivityUntilMs;
            }
        }

        private void DrawVisualRemoteSiphonPrimaryTargetRing(IMonster target, int tick, bool deathNovaRole)
        {
            if (target == null || target.FloorCoordinate == null)
                return;

            int red;
            int green;
            int blue;
            GetVisualRemoteSiphonRingColor(deathNovaRole, out red, out green, out blue);

            float phase = deathNovaRole ? 0f : 0.75f;
            float pulse = (float)Math.Sin((tick * 0.22f) + phase) * 2.2f;
            float radius = deathNovaRole ? 70f - pulse * 0.35f : 58f + pulse;
            int dots = deathNovaRole ? 22 : 18;
            float rotation = deathNovaRole ? -tick * 0.38f : tick * 0.50f;
            float dotRadius = deathNovaRole ? 3.5f : 3.9f;

            DrawVisualRemoteSiphonDottedEllipse(
                target.FloorCoordinate,
                radius,
                dots,
                rotation,
                dotRadius,
                red,
                green,
                blue);
        }

        private static void GetVisualRemoteSiphonRingColor(bool deathNovaRole, out int red, out int green, out int blue)
        {
            if (deathNovaRole)
            {
                red = 255;
                green = 35;
                blue = 35;
                return;
            }

            red = 150;
            green = 12;
            blue = 35;
        }

        private void DrawVisualRemoteSiphonDottedEllipse(
            IWorldCoordinate center,
            float radius,
            int dots,
            float rotation,
            float dotRadius,
            int red,
            int green,
            int blue)
        {
            if (center == null || dots <= 0)
                return;

            IBrush outlineBrush = GetVisualBrush(245, 0, 0, 0, 4.8f);
            IBrush ringBrush = GetVisualBrush(250, red, green, blue, 3.5f);
            if (ringBrush == null)
                return;

            IScreenCoordinate screen = center.ToScreenCoordinate();
            for (int i = 0; i < dots; i++)
            {
                float angle = rotation + (float)(Math.PI * 2.0d * i / dots);
                float x = screen.X + (float)Math.Cos(angle) * radius;
                float y = screen.Y + (float)Math.Sin(angle) * radius * 0.74f;

                if (outlineBrush != null)
                    outlineBrush.DrawEllipse(x, y, dotRadius + 2.0f, dotRadius + 2.0f);

                ringBrush.DrawEllipse(x, y, dotRadius, dotRadius);
            }
        }

        private void ClearVisualRemoteSiphonStates()
        {
            _visualRemoteSiphonStates.Clear();
            _visualRemoteSiphonRenderEntries.Clear();
            _visualRemoteSiphonTargetRoles.Clear();
            _visualRemoteSiphonRemovalKeys.Clear();
        }

        private void DrawVisualClickAnimation()
        {
            if (!_visible)
            {
                _visClickAnimStartTicks = 0L;
                return;
            }

            if (!_visClickAnimEnabled)
            {
                _visClickAnimStartTicks = 0L;
                return;
            }

            if (_visClickAnimStartTicks == 0L)
                return;

            if (!Contains(_windowRect, _visClickAnimX, _visClickAnimY))
            {
                _visClickAnimStartTicks = 0L;
                return;
            }

            long nowTicks = DateTime.UtcNow.Ticks;
            float elapsedMs = (nowTicks - _visClickAnimStartTicks) / 10000f;

            if (elapsedMs > VisualClickAnimationDurationMs)
            {
                _visClickAnimStartTicks = 0L;
                return;
            }

            float t = ViClampF(elapsedMs / VisualClickAnimationDurationMs, 0f, 1f);

            // Smooth ease-out: responsive at the click point, slower near the edge.
            // Squared fade gives the short burst a less abrupt final frame without
            // adding work or touching input/menu state.
            float inv = 1f - t;
            float easeOut = 1f - (inv * inv * inv);
            float fade = inv * inv;

            int alpha = (int)(fade * 245f);

            if (alpha <= 2)
                return;

            Color c = GetVisualPickerColorToned(_visClickAnimColorIdx, _visClickAnimTone);

            float size = ViClampF(_visClickAnimSize, 0.5f, 4.0f);
            float line = ViClampF(_visClickAnimThickness, 0.5f, 4.0f);

            float cx = _visClickAnimX;
            float cy = _visClickAnimY;

            const int rays = 8;

            float inner = (3.0f + 7.0f * easeOut) * size;
            float outer = (15.0f + 34.0f * easeOut) * size;

            // Size slightly increases visual weight too.
            float lineThickness = Math.Max(0.8f, line * (1.0f + 0.18f * size));

            for (int i = 0; i < rays; i++)
            {
                double ang = i * Math.PI * 2.0 / rays;

                float x1 = cx + (float)Math.Cos(ang) * inner;
                float y1 = cy + (float)Math.Sin(ang) * inner;
                float x2 = cx + (float)Math.Cos(ang) * outer;
                float y2 = cy + (float)Math.Sin(ang) * outer;

                DrawScreenLineOutlined(x1, y1, x2, y2, c, lineThickness, alpha);
            }

            float ringR = (4.0f + 19.0f * easeOut) * size;
            DrawScreenEllipseOutlined(
                cx,
                cy,
                ringR,
                ringR,
                c,
                Math.Max(1.0f, lineThickness * 0.85f),
                alpha);
        }

        private void TryStartVisualClickAnimation(float x, float y)
        {
            if (!_visClickAnimEnabled)
                return;

            if (!_visible)
                return;

            if (!Contains(_windowRect, x, y))
                return;

            // Single-pulse state is intentional: spam-clicking replaces the previous
            // pulse instead of accumulating a list of active animation objects.
            _visClickAnimStartTicks = DateTime.UtcNow.Ticks;
            _visClickAnimX = x;
            _visClickAnimY = y;
        }

        // ════════════════════════════════════════════════════════════════════════
        // VISUAL ACTION HANDLER
        // ════════════════════════════════════════════════════════════════════════

        private void HandleVisualAction(string action)
        {
            string[] p = action.Split(':');
            if (p.Length < 3) return;
            if (p[1] == "zoomaware") { HandleZoomAwareVisualAction(p); return; }
            if(p[1]=="minimap") {HandleMinimapAction(p);return;}
            if(p[1]=="mapviewer") {
                if(p[2]=="expand") {_mapViewerExpanded=!_mapViewerExpanded;return;}
                var controls=MapViewerControls();if(controls==null)return;
                bool grid=(bool)controls["showGrid"],debug=(bool)controls["diagnostics"];
                if(p[2]=="grid")grid=!grid;else if(p[2]=="debug")debug=!debug;else return;
                try {_mapViewerGet("configure",new object[]{grid,debug});}catch {_mapViewerGet=null;_mapViewerPlugin=null;}
                return;
            }

            string cmd     = p[1];
            string feature = p[2];

            if (cmd == "star")
            {
                if (!_visualFavorites.Remove(feature)) _visualFavorites.Add(feature);
                SaveSettings(); return;
            }
            if (cmd == "language") { SetHudLanguage(feature); return; }
            if (cmd == "elitehp") { HandleEliteHpVisualAction(p); return; }
            if (cmd == "simhp") { HandleSimHpVisualAction(p); return; }
            if (cmd == "playercoe") { HandlePlayerCoeVisualAction(p); return; }
            if (cmd == "playerbuffs") { HandlePlayerBuffsAction(p); return; }
            if (cmd == "xppersist")
            {
                _xpTrackerPersist = !_xpTrackerPersist;
                _xpDirty = true;
                if (_xpTrackerPersist) SaveXpTracker(Environment.TickCount);
                else ClearXpTrackerPersistence();
                _status = _xpTrackerPersist ? "XP TRACKER PERSISTENCE ON" : "XP TRACKER PERSISTENCE OFF";
                SaveSettings();
                return;
            }
            if (cmd == "toggle") { ToggleVisualFeature(feature); ApplyTipsHelperSettingsToPlugin(); ApplyMinimapCursorSettingsToPlugin(); SaveSettings(); return; }
            if (cmd == "expand") { ToggleVisualExpanded(feature); SaveSettings(); return; }
            if (cmd == "tipstoggle") { ToggleTipsHelperOption(feature); ApplyTipsHelperSettingsToPlugin(); ApplyMinimapCursorSettingsToPlugin(); SaveSettings(); return; }
            if (cmd == "hotkey" && feature == "playercoe")
            {
                _playerCoeHotkeyCapture = true;
                _playerCoeElementHotkeyCapture = false;
                _status = "PRESS PLAYER COE PLACE / MOVE HOTKEY";
                return;
            }
            if (cmd == "hotkey" && feature == "playercoeelement")
            {
                _playerCoeElementHotkeyCapture = true;
                _playerCoeHotkeyCapture = false; _playerBuffsHotkeyCapture = false;
                _status = "PRESS PLAYER COE ELEMENT HOTKEY";
                return;
            }
            if (cmd == "hotkey" && feature == "partyinspector")
            {
                _partyInspectorHotkeyCapture = true;
                _status = "PRESS PARTY INSPECTOR HOTKEY";
                return;
            }
            if (cmd == "hotkey" && feature == "tipsplayer")
            {
                _tipsPlayerMarkerHotkeyCapture = true;
                _status = "PRESS PLAYER MARKER HOTKEY";
                return;
            }
            if (cmd == "reset" && feature == "partyinspector")
            {
                _partyInspectorHotkey = Key.F12;
                _partyInspectorHotkeyCapture = false;
            _minimapHotkeyCapture = false;
                ApplyPartyInspectorHotkeyToPlugin();
                RequestPluginCacheRefresh();
                _status = "PARTY INSPECTOR HOTKEY RESET TO F12";
                SaveSettings();
                return;
            }

            if (cmd == "color" && p.Length >= 4)
            {
                int idx;
                if (int.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                { SetVisualColor(feature, idx); if (feature.StartsWith("menubutton", StringComparison.OrdinalIgnoreCase)) MarkLayoutDirty(); ApplyTipsHelperSettingsToPlugin(); ApplyEliteHealthBarsSettingsToPlugin(); if (feature == "minimapcursor") ApplyMinimapCursorSettingsToPlugin(); SaveSettings(); }
                return;
            }
if ((cmd == "tone" || cmd == "yards" || cmd == "thick" || cmd == "size" || cmd == "dot" || cmd == "seconds") && p.Length >= 4)
            {
                int delta = p[3] == "-1" ? -1 : 1;
                AdjustVisualValue(cmd, feature, delta);
                ApplyTipsHelperSettingsToPlugin();
                ApplyEliteHealthBarsSettingsToPlugin();
                if (feature == "minimapcursor") ApplyMinimapCursorSettingsToPlugin();
                SaveSettings();
                return;
            }
        }

        private void HandlePlayerCoeVisualAction(string[] p)
        {
            if (p == null || p.Length < 4)
                return;

            int delta = p[3] == "-1" ? -1 : 1;
            string sub = p[2];

            if (string.Equals(sub, "transparency", StringComparison.OrdinalIgnoreCase))
            {
                // Higher transparency means lower PartyInspector opacity.
                _playerCoeOpacity = ViClampF(_playerCoeOpacity - delta * 0.05f, 0.10f, 1.00f);
                _status = "PLAYER COE TRANSPARENCY: " +
                    ((int)Math.Round((1.0f - _playerCoeOpacity) * 100f)).ToString(CultureInfo.InvariantCulture) + "%";
            }
            else if (string.Equals(sub, "size", StringComparison.OrdinalIgnoreCase))
                _playerCoeSizeMultiplier = ViClampF(_playerCoeSizeMultiplier + delta * 0.05f, 0.20f, 1.50f);
            else
                return;

            ApplyPlayerCoeSettingsToPlugin();
            SaveSettings();
        }

        private void HandleEliteHpVisualAction(string[] p)
        {
            if (p == null || p.Length < 3)
                return;

            string sub = p[2];

            if ((string.Equals(sub, "width", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(sub, "height", StringComparison.OrdinalIgnoreCase)) &&
                p.Length >= 4)
            {
                int delta = p[3] == "-1" ? -1 : 1;

                if (string.Equals(sub, "width", StringComparison.OrdinalIgnoreCase))
                    _eliteHpBarWidth = ViClampF(_eliteHpBarWidth + delta * 10.0f, 120.0f, 500.0f);
                else
                    _eliteHpBarHeight = ViClampF(_eliteHpBarHeight + delta * 2.0f, 8.0f, 50.0f);

                ApplyEliteHealthBarsSettingsToPlugin();
                SaveSettings();
            }
        }

        private void HandleSimHpVisualAction(string[] p)
        {
            if (p == null || p.Length < 4)
                return;

            string sub = p[2];
            string who = p[3];

            if (string.Equals(sub, "toggle", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(who, "own", StringComparison.OrdinalIgnoreCase))
                    _simHpShowOwn = !_simHpShowOwn;
                else if (string.Equals(who, "other", StringComparison.OrdinalIgnoreCase))
                    _simHpShowOther = !_simHpShowOther;

                ApplySimHpBarsSettingsToPlugin();
                SaveSettings();
                return;
            }

            if ((string.Equals(sub, "width", StringComparison.OrdinalIgnoreCase) || string.Equals(sub, "height", StringComparison.OrdinalIgnoreCase)) && p.Length >= 5)
            {
                int delta = p[4] == "-1" ? -1 : 1;
                float step = 0.10f * delta;

                if (string.Equals(who, "own", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(sub, "width", StringComparison.OrdinalIgnoreCase))
                        _simHpOwnWidthScale = ViClampF(_simHpOwnWidthScale + step, 0.30f, 2.50f);
                    else
                        _simHpOwnHeightScale = ViClampF(_simHpOwnHeightScale + step, 0.50f, 3.00f);
                }
                else if (string.Equals(who, "other", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(sub, "width", StringComparison.OrdinalIgnoreCase))
                        _simHpOtherWidthScale = ViClampF(_simHpOtherWidthScale + step, 0.30f, 2.50f);
                    else
                        _simHpOtherHeightScale = ViClampF(_simHpOtherHeightScale + step, 0.50f, 3.00f);
                }

                ApplySimHpBarsSettingsToPlugin();
                SaveSettings();
                return;
            }
        }

        private void ToggleVisualFeature(string feature)
        {
            if(feature=="minimap"){HandleMinimapAction(new[]{"visual","minimap","toggle"});return;}
            if(feature=="playerbuffs")
            {
                var buffs=GetPlayerBuffsPlugin();
                if(buffs!=null){buffs.ShowPlayerBuffs=!buffs.ShowPlayerBuffs;buffs.SaveSettings();}
                return;
            }
            if (feature == "xptracker")
            {
                _xpTrackerEnabled = !_xpTrackerEnabled;
                _status = _xpTrackerEnabled ? "XP TRACKER ON" : "XP TRACKER OFF";
                return;
            }
            if (feature == "playercoe")
            {
                if (GetPartyInspectorPlugin() == null)
                {
                    _status = "PLAYER COE OVERLAY NOT INSTALLED";
                    return;
                }

                _visPlayerCoeEnabled = !_visPlayerCoeEnabled;
                _visPlayerCoeExpanded = _visPlayerCoeEnabled;
                ApplyPlayerCoeSettingsToPlugin();
                RequestPluginCacheRefresh();
                _status = _visPlayerCoeEnabled ? "PLAYER COE OVERLAY ON" : "PLAYER COE OVERLAY OFF";
                return;
            }

            if (feature == "tipshelper")
            {
                _visTipsHelperEnabled = !_visTipsHelperEnabled;
                _visTipsHelperExpanded = _visTipsHelperEnabled;
                _status = _visTipsHelperEnabled ? "VISUAL HELPERS ON" : "VISUAL HELPERS OFF";
                return;
            }

            if (feature == "dangeraffixes")
            {
                _visDangerousAffixVisualsEnabled = !_visDangerousAffixVisualsEnabled;
                _visDangerousAffixVisualsExpanded = _visDangerousAffixVisualsEnabled;
                ApplyMonsterVisualToggles();
                RequestPluginCacheRefresh();
                return;
            }

            if (feature == "elitehp")
            {
                if (GetEliteHealthBarsPlugin() == null)
                {
                    _status = "ELITE HEALTH BARS NOT INSTALLED";
                    return;
                }

                _visEliteHpBarsEnabled = !_visEliteHpBarsEnabled;
                _visEliteHpBarsExpanded = _visEliteHpBarsEnabled;
                ApplyEliteHealthBarsSettingsToPlugin();
                RequestPluginCacheRefresh();
                _status = _visEliteHpBarsEnabled ? "ELITE HEALTH BARS ON" : "ELITE HEALTH BARS OFF";
                return;
            }

            if (feature == "elitecircles")
            {
                if (GetEliteHealthBarsPlugin() == null)
                {
                    _status = "ELITE HITBOX CIRCLES NOT INSTALLED";
                    return;
                }

                _visEliteGroundCirclesEnabled = !_visEliteGroundCirclesEnabled;
                _visEliteGroundCirclesExpanded = _visEliteGroundCirclesEnabled;
                ApplyEliteHealthBarsSettingsToPlugin();
                RequestPluginCacheRefresh();
                _status = _visEliteGroundCirclesEnabled
                    ? "ELITE HITBOX CIRCLES ON"
                    : "ELITE HITBOX CIRCLES OFF";
                return;
            }

            if (feature == "simhp")
            {
                if (GetSimHpBarsPlugin() == null)
                {
                    _status = "SIMULACRUM HP BARS NOT INSTALLED";
                    return;
                }

                _visSimHpBarsEnabled = !_visSimHpBarsEnabled;
                _visSimHpBarsExpanded = _visSimHpBarsEnabled;
                ApplySimHpBarsSettingsToPlugin();
                RequestPluginCacheRefresh();
                _status = _visSimHpBarsEnabled ? "SIMULACRUM HP BARS ON" : "SIMULACRUM HP BARS OFF";
                return;
            }

            if (feature == "guardiansentry")
            {
                _visGuardianSentryEnabled = !_visGuardianSentryEnabled;
                _visGuardianSentryExpanded = _visGuardianSentryEnabled;
                return;
            }

            if (feature == "valleyofdeath")
            {
                _visValleyOfDeathEnabled = !_visValleyOfDeathEnabled;
                _visValleyOfDeathExpanded = _visValleyOfDeathEnabled;
                ApplyTipsHelperSettingsToPlugin();
                return;
            }

            if (feature == "partyinspector")
            {
                TogglePluginByTypeName("PARTY INSPECTOR", "s7o_PartyInspector");
                _visPartyInspectorExpanded = IsPartyInspectorEnabled();
                ApplyPartyInspectorHotkeyToPlugin();
                RequestPluginCacheRefresh();
                return;
            }

            if (feature == "menubutton")
            {
                _showDot = !_showDot;
                _visMenuButtonExpanded = _showDot;
                _status = _showDot ? "MENU BUTTON ON" : "MENU BUTTON OFF";
                MarkLayoutDirty();
                return;
            }

            if (feature == "click")
            {
                _visClickAnimEnabled = !_visClickAnimEnabled;
                _visClickAnimExpanded = _visClickAnimEnabled;
                return;
            }

            if (feature == "player")
            {
                _visPlayerCircleEnabled = !_visPlayerCircleEnabled;
                _visPlayerCircleExpanded = _visPlayerCircleEnabled;
                return;
            }

            if (feature == "mouse")
            {
                _visMouseCircleEnabled = !_visMouseCircleEnabled;
                _visMouseCircleExpanded = _visMouseCircleEnabled;
                return;
            }

            if (feature == "line")
            {
                _visLineToTargetEnabled = !_visLineToTargetEnabled;
                _visLineToTargetExpanded = _visLineToTargetEnabled;
                return;
            }

            if (feature == "reticle")
            {
                _visTargetReticleEnabled = !_visTargetReticleEnabled;
                _visTargetReticleExpanded = _visTargetReticleEnabled;
                return;
            }

            if (feature == "outline")
            {
                _visReticleOutlineEnabled = !_visReticleOutlineEnabled;
                _visReticleOutlineExpanded = _visReticleOutlineEnabled;
                return;
            }

            if (feature == "minion")
            {
                _visMinionCirclesEnabled = !_visMinionCirclesEnabled;
                _visMinionCirclesExpanded = _visMinionCirclesEnabled;
                return;
            }

            if (feature == "siphon")
            {
                _visSiphonEnabled = !_visSiphonEnabled;
                _visSiphonExpanded = _visSiphonEnabled;
                ApplyPestilenceRgkSettingsToPlugin();
                ApplyInariusRgkSettingsToPlugin();
                return;
            }
        }

        private void ToggleVisualExpanded(string feature)
        {
            if(feature=="minimap"){_minimapExpanded=!_minimapExpanded;return;}
            if(feature=="playerbuffs"){_playerBuffsExpanded=!_playerBuffsExpanded;return;}
            if (feature == "minimapcursor")
            {
                _visMapCursorExpanded = !_visMapCursorExpanded;
                return;
            }

            if (feature == "hudlanguage")
            {
                _hudLanguageExpanded = !_hudLanguageExpanded;
                return;
            }

            if (feature == "xptracker")
            {
                _xpTrackerExpanded = !_xpTrackerExpanded;
                return;
            }

            if (feature == "playercoe")
            {
                _visPlayerCoeExpanded = !_visPlayerCoeExpanded;
                return;
            }

            if (feature == "tipshelper")
            {
                _visTipsHelperExpanded = !_visTipsHelperExpanded;
                return;
            }

            if (feature == "dangeraffixes")
            {
                _visDangerousAffixVisualsExpanded = !_visDangerousAffixVisualsExpanded;
                return;
            }

            if (feature == "elitehp")
            {
                _visEliteHpBarsExpanded = !_visEliteHpBarsExpanded;
                return;
            }

            if (feature == "elitecircles")
            {
                _visEliteGroundCirclesExpanded =
                    !_visEliteGroundCirclesExpanded;
                return;
            }

            if (feature == "simhp")
            {
                _visSimHpBarsExpanded = !_visSimHpBarsExpanded;
                return;
            }

            if (feature == "guardiansentry")
            {
                _visGuardianSentryExpanded = !_visGuardianSentryExpanded;
                return;
            }

            if (feature == "valleyofdeath")
            {
                _visValleyOfDeathExpanded = !_visValleyOfDeathExpanded;
                return;
            }

            if (feature == "partyinspector")
            {
                _visPartyInspectorExpanded = !_visPartyInspectorExpanded;
                return;
            }

            if (feature == "menubutton")
            {
                _visMenuButtonExpanded = !_visMenuButtonExpanded;
                return;
            }

            if (feature == "click")
            {
                _visClickAnimExpanded = !_visClickAnimExpanded;
                return;
            }

            if (feature == "player")
            {
                _visPlayerCircleExpanded = !_visPlayerCircleExpanded;
                return;
            }

            if (feature == "mouse")
            {
                _visMouseCircleExpanded = !_visMouseCircleExpanded;
                return;
            }

            if (feature == "line")
            {
                _visLineToTargetExpanded = !_visLineToTargetExpanded;
                return;
            }

            if (feature == "reticle")
            {
                _visTargetReticleExpanded = !_visTargetReticleExpanded;
                return;
            }

            if (feature == "outline")
            {
                _visReticleOutlineExpanded = !_visReticleOutlineExpanded;
                return;
            }

            if (feature == "minion")
            {
                _visMinionCirclesExpanded = !_visMinionCirclesExpanded;
                return;
            }

            if (feature == "siphon")
            {
                _visSiphonExpanded = !_visSiphonExpanded;
                return;
            }
        }


        private void ToggleTipsHelperOption(string option)
        {
            switch ((option ?? string.Empty).ToLowerInvariant())
            {
                case "primal": _tipsPrimalEnabled = !_tipsPrimalEnabled; break;
                case "primalarrows": _tipsPrimalArrows = !_tipsPrimalArrows; break;
                case "primaltext": _tipsPrimalText = !_tipsPrimalText; break;
                case "ancient": _tipsAncientEnabled = !_tipsAncientEnabled; break;
                case "ancientarrows": _tipsAncientArrows = !_tipsAncientArrows; break;
                case "ancienttext": _tipsAncientText = !_tipsAncientText; break;
                case "healthglobes": _tipsHealthGlobes = !_tipsHealthGlobes; break;
                case "progressorbs": _tipsProgressOrbs = !_tipsProgressOrbs; break;
                case "bloodispower": _tipsBloodIsPowerTracker = !_tipsBloodIsPowerTracker; break;
                case "playermarkers": _tipsPlayerMarkers = !_tipsPlayerMarkers; break;
                case "minimapcursor": _visMinimapCursorEnabled = !_visMinimapCursorEnabled; break;
                case "unscathed": _tipsUnscathedEnabled = !_tipsUnscathedEnabled; break;
            }
        }

        private void SetVisualColor(string f, int idx)
        {
            idx = ViClamp(idx, 0, 7);
            switch (f)
            {
                case "minimapcursor": _visMapCursorColorIdx = idx; break;
                case "player":  _visPlayerCircleColorIdx   = idx; break;
                case "mouse":   _visMouseCircleColorIdx    = idx; break;
                case "line":    _visLineToTargetColorIdx   = idx; break;
                case "reticle": _visTargetReticleColorIdx  = idx; break;
                case "outline": _visReticleOutlineColorIdx = idx; break;
                case "click":   _visClickAnimColorIdx      = idx; break;
                case "menubuttonclosed": _menuButtonClosedColorIdx = idx; break;
                case "menubuttonopen":   _menuButtonOpenColorIdx   = idx; break;
                case "minion":  _visMinionColorIdx         = idx; break;
                case "siphon":  _visSiphonColorIdx         = idx; break;
                case "guardiansentry": _visGuardianSentryColorIdx = idx; break;
                case "valleyofdeath": _visValleyOfDeathColorIdx = idx; break;
                case "tipsprimaltext": _tipsPrimalTextColorIdx = idx; break;
                case "tipsancienttext": _tipsAncientTextColorIdx = idx; break;
                case "tipsplayer1": _tipsPlayer1ColorIdx = idx; break;
                case "tipsplayer2": _tipsPlayer2ColorIdx = idx; break;
                case "tipsplayer3": _tipsPlayer3ColorIdx = idx; break;
                case "tipsplayer4": _tipsPlayer4ColorIdx = idx; break;
            }
        }

        private void AdjustVisualValue(string cmd, string f, int delta)
        {
            switch (cmd)
            {
                case "tone":
                    switch (f)
                    {
                        case "click":   _visClickAnimTone      = ViClamp(_visClickAnimTone      + delta, 0, 10); break;
                        case "player":  _visPlayerCircleTone   = ViClamp(_visPlayerCircleTone   + delta, 0, 10); break;
                        case "mouse":   _visMouseCircleTone    = ViClamp(_visMouseCircleTone    + delta, 0, 10); break;
                        case "line":    _visLineToTargetTone   = ViClamp(_visLineToTargetTone   + delta, 0, 10); break;
                        case "reticle": _visTargetReticleTone  = ViClamp(_visTargetReticleTone  + delta, 0, 10); break;
                        case "outline": _visReticleOutlineTone = ViClamp(_visReticleOutlineTone + delta, 0, 10); break;
                        case "menubuttonclosed": _menuButtonClosedTone = ViClamp(_menuButtonClosedTone + delta, 0, 10); MarkLayoutDirty(); break;
                        case "menubuttonopen":   _menuButtonOpenTone   = ViClamp(_menuButtonOpenTone   + delta, 0, 10); MarkLayoutDirty(); break;
                        case "minion":  _visMinionTone         = ViClamp(_visMinionTone         + delta, 0, 10); break;
                        case "siphon":  _visSiphonTone         = ViClamp(_visSiphonTone         + delta, 0, 10); break;
                        case "guardiansentry": _visGuardianSentryTone = ViClamp(_visGuardianSentryTone + delta, 0, 10); break;
                        case "valleyofdeath": _visValleyOfDeathTone = ViClamp(_visValleyOfDeathTone + delta, 0, 10); break;
                    }
                    break;
                case "yards":
                    if (f == "player") _visPlayerCircleYards = ViClampF(NextPlayerCircleYards(_visPlayerCircleYards, delta), 1f, 100f);
                    else if (f == "mouse") _visMouseCircleYards = ViClampF(_visMouseCircleYards + delta * 2f, 2f, 60f);
                    break;
                case "thick":
                    if (f == "minimapcursor") _visMapCursorThickness = ViClampF(_visMapCursorThickness + delta * 0.5f, 0.5f, 5.0f);
                    else if (f == "click") _visClickAnimThickness = ViClampF(_visClickAnimThickness + delta * 0.5f, 0.5f, 4.0f);
                    else if (f == "player") _visPlayerCircleThickness = ViClampF(_visPlayerCircleThickness + delta * 0.5f, 0.5f, 8f);
                    else if (f == "mouse") _visMouseCircleThickness = ViClampF(_visMouseCircleThickness + delta * 0.5f, 0.5f, 8f);
                    else if (f == "line") _visLineToTargetThickness = ViClampF(_visLineToTargetThickness + delta * 0.5f, 0.5f, 8f);
                    else if (f == "outline") _visReticleOutlineThickness = ViClampF(_visReticleOutlineThickness + delta * 0.5f, 0.5f, 8f);
                    else if (f == "minion") _visMinionThickness = ViClampF(_visMinionThickness + delta * 0.3f, 0.5f, 6f);
                    else if (f == "guardiansentry") _visGuardianSentryThickness = ViClampF(_visGuardianSentryThickness + delta * 0.2f, 0.5f, 8f);
                    else if (f == "valleyofdeath") _visValleyOfDeathThickness = ViClampF(_visValleyOfDeathThickness + delta * 0.2f, 0.5f, 8f);
                    else if (f == "elitecircle") _eliteGroundCircleThickness = ViClampF(_eliteGroundCircleThickness + delta * 0.5f, 0.5f, 10.0f);
                    break;
                case "size":
                    if (f == "minimapcursor") _visMapCursorSize = ViClampF(_visMapCursorSize + delta * 0.25f, 0.5f, 3.0f);
                    else if (f == "click") _visClickAnimSize = ViClampF(_visClickAnimSize + delta * 0.5f, 0.5f, 4.0f);
                    else if (f == "reticle") _visTargetReticleSize = ViClampF(_visTargetReticleSize + delta * 0.25f, 0.25f, 4f);
                    else if (f == "menubuttonclosed") { _menuButtonClosedSize = ViClampF(_menuButtonClosedSize + delta * 1f, 18f, 60f); _dotRect.Width = _menuButtonClosedSize; _dotRect.Height = _menuButtonClosedSize; MarkLayoutDirty(); }
                    else if (f == "menubuttonopen") { _menuButtonOpenSize = ViClampF(_menuButtonOpenSize + delta * 1f, 18f, 70f); MarkLayoutDirty(); }
                    else if (f == "tipsprimaltext") _tipsPrimalTextSize = ViClampF(_tipsPrimalTextSize + delta * 1.0f, 6f, 24f);
                    else if (f == "tipsancienttext") _tipsAncientTextSize = ViClampF(_tipsAncientTextSize + delta * 1.0f, 6f, 24f);
                    else if (f == "tipshealthdot") _tipsHealthDotSize = ViClampF(_tipsHealthDotSize + delta * 0.10f, 0.30f, 3.0f);
                    else if (f == "tipsprogressdot") _tipsProgressDotSize = ViClampF(_tipsProgressDotSize + delta * 0.10f, 0.30f, 3.5f);
                    else if (f == "tipsplayerground") _tipsPlayerGroundSize = ViClampF(_tipsPlayerGroundSize + delta * 2.0f, 12f, 60f);
                    else if (f == "tipsplayermapdot") _tipsPlayerMinimapDotSize = ViClampF(_tipsPlayerMinimapDotSize + delta * 0.5f, 3f, 14f);
                    break;
                case "dot":
                    if (f == "siphon") _visSiphonDotSize = ViClampF(_visSiphonDotSize + delta * 0.25f, 1f, 10f);
                    break;
                case "seconds":
                    if (f == "tipsprimalduration") _tipsPrimalDurationSec = ViClamp(_tipsPrimalDurationSec + delta, 0, 10);
                    else if (f == "tipsancientduration") _tipsAncientDurationSec = ViClamp(_tipsAncientDurationSec + delta, 0, 10);
                    break;
            }
        }

        private static int HudLanguageIndex(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return -1;

            for (int i = 0; i < HudLanguageCodes.Length; i++)
                if (string.Equals(HudLanguageCodes[i], code.Trim(), StringComparison.OrdinalIgnoreCase))
                    return i;

            return -1;
        }

        private static string HudLanguageName(string code)
        {
            int index = HudLanguageIndex(code);
            return index >= 0 ? HudLanguageNames[index] : "English";
        }

        private static string HudLanguageButtonName(string code)
        {
            int index = HudLanguageIndex(code);
            return index >= 0 ? HudLanguageButtonNames[index] : "ENGLISH";
        }

        private static string HudDataDirectory()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
        }

        private static string HudLanguageSettingPath()
        {
            return Path.Combine(HudDataDirectory(), "selected_language.txt");
        }

        private static string HudLanguageResourcePath(string code)
        {
            return Path.Combine(HudDataDirectory(), "strings_" + code + ".bin");
        }

        private void RefreshHudLanguageAvailability()
        {
            for (int i = 0; i < HudLanguageCodes.Length; i++)
                _hudLanguageAvailable[i] = File.Exists(HudLanguageResourcePath(HudLanguageCodes[i]));
        }

        private void RefreshHudLanguageSetting()
        {
            _hudLanguageCode = "enUS";

            try
            {
                string path = HudLanguageSettingPath();
                if (!File.Exists(path))
                    return;

                foreach (string rawLine in File.ReadAllLines(path))
                {
                    string line = (rawLine ?? string.Empty).Trim();
                    if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                        continue;

                    int index = HudLanguageIndex(line);
                    if (index >= 0)
                    {
                        _hudLanguageCode = HudLanguageCodes[index];
                        return;
                    }
                }
            }
            catch { }
        }

        private void SetHudLanguage(string code)
        {
            int index = HudLanguageIndex(code);
            if (index < 0)
            {
                _status = T("status.language_unsupported", "UNSUPPORTED HUD LANGUAGE");
                return;
            }

            string selectedCode = HudLanguageCodes[index];
            string resourcePath = HudLanguageResourcePath(selectedCode);
            if (!_hudLanguageAvailable[index])
            {
                _status = TF("status.language_missing", "MISSING {0}", Path.GetFileName(resourcePath));
                return;
            }

            try
            {
                Directory.CreateDirectory(HudDataDirectory());
                File.WriteAllText(
                    HudLanguageSettingPath(),
                    selectedCode + Environment.NewLine,
                    new UTF8Encoding(false));

                _hudLanguageCode = selectedCode;
                _status = TF("status.language_set", "HUD LANGUAGE SET TO {0} - RESTART HUD", HudLanguageName(selectedCode).ToUpperInvariant());
                MarkLayoutDirty();
            }
            catch (Exception ex)
            {
                _status = T("status.language_save_failed", "HUD LANGUAGE SAVE FAILED");
                LogDebug("HUD language save failed: " + ex.Message);
            }
        }

        // ════════════════════════════════════════════════════════════════════════
        // VISUAL DRAW HELPERS (UI rows)
        // ════════════════════════════════════════════════════════════════════════

        // Optional BCL bridge: hiding the grid never disables consumers' geometry.
        // The row exists only when the module and its data folder are installed.
        private bool RefreshMinimapControls()
        {
            int now = Environment.TickCount;
            try
            {
                if (_minimapPlugin == null)
                {
                    if (_minimapProbeAt != int.MinValue && unchecked(now-_minimapProbeAt) < 2000) return false;
                    _minimapProbeAt = now;
                    var plugin = Hud.AllPlugins.FirstOrDefault(item=>item.GetType().FullName=="Turbo.Plugins.s7o.s7o_Minimap");
                    if (plugin == null) return false;
                    var type = plugin.GetType();
                    var method = type.GetMethod("ConfigureMenu",new[]{typeof(bool),typeof(Key),typeof(Color),typeof(float)});
                    var fields = new[]{"ExpandKey","OutlineRed","OutlineGreen","OutlineBlue","CenteredOpacityPercent"}
                        .Select(name=>type.GetField(name)).ToArray();
                    if (method == null || fields.Any(field=>field==null)) return false;
                    _configureMinimap = (Action<bool,Key,Color,float>)Delegate.CreateDelegate(
                        typeof(Action<bool,Key,Color,float>),plugin,method);
                    _minimapFields = fields;
                    _minimapPlugin = plugin;
                }
                _minimapEnabled = _minimapPlugin.Enabled;
                _minimapHotkey = (Key)_minimapFields[0].GetValue(_minimapPlugin);
                _minimapColor = Color.FromArgb(ViClamp((int)_minimapFields[1].GetValue(_minimapPlugin),0,255),
                    ViClamp((int)_minimapFields[2].GetValue(_minimapPlugin),0,255),
                    ViClamp((int)_minimapFields[3].GetValue(_minimapPlugin),0,255));
                _minimapOpacity = ViClampF((float)_minimapFields[4].GetValue(_minimapPlugin),0,100);
                return true;
            }
            catch { _minimapPlugin=null;_configureMinimap=null; }
            _minimapEnabled=false;
            return false;
        }

        private void ApplyMinimapMenuSettings()
        {
            _configureMinimap?.Invoke(_minimapEnabled,_minimapHotkey,_minimapColor,_minimapOpacity);
        }

        private string MinimapHotkeyLabel()
        {
            return _minimapHotkey==Key.Grave ? "| / ~ / `" : CaptureKeyLabel(_minimapHotkey);
        }

        private void HandleMinimapAction(string[] parts)
        {
            if(parts.Length<3 || !RefreshMinimapControls())
            { _status=T("minimap.unavailable","Install the updated Minimap plugin to use these controls.");return; }
            switch(parts[2])
            {
                case "toggle": _minimapEnabled=!_minimapEnabled;break;
                case "hotkey":
                    CancelMenuHotkeyCaptures();
                    _minimapHotkeyCapture=true;
                    _status=T("minimap.key_prompt","Press a Minimap key. Escape cancels.");
                    return;
                case "color":
                    int color;
                    if(parts.Length<4 || !int.TryParse(parts[3],out color) || color<0 || color>8)return;
                    _minimapColor=color==8?Color.FromArgb(80,185,220):VisualPicker8[color];
                    break;
                case "opacity":
                    if(parts.Length<4)return;
                    _minimapOpacity=ViClampF(_minimapOpacity+(parts[3]=="-1"?-5f:5f),10f,100f);
                    break;
                default:return;
            }
            ApplyMinimapMenuSettings();
        }

        private void DrawMinimapOptionsRow(RectangleF r,int rowIdx,int part)
        {
            string help=part==0?"minimap_hotkey":part==1?"minimap_color":"minimap_opacity";
            SetHoverHelpContext("visual:"+help,T("minimap.title","Minimap"));
            RegisterHoverHelp("row",r);
            (rowIdx%2==0?_bRowAlt:_bRow).DrawRectangle(r.Left,r.Top,r.Width,r.Height);
            bool available=_minimapPlugin!=null&&_configureMinimap!=null;
            float textX=r.Left+14f;
            if(part==1)
            {
                DrawOutlinedFittedText(_fRowTitle,_fRowTitleShadow,_fRowText,_fRowTextShadow,
                    T("minimap.color_title","Unexplored color"),textX,r.Top+8f,r.Width-28f);
                EnsureVisualPickerBrushes();
                float box=Math.Min(20f,Math.Max(12f,(r.Width-60f)/9f-4f)),x=textX,y=r.Top+42f;
                for(int i=0;i<9;i++)
                {
                    var color=i==8?Color.FromArgb(80,185,220):VisualPicker8[i];
                    var swatch=new RectangleF(x,y,box,box);
                    var fill=GetVisualBrush(255,color.R,color.G,color.B,0);
                    fill.DrawRectangle(swatch);
                    (_minimapColor.ToArgb()==color.ToArgb()?_visualPickerEdgeSelected:_visualPickerEdgeNormal).DrawRectangle(swatch);
                    string action="visual:minimap:color:"+i;
                    if(available)RegisterToggleHit(action,swatch);
                    else RegisterHoverHelp(action,swatch);
                    x+=box+4f;
                }
                return;
            }
            float controlW=Math.Min(172f,r.Width*.38f);
            var control=new RectangleF(r.Right-controlW-8f,r.Top+20f,controlW,34f);
            string title=part==0?T("minimap.hotkey_title","Map hotkey"):T("minimap.opacity_title","Centered map opacity");
            string description=part==0?T("minimap.hotkey_description","Click, then press a key. Escape cancels.")
                :T("minimap.opacity_description","Lower values are more transparent.");
            DrawOutlinedFittedText(_fRowTitle,_fRowTitleShadow,_fRowText,_fRowTextShadow,
                title,textX,r.Top+8f,control.Left-textX-12f);
            var lines=WrapToggleDescription(description,ApproxCharsForToggleDescription(control.Left-textX-12f),3);
            for(int i=0;i<lines.Length;i++)DrawOutlinedTextAt(_fRowText,_fRowTextShadow,lines[i],textX,r.Top+29f+15f*i);
            if(part==0)
            {
                string label=_minimapHotkeyCapture?T("button.press","PRESS..."):MinimapHotkeyLabel();
                DrawGlossButton(control,label,_minimapHotkeyCapture,false,available);
                if(available)RegisterToggleHit("visual:minimap:hotkey",control);
                else RegisterHoverHelp("visual:minimap:hotkey",control);
            }
            else DrawToggleStepper(control,_minimapOpacity.ToString("0",CultureInfo.InvariantCulture)+"%",
                "visual:minimap:opacity:-1","visual:minimap:opacity:+1",available,26f,4f);
        }

        private Dictionary<string,object> MapViewerControls()
        {
            if(_mapViewerGet==null||_mapViewerPlugin==null||!_mapViewerPlugin.Enabled) {
                _mapViewerGet=null;_mapViewerPlugin=null;
                int tick=Hud.Game.CurrentGameTick;
                if(_mapViewerLookupTick!=int.MinValue&&tick>=_mapViewerLookupTick&&tick-_mapViewerLookupTick<60)return null;
                _mapViewerLookupTick=tick;
                foreach(var plugin in Hud.AllPlugins) {
                    if(plugin==null||!plugin.Enabled)continue;
                    var bridge=plugin as IEnumerable<KeyValuePair<string,Func<string,object[],object>>>;
                    if(bridge==null)continue;
                    foreach(var entry in bridge)if(entry.Key=="s7o.MapViewer.v1") {_mapViewerPlugin=plugin;_mapViewerGet=entry.Value;break;}
                    if(_mapViewerGet!=null)break;
                }
            }
            if(_mapViewerGet==null)return null;
            try {
                var controls=_mapViewerGet("controls",new object[0]) as Dictionary<string,object>;
                return controls!=null&&controls.ContainsKey("dataPresent")&&controls["dataPresent"] is bool
                    &&(bool)controls["dataPresent"]&&controls.ContainsKey("showGrid")&&controls["showGrid"] is bool
                    &&controls.ContainsKey("diagnostics")&&controls["diagnostics"] is bool?controls:null;
            }catch {_mapViewerGet=null;_mapViewerPlugin=null;return null;}
        }
        private Tuple<bool, bool, bool, Key, Key, Key, int[], Tuple<bool>> ZoomAwareControls()
        {
            var plugin = FindPluginByTypeName("s7o_ZoomAware");
            if (plugin == null) return null;
            try
            {
                return plugin.GetType().GetMethod("GetZoomMenuSettings")?.Invoke(plugin, null)
                    as Tuple<bool, bool, bool, Key, Key, Key, int[], Tuple<bool>>;
            }
            catch { return null; }
        }

        private bool ConfigureZoomAware(string action, int index = -1, Key key = Key.Unknown)
        {
            var plugin = FindPluginByTypeName("s7o_ZoomAware");
            if (plugin == null) return false;
            try
            {
                return true.Equals(plugin.GetType().GetMethod("ConfigureZoomMenu")?
                    .Invoke(plugin, new object[] { action, index, key }));
            }
            catch { return false; }
        }

        private void HandleZoomAwareVisualAction(string[] parts)
        {
            string action = parts[2];
            if (action == "expand") { _zoomAwareExpanded = !_zoomAwareExpanded; return; }
            int index = -1;
            if (parts.Length > 3 && !int.TryParse(parts[3], out index)) return;
            if (action == "capture")
            {
                CancelMenuHotkeyCaptures();
                if (index >= 0 && index <= 2 && ConfigureZoomAware("capture"))
                {
                    _zoomAwareKeyCapture = index;
                    _status = T("zoomaware.key_prompt", "Press an unused key. Escape cancels.");
                }
                return;
            }
            if (!ConfigureZoomAware(action, index)) return;
            if (action == "custom" || action == "add")
            {
                var settings = ZoomAwareControls();
                if (settings != null && settings.Item3)
                {
                    int count = settings.Item7.Length;
                    // Custom mode reveals Add and the first preset. Subsequent adds reveal the new row.
                    int row = count == 0 ? 6 : action == "add" ? 6 + count - (settings.Rest.Item1 ? 1 : 0) : 7;
                    _visualScroll = Math.Min(row, Math.Max(_visualScroll, row - Math.Max(1, _visualVisibleItems) + 1));
                    return;
                }
            }
            ClampVisualScroll();
        }

        private void CaptureZoomAwareKey(IKeyEvent e)
        {
            if (IsCaptureCancelKey(e.Key)) { EndZoomAwareKeyCapture(); return; }
            Keys key = KeyToWinKeys(e.Key);
            if (key == Keys.None || key == Keys.ShiftKey || key == Keys.ControlKey || key == Keys.Menu
                || key == Keys.LWin || key == Keys.RWin || key == KeyToWinKeys(MenuHotkey)
                || e.ControlPressed || e.AltPressed || e.ShiftPressed
                || !ConfigureZoomAware("key", _zoomAwareKeyCapture, e.Key))
            {
                _status = T("zoomaware.key_prompt", "Press an unused key. Escape cancels.");
                return;
            }
            _zoomAwareKeyCapture = -1;
            _status = TF("status.hotkey_set_to", "Hotkey set to {0}.", CaptureKeyLabel(e.Key));
        }

        private void EndZoomAwareKeyCapture()
        {
            if (_zoomAwareKeyCapture < 0) return;
            _zoomAwareKeyCapture = -1;
            ConfigureZoomAware("cancel");
        }

        private void DrawZoomAwareRow(RectangleF row, int rowIndex,
            Tuple<bool, bool, bool, Key, Key, Key, int[], Tuple<bool>> controls, int part)
        {
            (rowIndex % 2 == 0 ? _bRow : _bRowAlt).DrawRectangle(row.Left, row.Top, row.Width, row.Height);
            const string prefix = "visual:zoomaware:";
            var state = new RectangleF(row.Right - (part == 0 ? 202f : 164f),
                row.Top + 6f, 156f, row.Height - 12f);
            string title, description = null, label, action, help = "visual.zoomaware";
            float textRight = state.Left;
            bool active = false;
            switch (part)
            {
                case 0:
                    title = T("zoomaware.title", "Zoom Aware");
                    description = T("zoomaware.description", "Keeps overlays aligned at extended zoom. Requires access to Diablo III memory.");
                    active = controls.Item1; label = DisplayText(active ? "ON" : "OFF"); action = "toggle";
                    break;
                case 1:
                    title = T("zoomaware.zoomout", "Zoom Out");
                    description = T("zoomaware.zoomout_description", "Turn off these zoom controls if you use another zoom tool.");
                    help += "_zoomout";
                    active = controls.Item2; label = DisplayText(active ? "ON" : "OFF"); action = "zoomout";
                    break;
                case 2: case 3: case 4:
                    int slot = part - 2;
                    title = slot == 0 ? T("zoomaware.toggle_key", "Toggle Zoom Hotkey")
                        : slot == 1 ? T("zoomaware.in_key", "Zoom In Hotkey") : T("zoomaware.out_key", "Zoom Out Hotkey");
                    help += slot == 0 ? "_toggle_key" : slot == 1 ? "_in_key" : "_out_key";
                    description = slot == 0 ? T("zoomaware.toggle_brief", "Switch between 0.00 and this character's saved zoom.")
                        : slot == 1 ? T("zoomaware.in_brief", "Move one step closer.")
                        : T("zoomaware.out_brief", "Move one step farther out.");
                    active = _zoomAwareKeyCapture == slot;
                    label = active ? T("hud.text.press", "PRESS") :
                        CaptureKeyLabel(slot == 0 ? controls.Item4 : slot == 1 ? controls.Item5 : controls.Item6);
                    action = "capture:" + slot;
                    break;
                case 5:
                    title = T("zoomaware.intervals", "Zoom Intervals");
                    description = T("zoomaware.interval_mode", "Choose the default steps or build a list of custom presets.");
                    help += "_intervals";
                    active = controls.Item3;
                    label = active ? T("zoomaware.custom", "Custom") : T("zoomaware.default", "Default 0.25");
                    action = "custom";
                    break;
                case 6:
                    title = T("zoomaware.presets", "Custom Zoom Presets");
                    description = T("zoomaware.add_brief", "Add a zoom stop. 0.00 is always included.");
                    help += "_add";
                    label = T("zoomaware.add", "Add"); action = "add";
                    break;
                default:
                    int index = part - 7;
                    title = T("zoomaware.interval", "Zoom Level");
                    help += "_preset";
                    description = T("zoomaware.preset_brief", "Adjust this zoom level or delete it.");
                    label = T("zoomaware.delete", "Delete");
                    action = "delete:" + index;
                    var stepper = new RectangleF(state.Left - 158f, state.Top, 150f, state.Height);
                    textRight = stepper.Left;
                    SetHoverHelpContext("cat:" + help, title);
                    if (index == controls.Item7.Length - 1)
                    {
                        var pulse = new RectangleF(stepper.Left - 122f, state.Top, 114f, state.Height);
                        textRight = pulse.Left;
                        DrawGlossButton(pulse, T("zoomaware.pulse_only", "Pulse Only"), controls.Rest.Item1, false, true);
                        RegisterToggleHit(prefix + "pulse", pulse);
                    }
                    DrawToggleStepper(stepper, (controls.Item7[index] / 100f).ToString("+0.00;-0.00;0.00", CultureInfo.CurrentCulture),
                        prefix + "minus:" + index, prefix + "plus:" + index, true, 28f, 4f, plusOnLeft: true);
                    RegisterHoverHelp("row", new RectangleF(stepper.Left + 32f, stepper.Top, stepper.Width - 64f, stepper.Height));
                    break;
            }

            SetHoverHelpContext("cat:" + help, title);
            RegisterHoverHelp("row", row);
            float x = row.Left + (part == 0 ? 12f : 28f);
            DrawOutlinedTextAt(_fRowTitle, _fRowTitleShadow, title, x, row.Top + 8f);
            if (description != null)
            {
                var lines = WrapToggleDescription(description, ApproxCharsForToggleDescription(textRight - x - 12f), 3);
                for (int i = 0; i < lines.Length && i < 3; i++)
                    DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[i], x, row.Top + 29f + 15f * i);
            }
            DrawGlossButton(state, label, active, false, true);
            RegisterToggleHit(prefix + action, state);
            if (part != 0) return;
            var expand = new RectangleF(row.Right - 38f, state.Top, 30f, state.Height);
            DrawGlossButton(expand, _zoomAwareExpanded ? "-" : "+", _zoomAwareExpanded, false, true);
            RegisterToggleHit(prefix + "expand", expand);
        }

        private void DrawMapViewerRow(RectangleF r,int rowIdx,Dictionary<string,object> controls,bool debugRow)
        {
            (rowIdx%2==0?_bRow:_bRowAlt).DrawRectangle(r.Left,r.Top,r.Width,r.Height);
            float expandWidth=debugRow?0f:36f;
            var state=new RectangleF(r.Right-expandWidth-164f,r.Top+6f,156f,r.Height-12f);
            float x=r.Left+(debugRow?28f:12f),width=Math.Max(40f,state.Left-x-12f);
            string title=debugRow?T("mapviewer.debug.title","Debug Logging"):T("mapviewer.title","Map Viewer");
            string description=debugRow?T("mapviewer.debug.description","Write bounded map and consumer diagnostics. Leave off for normal play.")
                :T("mapviewer.description","Show the map grid and collision outlines. Geometry remains available when the grid is hidden.");
            SetHoverHelpContext(debugRow?"cat:visual.mapviewer_debug":"cat:visual.mapviewer",title);
            RegisterHoverHelp("row",r);
            DrawOutlinedTextAt(_fRowTitle,_fRowTitleShadow,title,x,r.Top+8f);
            var lines=WrapToggleDescription(description,ApproxCharsForToggleDescription(width),3);
            for(int i=0;i<lines.Length&&i<3;i++)DrawOutlinedTextAt(_fRowText,_fRowTextShadow,lines[i],x,r.Top+29f+15f*i);
            bool on=(bool)controls[debugRow?"diagnostics":"showGrid"];
            DrawGlossButton(state,DisplayText(on?"ON":"OFF"),on,false,true);
            RegisterToggleHit(debugRow?"visual:mapviewer:debug":"visual:mapviewer:grid",state);
            if(!debugRow) {
                var expand=new RectangleF(r.Right-38f,r.Top+6f,30f,r.Height-12f);
                DrawGlossButton(expand,_mapViewerExpanded?"-":"+",_mapViewerExpanded,false,true);
                RegisterToggleHit("visual:mapviewer:expand",expand);
            }
        }
        private void DrawHudLanguageFeatureRow(RectangleF r, bool expanded, int rowIdx)
        {
            SetHoverHelpContext("visual:hudlanguage",DisplayText("HUD Language"));
            RegisterHoverHelp("row",r);
            const float stateW = 156f;
            const float expandW = 30f;

            (rowIdx % 2 == 0 ? _bRow : _bRowAlt).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            RectangleF expandR = new RectangleF(r.Right - expandW - 8f, r.Top + 6f, expandW, r.Height - 12f);
            RectangleF stateR = new RectangleF(expandR.Left - stateW - 6f, r.Top + 6f, stateW, r.Height - 12f);

            float textX = r.Left + 12f;
            float textW = Math.Max(40f, stateR.Left - textX - 12f);

            DrawOutlinedTextAt(_fRowTitle, _fRowTitleShadow, T("menu.language.title", "HUD Language"), textX, r.Top + 8f);
            string[] lines = WrapToggleDescription(T("menu.language.description", "Changes FreeHUD localized text. Restart HUD after selecting a language."), ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 29f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);

            string expandAction = "visual:expand:hudlanguage";
            DrawGlossButton(stateR, HudLanguageButtonName(_hudLanguageCode), true, false, false);
            RegisterToggleHit(expandAction, stateR);

            DrawGlossButton(expandR, expanded ? "-" : "+", expanded, false, true);
            RegisterToggleHit(expandAction, expandR);
        }

        private void DrawHudLanguageOptionRow(RectangleF r, int rowIdx, int languageIndex)
        {
            if (languageIndex < 0 || languageIndex >= HudLanguageCodes.Length)
                return;

            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            string code = HudLanguageCodes[languageIndex];
            string name = HudLanguageNames[languageIndex];
            SetHoverHelpContext("visual:hudlanguage",name);
            RegisterHoverHelp("visual:language:"+code,r);
            bool selected = string.Equals(_hudLanguageCode, code, StringComparison.OrdinalIgnoreCase);
            bool available = _hudLanguageAvailable[languageIndex];

            const float buttonW = 146f;
            RectangleF buttonR = new RectangleF(r.Right - buttonW - 8f, r.Top + 8f, buttonW, r.Height - 16f);
            float textX = r.Left + 28f;
            float textW = Math.Max(40f, buttonR.Left - textX - 12f);

            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                name, textX, r.Top + 9f, textW);
            DrawOutlinedTextAt(_fRowText, _fRowTextShadow, TF("menu.language.restart_required", "{0} - Restart required", code), textX, r.Top + 37f);

            string buttonText = !available ? "MISSING" : selected ? "SELECTED" : "SELECT";
            DrawGlossButton(buttonR, buttonText, selected, false, false);

            if (available && !selected)
                RegisterToggleHit("visual:language:" + code, buttonR);
        }

        private void DrawVisualFeatureRow(RectangleF r, string feature, string title, string description,
            bool enabled, bool expanded, int rowIdx)
        {
            SetHoverHelpContext("visual:"+feature,DisplayText(title));
            RegisterHoverHelp("row",r);
            const float starW   = 32f;
            const float stateW  = 120f;
            const float expandW = 30f;

            (rowIdx % 2 == 0 ? _bRow : _bRowAlt).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            RectangleF starR   = new RectangleF(r.Left + 7f, r.Top + (r.Height - 32f) * 0.5f, starW, 32f);
            RectangleF expandR = new RectangleF(r.Right - expandW - 8f, r.Top + 6f, expandW, r.Height - 12f);
            RectangleF stateR  = new RectangleF(expandR.Left - stateW - 6f, r.Top + 6f, stateW, r.Height - 12f);

            float textX    = starR.Right + 12f;
            float textRight = stateR.Left - 12f;
            float textW    = Math.Max(40f, textRight - textX);

            DrawStarButton(starR, _visualFavorites.Contains(feature));
            RegisterToggleHit("visual:star:" + feature, starR);

            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                title, textX, r.Top + 8f, textW);

            if (!string.IsNullOrWhiteSpace(description))
            {
                // Player CoE has a long two-line summary and enough real space in this
                // row. Skip the universal conservative safety gap for this one feature.
                int wrapChars = string.Equals(feature, "playercoe", StringComparison.OrdinalIgnoreCase)
                    ? ApproxCharsForWidth(Math.Max(40f, textW - 8f), 6.2f)
                    : ApproxCharsForToggleDescription(textW);

                string[] lines = WrapToggleDescription(description, wrapChars, 3);
                if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 29f);
                if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
                if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);
            }

            DrawGlossButton(stateR, enabled ? "ON" : "OFF", enabled, false, false);
            RegisterToggleHit("visual:toggle:" + feature, stateR);

            DrawGlossButton(expandR, expanded ? "-" : "+", expanded, false, true);
            RegisterToggleHit("visual:expand:" + feature, expandR);
        }

        private void DrawVisualOptionsRow(RectangleF r, string feature, int rowIdx,
            int colorIdx, int tone, bool hasTone, bool hasYards, float yards,
            bool hasThick, float thick, bool hasSize, float size, bool hasDot, float dot,
            string tonedLabel, string yardsLabel, string thickLabel)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            if (feature == "click")
            {
                float clickMidY = r.Top + r.Height * 0.5f;
                float clickH = 30f;
                float clickX = r.Left + 51f;

                // Slightly narrower color rectangle so the three wider steppers fit cleanly.
                RectangleF clickColorR = new RectangleF(clickX, clickMidY - 10f, 172f, 22f);
                DrawVisualColorPickerInline(clickColorR, "click", _visClickAnimColorIdx, _visClickAnimTone);

                clickX = clickColorR.Right + 14f;

                // Adaptive width keeps buttons readable without overflowing the row.
                float availableForSteps = Math.Max(1f, r.Right - clickX - 8f);
                float clickStepW = Math.Max(122f, Math.Min(150f, (availableForSteps - 20f) / 3f));

                RectangleF toneR = new RectangleF(clickX, clickMidY - clickH * 0.5f, clickStepW, clickH);
                DrawVisualStepperWide(
                    toneR,
                    "Tone",
                    _visClickAnimTone.ToString(CultureInfo.InvariantCulture),
                    "visual:tone:click:-1",
                    "visual:tone:click:+1");

                clickX = toneR.Right + 10f;

                RectangleF sizeR = new RectangleF(clickX, clickMidY - clickH * 0.5f, clickStepW, clickH);
                DrawVisualStepperWide(
                    sizeR,
                    "Size",
                    FormatVisualFloat(_visClickAnimSize),
                    "visual:size:click:-1",
                    "visual:size:click:+1");

                clickX = sizeR.Right + 10f;

                RectangleF lineR = new RectangleF(clickX, clickMidY - clickH * 0.5f, clickStepW, clickH);
                DrawVisualStepperWide(
                    lineR,
                    "Line",
                    FormatVisualFloat(_visClickAnimThickness),
                    "visual:thick:click:-1",
                    "visual:thick:click:+1");

                return;
            }

            float midY  = r.Top + r.Height * 0.5f;
            float stepH = 30f;
            float stepY = midY - stepH * 0.5f;

            // Color swatches inline left
            // Align with feature row text: star inset(7) + starW(32) + text gap(12) = 51
            RectangleF colorR = new RectangleF(r.Left + 51f, midY - 9f, 190f, 20f);
            DrawVisualColorPickerInline(colorR, feature, colorIdx, tone);

            // Steppers flow left-to-right after color picker
            float x = colorR.Right + 14f;
            float stepW = 136f;

            if (hasYards)
            {
                DrawVisualStepperWide(new RectangleF(x, stepY, stepW, stepH),
                    "Yards", FormatVisualFloat(yards),
                    "visual:yards:" + feature + ":-1", "visual:yards:" + feature + ":+1");
                x += stepW + 10f;
            }
            if (hasThick)
            {
                DrawVisualStepperWide(new RectangleF(x, stepY, stepW, stepH),
                    "Line", FormatVisualFloat(thick),
                    "visual:thick:" + feature + ":-1", "visual:thick:" + feature + ":+1");
                x += stepW + 10f;
            }
            if (hasSize)
            {
                DrawVisualStepperWide(new RectangleF(x, stepY, stepW, stepH),
                    "Size", FormatVisualFloat(size),
                    "visual:size:" + feature + ":-1", "visual:size:" + feature + ":+1");
                x += stepW + 10f;
            }
            if (hasDot)
            {
                DrawVisualStepperWide(new RectangleF(x, stepY, stepW, stepH),
                    "Dot", FormatVisualFloat(dot),
                    "visual:dot:" + feature + ":-1", "visual:dot:" + feature + ":+1");
                x += stepW + 10f;
            }
            if (hasTone)
            {
                DrawVisualStepperWide(new RectangleF(x, stepY, stepW, stepH),
                    "Tone", tone.ToString(CultureInfo.InvariantCulture),
                    "visual:tone:" + feature + ":-1", "visual:tone:" + feature + ":+1");
            }
        }


        private void DrawVisualColorPickerInline(RectangleF r, string feature, int colorIdx, int tone)
        {
            DrawToggleColorPickerInline(r, colorIdx, tone, "visual:color:" + feature + ":");
        }
        private void DrawToggleColorPickerInline(RectangleF r, int colorIdx, int tone, string actionPrefix)
        {
            const float box = 18f;
            const float gap = 4f;

            colorIdx = ViClamp(colorIdx, 0, 7);
            tone = ViClamp(tone, 0, 10);
            EnsureVisualPickerBrushes();

            float x = r.Left;
            float y = r.Top + (r.Height - box) * 0.5f;
            for (int i = 0; i < 8; i++)
            {
                RectangleF sw = new RectangleF(x, y, box, box);
                IBrush fill = _visualPickerFillBrushes[i, tone];
                if (fill != null)
                    fill.DrawRectangle(sw.Left, sw.Top, sw.Width, sw.Height);

                IBrush edge = i == colorIdx ? _visualPickerEdgeSelected : _visualPickerEdgeNormal;
                if (edge != null)
                    edge.DrawRectangle(sw.Left, sw.Top, sw.Width, sw.Height);

                RegisterToggleHit(actionPrefix + i.ToString(CultureInfo.InvariantCulture), sw);
                x += box + gap;
            }
        }

        private void DrawVisualStepperWide(RectangleF r, string label, string valueText, string minusAction, string plusAction)
        {
            DrawToggleStepper(r, s7o_Localization.DisplayButton(label) + " " + valueText, minusAction, plusAction, true, 24f, 4f);
        }
        private void DrawToggleStepper(RectangleF r, string centerText, string minusAction, string plusAction, bool enabled, float buttonWidth, float gap, bool plusOnLeft = false)
        {
            var left = new RectangleF(r.Left, r.Top, buttonWidth, r.Height);
            var right = new RectangleF(r.Right - buttonWidth, r.Top, buttonWidth, r.Height);
            var minus = plusOnLeft ? right : left;
            var plus = plusOnLeft ? left : right;
            var center = new RectangleF(left.Right + gap, r.Top, Math.Max(30f, r.Width - buttonWidth * 2f - gap * 2f), r.Height);

            DrawGlossButton(minus, "-", enabled && IsVisualButtonFlashActive(minusAction), false, enabled);
            DrawGlossButton(center, centerText, false, false, enabled);
            DrawGlossButton(plus, "+", enabled && IsVisualButtonFlashActive(plusAction), false, enabled);

            RegisterHoverHelp(minusAction,minus);RegisterHoverHelp(plusAction,plus);
            RegisterHoverHelp(plusAction,center);
            if (!enabled)
                return;

            RegisterToggleHit(minusAction, minus);
            RegisterToggleHit(plusAction, plus);
        }

        private static string FormatVisualFloat(float value)
        {
            if (Math.Abs(value - (float)Math.Round(value)) < 0.001f)
                return ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }


                private static bool IsCustomVisualFeature(string feature)
        {
            return feature == "minimap" || feature == "playerbuffs" || feature == "hudlanguage" || feature == "xptracker" || feature == "playercoe" || feature == "tipshelper" || feature == "dangeraffixes" || feature == "elitehp" || feature == "elitecircles" || feature == "simhp" || feature == "menubutton" || feature == "partyinspector";
        }


                private int GetCustomVisualExpandedRowCount(string feature)
        {
            if(feature=="minimap")return 3;
            if(feature=="playerbuffs")return 6+PlayerBuffsPreviewRows();
            if (feature == "hudlanguage")
                return HudLanguageCodes.Length;

            if (feature == "xptracker")
                return 1;

            if (feature == "playercoe")
                return 5;

            if (feature == "tipshelper")
                return _visMapCursorExpanded ? 16 : 15;

            if (feature == "dangeraffixes")
                return 26;

            if (feature == "elitehp")
                return 2;

            if (feature == "elitecircles")
                return 3;

            if (feature == "simhp")
                return 2;

            if (feature == "menubutton")
                return 2;

            if (feature == "partyinspector")
                return 1;

            return 0;
        }


        private void DrawPreviewDashCircle(IBrush brush, float cx, float cy, float r, int segments)
        {
            if (brush == null || segments <= 0 || r <= 0)
                return;

            for (int i = 0; i < segments; i += 2)
            {
                double a1 = (Math.PI * 2.0 * i) / segments;
                double a2 = (Math.PI * 2.0 * (i + 1)) / segments;
                float x1 = cx + (float)Math.Cos(a1) * r;
                float y1 = cy + (float)Math.Sin(a1) * r;
                float x2 = cx + (float)Math.Cos(a2) * r;
                float y2 = cy + (float)Math.Sin(a2) * r;
                brush.DrawLine(x1, y1, x2, y2);
            }
        }

        private void DrawPreviewSolidCircle(IBrush brush, float cx, float cy, float r)
        {
            if (brush == null || r <= 0)
                return;

            brush.DrawEllipse(cx, cy, r, r);
        }

        private void DrawPreviewMiniTextBar(RectangleF r, IBrush fill, string text)
        {
            if (fill != null)
                fill.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            if (_bPreviewBorder != null)
                _bPreviewBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            if (!string.IsNullOrEmpty(text))
                DrawCenteredOutlinedTextExact(_fRowText, _fRowTextShadow, text, r);
        }

                private void DrawEffectPreviewBox(RectangleF box, string kind)
        {
            if (_bPreviewBlack != null)
                _bPreviewBlack.DrawRectangle(box.Left, box.Top, box.Width, box.Height);
            if (_bPreviewBorder != null)
                _bPreviewBorder.DrawRectangle(box.Left, box.Top, box.Width, box.Height);

            float cx = box.Left + box.Width * 0.5f;
            float cy = box.Top + box.Height * 0.5f;
            float maxR = Math.Min(box.Width, box.Height) * 0.42f;

            if (kind == "plague")
            {
                DrawPreviewDashCircle(_bPrevGreenDash, cx, cy, maxR * 0.72f, 28);
            }
            else if (kind == "arcanespawn")
            {
                DrawPreviewDashCircle(_bPrevPurpleDash, cx, cy, maxR * 0.42f, 18);
            }
            else if (kind == "moltenexplosion")
            {
                DrawPreviewDashCircle(_bPrevRedDash, cx, cy, maxR * 0.80f, 30);
            }
            else if (kind == "desecrator")
            {
                DrawPreviewDashCircle(_bPrevRedDash, cx, cy, maxR * 0.54f, 24);
            }
            else if (kind == "thunderstorm")
            {
                DrawPreviewDashCircle(_bPrevBlueDash, cx, cy, maxR * 0.86f, 30);

                if (_bPrevBlueDash != null)
                {
                    _bPrevBlueDash.DrawLine(cx - 7f, box.Top + 8f, cx + 4f, cy - 1f);
                    _bPrevBlueDash.DrawLine(cx + 4f, cy - 1f, cx - 3f, cy + 3f);
                    _bPrevBlueDash.DrawLine(cx - 3f, cy + 3f, cx + 8f, box.Bottom - 8f);
                }
            }
            else if (kind == "frozen")
            {
                DrawPreviewDashCircle(_bPrevBlueDash, cx, cy, maxR * 0.84f, 30);
            }
            else if (kind == "frozenpulse")
            {
                DrawPreviewDashCircle(_bPrevBlueDash, cx, cy, maxR * 0.76f, 28);
            }
            else if (kind == "ghom")
            {
                DrawPreviewDashCircle(_bPrevGreenDash, cx, cy, maxR * 0.96f, 34);
            }
            else if (kind == "grotesque")
            {
                DrawPreviewDashCircle(_bPrevRedDash, cx, cy, maxR * 0.96f, 34);
            }
            else if (kind == "orbiter")
            {
                DrawPreviewDashCircle(_bPrevBlueDash, cx, cy, maxR * 0.35f, 18);
                DrawPreviewDashCircle(_bPrevBlueDash, cx, cy, maxR * 0.92f, 34);
            }
            else if (kind == "waller")
            {
                if (_bPrevOrangeDash != null)
                {
                    float rw = maxR * 1.35f;
                    float rh = maxR * 0.42f;
                    _bPrevOrangeDash.DrawRectangle(
                        cx - rw * 0.5f,
                        cy - rh * 0.5f,
                        rw,
                        rh);
                }
            }
            else if (kind == "poisontrails")
            {
                DrawPreviewDashCircle(_bPrevGreenDash, cx, cy, maxR * 0.45f, 20);
                DrawPreviewDashCircle(_bPrevGreenDash, cx + maxR * 0.28f, cy - maxR * 0.18f, maxR * 0.28f, 14);
            }
            else if (kind == "bossfallingrocks")
            {
                DrawPreviewDashCircle(_bPrevOrangeDash, cx, cy, maxR * 0.82f, 30);
            }
            else if (kind == "bossleaptelegraphs")
            {
                DrawPreviewDashCircle(_bPrevRedDash, cx, cy, maxR * 0.90f, 32);
            }
            else if (kind == "bossmeteors")
            {
                DrawPreviewDashCircle(_bPrevOrangeDash, cx, cy, maxR * 0.72f, 28);
                DrawPreviewDashCircle(_bPrevRedDash, cx, cy, maxR * 0.38f, 18);
            }
            else if (kind == "bosskullehazards")
            {
                DrawPreviewDashCircle(_bPrevPurpleDash, cx, cy, maxR * 0.76f, 28);
                DrawPreviewDashCircle(_bPrevBlueDash, cx, cy, maxR * 0.48f, 20);
            }
            else if (kind == "bossblighterhazards")
            {
                DrawPreviewDashCircle(_bPrevGreenDash, cx, cy, maxR * 0.78f, 28);
                DrawPreviewDashCircle(_bPrevGreenDash, cx + maxR * 0.25f, cy - maxR * 0.15f, maxR * 0.34f, 16);
            }
            else if (kind == "bossratkinghazards")
            {
                DrawPreviewDashCircle(_bPrevPurpleDash, cx, cy, maxR * 0.86f, 32);
                DrawPreviewDashCircle(_bPrevOrangeDash, cx - maxR * 0.20f, cy + maxR * 0.10f, maxR * 0.38f, 18);
            }
            else if (kind == "labels")
            {
                DrawPreviewMiniTextBar(new RectangleF(box.Left + 10f, cy - 14f, box.Width - 20f, 13f), _bPrevOrangeDash, "MOLTEN");
                DrawPreviewMiniTextBar(new RectangleF(box.Left + 16f, cy + 4f, box.Width - 32f, 11f), _bPrevGrey, "FAST");
            }
            else if (kind == "dangerlabels")
            {
                DrawPreviewSolidCircle(_bPrevRedDash, box.Left + 18f, cy, 4f);

                RectangleF labelRect = new RectangleF(box.Left + 30f, cy - 7f, box.Width - 42f, 14f);

                if (_bPrevRedDash != null)
                    _bPrevRedDash.DrawRectangle(labelRect.Left, labelRect.Top, labelRect.Width, labelRect.Height);

                DrawCenteredOutlinedTextExact(_fRowText, _fRowTextShadow, "ANARCH", labelRect);
            }
            else
            {
                DrawPreviewDashCircle(_bPrevGrey, cx, cy, maxR * 0.70f, 20);
            }
        }


        private void DrawSingleToggleOptionRow(
            RectangleF r,
            int rowIdx,
            string title,
            string desc,
            bool enabled,
            string action,
            string previewKind)
        {
            SetHoverHelpContext(action,title);
            RegisterHoverHelp("row",r);
            if (string.IsNullOrWhiteSpace(title))
                return;

            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            bool showPreview =
                string.Equals(previewKind, "labels", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(previewKind, "dangerlabels", StringComparison.OrdinalIgnoreCase);

            float btnW = 74f;
            RectangleF btn = new RectangleF(r.Right - btnW - 8f, r.Top + 8f, btnW, r.Height - 16f);

            float textX;

            if (showPreview)
            {
                RectangleF preview = new RectangleF(r.Left + 8f, r.Top + 7f, 104f, r.Height - 14f);
                DrawEffectPreviewBox(preview, previewKind);
                textX = preview.Right + 12f;
            }
            else
            {
                textX = r.Left + 14f;
            }

            float textW = Math.Max(30f, btn.Left - textX - 10f);

            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                title, textX, r.Top + 8f, textW);
            string[] lines = WrapToggleDescription(desc, ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 28f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 60f);

            DrawGlossButton(btn, enabled ? "ON" : "OFF", enabled || IsVisualButtonFlashActive(action), false, true);
            RegisterToggleHit(action, btn);
        }

                private string PartyInspectorHotkeyLabel()
        {
            if (_partyInspectorHotkey == Key.Unknown)
                return "None";

            string s = _partyInspectorHotkey.ToString();
            if (s.Length == 2 && s[0] == 'D' && char.IsDigit(s[1]))
                return s.Substring(1);

            return CompactKeyName(s);
        }

        private void DrawEliteHpBarPreviewRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            RectangleF labelR = new RectangleF(r.Left + 14f, r.Top + 3f, r.Width - 28f, 18f);
            RectangleF defaultR = new RectangleF(r.Left + 14f, r.Top + 22f, r.Width - 28f, 15f);
            RectangleF previewR = new RectangleF(r.Left + 14f, r.Top + 39f, r.Width - 28f, r.Height - 43f);

            DrawCenteredTextExact(_fSection, "Elite Health Bar Preview (1:1 pixels)", labelR);
            DrawCenteredTextExact(_fRowText,
                TF("hud.visual.elite_hp.default_size", "Default: {0} x {1} pixels",
                    FormatVisualFloat(EliteHpBarDefaultWidth),
                    FormatVisualFloat(EliteHpBarDefaultHeight)),
                defaultR);
            DrawEliteHpPreviewBar(previewR, IsEliteHealthBarsFeatureEnabled(),
                _eliteHpBarWidth, _eliteHpBarHeight);
        }

        private void DrawEliteHpBarControlsRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float stepW = 176f;
            const float gap = 14f;
            const float stepH = 30f;

            float totalW = stepW * 2f + gap;
            float x = r.Left + Math.Max(14f, (r.Width - totalW) * 0.5f);

            RectangleF labelR = new RectangleF(r.Left + 14f, r.Top + 3f, r.Width - 28f, 18f);
            RectangleF defaultR = new RectangleF(r.Left + 14f, r.Top + 22f, r.Width - 28f, 15f);
            RectangleF widthR = new RectangleF(x, r.Top + 41f, stepW, stepH);
            RectangleF heightR = new RectangleF(widthR.Right + gap, r.Top + 41f, stepW, stepH);

            DrawCenteredTextExact(_fSection, "Elite Health Bar Dimensions", labelR);
            DrawCenteredTextExact(_fRowText,
                TF("hud.visual.elite_hp.defaults", "Defaults: Width {0} | Height {1}",
                    FormatVisualFloat(EliteHpBarDefaultWidth),
                    FormatVisualFloat(EliteHpBarDefaultHeight)),
                defaultR);
            DrawVisualStepperWide(widthR, "Width", FormatVisualFloat(_eliteHpBarWidth),
                "visual:elitehp:width:-1", "visual:elitehp:width:+1");
            DrawVisualStepperWide(heightR, "Height", FormatVisualFloat(_eliteHpBarHeight),
                "visual:elitehp:height:-1", "visual:elitehp:height:+1");
        }

        private void DrawEliteGroundCircleInfoRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            RectangleF titleR = new RectangleF(r.Left + 14f, r.Top + 3f, r.Width - 28f, 18f);
            RectangleF line1R = new RectangleF(r.Left + 14f, r.Top + 31f, r.Width - 28f, 16f);
            RectangleF line2R = new RectangleF(r.Left + 14f, r.Top + 50f, r.Width - 28f, 16f);

            DrawCenteredTextExact(_fSection, "Elite Hitbox Circles", titleR);
            DrawCenteredTextExact(_fRowText,
                "Uses each elite's native RadiusBottom and matching health-bar color.", line1R);
            DrawCenteredTextExact(_fRowText,
                TF("hud.visual.elite_circle.default_thickness", "Default line thickness: {0} | Thick black contrast outline",
                    FormatVisualFloat(EliteGroundCircleDefaultThickness)),
                line2R);
        }

        private void DrawEliteGroundCirclePreviewRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            RectangleF previewR = new RectangleF(r.Left + 22f, r.Top + 7f, r.Width - 44f, r.Height - 14f);
            DrawEliteCirclePreview(previewR);
        }

        private void DrawEliteGroundCircleControlsRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float stepW = 230f;
            const float stepH = 30f;
            float x = r.Left + Math.Max(14f, (r.Width - stepW) * 0.5f);

            RectangleF labelR = new RectangleF(r.Left + 14f, r.Top + 3f, r.Width - 28f, 18f);
            RectangleF defaultR = new RectangleF(r.Left + 14f, r.Top + 22f, r.Width - 28f, 15f);
            RectangleF lineR = new RectangleF(x, r.Top + 41f, stepW, stepH);

            DrawCenteredTextExact(_fSection, "Elite Hitbox Circle Thickness", labelR);
            DrawCenteredTextExact(_fRowText,
                TF("hud.visual.elite_circle.default_value", "Default: {0}",
                    FormatVisualFloat(EliteGroundCircleDefaultThickness)),
                defaultR);

            DrawVisualStepperWide(lineR, "Line", FormatVisualFloat(_eliteGroundCircleThickness),
                "visual:thick:elitecircle:-1", "visual:thick:elitecircle:+1");
        }

        private void DrawEliteHpPreviewBar(RectangleF area, bool enabled, float width, float height)
        {
            if (area.Width <= 10f || area.Height <= 8f)
                return;

            // BarWidth/BarHeight are screen pixels in s7o_EliteHealthBars. Keep the
            // default 270x22 preview at true 1:1 scale; clamp only when a user grows
            // it beyond the available menu preview area.
            float w = ViClampF(width, 8f, Math.Max(8f, area.Width - 6f));
            float h = ViClampF(height, 4f, Math.Max(4f, area.Height - 4f));
            float x = area.Left + Math.Max(0f, (area.Width - w) * 0.5f);
            float y = area.Top + Math.Max(0f, (area.Height - h) * 0.5f);
            float pad = (3f * 2f < w && 3f * 2f < h) ? 3f : 0f;
            float fillX = x + pad;
            float fillY = y + pad;
            float fillW = Math.Max(1f, w - pad * 2f);
            float fillH = Math.Max(1f, h - pad * 2f);
            float hpW = fillW * 0.72f;
            int alpha = enabled ? 240 : 150;

            IBrush background = GetVisualBrush(Math.Max(70, (int)(alpha * 0.86f)), 15, 15, 15, 0f);
            IBrush border = GetVisualBrush(alpha, 0, 0, 0, 3f);
            if (background != null) background.DrawRectangle(x, y, w, h);

            int rr = enabled ? 255 : 70;
            int gg = enabled ? 165 : 70;
            int bb = enabled ? 35 : 70;
            IBrush fill = GetVisualBrush(alpha, rr, gg, bb, 0f);
            if (fill != null) fill.DrawRectangle(fillX, fillY, hpW, fillH);

            if (fillH >= 5f)
            {
                IBrush hi = GetVisualBrush(alpha, ViClamp(rr + 45, 0, 255), ViClamp(gg + 40, 0, 255), ViClamp(bb + 35, 0, 255), 0f);
                IBrush shade = GetVisualBrush(alpha, (int)(rr * 0.70f), (int)(gg * 0.62f), (int)(bb * 0.62f), 0f);
                if (hi != null) hi.DrawRectangle(fillX, fillY, hpW, fillH * 0.45f);
                if (shade != null) shade.DrawRectangle(fillX, fillY + fillH * 0.72f, hpW, fillH * 0.28f);
            }

            if (border != null) border.DrawRectangle(x, y, w, h);
        }

        private void DrawEliteCirclePreview(RectangleF area)
        {
            if (area.Width <= 30f || area.Height <= 12f)
                return;

            int alpha = _visEliteGroundCirclesEnabled ? 230 : 130;
            int outlineAlpha = _visEliteGroundCirclesEnabled ? 245 : 155;
            float thickness = ViClampF(_eliteGroundCircleThickness, 0.5f, 10.0f);
            float outlineThickness = thickness + EliteGroundCircleOutlineExtraThickness;
            float radiusX = Math.Min(76f, Math.Max(42f, area.Width * 0.12f));
            float radiusY = Math.Min(24f, Math.Max(15f, area.Height * 0.38f));
            float cy = area.Top + area.Height * 0.50f;

            IBrush outline = GetVisualBrush(outlineAlpha, 0, 0, 0, outlineThickness);
            IBrush champion = GetVisualBrush(alpha,
                _visEliteGroundCirclesEnabled ? 70 : 80,
                _visEliteGroundCirclesEnabled ? 140 : 80,
                _visEliteGroundCirclesEnabled ? 255 : 80,
                thickness);
            IBrush rare = GetVisualBrush(alpha,
                _visEliteGroundCirclesEnabled ? 255 : 80,
                _visEliteGroundCirclesEnabled ? 165 : 80,
                _visEliteGroundCirclesEnabled ? 35 : 80,
                thickness);
            IBrush juggernaut = GetVisualBrush(alpha,
                _visEliteGroundCirclesEnabled ? 235 : 80,
                _visEliteGroundCirclesEnabled ? 10 : 80,
                _visEliteGroundCirclesEnabled ? 10 : 80,
                thickness);

            float x1 = area.Left + area.Width * 0.18f;
            float x2 = area.Left + area.Width * 0.50f;
            float x3 = area.Left + area.Width * 0.82f;

            if (outline != null)
            {
                outline.DrawEllipse(x1, cy, radiusX, radiusY);
                outline.DrawEllipse(x2, cy, radiusX, radiusY);
                outline.DrawEllipse(x3, cy, radiusX, radiusY);
            }

            if (champion != null) champion.DrawEllipse(x1, cy, radiusX, radiusY);
            if (rare != null) rare.DrawEllipse(x2, cy, radiusX, radiusY);
            if (juggernaut != null) juggernaut.DrawEllipse(x3, cy, radiusX, radiusY);
        }

        private void DrawSimHpBarsOptionsRow(RectangleF r, int rowIdx, bool own)
        {
            SetHoverHelpContext(own?"visual:simhp_own":"visual:simhp_party",DisplayText(own?"Own Simulacrums":"Party Simulacrums"));
            RegisterHoverHelp("row",r);
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float btnW = 82f;
            const float stepW = 136f;
            const float gap = 10f;
            const float stepH = 30f;

            string who = own ? "own" : "other";
            string title = own ? "Own Simulacrums" : "Other Simulacrums";
            bool enabled = own ? _simHpShowOwn : _simHpShowOther;
            float width = own ? _simHpOwnWidthScale : _simHpOtherWidthScale;
            float height = own ? _simHpOwnHeightScale : _simHpOtherHeightScale;

            float totalW = stepW + gap + stepW + gap + btnW;
            float x = r.Right - totalW - 8f;
            if (x < r.Left + 51f)
                x = r.Left + 51f;

            RectangleF labelR = new RectangleF(x, r.Top + 7f, stepW * 2f + gap, 22f);
            RectangleF widthR = new RectangleF(x, r.Top + 37f, stepW, stepH);
            RectangleF heightR = new RectangleF(widthR.Right + gap, r.Top + 37f, stepW, stepH);
            RectangleF btnR = new RectangleF(heightR.Right + gap, r.Top + 37f, btnW, stepH);

            RectangleF previewR = new RectangleF(r.Left + 14f, r.Top + 9f, Math.Max(1f, x - r.Left - 26f), r.Height - 18f);
            DrawSimHpPreviewBar(previewR, own, enabled, width, height);

            DrawCenteredOutlinedTextExact(_fSection, _fRowTitleShadow, title, labelR);

            DrawVisualStepperWide(widthR, "Width", FormatVisualFloat(width),
                "visual:simhp:width:" + who + ":-1",
                "visual:simhp:width:" + who + ":+1");

            DrawVisualStepperWide(heightR, "Height", FormatVisualFloat(height),
                "visual:simhp:height:" + who + ":-1",
                "visual:simhp:height:" + who + ":+1");

            string toggleAction = "visual:simhp:toggle:" + who;
            DrawGlossButton(btnR, enabled ? "ON" : "OFF", enabled || IsVisualButtonFlashActive(toggleAction), false, true);
            RegisterToggleHit(toggleAction, btnR);
        }

        private void DrawSimHpPreviewBar(RectangleF area, bool own, bool enabled, float widthScale, float heightScale)
        {
            if (area.Width <= 10f || area.Height <= 8f)
                return;

            float w = ViClampF(135f * ViClampF(widthScale, 0.30f, 2.50f), 18f, area.Width - 6f);
            float h = ViClampF(10f * ViClampF(heightScale, 0.30f, 2.50f), 4f, Math.Min(26f, area.Height - 6f));
            float outline = h >= 12f ? 2f : 1.5f;
            float x = area.Left + Math.Max(0f, (area.Width - w) * 0.5f);
            float y = area.Top + Math.Max(0f, (area.Height - h) * 0.5f);
            float fillX = x + outline;
            float fillY = y + outline;
            float fillW = Math.Max(1f, w - outline * 2f);
            float fillH = Math.Max(1f, h - outline * 2f);
            float hp = 1.0f;
            float hpW = fillW;

            int alpha = enabled ? (own ? 245 : 205) : 150;
            IBrush outlineBrush = GetVisualBrush(alpha, 0, 0, 0, 0f);
            IBrush bgBrush = GetVisualBrush(Math.Max(70, (int)(alpha * 0.72f)), 0, 0, 0, 0f);
            if (outlineBrush != null) outlineBrush.DrawRectangle(x, y, w, h);
            if (bgBrush != null) bgBrush.DrawRectangle(fillX, fillY, fillW, fillH);

            int r, g, b;
            if (enabled)
                GetSimHpPreviewColor(hp, own ? 5 : 0, out r, out g, out b);
            else
            {
                r = 58;
                g = 62;
                b = 58;
            }

            IBrush fillBrush = GetVisualBrush(alpha, r, g, b, 0f);
            if (fillBrush != null) fillBrush.DrawRectangle(fillX, fillY, hpW, fillH);

            if (fillH >= 5f)
            {
                int lr = ViClamp( r + (int)((255 - r) * 0.28f), 0, 255);
                int lg = ViClamp( g + (int)((255 - g) * 0.28f), 0, 255);
                int lb = ViClamp( b + (int)((255 - b) * 0.28f), 0, 255);
                IBrush hi = GetVisualBrush(alpha, lr, lg, lb, 0f);
                if (hi != null) hi.DrawRectangle(fillX, fillY, hpW, fillH * 0.45f);

                int sr = ViClamp((int)(r * 0.65f), 0, 255);
                int sg = ViClamp((int)(g * 0.65f), 0, 255);
                int sb = ViClamp((int)(b * 0.65f), 0, 255);
                IBrush shade = GetVisualBrush(alpha, sr, sg, sb, 0f);
                if (shade != null) shade.DrawRectangle(fillX, fillY + fillH * 0.72f, hpW, fillH * 0.28f);
            }
        }

        private void GetSimHpPreviewColor(float hp, int tone, out int r, out int g, out int b)
        {
            hp = ViClampF(hp, 0f, 1f);

            if (hp >= 0.50f)
            {
                float t = (1.0f - hp) / 0.50f;
                r = (int)(55f  + (245f - 55f)  * t);
                g = (int)(235f + (220f - 235f) * t);
                b = (int)(65f  + (35f  - 65f)  * t);
            }
            else if (hp >= 0.30f)
            {
                float t = (0.50f - hp) / 0.20f;
                r = (int)(245f + (235f - 245f) * t);
                g = (int)(220f + (45f  - 220f) * t);
                b = (int)(35f  + (45f  - 35f)  * t);
            }
            else
            {
                r = 235; g = 45; b = 45;
            }

            float factor = 0.45f + ViClamp(tone, 0, 10) * 0.11f;
            r = ViClamp((int)(r * factor), 0, 255);
            g = ViClamp((int)(g * factor), 0, 255);
            b = ViClamp((int)(b * factor), 0, 255);
        }

        private void DrawMenuButtonOptionsRow(RectangleF r, int rowIdx, bool openState)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            string label = openState ? "Open" : "Closed";
            string feature = openState ? "menubuttonopen" : "menubuttonclosed";
            int colorIdx = openState ? _menuButtonOpenColorIdx : _menuButtonClosedColorIdx;
            int tone = openState ? _menuButtonOpenTone : _menuButtonClosedTone;
            float size = openState ? _menuButtonOpenSize : _menuButtonClosedSize;

            const float colorW = 172f;
            const float stepW = 128f;
            const float gap = 10f;
            const float stepH = 30f;

            float totalW = colorW + gap + stepW + gap + stepW;
            float x = r.Left + Math.Max(51f, (r.Width - totalW) * 0.5f);
            if (x + totalW > r.Right - 8f)
                x = r.Right - totalW - 8f;

            RectangleF labelR = new RectangleF(x, r.Top + 7f, colorW, 24f);
            RectangleF colorR = new RectangleF(x, r.Top + 39f, colorW, 22f);
            RectangleF toneR = new RectangleF(colorR.Right + gap, r.Top + 34f, stepW, stepH);
            RectangleF sizeR = new RectangleF(toneR.Right + gap, r.Top + 34f, stepW, stepH);

            DrawCenteredOutlinedTextExact(_fRowTitle, _fRowTitleShadow, label, labelR);
            DrawVisualColorPickerInline(colorR, feature, colorIdx, tone);

            DrawVisualStepperWide(
                toneR,
                "Tone",
                tone.ToString(CultureInfo.InvariantCulture),
                "visual:tone:" + feature + ":-1",
                "visual:tone:" + feature + ":+1");

            DrawVisualStepperWide(
                sizeR,
                "Size",
                FormatVisualFloat(size),
                "visual:size:" + feature + ":-1",
                "visual:size:" + feature + ":+1");
        }

        private float GetPlayerCoePreviewIconSize()
        {
            float multiplier = ViClampF(_playerCoeSizeMultiplier, 0.20f, 1.50f);

            try
            {
                if (_playerCoePreviewRules == null)
                    _playerCoePreviewRules = new BuffRuleCalculator(Hud);

                _playerCoePreviewRules.SizeMultiplier = multiplier;
                float nativeSize = _playerCoePreviewRules.StandardIconSize;
                if (nativeSize > 0f)
                    return nativeSize;
            }
            catch
            {
            }

            // Mirrors BuffRuleCalculator.StandardIconSize if the preview calculator is unavailable.
            float screenHeight = 1080.0f;
            try
            {
                if (Hud != null && Hud.Window != null && Hud.Window.Size.Height > 0f)
                    screenHeight = Hud.Window.Size.Height;
            }
            catch
            {
            }

            return 55.0f / 1200.0f * screenHeight * multiplier;
        }

        private void EnsurePlayerCoePreviewTextures()
        {
            try
            {
                if (_playerCoePreviewTextures.All(texture => texture != null))
                    return;

                ISnoPower coe = Hud != null && Hud.Sno != null ? Hud.Sno.GetSnoPower(430674) : null;
                if (coe == null || coe.Icons == null)
                    return;

                // Representative real CoE icons: Cold, Fire, Physical, Poison.
                int[] iconIndexes = { 2, 3, 6, 7 };
                for (int i = 0; i < iconIndexes.Length; i++)
                {
                    int iconIndex = iconIndexes[i];
                    if (_playerCoePreviewTextures[i] != null || iconIndex < 0 || iconIndex >= coe.Icons.Length)
                        continue;

                    SnoPowerIcon icon = coe.Icons[iconIndex];
                    if (icon.Exists && icon.TextureId != 0)
                        _playerCoePreviewTextures[i] = Hud.Texture.GetTexture(icon.TextureId);
                }
            }
            catch
            {
            }
        }

        private void DrawPlayerCoePreviewRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float transparency = ViClampF(1.0f - _playerCoeOpacity, 0.0f, 0.90f);
            float labelW = 290f;
            RectangleF labelR = new RectangleF(r.Left + 14f, r.Top + 8f, labelW, r.Height - 16f);
            RectangleF previewArea = new RectangleF(labelR.Right + 10f, r.Top + 1f, Math.Max(1f, r.Right - labelR.Right - 22f), r.Height - 2f);

            float nativeIconSize = GetPlayerCoePreviewIconSize();
            float maxIconSize = Math.Max(8f, Math.Min(r.Height - 1f, previewArea.Width / 4f));
            float iconSize = Math.Min(nativeIconSize, maxIconSize);

            DrawOutlinedTextAt(
                _fRowTitle,
                _fRowTitleShadow,
                "Player CoE Preview",
                labelR.Left,
                labelR.Top);
            DrawOutlinedTextAt(
                _fRowText,
                _fRowTextShadow,
                TF("hud.visual.player_coe.preview_values", "{0}% transparent | {1}x size",
                    ((int)Math.Round(transparency * 100f)).ToString(CultureInfo.InvariantCulture),
                    _playerCoeSizeMultiplier.ToString("0.00", CultureInfo.InvariantCulture)),
                labelR.Left,
                labelR.Top + 28f);

            float totalW = iconSize * 4f;
            float x = previewArea.Left + Math.Max(0f, (previewArea.Width - totalW) * 0.5f);
            float y = previewArea.Top + Math.Max(0f, (previewArea.Height - iconSize) * 0.5f);

            float oldCold = _bPlayerCoePreviewCold != null ? _bPlayerCoePreviewCold.Opacity : 1.0f;
            float oldFire = _bPlayerCoePreviewFire != null ? _bPlayerCoePreviewFire.Opacity : 1.0f;
            float oldPhysical = _bPlayerCoePreviewPhysical != null ? _bPlayerCoePreviewPhysical.Opacity : 1.0f;
            float oldPoison = _bPlayerCoePreviewPoison != null ? _bPlayerCoePreviewPoison.Opacity : 1.0f;
            float oldBorder = _bPlayerCoePreviewBorder != null ? _bPlayerCoePreviewBorder.Opacity : 1.0f;

            try
            {
                float opacity = ViClampF(_playerCoeOpacity, 0.10f, 1.00f);
                if (_bPlayerCoePreviewCold != null) _bPlayerCoePreviewCold.Opacity = opacity;
                if (_bPlayerCoePreviewFire != null) _bPlayerCoePreviewFire.Opacity = opacity;
                if (_bPlayerCoePreviewPhysical != null) _bPlayerCoePreviewPhysical.Opacity = opacity;
                if (_bPlayerCoePreviewPoison != null) _bPlayerCoePreviewPoison.Opacity = opacity;
                if (_bPlayerCoePreviewBorder != null) _bPlayerCoePreviewBorder.Opacity = opacity;

                IBrush[] fills =
                {
                    _bPlayerCoePreviewCold,
                    _bPlayerCoePreviewFire,
                    _bPlayerCoePreviewPhysical,
                    _bPlayerCoePreviewPoison,
                };

                EnsurePlayerCoePreviewTextures();

                RectangleF selectedIconR = RectangleF.Empty;

                for (int i = 0; i < fills.Length; i++)
                {
                    RectangleF iconR = new RectangleF(x + iconSize * i, y, iconSize, iconSize);
                    ITexture texture = _playerCoePreviewTextures[i];
                    if (texture != null)
                        texture.Draw(iconR.Left, iconR.Top, iconR.Width, iconR.Height, opacity);
                    else if (fills[i] != null)
                        fills[i].DrawRectangle(iconR.Left, iconR.Top, iconR.Width, iconR.Height);

                    if (_bPlayerCoePreviewBorder != null)
                        _bPlayerCoePreviewBorder.DrawRectangle(iconR.Left, iconR.Top, iconR.Width, iconR.Height);

                    if (i == 2)
                        selectedIconR = iconR;
                }

                // Draw the selected-element outline after every icon so the next icon
                // cannot cover the right edge of the yellow highlight.
                if (!selectedIconR.IsEmpty && _bPlayerCoePreviewHighlight != null)
                    _bPlayerCoePreviewHighlight.DrawRectangle(
                        selectedIconR.Left,
                        selectedIconR.Top,
                        selectedIconR.Width,
                        selectedIconR.Height);
            }
            finally
            {
                if (_bPlayerCoePreviewCold != null) _bPlayerCoePreviewCold.Opacity = oldCold;
                if (_bPlayerCoePreviewFire != null) _bPlayerCoePreviewFire.Opacity = oldFire;
                if (_bPlayerCoePreviewPhysical != null) _bPlayerCoePreviewPhysical.Opacity = oldPhysical;
                if (_bPlayerCoePreviewPoison != null) _bPlayerCoePreviewPoison.Opacity = oldPoison;
                if (_bPlayerCoePreviewBorder != null) _bPlayerCoePreviewBorder.Opacity = oldBorder;
            }
        }

        private void HandlePlayerBuffsAction(string[] p)
        {
            var buffs=GetPlayerBuffsPlugin();if(buffs==null || p.Length<3)return;
            if(p[2]=="hotkey")
            {
                _playerCoeHotkeyCapture=false;_playerCoeElementHotkeyCapture=false;
                _partyInspectorHotkeyCapture=false;_tipsPlayerMarkerHotkeyCapture=false;
                _playerBuffsHotkeyCapture=true;return;
            }
            if(p[2]=="positions"){buffs.ResetPositions();return;}
            if(p[2]=="flag" && p.Length>=4)buffs.SetFlag(p[3],!buffs.GetFlag(p[3]));
            else if(p.Length>=4)
            {
                float delta=p[3]=="+1"?0.05f:-0.05f;
                if(p[2]=="size")buffs.IconSize=ViClampF(buffs.IconSize+delta,0.5f,2f);
                else if(p[2]=="opacity")buffs.Opacity=ViClampF(buffs.Opacity+delta,0.1f,1f);
            }
            buffs.SaveSettings();
        }
        private float _playerBuffsPreviewClipTop,_playerBuffsPreviewClipBottom;
        private int PlayerBuffsPreviewRows() { return 2; }
        private void DrawPlayerBuffsOptionsRow(RectangleF r,int rowIdx,int part)
        {
            SetHoverHelpContext("visual:playerbuffs",T("playerbuffs.title","Player Buffs"));
            RegisterHoverHelp("row",r);
            var buffs=GetPlayerBuffsPlugin();
            if(buffs==null){DrawPlayerCoeInstructionRow(r,rowIdx,T("playerbuffs.title","Player Buffs"),T("playerbuffs.missing","Install s7o_buffs.cs to use these controls."));return;}
            string[] flags={"ShowShrines","ShowPylons","ShowClassSkills","ShowCheatDeath","ShowLegendary"};
            string[] keys={"shrines","pylons","classskills","cheatdeath","legendary"};
            string[] names={"Shrines","Pylons","Class Skills","Cheat Death Icons","Legendary Powers"};
            string[] descriptions={"Shrine effects.","Pylon effects.","Active skill buffs and cooldowns.",
                "Recovery timer for class/follower cheat death cooldowns.","Item and gem effects."};
            if(part<flags.Length)
            {
                DrawSingleToggleOptionRow(r,rowIdx,T("playerbuffs."+keys[part],names[part]),
                    T("playerbuffs."+keys[part]+".description",descriptions[part]),
                    buffs.GetFlag(flags[part]),"visual:playerbuffs:flag:"+flags[part],null);
                return;
            }
            (rowIdx%2==0?_bRowAlt:_bRow).DrawRectangle(r.Left,r.Top,r.Width,r.Height);
            int previewRows=PlayerBuffsPreviewRows();
            if(part>=5 && part<5+previewRows)
            {
                int slot=part-5;
                float top=r.Top-slot*VisualListSlotH;
                float height=2*VisualListSlotH-8;
                // A fixed icon lane keeps both centers still as the selected size changes.
                float maxIcon=Math.Min(55f/1200f*Hud.Window.Size.Height*2,height-16);
                float iconSize=Math.Min(buffs.PreviewIconSize,height-16);
                float width=Math.Min(190,Math.Max(120,r.Width-maxIcon-56));
                const float gap=24;
                float left=r.Left+(r.Width-maxIcon-gap-width)/2;
                float x=left+maxIcon+gap;
                float middle=top+height/2;
                if(slot==0)
                    DrawVisualStepperWide(new RectangleF(x,middle-37,width,30),T("playerbuffs.size","Size"),buffs.IconSize.ToString("0.00",CultureInfo.InvariantCulture)+"x","visual:playerbuffs:size:-1","visual:playerbuffs:size:+1");
                else
                {
                    DrawVisualStepperWide(new RectangleF(x,middle+7,width,30),T("playerbuffs.opacity","Opacity"),Math.Round(buffs.Opacity*100)+"%","visual:playerbuffs:opacity:-1","visual:playerbuffs:opacity:+1");
                    var preview=new RectangleF(left+(maxIcon-iconSize)/2,middle-iconSize/2,iconSize,iconSize);
                    if(preview.Top>=_playerBuffsPreviewClipTop && preview.Bottom<=_playerBuffsPreviewClipBottom)
                        buffs.PaintPowerPylonPreview(new SharpDX.RectangleF(preview.X,preview.Y,preview.Width,preview.Height));
                }
                return;
            }
            var reset=new RectangleF(r.Right-78,r.Top+8,70,r.Height-16);
            var hotkey=new RectangleF(reset.Left-154,r.Top+8,146,r.Height-16);
            DrawOutlinedTextAt(_fRowTitle,_fRowTitleShadow,T("playerbuffs.move","Move Buff Groups"),r.Left+14,r.Top+8);
            string[] lines=WrapToggleDescription(T("playerbuffs.move.description","Close menu. Hold key over a group, move mouse, release to save."),ApproxCharsForToggleDescription(Math.Max(40,hotkey.Left-r.Left-26)),3);
            for(int i=0;i<lines.Length;i++)DrawOutlinedTextAt(_fRowText,_fRowTextShadow,lines[i],r.Left+14,r.Top+29+i*15);
            DrawGlossButton(hotkey,_playerBuffsHotkeyCapture?T("playerbuffs.press","PRESS..."):TF("hud.button.hotkey_value","HOTKEY {0}",CaptureKeyLabel(buffs.MoveHotkey)),_playerBuffsHotkeyCapture,false,true);
            RegisterToggleHit("visual:playerbuffs:hotkey",hotkey);
            DrawGlossButton(reset,T("playerbuffs.reset","Reset"),false,false,true);RegisterToggleHit("visual:playerbuffs:positions",reset);
        }

        private void DrawPlayerCoeControlsRow(RectangleF r, int rowIdx)
        {
            SetHoverHelpContext("visual:playercoe",DisplayText("Player CoE Overlay"));
            RegisterHoverHelp("row",r);
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float stepW = 210f;
            const float gap = 14f;
            float totalW = stepW * 2f + gap;
            float x = r.Left + Math.Max(16f, (r.Width - totalW) * 0.5f);
            if (x + totalW > r.Right - 8f)
                x = r.Right - totalW - 8f;

            RectangleF transparencyR = new RectangleF(x, r.Top + 8f, stepW, 30f);
            RectangleF sizeR = new RectangleF(transparencyR.Right + gap, r.Top + 8f, stepW, 30f);
            int transparencyPercent = (int)Math.Round((1.0f - _playerCoeOpacity) * 100f);

            DrawVisualStepperWide(
                transparencyR,
                "Transparency",
                transparencyPercent.ToString(CultureInfo.InvariantCulture) + "%",
                "visual:playercoe:transparency:-1",
                "visual:playercoe:transparency:+1");

            DrawVisualStepperWide(
                sizeR,
                "Size",
                _playerCoeSizeMultiplier.ToString("0.00", CultureInfo.InvariantCulture) + "x",
                "visual:playercoe:size:-1",
                "visual:playercoe:size:+1");

            int defaultTransparencyPercent = (int)Math.Round((1.0f - PlayerCoeDefaultOpacity) * 100f);
            RectangleF defaultsR = new RectangleF(r.Left + 12f, r.Top + 45f, r.Width - 24f, 22f);
            DrawCenteredOutlinedTextExact(
                _fRowText,
                _fRowTextShadow,
                TF("hud.visual.player_coe.defaults", "Defaults: Transparency {0}% | Size {1}x",
                    defaultTransparencyPercent.ToString(CultureInfo.InvariantCulture),
                    PlayerCoeDefaultSizeMultiplier.ToString("0.00", CultureInfo.InvariantCulture)),
                defaultsR);
        }

        private void DrawPlayerCoeInstructionRow(RectangleF r, int rowIdx, string title, string description)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float textX = r.Left + 14f;
            float textW = Math.Max(40f, r.Width - 28f);
            DrawOutlinedTextAt(_fRowTitle, _fRowTitleShadow, title, textX, r.Top + 8f);

            string[] lines = WrapToggleDescription(description, ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 29f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);
        }

        private void DrawPlayerCoeHotkeyRow(RectangleF r, int rowIdx, bool elementKey)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float hotkeyW = 146f;
            RectangleF hotkeyR = new RectangleF(r.Right - hotkeyW - 8f, r.Top + 8f, hotkeyW, r.Height - 16f);
            float textX = r.Left + 14f;
            float textW = Math.Max(40f, hotkeyR.Left - textX - 12f);

            string title = elementKey ? "Highest-Damage Element" : "Add / Remove Player Overlay";
            string description = elementKey
                ? T("hud.player_coe.strongest_element_description", "Hover an element in a placed overlay and press the hotkey to mark that player's strongest damage element.")
                : T("hud.indirect.player_coe_add_instruction", "Tap the hotkey on a portrait or CoE row to add it below your hero.") + "\n" +
                  T("hud.indirect.player_coe_remove_instruction", "Tap the source or overlay again to remove it.");

            DrawOutlinedTextAt(_fRowTitle, _fRowTitleShadow, title, textX, r.Top + 8f);
            int wrapChars = elementKey
                ? ApproxCharsForToggleDescription(textW)
                : ApproxCharsForWidth(Math.Max(40f, textW - 8f), 6.2f);
            string[] lines = WrapToggleDescription(description, wrapChars, 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 29f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);

            bool capture = elementKey ? _playerCoeElementHotkeyCapture : _playerCoeHotkeyCapture;
            Key key = elementKey ? _playerCoeElementHotkey : _playerCoeHotkey;
            string action = elementKey ? "visual:hotkey:playercoeelement" : "visual:hotkey:playercoe";
            string label = capture
                ? "PRESS..."
                : TF("hud.button.hotkey_value", "HOTKEY {0}", CaptureKeyLabel(key));

            DrawGlossButton(hotkeyR, label, capture, false, true);
            RegisterToggleHit(action, hotkeyR);
        }

        private void DrawPartyInspectorHotkeyRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float resetW = 70f;
            const float hotkeyW = 112f;
            const float gap = 8f;

            RectangleF resetR = new RectangleF(r.Right - resetW - 8f, r.Top + 8f, resetW, r.Height - 16f);
            RectangleF hotkeyR = new RectangleF(resetR.Left - gap - hotkeyW, r.Top + 8f, hotkeyW, r.Height - 16f);

            float textX = r.Left + 14f;
            float textW = Math.Max(30f, hotkeyR.Left - textX - 12f);

            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                "Hotkey", textX, r.Top + 8f, textW);
            string[] descriptionLines = WrapToggleDescription(
                "Press to change the Party Inspector expanded-panel key.",
                ApproxCharsForToggleDescription(textW),
                3);
            if (descriptionLines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, descriptionLines[0], textX, r.Top + 29f);
            if (descriptionLines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, descriptionLines[1], textX, r.Top + 44f);
            if (descriptionLines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, descriptionLines[2], textX, r.Top + 59f);

            string label = _partyInspectorHotkeyCapture
                ? "PRESS..."
                : TF("hud.button.hotkey_equals", "Hotkey = {0}", PartyInspectorHotkeyLabel());
            DrawGlossButton(hotkeyR, label, _partyInspectorHotkeyCapture, false, true);
            RegisterToggleHit("visual:hotkey:partyinspector", hotkeyR);

            bool resetActive = IsVisualButtonFlashActive("visual:reset:partyinspector");
            DrawGlossButton(resetR, "Reset", resetActive, false, true);
            RegisterToggleHit("visual:reset:partyinspector", resetR);
        }


        private void DrawTipsTripleToggleRow(RectangleF r, int rowIdx, string title, string desc,
            bool enabled, string enabledAction, bool arrows, string arrowsAction, bool text, string textAction)
        {
            SetHoverHelpContext(enabledAction,DisplayText(title));
            RegisterHoverHelp("row",r);
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float stateW = 82f;
            const float pillW = 82f;
            const float gap = 8f;

            RectangleF enabledBtn = new RectangleF(r.Right - stateW - 8f, r.Top + 8f, stateW, r.Height - 16f);
            RectangleF textBtn = new RectangleF(enabledBtn.Left - gap - pillW, r.Top + 8f, pillW, r.Height - 16f);
            RectangleF arrowBtn = new RectangleF(textBtn.Left - gap - pillW, r.Top + 8f, pillW, r.Height - 16f);

            float textX = r.Left + 14f;
            float textW = Math.Max(30f, arrowBtn.Left - textX - 12f);
            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                title, textX, r.Top + 7f, textW);

            string[] lines = WrapToggleDescription(desc, ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 27f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 43f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);

            DrawGlossButton(arrowBtn, arrows ? "Arrows" : "No", arrows || IsVisualButtonFlashActive(arrowsAction), false, true);
            DrawGlossButton(textBtn, text ? "Text" : "No", text || IsVisualButtonFlashActive(textAction), false, true);
            DrawGlossButton(enabledBtn, enabled ? "ON" : "OFF", enabled || IsVisualButtonFlashActive(enabledAction), false, true);
            RegisterToggleHit(arrowsAction, arrowBtn);
            RegisterToggleHit(textAction, textBtn);
            RegisterToggleHit(enabledAction, enabledBtn);
        }

        private void DrawTipsTextSettingsRow(RectangleF r, int rowIdx, string title, string colorFeature, int colorIdx, int tone,
            string sizeFeature, float size, string durationFeature, int seconds)
        {
            SetHoverHelpContext("visual:"+colorFeature,DisplayText(title));
            RegisterHoverHelp("row",r);
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float colorW = 172f;
            const float stepW = 132f;
            const float gap = 10f;
            const float stepH = 30f;

            float totalW = colorW + gap + stepW + gap + stepW;
            float x = r.Left + Math.Max(51f, (r.Width - totalW) * 0.5f);
            if (x + totalW > r.Right - 8f)
                x = r.Right - totalW - 8f;

            RectangleF labelR = new RectangleF(x, r.Top + 7f, colorW, 24f);
            RectangleF colorR = new RectangleF(x, r.Top + 39f, colorW, 22f);
            RectangleF sizeR = new RectangleF(colorR.Right + gap, r.Top + 34f, stepW, stepH);
            RectangleF secR = new RectangleF(sizeR.Right + gap, r.Top + 34f, stepW, stepH);

            DrawCenteredOutlinedTextExact(_fRowTitle, _fRowTitleShadow, title, labelR);
            DrawVisualColorPickerInline(colorR, colorFeature, colorIdx, tone);
            DrawVisualStepperWide(sizeR, "Size", FormatVisualFloat(size), "visual:size:" + sizeFeature + ":-1", "visual:size:" + sizeFeature + ":+1");
            DrawVisualStepperWide(secR, "Time", seconds.ToString(CultureInfo.InvariantCulture) + "s", "visual:seconds:" + durationFeature + ":-1", "visual:seconds:" + durationFeature + ":+1");
        }

        private void DrawTipsToggleSizeRow(RectangleF r, int rowIdx, string title, string desc, bool enabled, string action, string sizeFeature, float size,
            string sizeLabel = "Size", string sizeSuffix = "")
        {
            SetHoverHelpContext(action,DisplayText(title));
            RegisterHoverHelp("row",r);
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float btnW = 82f;
            const float stepW = 136f;
            const float gap = 10f;
            RectangleF btnR = new RectangleF(r.Right - btnW - 8f, r.Top + 8f, btnW, r.Height - 16f);
            RectangleF stepR = new RectangleF(btnR.Left - gap - stepW, r.Top + 23f, stepW, 30f);

            float textX = r.Left + 14f;
            float textW = Math.Max(30f, stepR.Left - textX - 24f);
            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                title, textX, r.Top + 8f, textW);

            string[] lines = WrapToggleDescription(desc, ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 28f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 60f);

            DrawVisualStepperWide(stepR, sizeLabel, FormatVisualFloat(size) + sizeSuffix, "visual:size:" + sizeFeature + ":-1", "visual:size:" + sizeFeature + ":+1");
            DrawGlossButton(btnR, enabled ? "ON" : "OFF", enabled || IsVisualButtonFlashActive(action), false, true);
            RegisterToggleHit(action, btnR);
        }

        private void DrawTipsPlayerMarkerRow(RectangleF r, int rowIdx)
        {
            SetHoverHelpContext("visual:playermarkers",DisplayText("Player Markers"));
            RegisterHoverHelp("row",r);
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float btnW = 82f;
            const float hotkeyW = 112f;
            const float gap = 8f;

            RectangleF btnR = new RectangleF(r.Right - btnW - 8f, r.Top + 8f, btnW, r.Height - 16f);
            RectangleF hotkeyR = new RectangleF(btnR.Left - gap - hotkeyW, r.Top + 8f, hotkeyW, r.Height - 16f);

            float textX = r.Left + 14f;
            float textW = Math.Max(30f, hotkeyR.Left - textX - 12f);
            DrawOutlinedTextAt(_fRowTitle, _fRowTitleShadow, "Player Markers", textX, r.Top + 7f);

            string[] lines = WrapToggleDescription("Default F7: hover a party portrait and press the key to mark or unmark that player.", ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 27f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 43f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);

            string markerHotkeyLabel = _tipsPlayerMarkerHotkeyCapture
                ? "PRESS..."
                : TF("hud.button.key_value", "Key {0}", CaptureKeyLabel(_tipsPlayerMarkerHotkey));
            DrawGlossButton(hotkeyR, markerHotkeyLabel, _tipsPlayerMarkerHotkeyCapture, false, true);
            RegisterToggleHit("visual:hotkey:tipsplayer", hotkeyR);

            DrawGlossButton(btnR, _tipsPlayerMarkers ? "ON" : "OFF", _tipsPlayerMarkers || IsVisualButtonFlashActive("visual:tipstoggle:playermarkers"), false, true);
            RegisterToggleHit("visual:tipstoggle:playermarkers", btnR);
        }

        private void DrawTipsSingleToggleRow(RectangleF r, int rowIdx, string title, string desc, bool enabled, string action,
            string expandFeature = null, bool expanded = false)
        {
            SetHoverHelpContext(action,DisplayText(title));
            RegisterHoverHelp("row",r);
            if (string.IsNullOrWhiteSpace(title))
                return;

            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float btnW = 74f;
            RectangleF btn = new RectangleF(r.Right - btnW - 8f, r.Top + 8f, btnW, r.Height - 16f);

            if (expandFeature != null)
            {
                RectangleF expandR = new RectangleF(r.Right - 38f, btn.Top, 30f, btn.Height);
                btn.X = expandR.Left - btnW - 6f;
                DrawGlossButton(expandR, expanded ? "-" : "+", expanded, false, true);
                RegisterToggleHit("visual:expand:" + expandFeature, expandR);
            }

            float textX = r.Left + 14f;
            float textW = Math.Max(30f, btn.Left - textX - 12f);

            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                title, textX, r.Top + 7f, textW);

            string[] lines = WrapToggleDescription(desc, ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 27f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 43f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);

            DrawGlossButton(btn, enabled ? "ON" : "OFF", enabled || IsVisualButtonFlashActive(action), false, true);
            RegisterToggleHit(action, btn);
        }

        private void DrawTipsColorRow(RectangleF r, int rowIdx, string title, string feature, int colorIdx, int tone)
        {
            SetHoverHelpContext("visual:"+feature,DisplayText(title));
            RegisterHoverHelp("row",r);
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            RectangleF labelR = new RectangleF(r.Left + 14f, r.Top + 8f, 220f, 22f);
            RectangleF colorR = new RectangleF(r.Left + 51f, r.Top + 39f, 190f, 22f);
            DrawOutlinedTextAt(_fRowTitle, _fRowTitleShadow, title, labelR.Left, labelR.Top);
            DrawVisualColorPickerInline(colorR, feature, colorIdx, tone);
        }

        private void DrawTipsPlayerSizeRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float stepW = 150f;
            const float gap = 10f;
            float totalW = stepW * 2f + gap;
            float x = r.Right - totalW - 8f;
            RectangleF groundR = new RectangleF(x, r.Top + 23f, stepW, 30f);
            RectangleF mapR = new RectangleF(groundR.Right + gap, r.Top + 23f, stepW, 30f);
            float textX = r.Left + 14f;
            float textW = Math.Max(30f, groundR.Left - textX - 24f);

            DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                "Player Marker Sizes", textX, r.Top + 8f, textW);
            string[] lines = WrapToggleDescription("Shared size for player foot ovals and minimap dots.", ApproxCharsForToggleDescription(textW), 3);
            if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 28f);
            if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
            if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 60f);
            DrawVisualStepperWide(groundR, "Ground", FormatVisualFloat(_tipsPlayerGroundSize), "visual:size:tipsplayerground:-1", "visual:size:tipsplayerground:+1");
            DrawVisualStepperWide(mapR, "Map Dot", FormatVisualFloat(_tipsPlayerMinimapDotSize), "visual:size:tipsplayermapdot:-1", "visual:size:tipsplayermapdot:+1");
        }

        private void DrawTipsHelperOptionsRow(RectangleF r, int rowIdx, int part)
        {
            switch (part)
            {
                case 0:
                    DrawTipsTripleToggleRow(r, rowIdx, "Primal Alerts", "Drop text, edge arrows, and map markers.", _tipsPrimalEnabled, "visual:tipstoggle:primal", _tipsPrimalArrows, "visual:tipstoggle:primalarrows", _tipsPrimalText, "visual:tipstoggle:primaltext");
                    return;
                case 1:
                    DrawTipsTextSettingsRow(r, rowIdx, "Primal Text", "tipsprimaltext", _tipsPrimalTextColorIdx, _tipsPrimalTextTone, "tipsprimaltext", _tipsPrimalTextSize, "tipsprimalduration", _tipsPrimalDurationSec);
                    return;
                case 2:
                    DrawTipsTripleToggleRow(r, rowIdx, "Ancient Alerts", "Drop text, edge arrows, and map markers.", _tipsAncientEnabled, "visual:tipstoggle:ancient", _tipsAncientArrows, "visual:tipstoggle:ancientarrows", _tipsAncientText, "visual:tipstoggle:ancienttext");
                    return;
                case 3:
                    DrawTipsTextSettingsRow(r, rowIdx, "Ancient Text", "tipsancienttext", _tipsAncientTextColorIdx, _tipsAncientTextTone, "tipsancienttext", _tipsAncientTextSize, "tipsancientduration", _tipsAncientDurationSec);
                    return;
                case 4:
                    DrawTipsToggleSizeRow(r, rowIdx, "Health Globes", "Red dots on health globes so they stand out in fights.", _tipsHealthGlobes, "visual:tipstoggle:healthglobes", "tipshealthdot", _tipsHealthDotSize);
                    return;
                case 5:
                    DrawTipsToggleSizeRow(r, rowIdx, "Progress Orbs", "Purple dots on Greater Rift progress orbs.", _tipsProgressOrbs, "visual:tipstoggle:progressorbs", "tipsprogressdot", _tipsProgressDotSize);
                    return;
                case 6:
                    DrawTipsSingleToggleRow(r, rowIdx, "Blood is Power Tracker", "Shows Blood is Power progress on Land of the Dead and Simulacrum.", _tipsBloodIsPowerTracker, "visual:tipstoggle:bloodispower");
                    return;
                case 7:
                    DrawTipsPlayerMarkerRow(r, rowIdx);
                    return;
                case 8:
                    DrawTipsColorRow(r, rowIdx, "1st Player Color", "tipsplayer1", _tipsPlayer1ColorIdx, _tipsPlayer1Tone);
                    return;
                case 9:
                    DrawTipsColorRow(r, rowIdx, "2nd Player Color", "tipsplayer2", _tipsPlayer2ColorIdx, _tipsPlayer2Tone);
                    return;
                case 10:
                    DrawTipsColorRow(r, rowIdx, "3rd Player Color", "tipsplayer3", _tipsPlayer3ColorIdx, _tipsPlayer3Tone);
                    return;
                case 11:
                    DrawTipsColorRow(r, rowIdx, "4th Player Color", "tipsplayer4", _tipsPlayer4ColorIdx, _tipsPlayer4Tone);
                    return;
                case 12:
                    DrawTipsPlayerSizeRow(r, rowIdx);
                    return;
                case 13:
                    DrawTipsSingleToggleRow(r, rowIdx, T("hud.visual.unscathed.title", "Trash HP Bars"),
                        T("hud.visual.unscathed.description", "Health bars over unscathed trash for visibility."),
                        _tipsUnscathedEnabled, "visual:tipstoggle:unscathed");
                    return;
                case 14:
                    DrawTipsSingleToggleRow(r, rowIdx, "Minimap Mouse Cursor", "Draw the mouse cursor marker above minimap overlays.", _visMinimapCursorEnabled, "visual:tipstoggle:minimapcursor", "minimapcursor", _visMapCursorExpanded);
                    return;
                case 15:
                    DrawVisualOptionsRow(r, "minimapcursor", rowIdx,
                        _visMapCursorColorIdx, 5, false, false, 0f,
                        true, _visMapCursorThickness, true, _visMapCursorSize, false, 0f,
                        null, null, null);
                    return;
            }
        }

        private void DrawCustomVisualOptionsRow(RectangleF r, string feature, int rowIdx, int part)
        {
            SetHoverHelpContext("visual:"+feature,DisplayText(feature=="playerbuffs"?"Player Buffs":_hoverHelpTitle));
            RegisterHoverHelp("row",r);
            if(feature=="minimap"){DrawMinimapOptionsRow(r,rowIdx,part);return;}
            if(feature=="playerbuffs"){DrawPlayerBuffsOptionsRow(r,rowIdx,part);return;}
            if (feature == "hudlanguage")
            {
                DrawHudLanguageOptionRow(r, rowIdx, part);
                return;
            }

            if (feature == "xptracker")
            {
                DrawSingleToggleOptionRow(
                    r,
                    rowIdx,
                    T("xp.tracker.persist.title", "Persist Tracker"),
                    T("xp.tracker.persist.description", "Keep XP counters across HUD restarts; saves are batched to reduce disk writes."),
                    _xpTrackerPersist,
                    "visual:xppersist:toggle",
                    null);
                return;
            }

            if (feature == "tipshelper")
            {
                DrawTipsHelperOptionsRow(r, rowIdx, part);
                return;
            }

            if (feature == "playercoe")
            {
                if (part == 0)
                    DrawPlayerCoePreviewRow(r, rowIdx);
                else if (part == 1)
                    DrawPlayerCoeControlsRow(r, rowIdx);
                else if (part == 2)
                    DrawPlayerCoeHotkeyRow(r, rowIdx, false);
                else if (part == 3)
                    DrawPlayerCoeInstructionRow(
                        r,
                        rowIdx,
                        "Move and Place the Overlay",
                        "Hold the placement hotkey while dragging the placed overlay. Release it where you want.");
                else
                    DrawPlayerCoeHotkeyRow(r, rowIdx, true);
                return;
            }

            if (feature == "partyinspector")
            {
                DrawPartyInspectorHotkeyRow(r, rowIdx);
                return;
            }

            if (feature == "elitehp")
            {
                if (part == 0)
                    DrawEliteHpBarPreviewRow(r, rowIdx);
                else
                    DrawEliteHpBarControlsRow(r, rowIdx);
                return;
            }

            if (feature == "elitecircles")
            {
                if (part == 0)
                    DrawEliteGroundCircleInfoRow(r, rowIdx);
                else if (part == 1)
                    DrawEliteGroundCirclePreviewRow(r, rowIdx);
                else
                    DrawEliteGroundCircleControlsRow(r, rowIdx);
                return;
            }

            if (feature == "simhp")
            {
                DrawSimHpBarsOptionsRow(r, rowIdx, part == 0);
                return;
            }

            if (feature == "menubutton")
            {
                DrawMenuButtonOptionsRow(r, rowIdx, part != 0);
                return;
            }

            if (feature == "dangeraffixes")
            {
                switch (part)
                {
                    case 0:
                        DrawSingleToggleOptionRow(r, rowIdx, "Plague Pools", "Green ground pools; off by default for clutter.", _affixPlagued, "affix:plagued", "plague");
                        return;

                    case 1:
                        DrawSingleToggleOptionRow(r, rowIdx, "Arcane Spawn", "Purple warning circle before an arcane beam appears.", _affixArcaneSpawn, "affix:arcanespawn", "arcanespawn");
                        return;

                    case 2:
                        DrawSingleToggleOptionRow(r, rowIdx, "Molten Explosion", "Red warning circle for the molten death explosion.", _affixMoltenExplosion, "affix:moltenexplosion", "moltenexplosion");
                        return;

                    case 3:
                        DrawSingleToggleOptionRow(r, rowIdx, "Desecrator", "Red warning circle for the fire damage-over-time affix on the ground.", _affixDesecrator, "affix:desecrator", "desecrator");
                        return;

                    case 4:
                        DrawSingleToggleOptionRow(r, rowIdx, "Thunderstorm", "Large lightning strike warning circle.", _affixThunderstorm, "affix:thunderstorm", "thunderstorm");
                        return;

                    case 5:
                        DrawSingleToggleOptionRow(r, rowIdx, "Frozen", "Blue warning circle for the Frozen affix explosion.", _affixFrozen, "affix:frozen", "frozen");
                        return;

                    case 6:
                        DrawSingleToggleOptionRow(r, rowIdx, "Frozen Pulse", "Moving blue cold pulse warning circle.", _affixFrozenPulse, "affix:frozenpulse", "frozenpulse");
                        return;

                    case 7:
                        DrawSingleToggleOptionRow(r, rowIdx, "Ghom Gas", "Large green poison cloud warning.", _affixGhomGas, "affix:ghom", "ghom");
                        return;

                    case 8:
                        DrawSingleToggleOptionRow(r, rowIdx, "Grotesque Explosion", "Large red corpse explosion warning.", _explosiveGrotesque, "affix:grotesque", "grotesque");
                        return;

                    case 9:
                        DrawSingleToggleOptionRow(r, rowIdx, "Orbiter", "Warning overlays for the small and big orbs.", _affixOrbiter, "affix:orbiter", "orbiter");
                        return;

                    case 10:
                        DrawSingleToggleOptionRow(r, rowIdx, "Waller", "Orange wall warning outlines.", _affixWaller, "affix:waller", "waller");
                        return;

                    case 11:
                        DrawSingleToggleOptionRow(r, rowIdx, "Wormhole", "Wormhole mine warning overlay.", _affixWormholeMines, "affix:wormholemines", "wormhole");
                        return;

                    case 12:
                        DrawSingleToggleOptionRow(r, rowIdx, "Falling Rocks", "Perendi's falling-rock warning circle.", _affixBossFallingRocks, "affix:bossfallingrocks", "bossfallingrocks");
                        return;

                    case 13:
                        DrawSingleToggleOptionRow(r, rowIdx, "Leap Telegraph", "Bloodmaw leap warning overlay.", _affixBossLeapTelegraphs, "affix:bossleaptelegraphs", "bossleaptelegraphs");
                        return;

                    case 14:
                        DrawSingleToggleOptionRow(r, rowIdx, "Meteors", "Ember meteor warning circle.", _affixBossMeteors, "affix:bossmeteors", "bossmeteors");
                        return;

                    case 15:
                        DrawSingleToggleOptionRow(r, rowIdx, "Echoing Nightmare Meteors", "Green meteor warning circles in Echoing Nightmare.", _affixEchoingNightmareMeteors, "affix:echoingmeteors", "echoingmeteors");
                        return;

                    case 16:
                        DrawSingleToggleOptionRow(r, rowIdx, "Zoltun Kulle", "Zoltun Kulle boulder warning.", _affixBossKulleHazards, "affix:bosskullehazards", "bosskullehazards");
                        return;

                    case 17:
                        DrawSingleToggleOptionRow(r, rowIdx, "Blighter", "Blighter's poison warning circle overlays.", _affixBossBlighterHazards, "affix:bossblighterhazards", "bossblighterhazards");
                        return;

                    case 18:
                        DrawSingleToggleOptionRow(r, rowIdx, "Hamelin / Rat King", "Rat cloud warning overlays.", _affixBossRatKingHazards, "affix:bossratkinghazards", "bossratkinghazards");
                        return;

                    case 19:
                        DrawSingleToggleOptionRow(r, rowIdx, "Tethrys Geysers", "Tethrys geyser warning circles.", _affixBossAdriaGeysers, "affix:bossadriageysers", "bossadriageysers");
                        return;

                    case 20:
                        DrawSingleToggleOptionRow(r, rowIdx, "Butcher Fire", "Butcher fire warning circle.", _affixBossButcherFire, "affix:bossbutcherfire", "bossbutcherfire");
                        return;

                    case 21:
                        DrawSingleToggleOptionRow(r, rowIdx, "Rime", "Rime cold warning circle overlays.", _affixBossRimeHazards, "affix:bossrimehazards", "bossrimehazards");
                        return;

                    case 22:
                        DrawSingleToggleOptionRow(r, rowIdx, "Shock Tower", "Shock tower danger-zone overlay.", _affixShockTowerHazards, "affix:shocktowerhazards", "shocktowerhazards");
                        return;

                    case 23:
                        DrawSingleToggleOptionRow(r, rowIdx, "Stonesinger Turret", "Stonesinger turret warning circle.", _affixBossSandmonsterTurretHazards, "affix:bosssandmonsterturret", "bosssandmonsterturret");
                        return;

                    case 24:
                        DrawSingleToggleOptionRow(r, rowIdx, "Elite Affix Labels", "Text labels showing elite affixes above packs.", _eliteAffixLabelsEnabled, "affix:labels", "labels");
                        return;

                    default:
                        DrawSingleToggleOptionRow(r, rowIdx, "Dangerous Monster Labels", "Red labels and dots for dangerous monster types.", _dangerousMonsterLabelsEnabled, "affix:dangerlabels", "dangerlabels");
                        return;
                }
            }
        }



        private void DrawVisualSectionRow(RectangleF r, string title)
        {
            _bTitle.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            _bPaneBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            DrawCenteredOutlinedTextExact(_fSection, _fRowTitleShadow, title, r);
        }

        private void DrawToggleVisualCategory(RectangleF detail)
        {
            RefreshMinimapControls();
            const float sbW = 18f;
            float x = detail.Left + 8f;
            float w = detail.Width - sbW - 22f;

            // Fixed header (not scrolled)
            float headerY = detail.Top + 8f;
            _fSection.DrawText(DisplayText("VISUAL"), x + 10f, headerY + 4f);
            _fLabel.DrawText(DisplayText("Overlays for player circles, elite affixes, skill indicators, and others."), x + 10f, headerY + 30f);

            float listTop = headerY + 58f;
            float clipTop = listTop;
            float clipBot = detail.Bottom - 8f;
            _hoverHelpClip=new RectangleF(x,clipTop,w,Math.Max(0,clipBot-clipTop));

            string[] feats =
            {
                "hudlanguage",
                "minimap",
                "xptracker",
                "playerbuffs",
                "playercoe",
                "tipshelper",
                "dangeraffixes",
                "elitehp",
                "elitecircles",
                "simhp",
                "guardiansentry",
                "valleyofdeath",
                "menubutton",
                "partyinspector",
                "click",
                "player",
                "mouse",
                "line",
                "reticle",
                "outline",
                "minion",
                "siphon"
            
            };

            string[] ftitles =
            {
                "HUD Language",
                T("minimap.title", "Minimap"),
                T("xp.tracker.title", "XP Tracker"),
                T("playerbuffs.title", "Player Buffs"),
                "Player CoE Overlay",
                "Visual Helpers",
                "Elite/Dangerous Affix Visuals",
                "Elite Health Bars",
                "Elite Hitbox Circles",
                "Simulacrum Health Bars",
                "Guardian Sentry Circle",
                "Valley of Death Circle",
                "Menu Button",
                "Party Inspector",
                "Click Animation",
                "Player Circle",
                "Mouse Circle",
                "Line to Target",
                "Target Reticle",
                "Reticle Outline",
                "Minion Circles",
                "Siphon Debuff Circle"
            
            };

            string[] fdescs =
            {
                "Changes FreeHUD localized text. Restart HUD after selecting a language.",
                T("minimap.description", "Expanded map and exploration colors."),
                T("xp.tracker.description", "Inventory-only XP rates; reset each counter with its X."),
                T("playerbuffs.description", "Movable buff and cooldown icons."),
                T("hud.indirect.player_coe_party_overlays", "Movable Convention of Elements overlays for party members.") + "\n" +
                    T("hud.indirect.player_coe_adjustments", "Adjust transparency, size, placement, and damage element."),
                "Ancient/primal alerts, globe dots, and party markers.",
                "Enable or disable elite affix/danger visual effects.",
                "Customize elite health-bar width and height.",
                "Native RadiusBottom circles matching each elite health-bar color.",
                "Small elite-style HP bars under own and party Simulacrums.",
                "Draws Guardian Sentry turret circles.",
                "Draws Marked for Death - Valley of Death ground circles.",
                "Show/hide and customize the HUD Menu open/close button.",
                "Expanded party build inspector. Default hotkey: F12.",
                "Short color burst when clicking inside this HUD menu.",
                "Draws a ground circle around your hero. Adjustable color, radius, and thickness.",
                "Draws a world circle at the cursor position. Adjustable color, radius, and thickness.",
                "Draws a colored line from your hero to the selected target.",
                "Animated three-ring reticle on selected monster. Adjustable color and size.",
                "Outer ring drawn around selected monster. Adjustable color and thickness.",
                "Draws ground circles on elite minions.",
                "Shows Siphon debuffs and other Necromancers' primary targets on any class."
            
            };

            bool[] fenabled =
            {
                true,
                _minimapEnabled,
                _xpTrackerEnabled,
                GetPlayerBuffsPlugin()!=null && GetPlayerBuffsPlugin().ShowPlayerBuffs,
                IsPlayerCoeOverlayEnabled(),
                _visTipsHelperEnabled,
                _visDangerousAffixVisualsEnabled,
                IsEliteHealthBarsFeatureEnabled(),
                IsEliteGroundCirclesFeatureEnabled(),
                IsSimHpBarsFeatureEnabled(),
                _visGuardianSentryEnabled,
                _visValleyOfDeathEnabled,
                _showDot,
                IsPartyInspectorEnabled(),
                _visClickAnimEnabled,
                _visPlayerCircleEnabled,
                _visMouseCircleEnabled,
                _visLineToTargetEnabled,
                _visTargetReticleEnabled,
                _visReticleOutlineEnabled,
                _visMinionCirclesEnabled,
                _visSiphonEnabled
            
            };

            bool[] fexpanded =
            {
                _hudLanguageExpanded,
                _minimapExpanded,
                _xpTrackerExpanded,
                _playerBuffsExpanded,
                _visPlayerCoeExpanded,
                _visTipsHelperExpanded,
                _visDangerousAffixVisualsExpanded,
                _visEliteHpBarsExpanded,
                _visEliteGroundCirclesExpanded,
                _visSimHpBarsExpanded,
                _visGuardianSentryExpanded,
                _visValleyOfDeathExpanded,
                _visMenuButtonExpanded,
                _visPartyInspectorExpanded,
                _visClickAnimExpanded,
                _visPlayerCircleExpanded,
                _visMouseCircleExpanded,
                _visLineToTargetExpanded,
                _visTargetReticleExpanded,
                _visReticleOutlineExpanded,
                _visMinionCirclesExpanded,
                _visSiphonExpanded
            
            };

            int[] fcolor =
            {
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                _visGuardianSentryColorIdx,
                _visValleyOfDeathColorIdx,
                0,
                0,
                _visClickAnimColorIdx,
                _visPlayerCircleColorIdx,
                _visMouseCircleColorIdx,
                _visLineToTargetColorIdx,
                _visTargetReticleColorIdx,
                _visReticleOutlineColorIdx,
                _visMinionColorIdx,
                _visSiphonColorIdx
            
            };

            int[] ftone =
            {
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                _visGuardianSentryTone,
                _visValleyOfDeathTone,
                0,
                0,
                _visClickAnimTone,
                _visPlayerCircleTone,
                _visMouseCircleTone,
                _visLineToTargetTone,
                _visTargetReticleTone,
                _visReticleOutlineTone,
                _visMinionTone,
                _visSiphonTone
            
            };

            // HUD Language is the only fixed VISUAL option. Every other row, including
            // Player CoE, participates in the normal favorites ordering.
            int languageFeatureIndex = Array.IndexOf(feats, "hudlanguage");
            var favIdx  = new List<int>();
            var mainIdx = new List<int>();
            for (int fi = 0; fi < feats.Length; fi++)
            {
                if (fi == languageFeatureIndex)
                    continue;

                (_visualFavorites.Contains(feats[fi]) ? favIdx : mainIdx).Add(fi);
            }

            var ordered = new List<int>();
            ordered.AddRange(favIdx);
            ordered.AddRange(mainIdx);

            var zoomControls = ZoomAwareControls();
            int zoomRows = zoomControls == null ? 0 : !_zoomAwareExpanded ? 1
                : 6 + (zoomControls.Item3 ? 1 + zoomControls.Item7.Length : 0);
            // Zoom Aware, Map Viewer, and HUD Language keep fixed positions above favorites.
            var mapControls=MapViewerControls();
            int mapRows=mapControls==null?0:(_mapViewerExpanded?2:1);
            // Count fixed rows, favorites, the favorites-end separator, and normal rows.
            int totalItems = zoomRows+mapRows+(languageFeatureIndex >= 0 ? 1 : 0);
            if (languageFeatureIndex >= 0 && fexpanded[languageFeatureIndex])
                totalItems += GetCustomVisualExpandedRowCount("hudlanguage");
            totalItems += (favIdx.Count > 0 ? 1 : 0);
            totalItems += (favIdx.Count > 0 && mainIdx.Count > 0 ? 1 : 0);
            foreach (int fi in ordered)
            {
                totalItems++;
                if (fexpanded[fi])
                    totalItems += IsCustomVisualFeature(feats[fi]) ? GetCustomVisualExpandedRowCount(feats[fi]) : 1;
            }

            _visualTotalItems = totalItems;
            RectangleF listRect = new RectangleF(x, listTop, w, Math.Max(1f, clipBot - listTop));
            _playerBuffsPreviewClipTop=clipTop;_playerBuffsPreviewClipBottom=clipBot;
            _visualVisibleItems = Math.Max(1, (int)Math.Floor((listRect.Height - 4f) / VisualListSlotH));
            ClampVisualScroll();
            DrawPluginsStyleVisualScrollbar(detail);

            int ri = 0;
            int itemIdx = 0;
            float drawY = listTop;

            for (int part = 0; part < zoomRows; part++)
            {
                if (itemIdx >= _visualScroll)
                {
                    if (drawY >= clipTop && drawY + VisualListSlotH <= clipBot)
                        DrawZoomAwareRow(new RectangleF(x, drawY, w, VisualListSlotH - 8f), ri, zoomControls, part);
                    drawY += VisualListSlotH;
                }
                ri++; itemIdx++;
            }
            for(int part=0;part<mapRows;part++) {
                if(itemIdx>=_visualScroll) {
                    if(drawY>=clipTop&&drawY+VisualListSlotH<=clipBot)
                        DrawMapViewerRow(new RectangleF(x,drawY,w,VisualListSlotH-8f),ri,mapControls,part==1);
                    drawY+=VisualListSlotH;
                }
                ri++;itemIdx++;
            }
            // Fixed next option: HUD language.
            if (languageFeatureIndex >= 0)
            {
                if (itemIdx >= _visualScroll)
                {
                    float ry = drawY;
                    if (ry >= clipTop && ry + VisualListSlotH <= clipBot)
                        DrawHudLanguageFeatureRow(new RectangleF(x, ry, w, VisualListSlotH - 8f), fexpanded[languageFeatureIndex], ri);
                    drawY += VisualListSlotH;
                }
                ri++;
                itemIdx++;

                if (fexpanded[languageFeatureIndex])
                {
                    for (int part = 0; part < GetCustomVisualExpandedRowCount("hudlanguage"); part++)
                    {
                        if (itemIdx >= _visualScroll)
                        {
                            float ry = drawY;
                            if (ry >= clipTop && ry + VisualListSlotH <= clipBot)
                                DrawHudLanguageOptionRow(new RectangleF(x, ry, w, VisualListSlotH - 8f), ri++, part);
                            drawY += VisualListSlotH;
                        }
                        itemIdx++;
                    }
                }
            }

            // Favorites header
            if (favIdx.Count > 0)
            {
                if (itemIdx >= _visualScroll)
                {
                    float ry = drawY;
                    if (ry >= clipTop && ry + 30f <= clipBot)
                        DrawVisualSectionRow(new RectangleF(x, ry, w, 30f), "★  FAVORITES");
                    drawY += 34f;
                }
                itemIdx++;
            }

            int orderedPosition = 0;
            foreach (int fi in ordered)
            {
                if (orderedPosition == favIdx.Count && favIdx.Count > 0 && mainIdx.Count > 0)
                {
                    if (itemIdx >= _visualScroll)
                    {
                        float separatorY = drawY;
                        if (separatorY >= clipTop && separatorY + 30f <= clipBot)
                            DrawVisualSectionRow(new RectangleF(x, separatorY, w, 30f), "OTHER VISUALS");
                        drawY += 34f;
                    }
                    itemIdx++;
                }

                float rowH = VisualListSlotH;

                if (itemIdx >= _visualScroll)
                {
                    float ry = drawY;
                    if (ry >= clipTop && ry + rowH <= clipBot)
                    {
                        if (feats[fi] == "hudlanguage")
                            DrawHudLanguageFeatureRow(new RectangleF(x, ry, w, rowH - 8f), fexpanded[fi], ri);
                        else
                            DrawVisualFeatureRow(new RectangleF(x, ry, w, rowH - 8f), feats[fi], ftitles[fi], fdescs[fi], fenabled[fi], fexpanded[fi], ri);
                    }
                    drawY += rowH;
                }
                ri++;
                itemIdx++;

                if (fexpanded[fi])
                {
                    string feature = feats[fi];
                    int expandedRows = IsCustomVisualFeature(feature) ? GetCustomVisualExpandedRowCount(feature) : 1;

                    for (int part = 0; part < expandedRows; part++)
                    {
                        if (itemIdx >= _visualScroll)
                        {
                            float ry = drawY;
                            if (ry >= clipTop && ry + VisualListSlotH <= clipBot)
                            {
                                if (IsCustomVisualFeature(feature))
                                {
                                    SetHoverHelpContext("visual:"+feature,DisplayText(ftitles[fi]));
                                    DrawCustomVisualOptionsRow(
                                        new RectangleF(x, ry, w, VisualListSlotH - 8f),
                                        feature,
                                        ri++,
                                        part);
                                }
                                else
                                {
                                    bool hasYards = feature == "player" || feature == "mouse";
                                    bool hasThick = feature == "player" || feature == "mouse" || feature == "line" || feature == "outline" || feature == "minion" || feature == "guardiansentry" || feature == "valleyofdeath";
                                    bool hasSize = feature == "reticle";
                                    bool hasDot = feature == "siphon";

                                    float yards =
                                        feature == "player" ? _visPlayerCircleYards :
                                        feature == "mouse" ? _visMouseCircleYards :
                                        0f;

                                    float thick =
                                        feature == "player" ? _visPlayerCircleThickness :
                                        feature == "mouse" ? _visMouseCircleThickness :
                                        feature == "line" ? _visLineToTargetThickness :
                                        feature == "outline" ? _visReticleOutlineThickness :
                                        feature == "minion" ? _visMinionThickness :
                                        feature == "guardiansentry" ? _visGuardianSentryThickness :
                                        feature == "valleyofdeath" ? _visValleyOfDeathThickness :
                                        0f;

                                    float size = feature == "reticle" ? _visTargetReticleSize : 0f;
                                    float dot = feature == "siphon" ? _visSiphonDotSize : 0f;

                                    SetHoverHelpContext("visual:"+feature,DisplayText(ftitles[fi]));
                                    DrawVisualOptionsRow(
                                        new RectangleF(x, ry, w, VisualListSlotH - 8f),
                                        feature,
                                        ri++,
                                        fcolor[fi],
                                        ftone[fi],
                                        feature != "click",
                                        hasYards,
                                        yards,
                                        hasThick,
                                        thick,
                                        hasSize,
                                        size,
                                        hasDot,
                                        dot,
                                        "Tone",
                                        "Yards",
                                        "Line");
                                }
                            }
                            drawY += VisualListSlotH;
                        }
                        itemIdx++;
                    }
                }

                orderedPosition++;
            }

            // Edge cover + border
            if (_bPaneCover != null)
            {
                _bPaneCover.DrawRectangle(detail.Left + 1f, detail.Top + 1f,    detail.Width - 2f, 2f);
                _bPaneCover.DrawRectangle(detail.Left + 1f, detail.Bottom - 3f, detail.Width - 2f, 3f);
            }
            _bPaneBorder.DrawRectangle(detail.Left, detail.Top, detail.Width, detail.Height);
                    _hoverHelpClip=RectangleF.Empty;
        }



        // ── Macros detail internal scroll state ──────────────────────────────────
        // Called from DrawToggleMacrosCategory; helper draws one class section.


        // ─────────────────────────────────────────────────────────────────────
        // MACROS category — class-structured conditional profile list with scroll,
        // real AutoSkill toggle state, star favorites, and button-only click zones.
        // ─────────────────────────────────────────────────────────────────────────

        // Entry descriptor used to build the macros list
        private struct MacroEntry
        {
            public string Title;
            public string Description;
            public string Code;
            public string MacroDescriptionKey,MacroTitleSuffix;
            public uint MacroPowerSno;
            public bool   IsBuff;        // true = AutoBuffProfile, false = ConditionalCastProfile
            public bool   IsPlugin;      // true = plugin row (DH Strafe, Exit Archon)
            public bool   IsOpenGrMapSelector;
            public bool   IsOpenGrMapChild;
            public bool   IsAutoSkillKeybindSelector;
            public bool   IsAutoSkillKeybindChild;
            public bool   IsAutoLootSelector;
            public bool   IsAutoLootChild;
            public int    AutoLootOptionKind;
            public bool   IsInventoryDropSelector;
            public bool   IsInventoryDropChild;
            public int    InventoryDropOptionKind;
            public bool   IsPestilenceSelector;
            public bool   IsPestilenceChild;
            public int    PestilenceOptionKind;
            public bool   IsPestilenceStackTarget;
            public int    PestilenceStackKind;
            public bool   IsInariusSelector;
            public bool   IsInariusChild;
            public int    InariusOptionKind;
            public bool   IsZBarbSelector;
            public bool   IsZBarbChild;
            public int    ZBarbOptionKind;
            public bool   IsImpaleAimOption;
            public bool   IsImpaleSelector;
            public bool   IsGenMonkSelector, IsMonkDashSelector;
            public MonkDashMenuOption MonkDashOption;
            public bool   IsGenMonkChild;
            public int    GenMonkOptionKind;
            public bool   IsZdhHelperSelector;
            public bool   IsZdhHelperChild;
            public int    ZdhHelperOptionKind;
            public RiftMapGroup RiftGroup;
            public RiftMapGroup RiftGroupRight;
            public string[] PluginTypeNames;
            public string PluginAction;
            public bool HasHotkeyButton;
            public string HotkeyAction;
        }

        private sealed class RiftMapGroup
        {
            public readonly string Key;
            public readonly string Title;
            public readonly uint[] Ids;

            public RiftMapGroup(string key, string title, params uint[] ids)
            {
                Key = key;
                Title = title;
                Ids = ids ?? new uint[0];
            }
        }

        private static readonly RiftMapGroup[] RiftMapGroups =
        {
            // Commonly preferred maps first.
            new RiftMapGroup("festering", "The Festering Woods", 24),
            new RiftMapGroup("fields", "Fields of Misery", 9),
            new RiftMapGroup("battlefield", "Battlefields of Eternity", 30),
            new RiftMapGroup("briarthorn", "Briarthorn Cemetery", 32),
            new RiftMapGroup("moors", "Shrouded Moors", 22),
            new RiftMapGroup("greyhollow", "Greyhollow Island", 19),
            new RiftMapGroup("eternal", "Eternal Woods", 20),
            new RiftMapGroup("firstborn", "Temple of the Firstborn", 21),
            new RiftMapGroup("vault", "Vault of the Assassin", 10),
            new RiftMapGroup("desolate", "Desolate Sands", 2),
            new RiftMapGroup("desert", "Desert", 23),
            new RiftMapGroup("halls", "Halls of Agony", 1),
            new RiftMapGroup("keep", "The Keep Depths", 17),
            new RiftMapGroup("spire", "The Silver Spire", 18),
            new RiftMapGroup("banished", "Realm of the Banished", 31),
            new RiftMapGroup("fortress", "Pandemonium Fortress", 29),
            new RiftMapGroup("plague", "Plague Tunnels", 27),
            new RiftMapGroup("cathedral", "Cathedral", 25),
            new RiftMapGroup("crypt", "Crypt", 26),
            new RiftMapGroup("archives", "Archives of Zoltun Kulle", 11),
            new RiftMapGroup("arreat", "Arreat Crater", 15),
            new RiftMapGroup("floodedcave", "Flooded Cave", 3),
            new RiftMapGroup("betrayer", "Cave of the Betrayer", 4),
            new RiftMapGroup("tidalcave", "Tidal Cave", 5),
            new RiftMapGroup("cave", "Cave", 6),
            new RiftMapGroup("windingcave", "Winding Cave", 7),
            // Duplicate/same-family variants grouped into one visible row.
            new RiftMapGroup("hellrift", "Hell Rift", 12, 13, 14),
            new RiftMapGroup("westmarch", "Westmarch", 33, 34),
        };

        private enum MacroListItemKind
        {
            Title = 0,
            Section = 1,
            Entry = 2
        }

        private struct MacroListItem
        {
            public MacroListItemKind Kind;
            public string SectionTitle;
            public string SectionKey;
            public MacroEntry Entry;
            public bool IsFavoriteDisplay;
            public bool IsCompactOpenGrMapRow;
        }

        private const float MacroListSlotH = 84f;
        private const float OpenGrMapChildSlotH = 22f;
        private const float AutoSkillKeybindChildSlotH = 58f;
        private const float PestilenceChildSlotH = 36f;
        private const float ZdhHelperChildSlotH = 66f;
        private const float ZBarbConeChildSlotH = 84f;
        private sealed class FullMacroLayout
        {
            public string[] Titles,Descriptions;
            public float TitleStep,DescriptionStep,Height;
        }
        private readonly Dictionary<string,FullMacroLayout> _macroWrapCache=new Dictionary<string,FullMacroLayout>();
        private List<MacroListItem> _macroCurrentItems;
        private float _macroMeasureWidth=400,_macroViewportHeight;
        private RectangleF _macroPaintClip=RectangleF.Empty;
        private s7o_AutoSkill _macroRegistryOwner;
        private List<s7o_AutoSkill.MacroDescriptor> _macroRegistryEntries;
        private static float MacroTextWidth(float width,MacroEntry entry)
        {
            float extra=0;
            bool expand=entry.IsPestilenceSelector||entry.IsInariusSelector||entry.IsAutoLootSelector||entry.IsInventoryDropSelector
                ||entry.IsZBarbSelector||entry.IsZdhHelperSelector||entry.IsGenMonkSelector||entry.IsImpaleSelector||entry.IsMonkDashSelector;
            if(expand)extra+=42;
            if(entry.HasHotkeyButton)extra+=expand?96:94;
            return Math.Max(40,width-205-extra);
        }
        private static float MeasureMacroText(IFont font,string text,out float height)
        {
            height=16;
            if(font==null)return (text??"").Length*8;
            using(var layout=font.GetTextLayoutManualDispose(string.IsNullOrEmpty(text)?" ":text))
            {height=layout.Metrics.Height;return layout.Metrics.Width;}
        }
        private static string[] WrapMacroFull(IFont font,string text,float width)
        {
            var result=new List<string>();
            foreach(string paragraph in (text??"").Replace("\r","").Split('\n'))
            {
                string rest=paragraph.Trim();
                while(rest.Length>0)
                {
                    int[] starts=StringInfo.ParseCombiningCharacters(rest);
                    int low=0,high=starts.Length;
                    while(low<high)
                    {
                        int mid=(low+high+1)/2,end=mid==starts.Length?rest.Length:starts[mid];float height;
                        if(MeasureMacroText(font,rest.Substring(0,end),out height)<=width)low=mid;else high=mid-1;
                    }
                    int count=Math.Max(1,low),take=count==starts.Length?rest.Length:starts[count];
                    if(take<rest.Length)
                    {int space=rest.LastIndexOf(' ',Math.Max(0,take-1),take);if(space>0)take=space;}
                    result.Add(rest.Substring(0,take).TrimEnd());rest=rest.Substring(take).TrimStart();
                }
            }
            return result.ToArray();
        }
        private FullMacroLayout MacroLayout(MacroEntry entry,float slotWidth)
        {
            string title=GetMacroTitleDisplay(entry),description=GetMacroDescriptionDisplay(entry);
            float width=MacroTextWidth(slotWidth,entry);
            string key=width.ToString("0.###",CultureInfo.InvariantCulture)+"\u001f"+title+"\u001f"+description;
            FullMacroLayout layout;
            if(_macroWrapCache.TryGetValue(key,out layout))return layout;
            float titleHeight,descriptionHeight;
            MeasureMacroText(_fRowTitle,"Ag",out titleHeight);MeasureMacroText(_fRowText,"Ag",out descriptionHeight);
            layout=new FullMacroLayout{Titles=WrapMacroFull(_fRowTitle,title,width),Descriptions=WrapMacroFull(_fRowText,description,width),
                TitleStep=Math.Max(21,titleHeight+2),DescriptionStep=Math.Max(16,descriptionHeight+2)};
            layout.Height=Math.Max(MacroEntryH,7+Math.Max(1,layout.Titles.Length)*layout.TitleStep
                +(layout.Descriptions.Length>0?4+layout.Descriptions.Length*layout.DescriptionStep:0)+8);
            if(_macroWrapCache.Count>=512)_macroWrapCache.Clear();
            _macroWrapCache[key]=layout;return layout;
        }
        private static string MacroClassKey(string value)
        {return (value??"").Replace(" ","").Replace("_","").ToLowerInvariant();}
        private void AddAutoSkillEntries(List<MacroEntry> entries,string className)
        {
            var owner=GetAutoSkillPlugin();if(owner==null)return;
            if(!ReferenceEquals(owner,_macroRegistryOwner)||_macroRegistryEntries==null)
            {_macroRegistryOwner=owner;_macroRegistryEntries=owner.GetMacroCatalog().ToList();}
            string wanted=MacroClassKey(className);
            foreach(var item in _macroRegistryEntries)
                if(MacroClassKey(item.ClassName)==wanted)
                    entries.Add(new MacroEntry{Code=item.Code,Title=item.Title,Description=item.Description,IsBuff=item.IsBuff,
                        MacroDescriptionKey=item.DescriptionKey,MacroPowerSno=item.PowerSno,MacroTitleSuffix=item.TitleSuffix});
        }

        private const float MacroEntryH = 76f;
        private const float MacroHeaderH = 36f;

        private float GetMacroListItemSlotHeight(MacroListItem item)
        {
            if (item.IsCompactOpenGrMapRow)
                return OpenGrMapChildSlotH;

            if (item.Entry.IsAutoSkillKeybindChild)
                return AutoSkillKeybindChildSlotH;

            if (item.Entry.IsAutoLootChild)
                return PestilenceChildSlotH;

            if (item.Entry.IsInventoryDropChild)
                return PestilenceChildSlotH;

            if (item.Entry.IsPestilenceChild && PestilenceHasDescription(item.Entry.PestilenceOptionKind)) return 48f;
            if (item.Entry.IsPestilenceChild || item.Entry.IsInariusChild)
                return PestilenceChildSlotH;

            if (item.Entry.IsZBarbChild)
                return ZBarbConeChildSlotH;

            if (item.Entry.IsZdhHelperChild || item.Entry.IsGenMonkChild || item.Entry.IsImpaleAimOption || item.Entry.MonkDashOption != null)
                return ZdhHelperChildSlotH;

            if (item.Kind == MacroListItemKind.Section) return MacroHeaderH + 8f;
            return MacroLayout(item.Entry,_macroMeasureWidth).Height+8;
        }



        private void DrawMacrosFixedHeader(RectangleF detail)
        {
            _fSection.DrawText(DisplayText("MACROS"), detail.Left + 14f, detail.Top + 10f);
            _fLabel.DrawText(DisplayText("Autocast conditional rules and utility macros."), detail.Left + 14f, detail.Top + 34f);
        }

        private void DrawMacroSectionItem(RectangleF r, MacroListItem item)
        {
            RectangleF rr = new RectangleF(r.Left, r.Top, r.Width, MacroHeaderH);
            RectangleF button = new RectangleF(rr.Right - 36f, rr.Top + 4f, 28f, rr.Height - 8f);
            string title = DisplayText(item.SectionTitle);
            bool expanded = !_collapsedMacroSections.Contains(item.SectionKey);

            _bTitle.DrawRectangle(rr.Left, rr.Top, rr.Width, rr.Height);
            _bPaneBorder.DrawRectangle(rr.Left, rr.Top, rr.Width, rr.Height);
            _fSection.DrawText(title, rr.Left + 12f, rr.Top + 7f);
            DrawGlossButton(button, expanded ? "-" : "+", expanded, false, true);
            SetHoverHelpContext(MacroSectionAction + item.SectionKey, title);
            RegisterToggleHit(MacroSectionAction + item.SectionKey, button);
        }

        private void DrawMacroEntryRow(RectangleF slot, MacroEntry entry, int rowIdx, bool isFav)
        {
            SetHoverHelpContext("macro:"+entry.Code,GetMacroTitleDisplay(entry));
            RegisterHoverHelp("row",slot);
            if (entry.IsOpenGrMapChild)
            {
                DrawOpenGrMapChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsAutoSkillKeybindChild)
            {
                DrawAutoSkillKeybindChildRow(slot, rowIdx);
                return;
            }

            if (entry.IsZBarbChild)
            {
                DrawZBarbAutoSnapChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsImpaleAimOption)
            {
                DrawImpaleAimOptionRow(slot, entry);
                return;
            }

            if (entry.MonkDashOption != null)
            {
                DrawMonkDashChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsGenMonkChild)
            {
                DrawGenMonkChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsZdhHelperChild)
            {
                DrawZdhHelperChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsAutoLootChild)
            {
                DrawAutoLootChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsInventoryDropChild)
            {
                DrawInventoryDropChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsPestilenceChild)
            {
                DrawPestilenceChildRow(slot, entry, rowIdx);
                return;
            }

            if (entry.IsInariusChild)
            {
                DrawInariusChildRow(slot, entry, rowIdx);
                return;
            }

            const float starW  = 32f;
            const float stateW = 138f;
            const float hotkeyW = 86f;
            const float buttonGap = 8f;
            const float hotkeyExpandGap = 10f;

            FullMacroLayout layout=MacroLayout(entry,slot.Width);
            RectangleF rr = new RectangleF(slot.Left, slot.Top + 3f, slot.Width, layout.Height);

            bool enabled = false;
            bool installed = true;

            if (entry.IsOpenGrMapSelector)
            {
                IPlugin plugin = GetRiftFishingPlugin();
                installed = plugin != null;
                enabled = _openGrMapsExpanded;
            }
            else if (entry.IsAutoSkillKeybindSelector)
            {
                installed = GetAutoSkillPlugin() != null;
                enabled = _autoSkillKeybindsExpanded;
            }
            else if (entry.IsPestilenceStackTarget)
            {
                installed = GetPestilenceRgkPlugin() != null;
                enabled = installed;
            }
            else if (entry.IsAutoLootSelector)
            {
                installed = GetAutoLootPlugin() != null;
                enabled = installed && _autoLootEnabled;
            }
            else if (entry.IsInventoryDropSelector)
            {
                installed = GetInventoryPlugin() != null;
                enabled = installed && _inventoryDropEnabled;
            }
            else if (entry.HotkeyAction == WaveOfLightAssistHotkey)
            {
                var plugin = GetWaveOfLightPlugin();
                installed = plugin != null;
                enabled = installed && plugin.AssistEnabled;
            }
            else if (entry.IsZBarbSelector)
            {
                IPlugin plugin = GetZBarbAutoSnapPlugin();
                installed = plugin != null;
                enabled = installed && SafePluginEnabled(plugin);
            }
            else if (entry.IsZdhHelperSelector)
            {
                installed = FindPluginByTypeName("s7o_ZDH_Helper") != null;
                s7o_ZDH_HelperState.EnsureLoaded();
                enabled = installed && s7o_ZDH_HelperState.Enabled;
            }
            else if (entry.IsPlugin)
            {
                IPlugin plugin = FindPluginByTypeName(entry.PluginTypeNames);
                installed = plugin != null;
                enabled = installed && SafePluginEnabled(plugin);
            }
            else
            {
                enabled = GetMacroEnabled(entry.Code, entry.IsBuff);
            }

            (rowIdx % 2 == 0 ? _bRow : _bRowAlt).DrawRectangle(rr.Left, rr.Top, rr.Width, rr.Height);

            RectangleF starR = new RectangleF(rr.Left + 7f, rr.Top + (rr.Height - 32f) * 0.5f, starW, 32f);
            DrawStarButton(starR, isFav);
            RegisterToggleHit("macro:star:" + entry.Code, starR);

            RectangleF stateR = new RectangleF(rr.Right - stateW - 8f, rr.Top + 6f, stateW, rr.Height - 12f);
            RectangleF expandR = RectangleF.Empty;
            if (entry.IsPestilenceSelector || entry.IsInariusSelector || entry.IsAutoLootSelector || entry.IsInventoryDropSelector || entry.IsZBarbSelector || entry.IsZdhHelperSelector || entry.IsGenMonkSelector || entry.IsImpaleSelector || entry.IsMonkDashSelector)
            {
                expandR = new RectangleF(stateR.Left - 34f - buttonGap, rr.Top + 6f, 34f, rr.Height - 12f);
            }

            RectangleF hotkeyR = RectangleF.Empty;
            if (entry.HasHotkeyButton)
            {
                float hotkeyLeft = ((entry.IsPestilenceSelector || entry.IsInariusSelector || entry.IsAutoLootSelector || entry.IsInventoryDropSelector || entry.IsZBarbSelector || entry.IsZdhHelperSelector || entry.IsGenMonkSelector || entry.IsImpaleSelector || entry.IsMonkDashSelector) && expandR != RectangleF.Empty)
                    ? (expandR.Left - hotkeyW - hotkeyExpandGap)
                    : (stateR.Left - hotkeyW - buttonGap);
                hotkeyR = new RectangleF(hotkeyLeft, rr.Top + 6f, hotkeyW, rr.Height - 12f);
            }

            float textX = starR.Right + 10f;
            float textRight = entry.HasHotkeyButton ? hotkeyR.Left - 10f : ((entry.IsPestilenceSelector || entry.IsInariusSelector || entry.IsAutoLootSelector || entry.IsInventoryDropSelector || entry.IsZdhHelperSelector || entry.IsGenMonkSelector || entry.IsImpaleSelector || entry.IsMonkDashSelector) ? expandR.Left - 10f : stateR.Left - 10f);
            float textW = Math.Max(40f, textRight - textX);

            float textY=rr.Top+7f;
            foreach(string line in layout.Titles)
            {DrawOutlinedTextAtRaw(_fRowTitle,_fRowTitleShadow,line,textX,textY);textY+=layout.TitleStep;}
            if(layout.Descriptions.Length>0)textY+=4;
            foreach(string line in layout.Descriptions)
            {DrawOutlinedTextAtRaw(_fRowText,_fRowTextShadow,line,textX,textY);textY+=layout.DescriptionStep;}

            string stateLabel;
            if (entry.IsOpenGrMapSelector)
                stateLabel = installed ? (_openGrMapsExpanded ? "-" : "+") : "NOT INSTALLED";
            else if (entry.IsAutoSkillKeybindSelector)
                stateLabel = installed ? (_autoSkillKeybindsExpanded ? "-" : "+") : "NOT INSTALLED";
            else if (entry.IsPestilenceStackTarget)
                stateLabel = installed ? GetPestilenceRgkStackLabel(entry.PestilenceStackKind) : "NOT INSTALLED";
            else if (entry.IsAutoLootSelector)
                stateLabel = installed ? (_autoLootEnabled ? "ON" : "OFF") : "NOT INSTALLED";
            else if (entry.IsInventoryDropSelector)
                stateLabel = installed ? (_inventoryDropEnabled ? "ON" : "OFF") : "NOT INSTALLED";
            else if (entry.IsZdhHelperSelector)
                stateLabel = installed ? (s7o_ZDH_HelperState.Enabled ? "ON" : "OFF") : "NOT INSTALLED";
            else if (entry.IsPlugin)
                stateLabel = installed ? (enabled ? "ON" : "OFF") : "NOT INSTALLED";
            else
                stateLabel = enabled ? "ON" : "OFF";

            bool canToggle;
            if (entry.IsOpenGrMapSelector ||
                entry.IsAutoSkillKeybindSelector ||
                entry.IsAutoLootSelector ||
                entry.IsInventoryDropSelector ||
                entry.IsZdhHelperSelector ||
                entry.IsPestilenceStackTarget ||
                entry.IsPlugin)
            {
                canToggle = installed;
            }
            else
            {
                canToggle = GetAutoSkillPlugin() != null;
            }

            int flashTk;
            _macroToggleFlashTicks.TryGetValue(entry.Code, out flashTk);
            if (flashTk == 0)
                flashTk = int.MinValue;

            if (entry.HasHotkeyButton)
            {
                bool waveOfLight = entry.HotkeyAction == WaveOfLightAssistHotkey;
                string hotkeyLabel = waveOfLight ? GetWaveOfLightAssistKeyLabel() : GetZBarbAutoSnapHotkeyLabel();
                bool capturing = waveOfLight ? _waveOfLightAssistCapture : _zbarbAutoSnapHotkeyCapture;
                DrawGlossButton(hotkeyR, hotkeyLabel, capturing, false, false);
                RegisterToggleHit(entry.HotkeyAction, hotkeyR);
            }

            if (entry.IsAutoLootSelector)
            {
                DrawGlossButton(expandR, _autoLootExpanded ? "-" : "+", _autoLootExpanded, false, false);
                RegisterToggleHit("autoloot:expand", expandR);
            }

            if (entry.IsInventoryDropSelector)
            {
                DrawGlossButton(expandR, _inventoryDropExpanded ? "-" : "+", _inventoryDropExpanded, false, false);
                RegisterToggleHit("inventorydrop:expand", expandR);
            }

            if (entry.IsImpaleSelector)
            {
                DrawGlossButton(expandR, _impaleExpanded ? "-" : "+", _impaleExpanded, false, false);
                RegisterToggleHit("sanctifiedimpale:expand", expandR);
            }

            if (entry.IsMonkDashSelector)
            {
                DrawGlossButton(expandR, _monkDashExpanded ? "-" : "+", _monkDashExpanded, false, false);
                RegisterToggleHit("raimentdash:expand", expandR);
            }

            if (entry.IsGenMonkSelector)
            {
                DrawGlossButton(expandR, _genMonkExpanded ? "-" : "+", _genMonkExpanded, false, false);
                RegisterToggleHit("sanctifiedmonk:expand", expandR);
            }

            if (entry.IsZdhHelperSelector)
            {
                DrawGlossButton(expandR, _zdhHelperExpanded ? "-" : "+", _zdhHelperExpanded, false, false);
                RegisterToggleHit("zdh:expand", expandR);
            }

            if (entry.IsPestilenceSelector)
            {
                DrawGlossButton(expandR, _pestilenceRgkExpanded ? "-" : "+", _pestilenceRgkExpanded, false, false);
                RegisterToggleHit("pestilence:expand", expandR);
            }

            if (entry.IsInariusSelector)
            {
                DrawGlossButton(expandR, _inariusRgkExpanded ? "-" : "+", _inariusRgkExpanded, false, false);
                RegisterToggleHit("inarius:expand", expandR);
            }

            if (entry.IsZBarbSelector)
            {
                DrawGlossButton(expandR, _zbarbAutoSnapExpanded ? "-" : "+", _zbarbAutoSnapExpanded, false, false);
                RegisterToggleHit("zbarb:expand", expandR);
            }

            // Persistent enabled-state color.
            DrawMacroStateButton(stateR, stateLabel, enabled);

            // Short glow pulse after clicking.
            if (IsFlashActive(flashTk))
                DrawGlowRings(stateR);

            if (canToggle)
            {
                if (entry.IsOpenGrMapSelector)
                    RegisterToggleHit("riftmaps:expand", stateR);
                else if (entry.IsAutoSkillKeybindSelector)
                    RegisterToggleHit("autoskill:keybinds:expand", stateR);
                else if (entry.IsAutoLootSelector)
                    RegisterToggleHit("autoloot:toggle", stateR);
                else if (entry.IsInventoryDropSelector)
                    RegisterToggleHit("inventorydrop:toggle", stateR);
                else if (entry.IsZdhHelperSelector)
                    RegisterToggleHit("zdh:toggle", stateR);
                else if (entry.IsPestilenceStackTarget)
                    RegisterToggleHit(entry.PestilenceStackKind == 2 ? "pestilence:stacks:power" : "pestilence:stacks:normal", stateR);
                else if (entry.IsPlugin)
                    RegisterToggleHit(entry.PluginAction, stateR);
                else
                    RegisterToggleHit("macro:toggle:" + (entry.IsBuff ? "buff:" : "conditional:") + entry.Code, stateR);
            }
        }


        private string GetMacroTitleDisplay(MacroEntry entry)
        {
            if(entry.MacroPowerSno!=0)
            {
                string native=entry.Title;
                var power=Hud.Sno.GetSnoPower(entry.MacroPowerSno);
                if(power!=null&&!string.IsNullOrWhiteSpace(power.NameLocalized))native=power.NameLocalized;
                if(entry.Code=="Skill_DrinkHealthPotion")return T("macro.title.potion","Potion: Health and Altar");
                if(entry.Code=="Skill_DrinkHealthPotionArchonMeteorBuild")return T("macro.title.archon_potion","Potion: Archon/Meteor");
                if(!string.IsNullOrEmpty(entry.MacroTitleSuffix))native+=": "+T("macro.suffix."+entry.MacroTitleSuffix,entry.MacroTitleSuffix);
                return native;
            }

            string english = entry.Title ?? string.Empty;
            string translated = DisplayText(english);

            if (string.Equals(s7o_Localization.LanguageCode, "enUS", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(translated, english, StringComparison.Ordinal))
            {
                return translated;
            }

            if (entry.IsPlugin || entry.IsOpenGrMapSelector || entry.IsOpenGrMapChild ||
                entry.IsAutoSkillKeybindSelector || entry.IsAutoSkillKeybindChild ||
                entry.IsAutoLootSelector || entry.IsAutoLootChild ||
                entry.IsInventoryDropSelector || entry.IsInventoryDropChild ||
                entry.IsPestilenceSelector || entry.IsPestilenceChild ||
                entry.IsInariusSelector || entry.IsInariusChild ||
                entry.IsZBarbSelector || entry.IsZBarbChild ||
                entry.IsZdhHelperSelector || entry.IsZdhHelperChild ||
                entry.IsGenMonkSelector || entry.IsGenMonkChild || entry.IsImpaleAimOption)
            {
                return translated;
            }

            string powerName = english;
            int colon = powerName.IndexOf(':');
            if (colon > 0)
                powerName = powerName.Substring(0, colon).Trim();

            if (string.Equals(powerName, "DH Strafe", StringComparison.OrdinalIgnoreCase))
                powerName = "Strafe";

            string nativeName;
            return _localizedPowerNames.TryGetValue(powerName, out nativeName) && !string.IsNullOrWhiteSpace(nativeName)
                ? nativeName
                : translated;
        }

        private string GetMacroDescriptionDisplay(MacroEntry entry)
        {
            if(!string.IsNullOrEmpty(entry.MacroDescriptionKey))return T(entry.MacroDescriptionKey,entry.Description??"");

            string english = entry.Description ?? string.Empty;
            if (english.Length == 0)
                return string.Empty;

            string key = "macro.entry." + TranslationKeyToken(entry.Code) + ".description";
            return T(key, DisplayText(english));
        }

        private void DrawMacroStateButton(RectangleF r, string label, bool enabled)
        {
            if (string.Equals(label, "NOT INSTALLED", StringComparison.OrdinalIgnoreCase))
            {
                DrawGlossButton(r, string.Empty, false, false, false);

                float lineH = r.Height * 0.38f;
                float totalH = lineH * 2f;
                float top = r.Top + (r.Height - totalH) * 0.5f;

                RectangleF line1 = new RectangleF(r.Left, top - 1f, r.Width, lineH);
                RectangleF line2 = new RectangleF(r.Left, top + lineH + 1f, r.Width, lineH);

                DrawCenteredOutlinedTextExact(_fRowText, _fRowTextShadow, "NOT", line1);
                DrawCenteredOutlinedTextExact(_fRowText, _fRowTextShadow, "INSTALLED", line2);
                return;
            }

            DrawGlossButton(r, label, enabled, false, false);
        }

        private List<MacroListItem> BuildMacroListItems(List<MacroEntry> allEntries, int[] classStarts)
        {
            var items = new List<MacroListItem>();

            var favEntries = allEntries
                .Where(e => _macroFavorites.Contains(e.Code))
                .ToList();

            bool openGrFavorited = _macroFavorites.Contains("OpenGR_MapSelector");
            bool autoSkillKeybindsFavorited = _macroFavorites.Contains("AutoSkill_Keybindings");
            bool autoLootFavorited = _macroFavorites.Contains("auto_loot_pickup");
            bool inventoryDropFavorited = _macroFavorites.Contains("inventory_drop_feature");

            if (favEntries.Count > 0)
            {
                items.Add(new MacroListItem
                {
                    Kind = MacroListItemKind.Section,
                    SectionTitle = "★  FAVORITES",
                    SectionKey = MacroFavoritesSection
                });
            }

            if (favEntries.Count > 0 && !_collapsedMacroSections.Contains(MacroFavoritesSection))
            {
                foreach (MacroEntry entry in favEntries)
                {
                    items.Add(new MacroListItem
                    {
                        Kind = MacroListItemKind.Entry,
                        Entry = entry,
                        IsFavoriteDisplay = true
                    });

                    if (entry.IsOpenGrMapSelector && _openGrMapsExpanded)
                    {
                        for (int mi = 0; mi < RiftMapGroups.Length; mi += 2)
                        {
                            items.Add(new MacroListItem
                            {
                                Kind = MacroListItemKind.Entry,
                                Entry = new MacroEntry
                                {
                                    Title = RiftMapGroups[mi].Title,
                                    Description = string.Empty,
                                    Code = "OpenGR_MapPair_" + RiftMapGroups[mi].Key,
                                    IsOpenGrMapChild = true,
                                    RiftGroup = RiftMapGroups[mi],
                                    RiftGroupRight = (mi + 1 < RiftMapGroups.Length) ? RiftMapGroups[mi + 1] : null
                                },
                                IsFavoriteDisplay = true,
                                IsCompactOpenGrMapRow = true
                            });
                        }
                    }

                    if (entry.IsAutoSkillKeybindSelector && _autoSkillKeybindsExpanded)
                    {
                        items.Add(new MacroListItem
                        {
                            Kind = MacroListItemKind.Entry,
                            Entry = new MacroEntry
                            {
                                Title = "AutoSkill Keybind Buttons",
                                Description = string.Empty,
                                Code = "AutoSkill_Keybindings_Row",
                                IsAutoSkillKeybindChild = true
                            },
                            IsFavoriteDisplay = true
                        });
                    }

                    if (entry.IsZBarbSelector && _zbarbAutoSnapExpanded)
                    {
                        AddZBarbAutoSnapChildItems(items, true);
                    }

                    if (entry.IsZdhHelperSelector && _zdhHelperExpanded)
                    {
                        AddZdhHelperChildItems(items, true);
                    }
                    if (entry.IsGenMonkSelector && _genMonkExpanded)
                    {
                        AddGenMonkChildItems(items, true);
                    }
                    if (entry.IsImpaleSelector && _impaleExpanded)AddImpaleChildItems(items, true);
                    if (entry.IsMonkDashSelector && _monkDashExpanded) AddMonkDashChildItems(items, true);

                    if (entry.IsAutoLootSelector && _autoLootExpanded)
                    {
                        AddAutoLootChildItems(items, true);
                    }

                    if (entry.IsInventoryDropSelector && _inventoryDropExpanded)
                    {
                        AddInventoryDropChildItems(items, true);
                    }

                    if (entry.IsPestilenceSelector && _pestilenceRgkExpanded)
                    {
                        AddPestilenceChildItems(items, true);
                    }

                    if (entry.IsInariusSelector && _inariusRgkExpanded)
                    {
                        AddInariusChildItems(items, true);
                    }
                }
            }

            for (int si = 0; si < MacroSectionNames.Length; si++)
            {
                int start = classStarts[si];
                int end = si + 1 < classStarts.Length ? classStarts[si + 1] : allEntries.Count;
                string section = MacroSectionNames[si];

                items.Add(new MacroListItem
                {
                    Kind = MacroListItemKind.Section,
                    SectionTitle = section,
                    SectionKey = section
                });

                if (_collapsedMacroSections.Contains(section))
                    continue;

                for (int ei = start; ei < end; ei++)
                {
                    MacroEntry entry = allEntries[ei];

                    if (_macroFavorites.Contains(entry.Code))
                        continue;

                    if (entry.IsOpenGrMapChild && openGrFavorited)
                        continue;

                    if (entry.IsAutoSkillKeybindChild && autoSkillKeybindsFavorited)
                        continue;

                    if (entry.IsAutoLootChild && autoLootFavorited)
                        continue;

                    if (entry.IsInventoryDropChild && inventoryDropFavorited)
                        continue;

                    items.Add(new MacroListItem
                    {
                        Kind = MacroListItemKind.Entry,
                        Entry = entry,
                        IsFavoriteDisplay = false,
                        IsCompactOpenGrMapRow = entry.IsOpenGrMapChild
                    });

                    if (entry.IsZBarbSelector && _zbarbAutoSnapExpanded)
                    {
                        AddZBarbAutoSnapChildItems(items, false);
                    }

                    if (entry.IsZdhHelperSelector && _zdhHelperExpanded)
                    {
                        AddZdhHelperChildItems(items, false);
                    }
                    if (entry.IsGenMonkSelector && _genMonkExpanded)
                    {
                        AddGenMonkChildItems(items, false);
                    }
                    if (entry.IsImpaleSelector && _impaleExpanded)AddImpaleChildItems(items, false);
                    if (entry.IsMonkDashSelector && _monkDashExpanded) AddMonkDashChildItems(items, false);

                    if (entry.IsPestilenceSelector && _pestilenceRgkExpanded)
                    {
                        AddPestilenceChildItems(items, false);
                    }

                    if (entry.IsInariusSelector && _inariusRgkExpanded)
                    {
                        AddInariusChildItems(items, false);
                    }
                }
            }

            return items;
        }



        private IFont _genMonkDisabledFont;
        private sealed class GenMonkMenuOption
        {
            public int Kind; public string Key, Field, Setter, Title, Description;
            public GenMonkMenuOption(int kind,string key,string field,string setter,string title,string description)
            { Kind=kind; Key=key; Field=field; Setter=setter; Title=title; Description=description; }
        }
        private static readonly GenMonkMenuOption[] GenMonkMenuOptions = {
            new GenMonkMenuOption(12,"target_control_key","TargetControlVirtualKey","TrySetTargetControlVirtualKey","Target Control Hotkey","Cycle elite targets in groups or toggle ranged cleanup in solo play."),
            new GenMonkMenuOption(4,"dash_charges","ShowDashChargeIndicator","SetDashChargeIndicator","Dash Charge Icons","Show native Dash charge icons."),
            new GenMonkMenuOption(5,"dash_reserves","ShowDashReserveBars","SetDashReserveBars","Dash Reserve Bars","Estimate extra Dashes funded by Spirit."),
            new GenMonkMenuOption(6,"spirit","ShowDashSpiritCounter","SetDashSpiritCounter","Spirit Indicator","Show current Spirit below the Dash meter."),
            new GenMonkMenuOption(7,"opacity","DashVisualOpacityPercent","SetDashVisualOpacity","Dash Display Opacity","Adjust opacity of all Dash and Spirit visuals."),
            new GenMonkMenuOption(8,"mantra","HealingMantraMode","SetHealingMantraMode","Healing Mantra","Choose Conservative, Balanced or Aggressive shielding."),
            new GenMonkMenuOption(9,"fd_test","FlyingDragonDashTestEnabled","SetFlyingDragonDashTest","Flying Dragon Dash Test","Experimental rapid Dashes before Flying Dragon expires."),
            new GenMonkMenuOption(10,"fd_window","FlyingDragonDashStartBeforeExpiryMs","SetFlyingDragonDashStartBeforeExpiry","Flying Dragon Expiry Window","Begin the test this many milliseconds before expiry."),
            new GenMonkMenuOption(11,"fd_hold","FlyingDragonDashHoldMs","SetFlyingDragonDashHold","Flying Dragon Dash Hold","Maximum rapid-Dash hold duration in milliseconds."),
        };
        private static int GenMonkOptionNumber(IPlugin plugin,string field,int fallback)
        {
            try { return Convert.ToInt32(plugin.GetType().GetField(field).GetValue(plugin),CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }


        private sealed class MonkDashMenuOption
        {
            public readonly string Id, Property, Title, Description;

            public MonkDashMenuOption(string id, string property, string title, string description)
            {
                Id = id;
                Property = property;
                Title = title;
                Description = description;
            }

            public string HelpKey { get { return "help.macro.raiment_dash_" + Id; } }

            public System.Reflection.PropertyInfo Find(IPlugin plugin)
            {
                var property = plugin == null ? null : plugin.GetType().GetProperty(Property);
                var type = Id == "navigation" ? typeof(int) : typeof(bool);
                return property != null && property.CanRead && property.CanWrite && property.PropertyType == type ? property : null;
            }

            public bool Read(IPlugin plugin, System.Reflection.PropertyInfo property)
            {
                object value = property.GetValue(plugin, null);
                return Id == "navigation" ? (int)value == 2 : (bool)value;
            }

            public void Write(IPlugin plugin, System.Reflection.PropertyInfo property, bool value)
            {
                property.SetValue(plugin, Id == "navigation" ? (object)(value ? 2 : 0) : value, null);
            }
        }

        private static readonly MonkDashMenuOption[] MonkDashMenuOptions =
        {
            new MonkDashMenuOption("doors", "OpenTravelDoors", "Break and Open Doors",
                "Break doors with Dash when funded, or use the generator. Click doors and drawbridge controls that need interaction."),
            new MonkDashMenuOption("portals", "UseAimedLevelPortals", "Enter Next Floor",
                "Hold Dash toward a floor portal to approach and click it. Keep holding to resume on the next floor."),
            new MonkDashMenuOption("navigation", "TravelAssistMode", "Navigation Assist",
                "Steer around walls and corners along a verified route. Re-aim at any time.")
        };

        private void ApplyMonkDashMenuSettings()
        {
            if (_monkDashOverrides.Count == 0) return;
            var plugin = FindPluginByTypeName(MonkDashPluginType);
            foreach (var option in MonkDashMenuOptions)
            {
                bool value;
                if (!_monkDashOverrides.TryGetValue(option.Id, out value)) continue;
                var property = option.Find(plugin);
                if (property != null) option.Write(plugin, property, value);
            }
        }

        private void HandleMonkDashOptionAction(string action)
        {
            if (action == "raimentdash:expand")
            {
                _monkDashExpanded = !_monkDashExpanded;
                SaveSettings();
                return;
            }

            var option = MonkDashMenuOptions.FirstOrDefault(o => action == "raimentdash:option:" + o.Id);
            if (option == null) return;
            var plugin = FindPluginByTypeName(MonkDashPluginType);
            var property = option.Find(plugin);
            if (property == null) return;
            bool next = !option.Read(plugin, property);
            option.Write(plugin, property, next);
            _monkDashOverrides[option.Id] = next;
            _status = T(option.HelpKey + ".title", option.Title) + " " + DisplayText(next ? "ON" : "OFF");
            SaveSettings();
        }

        private void AddMonkDashChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            var plugin = FindPluginByTypeName(MonkDashPluginType);
            foreach (var option in MonkDashMenuOptions)
            {
                if (option.Find(plugin) == null) continue;
                items.Add(new MacroListItem
                {
                    Kind = MacroListItemKind.Entry,
                    IsFavoriteDisplay = favoriteDisplay,
                    Entry = new MacroEntry
                    {
                        Code = "raiment_dash_" + option.Id,
                        Title = T(option.HelpKey + ".title", option.Title),
                        Description = option.Description,
                        MacroDescriptionKey = option.HelpKey + ".description",
                        MonkDashOption = option
                    }
                });
            }
        }

        private void DrawMonkDashChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            var option = entry.MonkDashOption;
            var plugin = FindPluginByTypeName(MonkDashPluginType);
            var property = option.Find(plugin);
            bool on = property != null && option.Read(plugin, property);
            var state = new RectangleF(r.Right - 128f, r.Top + 9f, 120f, r.Height - 18f);
            float x = r.Left + 44f;
            float width = Math.Max(40f, state.Left - x - 10f);
            DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                "• " + entry.Title, x, r.Top + 7f, width);
            string[] lines = WrapMeasuredDescription(_fSmall, GetMacroDescriptionDisplay(entry), width, 2);
            for (int i = 0; i < lines.Length; i++)
                DrawOutlinedTextAtRaw(_fSmall, _fSmallShadow, lines[i], x, r.Top + 28f + i * 16f);
            DrawGlossButton(state, on ? "ON" : "OFF", on, false, false);
            if (property != null) RegisterToggleHit("raimentdash:option:" + option.Id, state);
        }

        private void AddGenMonkChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            items.Add(new MacroListItem {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry {
                    Title = T("sanctified.monk.auto_dash", "Auto Dash"),
                    Description = T("sanctified.monk.auto_dash.description", "Refresh Dash buffs while attacking."),
                    Code = "sanctified_monk_auto_dash", IsGenMonkChild = true,
                    GenMonkOptionKind = 1 }, IsFavoriteDisplay = favoriteDisplay });
            items.Add(new MacroListItem {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry {
                    Title = T("sanctified.monk.self_dash", "Self-Dash"),
                    Description = T("sanctified.monk.self_dash.description", "Shift: Dash in place. Off: Dash toward aim. Assist uses its target."),
                    Code = "sanctified_monk_self_dash", IsGenMonkChild = true,
                    GenMonkOptionKind = 2 }, IsFavoriteDisplay = favoriteDisplay });
            IPlugin monk = FindPluginByTypeName("s7o_GenMonk");
            if (monk != null && monk.GetType().GetField("MeleeAssistEnabled") != null)
                items.Add(new MacroListItem {
                    Kind = MacroListItemKind.Entry,
                    Entry = new MacroEntry {
                        Title = T("sanctified.monk.melee_assist", "Melee Target Assist"),
                        Description = T("sanctified.monk.melee_assist.description", "Hold to approach and attack. Prioritizes elites; release to stop."),
                        Code = "sanctified_monk_melee_assist", IsGenMonkChild = true,
                        GenMonkOptionKind = 3 }, IsFavoriteDisplay = favoriteDisplay });
            if(monk!=null)
                foreach(var option in GenMonkMenuOptions)
                    if(monk.GetType().GetField(option.Field)!=null)
                        items.Add(new MacroListItem {Kind=MacroListItemKind.Entry,IsFavoriteDisplay=favoriteDisplay,
                            Entry=new MacroEntry {Title=T("sanctified.monk."+option.Key,option.Title),
                                Description=T("sanctified.monk."+option.Key+".description",option.Description),
                                MacroDescriptionKey="sanctified.monk."+option.Key+".description",
                                Code="sanctified_monk_"+option.Key,IsGenMonkChild=true,GenMonkOptionKind=option.Kind} });
        }

        private void AddImpaleChildItems(List<MacroListItem> items,bool favoriteDisplay)
        {
            var plugin=FindPluginByTypeName("s7o_Impale");
            if(plugin==null)return;
            if(plugin.GetType().GetField("AutoAimBolas")!=null)
                items.Add(new MacroListItem {Kind=MacroListItemKind.Entry,IsFavoriteDisplay=favoriteDisplay,
                    Entry=new MacroEntry {Code="sanctified_impale_auto_aim",IsImpaleAimOption=true,
                        Title=T("sanctified.impale.auto_aim","Auto-aim Bolas"),
                        Description=T("sanctified.impale.auto_aim.description","Aim Bolas at an enemy, then restore the cursor.")} });
            if(plugin.GetType().GetMethod("SetCombatCastInterval")!=null)
                items.Add(new MacroListItem {Kind=MacroListItemKind.Entry,IsFavoriteDisplay=favoriteDisplay,
                    Entry=new MacroEntry {Code="sanctified_impale_cadence",IsImpaleAimOption=true,
                        Title=T("sanctified.spender.interval","Combat Cast Interval"),
                        Description=T("sanctified.spender.interval.description","Combat only. Time between aimed spender casts.")} });
        }

        private void DrawImpaleAimOptionRow(RectangleF r, MacroEntry entry)
        {
            _bRow.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            IPlugin plugin = FindPluginByTypeName("s7o_Impale");
            if(entry.Code=="sanctified_impale_cadence")
            {
                int interval=750;
                try {interval=(int)plugin.GetType().GetField("CombatGeneratorIntervalMs").GetValue(plugin);}catch { }
                var control=new RectangleF(r.Right-224,r.Top+12,216,30);
                DrawVisualStepperWide(control,"",interval.ToString(CultureInfo.InvariantCulture)+" ms",
                    "sanctifiedimpale:cadence:-1","sanctifiedimpale:cadence:+1");
                float textX=r.Left+44, textWidth=Math.Max(40,control.Left-textX-10);
                DrawOutlinedFittedText(_fRowText,_fRowTextShadow,_fSmall,_fSmallShadow,GetMacroTitleDisplay(entry),textX,r.Top+7,textWidth);
                var descriptionLines=WrapMeasuredDescription(_fSmall,GetMacroDescriptionDisplay(entry),textWidth,2);
                for(int i=0;i<descriptionLines.Length;i++)DrawOutlinedTextAtRaw(_fSmall,_fSmallShadow,descriptionLines[i],textX,r.Top+28+i*16);
                return;
            }
            bool on = GetOptionalMacroBool(plugin, "AutoAimBolas", true);
            RectangleF state = new RectangleF(r.Right - 128f, r.Top + 9f, 120f, r.Height - 18f);
            float x = r.Left + 44f;
            float width = Math.Max(40f, state.Left - x - 10f);
            DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                GetMacroTitleDisplay(entry), x, r.Top + 7f, width);
            string[] lines = WrapMeasuredDescription(_fSmall,GetMacroDescriptionDisplay(entry),width,2);
            if (lines.Length > 0) DrawOutlinedTextAtRaw(_fSmall, _fSmallShadow, lines[0], x, r.Top + 28f);
            if (lines.Length > 1) DrawOutlinedTextAtRaw(_fSmall, _fSmallShadow, lines[1], x, r.Top + 44f);
            DrawGlossButton(state, on ? "ON" : "OFF", on, false, false);
            if (plugin != null) RegisterToggleHit("sanctifiedimpale:bolasaim", state);
        }

        private bool GetOptionalMacroBool(IPlugin plugin, string name, bool fallback)
        {
            try { return plugin != null ? (bool)plugin.GetType().GetField(name).GetValue(plugin) : fallback; }
            catch { return fallback; }
        }

        private void DrawGenMonkChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            IPlugin plugin = FindPluginByTypeName("s7o_GenMonk");
            if(entry.GenMonkOptionKind>=4) { DrawGenMonkSettingRow(r,entry,plugin); return; }
            bool autoDash = GetOptionalMacroBool(plugin, "AutoDash", true);
            bool selfDash = GetOptionalMacroBool(plugin, "SelfDash", true);
            bool available = plugin != null && (entry.GenMonkOptionKind != 2 || autoDash);
            bool on = entry.GenMonkOptionKind == 1 ? autoDash : entry.GenMonkOptionKind == 2
                ? selfDash : GetOptionalMacroBool(plugin, "MeleeAssistEnabled", true);
            const float stateW = 120f;
            RectangleF stateR = new RectangleF(r.Right - stateW - 8f, r.Top + 9f, stateW, r.Height - 18f);
            float textX = r.Left + 44f;
            RectangleF hotkeyR = entry.GenMonkOptionKind == 3
                ? new RectangleF(stateR.Left - 112f, stateR.Top, 104f, stateR.Height) : RectangleF.Empty;
            float textW = Math.Max(40f, (hotkeyR != RectangleF.Empty ? hotkeyR.Left : stateR.Left) - textX - 10f);
            DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                "• " + GetMacroTitleDisplay(entry), textX, r.Top + 7f, textW);
            string[] lines = WrapMeasuredDescription(_fSmall,GetMacroDescriptionDisplay(entry),textW,2);
            if (lines.Length > 0) DrawOutlinedTextAtRaw(_fSmall, _fSmallShadow, lines[0], textX, r.Top + 28f);
            if (lines.Length > 1) DrawOutlinedTextAtRaw(_fSmall, _fSmallShadow, lines[1], textX, r.Top + 44f);
            DrawGlossButton(stateR, plugin == null ? "NOT INSTALLED" : !available ? "LOCKED" : on ? "ON" : "OFF",
                available && on, false, false);
            if (available)
                RegisterToggleHit("sanctifiedmonk:option:" + entry.GenMonkOptionKind.ToString(CultureInfo.InvariantCulture), stateR);
            if (hotkeyR != RectangleF.Empty)
            {
                ushort hotkey = 0x20;
                try { hotkey = (ushort)plugin.GetType().GetField("MeleeAssistVirtualKey").GetValue(plugin); }
                catch { }
                DrawGlossButton(hotkeyR, _genMonkMeleeHotkeyCapture ? "PRESS" : AutoSkillVirtualKeyLabel(hotkey),
                    _genMonkMeleeHotkeyCapture, false, true);
                if (available) RegisterToggleHit("sanctifiedmonk:option:hotkey", hotkeyR);
            }
        }

        private void DrawGenMonkSettingRow(RectangleF r,MacroEntry entry,IPlugin plugin)
        {
            var option=GenMonkMenuOptions.FirstOrDefault(o=>o.Kind==entry.GenMonkOptionKind);
            if(option==null)return;
            bool timing=option.Kind==10 || option.Kind==11;
            bool available=plugin!=null && (!timing || GetOptionalMacroBool(plugin,"FlyingDragonDashTestEnabled",false));
            bool stepper=option.Kind==7 || option.Kind==8 || timing;
            var control=new RectangleF(r.Right-(stepper?248f:128f),r.Top+9f,stepper?240f:120f,r.Height-18f);
            float x=r.Left+44f,width=Math.Max(40f,control.Left-x-10f);
            DrawOutlinedFittedText(_fRowText,_fRowTextShadow,_fSmall,_fSmallShadow,"• "+GetMacroTitleDisplay(entry),x,r.Top+7f,width);
            var lines=WrapMeasuredDescription(_fSmall,GetMacroDescriptionDisplay(entry),width,2);
            for(int i=0;i<lines.Length;i++)DrawOutlinedTextAtRaw(_fSmall,_fSmallShadow,lines[i],x,r.Top+28f+i*16f);
            string action="sanctifiedmonk:option:"+option.Kind.ToString(CultureInfo.InvariantCulture);
            if (option.Kind==12)
            {
                ushort key=(ushort)GenMonkOptionNumber(plugin,option.Field,0x11);
                DrawGlossButton(control,_genMonkTargetControlCapture?T("hud.text.press","PRESS"):AutoSkillVirtualKeyLabel(key),
                    _genMonkTargetControlCapture,false,true);
                if (available) RegisterToggleHit(action,control);
                return;
            }
            if(stepper)
            {
                int value=GenMonkOptionNumber(plugin,option.Field,option.Kind==7?100:option.Kind==8?1:option.Kind==10?1500:500);
                string label=option.Kind==8
                    ? T("sanctified.monk.mantra."+new[]{"conservative","balanced","aggressive"}[Math.Max(0,Math.Min(2,value))],new[]{"Conservative","Balanced","Aggressive"}[Math.Max(0,Math.Min(2,value))])
                    : value.ToString(CultureInfo.InvariantCulture)+(option.Kind==7?"%":" ms");
                if(available)DrawToggleStepper(control,label,action+":-1",action+":+1",true,26f,4f);
                else
                {
                    DrawGlossButton(control,"",false,false,true);
                    if(_genMonkDisabledFont==null)_genMonkDisabledFont=Hud.Render.CreateFont("tahoma",9,190,150,150,150,true,false,false);
                    DrawCenteredOutlinedTextExact(_genMonkDisabledFont,_fButtonShadow,"-   "+label+"   +",control);
                    RegisterHoverHelp(action+":+1",control);
                }
            }
            else
            {
                bool on=GetOptionalMacroBool(plugin,option.Field,option.Kind!=9);
                DrawGlossButton(control,on?"ON":"OFF",available&&on,false,available);
                RegisterHoverHelp(action,control);
                if(available)RegisterToggleHit(action,control);
            }
        }

        private void EndGenMonkHotkeyCapture()
        {
            if (!_genMonkMeleeHotkeyCapture && !_genMonkTargetControlCapture) return;
            _genMonkMeleeHotkeyCapture=_genMonkTargetControlCapture=false;
            var monk=FindPluginByTypeName("s7o_GenMonk");
            try { monk?.GetType().GetMethod("SetMeleeAssistCapture")?.Invoke(monk,new object[]{false}); }
            catch { }
        }

        private s7o_WaveOfLightCyclone GetWaveOfLightPlugin()
        {
            return FindPluginByTypeName("s7o_WaveOfLightCyclone") as s7o_WaveOfLightCyclone;
        }

        private string GetWaveOfLightAssistKeyLabel()
        {
            var plugin = GetWaveOfLightPlugin();
            if (plugin == null) return "—";
            if (_waveOfLightAssistKey != Key.Unknown && KeyToWinKeys(_waveOfLightAssistKey) == plugin.AssistKey)
                return CaptureKeyLabel(_waveOfLightAssistKey);
            return plugin.AssistKey.ToString();
        }

        private void ApplyWaveOfLightAssistSettings()
        {
            var plugin = GetWaveOfLightPlugin();
            if (plugin == null) return;
            Keys key = KeyToWinKeys(_waveOfLightAssistKey);
            if (!plugin.CanAssignAssistKey(key) || key == KeyToWinKeys(MenuHotkey)) key = Keys.None;
            plugin.ConfigureAssist(key, _waveOfLightAssistEnabled);
        }

        private void HandleWaveOfLightAssistAction(string action)
        {
            var plugin = GetWaveOfLightPlugin();
            if (plugin == null) return;
            if (action == WaveOfLightAssistHotkey)
            {
                CancelMenuHotkeyCaptures();
                plugin.SetAssistKeyCapture(true);
                _waveOfLightAssistCapture = true;
                _status = T("wol.assist.key_prompt", "Press a Wave of Light assist key. Escape cancels.");
                return;
            }

            _waveOfLightAssistEnabled = !plugin.AssistEnabled;
            plugin.ConfigureAssist(Keys.None, _waveOfLightAssistEnabled);
            SaveSettings();
        }

        private void CaptureWaveOfLightAssistKey(IKeyEvent keyEvent)
        {
            if (IsCaptureCancelKey(keyEvent.Key))
            {
                EndWaveOfLightAssistCapture();
                _status = T("wol.assist.key_cancelled", "Wave of Light hotkey assignment cancelled.");
                return;
            }

            var plugin = GetWaveOfLightPlugin();
            Keys key = KeyToWinKeys(keyEvent.Key);
            if (plugin == null || key == KeyToWinKeys(MenuHotkey) || keyEvent.ControlPressed
                || keyEvent.AltPressed || keyEvent.ShiftPressed || !plugin.CanAssignAssistKey(key))
            {
                _status = T("wol.assist.key_unavailable", "Choose an unassigned key without modifiers.");
                return;
            }

            plugin.ConfigureAssist(key, plugin.AssistEnabled);
            _waveOfLightAssistKey = keyEvent.Key;
            EndWaveOfLightAssistCapture();
            _status = TF("wol.assist.key_set", "Wave of Light assist hotkey set to {0}.", CaptureKeyLabel(_waveOfLightAssistKey));
            SaveSettings();
        }

        private void EndWaveOfLightAssistCapture()
        {
            if (!_waveOfLightAssistCapture) return;
            _waveOfLightAssistCapture = false;
            GetWaveOfLightPlugin()?.SetAssistKeyCapture(false);
        }

        private void CancelMenuHotkeyCaptures()
        {
            EndWaveOfLightAssistCapture();
            EndZoomAwareKeyCapture();
            EndGenMonkHotkeyCapture();
            _capturingHotkey=false;_capturingHudHotkeyIdx=-1;
            _ttsCustomMessageHotkeyCaptureIndex=-1;_autoSkillKeybindCaptureSlot=-1;
            _zbarbAutoSnapHotkeyCapture=_autoLootPauseHotkeyCapture=false;
            _playerCoeHotkeyCapture=_playerCoeElementHotkeyCapture=_playerBuffsHotkeyCapture=false;
            _partyInspectorHotkeyCapture=_tipsPlayerMarkerHotkeyCapture=_minimapHotkeyCapture=false;
            _pestilenceRgkJuggerHotkeyCapture=_pestilenceRgkOculusHotkeyCapture=_inariusRgkJuggerHotkeyCapture=false;
            ClearAnySnapHotkeyCapture();
        }

        private void BeginGenMonkHotkeyCapture(IPlugin plugin,bool targetControl)
        {
            if (targetControl && plugin.GetType().GetMethod("TrySetTargetControlVirtualKey")==null) return;
            var capture=plugin.GetType().GetMethod("SetMeleeAssistCapture");
            if (capture==null) return;
            CancelMenuHotkeyCaptures();
            capture.Invoke(plugin,new object[]{true});
            _genMonkTargetControlCapture=targetControl;
            _genMonkMeleeHotkeyCapture=!targetControl;
            string title=targetControl ? T("sanctified.monk.target_control_key","Target Control Hotkey")
                : T("sanctified.monk.melee_assist","Melee Target Assist");
            _status=string.Format(CultureInfo.CurrentCulture,T("hud.pattern.press_key_for_arg0_esc_to_cancel",
                "Press a key for {0}. Escape cancels."),title);
        }

        private void HandleGenMonkOptionAction(string action)
        {
            if (string.Equals(action, "sanctifiedmonk:expand", StringComparison.OrdinalIgnoreCase))
            {
                _genMonkExpanded = !_genMonkExpanded;
                _status = _genMonkExpanded ? "MONK OPTIONS: EXPANDED" : "MONK OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }
            IPlugin plugin = FindPluginByTypeName("s7o_GenMonk");
            if (plugin == null) return;
            bool autoDash = GetOptionalMacroBool(plugin, "AutoDash", true);
            string[] parts=action.Split(':'); int kind;
            if(parts.Length>=3 && int.TryParse(parts[2],out kind) && kind>=4)
            {
                var option=GenMonkMenuOptions.FirstOrDefault(o=>o.Kind==kind);
                if(option==null || ((kind==10 || kind==11) && !GetOptionalMacroBool(plugin,"FlyingDragonDashTestEnabled",false)))return;
                try
                {
                    if (kind==12) { BeginGenMonkHotkeyCapture(plugin,true); return; }
                    bool stepper=kind==7 || kind==8 || kind==10 || kind==11;
                    if(stepper)
                    {
                        int direction;
                        if(parts.Length!=4 || !int.TryParse(parts[3],out direction) || Math.Abs((long)direction)!=1)return;
                        int current=GenMonkOptionNumber(plugin,option.Field,kind==7?100:kind==8?1:kind==10?1500:500);
                        plugin.GetType().GetMethod(option.Setter).Invoke(plugin,new object[]{current+direction*(kind==7?5:kind==8?1:100)});
                    }
                    else if(parts.Length==3)
                        plugin.GetType().GetMethod(option.Setter).Invoke(plugin,new object[]{!GetOptionalMacroBool(plugin,option.Field,kind!=9)});
                }
                catch { }
                return;
            }
            try
            {
                if (string.Equals(action, "sanctifiedmonk:option:hotkey", StringComparison.OrdinalIgnoreCase))
                {
                    BeginGenMonkHotkeyCapture(plugin,false);
                    return;
                }
                if (string.Equals(action, "sanctifiedmonk:option:1", StringComparison.OrdinalIgnoreCase))
                    plugin.GetType().GetMethod("SetAutoDash").Invoke(plugin, new object[] { !autoDash });
                else if (autoDash && string.Equals(action, "sanctifiedmonk:option:2", StringComparison.OrdinalIgnoreCase))
                    plugin.GetType().GetMethod("SetSelfDash").Invoke(plugin,
                        new object[] { !GetOptionalMacroBool(plugin, "SelfDash", true) });
                else if (string.Equals(action, "sanctifiedmonk:option:3", StringComparison.OrdinalIgnoreCase))
                    plugin.GetType().GetMethod("SetMeleeAssistEnabled").Invoke(plugin,
                        new object[] { !GetOptionalMacroBool(plugin, "MeleeAssistEnabled", true) });
            }
            catch { }
        }

        private void AddZdhHelperChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            AddZdhHelperChildItem(items, favoriteDisplay, T("zdh.menu.auto_entangle", "Auto Entangle"),
                T("zdh.menu.auto_entangle.description", "Briefly stop Strafe, apply Entangling Shot to engaged elites missing Odyssey damage, then restore movement aim."), 1);
            AddZdhHelperChildItem(items, favoriteDisplay, T("zdh.menu.auto_multishot", "Auto Multishot"),
                T("zdh.menu.auto_multishot.description", "Apply Wind Chill and Iceblink to engaged elites, with verified refreshes instead of continuous spam."), 2);
            AddZdhHelperChildItem(items, favoriteDisplay, T("zdh.menu.auto_mfd", "Auto Valley of Death"),
                T("zdh.menu.auto_mfd.description", "Place Valley of Death for weighted elite coverage and replace it only when coverage meaningfully improves."), 3);
            AddZdhHelperChildItem(items, favoriteDisplay, T("zdh.menu.auto_sentry", "Auto Guardian Sentry"),
                T("zdh.menu.auto_sentry.description", "Build a spaced Guardian Turret field around a stable elite fight and protect uncovered DPS players."), 4);
            AddZdhHelperChildItem(items, favoriteDisplay, "RG — " + T("hud.text.automation", "Automation"),
                T("zdh.menu.auto_entangle", "Auto Entangle") + " / " +
                T("zdh.menu.auto_multishot", "Auto Multishot") + " / " +
                T("zdh.menu.auto_mfd", "Auto Valley of Death") + " / " +
                T("zdh.menu.auto_sentry", "Auto Guardian Sentry"), 7);
            AddZdhHelperChildItem(items, favoriteDisplay, T("zdh.menu.labels", "Elite Labels"),
                T("zdh.menu.labels.description", "Show compact IB, DMG, and MFD status below eligible elite health bars."), 5);
            AddZdhHelperChildItem(items, favoriteDisplay, T("zdh.menu.uptime", "Uptime Stats"),
                T("zdh.menu.uptime.description", "Track debuff uptime only while eligible elites are actively being fought."), 6);
        }

        private void AddZdhHelperChildItem(List<MacroListItem> items, bool favoriteDisplay, string title, string description, int kind)
        {
            items.Add(new MacroListItem
            {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry
                {
                    Title = title,
                    Description = description,
                    Code = "zdh_helper_option_" + kind.ToString(CultureInfo.InvariantCulture),
                    IsZdhHelperChild = true,
                    ZdhHelperOptionKind = kind
                },
                IsFavoriteDisplay = favoriteDisplay
            });
        }

        private void DrawZdhHelperChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            bool installed = FindPluginByTypeName("s7o_ZDH_Helper") != null;
            s7o_ZDH_HelperState.EnsureLoaded();
            bool on = GetZdhHelperOptionEnabled(entry.ZdhHelperOptionKind);
            const float stateW = 120f;
            RectangleF stateR = new RectangleF(r.Right - stateW - 8f, r.Top + 9f, stateW, r.Height - 18f);
            float textX = r.Left + 44f;
            float textW = Math.Max(40f, stateR.Left - textX - 10f);
            DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                "• " + GetMacroTitleDisplay(entry), textX, r.Top + 7f, textW);
            string[] lines = WrapTextApprox(GetMacroDescriptionDisplay(entry),
                ApproxCharsForToggleDescription(textW), 2);
            if (lines.Length > 0)
                DrawOutlinedTextAtRaw(_fSmall, _fSmallShadow, lines[0], textX, r.Top + 28f);
            if (lines.Length > 1)
                DrawOutlinedTextAtRaw(_fSmall, _fSmallShadow, lines[1], textX, r.Top + 44f);
            DrawGlossButton(stateR, installed ? (on ? "ON" : "OFF") : "NOT INSTALLED", installed && on, false, false);
            if (installed)
                RegisterToggleHit("zdh:option:" + entry.ZdhHelperOptionKind.ToString(CultureInfo.InvariantCulture), stateR);
        }

        private bool GetZdhHelperOptionEnabled(int kind)
        {
            switch (kind)
            {
                case 1: return s7o_ZDH_HelperState.AutoEntangle;
                case 2: return s7o_ZDH_HelperState.AutoMultishot;
                case 3: return s7o_ZDH_HelperState.AutoMarkedForDeath;
                case 4: return s7o_ZDH_HelperState.AutoSentry;
                case 5: return s7o_ZDH_HelperState.ShowEliteDebuffs;
                case 6: return s7o_ZDH_HelperState.TrackUptime;
                case 7: return s7o_ZDH_HelperState.BossAssist;
                default: return false;
            }
        }

        private void HandleZdhHelperOptionAction(string action)
        {
            s7o_ZDH_HelperState.EnsureLoaded();
            int now = Environment.TickCount;
            if (string.Equals(action, "zdh:expand", StringComparison.OrdinalIgnoreCase))
            {
                _zdhHelperExpanded = !_zdhHelperExpanded;
                _macroToggleFlashTicks["zdh_helper_plugin"] = now;
                _status = _zdhHelperExpanded ? "ZDH HELPER OPTIONS: EXPANDED" : "ZDH HELPER OPTIONS: COLLAPSED";
                SaveSettings();
                return;
            }
            if (string.Equals(action, "zdh:toggle", StringComparison.OrdinalIgnoreCase))
            {
                s7o_ZDH_HelperState.Enabled = !s7o_ZDH_HelperState.Enabled;
                _macroToggleFlashTicks["zdh_helper_plugin"] = now;
                _status = "ZDH HELPER: " + (s7o_ZDH_HelperState.Enabled ? "ON" : "OFF");
                s7o_ZDH_HelperState.Save();
                return;
            }
            const string prefix = "zdh:option:";
            if (!action.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
            int kind;
            if (!int.TryParse(action.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out kind)) return;
            switch (kind)
            {
                case 1: s7o_ZDH_HelperState.AutoEntangle = !s7o_ZDH_HelperState.AutoEntangle; break;
                case 2: s7o_ZDH_HelperState.AutoMultishot = !s7o_ZDH_HelperState.AutoMultishot; break;
                case 3: s7o_ZDH_HelperState.AutoMarkedForDeath = !s7o_ZDH_HelperState.AutoMarkedForDeath; break;
                case 4: s7o_ZDH_HelperState.AutoSentry = !s7o_ZDH_HelperState.AutoSentry; break;
                case 5: s7o_ZDH_HelperState.ShowEliteDebuffs = !s7o_ZDH_HelperState.ShowEliteDebuffs; break;
                case 6: s7o_ZDH_HelperState.TrackUptime = !s7o_ZDH_HelperState.TrackUptime; break;
                case 7: s7o_ZDH_HelperState.BossAssist = !s7o_ZDH_HelperState.BossAssist; break;
                default: return;
            }
            _macroToggleFlashTicks["zdh_helper_plugin"] = now;
            _status = "ZDH HELPER OPTION: " + (GetZdhHelperOptionEnabled(kind) ? "ON" : "OFF");
            s7o_ZDH_HelperState.Save();
        }

        private void AddZBarbAutoSnapChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            items.Add(new MacroListItem
            {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry
                {
                    Title = "Aim cone",
                    Description = "Adjust allowed spear drift from your cursor aim.",
                    Code = "zbarb_autosnap_cone",
                    IsZBarbChild = true,
                    ZBarbOptionKind = 1
                },
                IsFavoriteDisplay = favoriteDisplay
            });
        }


        private void AddAutoLootChildEntries(List<MacroEntry> entries)
        {
            AddAutoLootChildEntry(entries, "Pause Hotkey", "Click the key button to change the temporary Auto Loot pause/resume hotkey. Click the status dot or press the hotkey to pause/resume.", "auto_loot_pause", 0);
            AddAutoLootChildEntry(entries, "Normal Radius", "Idle pickup radius. Movement remains capped at 5 yards.", "auto_loot_normal_radius", 11);
            AddAutoLootChildEntry(entries, "Event Chests & Boss Radius", "Pickup radius after Rift Guardians and special event chests.", "auto_loot_event_radius", 12);
            AddAutoLootChildEntry(entries, "Talk to Urshi", "After post-rift loot cleanup, talk to Urshi so Auto Gem Upgrade can start.", "auto_loot_urshi", 10);
            AddAutoLootChildEntry(entries, "Primals", "Pick up primal ancient legendary/set items.", "auto_loot_primals", 1);
            AddAutoLootChildEntry(entries, "Ancients", "Pick up ancient legendary/set items.", "auto_loot_ancients", 2);
            AddAutoLootChildEntry(entries, "Legendaries", "Pick up normal legendary/set items and legendary potions.", "auto_loot_legendaries", 3);
            AddAutoLootChildEntry(entries, "Gems", "Pick up normal and legendary gems.", "auto_loot_gems", 4);
            AddAutoLootChildEntry(entries, "Gifts", "Pick up Ramaladni's Gifts.", "auto_loot_gifts", 5);
            AddAutoLootChildEntry(entries, "Screams", "Pick up Petrified Screams.", "auto_loot_screams", 6);
            AddAutoLootChildEntry(entries, "Materials", "Pick up crafting materials except Death's Breaths.", "auto_loot_materials", 8);
            AddAutoLootChildEntry(entries, "Death's Breath", "Pick up Death's Breaths separately from materials.", "auto_loot_deaths_breath", 9);
            AddAutoLootChildEntry(entries, "Trash Items", "Pick up rare, magic, and normal items.", "auto_loot_trash", 7);
        }

        private void AddAutoLootChildEntry(List<MacroEntry> entries, string title, string description, string code, int kind)
        {
            entries.Add(new MacroEntry
            {
                Title = title,
                Description = description,
                Code = code,
                IsAutoLootChild = true,
                AutoLootOptionKind = kind
            });
        }

        private void AddAutoLootChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            AddAutoLootChildItem(items, favoriteDisplay, "Pause Hotkey", "Click the key button to change the temporary Auto Loot pause/resume hotkey. Click the status dot or press the hotkey to pause/resume.", "auto_loot_pause", 0);
            AddAutoLootChildItem(items, favoriteDisplay, "Normal Radius", "Idle pickup radius. Movement remains capped at 5 yards.", "auto_loot_normal_radius", 11);
            AddAutoLootChildItem(items, favoriteDisplay, "Event Chests & Boss Radius", "Pickup radius after Rift Guardians and special event chests.", "auto_loot_event_radius", 12);
            AddAutoLootChildItem(items, favoriteDisplay, "Talk to Urshi", "After post-rift loot cleanup, talk to Urshi so Auto Gem Upgrade can start.", "auto_loot_urshi", 10);
            AddAutoLootChildItem(items, favoriteDisplay, "Primals", "Pick up primal ancient legendary/set items.", "auto_loot_primals", 1);
            AddAutoLootChildItem(items, favoriteDisplay, "Ancients", "Pick up ancient legendary/set items.", "auto_loot_ancients", 2);
            AddAutoLootChildItem(items, favoriteDisplay, "Legendaries", "Pick up normal legendary/set items and legendary potions.", "auto_loot_legendaries", 3);
            AddAutoLootChildItem(items, favoriteDisplay, "Gems", "Pick up normal and legendary gems.", "auto_loot_gems", 4);
            AddAutoLootChildItem(items, favoriteDisplay, "Gifts", "Pick up Ramaladni's Gifts.", "auto_loot_gifts", 5);
            AddAutoLootChildItem(items, favoriteDisplay, "Screams", "Pick up Petrified Screams.", "auto_loot_screams", 6);
            AddAutoLootChildItem(items, favoriteDisplay, "Materials", "Pick up crafting materials except Death's Breaths.", "auto_loot_materials", 8);
            AddAutoLootChildItem(items, favoriteDisplay, "Death's Breath", "Pick up Death's Breaths separately from materials.", "auto_loot_deaths_breath", 9);
            AddAutoLootChildItem(items, favoriteDisplay, "Trash Items", "Pick up rare, magic, and normal items.", "auto_loot_trash", 7);
        }

        private void AddAutoLootChildItem(List<MacroListItem> items, bool favoriteDisplay, string title, string description, string code, int kind)
        {
            items.Add(new MacroListItem
            {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry
                {
                    Title = title,
                    Description = description,
                    Code = code,
                    IsAutoLootChild = true,
                    AutoLootOptionKind = kind
                },
                IsFavoriteDisplay = favoriteDisplay
            });
        }

        private void AddInventoryDropChildEntries(List<MacroEntry> entries)
        {
            AddInventoryDropChildEntry(entries, "Unbound legendaries", "Shift+F3: drop unbound legendary/set items, including ancient and primal items.", "inventory_drop_nonbound_legendary", 2);
            AddInventoryDropChildEntry(entries, "Trash", "Drop rare, magic, normal, superior, and inferior items.", "inventory_drop_trash", 3);
            AddInventoryDropChildEntry(entries, "Gifts", "Drop Ramaladni's Gifts.", "inventory_drop_gifts", 4);
            AddInventoryDropChildEntry(entries, "Screams", "Drop Petrified Screams.", "inventory_drop_screams", 5);
            AddInventoryDropChildEntry(entries, "Gems", "Drop normal gems, not legendary gems.", "inventory_drop_gems", 6);
        }

        private void AddInventoryDropChildEntry(List<MacroEntry> entries, string title, string description, string code, int kind)
        {
            entries.Add(new MacroEntry
            {
                Title = title,
                Description = description,
                Code = code,
                IsInventoryDropChild = true,
                InventoryDropOptionKind = kind
            });
        }

        private void AddInventoryDropChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            AddInventoryDropChildItem(items, favoriteDisplay, "Unbound legendaries", "Shift+F3: drop unbound legendary/set items, including ancient and primal items.", "inventory_drop_nonbound_legendary", 2);
            AddInventoryDropChildItem(items, favoriteDisplay, "Trash", "Drop rare, magic, normal, superior, and inferior items.", "inventory_drop_trash", 3);
            AddInventoryDropChildItem(items, favoriteDisplay, "Gifts", "Drop Ramaladni's Gifts.", "inventory_drop_gifts", 4);
            AddInventoryDropChildItem(items, favoriteDisplay, "Screams", "Drop Petrified Screams.", "inventory_drop_screams", 5);
            AddInventoryDropChildItem(items, favoriteDisplay, "Gems", "Drop normal gems, not legendary gems.", "inventory_drop_gems", 6);
        }

        private void AddInventoryDropChildItem(List<MacroListItem> items, bool favoriteDisplay, string title, string description, string code, int kind)
        {
            items.Add(new MacroListItem
            {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry
                {
                    Title = title,
                    Description = description,
                    Code = code,
                    IsInventoryDropChild = true,
                    InventoryDropOptionKind = kind
                },
                IsFavoriteDisplay = favoriteDisplay
            });
        }

        private void AddPestilenceChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            AddPestilenceChildItem(items, favoriteDisplay, "AutoSnap", T("help.macro.pestilence_rgk_autosnap.short", "Aim at priority targets. Required for Auto Assist."), "pestilence_rgk_autosnap", 15);
            AddPestilenceChildItem(items, favoriteDisplay, "AutoSiphon", T("help.macro.pestilence_rgk_autosiphon.short", "Channel Siphon Blood to maintain Power Shift."), "pestilence_rgk_autosiphon", 1);
            AddPestilenceChildItem(items, favoriteDisplay, T("help.macro.pestilence_rgk_weave.title", "Funerary Pick weaving"), T("help.macro.pestilence_rgk_weave.short", "Alternate Lance and Siphon when needed."), "pestilence_rgk_weave", 21);
            AddPestilenceChildItem(items, favoriteDisplay, "Normal stacks", "Power Shift target without Power pylon.", "pestilence_rgk_normal_stacks", 2);
            AddPestilenceChildItem(items, favoriteDisplay, "Power stacks", "Power Shift target while Power pylon is active.", "pestilence_rgk_power_stacks", 3);
            AddPestilenceChildItem(items, favoriteDisplay, "Late refresh assist", "Allow late refresh pulses when AutoSiphon is off.", "pestilence_rgk_late_refresh", 4);
            AddPestilenceChildItem(items, favoriteDisplay, "Debuffed elite priority", "Prefer Siphon-debuffed elites inside the same priority bucket.", "pestilence_rgk_debuff_priority", 5);
            AddPestilenceChildItem(items, favoriteDisplay, "Trash fallback", "Target close trash/high-value trash only after elite leaders are gone.", "pestilence_rgk_trash_fallback", 7);
            AddPestilenceChildItem(items, favoriteDisplay, "Target range", "Target selection range in yards.", "pestilence_rgk_target_range", 8);
            AddPestilenceChildItem(items, favoriteDisplay, "Cursor restore", "Restore cursor after short Pestilence target-assist holds.", "pestilence_rgk_cursor_restore", 9);
            AddPestilenceChildItem(items, favoriteDisplay, "Juggernaut / Elite cycling", "Hotkey locks/cycles elites by lowest HP first; orange 10y Juggernaut ring, green 5y elite ring.", "pestilence_rgk_jugger_lock", 10);
            AddPestilenceChildItem(items, favoriteDisplay, "Elite cycle hotkey", "Click to change the Juggernaut / Elite cycling hotkey.", "pestilence_rgk_jugger_hotkey", 11);
            AddPestilenceChildItem(items, favoriteDisplay, T("help.macro.pestilence_rgk_auto_assist.title", "Auto Assist"), T("help.macro.pestilence_rgk_auto_assist.short", "Hold the assist key to fight and dodge."), "pestilence_rgk_auto_assist", 22);
            AddPestilenceChildItem(items, favoriteDisplay, T("help.macro.pestilence_rgk_oculus_hotkey.title", "Auto Assist hotkey"), T("help.macro.pestilence_rgk_oculus_hotkey.short", "Set the assist key. Default is Space."), "pestilence_rgk_oculus_hotkey", 20);
            AddPestilenceChildItem(items, favoriteDisplay, T("help.macro.pestilence_rgk_travel.title", "Blood Rush travel"), T("help.macro.pestilence_rgk_travel.short", "Hold Blood Rush to use doors and portals."), "pestilence_rgk_travel", 23);
            AddPestilenceChildItem(items, favoriteDisplay, "RG AutoSnap/Siphon", "Boss assist obeys AutoSnap and AutoSiphon toggles independently.", "pestilence_rgk_rg_assist", 12);
            AddPestilenceChildItem(items, favoriteDisplay, "Target line / reticle", "Draw a red target line and pulsing reticle dot while engaged.", "pestilence_rgk_target_line", 13);
            AddPestilenceChildItem(items, favoriteDisplay, "Zei's 50 Yard Circle", "Draw a 50 yard Zei range reference around your hero.", "pestilence_rgk_zei_circle", 16);
            if (_pestilenceRgkZeiExpanded)
                AddPestilenceChildItem(items, favoriteDisplay, "Zei style", "Adjust Zei circle color, tone, and line thickness.", "pestilence_rgk_zei_style", 17);
        }

        private void AddPestilenceChildItem(List<MacroListItem> items, bool favoriteDisplay, string title, string description, string code, int kind)
        {
            items.Add(new MacroListItem
            {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry
                {
                    Title = title,
                    Description = description,
                    Code = code,
                    IsPestilenceChild = true,
                    PestilenceOptionKind = kind
                },
                IsFavoriteDisplay = favoriteDisplay
            });
        }



                private void DrawOpenGrMapChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float gap = 10f;
            float colW = (r.Width - gap) * 0.5f;

            DrawOpenGrMapCell(
                new RectangleF(r.Left, r.Top, colW, r.Height),
                entry.RiftGroup);

            if (entry.RiftGroupRight != null)
            {
                DrawOpenGrMapCell(
                    new RectangleF(r.Left + colW + gap, r.Top, colW, r.Height),
                    entry.RiftGroupRight);
            }
        }

        private void DrawOpenGrMapCell(RectangleF cell, RiftMapGroup group)
        {
            if (group == null)
                return;

            bool enabled = RiftMapGroupEnabled(group);

            float checkSize = 11f;
            RectangleF check = new RectangleF(
                cell.Left + 8f,
                cell.Top + (cell.Height - checkSize) * 0.5f,
                checkSize,
                checkSize);

            DrawSquareCheck(check, enabled);

            float textX = check.Right + 7f;
            float textW = cell.Right - textX - 6f;

            DrawOutlinedFittedText(
                _fRowText,
                _fRowTextShadow,
                _fSmall,
                _fSmallShadow,
                group.Title ?? string.Empty,
                textX,
                cell.Top + (cell.Height - 12f) * 0.5f,
                textW);

            RegisterToggleHit(
                "riftmap:" + group.Key,
                new RectangleF(cell.Left, cell.Top, cell.Width, cell.Height));
        }


        private void DrawAutoSkillKeybindChildRow(RectangleF r, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float pad = 8f;
            float gap = 6f;
            int count = _autoSkillBindActions == null ? 0 : _autoSkillBindActions.Length;
            if (count <= 0)
                return;

            float cellW = Math.Max(36f, (r.Width - pad * 2f - gap * (count - 1)) / count);
            float x = r.Left + pad;

            for (int i = 0; i < count; i++)
            {
                RectangleF labelR = new RectangleF(x, r.Top + 5f, cellW, 14f);
                RectangleF btnR = new RectangleF(x, r.Top + 24f, cellW, 25f);

                DrawCenteredOutlinedTextExact(_fRowText, _fRowTextShadow, _autoSkillBindSlotLabels[i], labelR);

                bool fixedMouse = _autoSkillBindActions[i] == ActionKey.LeftSkill || _autoSkillBindActions[i] == ActionKey.RightSkill;
                bool capturing = _autoSkillKeybindCaptureSlot == i;
                string label = capturing ? "..." : GetAutoSkillKeybindButtonLabel(i);

                DrawGlossButton(btnR, label, capturing, false, true);

                if (!fixedMouse)
                    RegisterToggleHit("autoskill:keybind:" + i.ToString(CultureInfo.InvariantCulture), btnR);

                x += cellW + gap;
            }
        }


        private void DrawZBarbAutoSnapChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            bool installed = GetZBarbAutoSnapPlugin() != null;
            float pad = 44f;
            float stepW = 128f;
            float resetW = 58f;
            float gap = 8f;
            float previewW = Math.Max(150f, r.Width - pad - stepW - resetW - gap * 4f - 16f);

            RectangleF previewR = new RectangleF(r.Left + pad, r.Top + 5f, previewW, r.Height - 10f);
            float buttonY = r.Top + (r.Height - 30f) * 0.5f;
            RectangleF stepR = new RectangleF(previewR.Right + gap, buttonY, stepW, 30f);
            RectangleF resetR = new RectangleF(stepR.Right + gap, buttonY, resetW, 30f);

            DrawZBarbConePreview(previewR, installed);

            DrawVisualStepperWide(
                stepR,
                "Cone",
                _zbarbAutoSnapConeDegrees.ToString(CultureInfo.InvariantCulture) + "°",
                "zbarb:cone:-1",
                "zbarb:cone:+1");

            DrawGlossButton(resetR, "RESET", false, false, installed);
            if (installed)
                RegisterToggleHit("zbarb:cone:reset", resetR);
        }

        private void DrawZBarbConePreview(RectangleF r, bool installed)
        {
            if (_bPreviewBlack != null)
                _bPreviewBlack.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            if (_bPreviewBorder != null)
                _bPreviewBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float angle = ClampZBarbAutoSnapCone(_zbarbAutoSnapConeDegrees);
            float t = (angle - ZBarbAutoSnapConeMin) / (float)Math.Max(1, ZBarbAutoSnapConeMax - ZBarbAutoSnapConeMin);
            float originX = r.Right - 12f;
            float centerY = r.Top + r.Height * 0.5f;
            float farX = r.Left + 12f;
            float halfH = Math.Max(4f, (r.Height * 0.10f) + (r.Height * 0.34f * t));
            float maxHalfH = Math.Max(4f, r.Height * 0.5f - 6f);
            if (halfH > maxHalfH)
                halfH = maxHalfH;

            IBrush coneEdge = installed ? _bPrevBlueDash : _bPrevGrey;
            IBrush coneInner = _bPreviewBorder ?? _bPrevGrey;
            IBrush center = installed ? _bPrevGreenDash : _bPrevGrey;
            IBrush dot = installed ? _bPrevYellow : _bPrevGrey;

            if (coneInner != null)
            {
                for (int i = -5; i <= 5; i++)
                {
                    if (i == 0 || i == -5 || i == 5) continue;
                    float yy = centerY + halfH * (i / 5.0f);
                    coneInner.DrawLine(originX, centerY, farX, yy);
                }
            }

            if (coneEdge != null)
            {
                coneEdge.DrawLine(originX, centerY, farX, centerY - halfH);
                coneEdge.DrawLine(originX, centerY, farX, centerY + halfH);
            }

            if (center != null)
                center.DrawLine(originX, centerY, farX, centerY);

            float targetX = originX + (farX - originX) * 0.94f;
            if (dot != null)
            {
                if (installed && _bPrevRedDash != null)
                    _bPrevRedDash.DrawEllipse(targetX, centerY, 7.0f, 7.0f);
                dot.DrawEllipse(targetX, centerY, 5.4f, 5.4f);
                if (_bPreviewBlack != null)
                    _bPreviewBlack.DrawEllipse(targetX, centerY, 3.2f, 3.2f);
                dot.DrawEllipse(targetX, centerY, 2.6f, 2.6f);
            }

            string label = angle <= 16f ? "precision" : (angle >= 36f ? "aggressive" : "balanced");
            DrawOutlinedTextAt(_fSmall, _fSmallShadow, label, r.Right - 72f, r.Bottom - 15f);
        }


        private void DrawAutoLootChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            bool installed = GetAutoLootPlugin() != null;
            int kind = entry.AutoLootOptionKind;
            float pad = 44f;
            float textX = r.Left + pad;

            if (kind == 11 || kind == 12)
            {
                float stepW = 120f;
                RectangleF stepR = new RectangleF(r.Right - stepW - 8f, r.Top + 4f, stepW, r.Height - 8f);
                float rangeTextW = Math.Max(40f, stepR.Left - textX - 10f);

                DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                    "• " + GetMacroTitleDisplay(entry), textX, r.Top + 10f, rangeTextW);

                string value = (kind == 11 ? _autoLootNormalRangeYards : _autoLootEventRangeYards)
                    .ToString(CultureInfo.InvariantCulture) + "y";
                string key = kind == 11 ? "normal" : "event";
                DrawAutoLootRangeStepper(stepR, value,
                    "autoloot:range:" + key + ":-1",
                    "autoloot:range:" + key + ":+1",
                    installed);
                return;
            }

            string label = GetAutoLootOptionLabel(kind, installed);
            bool on = GetAutoLootOptionEnabled(kind);
            float stateW = 120f;
            RectangleF stateR = new RectangleF(r.Right - stateW - 8f, r.Top + 5f, stateW, r.Height - 10f);
            float textW = Math.Max(40f, stateR.Left - textX - 10f);

            DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                "• " + GetMacroTitleDisplay(entry), textX, r.Top + 10f, textW);
            DrawGlossButton(stateR, label, on, false, kind == 0);

            if (installed)
            {
                if (kind == 0)
                    RegisterToggleHit("autoloot:hotkey", stateR);
                else
                    RegisterToggleHit("autoloot:option:" + kind.ToString(CultureInfo.InvariantCulture), stateR);
            }
        }

        private void DrawAutoLootRangeStepper(RectangleF r, string valueText, string minusAction, string plusAction, bool installed)
        {
            DrawToggleStepper(r, installed ? valueText : "NOT INSTALLED", minusAction, plusAction, installed, 26f, 5f);
        }

        private void DrawInventoryDropChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            bool installed = GetInventoryPlugin() != null;
            string label = GetInventoryDropOptionLabel(entry.InventoryDropOptionKind, installed);
            bool on = GetInventoryDropOptionEnabled(entry.InventoryDropOptionKind);

            float pad = 44f;
            float stateW = 120f;
            RectangleF stateR = new RectangleF(r.Right - stateW - 8f, r.Top + 5f, stateW, r.Height - 10f);
            float textX = r.Left + pad;
            float textW = Math.Max(40f, stateR.Left - textX - 10f);

            DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                "• " + GetMacroTitleDisplay(entry), textX, r.Top + 10f, textW);
            DrawGlossButton(stateR, label, on, false, false);

            if (installed)
                RegisterToggleHit("inventorydrop:option:" + entry.InventoryDropOptionKind.ToString(CultureInfo.InvariantCulture), stateR);
        }

        private void AddInariusChildItems(List<MacroListItem> items, bool favoriteDisplay)
        {
            AddInariusChildItem(items, favoriteDisplay, "AutoSnap", "Move cursor to the selected in-range target, or red guide target when no ring target exists.", "inarius_rgk_autosnap", 15);
            AddInariusChildItem(items, favoriteDisplay, "AutoSiphon", "Pulse Siphon Blood while Corpse Lance is held.", "inarius_rgk_autosiphon", 1);
            AddInariusChildItem(items, favoriteDisplay, "Normal stacks", "Power Shift target without Power pylon.", "inarius_rgk_normal_stacks", 2);
            AddInariusChildItem(items, favoriteDisplay, "Power stacks", "Power Shift target while Power pylon is active.", "inarius_rgk_power_stacks", 3);
            AddInariusChildItem(items, favoriteDisplay, "Late refresh assist", "Allow late refresh pulses when AutoSiphon is off.", "inarius_rgk_late_refresh", 4);
            AddInariusChildItem(items, favoriteDisplay, "Debuffed elite priority", "Prefer Siphon-debuffed elites inside the same close-range priority bucket.", "inarius_rgk_debuff_priority", 5);
            AddInariusChildItem(items, favoriteDisplay, "Aggressive scan", "Use faster target hover probing for awkward elite hitboxes.", "inarius_rgk_aggressive_scan", 6);
            AddInariusChildItem(items, favoriteDisplay, "Trash fallback", "Target close trash/high-value trash only after elite leaders are gone.", "inarius_rgk_trash_fallback", 7);
            AddInariusChildItem(items, favoriteDisplay, "Cursor restore", "Restore cursor after short Inarius target-assist holds.", "inarius_rgk_cursor_restore", 9);
            AddInariusChildItem(items, favoriteDisplay, "Range indicator", "Show the Inarius green/orange/red range ring while engaged.", "inarius_rgk_range_indicator", 13);
            AddInariusChildItem(items, favoriteDisplay, "Target line / reticle", "Draw the target line and red pulsing reticle dot while engaged.", "inarius_rgk_target_line", 14);
            AddInariusChildItem(items, favoriteDisplay, "Juggernaut / Elite cycling", "Hotkey locks/cycles elites by lowest HP first; uses the copied Pestilence cycling behavior.", "inarius_rgk_jugger_lock", 10);
            AddInariusChildItem(items, favoriteDisplay, "Elite cycle hotkey", "Click to change the Juggernaut / Elite cycling hotkey.", "inarius_rgk_jugger_hotkey", 11);
            AddInariusChildItem(items, favoriteDisplay, "RG AutoSnap/Siphon", "Boss assist obeys AutoSnap and AutoSiphon toggles independently.", "inarius_rgk_rg_assist", 12);
        }

        private void AddInariusChildItem(List<MacroListItem> items, bool favoriteDisplay, string title, string description, string code, int kind)
        {
            items.Add(new MacroListItem
            {
                Kind = MacroListItemKind.Entry,
                Entry = new MacroEntry
                {
                    Title = title,
                    Description = description,
                    Code = code,
                    IsInariusChild = true,
                    InariusOptionKind = kind
                },
                IsFavoriteDisplay = favoriteDisplay
            });
        }

        private void DrawInariusChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            bool installed = GetInariusRgkPlugin() != null;
            int kind = entry.InariusOptionKind;
            string label = GetInariusOptionLabel(kind, installed);
            bool on = GetInariusOptionEnabled(kind);
            bool hotkeyRow = kind == 11;

            float pad = 44f;
            float textX = r.Left + pad;
            const float stateW = 120f;
            RectangleF stateR = new RectangleF(r.Right - stateW - 8f, r.Top + 5f, stateW, r.Height - 10f);
            float textW = Math.Max(40f, stateR.Left - textX - 10f);

            DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                "• " + GetMacroTitleDisplay(entry), textX, r.Top + 10f, textW);
            DrawGlossButton(stateR, label, hotkeyRow ? _inariusRgkJuggerHotkeyCapture : on, false, hotkeyRow);

            if (installed)
                RegisterToggleHit("inarius:option:" + kind.ToString(CultureInfo.InvariantCulture), stateR);
        }

        private static bool PestilenceHasDescription(int kind)
        {
            return kind == 1 || kind == 15 || (kind >= 20 && kind <= 23);
        }

        private void DrawPestilenceChildRow(RectangleF r, MacroEntry entry, int rowIdx)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            bool installed = GetPestilenceRgkPlugin() != null;
            int kind = entry.PestilenceOptionKind;
            string label = GetPestilenceOptionLabel(kind, installed);
            bool on = GetPestilenceOptionEnabled(kind);
            bool hotkeyRow = kind == 11 || kind == 20;

            float pad = 44f;
            float textX = r.Left + pad;

            if (kind == 17)
            {
                DrawPestilenceZeiStyleRow(r, rowIdx, installed);
                return;
            }

            float stateWDefault = kind == 16 ? 84f : 120f;
            RectangleF stateRDefault = new RectangleF(r.Right - stateWDefault - 8f, r.Top + 5f, stateWDefault, r.Height - 10f);
            RectangleF expandR = RectangleF.Empty;

            if (kind == 16)
            {
                expandR = new RectangleF(stateRDefault.Left - 34f - 6f, r.Top + 5f, 34f, r.Height - 10f);
            }

            float textRightDefault = kind == 16 ? expandR.Left : stateRDefault.Left;
            float textWDefault = Math.Max(40f, textRightDefault - textX - 10f);
            if (PestilenceHasDescription(kind))
            {
                DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                    "• " + entry.Title, textX, r.Top + 5f, textWDefault);
                DrawOutlinedFittedText(_fSmall, _fSmallShadow, _fSmall, _fSmallShadow,
                    entry.Description, textX + 12f, r.Top + 24f, textWDefault - 12f);
            }
            else
                DrawOutlinedFittedText(_fRowText, _fRowTextShadow, _fSmall, _fSmallShadow,
                    "• " + GetMacroTitleDisplay(entry), textX, r.Top + 10f, textWDefault);

            if (kind == 16)
                DrawGlossButton(expandR, _pestilenceRgkZeiExpanded ? "-" : "+", _pestilenceRgkZeiExpanded, false, false);

            bool hotkeyCapture = kind == 11 ? _pestilenceRgkJuggerHotkeyCapture : _pestilenceRgkOculusHotkeyCapture;
            DrawGlossButton(stateRDefault, label, hotkeyRow ? hotkeyCapture : on, false, hotkeyRow);

            if (installed)
            {
                if (kind == 16)
                    RegisterToggleHit("pestilence:zei:expand", expandR);
                RegisterToggleHit("pestilence:option:" + kind.ToString(CultureInfo.InvariantCulture), stateRDefault);
            }
        }

        private void DrawPestilenceZeiStyleRow(RectangleF r, int rowIdx, bool installed)
        {
            (rowIdx % 2 == 0 ? _bRowAlt : _bRow).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            const float colorW = 172f;
            const float stepW = 126f;
            const float gap = 10f;
            const float stepH = 30f;

            float totalW = colorW + gap + stepW + gap + stepW;
            float x = r.Left + Math.Max(51f, (r.Width - totalW) * 0.5f);
            if (x + totalW > r.Right - 8f)
                x = r.Right - totalW - 8f;

            float midY = r.Top + r.Height * 0.5f;
            RectangleF colorR = new RectangleF(x, midY - 10f, colorW, 22f);
            RectangleF toneR = new RectangleF(colorR.Right + gap, midY - stepH * 0.5f, stepW, stepH);
            RectangleF lineR = new RectangleF(toneR.Right + gap, midY - stepH * 0.5f, stepW, stepH);

            DrawPestilenceZeiColorPickerInline(colorR);

            DrawVisualStepperWide(
                toneR,
                "Tone",
                _pestilenceRgkZeiTone.ToString(CultureInfo.InvariantCulture),
                "pestilence:zei:tone:-1",
                "pestilence:zei:tone:+1");

            DrawVisualStepperWide(
                lineR,
                "Line",
                FormatVisualFloat(_pestilenceRgkZeiThickness),
                "pestilence:zei:thickness:-1",
                "pestilence:zei:thickness:+1");
        }

        private void DrawPestilenceZeiColorPickerInline(RectangleF r)
        {
            DrawToggleColorPickerInline(r, _pestilenceRgkZeiColorIdx, _pestilenceRgkZeiTone, "pestilence:zei:color:");
        }

        private void DrawToggleMacrosCategory(RectangleF detail)
        {
            // ── Build ordered entry list (favorites first) ────────────────────
            // Map: code → entry
            var allEntries = new List<MacroEntry>
            {
                new MacroEntry
                {
                    Title="OpenGR Map Selector",
                    Description="Choose which normal Greater Rift maps stop RiftFishing. Orek's Dream is always selected.",
                    Code="OpenGR_MapSelector",
                    IsOpenGrMapSelector=true
                },
            };

            if (_openGrMapsExpanded)
            {
                for (int i = 0; i < RiftMapGroups.Length; i += 2)
                {
                    allEntries.Add(new MacroEntry
                    {
                        Title = RiftMapGroups[i].Title,
                        Description = string.Empty,
                        Code = "OpenGR_MapPair_" + RiftMapGroups[i].Key,
                        IsOpenGrMapChild = true,
                        RiftGroup = RiftMapGroups[i],
                        RiftGroupRight = (i + 1 < RiftMapGroups.Length) ? RiftMapGroups[i + 1] : null
                    });
                }
            }

            allEntries.Add(new MacroEntry
            {
                Title="Auto Loot Pickup",
                Description="Automatically picks up selected floor loot while avoiding Urshi misclick loops.",
                Code="auto_loot_pickup",
                IsAutoLootSelector=true
            });

            if (_autoLootExpanded)
                AddAutoLootChildEntries(allEntries);

            allEntries.Add(new MacroEntry
            {
                Title="Inventory Item Drop",
                Description=T("hud.ui.shift_f2_drops_all_items", "Shift+F2 drops all items.") + "\n" +
                    T("hud.indirect.shift_f3_filtered_drop", "Shift+F3 only drops filtered items."),
                Code="inventory_drop_feature",
                IsInventoryDropSelector=true
            });

            if (_inventoryDropExpanded)
                AddInventoryDropChildEntries(allEntries);

            allEntries.Add(new MacroEntry
            {
                Title="Paragon Builds",
                Description="Globally enables Paragon Builds. Use the Armory control for per-hero ON/OFF.",
                Code="paragon_builds_plugin",
                IsPlugin=true,
                PluginTypeNames=new[]{"s7o_Paragon_Builds"},
                PluginAction="toggles:plugin:paragonbuilds"
            });

            allEntries.Add(new MacroEntry
            {
                Title=T("zdh.menu.title", "ZDH Helper"),
                Description=T("zdh.menu.description", "Elite debuff uptime and optional support casts."),
                Code="zdh_helper_plugin",
                IsZdhHelperSelector=true
            });

            allEntries.Add(new MacroEntry
            {
                Title="Armory Bug Fix",
                Description="Validates Armory swaps and retries Equip when Diablo drops the weapon swap.",
                Code="armory_bug_fix_plugin",
                IsPlugin=true,
                PluginTypeNames=new[]{"s7o_ArmoryBugFix"},
                PluginAction="toggles:plugin:armorybugfix"
            });

            allEntries.Add(new MacroEntry
            {
                Title="AutoSkill Keybindings",
                Description="Set the keyboard cast keys AutoSkill sends for skill slots and potion.",
                Code="AutoSkill_Keybindings",
                IsAutoSkillKeybindSelector=true
            });

            if (_autoSkillKeybindsExpanded)
            {
                allEntries.Add(new MacroEntry
                {
                    Title="AutoSkill Keybind Buttons",
                    Description=string.Empty,
                    Code="AutoSkill_Keybindings_Row",
                    IsAutoSkillKeybindChild=true
                });
            }

            AddAutoSkillEntries(allEntries,"AllClasses");
            int barbarianStart = allEntries.Count;
            allEntries.Add(new MacroEntry {
                    Title="Z-Barb Autosnap",
                    Description=T("hud.ui.spear_pull_assist", "Spear-pull assist.") + "\n" +
                        T("hud.indirect.spear_cone_drift", "Cone controls drift from aim."),
                    Code="zbarb_autosnap_plugin",
                    IsPlugin=true,
                    IsZBarbSelector=true,
                    PluginTypeNames=ZBarbAutoSnapPluginTypeNames,
                    PluginAction="toggles:plugin:zbarbautosnap",
                    HasHotkeyButton=true,
                    HotkeyAction="macro:hotkey:zbarbautosnap"
                });
            AddAutoSkillEntries(allEntries,"Barbarian");
            int crusaderStart = allEntries.Count;
            AddAutoSkillEntries(allEntries,"Crusader");
            int demonHunterStart = allEntries.Count;
            allEntries.Add(new MacroEntry { Title="DH Strafe",            Description="Continuous Strafe primary-skill macro. Requires s7o_DHStrafe plugin.",
                    Code="dh_strafe_plugin", IsPlugin=true,
                    PluginTypeNames=new[]{"s7o_DHStrafePrimaryPlugin","s7o_DHStrafe"},
                    PluginAction="toggles:plugin:dhstrafe" });
            AddAutoSkillEntries(allEntries,"DemonHunter");
            int monkStart = allEntries.Count;
            if (GetWaveOfLightPlugin() != null)
                allEntries.Add(new MacroEntry {
                    Title=T("wol.assist.title", "Wave of Light Assist"),
                    Description=T("wol.assist.description", "Hold the assigned key to activate assist."),
                    Code="wave_of_light_assist", IsPlugin=true, HasHotkeyButton=true,
                    PluginAction=WaveOfLightAssistToggle, HotkeyAction=WaveOfLightAssistHotkey });
            if (FindPluginByTypeName(MonkDashPluginType) != null)
                allEntries.Add(new MacroEntry
                {
                    Title = T("help.macro.raiment_dash.title", "Raiment Monk Dash"),
                    Description = "Hold Dashing Strike to preserve native charges. Requires the four-piece Raiment bonus and Shenlong’s set.",
                    MacroDescriptionKey = "help.macro.raiment_dash.description",
                    Code = "raiment_dash", IsPlugin = true, IsMonkDashSelector = true,
                    PluginTypeNames = new[] { MonkDashPluginType },
                    PluginAction = "toggles:plugin:raimentdash"
                });
            AddAutoSkillEntries(allEntries,"Monk");
            int necromancerStart = allEntries.Count;
            allEntries.Add(new MacroEntry { Title="Pestilence RGK",     Description=T("macro.entry.pestilence_rgk_plugin.description", "Configure targeting, attacks and Blood Rush movement."),
                    Code="pestilence_rgk_plugin", IsPlugin=true, IsPestilenceSelector=true,
                    PluginTypeNames=new[]{"s7o_Pestilence_RGK"},
                    PluginAction="toggles:plugin:pestilencergk" });
            allEntries.Add(new MacroEntry { Title="Inarius RGK",       Description="AutoSiphon Power Shift + 17-yard Inarius target assist. Expand for options.",
                    Code="inarius_rgk_plugin", IsPlugin=true, IsInariusSelector=true,
                    PluginTypeNames=new[]{"s7o_Inarius_RGK"},
                    PluginAction="toggles:plugin:inariusrgk" });
            AddAutoSkillEntries(allEntries,"Necromancer");
            int witchDoctorStart = allEntries.Count;
            AddAutoSkillEntries(allEntries,"WitchDoctor");
            int wizardStart = allEntries.Count;
            allEntries.Add(new MacroEntry { Title="Exit Archon",          Description="Clicks Archon buff icon to cancel Archon form early. Requires s7o_ExitArchon plugin.",
                    Code="exit_archon_plugin", IsPlugin=true,
                    PluginTypeNames=new[]{"s7o_ExitArchon"},
                    PluginAction="toggles:plugin:exitarchon" });
            AddAutoSkillEntries(allEntries,"Wizard");

            if (FindPluginByTypeName("s7o_Impale") != null)
            {
                allEntries.Insert(monkStart, new MacroEntry {
                    Title=T("sanctified.spender.title", "Sanctified Impale / Multishot"),
                    Description=T("sanctified.spender.description", "F3: start/stop Strafe. F2: Combat/Speed. Speed primes the spender once."),
                    Code="sanctified_impale_plugin", IsPlugin=true, IsImpaleSelector=true,
                    PluginTypeNames=new[]{"s7o_Impale"},
                    PluginAction="toggles:plugin:sanctifiedimpale" });
                monkStart++;
                necromancerStart++;
                witchDoctorStart++;
                wizardStart++;

            }
            if (FindPluginByTypeName("s7o_GenMonk") != null)
            {
                allEntries.Insert(necromancerStart, new MacroEntry {
                    Title="Sanctified Raiment Monk",
                    Description="Hold a generator to maintain Combination Strike and Dash buffs.",
                    Code="sanctified_monk_plugin", IsPlugin=true, IsGenMonkSelector=true,
                    PluginTypeNames=new[]{"s7o_GenMonk"},
                    PluginAction="toggles:plugin:sanctifiedmonk" });
                necromancerStart++;
                witchDoctorStart++;
                wizardStart++;
            }
            int[] classStarts = { 0, barbarianStart, crusaderStart, demonHunterStart, monkStart, necromancerStart, witchDoctorStart, wizardStart };
            List<MacroListItem> items = BuildMacroListItems(allEntries, classStarts);

            _macrosTotalItems = items.Count;

            DrawMacrosFixedHeader(detail);

            const float sbW = 18f;
            const float btnH = 20f;

            float listTop = detail.Top + 72f;
            RectangleF listRect = new RectangleF(
                detail.Left + 8f,
                listTop,
                Math.Max(1f, detail.Width - sbW - 22f),
                Math.Max(1f, detail.Bottom - listTop - 8f));

            float sbLeft = detail.Right - sbW - 2f;
            float sbTop = listRect.Top;
            float sbBot = detail.Bottom - 2f;

            _macrosScrollUpRect = new RectangleF(sbLeft, sbTop, sbW - 2f, btnH);
            _macrosScrollDownRect = new RectangleF(sbLeft, sbBot - btnH, sbW - 2f, btnH);
            _macrosScrollTrackRect = new RectangleF(
                sbLeft,
                _macrosScrollUpRect.Bottom + 2f,
                sbW - 2f,
                Math.Max(8f, _macrosScrollDownRect.Top - _macrosScrollUpRect.Bottom - 4f));

            _macroCurrentItems=items;_macroMeasureWidth=listRect.Width;_macroViewportHeight=listRect.Height;
            ClampMacroScroll();
            _macrosVisibleItems = VisibleMacroItemCount(listRect);

            _hoverHelpClip=listRect;
            _macroPaintClip=listRect;
            try {
            int start = Math.Max(0, Math.Min(_macrosScroll, MaxMacroScroll()));

            float y = listRect.Top + 2f;
            int rowIdx = 0;

            for (int i = start; i < items.Count; i++)
            {
                MacroListItem item = items[i];
                float slotH = GetMacroListItemSlotHeight(item);
                RectangleF slot = new RectangleF(listRect.Left, y, listRect.Width, Math.Max(1f, slotH - 4f));

                if (slot.Bottom > listRect.Bottom)
                    break;

                if (item.Kind == MacroListItemKind.Section)
                {
                    DrawMacroSectionItem(slot, item);
                }
                else
                {
                    DrawMacroEntryRow(slot, item.Entry, rowIdx++, item.IsFavoriteDisplay);
                }

                y += slotH;
            }

            } finally {_macroPaintClip=RectangleF.Empty;}
            DrawToggleViewportCover(detail, listRect);
            DrawMacrosFixedHeader(detail);
            DrawPluginsStyleMacrosScrollbar();
            _bPaneBorder.DrawRectangle(detail.Left, detail.Top, detail.Width, detail.Height);
                    _hoverHelpClip=RectangleF.Empty;
        }


        private void DrawToggleViewportCover(RectangleF detail, RectangleF viewport)
        {
            if (_bPaneCover == null)
                return;

            float left = detail.Left + 1f;
            float right = detail.Right - 1f;
            float w = Math.Max(1f, right - left);

            // Cover anything that accidentally draws above the scroll viewport.
            if (viewport.Top > detail.Top + 1f)
            {
                _bPaneCover.DrawRectangle(
                    left,
                    detail.Top + 1f,
                    w,
                    Math.Max(1f, viewport.Top - detail.Top - 1f));
            }

            // Cover anything that accidentally draws below the scroll viewport.
            if (viewport.Bottom < detail.Bottom - 1f)
            {
                _bPaneCover.DrawRectangle(
                    left,
                    viewport.Bottom,
                    w,
                    Math.Max(1f, detail.Bottom - viewport.Bottom - 1f));
            }
        }

        private void DrawTtsAlertsFixedHeader(RectangleF detail)
        {
            _fSection.DrawText(DisplayText("TTS ALERTS"), detail.Left + 14f, detail.Top + 10f);
            DrawLeftFittedText(
                _fLabel,
                _fSmall,
                DisplayText("TTS alert notifications for long range banners, pylons, and messages."),
                new RectangleF(detail.Left + 14f, detail.Top + 29f, Math.Max(40f, detail.Width - 28f), 24f));
        }

        private void DrawToggleTtsAlertsCategory(RectangleF detail)
        {
            DrawTtsAlertsFixedHeader(detail);
            float contentTop = detail.Top + 64f;

            float viewportLeft = detail.Left + 10f;
            float viewportTop = contentTop + 8f;
            float viewportW = Math.Max(1f, detail.Width - 20f - ReservedScrollbarGutterW);
            float viewportH = Math.Max(1f, detail.Bottom - viewportTop - 12f);
            RectangleF viewport = new RectangleF(viewportLeft, viewportTop, viewportW, viewportH);
            _hoverHelpClip=viewport;
            _ttsAlertsViewportHeightPx = (int)Math.Ceiling(viewport.Height);

            const float rowH = 76f;
            const float gap = 8f;
            float y = viewport.Top - _ttsAlertsScrollPx;
            float contentBottom = 0f;

            RectangleF pylonR = new RectangleF(viewport.Left, y, viewport.Width, rowH);
            if (FullyInsideViewport(pylonR, viewport))
            {
                DrawTogglePluginButtonRow(
                    pylonR,
                    "Pylon Alerts",
                    "Announces pylon type, activation, and expiration.",
                    "toggles:plugin:pylons",
                    "s7o_PylonAlerts", "PylonAlerts", "PylonAlertsPlugin", "OtherShrinePlugin");
            }

            y += rowH + gap;
            contentBottom = Math.Max(contentBottom, y + _ttsAlertsScrollPx - viewport.Top);

            RectangleF bannerR = new RectangleF(viewport.Left, y, viewport.Width, rowH);
            if (FullyInsideViewport(bannerR, viewport))
            {
                DrawTogglePluginButtonRow(
                    bannerR,
                    "Banner Sound",
                    "Banner drop sound/TTS announcement plugin.",
                    "toggles:plugin:banner",
                    "s7o_BannerSoundPlugin", "BannerSoundPlugin");
            }

            y += rowH + gap;
            contentBottom = Math.Max(contentBottom, y + _ttsAlertsScrollPx - viewport.Top);

            DrawTtsBroadcastExpandedRow(
                new RectangleF(viewport.Left, y, viewport.Width, rowH),
                detail,
                viewport,
                ref contentBottom);

            _ttsAlertsViewportHeightPx = (int)Math.Ceiling(viewport.Height);
            _ttsAlertsContentHeightPx = Math.Max(0, (int)Math.Ceiling(contentBottom));
            ClampTtsAlertsScroll();

            DrawToggleViewportCover(detail, viewport);
            DrawTtsAlertsFixedHeader(detail);
            DrawTtsAlertsScrollbar(detail, viewport);
            _bPaneBorder.DrawRectangle(detail.Left, detail.Top, detail.Width, detail.Height);
                    _hoverHelpClip=RectangleF.Empty;
        }


        private void DrawTtsBroadcastExpandedRow(RectangleF r, RectangleF detail, RectangleF viewport, ref float contentBottom)
        {
            IPlugin plugin = FindPluginByTypeName("s7o_TTS_Broadcast");
            bool installed = plugin != null;
            bool enabled = installed && SafePluginEnabled(plugin);

            if (FullyInsideViewport(r, viewport))
            {
                SetHoverHelpContext("cat:tts.broadcast",DisplayText("TTS Broadcast"));
                RegisterHoverHelp("row",r);
                (enabled ? _bRow : _bRowAlt).DrawRectangle(r.Left, r.Top, r.Width, r.Height);

                const float stateW = 146f;
                const float expandW = 38f;
                const float gap = 8f;

                RectangleF stateR = new RectangleF(r.Right - stateW - 8f, r.Top + 6f, stateW, Math.Max(34f, r.Height - 12f));
                RectangleF expandR = new RectangleF(stateR.Left - expandW - gap, r.Top + 6f, expandW, Math.Max(34f, r.Height - 12f));

                float textX = r.Left + 12f;
                float textRight = expandR.Left - 12f;
                float textW = Math.Max(40f, textRight - textX);

                DrawOutlinedFittedText(_fRowTitle, _fRowTitleShadow, _fRowText, _fRowTextShadow,
                    "TTS Broadcast", textX, r.Top + 8f, textW);

                string[] lines = WrapToggleDescription("Type \".tts message\" in chat, or add hotkey messages below.", ApproxCharsForToggleDescription(textW), 3);
                if (lines.Length > 0) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[0], textX, r.Top + 29f);
                if (lines.Length > 1) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[1], textX, r.Top + 44f);
                if (lines.Length > 2) DrawOutlinedTextAt(_fRowText, _fRowTextShadow, lines[2], textX, r.Top + 59f);

                DrawGlossButton(expandR, _ttsBroadcastExpanded ? "-" : "+", _ttsBroadcastExpanded, false, true);
                RegisterToggleHit("tts:expand", expandR);

                string state = installed ? (enabled ? "ON" : "OFF") : "NOT INSTALLED";
                DrawGlossButton(stateR, state, enabled, false, false);
                if (installed)
                    RegisterToggleHit("toggles:plugin:ttsbroadcast", stateR);
            }

            contentBottom = Math.Max(contentBottom, r.Bottom + _ttsAlertsScrollPx - viewport.Top);

            if (!_ttsBroadcastExpanded)
                return;

            SeedDefaultTtsCustomMessagesIfNeeded();
            EnsureAtLeastOneTtsCustomMessageRowIfExpanded();
            TrimTtsCustomMessages();

            float y = r.Bottom + 8f;
            float left = r.Left + 12f;
            float right = r.Right - 8f;
            float rowH = 36f;

            RectangleF addR = new RectangleF(left, y, 72f, 30f);
            if (FullyInsideViewport(addR, viewport))
            {
                DrawGlossButton(addR, "ADD", IsTtsButtonFlashActive("tts:add"), false, true);

                if (_ttsCustomMessages.Count < MaxTtsCustomMessages)
                    RegisterToggleHit("tts:add", addR);
            }

            y += 38f;
            contentBottom = Math.Max(contentBottom, y + _ttsAlertsScrollPx - viewport.Top);

            for (int i = 0; i < _ttsCustomMessages.Count; i++)
            {
                TtsCustomMessage msg = _ttsCustomMessages[i];
                if (msg == null)
                    continue;

                RectangleF rowR = new RectangleF(left, y, Math.Max(1f, right - left), rowH);

                DrawTtsCustomMessageRowIfVisible(i, rowR, viewport);

                y += rowH + 6f;
                contentBottom = Math.Max(contentBottom, y + _ttsAlertsScrollPx - viewport.Top);

                if (_ttsCustomMessageEditIndex == i)
                {
                    RectangleF keyboardR = new RectangleF(left, y + 2f, Math.Max(1f, right - left), 148f);
                    RectangleF targetR = RectangleF.Union(rowR, keyboardR);

                    float keyboardContentBottom = keyboardR.Bottom + _ttsAlertsScrollPx - viewport.Top + 10f;
                    int anticipatedContentHeightPx = Math.Max(
                        _ttsAlertsContentHeightPx,
                        (int)Math.Ceiling(Math.Max(contentBottom, keyboardContentBottom)));

                    if (_ttsPendingKeyboardAutoScroll)
                    {
                        _ttsPendingKeyboardAutoScroll = false;

                        if (AutoScrollTtsRectIntoView(targetR, viewport, anticipatedContentHeightPx))
                        {
                            contentBottom = Math.Max(contentBottom, keyboardContentBottom);
                            return;
                        }
                    }

                    if (FullyInsideViewport(keyboardR, viewport))
                        DrawTtsMiniKeyboard(keyboardR, viewport);

                    y = keyboardR.Bottom + 10f;
                    contentBottom = Math.Max(contentBottom, y + _ttsAlertsScrollPx - viewport.Top);
                }
            }

            contentBottom = Math.Max(contentBottom, y + _ttsAlertsScrollPx - viewport.Top);
        }

        private void DrawTtsCustomMessageRowIfVisible(int i, RectangleF rowR, RectangleF viewport)
        {
            if (!FullyInsideViewport(rowR, viewport))
                return;

            if (i < 0 || i >= _ttsCustomMessages.Count)
                return;

            SetHoverHelpContext("cat:tts.broadcast",DisplayText("TTS Broadcast"));
            RegisterHoverHelp("row",rowR);
            TtsCustomMessage msg = _ttsCustomMessages[i];
            if (msg == null)
                return;

            RectangleF delR = new RectangleF(rowR.Left, rowR.Top + 3f, 32f, rowR.Height - 6f);

            const float resetW = 54f;
            const float hotW = 76f;
            const float btnGap = 6f;

            RectangleF resetR = new RectangleF(rowR.Right - resetW, rowR.Top + 3f, resetW, rowR.Height - 6f);
            RectangleF hotR = new RectangleF(resetR.Left - hotW - btnGap, rowR.Top + 3f, hotW, rowR.Height - 6f);
            RectangleF editR = new RectangleF(delR.Right + 8f, rowR.Top + 3f, Math.Max(50f, hotR.Left - delR.Right - 16f), rowR.Height - 6f);

            string deleteAction = "tts:delete:" + i.ToString(CultureInfo.InvariantCulture);
            DrawGlossButton(delR, "X", IsTtsButtonFlashActive(deleteAction), true, true);
            RegisterToggleHit(deleteAction, delR);

            bool editing = _ttsCustomMessageEditIndex == i;
            string text = GetTtsMessageEditDisplayText(msg.Text, editing);
            string editAction = "tts:edit:" + i.ToString(CultureInfo.InvariantCulture);

            DrawGlossButton(editR, string.Empty, editing || IsTtsButtonFlashActive(editAction), false, true);
            DrawOutlinedTextAt(
                _fRowText,
                _fRowTextShadow,
                TrimRightPreserveSpaces(text, ApproxCharsForWidth(editR.Width - 12f, 5.8f)),
                editR.Left + 7f,
                editR.Top + 7f);

            RegisterToggleHit(editAction, editR);

            bool capturing = _ttsCustomMessageHotkeyCaptureIndex == i;
            string hk = capturing ? "PRESS" : (msg.Hotkey == Key.Unknown ? "SET" : CaptureKeyLabel(msg.Hotkey));
            string hotkeyAction = "tts:hotkey:" + i.ToString(CultureInfo.InvariantCulture);

            DrawGlossButton(hotR, hk, capturing || IsTtsButtonFlashActive(hotkeyAction), false, true);
            RegisterToggleHit(hotkeyAction, hotR);

            string resetAction = "tts:reset:" + i.ToString(CultureInfo.InvariantCulture);
            DrawGlossButton(resetR, "RST", IsTtsButtonFlashActive(resetAction), false, true);
            RegisterToggleHit(resetAction, resetR);
        }

        private static string GetTtsMessageEditDisplayText(string text, bool editing)
        {
            string s = text ?? string.Empty;
            s = s.Replace('\u00A0', ' ');

            if (!editing)
                return string.IsNullOrEmpty(s) ? "message text..." : s;

            // Blinking underscore caret. When hidden, keep one blank character so
            // trailing spaces still visibly move the cursor position.
            bool showCaret = ((Environment.TickCount / 500) & 1) == 0;
            return s + (showCaret ? "_" : " ");
        }

        private static string TrimRightPreserveSpaces(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            if (maxChars <= 0)
                return string.Empty;

            if (text.Length <= maxChars)
                return text;

            if (maxChars <= 1)
                return text.Substring(0, maxChars);

            return text.Substring(0, maxChars - 1) + "…";
        }

        private void DrawTtsMiniKeyboard(RectangleF area, RectangleF viewport)
        {
            if (area.Height <= 16f)
                return;

            string[][] rows = new string[][]
            {
                new string[] { "CAPS", "SHIFT", "Backspace", "Clear", "DONE" },
                new string[] { "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P" },
                new string[] { "A", "S", "D", "F", "G", "H", "J", "K", "L" },
                new string[] { "Z", "X", "C", "V", "B", "N", "M" },
                new string[] { "SPACE", ".", ",", "!", "?", "'", "-", "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" },
            };

            float y = area.Top;
            float keyH = 25f;
            float gap = 4f;

            for (int r = 0; r < rows.Length; r++)
            {
                string[] row = rows[r];
                float totalUnits = 0f;
                for (int i = 0; i < row.Length; i++)
                    totalUnits += TtsKeyboardKeyUnits(row[i]);

                float keyW = Math.Max(18f, (area.Width - gap * Math.Max(0, row.Length - 1)) / Math.Max(1f, totalUnits));
                float x = area.Left;

                for (int i = 0; i < row.Length; i++)
                {
                    string label = row[i];
                    float w = keyW * TtsKeyboardKeyUnits(label);
                    RectangleF keyR = new RectangleF(x, y, w, keyH);

                    if (FullyInsideViewport(keyR, viewport))
                    {
                        bool active =
                            (string.Equals(label, "CAPS", StringComparison.OrdinalIgnoreCase) && _ttsKeyboardCaps) ||
                            (string.Equals(label, "SHIFT", StringComparison.OrdinalIgnoreCase) && _ttsKeyboardShiftOnce);

                        string keyAction = "tts:key:" + TtsKeyboardToken(label);
                        bool flash = IsTtsButtonFlashActive(keyAction);

                        DrawGlossButton(keyR, label, active || flash, false, true);
                        RegisterToggleHit(keyAction, keyR);
                    }

                    x += w + gap;
                }

                y += keyH + gap;
                if (y > area.Bottom - keyH)
                    break;
            }
        }

        private static float TtsKeyboardKeyUnits(string label)
        {
            if (string.Equals(label, "CAPS", StringComparison.OrdinalIgnoreCase)) return 1.8f;
            if (string.Equals(label, "SHIFT", StringComparison.OrdinalIgnoreCase)) return 2.0f;
            if (string.Equals(label, "SPACE", StringComparison.OrdinalIgnoreCase)) return 2.6f;
            if (string.Equals(label, "Backspace", StringComparison.OrdinalIgnoreCase)) return 2.7f;
            if (string.Equals(label, "Clear", StringComparison.OrdinalIgnoreCase)) return 1.8f;
            if (string.Equals(label, "BKSP", StringComparison.OrdinalIgnoreCase)) return 2.7f;
            if (string.Equals(label, "DONE", StringComparison.OrdinalIgnoreCase)) return 1.8f;
            if (string.Equals(label, "CLR", StringComparison.OrdinalIgnoreCase)) return 1.8f;
            return 1.0f;
        }

        private static string TtsKeyboardToken(string label)
        {
            if (string.Equals(label, "Backspace", StringComparison.OrdinalIgnoreCase)) return "BKSP";
            if (string.Equals(label, "Clear", StringComparison.OrdinalIgnoreCase)) return "CLR";
            if (label == ".") return "DOT";
            if (label == ",") return "COMMA";
            if (label == "!") return "BANG";
            if (label == "?") return "QUESTION";
            if (label == "'") return "APOS";
            if (label == "-") return "DASH";
            return label;
        }

        private static string TtsKeyboardTokenToText(string token, bool upper)
        {
            if (string.Equals(token, "SPACE", StringComparison.OrdinalIgnoreCase)) return " ";
            if (string.Equals(token, "DOT", StringComparison.OrdinalIgnoreCase)) return ".";
            if (string.Equals(token, "COMMA", StringComparison.OrdinalIgnoreCase)) return ",";
            if (string.Equals(token, "BANG", StringComparison.OrdinalIgnoreCase)) return "!";
            if (string.Equals(token, "QUESTION", StringComparison.OrdinalIgnoreCase)) return "?";
            if (string.Equals(token, "APOS", StringComparison.OrdinalIgnoreCase)) return "'";
            if (string.Equals(token, "DASH", StringComparison.OrdinalIgnoreCase)) return "-";
            if (!string.IsNullOrEmpty(token) && token.Length == 1)
            {
                char c = token[0];
                if (char.IsLetter(c))
                    return upper ? char.ToUpperInvariant(c).ToString() : char.ToLowerInvariant(c).ToString();
                return c.ToString();
            }
            return string.Empty;
        }


        private void DrawPluginsPage(MenuLayout l)
        {
            _bPane.DrawRectangle(l.LeftPane.Left, l.LeftPane.Top, l.LeftPane.Width, l.LeftPane.Height);
            _bPaneBorder.DrawRectangle(l.LeftPane.Left, l.LeftPane.Top, l.LeftPane.Width, l.LeftPane.Height);

            _bPane.DrawRectangle(l.MainPane.Left, l.MainPane.Top, l.MainPane.Width, l.MainPane.Height);
            _bPaneBorder.DrawRectangle(l.MainPane.Left, l.MainPane.Top, l.MainPane.Width, l.MainPane.Height);

            DrawTabs(l);
            DrawPluginList(l);
        }


        private void DrawPageTabs(MenuLayout l)
        {
            foreach (MenuPageTab page in MenuPageOrder)
            {
                RectangleF r;
                if (!l.PageTabRects.TryGetValue(page, out r))
                    continue;

                DrawGlossButton(r, PageLabel(page), _activePage == page, false, false);
            }
        }

        private void DrawHoverTipsToggle(MenuLayout l)
        {
            DrawSquareCheck(l.HoverTipsCheck,HoverTipsEnabled);
            DrawLeftFittedText(_fSmall,_fButtonTiny,T("hover_tips.title","Hover Tips"),l.HoverTipsLabel);
            SetHoverHelpContext("cat:shared.hover_tips",T("hover_tips.title","Hover Tips"));
            RegisterHoverHelp("row",new RectangleF(l.HoverTipsCheck.Left,l.HoverTipsLabel.Top,130f,22f));
        }

        private void DrawMenuCursorToggle(MenuLayout l)
        {
            DrawSquareCheck(l.MenuCursorCheck,_menuCursorEnabled);
            float x = l.MenuCursorIcon.Left + 3f, y = l.MenuCursorIcon.Top + 2f;
            _bMenuPointerIcon.DrawLine(x,y,x,y + 12f);
            _bMenuPointerIcon.DrawLine(x,y,x + 9f,y + 8f);
            _bMenuPointerIcon.DrawLine(x + 9f,y + 8f,x + 4f,y + 8f);
            _bMenuPointerIcon.DrawLine(x + 4f,y + 8f,x,y + 12f);
        }

        private void DrawTabs(MenuLayout l)
        {
            foreach (var kv in l.TabRects)
            {
                ManagerTab tab = kv.Key;
                RectangleF r = kv.Value;
                int count = CountForTab(tab);
                string label = TabLabel(tab) + "  " + count.ToString(CultureInfo.InvariantCulture);
                DrawGlossButton(r, label, _activeTab == tab, false, false);
            }
        }

        private void DrawPluginList(MenuLayout l)
        {
            var rows = GetActiveRowsCached();
            ClampScroll(l, rows.Count);

            string title = TF("hud.plugins.title", "{0} Plugins", DisplayText(TabLabel(_activeTab)));
            _fSection.DrawText(title, l.MainPane.Left + 14f, l.MainPane.Top + 14f);

            _bPaneBorder.DrawRectangle(l.ListRect.Left, l.ListRect.Top, l.ListRect.Width, l.ListRect.Height);
            // Scrollbar gutter background
            _bScrollTrackSolid.DrawRectangle(
                l.ScrollTrack.Left - 2f, l.ScrollUp.Top,
                l.ScrollTrack.Width + 4f, l.ScrollDown.Bottom - l.ScrollUp.Top);
            DrawFlashButton(l.ScrollUp,   "^", _lastPluginsScrollUpTick,   true);
            DrawFlashButton(l.ScrollDown, "v", _lastPluginsScrollDownTick, true);

            if (rows.Count == 0)
            {
                _fText.DrawText(DisplayText("No plugins in this section yet. Add some favorites to populate the list."), l.ListRect.Left + 14f, l.ListRect.Top + 16f);
                return;
            }

            int visible = VisibleRowCount(l);
            int start = Math.Max(0, Math.Min(_scroll, Math.Max(0, rows.Count - visible)));
            int end = Math.Min(rows.Count, start + visible);
            float y = l.ListRect.Top + 6f;

            for (int i = start; i < end; i++)
            {
                PluginRow row = rows[i];
                var rr = new RectangleF(l.ListRect.Left + 6f, y, l.ListRect.Width - 30f, 30f);
                ((i % 2) == 0 ? _bRow : _bRowAlt).DrawRectangle(rr.Left, rr.Top, rr.Width, rr.Height);

                SetHoverHelpContext("plugin:"+row.TypeName,GetPluginDisplayName(row));
                RegisterHoverHelp("row",rr);
                bool enabled = SafePluginEnabled(row.Plugin);
                var star       = new RectangleF(rr.Left + 8f, rr.Top + 6f, 24f, 18f);
                var statusRect = new RectangleF(rr.Right - 72f, rr.Top + 5f, 62f, 20f);
                float categoryW = 90f;
                var catRect  = new RectangleF(statusRect.Left - categoryW - 8f, rr.Top + 6f, categoryW, 20f);
                var nameRect = new RectangleF(star.Right + 10f, rr.Top + 6f,
                    Math.Max(40f, catRect.Left - star.Right - 16f), 20f);

                DrawStarButton(star, row.IsFavorite);
                DrawLeftFittedText(_fText, _fSmall, GetPluginDisplayName(row), nameRect);
                DrawLeftFittedText(_fSmall, _fButtonTiny, DisplayText(TabLabel(row.Category)), catRect);
                DrawGlossButton(statusRect, enabled ? "ON" : "OFF", enabled, false, true);

                // Star = favorite; right button = only plugin toggle
                RegisterHoverHelp("favorite",star);
                RegisterHoverHelp("row",statusRect);
                _lastHitRects["star|"   + row.TypeName] = star;
                _lastHitRects["toggle|" + row.TypeName] = statusRect;

                y += 34f;
            }

            DrawScrollThumb(l, rows.Count, visible);
        }

        private string GetPluginDisplayName(PluginRow row)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.DisplayName))
                return string.Empty;

            if (row.TypeName == "MapCursor")
                return DisplayText("Minimap Mouse Cursor");

            string displayKey = "plugin." + TranslationKeyToken(row.DisplayName);
            string displayFallback = T(displayKey, DisplayText(row.DisplayName));

            string classKey = "plugin.class." + TranslationKeyToken(row.TypeName);
            return T(classKey, displayFallback);
        }

        private static string TranslationKeyToken(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            var sb = new StringBuilder(text.Length);
            bool separator = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c >= 'A' && c <= 'Z')
                {
                    if (separator && sb.Length > 0) sb.Append('_');
                    sb.Append((char)(c + ('a' - 'A')));
                    separator = false;
                }
                else if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    if (separator && sb.Length > 0) sb.Append('_');
                    sb.Append(c);
                    separator = false;
                }
                else
                {
                    separator = true;
                }
            }

            return sb.ToString();
        }

        private int CountForTab(ManagerTab tab)
        {
            if (tab == ManagerTab.Favorites)
                return CountFavoriteRows();

            if (tab == ManagerTab.All)
                return _plugins.Count(p => p != null && !p.HiddenFromList);

            return _plugins.Count(p => p != null && !p.HiddenFromList && p.Category == tab);
        }

        private int CountFavoriteRows()
        {
            int count = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var fav in _favorites)
            {
                if (fav == null || string.IsNullOrWhiteSpace(fav.TypeName)) continue;

                var row = _plugins.FirstOrDefault(p =>
                    string.Equals(p.TypeName, fav.TypeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.FullName, fav.TypeName, StringComparison.OrdinalIgnoreCase));

                if (row == null) continue;
                if (row.HiddenFromList) continue;

                string key = !string.IsNullOrWhiteSpace(row.FullName) ? row.FullName : row.TypeName;

                if (seen.Add(key))
                    count++;
            }

            return count;
        }

        private void DrawScrollThumb(MenuLayout l, int total, int visible)
        {
            RectangleF thumb = GetScrollThumbRect(l, total, visible);

            // Track (always drawn even when no thumb, matches AutoGem specific pattern)
            DrawSolidScrollbarRect(l.ScrollTrack, _bScrollTrackSolid, _bScrollBorder);

            if (thumb.IsEmpty) return;

            bool active = _draggingScrollThumb
                || IsFlashActive(_lastPluginsScrollUpTick)
                || IsFlashActive(_lastPluginsScrollDownTick);
            DrawSolidScrollbarRect(thumb,
                active ? _bScrollThumbGreenActive : _bScrollThumbGreen,
                _bScrollBorder);
            if (active) DrawGlowRings(thumb);
        }

        private void DrawSolidScrollbarRect(RectangleF r, IBrush fill, IBrush border)
        {
            if (r.Width <= 0f || r.Height <= 0f) return;

            if (fill != null)
                fill.DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            if (border != null)
                border.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
        }

        private static void LayoutPluginsStyleScrollbar(RectangleF detail, ref RectangleF up, ref RectangleF down, ref RectangleF track)
        {
            const float sbW = 18f;
            const float btnH = 20f;
            float left = detail.Right - sbW - 2f;

            up = new RectangleF(left, detail.Top + 2f, sbW - 2f, btnH);
            down = new RectangleF(left, detail.Bottom - btnH - 2f, sbW - 2f, btnH);
            track = new RectangleF(left, up.Bottom + 2f, sbW - 2f, Math.Max(8f, down.Top - up.Bottom - 4f));
        }

        private void DrawPluginsStyleIndexScrollbar(
            RectangleF up, RectangleF down, RectangleF track, ref RectangleF thumb,
            int total, int visible, int scroll, bool dragging, int lastUpTick, int lastDownTick)
        {
            _bScrollTrackSolid.DrawRectangle(track.Left - 2f, up.Top, track.Width + 4f, down.Bottom - up.Top);
            DrawFlashButton(up, "^", lastUpTick, true);
            DrawFlashButton(down, "v", lastDownTick, true);
            DrawSolidScrollbarRect(track, _bScrollTrackSolid, _bScrollBorder);

            thumb = GetIndexScrollThumbRect(track, total, visible, scroll);
            if (thumb.IsEmpty)
                return;

            bool active = dragging || IsFlashActive(lastUpTick) || IsFlashActive(lastDownTick);
            DrawSolidScrollbarRect(thumb, active ? _bScrollThumbGreenActive : _bScrollThumbGreen, _bScrollBorder);
            if (active)
                DrawGlowRings(thumb);
        }

        // Draws the MACROS detail scrollbar using the same visual model as the PLUGINS page.
        private void DrawPluginsStyleMacrosScrollbar()
        {
            DrawPluginsStyleIndexScrollbar(
                _macrosScrollUpRect, _macrosScrollDownRect, _macrosScrollTrackRect, ref _macrosScrollThumbRect,
                _macrosTotalItems, _macrosVisibleItems, _macrosScroll, _draggingMacrosThumb,
                _lastMacrosScrollUpTick, _lastMacrosScrollDownTick);
        }


        // Draws the HUD Hotkeys panel (MAIN page) as a 3-column grid.
        // Expanded content is laid out inline — scroll down if it exceeds the page.
        private void DrawHotkeysPanel(RectangleF r)
        {
            SetHoverHelpContext("cat:hotkey.overview",DisplayText("HUD Hotkeys"));
            RegisterHoverHelp("row",r);
            _bTextDimBg.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
            _bPaneBorder.DrawRectangle(r.Left, r.Top, r.Width, r.Height);

            float pad   = 10f;
            float headH = 38f;
            float btnH  = 24f;
            float y     = r.Top + 7f;

            // ── Header row ─────────────────────────────────────────────────────
            _fSection.DrawText(DisplayText("HUD Hotkeys"), r.Left + pad, y + 4f);
            _fSmall.DrawText(DisplayText("Click a key to rebind  ·  Restart HUD to apply"), r.Left + 160f, y + 10f);

            var expandBtn = new RectangleF(r.Right - 34f, y + 4f, 24f, btnH);
            DrawGlossButton(expandBtn, _hotkeysExpanded ? "-" : "+", _hotkeysExpanded, false, true);
            RegisterMainHit("hotkeys:expand", expandBtn);

            if (!_hotkeysExpanded)
                return;

            y += headH;

            // ── Compact 5-column grid ──────────────────────────────────────────
            // 9 hotkeys + inline reset cell = 10 cells total, 2 rows.
            const int cols   = 5;
            float cellGapX   = 8f;
            float cellGapY   = 6f;
            float cellW      = (r.Width - pad * 2f - cellGapX * (cols - 1)) / cols;
            float cellH      = 42f;
            float keyBtnH    = 21f;
            float labelYOff  = keyBtnH + 7f;
            int totalCells   = HotkeyIds.Length + 1;

            for (int cellIndex = 0; cellIndex < totalCells; cellIndex++)
            {
                int col = cellIndex % cols;
                int row = cellIndex / cols;

                float cx = r.Left + pad + col * (cellW + cellGapX);
                float cy = y + row * (cellH + cellGapY);

                var cell = new RectangleF(cx, cy, cellW, cellH);
                (row % 2 == 0 ? _bRow : _bRowAlt).DrawRectangle(cell.Left, cell.Top, cell.Width, cell.Height);

                var keyBtn = new RectangleF(cell.Left + 4f, cell.Top + 4f, Math.Max(1f, cell.Width - 8f), keyBtnH);

                if (cellIndex < HotkeyIds.Length)
                {
                    bool capturing = (_capturingHudHotkeyIdx == cellIndex);

                    string mod = (_hudHotkeyMod != null && cellIndex < _hudHotkeyMod.Length) ? _hudHotkeyMod[cellIndex] : HotkeyDefMod[cellIndex];
                    string key = (_hudHotkeyKey != null && cellIndex < _hudHotkeyKey.Length) ? _hudHotkeyKey[cellIndex] : HotkeyDefKey[cellIndex];
                    string keyDisplay = capturing
                        ? "..."
                        : (string.IsNullOrEmpty(mod) ? key : mod.ToUpperInvariant() + "+" + key.ToUpperInvariant());

                    DrawGlossButton(keyBtn, keyDisplay, capturing, false, true);
                    RegisterMainHit("hotkeys:key:" + cellIndex.ToString(CultureInfo.InvariantCulture), keyBtn);

                    DrawLeftFittedText(
                        _fSmall,
                        _fButtonTiny,
                        DisplayText(HotkeyLabels[cellIndex]),
                        new RectangleF(cell.Left + 4f, cell.Top + labelYOff - 2f, Math.Max(20f, cell.Width - 8f), 18f));
                }
                else
                {
                    bool resetting = IsRecentTick(_lastHotkeyResetTick, 1500);
                    DrawGlossButton(keyBtn, resetting ? "DONE" : "RESET", resetting, !resetting, false);
                    RegisterMainHit("hotkeys:reset", keyBtn);

                    _fSmall.DrawText(DisplayText("Reset Defaults"), cell.Left + 4f, cell.Top + labelYOff);
                }
            }
        }

        // Save one modified hotkey back to config/hotkeys.xml (rewrites full file preserving all values)
        private void SaveHotkeyToXml(int idx)
        {
            try
            {
                char q = (char)34;
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("<?xml version=" + q + "1.0" + q + " encoding=" + q + "utf-8" + q + "?>");
                sb.AppendLine("<config>");
                sb.AppendLine("\t<hotkeys>");

                for (int i = 0; i < HotkeyIds.Length; i++)
                {
                    string mod = (_hudHotkeyMod != null && i < _hudHotkeyMod.Length) ? (_hudHotkeyMod[i] ?? string.Empty) : HotkeyDefMod[i];
                    string key = (_hudHotkeyKey != null && i < _hudHotkeyKey.Length) ? (_hudHotkeyKey[i] ?? string.Empty) : HotkeyDefKey[i];
                    sb.AppendLine("\t\t<" + HotkeyIds[i] + " modifier=" + q + mod + q + " key=" + q + key + q + " />");
                }

                sb.AppendLine("\t</hotkeys>");
                sb.AppendLine("</config>");

                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config", "hotkeys.xml");
                string dir  = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, sb.ToString(), System.Text.Encoding.UTF8);

                LogDebug("Hotkeys.xml updated for " + HotkeyIds[idx] + ": mod=" + _hudHotkeyMod[idx] + " key=" + _hudHotkeyKey[idx]);
            }
            catch (Exception ex)
            {
                _status = "FAILED TO SAVE HOTKEY: " + ex.Message;
            }
        }

        // Write default hotkeys.xml (called on "RESET TO DEFAULTS")
        private void WriteDefaultHotkeysXml()
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config", "hotkeys.xml");
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                // Also reset runtime arrays so display updates immediately
                if (_hudHotkeyMod != null) for (int ii = 0; ii < _hudHotkeyMod.Length && ii < HotkeyDefMod.Length; ii++) _hudHotkeyMod[ii] = HotkeyDefMod[ii];
                if (_hudHotkeyKey != null) for (int ii = 0; ii < _hudHotkeyKey.Length && ii < HotkeyDefKey.Length; ii++) _hudHotkeyKey[ii] = HotkeyDefKey[ii];

                var sb = new System.Text.StringBuilder();
                sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
                sb.AppendLine("<config>");
                sb.AppendLine("\t<hotkeys>");
                sb.AppendLine("\t\t<exit modifier=\"ctrl\" key=\"End\" />");
                sb.AppendLine("\t\t<hide_hud modifier=\"\" key=\"F4\" />");
                sb.AppendLine("\t\t<reload_pickit modifier=\"\" key=\"F3\" />");
                sb.AppendLine("\t\t<capture modifier=\"alt\" key=\"C\" />");
                sb.AppendLine("\t\t<capture_with_overlay modifier=\"ctrl+alt\" key=\"C\" />");
                sb.AppendLine("\t\t<stat_tracker modifier=\"\" key=\"F5\" />");
                sb.AppendLine("\t\t<debug_overlay modifier=\"\" key=\"F11\" />");
                sb.AppendLine("\t\t<save_debug_data modifier=\"ctrl+alt\" key=\"D\" />");
                sb.AppendLine("\t\t<reset_session modifier=\"ctrl+alt\" key=\"R\" />");
                sb.AppendLine("\t</hotkeys>");
                sb.AppendLine("</config>");

                File.WriteAllText(path, sb.ToString(), System.Text.Encoding.UTF8);
                _lastHotkeyResetTick = Environment.TickCount;
                _status = "HOTKEYS RESET TO DEFAULTS - RESTART HUD TO APPLY";
                LogDebug("Hotkeys.xml written to defaults at " + path);
            }
            catch (Exception ex)
            {
                _status = "FAILED TO WRITE HOTKEYS: " + ex.Message;
                LogDebug("WriteDefaultHotkeysXml error: " + ex.Message);
            }
        }

        private void DrawTwoToneRect(RectangleF r, IBrush top, IBrush bottom, IBrush edge)
        {
            if (r.Width <= 0f || r.Height <= 0f) return;

            float half = r.Height * 0.5f;

            if (top != null)
                top.DrawRectangle(r.Left, r.Top, r.Width, half);

            if (bottom != null)
                bottom.DrawRectangle(r.Left, r.Top + half, r.Width, r.Height - half);

            if (_bBtnGloss != null && r.Height >= 10f)
                _bBtnGloss.DrawRectangle(r.Left + 1f, r.Top + 1f, Math.Max(1f, r.Width - 2f), Math.Max(1f, half * 0.55f));

            if (edge != null)
                edge.DrawRectangle(r.Left, r.Top, r.Width, r.Height);
        }

        private void DrawSquareCheck(RectangleF r, bool on)
        {
            DrawTwoToneRect(
                r,
                on ? _bToggleOnTop : _bToggleOffTop,
                on ? _bToggleOnBottom : _bToggleOffBottom,
                _bToggleEdge);
        }


        private void DrawStarButton(RectangleF r, bool on)
        {
            DrawTwoToneRect(
                r,
                on ? _bStarOnTop : _bStarOffTop,
                on ? _bStarOnBottom : _bStarOffBottom,
                _bBtnEdge);

            DrawCenteredOutlinedTextExact(_fStar, _fStarShadow, "*", r);
        }

        private void DrawGlossButton(RectangleF r, string text, bool active, bool danger, bool compact, bool forceYellowText = false)
        {
            IBrush top;
            IBrush bottom;

            if (danger && active)
            {
                top = _bBtnDangerFlashTop ?? _bBtnDangerTop;
                bottom = _bBtnDangerFlashBottom ?? _bBtnDangerBottom;
            }
            else if (danger)
            {
                top = _bBtnDangerTop;
                bottom = _bBtnDangerBottom;
            }
            else if (active)
            {
                top = _bBtnActiveTop;
                bottom = _bBtnActiveBottom;
            }
            else
            {
                top = _bBtnNormalTop;
                bottom = _bBtnNormalBottom;
            }

            DrawTwoToneRect(r, top, bottom, _bBtnEdge);

            if (_bBtnEdge != null)
            {
                _bBtnEdge.DrawRectangle(r.Left - 0.5f, r.Top - 0.5f, r.Width + 1f, r.Height + 1f);
                _bBtnEdge.DrawRectangle(r.Left + 1f, r.Top + 1f, Math.Max(1f, r.Width - 2f), Math.Max(1f, r.Height - 2f));
            }

            bool invariantSymbol = IsInvariantButtonSymbol(text);
            if (!invariantSymbol)
                text = s7o_Localization.DisplayButton(text);

            if (string.IsNullOrWhiteSpace(text))
                return;

            bool yellowText = active || forceYellowText;
            IFont normal = invariantSymbol
                ? (yellowText ? _fButtonActive : _fButton)
                : compact
                    ? (yellowText ? _fButtonActive : _fButton)
                    : (yellowText ? _fButtonLargeActive : _fButtonLarge);
            IFont shadow = invariantSymbol
                ? _fButtonShadow
                : compact ? _fButtonShadow : _fButtonLargeShadow;

            float maxTextWidth = Math.Max(1f, r.Width - (invariantSymbol ? 4f : 14f));
            if (!TextFitsWidth(normal, text, maxTextWidth))
            {
                normal = yellowText ? _fButtonActive : _fButton;
                shadow = _fButtonShadow;
            }

            if (!TextFitsWidth(normal, text, maxTextWidth))
            {
                normal = yellowText ? _fButtonTinyActive : _fButtonTiny;
                shadow = _fButtonTinyShadow;
            }

            if (!invariantSymbol)
                text = FitTextToWidth(normal, text, maxTextWidth);

            DrawCenteredOutlinedTextRaw(normal, shadow, text, r);
        }

        private static bool IsInvariantButtonSymbol(string text)
        {
            return string.Equals(text, "+", StringComparison.Ordinal) ||
                   string.Equals(text, "-", StringComparison.Ordinal) ||
                   string.Equals(text, "X", StringComparison.Ordinal) ||
                   string.Equals(text, "×", StringComparison.Ordinal);
        }

        private static string[] WrapMeasuredDescription(IFont font,string text,float width,int maxLines)
        {
            var lines=new List<string>();
            string rest=(text??"").Trim();
            while(rest.Length>0 && lines.Count<maxLines)
            {
                int end=0;
                while(end<rest.Length && TextFitsWidth(font,rest.Substring(0,end+1),width))end++;
                if(end==0)end=1;
                if(end<rest.Length)
                {
                    int space=rest.LastIndexOf(' ',end-1,end);
                    if(space>0)end=space;
                }
                lines.Add(rest.Substring(0,end).TrimEnd()); rest=rest.Substring(end).TrimStart();
            }
            if(rest.Length>0 && lines.Count>0)lines[lines.Count-1]+=" "+rest;
            return lines.ToArray();
        }

        private static bool TextFitsWidth(IFont font, string text, float maxWidth)
        {
            if (font == null || string.IsNullOrEmpty(text))
                return true;

            try { return font.GetTextLayout(text).Metrics.Width <= maxWidth; }
            catch { return true; }
        }

        private static string FitTextToWidth(IFont font, string text, float maxWidth)
        {
            if (font == null || string.IsNullOrEmpty(text) || TextFitsWidth(font, text, maxWidth))
                return text;

            const string ellipsis = "...";
            int low = 0;
            int high = text.Length;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                string candidate = text.Substring(0, mid).TrimEnd() + ellipsis;
                if (TextFitsWidth(font, candidate, maxWidth)) low = mid;
                else high = mid - 1;
            }

            return low <= 0 ? ellipsis : text.Substring(0, low).TrimEnd() + ellipsis;
        }

        private static void DrawCenteredTextRaw(IFont font, string text, RectangleF r)
        {
            if (font == null || string.IsNullOrEmpty(text))
                return;

            try
            {
                var layout = font.GetTextLayout(text);
                font.DrawText(layout,
                    r.Left + (r.Width - layout.Metrics.Width) * 0.5f,
                    r.Top + (r.Height - layout.Metrics.Height) * 0.5f);
            }
            catch { }
        }

        private static void DrawCenteredOutlinedTextRaw(IFont mainFont, IFont outlineFont, string text, RectangleF r)
        {
            if (string.IsNullOrEmpty(text))
                return;

            IFont outline = outlineFont ?? mainFont;
            IFont main = mainFont ?? outline;
            if (outline != null)
            {
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left - 2f, r.Top, r.Width, r.Height));
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left + 2f, r.Top, r.Width, r.Height));
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left, r.Top - 2f, r.Width, r.Height));
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left, r.Top + 2f, r.Width, r.Height));
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left - 1f, r.Top - 1f, r.Width, r.Height));
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left + 1f, r.Top - 1f, r.Width, r.Height));
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left - 1f, r.Top + 1f, r.Width, r.Height));
                DrawCenteredTextRaw(outline, text, new RectangleF(r.Left + 1f, r.Top + 1f, r.Width, r.Height));
            }

            if (main != null)
                DrawCenteredTextRaw(main, text, r);
        }


        private void DrawOutlinedFittedText(
            IFont primaryFont,
            IFont primaryOutline,
            IFont fallbackFont,
            IFont fallbackOutline,
            string text,
            float x,
            float y,
            float maxWidth)
        {
            text = DisplayText(text);
            if (string.IsNullOrEmpty(text) || maxWidth <= 1f)
                return;

            IFont font = primaryFont ?? fallbackFont;
            IFont outline = primaryOutline ?? fallbackOutline ?? font;

            if (!TextFitsWidth(font, text, maxWidth))
            {
                font = fallbackFont ?? font;
                outline = fallbackOutline ?? outline ?? font;
            }

            if (!TextFitsWidth(font, text, maxWidth))
            {
                font = _fButtonTiny ?? font;
                outline = _fButtonTinyShadow ?? outline ?? font;
            }

            string fitted = FitTextToWidth(font, text, maxWidth);
            DrawOutlinedTextAtRaw(font, outline, fitted, x, y);
        }

        private void DrawLeftFittedText(IFont primaryFont, IFont fallbackFont, string text, RectangleF bounds)
        {
            text = DisplayText(text);
            if (string.IsNullOrWhiteSpace(text) || bounds.Width <= 1f || bounds.Height <= 1f)
                return;

            IFont font = primaryFont ?? fallbackFont;
            if (!TextFitsWidth(font, text, bounds.Width))
                font = fallbackFont ?? font;
            if (!TextFitsWidth(font, text, bounds.Width))
                font = _fButtonTiny ?? font;

            string fitted = FitTextToWidth(font, text, bounds.Width);
            if (font == null || string.IsNullOrEmpty(fitted))
                return;

            try
            {
                var layout = font.GetTextLayout(fitted);
                font.DrawText(layout, bounds.Left, bounds.Top + Math.Max(0f, (bounds.Height - layout.Metrics.Height) * 0.5f));
            }
            catch { }
        }

        private void DrawOutlinedTextAtRaw(IFont mainFont, IFont outlineFont, string text, float x, float y)
        {
            if (string.IsNullOrEmpty(text))
                return;

            IFont outline = outlineFont ?? mainFont;
            IFont main = mainFont ?? outline;
            if (outline != null)
            {
                outline.DrawText(text, x - 2f, y); outline.DrawText(text, x + 2f, y);
                outline.DrawText(text, x, y - 2f); outline.DrawText(text, x, y + 2f);
                outline.DrawText(text, x - 1f, y - 1f); outline.DrawText(text, x + 1f, y - 1f);
                outline.DrawText(text, x - 1f, y + 1f); outline.DrawText(text, x + 1f, y + 1f);
            }
            if (main != null)
                main.DrawText(text, x, y);
        }

        private void DrawOutlinedTextAt(IFont mainFont, IFont outlineFont, string text, float x, float y)
        {
            text = DisplayText(text);
            if (string.IsNullOrEmpty(text)) return;
            IFont outline = outlineFont ?? mainFont;
            IFont main    = mainFont    ?? outline;
            if (outline != null)
            {
                outline.DrawText(text, x - 2f, y); outline.DrawText(text, x + 2f, y);
                outline.DrawText(text, x, y - 2f); outline.DrawText(text, x, y + 2f);
                outline.DrawText(text, x - 1f, y - 1f); outline.DrawText(text, x + 1f, y - 1f);
                outline.DrawText(text, x - 1f, y + 1f); outline.DrawText(text, x + 1f, y + 1f);
            }
            if (main != null) main.DrawText(text, x, y);
        }

        private void DrawCenteredTextExact(IFont font, string text, RectangleF r)
        {
            text = DisplayText(text);
            if (font == null || string.IsNullOrEmpty(text)) return;
            try
            {
                var tl = font.GetTextLayout(text);
                font.DrawText(tl,
                    r.Left + (r.Width  - tl.Metrics.Width)  * 0.5f,
                    r.Top  + (r.Height - tl.Metrics.Height) * 0.5f);
            }
            catch { }
        }

        private void DrawCenteredOutlinedTextExact(IFont mainFont, IFont outlineFont, string text, RectangleF r)
        {
            if (string.IsNullOrEmpty(text)) return;
            IFont outline = outlineFont ?? mainFont;
            IFont main    = mainFont    ?? outline;
            if (outline != null)
            {
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left - 2f, r.Top, r.Width, r.Height));
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left + 2f, r.Top, r.Width, r.Height));
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left, r.Top - 2f, r.Width, r.Height));
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left, r.Top + 2f, r.Width, r.Height));
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left - 1f, r.Top - 1f, r.Width, r.Height));
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left + 1f, r.Top - 1f, r.Width, r.Height));
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left - 1f, r.Top + 1f, r.Width, r.Height));
                DrawCenteredTextExact(outline, text, new RectangleF(r.Left + 1f, r.Top + 1f, r.Width, r.Height));
            }
            if (main != null) DrawCenteredTextExact(main, text, r);
        }

        private void DrawCenteredText(IFont font, string text, RectangleF r)
        {
            text = DisplayText(text);
            if (font == null || string.IsNullOrEmpty(text)) return;
            try
            {
                var tl = font.GetTextLayout(text);
                font.DrawText(tl, r.Left + (r.Width - tl.Metrics.Width) * 0.5f, r.Top + (r.Height - tl.Metrics.Height) * 0.5f - 1f);
            }
            catch { }
        }

        private static string PageLabel(MenuPageTab page)
        {
            switch (page)
            {
                case MenuPageTab.Main:    return T("menu.page.main", "MAIN");
                case MenuPageTab.Toggles: return T("menu.page.toggles", "TOGGLES");
                case MenuPageTab.Plugins: return T("menu.page.plugins", "PLUGINS");
                default:                  return T("menu.page.main", "MAIN");
            }
        }

        private static string ToggleCategoryLabel(ToggleCategory cat)
        {
            switch (cat)
            {
                case ToggleCategory.Visual:    return T("menu.category.visual", "VISUAL");
                case ToggleCategory.Macros:    return T("menu.category.macros", "MACROS");
                case ToggleCategory.TtsAlerts: return T("menu.category.tts_alerts", "TTS ALERTS");
                default:                       return cat.ToString().ToUpperInvariant();
            }
        }

        private void StepPage(int dir)
        {
            int idx = Array.IndexOf(MenuPageOrder, _activePage);
            if (idx < 0) idx = 0;

            idx = (idx + dir + MenuPageOrder.Length) % MenuPageOrder.Length;
            _activePage = MenuPageOrder[idx];

            _scroll = 0;
            _autoGemSpecificExpanded = false;  // collapse on page change
            _macrosScroll = 0;
            MarkRowsDirty();
            RequestPluginCacheRefresh();
            SaveSettings();
        }

        private static MenuPageTab NormalizeMenuPage(MenuPageTab page)
        {
            switch (page)
            {
                case MenuPageTab.Main:
                case MenuPageTab.Toggles:
                case MenuPageTab.Plugins:
                    return page;

                default:
                    return MenuPageTab.Main;
            }
        }

        private static MenuPageTab ParseMenuPageSetting(string value, int loadedSettingsVersion)
        {
            string s = (value ?? string.Empty).Trim();

            if (s.Length == 0)
                return MenuPageTab.Main;

            if (string.Equals(s, "Main", StringComparison.OrdinalIgnoreCase))
                return MenuPageTab.Main;

            if (string.Equals(s, "Toggles", StringComparison.OrdinalIgnoreCase))
                return MenuPageTab.Toggles;

            if (string.Equals(s, "Plugins", StringComparison.OrdinalIgnoreCase))
                return MenuPageTab.Plugins;

            // Settings page was removed - redirect to Main
            if (string.Equals(s, "Settings", StringComparison.OrdinalIgnoreCase))
                return MenuPageTab.Main;

            // Retired old page.
            if (string.Equals(s, "System", StringComparison.OrdinalIgnoreCase))
                return MenuPageTab.Main;

            int iv;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
            {
                // Old versions used: Plugins = 0, System = 1, Settings = 3.
                if (loadedSettingsVersion > 0 && loadedSettingsVersion < 3)
                {
                    switch (iv)
                    {
                        case 0: return MenuPageTab.Plugins;
                        case 1: return MenuPageTab.Main;
                        case 3: return MenuPageTab.Main;  // Settings retired
                        default: return MenuPageTab.Main;
                    }
                }

                switch (iv)
                {
                    case 0: return MenuPageTab.Main;
                    case 1: return MenuPageTab.Toggles;
                    case 2: return MenuPageTab.Plugins;
                    case 3: return MenuPageTab.Main;  // Settings retired
                    default: return MenuPageTab.Main;
                }
            }

            MenuPageTab page;
            if (Enum.TryParse<MenuPageTab>(s, true, out page) &&
                Enum.IsDefined(typeof(MenuPageTab), page))
            {
                return NormalizeMenuPage(page);
            }

            return MenuPageTab.Main;
        }

        private static string TabLabel(ManagerTab tab)
        {
            switch (tab)
            {
                case ManagerTab.Favorites: return T("menu.tab.favorites", "Favorites");
                case ManagerTab.Combat:    return T("menu.tab.combat", "Combat");
                case ManagerTab.Rift:      return T("menu.tab.rift", "Rift");
                case ManagerTab.Items:     return T("menu.tab.items", "Items");
                case ManagerTab.Other:     return T("menu.tab.other", "Other");
                case ManagerTab.All:       return T("menu.tab.all", "All");
                default:                   return tab.ToString();
            }
        }

        private void OpenMenu()
        {
            if (_visible) return;

            ReleaseLeftMouseForMenuBoundary();

            _visible = true;
            MarkLayoutDirty();
            _status = "MENU OPENED";
            RequestPluginCacheRefresh();
            _nextVisiblePluginRefreshTick = int.MinValue;

            LogDebug("Menu opened.");
        }

        private void CloseMenu()
        {
            if (!_visible && !_capturingHotkey) return;
            HideMenuStateOnly();
            _status = "MENU CLOSED";
            LogDebug("Menu closed.");
        }

        private void HideMenuStateOnly()
        {
            EndWaveOfLightAssistCapture();
            EndZoomAwareKeyCapture();
            EndGenMonkHotkeyCapture();
            DisposeMenuWheel();
            ReleaseLeftMouseForMenuBoundary();

            _visible = false;
            _menuClickRegions = null;
            MarkLayoutDirty();
            _editMode = false;
            _capturingHotkey = false;
            _capturingHudHotkeyIdx = -1;
            _ttsCustomMessageHotkeyCaptureIndex = -1;
            _zbarbAutoSnapHotkeyCapture = false;
            _autoLootPauseHotkeyCapture = false;
            _playerCoeHotkeyCapture = false; _playerBuffsHotkeyCapture = false;
            _playerCoeElementHotkeyCapture = false;
            _partyInspectorHotkeyCapture = false;
            _minimapHotkeyCapture = false;
            _autoSkillKeybindCaptureSlot = -1;
            _tipsPlayerMarkerHotkeyCapture = false;
            _pestilenceRgkJuggerHotkeyCapture = false;
            _pestilenceRgkOculusHotkeyCapture = false;
            _inariusRgkJuggerHotkeyCapture = false;
            _draggingWindow = false;
            _draggingDot = false;
            _draggingScrollThumb = false;
            _draggingAutoGemSpecificScrollThumb = false;
            _draggingGlobalTtsSlider = false;
            _draggingMacrosThumb = false;
            _draggingVisualThumb = false;
            _draggingMainThumb = false;
            _menuConsumedLeftMouseDown = false;
            _hideButtonMouseDown = false;
            ClearAnySnapHotkeyCapture();
        }

        private void RunCustomTtsBroadcastHotkeys()
        {
            try
            {
                SyncTtsCustomRuntimeLists();

                bool blocked = IsTtsCustomHotkeyBlocked();

                for (int i = 0; i < _ttsCustomMessages.Count; i++)
                {
                    TtsCustomMessage msg = _ttsCustomMessages[i];

                    if (msg == null || msg.Hotkey == Key.Unknown)
                    {
                        if (i < _ttsCustomHotkeyDownLatch.Count)
                            _ttsCustomHotkeyDownLatch[i] = false;

                        continue;
                    }

                    bool down = IsTtsCustomHotkeyPhysicallyDown(msg.Hotkey);

                    if (!down)
                    {
                        _ttsCustomHotkeyDownLatch[i] = false;
                        continue;
                    }

                    if (blocked)
                    {
                        // Consume the hold while blocked so it does not fire late
                        // when chat/menu/map closes.
                        _ttsCustomHotkeyDownLatch[i] = true;
                        continue;
                    }

                    if (_ttsCustomHotkeyDownLatch[i])
                        continue;

                    _ttsCustomHotkeyDownLatch[i] = true;

                    if (!string.IsNullOrWhiteSpace(msg.Text))
                    {
                        SendTtsBroadcastChatMessage(msg.Text);
                        _ttsButtonFlashTicks["tts:hotkey-fired:" + i.ToString(CultureInfo.InvariantCulture)] = Environment.TickCount;
                    }
                }
            }
            catch
            {
            }
        }

        private bool IsTtsCustomHotkeyBlocked()
        {
            try
            {
                if (_visible)
                    return true;

                if (IsChatEntryOpen())
                    return true;

                if (IsFreeHudBlockingUiVisible())
                    return true;

                IPlugin plugin = FindPluginByTypeName("s7o_TTS_Broadcast");
                if (plugin == null || !SafePluginEnabled(plugin))
                    return true;

                return false;
            }
            catch
            {
                return true;
            }
        }

        private bool IsTtsCustomHotkeyPhysicallyDown(Key key)
        {
            try
            {
                if (key == Key.Unknown)
                    return false;

                Keys winKey = KeyToWinKeys(key);

                if (winKey != Keys.None)
                    return (GetAsyncKeyState((int)winKey) & 0x8000) != 0;

                // Fallback for keys not mapped in KeyToWinKeys.
                return ZbIsKeyDown(key, winKey);
            }
            catch
            {
                return false;
            }
        }

        private void SendTtsBroadcastChatMessage(string text)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(text))
                    return;

                string clean = SanitizeTtsCustomMessage(text);
                if (string.IsNullOrWhiteSpace(clean))
                    return;

                string payload = BuildTtsBroadcastChatCommand(clean);
                if (string.IsNullOrWhiteSpace(payload))
                    return;

                if (TrySetClipboardTextSta(payload))
                {
                    FastPasteChatLine();
                    _status = "TTS BROADCAST SENT";
                    return;
                }

                // Fallback only if clipboard paste fails.
                SendKeys.SendWait("{ENTER}");
                Thread.Sleep(15);
                SendKeys.SendWait(EscapeSendKeysText(payload));
                Thread.Sleep(15);
                SendKeys.SendWait("{ENTER}");

                _status = "TTS BROADCAST SENT";
            }
            catch
            {
                _status = "TTS BROADCAST FAILED";
            }
        }

        private void FastPasteChatLine()
        {
            try
            {
                TapVirtualKey(VK_RETURN, 8);
                Thread.Sleep(18);

                keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
                Thread.Sleep(4);

                TapVirtualKey(VK_V, 8);

                Thread.Sleep(4);
                keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero);

                Thread.Sleep(18);
                TapVirtualKey(VK_RETURN, 8);
            }
            catch
            {
                try { keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero); } catch { }
                try { keybd_event(VK_V, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero); } catch { }
                try { keybd_event(VK_RETURN, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero); } catch { }
            }
        }

        private void TapVirtualKey(byte vk, int holdMs)
        {
            try
            {
                keybd_event(vk, 0, 0, UIntPtr.Zero);
                Thread.Sleep(Math.Max(1, holdMs));
                keybd_event(vk, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero);
            }
            catch
            {
                try { keybd_event(vk, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero); } catch { }
            }
        }

        private static bool TrySetClipboardTextSta(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            bool ok = false;

            try
            {
                Thread t = new Thread(delegate()
                {
                    try
                    {
                        Clipboard.SetText(text);
                        ok = true;
                    }
                    catch
                    {
                        ok = false;
                    }
                });

                t.SetApartmentState(ApartmentState.STA);
                t.IsBackground = true;
                t.Start();
                t.Join(150);
            }
            catch
            {
                ok = false;
            }

            return ok;
        }

        private static string SanitizeTtsCustomMessage(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            text = text.Replace(TtsKeyboardFakeSpaceChar, ' ');
            text = text.Replace('\r', ' ').Replace('\n', ' ');
            text = text.Trim();

            if (text.Length > MaxTtsCustomMessageChars)
                text = text.Substring(0, MaxTtsCustomMessageChars);

            return text;
        }

        private static string NormalizeTtsCustomMessageForEditor(string text)
        {
            if (text == null)
                return string.Empty;

            // Convert old fake spaces from prior builds into normal editable spaces.
            text = text.Replace(TtsKeyboardFakeSpaceChar, ' ');

            // Do not allow line breaks inside one macro row.
            text = text.Replace('\r', ' ').Replace('\n', ' ');

            if (text.Length > MaxTtsCustomMessageChars)
                text = text.Substring(0, MaxTtsCustomMessageChars);

            // Important: do NOT Trim(). Leading/trailing/interior spaces are valid while editing.
            return text;
        }

        private string BuildTtsBroadcastChatCommand(string clean)
        {
            if (string.IsNullOrWhiteSpace(clean))
                return string.Empty;

            string normalized = NormalizeTtsDuplicateCompareText(clean);
            bool duplicate = !string.IsNullOrEmpty(normalized)
                && string.Equals(normalized, _lastTtsBroadcastNormalizedPayload, StringComparison.Ordinal);

            string suffix = string.Empty;

            if (duplicate)
            {
                _ttsBroadcastDuplicateSaltOn = !_ttsBroadcastDuplicateSaltOn;
                suffix = _ttsBroadcastDuplicateSaltOn ? TtsDuplicateLineSalt : string.Empty;
            }
            else
            {
                _ttsBroadcastDuplicateSaltOn = false;
            }

            _lastTtsBroadcastNormalizedPayload = normalized;

            return ".tts " + clean + suffix;
        }

        private static string NormalizeTtsDuplicateCompareText(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            return text
                .Replace(TtsKeyboardFakeSpaceChar, ' ')
                .Trim();
        }

        private static string EscapeSendKeysText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var sb = new StringBuilder();

            foreach (char c in text)
            {
                switch (c)
                {
                    case '+':
                    case '^':
                    case '%':
                    case '~':
                    case '(':
                    case ')':
                    case '{':
                    case '}':
                    case '[':
                    case ']':
                        sb.Append('{').Append(c).Append('}');
                        break;

                    case '\n':
                    case '\r':
                        sb.Append(' ');
                        break;

                    default:
                        sb.Append(c);
                        break;
                }
            }

            return sb.ToString();
        }

        private void SeedDefaultTtsCustomMessagesIfNeeded()
        {
            if (_ttsCustomDefaultsSeedVersion >= TtsCustomDefaultsCurrentVersion)
                return;

            string[] defaults =
            {
                "Next floor",
                "Take pylon",
                "Skip"
            };

            // Only seed into an empty list or a list that only contains blank rows.
            bool hasRealMessage = false;
            for (int i = 0; i < _ttsCustomMessages.Count; i++)
            {
                if (_ttsCustomMessages[i] != null && !string.IsNullOrWhiteSpace(_ttsCustomMessages[i].Text))
                {
                    hasRealMessage = true;
                    break;
                }
            }

            if (!hasRealMessage)
            {
                _ttsCustomMessages.Clear();

                for (int i = 0; i < defaults.Length && _ttsCustomMessages.Count < MaxTtsCustomMessages; i++)
                {
                    _ttsCustomMessages.Add(new TtsCustomMessage
                    {
                        Text = defaults[i],
                        Hotkey = Key.Unknown
                    });
                }
            }

            _ttsCustomDefaultsSeeded = true;
            _ttsCustomDefaultsSeedVersion = TtsCustomDefaultsCurrentVersion;
            SyncTtsCustomRuntimeLists();
        }

        private void TrimTtsCustomMessages()
        {
            try
            {
                while (_ttsCustomMessages.Count > MaxTtsCustomMessages)
                    _ttsCustomMessages.RemoveAt(_ttsCustomMessages.Count - 1);

                for (int i = 0; i < _ttsCustomMessages.Count; i++)
                {
                    if (_ttsCustomMessages[i] == null)
                        _ttsCustomMessages[i] = new TtsCustomMessage();

                    _ttsCustomMessages[i].Text = NormalizeTtsCustomMessageForEditor(_ttsCustomMessages[i].Text);
                }

                if (_ttsCustomMessageEditIndex >= _ttsCustomMessages.Count)
                    _ttsCustomMessageEditIndex = -1;

                if (_ttsCustomMessageHotkeyCaptureIndex >= _ttsCustomMessages.Count)
                    _ttsCustomMessageHotkeyCaptureIndex = -1;

                SyncTtsCustomRuntimeLists();
            }
            catch { }
        }

        private void EnsureAtLeastOneTtsCustomMessageRowIfExpanded()
        {
            if (!_ttsBroadcastExpanded)
            {
                SyncTtsCustomRuntimeLists();
                return;
            }

            if (_ttsCustomMessages.Count <= 0)
                _ttsCustomMessages.Add(new TtsCustomMessage());

            SyncTtsCustomRuntimeLists();
        }

        private void SyncTtsCustomRuntimeLists()
        {
            try
            {
                while (_ttsCustomHotkeyDownLatch.Count < _ttsCustomMessages.Count)
                    _ttsCustomHotkeyDownLatch.Add(false);

                while (_ttsCustomHotkeyDownLatch.Count > _ttsCustomMessages.Count)
                    _ttsCustomHotkeyDownLatch.RemoveAt(_ttsCustomHotkeyDownLatch.Count - 1);
            }
            catch
            {
            }
        }

        private static string EncodeSettingText(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text))
                    return string.Empty;

                return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string DecodeSettingText(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text))
                    return string.Empty;

                return Encoding.UTF8.GetString(Convert.FromBase64String(text));
            }
            catch
            {
                return string.Empty;
            }
        }


        private bool IsChatEntryOpen()
        {
            try { return _chatEditLine != null && _chatEditLine.Visible; }
            catch { return false; }
        }

        private bool IsFreeHudBlockingUiVisible()
        {
            try
            {
                // The HUD Manager overlay itself should block gameplay hotkeys/AutoSnap.
                if (_visible)
                    return true;

                try
                {
                    if (_chatEditLine != null && _chatEditLine.Visible)
                        return true;
                }
                catch { }

                try
                {
                    if (Hud != null && Hud.Render != null)
                    {
                        if (Hud.Render.ActMapUiElement != null && Hud.Render.ActMapUiElement.Visible)
                            return true;

                        if (Hud.Render.WorldMapUiElement != null && Hud.Render.WorldMapUiElement.Visible)
                            return true;
                    }
                }
                catch { }

                return false;
            }
            catch
            {
                // Fail closed. If UI state cannot be checked, avoid firing automation/hotkeys.
                return true;
            }
        }

        private static bool IsHiddenPluginListRow(string typeName, string fullName)
        {
            string t = typeName ?? string.Empty;
            string f = fullName ?? string.Empty;

            return IsPluginNameMatch(t, f, "s7o_AutoGemUpgradeNavigator")
                || IsPluginNameMatch(t, f, "s7o_DHStrafePrimaryCustomizer")
                || IsPluginNameMatch(t, f, "s7o_MysticEnchantCustomizer")
                || IsPluginNameMatch(t, f, "s7o_KanaiCubeCustomizer");
        }

        private static bool IsPluginNameMatch(string typeName, string fullName, string wanted)
        {
            if (string.IsNullOrWhiteSpace(wanted))
                return false;

            string t = typeName ?? string.Empty;
            string f = fullName ?? string.Empty;

            return string.Equals(t, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(f, wanted, StringComparison.OrdinalIgnoreCase)
                || f.EndsWith("." + wanted, StringComparison.OrdinalIgnoreCase);
        }

        private static string CleanDisplayName(string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName)) return string.Empty;

            if (string.Equals(typeName, "s7o_DHStrafePrimaryPlugin", StringComparison.OrdinalIgnoreCase))
                return "DH Strafe";

            if (string.Equals(typeName, "s7o_DHStrafe", StringComparison.OrdinalIgnoreCase))
                return "DH Strafe";

            string s = typeName;
            if (s.StartsWith("s7o_", StringComparison.OrdinalIgnoreCase)) s = s.Substring(4);
            if (s.EndsWith("Plugin", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 6);
            if (s.EndsWith("Menu", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4) + " Menu";
            s = s.Replace('_', ' ');
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (i > 0 && char.IsUpper(c) && !char.IsWhiteSpace(s[i - 1]) && !char.IsUpper(s[i - 1])) sb.Append(' ');
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        private static string[] WrapToggleDescription(string text, int maxCharsPerLine, int maxLines)
        {
            text = DisplayText(text);
            if (string.IsNullOrWhiteSpace(text) || maxLines <= 0)
                return new string[0];

            if (text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0)
                return WrapTextApprox(text, maxCharsPerLine, maxLines);

            var result = new List<string>();
            string[] rawLines = text.Replace("\r", string.Empty).Split('\n');

            for (int i = 0; i < rawLines.Length && result.Count < maxLines; i++)
            {
                string line = (rawLines[i] ?? string.Empty).Trim();
                if (line.Length <= 0)
                    continue;

                string[] wrapped = WrapTextApprox(line, maxCharsPerLine, maxLines - result.Count);
                for (int j = 0; j < wrapped.Length && result.Count < maxLines; j++)
                    result.Add(wrapped[j]);
            }

            return result.ToArray();
        }

        private static string[] WrapTextApprox(string text, int maxCharsPerLine, int maxLines)
        {
            if (string.IsNullOrWhiteSpace(text) || maxLines <= 0)
                return new string[0];

            int maxUnits = Math.Max(8, maxCharsPerLine);
            var lines = new List<string>();
            var current = new StringBuilder();
            string[] words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int wordIndex = 0;

            while (wordIndex < words.Length && lines.Count < maxLines)
            {
                string word = words[wordIndex] ?? string.Empty;
                string candidate = current.Length == 0 ? word : current.ToString() + " " + word;

                if (VisualTextUnits(candidate) <= maxUnits)
                {
                    current.Length = 0;
                    current.Append(candidate);
                    wordIndex++;
                    continue;
                }

                if (current.Length > 0)
                {
                    lines.Add(current.ToString());
                    current.Length = 0;
                    continue;
                }

                int take = VisualPrefixLength(word, maxUnits);
                if (take <= 0) take = 1;
                lines.Add(word.Substring(0, take));
                words[wordIndex] = word.Substring(take);
                if (words[wordIndex].Length == 0)
                    wordIndex++;
            }

            if (lines.Count < maxLines && current.Length > 0)
            {
                lines.Add(current.ToString());
                current.Length = 0;
            }

            bool remaining = wordIndex < words.Length;
            if (remaining && lines.Count > 0)
            {
                string last = lines[lines.Count - 1].TrimEnd();
                while (last.Length > 0 && VisualTextUnits(last + "...") > maxUnits)
                    last = last.Substring(0, last.Length - 1).TrimEnd();
                lines[lines.Count - 1] = last + "...";
            }

            return lines.ToArray();
        }

        private static int VisualPrefixLength(string text, int maxUnits)
        {
            int units = 0;
            int i = 0;
            for (; i < text.Length; i++)
            {
                int next = units + VisualCharacterUnits(text[i]);
                if (next > maxUnits)
                    break;
                units = next;
            }
            return i;
        }

        private static int VisualTextUnits(string text)
        {
            int units = 0;
            if (string.IsNullOrEmpty(text))
                return units;

            for (int i = 0; i < text.Length; i++)
                units += VisualCharacterUnits(text[i]);
            return units;
        }

        private static int VisualCharacterUnits(char c)
        {
            // CJK, Hangul, full-width forms, and broad uppercase glyphs need more room.
            if (c >= 0x2E80 || c == 'W' || c == 'M')
                return 2;
            return 1;
        }

        private const float ToggleDescriptionSafetyGap = 150f;

        private static int ApproxCharsForToggleDescription(float textColumnWidth)
        {
            // Conservative universal wrap rule for bold outlined TOGGLES descriptions.
            float safeWidth = Math.Max(40f, textColumnWidth - ToggleDescriptionSafetyGap);
            // 7.4f is intentionally conservative for bold outlined Tahoma ~9.2pt.
            return ApproxCharsForWidth(safeWidth, 7.4f);
        }

        private static int ApproxCharsForWidth(float width, float avgCharWidth)
        {
            if (avgCharWidth <= 0f)
                avgCharWidth = 5.5f;

            return Math.Max(8, (int)Math.Floor(width / avgCharWidth));
        }

        private static string Trim(string s, int max)
        {
            s = DisplayText(s);
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (max <= 3 || s.Length <= max) return s;
            return s.Substring(0, max - 3) + "...";
        }

        private static bool FullyInsideViewport(RectangleF r, RectangleF viewport)
        {
            return r.Left >= viewport.Left
                && r.Right <= viewport.Right
                && r.Top >= viewport.Top
                && r.Bottom <= viewport.Bottom;
        }

        private static bool Contains(RectangleF r, float x, float y)
        {
            return x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;
        }

        private static bool Contains(RectangleF r, float x, float y, float inflate)
        {
            if (r.Width <= 0f || r.Height <= 0f) return false;

            return x >= r.Left - inflate &&
                   x <= r.Right + inflate &&
                   y >= r.Top - inflate &&
                   y <= r.Bottom + inflate;
        }

        private void EnsureResources()
        {
            if (_resourcesReady) return;
            _resourcesReady = true;

            _bMenuPointerCenter = Hud.Render.CreateBrush(255, 255, 55, 64, 0);
            _bMenuPointerIcon = Hud.Render.CreateBrush(255, 245, 248, 255, 1.4f);
            _bMenuPointerRing = Hud.Render.CreateBrush(145, 78, 255, 124, 2.2f);
            _bShadow      = Hud.Render.CreateBrush(165, 0, 0, 0, 0);
            _bFrame       = Hud.Render.CreateBrush(230, 36, 42, 46, 0);
            _bFrameBorder = Hud.Render.CreateBrush(255, 48, 180, 60, 1.4f);
            _bInner       = Hud.Render.CreateBrush(215, 42, 48, 54, 0);
            _bTitle       = Hud.Render.CreateBrush(235, 18, 58, 20, 0);
            _bPane        = Hud.Render.CreateBrush(170, 35, 41, 46, 0);
            _bPaneBorder  = Hud.Render.CreateBrush(140, 120, 126, 132, 1.0f);
            _bRow         = Hud.Render.CreateBrush(205, 47, 54, 61, 0);
            _bRowAlt      = Hud.Render.CreateBrush(225, 39, 46, 53, 0);

            _bBtnNormalTop    = Hud.Render.CreateBrush(245, 58, 66, 74, 0);
            _bBtnNormalBottom = Hud.Render.CreateBrush(245, 24, 30, 36, 0);
            _bBtnActiveTop    = Hud.Render.CreateBrush(250, 48, 150, 58, 0);
            _bBtnActiveBottom = Hud.Render.CreateBrush(250, 12, 74, 24, 0);
            _bBtnDangerTop    = Hud.Render.CreateBrush(245, 142, 48, 48, 0);
            _bBtnDangerBottom = Hud.Render.CreateBrush(245, 62, 16, 16, 0);
            _bBtnDangerFlashTop    = Hud.Render.CreateBrush(255, 235, 78, 78, 0);
            _bBtnDangerFlashBottom = Hud.Render.CreateBrush(255, 122, 20, 20, 0);
            _bBtnGloss        = Hud.Render.CreateBrush(20, 255, 255, 255, 0);
            _bBtnEdge         = Hud.Render.CreateBrush(255, 4, 6, 8, 1.35f);

            _bToggleOffTop    = Hud.Render.CreateBrush(245, 96, 102, 110, 0);
            _bToggleOffBottom = Hud.Render.CreateBrush(245, 42, 46, 52, 0);
            _bToggleOnTop     = Hud.Render.CreateBrush(250, 118, 242, 92, 0);
            _bToggleOnBottom  = Hud.Render.CreateBrush(250, 24, 120, 34, 0);
            _bToggleEdge      = Hud.Render.CreateBrush(240, 12, 15, 18, 1.1f);

            _bStarOnTop     = Hud.Render.CreateBrush(245, 250, 210, 72, 0);
            _bStarOnBottom  = Hud.Render.CreateBrush(245, 150, 105, 20, 0);
            _bStarOffTop    = Hud.Render.CreateBrush(245, 92, 98, 106, 0);
            _bStarOffBottom = Hud.Render.CreateBrush(245, 42, 46, 52, 0);

            _bScrollTrackSolid       = Hud.Render.CreateBrush(235, 12, 56, 22, 0);    // dark green track bar
            _bScrollThumbGreen       = Hud.Render.CreateBrush(255, 165, 175, 182, 0); // light grey slider thumb
            _bScrollThumbGreenActive = Hud.Render.CreateBrush(255, 72, 230, 96, 0);   // bright green on drag
            _bScrollBorder           = Hud.Render.CreateBrush(255, 8, 22, 10, 1.4f);  // dark green outline stroke

            _bGlowOuter   = Hud.Render.CreateBrush(55,  80, 255, 110, 3.5f);
            _bGlowInner   = Hud.Render.CreateBrush(110, 100, 255, 140, 2.0f);
            _bPaneCover   = Hud.Render.CreateBrush(255, 35,  41,  46,  0);   // opaque pane bg for scroll edge masking

            _bDotHalo       = Hud.Render.CreateBrush(55, 70, 235, 90, 0);
            _bDotFill       = Hud.Render.CreateBrush(245, 205, 42, 42, 0);
            _bDotFillOpen   = Hud.Render.CreateBrush(245, 88, 230, 84, 0);
            _bDotShadow     = Hud.Render.CreateBrush(185, 95, 14, 14, 0);
            _bDotShadowOpen = Hud.Render.CreateBrush(185, 12, 105, 28, 0);
            _bDotRim        = Hud.Render.CreateBrush(245, 0, 0, 0, 3.6f);
            _bDotSpec       = Hud.Render.CreateBrush(130, 255, 255, 255, 0);
            _bDotHot        = Hud.Render.CreateBrush(210, 255, 255, 255, 0);
            _bEditDash      = Hud.Render.CreateBrush(225, 120, 210, 255, 1.2f);
            _bTextDimBg     = Hud.Render.CreateBrush(120, 24, 30, 35, 0);
            _bChangelogDim  = Hud.Render.CreateBrush(165, 0, 0, 0, 0);

            _bPreviewBlack = Hud.Render.CreateBrush(230, 0, 0, 0, 0);
            _bPreviewBorder = Hud.Render.CreateBrush(170, 120, 120, 120, 1.0f);
            _bPrevGreenDash = Hud.Render.CreateBrush(170, 160, 255, 160, 2.0f);
            _bPrevRedDash = Hud.Render.CreateBrush(180, 255, 50, 50, 2.0f);
            _bPrevOrangeDash = Hud.Render.CreateBrush(180, 255, 120, 35, 2.0f);
            _bPrevBlueDash = Hud.Render.CreateBrush(170, 200, 200, 255, 2.0f);
            _bPrevPurpleDash = Hud.Render.CreateBrush(170, 255, 60, 255, 2.0f);
            _xpPanelBrush = Hud.Render.CreateBrush(218, 18, 16, 19, 0);
            _xpPanelBorder = Hud.Render.CreateBrush(245, 154, 108, 48, 1.4f);
            _xpRowBrush = Hud.Render.CreateBrush(105, 72, 45, 25, 0);
            _xpResetBrush = Hud.Render.CreateBrush(255, 106, 207, 251, 1.2f);
            _xpLabelFont = Hud.Render.CreateFont("tahoma", 7.1f, 255, 226, 199, 146, false, false, true);
            _xpValueFont = Hud.Render.CreateFont("tahoma", 7.3f, 255, 106, 207, 251, true, false, true);
            _xpResetFont = Hud.Render.CreateFont("tahoma", 6.1f, 255, 255, 205, 155, false, false, true);
            _bPrevGrey = Hud.Render.CreateBrush(190, 150, 150, 150, 0);
            _bPrevYellow = Hud.Render.CreateBrush(220, 255, 220, 70, 0);
            _bPlayerCoePreviewCold = Hud.Render.CreateBrush(255, 70, 155, 255, 0);
            _bPlayerCoePreviewFire = Hud.Render.CreateBrush(255, 255, 96, 28, 0);
            _bPlayerCoePreviewPhysical = Hud.Render.CreateBrush(255, 205, 205, 205, 0);
            _bPlayerCoePreviewPoison = Hud.Render.CreateBrush(255, 80, 220, 90, 0);
            _bPlayerCoePreviewBorder = Hud.Render.CreateBrush(255, 0, 0, 0, 2.0f);
            _bPlayerCoePreviewHighlight = Hud.Render.CreateBrush(220, 255, 215, 60, 2.0f);

            _fSkillCooldown = Hud.Render.CreateFont("arial", 14.0f, 255, 255, 255, 255, true, false, 255, 0, 0, 0, true);
            _fTitle   = Hud.Render.CreateFont("tahoma", 10.5f, 255, 255, 225, 70, true, false, 145, 0, 0, 0, true);
            _fLabel   = Hud.Render.CreateFont("tahoma",  8.2f, 255, 215, 222, 226, false, false, 108, 0, 0, 0, true);
            _fSection = Hud.Render.CreateFont("tahoma",  9.5f, 255, 255, 225, 70, true, false, 125, 0, 0, 0, true);
            _fText    = Hud.Render.CreateFont("tahoma",  8.2f, 255, 215, 222, 226, false, false, 105, 0, 0, 0, true);
            _fSmall   = Hud.Render.CreateFont("tahoma",  7.2f, 255, 255, 255, 255, false, false, 112, 0, 0, 0, true);
            _fButton  = Hud.Render.CreateFont("tahoma",  7.8f, 255, 245, 248, 250, false, false, 122, 0, 0, 0, true);
            _fButtonActive = Hud.Render.CreateFont("tahoma",  7.8f, 255, 255, 225, 70, false, false, 122, 0, 0, 0, true);
            _fButtonLarge = Hud.Render.CreateFont("tahoma", 10.0f, 255, 245, 248, 250, true, false, 140, 0, 0, 0, true);
            _fButtonLargeActive = Hud.Render.CreateFont("tahoma", 10.0f, 255, 255, 225, 70, true, false, 140, 0, 0, 0, true);
            _fSmallShadow  = Hud.Render.CreateFont("tahoma",  7.2f, 245, 0, 0, 0, false, false, 0, 0, 0, 0, false);
            _fButtonShadow = Hud.Render.CreateFont("tahoma",  7.8f, 245, 0, 0, 0, false, false, 0, 0, 0, 0, false);
            _fButtonLargeShadow = Hud.Render.CreateFont("tahoma", 10.0f, 245, 0, 0, 0, true, false, 0, 0, 0, 0, false);
            _fButtonTiny = Hud.Render.CreateFont("tahoma", 6.8f, 255, 245, 248, 250, false, false, 118, 0, 0, 0, true);
            _fButtonTinyActive = Hud.Render.CreateFont("tahoma", 6.8f, 255, 255, 225, 70, false, false, 118, 0, 0, 0, true);
            _fButtonTinyShadow = Hud.Render.CreateFont("tahoma", 6.8f, 245, 0, 0, 0, false, false, 0, 0, 0, 0, false);

            _fAutoLootToastGreenFade = CreateAutoLootToastFadeFonts(88, 230, 84, 11.2f);
            _fAutoLootToastRedFade = CreateAutoLootToastFadeFonts(235, 72, 72, 11.2f);
            _fAutoLootToastShadowFade = CreateAutoLootToastFadeFonts(0, 0, 0, 11.2f);
            _fAutoLootToastGreenPop = CreateAutoLootToastPopFonts(88, 230, 84, 11.2f);
            _fAutoLootToastRedPop = CreateAutoLootToastPopFonts(235, 72, 72, 11.2f);
            _fAutoLootToastShadowPop = CreateAutoLootToastPopFonts(0, 0, 0, 11.2f);

            // Local row fonts for larger TOGGLES rows — not used globally.
            _fRowTitle = Hud.Render.CreateFont("tahoma", 9.8f, 255, 255, 225, 70, true, false, 145, 0, 0, 0, true);
            _fRowText  = Hud.Render.CreateFont("tahoma", 9.2f, 255, 235, 242, 246, true, false, 135, 0, 0, 0, true);

            _fRowTitleShadow = Hud.Render.CreateFont("tahoma", 9.8f, 245, 0, 0, 0, true, false, 0, 0, 0, 0, false);
            _fRowTextShadow  = Hud.Render.CreateFont("tahoma", 9.2f, 245, 0, 0, 0, true, false, 0, 0, 0, 0, false);

            _fStar       = Hud.Render.CreateFont("tahoma", 9.4f, 255, 255, 225, 70, true, false, 140, 0, 0, 0, true);
            _fStarShadow = Hud.Render.CreateFont("tahoma", 9.4f, 245, 0, 0, 0, true, false, 0, 0, 0, 0, false);
            EnsureVisualPickerBrushes();
        }

        private IFont[] CreateAutoLootToastFadeFonts(int r, int g, int b, float size)
        {
            var fonts = new IFont[11];
            float fontSize = Math.Max(6.0f, size);
            for (int i = 0; i < fonts.Length; i++)
            {
                int alpha = (int)Math.Round(255.0d * i / 10.0d);
                fonts[i] = Hud.Render.CreateFont("tahoma", fontSize, alpha, r, g, b, true, false, false);
            }
            return fonts;
        }

        private IFont[] CreateAutoLootToastPopFonts(int r, int g, int b, float size)
        {
            var fonts = new IFont[21];
            float min = Math.Max(6.0f, size);
            float max = min * 1.45f;
            for (int i = 0; i < fonts.Length; i++)
                fonts[i] = Hud.Render.CreateFont("tahoma", min + ((max - min) * i / (fonts.Length - 1)), 255, r, g, b, true, false, false);
            return fonts;
        }

        // ── AutoSnap runtime helpers ─────────────────────────────────────────────
        private void RefreshAutoSnapSkillCache()
        {
            try
            {
                if (Hud.Game == null || Hud.Game.Me == null || Hud.Game.Me.Powers == null)
                    return;

                for (int i = 0; i < _asSkills.Length; i++)
                    _asSkills[i] = null;

                foreach (var skill in Hud.Game.Me.Powers.SkillSlots)
                {
                    if (skill == null)
                        continue;

                    switch (skill.Key)
                    {
                        case ActionKey.Skill1:
                            _asSkills[0] = skill;
                            break;

                        case ActionKey.Skill2:
                            _asSkills[1] = skill;
                            break;

                        case ActionKey.Skill3:
                            _asSkills[2] = skill;
                            break;

                        case ActionKey.Skill4:
                            _asSkills[3] = skill;
                            break;

                        case ActionKey.LeftSkill:
                            _asSkills[4] = skill;
                            break;

                        case ActionKey.RightSkill:
                            _asSkills[5] = skill;
                            break;
                    }
                }
            }
            catch { }
        }

        private bool GetAnyAutoSnapSlotEnabled(int slot)
        {
            if (slot < 0 || slot >= _asEnabled.Length) return false;
            return _asEnabled[slot];
        }

        private void ToggleAnyAutoSnapSlot(int slot)
        {
            if (slot < 0 || slot >= _asEnabled.Length) return;
            _asEnabled[slot] = !_asEnabled[slot];
        }

        private bool SkipAnyAutoSnap()
        {
            try
            {
                var g = Hud.Game;
                if (g == null || !g.IsInGame || g.IsLoading || g.IsPaused) return true;
                var me = g.Me;
                if (me == null || me.IsDead) return true;
                if (!Hud.Window.IsForeground) return true;
                if (AnySnapHasTypingOrBlockingUi()) return true;
                return false;
            }
            catch { return true; }
        }

        private void AnySnapSetLeftStandStill(bool shouldHold)
        {
            try
            {
                const byte VK_SHIFT = 0x10;
                if (shouldHold)
                {
                    if (_asLeftStandStillOwned) return;
                    keybd_event(VK_SHIFT, 0, 0, UIntPtr.Zero);
                    _asLeftStandStillOwned = true;
                }
                else
                {
                    if (!_asLeftStandStillOwned) return;
                    keybd_event(VK_SHIFT, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero);
                    _asLeftStandStillOwned = false;
                }
            }
            catch
            {
                if (!shouldHold) _asLeftStandStillOwned = false;
            }
        }

        private float AnySnapGetLeftStandStillRangeYards()
        {
            try
            {
                bool meleeMode = _autoSnapMode == 0;
                float configured = Math.Max(0f, meleeMode ? _autoSnapMeleeRangeYards : _autoSnapRangedRangeYards);
                return (configured > 0f) ? configured : 15f;
            }
            catch { return 15f; }
        }

        private bool AnySnapShouldHoldLeftStandStill(ActionKey heldKey, IMonster target)
        {
            try
            {
                if (heldKey != ActionKey.LeftSkill) return false;
                if (!_autoSnapLeftClickForceStandStill) return false;
                if (target == null || !target.IsAlive) return false;

                bool meleeMode = _autoSnapMode == 0;
                if (!meleeMode) return true;

                float engage = AnySnapGetLeftStandStillRangeYards();
                float dist = (float)target.CentralXyDistanceToMe;
                return dist <= engage;
            }
            catch { return false; }
        }

        private void ClearAnySnapHotkeyCapture()
        {
            if (_asHotkeyCaptureActive == null) return;
            for (int i = 0; i < _asHotkeyCaptureActive.Length; i++) _asHotkeyCaptureActive[i] = false;
        }

        private void SetAnySnapHotkey(int slot, Key k, string forcedLabel = null)
        {
            SetAnySnapHotkeyInput(slot, HotkeyInputType.Keyboard, k, KeyToWinKeys(k), forcedLabel);
        }

        private void SetAnySnapHotkeyInput(int slot, HotkeyInputType type, Key k, Keys winKey, string forcedLabel = null)
        {
            if (slot < 0 || slot >= _asHotkeyKeys.Length) return;
            _asHotkeyInputTypes[slot] = type;
            _asHotkeyKeys[slot] = (type == HotkeyInputType.Keyboard) ? k : Key.Unknown;
            _asHotkeyWinKeys[slot] = (type == HotkeyInputType.Keyboard) ? winKey : Keys.None;
            _asHotkeyLabels[slot] = string.IsNullOrWhiteSpace(forcedLabel) ? (type == HotkeyInputType.Keyboard ? CaptureKeyLabel(k) : HotkeyInputLabel(type)) : forcedLabel;
        }

        private bool AnySnapHasTypingOrBlockingUi()
        {
            try
            {
                return IsFreeHudBlockingUiVisible();
            }
            catch
            {
                return true;
            }
        }

        private bool AnySnapHotkeysCanHandle()
        {
            try
            {
                var g = Hud.Game;
                if (!_asHotkeysEnabled) return false;
                if (g == null || !g.IsInGame || g.IsLoading || g.IsPaused) return false;
                var me = g.Me;
                if (me == null || me.IsDead) return false;
                if (!Hud.Window.IsForeground) return false;
                if (AnySnapHasTypingOrBlockingUi()) return false;
                return true;
            }
            catch { return false; }
        }

        private bool AnySnapHotkeyOnlyActive()
        {
            return _asHotkeysEnabled && _asHotkeysOnly;
        }

        private bool AnySnapTryGetHotkeySlotByPressedKey(Key key, out int slot)
        {
            slot = -1;
            if (!_asHotkeysEnabled || _asHotkeyKeys == null) return false;
            for (int i = 0; i < _asHotkeyKeys.Length; i++)
            {
                if (!_asEnabled[i]) continue;
                if (key == _asHotkeyKeys[i]) { slot = i; return true; }
                // Windows key fallback for layout-sensitive keys
                try
                {
                    if (_asHotkeyWinKeys != null && i < _asHotkeyWinKeys.Length &&
                        _asHotkeyWinKeys[i] != Keys.None && Hud.Input != null &&
                        Hud.Input.IsKeyDown(_asHotkeyWinKeys[i]))
                    { slot = i; return true; }
                }
                catch { }
            }
            return false;
        }

        private bool AnySnapIsHotkeyDown(int slot)
        {
            try
            {
                if (slot < 0 || slot >= _asHotkeyKeys.Length) return false;
                if (!_asEnabled[slot]) return false;
                return IsAssignedHotkeyDown(_asHotkeyInputTypes[slot], _asHotkeyKeys[slot], _asHotkeyWinKeys[slot]);
            }
            catch { return false; }
        }

        private void AnySnapQueueHotkeyRequest(int slot, int tick, float cursorX, float cursorY)
        {
            if (slot < 0 || slot >= _asSkills.Length)
                return;

            ActionKey action = AnySnapGetActionForSlot(slot);
            if (action == ActionKey.Unknown)
                return;

            _asHotkeyRequestPending = true;
            _asHotkeyRequestSlot = slot;
            _asHotkeyRequestTick = tick;
            _asHotkeyRequestCursorX = cursorX;
            _asHotkeyRequestCursorY = cursorY;

            if (_asHotkeyPressStartTick <= 0)
            {
                _asHotkeyPressStartTick = tick;
                _asHotkeySavedX = cursorX;
                _asHotkeySavedY = cursorY;
            }
        }


        private void AnySnapResetHotkeyHoldState()
        {
            try
            {
                for (int i = 0; i < _asHotkeyHoldStartTick.Length; i++)
                {
                    _asHotkeyHoldStartTick[i] = -1000000;
                    _asHotkeyLastRepeatTick[i] = 0;
                }
                if (_asHotkeyDownPrev != null)
                    for (int i = 0; i < _asHotkeyDownPrev.Length; i++)
                        _asHotkeyDownPrev[i] = false;
            }
            catch { }
        }

        private void AnySnapResetHotkeyHoldState(int slot)
        {
            try
            {
                if (slot >= 0 && slot < _asHotkeyHoldStartTick.Length)  _asHotkeyHoldStartTick[slot]  = -1000000;
                if (slot >= 0 && slot < _asHotkeyLastRepeatTick.Length) _asHotkeyLastRepeatTick[slot] = 0;
                if (_asHotkeyDownPrev != null && slot >= 0 && slot < _asHotkeyDownPrev.Length)
                    _asHotkeyDownPrev[slot] = false;
            }
            catch { }
        }

        private void AnySnapHotkeyResetTransient()
        {
            AnySnapForceSyntheticRelease();

            _asHotkeyRequestPending = false;
            _asHotkeyRequestSlot = -1;
            _asHotkeyRequestTick = 0;

            _asHotkeyCastPending = false;
            _asHotkeyCastTick = 0;
            _asHotkeyCastAction = ActionKey.Unknown;

            _asHotkeyRestorePending = false;
            _asHotkeyRestoreTick = 0;

            _asReleaseRestorePending = false;
            _asReleaseRestoreSlot = -1;
            _asReleaseRestorePressStartTick = 0;
            _asReleaseRestoreX = 0f;
            _asReleaseRestoreY = 0f;

            _asHotkeyActiveSlot = -1;
            _asHotkeyAimX = 0f;
            _asHotkeyAimY = 0f;
        }


        private void AnySnapHotkeyOnPress(int slot, int tick)
        {
            if (slot < 0 || slot >= _asHotkeyHoldStartTick.Length) return;
            if (_asHotkeyHoldStartTick[slot] <= -999000)
                _asHotkeyHoldStartTick[slot] = tick;
            _asHotkeyLastRepeatTick[slot] = tick;

            try
            {
                _asHotkeyPressStartTick = tick;
                _asHotkeySavedX = Hud.Window.CursorX;
                _asHotkeySavedY = Hud.Window.CursorY;
            }
            catch
            {
                _asHotkeyPressStartTick = tick;
                _asHotkeySavedX = 0f;
                _asHotkeySavedY = 0f;
            }

            if (!_asHotkeyRequestPending && !_asHotkeyCastPending && !_asSyntheticReleasePending)
            {
                try { AnySnapQueueHotkeyRequest(slot, tick, Hud.Window.CursorX, Hud.Window.CursorY); }
                catch { }
            }
        }


        private static ActionKey AnySnapSlotToActionKey(int slot)
        {
            switch (slot)
            {
                case 0: return ActionKey.Skill1;
                case 1: return ActionKey.Skill2;
                case 2: return ActionKey.Skill3;
                case 3: return ActionKey.Skill4;
                case 4: return ActionKey.LeftSkill;
                case 5: return ActionKey.RightSkill;
                default: return ActionKey.Unknown;
            }
        }

        private ActionKey AnySnapGetActionForSlot(int slot)
        {
            if (slot < 0 || slot >= 6)
                return ActionKey.Unknown;

            try
            {
                if (_asSkills != null && slot < _asSkills.Length && _asSkills[slot] != null)
                    return _asSkills[slot].Key;
            }
            catch { }

            return AnySnapSlotToActionKey(slot);
        }

        private bool AnySnapHotkeyBeginAction(ActionKey key)
        {
            try
            {
                if (_asSyntheticReleasePending || key == ActionKey.Unknown)
                    return false;

                AnySnapSuppressHeldActionEcho(key);

                switch (key)
                {
                    case ActionKey.Skill1:
                        keybd_event(0x31, 0, 0, UIntPtr.Zero);
                        break;

                    case ActionKey.Skill2:
                        keybd_event(0x32, 0, 0, UIntPtr.Zero);
                        break;

                    case ActionKey.Skill3:
                        keybd_event(0x33, 0, 0, UIntPtr.Zero);
                        break;

                    case ActionKey.Skill4:
                        keybd_event(0x34, 0, 0, UIntPtr.Zero);
                        break;

                    case ActionKey.LeftSkill:
                        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                        break;

                    case ActionKey.RightSkill:
                        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
                        break;

                    default:
                        return false;
                }

                _asSyntheticReleasePending = true;
                _asSyntheticReleaseAction = key;
                _asSyntheticReleaseAtMs = unchecked(Environment.TickCount + AnySnapSyntheticHoldMs);
                return true;
            }
            catch
            {
                AnySnapForceSyntheticRelease();
                return false;
            }
        }

        private void AnySnapReleaseSyntheticAction(ActionKey key)
        {
            try
            {
                switch (key)
                {
                    case ActionKey.Skill1:
                        keybd_event(0x31, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero);
                        break;

                    case ActionKey.Skill2:
                        keybd_event(0x32, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero);
                        break;

                    case ActionKey.Skill3:
                        keybd_event(0x33, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero);
                        break;

                    case ActionKey.Skill4:
                        keybd_event(0x34, 0, KEYEVENTF_KEYUP_SIMPLE, UIntPtr.Zero);
                        break;

                    case ActionKey.LeftSkill:
                        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        break;

                    case ActionKey.RightSkill:
                        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                        break;
                }
            }
            catch { }
        }

        private void AnySnapForceSyntheticRelease()
        {
            if (!_asSyntheticReleasePending)
                return;

            ActionKey action = _asSyntheticReleaseAction;
            _asSyntheticReleasePending = false;
            _asSyntheticReleaseAction = ActionKey.Unknown;
            _asSyntheticReleaseAtMs = int.MinValue;

            AnySnapReleaseSyntheticAction(action);
        }

        private void AnySnapProcessSyntheticRelease()
        {
            if (!_asSyntheticReleasePending)
                return;

            int now = Environment.TickCount;
            if (_asSyntheticReleaseAtMs != int.MinValue &&
                unchecked(now - _asSyntheticReleaseAtMs) < 0)
                return;

            ActionKey action = _asSyntheticReleaseAction;
            _asSyntheticReleasePending = false;
            _asSyntheticReleaseAction = ActionKey.Unknown;
            _asSyntheticReleaseAtMs = int.MinValue;
            AnySnapReleaseSyntheticAction(action);

            if (_autoSnapRestoreCursor && _asHotkeyPressStartTick > 0)
            {
                _asReleaseRestorePending = true;
                _asReleaseRestoreSlot = _asHotkeyActiveSlot;
                _asReleaseRestorePressStartTick = _asHotkeyPressStartTick;
                _asReleaseRestoreX = _asHotkeySavedX;
                _asReleaseRestoreY = _asHotkeySavedY;
            }
        }

        private int AnySnapCurrentTick()
        {
            try { return Hud.Game != null ? Hud.Game.CurrentGameTick : Environment.TickCount; }
            catch { return Environment.TickCount; }
        }

        private void AnySnapSuppressHeldActionEcho(ActionKey key)
        {
            try
            {
                if (key == ActionKey.Unknown)
                    return;

                int tick = AnySnapCurrentTick();
                _asSuppressHeldActionKey = key;
                _asSuppressHeldActionUntilTick = unchecked(tick + AnySnapSyntheticActionEchoSuppressTicks);
            }
            catch { }
        }

        private bool AnySnapIsHeldActionEchoSuppressed(ActionKey key)
        {
            try
            {
                if (key == ActionKey.Unknown || key != _asSuppressHeldActionKey)
                    return false;

                if (_asSuppressHeldActionUntilTick == 0)
                    return false;

                int tick = AnySnapCurrentTick();
                if (unchecked(tick - _asSuppressHeldActionUntilTick) < 0)
                    return true;

                _asSuppressHeldActionKey = ActionKey.Unknown;
                _asSuppressHeldActionUntilTick = 0;
            }
            catch { }

            return false;
        }

        private void AnySnapClearRestoreTracking()
        {
            _asRestoreTrackActive = false;
            _asRestoreWasMoved = false;
            _asRestoreStartTick = 0;
            _asRestoreSavedX = 0f;
            _asRestoreSavedY = 0f;
            _asRestoreKey = ActionKey.Unknown;
        }

        private void AnySnapClearAllRestoreState()
        {
            AnySnapClearRestoreTracking();

            _asHotkeyRestorePending = false;
            _asHotkeyRestoreTick = 0;

            _asReleaseRestorePending = false;
            _asReleaseRestoreSlot = -1;
            _asReleaseRestorePressStartTick = 0;
            _asReleaseRestoreX = 0f;
            _asReleaseRestoreY = 0f;

            _asHotkeyPressStartTick = 0;
            _asHotkeySavedX = 0f;
            _asHotkeySavedY = 0f;
            _asHotkeyAimX = 0f;
            _asHotkeyAimY = 0f;
        }


        private void AnySnapBeginRestoreTracking(ActionKey heldKey, int tick)
        {
            if (!_autoSnapRestoreCursor) { AnySnapClearRestoreTracking(); return; }
            if (_asRestoreTrackActive && _asRestoreKey == heldKey) return;

            _asRestoreTrackActive = true;
            _asRestoreWasMoved = false;
            _asRestoreStartTick = tick;
            _asRestoreKey = heldKey;
            try
            {
                _asRestoreSavedX = Hud.Window.CursorX;
                _asRestoreSavedY = Hud.Window.CursorY;
            }
            catch
            {
                _asRestoreSavedX = 0f;
                _asRestoreSavedY = 0f;
            }
        }

        private void AnySnapOnCursorMovedByPlugin()
        {
            if (_asRestoreTrackActive)
                _asRestoreWasMoved = true;
        }

        private bool AnySnapAnyHotkeyHeld()
        {
            try
            {
                for (int i = 0; i < _asHotkeyKeys.Length; i++)
                    if (AnySnapIsHotkeyDown(i)) return true;
            }
            catch { }
            return false;
        }

        private void AnySnapMoveCursor(float x, float y)
        {
            try
            {
                float w = 1920f;
                float h = 1080f;

                try
                {
                    if (Hud != null && Hud.Window != null)
                    {
                        w = Hud.Window.Size.Width;
                        h = Hud.Window.Size.Height;
                    }
                }
                catch { }

                x = Math.Max(0f, Math.Min(w - 1f, x));
                y = Math.Max(0f, Math.Min(h - 1f, y));

                long screenX = (long)Math.Round(x) + Hud.Window.Offset.X;
                long screenY = (long)Math.Round(y) + Hud.Window.Offset.Y;
                if (screenX < int.MinValue || screenX > int.MaxValue ||
                    screenY < int.MinValue || screenY > int.MaxValue)
                    return;

                SetCursorPos((int)screenX, (int)screenY);
            }
            catch { }
        }

        private void AnySnapRestoreCursor(float x, float y)
        {
            AnySnapMoveCursor(x, y);
        }


        private void AnySnapProcessReleaseRestore(int tick)
        {
            if (!_asReleaseRestorePending)
                return;

            bool stillHeld = false;

            try
            {
                if (_asReleaseRestoreSlot >= 0)
                    stillHeld = AnySnapIsHotkeyDown(_asReleaseRestoreSlot);
                else
                    stillHeld = AnySnapAnyHotkeyHeld();
            }
            catch { }

            int heldTicks = (_asReleaseRestorePressStartTick > 0)
                ? Math.Max(0, tick - _asReleaseRestorePressStartTick)
                : int.MaxValue;

            // Long hold / channeling behavior:
            // After the tolerance window expires, abandon restore and let cursor stick.
            if (stillHeld)
            {
                if (heldTicks > AnySnapRestoreCursorMaxHoldTicks)
                {
                    _asReleaseRestorePending = false;
                    _asReleaseRestoreSlot = -1;
                    _asReleaseRestorePressStartTick = 0;
                }

                return;
            }

            try
            {
                if (_autoSnapRestoreCursor && heldTicks <= AnySnapRestoreCursorMaxHoldTicks)
                {
                    float dx = _asReleaseRestoreX - Hud.Window.CursorX;
                    float dy = _asReleaseRestoreY - Hud.Window.CursorY;

                    if ((dx * dx + dy * dy) >= AnySnapRestoreMinMovePxSq)
                        AnySnapRestoreCursor(_asReleaseRestoreX, _asReleaseRestoreY);
                }
            }
            catch { }

            _asReleaseRestorePending = false;
            _asReleaseRestoreSlot = -1;
            _asReleaseRestorePressStartTick = 0;

            if (!AnySnapAnyHotkeyHeld() &&
                !_asHotkeyRequestPending &&
                !_asHotkeyCastPending &&
                !_asHotkeyRestorePending)
            {
                _asHotkeyPressStartTick = 0;
            }
        }


        private void AnySnapHandleReleaseRestore(int tick)
        {
            try
            {
                if (!_asRestoreTrackActive)
                    return;

                if (AnySnapIsActionHeld(_asRestoreKey))
                    return;

                int heldTicks = (_asRestoreStartTick > 0)
                    ? Math.Max(0, tick - _asRestoreStartTick)
                    : int.MaxValue;

                bool restoreEnabled = _autoSnapRestoreCursor && _asRestoreWasMoved;
                bool shouldRestore = restoreEnabled && heldTicks <= AnySnapRestoreCursorMaxHoldTicks;

                if (shouldRestore)
                {
                    float dx = 0f;
                    float dy = 0f;

                    try
                    {
                        dx = _asRestoreSavedX - Hud.Window.CursorX;
                        dy = _asRestoreSavedY - Hud.Window.CursorY;
                    }
                    catch { }

                    if ((dx * dx + dy * dy) >= AnySnapRestoreMinMovePxSq)
                        AnySnapRestoreCursor(_asRestoreSavedX, _asRestoreSavedY);
                }
            }
            catch { }
            finally
            {
                AnySnapClearRestoreTracking();
            }
        }


        private void RunAnyAutoSnapHotkeys()
        {
            int tick = 0;
            try { tick = Hud.Game != null ? Hud.Game.CurrentGameTick : Environment.TickCount; }
            catch { tick = Environment.TickCount; }

            AnySnapProcessSyntheticRelease();

            if (!AnySnapHotkeysCanHandle())
            {
                AnySnapHotkeyResetTransient();
                AnySnapClearAllRestoreState();
                AnySnapResetHotkeyHoldState();
                return;
            }

            if (!_autoSnapRestoreCursor)
                AnySnapClearAllRestoreState();

            for (int i = 0; i < _asHotkeyKeys.Length; i++)
            {
                bool down = AnySnapIsHotkeyDown(i);
                bool wasDown = (_asHotkeyDownPrev != null && i < _asHotkeyDownPrev.Length) ? _asHotkeyDownPrev[i] : false;

                if (down && !wasDown)
                    AnySnapHotkeyOnPress(i, tick);

                if (down && _asHotkeyHoldStartTick[i] > -999000)
                {
                    int heldTicks = Math.Max(0, tick - _asHotkeyHoldStartTick[i]);

                    if (heldTicks >= AnySnapHotkeyHoldRepeatStartTicks &&
                        (tick - _asHotkeyLastRepeatTick[i]) >= AnySnapHotkeyHoldRepeatIntervalTicks &&
                        !_asHotkeyRequestPending &&
                        !_asHotkeyCastPending &&
                        !_asSyntheticReleasePending)
                    {
                        _asHotkeyLastRepeatTick[i] = tick;

                        try
                        {
                            AnySnapQueueHotkeyRequest(i, tick, Hud.Window.CursorX, Hud.Window.CursorY);
                        }
                        catch { }
                    }
                }

                if (!down && wasDown)
                    AnySnapResetHotkeyHoldState(i);

                if (_asHotkeyDownPrev != null && i < _asHotkeyDownPrev.Length)
                    _asHotkeyDownPrev[i] = down;
            }

            if (_asHotkeyRequestPending && !_asHotkeyCastPending && !_asSyntheticReleasePending)
            {
                int slot = _asHotkeyRequestSlot;
                ActionKey castAction = AnySnapGetActionForSlot(slot);

                if (castAction == ActionKey.Unknown)
                {
                    AnySnapHotkeyResetTransient();
                    return;
                }

                // Default aim is the user's current cursor.
                // This is the critical no-target fix: the hotkey must still cast with no monsters around.
                float aimX = _asHotkeyRequestCursorX;
                float aimY = _asHotkeyRequestCursorY;

                try
                {
                    var target = AnySnapPickTarget(_asHotkeyRequestCursorX, _asHotkeyRequestCursorY);

                    if (target != null && target.IsAlive && target.IsOnScreen)
                    {
                        float sx, sy;

                        if (AnySnapGetScreen(target, out sx, out sy))
                        {
                            aimX = sx;
                            aimY = sy;
                        }
                    }
                }
                catch { }

                if ((castAction == ActionKey.LeftSkill || castAction == ActionKey.RightSkill) &&
                    !AnySnapIsSafeScreenTarget(aimX, aimY))
                {
                    AnySnapHotkeyResetTransient();
                    return;
                }

                _asHotkeyAimX = aimX;
                _asHotkeyAimY = aimY;
                _asHotkeyCastAction = castAction;
                _asHotkeyActiveSlot = slot;

                try
                {
                    float dx = aimX - Hud.Window.CursorX;
                    float dy = aimY - Hud.Window.CursorY;

                    if ((dx * dx + dy * dy) >= 1f)
                        AnySnapMoveCursor(aimX, aimY);
                }
                catch { }

                _asHotkeyCastPending = true;
                _asHotkeyCastTick = tick + Math.Max(0, AnySnapHotkeyPreCastDelayTicks);
                _asHotkeyRequestPending = false;
            }

            if (_asHotkeyCastPending && tick >= _asHotkeyCastTick && !_asSyntheticReleasePending)
            {
                bool started = false;
                try { started = AnySnapHotkeyBeginAction(_asHotkeyCastAction); }
                catch { }

                _asHotkeyCastPending = false;
                _asHotkeyCastTick = 0;
                _asHotkeyCastAction = ActionKey.Unknown;

                // If native input injection failed before a press was established,
                // preserve the old restore behavior instead of leaving the cursor snapped.
                if (!started && _autoSnapRestoreCursor && _asHotkeyPressStartTick > 0)
                {
                    _asReleaseRestorePending = true;
                    _asReleaseRestoreSlot = _asHotkeyActiveSlot;
                    _asReleaseRestorePressStartTick = _asHotkeyPressStartTick;
                    _asReleaseRestoreX = _asHotkeySavedX;
                    _asReleaseRestoreY = _asHotkeySavedY;
                }
            }

            AnySnapProcessSyntheticRelease();
            AnySnapProcessReleaseRestore(tick);

            if (_autoSnapRestoreCursor &&
                !AnySnapAnyHotkeyHeld() &&
                !_asHotkeyRequestPending &&
                !_asHotkeyCastPending &&
                !_asSyntheticReleasePending &&
                !_asReleaseRestorePending &&
                _asHotkeyPressStartTick > 0)
            {
                _asHotkeyPressStartTick = 0;
            }
        }


        private void RunAnyAutoSnap()
        {
            int tick = Hud.Game != null ? Hud.Game.CurrentGameTick : Environment.TickCount;

            if (!_autoSnapRestoreCursor)
                AnySnapClearRestoreTracking();

            if (SkipAnyAutoSnap())
            {
                AnySnapSetLeftStandStill(false);
                AnySnapHandleReleaseRestore(tick);
                return;
            }

            if (AnySnapHotkeyOnlyActive())
            {
                AnySnapSetLeftStandStill(false);
                AnySnapHandleReleaseRestore(tick);
                return;
            }

            ActionKey heldKey;
            if (!TryGetAnyAutoSnapHeldAction(out heldKey))
            {
                _asLockedAcdId = 0u;
                AnySnapSetLeftStandStill(false);
                AnySnapHandleReleaseRestore(tick);
                return;
            }

            AnySnapBeginRestoreTracking(heldKey, tick);

            var target = AnySnapPickTarget(Hud.Window.CursorX, Hud.Window.CursorY);

            if (target == null || !target.IsAlive || !target.IsOnScreen)
            {
                _asLockedAcdId = 0u;
                AnySnapSetLeftStandStill(false);
                return;
            }

            AnySnapSetLeftStandStill(AnySnapShouldHoldLeftStandStill(heldKey, target));

            float sx, sy;
            if (!AnySnapGetScreen(target, out sx, out sy))
            {
                _asLockedAcdId = 0u;
                AnySnapSetLeftStandStill(false);
                return;
            }

            try
            {
                if (tick > 0 && tick == _asLastMoveTick)
                    return;

                float dx = sx - Hud.Window.CursorX;
                float dy = sy - Hud.Window.CursorY;

                if ((dx * dx + dy * dy) < AnySnapRestoreMinMovePxSq)
                    return;

                AnySnapMoveCursor(sx, sy);
                AnySnapOnCursorMovedByPlugin();

                _asLockedAcdId = AnySnapGetAcdId(target);
                _asLastMoveTick = tick;
            }
            catch
            {
                AnySnapSetLeftStandStill(false);
                AnySnapClearRestoreTracking();
            }
        }


        private bool TryGetAnyAutoSnapHeldAction(out ActionKey key)
        {
            key = ActionKey.Unknown;
            try
            {
                for (int i = 0; i < _asSkills.Length; i++)
                {
                    if (!_asEnabled[i]) continue;
                    var skill = _asSkills[i];
                    if (skill == null) continue;
                    if (AnySnapIsActionHeld(skill.Key))
                    {
                        key = skill.Key;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private bool AnySnapIsActionHeld(ActionKey key)
        {
            try
            {
                if (AnySnapIsHeldActionEchoSuppressed(key))
                    return false;

                bool b;

                if (ZbTryGetBool(key, "IsPressed", out b) ||
                    ZbTryGetBool(key, "Pressed", out b) ||
                    ZbTryGetBool(key, "IsDown", out b) ||
                    ZbTryGetBool(key, "Down", out b) ||
                    ZbTryGetBool(key, "IsHeld", out b) ||
                    ZbTryGetBool(key, "Held", out b) ||
                    ZbTryGetBool(key, "IsKeyDown", out b))
                    return b;

                Keys k;
                if (!TryMapActionKeyToWindowsKey(key, out k))
                    return false;

                return Hud.Input != null && Hud.Input.IsKeyDown(k);
            }
            catch
            {
                return false;
            }
        }


        private bool TryMapActionKeyToWindowsKey(ActionKey key, out Keys keyOut)
        {
            keyOut = Keys.None;
            switch (key)
            {
                case ActionKey.Skill1: keyOut = Keys.D1; return true;
                case ActionKey.Skill2: keyOut = Keys.D2; return true;
                case ActionKey.Skill3: keyOut = Keys.D3; return true;
                case ActionKey.Skill4: keyOut = Keys.D4; return true;
                case ActionKey.LeftSkill: keyOut = Keys.LButton; return true;
                case ActionKey.RightSkill: keyOut = Keys.RButton; return true;
                default: return false;
            }
        }

        private IMonster AnySnapPickTarget(float anchorCursorX, float anchorCursorY)
        {
            try
            {
                var monsters = Hud.Game != null ? Hud.Game.AliveMonsters : null;
                var me = Hud.Game != null ? Hud.Game.Me : null;

                if (monsters == null || me == null)
                    return null;

                bool meleeMode = _autoSnapMode == 0;
                bool ignoreJuggernauts = _autoSnapIgnoreJuggernauts;
                bool ignoreMinions = _autoSnapIgnoreMinions;
                float range = Math.Max(0f, meleeMode ? _autoSnapMeleeRangeYards : _autoSnapRangedRangeYards);

                IWorldCoordinate anchorWorld = meleeMode
                    ? me.FloorCoordinate
                    : AutoSnapGetWorld(anchorCursorX, anchorCursorY);

                const float scanMax = 90f;

                // Bosses first.
                IMonster bestBoss = null;
                float bestBossScore = float.MaxValue;

                foreach (var bm in monsters)
                {
                    if (bm == null || !bm.IsAlive || bm.Rarity != ActorRarity.Boss) continue;
                    if (!bm.IsOnScreen) continue;
                    if (AnySnapShouldIgnoreMonster(bm)) continue;

                    try
                    {
                        if ((float)bm.CentralXyDistanceToMe > scanMax) continue;
                    }
                    catch { continue; }

                    float bossScore = meleeMode
                        ? AnySnapCloseBucketScore((float)bm.CentralXyDistanceToMe)
                        : AnySnapAnchorDistance(anchorWorld, bm);

                    if (bossScore < bestBossScore)
                    {
                        bestBossScore = bossScore;
                        bestBoss = bm;
                    }
                }

                if (bestBoss != null)
                    return bestBoss;

                var locked = AnySnapFindAliveMonsterByAcdId(monsters, _asLockedAcdId);

                IMonster bestLeader = null;
                IMonster bestMinion = null;
                IMonster bestTrash = null;

                float bestLeaderScore = float.MaxValue;
                float bestMinionScore = float.MaxValue;
                float bestTrashScore = float.MaxValue;
                float bestTrashDensityScore = float.NegativeInfinity;

                foreach (var m in monsters)
                {
                    if (m == null || !m.IsAlive || m.Rarity == ActorRarity.Boss) continue;
                    if (!m.IsOnScreen) continue;
                    if (AnySnapShouldIgnoreMonster(m)) continue;

                    float distMe;
                    try
                    {
                        distMe = (float)m.CentralXyDistanceToMe;
                        if (distMe > scanMax) continue;
                    }
                    catch { continue; }

                    float anchorDist = AnySnapAnchorDistance(anchorWorld, m);
                    if (range > 0f && anchorDist > range) continue;

                    bool isJuggernaut = AnySnapIsJuggernautPack(m);
                    bool isInvulnerable = AnySnapIsInvulnerable(m);

                    if (AnySnapIsLeader(m))
                    {
                        if ((ignoreJuggernauts && isJuggernaut) || AnySnapIsShieldingActive(m) || isInvulnerable)
                            continue;

                        float score = meleeMode ? AnySnapCloseBucketScore(distMe) : anchorDist;

                        if (score < bestLeaderScore)
                        {
                            bestLeaderScore = score;
                            bestLeader = m;
                        }

                        continue;
                    }

                    if (isInvulnerable || (ignoreJuggernauts && isJuggernaut))
                        continue;

                    if (AnySnapIsEliteMinionLike(m))
                    {
                        if (ignoreMinions) continue;

                        float score = meleeMode ? AnySnapCloseBucketScore(distMe) : anchorDist;

                        if (score < bestMinionScore)
                        {
                            bestMinionScore = score;
                            bestMinion = m;
                        }

                        continue;
                    }

                    float trashScore = meleeMode ? AnySnapTrashBucketScore(distMe) : anchorDist;
                    float densityScore = AnySnapGetTrashDensityProgressionScore(monsters, m, scanMax);

                    bool betterTrash =
                        densityScore > bestTrashDensityScore + 0.05f ||
                        (Math.Abs(densityScore - bestTrashDensityScore) <= 0.05f && trashScore < bestTrashScore - 0.05f) ||
                        (Math.Abs(densityScore - bestTrashDensityScore) <= 0.05f &&
                         Math.Abs(trashScore - bestTrashScore) <= 0.05f &&
                         AnySnapGetTrashSelfProgression(m) > AnySnapGetTrashSelfProgression(bestTrash) + 0.01f);

                    if (betterTrash)
                    {
                        bestTrashDensityScore = densityScore;
                        bestTrashScore = trashScore;
                        bestTrash = m;
                    }
                }

                if (AnySnapIsValidLocked(locked, anchorWorld, range, meleeMode, true))
                {
                    if (AnySnapIsLeader(locked) && bestLeader != null)
                        return locked;

                    if (!AnySnapIsLeader(locked) &&
                        AnySnapIsEliteMinionLike(locked) &&
                        !ignoreMinions &&
                        bestLeader == null &&
                        bestMinion != null)
                        return locked;

                    if (!AnySnapIsLeader(locked) &&
                        !AnySnapIsEliteMinionLike(locked) &&
                        bestLeader == null &&
                        (ignoreMinions || bestMinion == null) &&
                        bestTrash != null)
                        return locked;
                }

                if (bestLeader != null) return bestLeader;
                if (!ignoreMinions && bestMinion != null) return bestMinion;
                return bestTrash;
            }
            catch
            {
                return null;
            }
        }


        private bool AnySnapIsValidLocked(IMonster m, IWorldCoordinate anchorWorld, float range, bool meleeMode, bool requireOnScreen)
        {
            if (m == null || !m.IsAlive) return false;
            if (requireOnScreen && !m.IsOnScreen) return false;
            if (AnySnapShouldIgnoreMonster(m) || AnySnapIsInvulnerable(m)) return false;
            if (_autoSnapIgnoreJuggernauts && AnySnapIsJuggernautPack(m)) return false;
            if (_autoSnapIgnoreMinions && AnySnapIsEliteMinionLike(m)) return false;
            if (AnySnapIsLeader(m) && AnySnapIsShieldingActive(m)) return false;
            if (range > 0f && AnySnapAnchorDistance(anchorWorld, m) > range) return false;
            return true;
        }

        private IWorldCoordinate AutoSnapGetWorld(float screenX, float screenY)
        {
            try
            {
                return Hud.Window.CreateScreenCoordinate(screenX, screenY).ToWorldCoordinate();
            }
            catch { return null; }
        }

        private static float AnySnapAnchorDistance(IWorldCoordinate anchorWorld, IMonster m)
        {
            try
            {
                if (anchorWorld != null && m != null && m.FloorCoordinate != null)
                    return (float)m.FloorCoordinate.XYDistanceTo(anchorWorld);
            }
            catch { }
            try { return (float)m.CentralXyDistanceToMe; } catch { return float.MaxValue; }
        }

        private static float AnySnapCloseBucketScore(float distance)
        {
            const float edgeStart = 15.8f;
            const float edgePenaltyMax = 1.15f;
            const float pick = 17.0f;
            if (distance <= edgeStart) return distance;
            float denom = Math.Max(0.1f, pick - edgeStart);
            float t = (distance - edgeStart) / denom;
            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
            return distance + (t * edgePenaltyMax);
        }

        private static float AnySnapTrashBucketScore(float distance)
        {
            const float edgeStart = 15.8f;
            const float pick = 17.0f;
            float score = AnySnapCloseBucketScore(distance);
            if (distance <= edgeStart) return score;
            float denom = Math.Max(0.1f, pick - edgeStart);
            float t = (distance - edgeStart) / denom;
            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
            return score + (t * 0.45f);
        }


        private static float AnySnapGetTrashSelfProgression(IMonster m)
        {
            if (m == null) return 0f;

            try
            {
                var sno = m.SnoMonster;
                double prog = sno != null ? sno.RiftProgression : 0d;
                return (float)Math.Max(0.10d, prog);
            }
            catch
            {
                return 0.10f;
            }
        }

        private static float AnySnapGetTrashDensityProgressionScore(IEnumerable<IMonster> monsters, IMonster center, float scanMax)
        {
            if (monsters == null || center == null || !center.IsAlive)
                return 0f;

            const float clusterRadius = 12f;
            float score = 0f;

            foreach (var mt in monsters)
            {
                if (mt == null || !mt.IsAlive || mt.Rarity == ActorRarity.Boss) continue;
                if (!mt.IsOnScreen) continue;
                if (AnySnapIsIllusionOrClone(mt) || AnySnapIsOrlashCloneOrBreathMinion(mt) || AnySnapIsInvulnerable(mt)) continue;
                if (AnySnapIsLeader(mt) || AnySnapIsEliteMinionLike(mt)) continue;

                try
                {
                    if ((float)mt.CentralXyDistanceToMe > scanMax) continue;
                    if (mt.FloorCoordinate == null || center.FloorCoordinate == null) continue;
                    if ((float)mt.FloorCoordinate.XYDistanceTo(center.FloorCoordinate) > clusterRadius) continue;
                }
                catch { continue; }

                score += AnySnapGetTrashSelfProgression(mt);
            }

            return score;
        }

        // User-provided red no-click mask reference resolution.
        private const float AutoSnapMaskReferenceWidth = 1920f;
        private const float AutoSnapMaskReferenceHeight = 1080f;

        // Explicit no-click regions from the user's red mask screenshot.
        // Coordinates are 1920x1080 reference pixels and are scaled at runtime.
        // Do not add the minimap here; the user specifically wants minimap targeting allowed.
        private static readonly RectangleF[] AutoSnapNoClickMaskRects1920x1080 = new RectangleF[]
        {
            // Local portrait face fallback. Dynamic player.PortraitUiElement is primary,
            // but this protects the same area if portrait UI data is unavailable.
            new RectangleF(116f, 11f, 76f, 71f),

            // Follower/portrait-side clickable region shown in the user's red mask.
            new RectangleF(34f, 57f, 58f, 61f),

            // Top center clickable HUD strip from the red mask.
            new RectangleF(871f, 2f, 179f, 21f),

            // Top-right clickable HUD strip from the red mask.
            new RectangleF(1644f, 23f, 60f, 26f),

            // Small top-right clickable UI element from the red mask.
            new RectangleF(1816f, 120f, 25f, 15f),

            // Objective/side clickable UI element from the red mask.
            new RectangleF(1863f, 363f, 31f, 29f),

            // Bottom-left menu/chat button region from the red mask.
            new RectangleF(8f, 973f, 85f, 80f),

            // Bottom-center skill/resource/action UI from the red mask.
            // This intentionally does NOT block the entire screen width.
            new RectangleF(315f, 893f, 1289f, 187f),

            // Bottom-right inventory/menu/action UI from the red mask.
            new RectangleF(1754f, 961f, 157f, 83f),
        };

        private bool AnySnapIsInsideExplicitNoClickMask(float x, float y)
        {
            try
            {
                if (!AutoSnapAvoidUiRegions || !AutoSnapUseExplicitNoClickMask)
                    return false;

                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float screenW = Hud.Window.Size.Width;
                float screenH = Hud.Window.Size.Height;

                float sx = screenW / AutoSnapMaskReferenceWidth;
                float sy = screenH / AutoSnapMaskReferenceHeight;

                float pad = AutoSnapNoClickMaskPaddingPx;

                for (int i = 0; i < AutoSnapNoClickMaskRects1920x1080.Length; i++)
                {
                    RectangleF src = AutoSnapNoClickMaskRects1920x1080[i];

                    RectangleF r = new RectangleF(
                        (src.Left * sx) - pad,
                        (src.Top * sy) - pad,
                        (src.Width * sx) + (pad * 2f),
                        (src.Height * sy) + (pad * 2f));

                    if (r.Width <= 0f || r.Height <= 0f)
                        continue;

                    if (x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom)
                        return true;
                }

                return false;
            }
            catch
            {
                // Fail open so AutoSnap does not break if mask scaling fails.
                return false;
            }
        }

        private bool AnySnapIsInsidePlayerPortraitFace(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Players == null)
                    return false;

                foreach (var player in Hud.Game.Players)
                {
                    try
                    {
                        if (player == null)
                            continue;

                        if (!player.IsInGame)
                            continue;

                        var ui = player.PortraitUiElement;
                        if (ui == null)
                            continue;

                        if (!ui.Visible)
                            continue;

                        RectangleF r = ui.Rectangle;

                        if (r.Width <= 0f || r.Height <= 0f)
                            continue;

                        float pad = AutoSnapPortraitFacePaddingPx;

                        if (pad != 0f)
                        {
                            r = new RectangleF(
                                r.Left - pad,
                                r.Top - pad,
                                r.Width + (pad * 2f),
                                r.Height + (pad * 2f));
                        }

                        if (r.Width <= 0f || r.Height <= 0f)
                            continue;

                        if (x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom)
                            return true;
                    }
                    catch { }
                }

                return false;
            }
            catch
            {
                // Fail open so AutoSnap does not break if portrait UI data is unavailable.
                return false;
            }
        }

        private bool AnySnapIsSafeScreenTarget(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float w = Hud.Window.Size.Width;
                float h = Hud.Window.Size.Height;

                if (x < 0f || y < 0f || x > w || y > h)
                    return false;

                if (!AutoSnapAvoidUiRegions)
                    return true;

                // Player/party portrait face icons only.
                // This does not block the whole portrait frame.
                if (AutoSnapAvoidPlayerPortraitFaces && AnySnapIsInsidePlayerPortraitFace(x, y))
                    return false;

                // User-provided explicit red mask regions.
                // This intentionally does not include the minimap.
                if (AnySnapIsInsideExplicitNoClickMask(x, y))
                    return false;

                // Optional old broad bottom-band fallback.
                // This is OFF by default because it blocks too much usable screen area.
                if (AutoSnapUseLegacyBottomBand)
                {
                    float unsafeBottomPx = h * AutoSnapUnsafeBottomFrac;

                    if (unsafeBottomPx < AutoSnapUnsafeBottomMinPx)
                        unsafeBottomPx = AutoSnapUnsafeBottomMinPx;

                    if (unsafeBottomPx > AutoSnapUnsafeBottomMaxPx)
                        unsafeBottomPx = AutoSnapUnsafeBottomMaxPx;

                    float unsafeTopY = h - unsafeBottomPx;

                    if (y >= unsafeTopY)
                        return false;
                }

                return true;
            }
            catch
            {
                // Fail open on unexpected UI exceptions so AutoSnap does not become unusable.
                return true;
            }
        }

        private bool AnySnapGetScreen(IMonster m, out float x, out float y)
        {
            x = y = 0f;
            try
            {
                var sc = m.FloorCoordinate.ToScreenCoordinate();
                x = sc.X; y = sc.Y;
                return ZbInWindow(x, y) && AnySnapIsSafeScreenTarget(x, y);
            }
            catch { return false; }
        }

        private static bool AnySnapIsLeader(IMonster m)
        {
            return m != null && (m.Rarity == ActorRarity.Champion || m.Rarity == ActorRarity.Rare || m.Rarity == ActorRarity.Boss);
        }

        private static bool AnySnapIsRareMinion(IMonster m)
        {
            if (m == null) return false;
            if (m.Rarity == ActorRarity.RareMinion) return true;
            var s = m.Rarity.ToString();
            return s.IndexOf("Minion", StringComparison.OrdinalIgnoreCase) >= 0 && m.Rarity != ActorRarity.Boss;
        }

        private static bool AnySnapIsEliteMinionLike(IMonster m)
        {
            if (m == null || AnySnapIsLeader(m)) return false;
            if (AnySnapIsRareMinion(m)) return true;
            try { return m.IsElite; } catch { return false; }
        }

        private static bool AnySnapIsJuggernautPack(IMonster m)
        {
            if (m == null)
                return false;

            try
            {
                var affixes = m.AffixSnoList;
                if (affixes == null)
                    return false;

                foreach (var affix in affixes)
                    if (affix != null && affix.Affix == MonsterAffix.Juggernaut)
                        return true;
            }
            catch { }

            return false;
        }

        private static bool AnySnapIsShieldingActive(IMonster m)
        {
            bool b;
            if (ZbTryGetBool(m, "IsShielding", out b) && b) return true;
            if (ZbTryGetBool(m, "Shielding", out b) && b) return true;
            if (ZbTryGetBool(m, "ShieldingActive", out b) && b) return true;
            if (ZbTryGetBool(m, "HasShielding", out b) && b) return true;
            if (ZbTryGetBool(m, "IsShielded", out b) && b) return true;
            if (ZbTryGetBool(m, "Shielded", out b) && b) return true;
            return false;
        }

        private static bool AnySnapIsInvulnerable(IMonster m)
        {
            if (m == null)
                return false;

            try { if (m.Invulnerable) return true; } catch { }

            bool b;
            if (ZbTryGetBool(m, "Untargetable", out b) && b) return true;
            if (ZbTryGetBool(m, "IsUntargetable", out b) && b) return true;
            return false;
        }

        private bool AnySnapShouldIgnoreMonster(IMonster m)
        {
            if (m == null)
                return true;

            if (AnySnapIsIllusionOrClone(m))
                return true;

            if (AutoSnapIgnoreOrlashClones && AnySnapIsOrlashCloneOrBreathMinion(m))
                return true;

            return false;
        }

        private static bool AnySnapIsOrlashCloneOrBreathMinion(IMonster m)
        {
            if (m == null)
                return false;

            // Exact actor SNO checks first. These avoid suppressing the real Orlash boss:
            // ActorSnoEnum._x1_lr_boss_terrordemon_a
            if (AnySnapHasActorSno(m, ActorSnoEnum._x1_lr_boss_terrordemon_a_breathminion))
                return true;

            if (AnySnapHasActorSno(m, ActorSnoEnum._x1_lr_boss_minion_terrordemon_clone_c))
                return true;

            string code = AnySnapGetMonsterCode(m);
            string name = AnySnapGetMonsterName(m);

            bool isOrlashFamily =
                code.IndexOf("X1_LR_Boss_TerrorDemon", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("X1_LR_Boss_TerrorDemon", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("OrlashBoss", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("OrlashBoss", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("LR_Boss_TerrorDemon", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("LR_Boss_TerrorDemon", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!isOrlashFamily)
                return false;

            bool isCloneOrHelper =
                code.IndexOf("BreathMinion", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BreathMinion", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("Clone", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Clone", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("_Minion_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_Minion_", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("Boss_Minion", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Boss_Minion", StringComparison.OrdinalIgnoreCase) >= 0;

            return isCloneOrHelper;
        }

        private static bool AnySnapHasActorSno(IMonster m, ActorSnoEnum actorSno)
        {
            if (m == null)
                return false;

            try
            {
                if (m.SnoActor != null && m.SnoActor.Sno == actorSno)
                    return true;
            }
            catch { }

            try
            {
                if (m.SnoMonster != null &&
                    m.SnoMonster.SnoActor != null &&
                    m.SnoMonster.SnoActor.Sno == actorSno)
                {
                    return true;
                }
            }
            catch { }

            return false;
        }

        private static string AnySnapGetMonsterCode(IMonster m)
        {
            try
            {
                if (m != null && m.SnoMonster != null && !string.IsNullOrWhiteSpace(m.SnoMonster.Code))
                    return m.SnoMonster.Code;
            }
            catch { }

            try
            {
                if (m != null && m.SnoActor != null && !string.IsNullOrWhiteSpace(m.SnoActor.Code))
                    return m.SnoActor.Code;
            }
            catch { }

            try
            {
                return m != null ? (m.ToString() ?? string.Empty) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string AnySnapGetMonsterName(IMonster m)
        {
            try
            {
                if (m != null && m.SnoMonster != null && !string.IsNullOrWhiteSpace(m.SnoMonster.NameEnglish))
                    return m.SnoMonster.NameEnglish;
            }
            catch { }

            try
            {
                if (m != null && m.SnoActor != null && !string.IsNullOrWhiteSpace(m.SnoActor.NameEnglish))
                    return m.SnoActor.NameEnglish;
            }
            catch { }

            return string.Empty;
        }

        private static bool AnySnapIsIllusionOrClone(IMonster m)
        {
            if (m == null) return false;

            try { if (m.Illusion) return true; } catch { }

            bool b;
            if (ZbTryGetBool(m, "IsClone", out b) && b) return true;
            if (ZbTryGetBool(m, "Clone", out b) && b) return true;

            return AnySnapIsOrlashCloneOrBreathMinion(m);
        }

        private static uint AnySnapGetAcdId(IMonster m)
        {
            if (m == null) return 0u;
            try { return m.AcdId; } catch { return 0u; }
        }

        private static IMonster AnySnapFindAliveMonsterByAcdId(IEnumerable<IMonster> monsters, uint acdId)
        {
            if (monsters == null || acdId == 0u) return null;
            foreach (var m in monsters)
            {
                if (m == null || !m.IsAlive) continue;
                try { if (m.AcdId == acdId) return m; } catch { }
            }
            return null;
        }

        private static bool ZbTryGetBool(object obj, string propName, out bool value)
        {
            value = false;
            if (obj == null || string.IsNullOrEmpty(propName)) return false;
            try
            {
                var t = obj.GetType();
                var p = t.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p != null && p.PropertyType == typeof(bool))
                {
                    value = (bool)p.GetValue(obj, null);
                    return true;
                }
                var f = t.GetField(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null && f.FieldType == typeof(bool))
                {
                    value = (bool)f.GetValue(obj);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private bool ZbInWindow(float x, float y)
        {
            try
            {
                return x >= 0 && y >= 0 && x <= Hud.Window.Size.Width && y <= Hud.Window.Size.Height;
            }
            catch { return false; }
        }


        private bool IsAssignedHotkeyDown(HotkeyInputType type, Key dxKey, Keys winKey)
        {
            if (type == HotkeyInputType.Keyboard)
                return ZbIsKeyDown(dxKey, winKey);

            int vk = HotkeyInputVirtualKey(type);
            if (vk == 0) return false;
            try { return (GetAsyncKeyState(vk) & 0x8000) != 0; } catch { return false; }
        }

        private int HotkeyInputVirtualKey(HotkeyInputType type)
        {
            switch (type)
            {
                case HotkeyInputType.MouseLeft: return 0x01;
                case HotkeyInputType.MouseRight: return 0x02;
                case HotkeyInputType.MouseMiddle: return 0x04;
                case HotkeyInputType.MouseX1: return 0x05;
                case HotkeyInputType.MouseX2: return 0x06;
                default: return 0;
            }
        }

        private string HotkeyInputLabel(HotkeyInputType type)
        {
            switch (type)
            {
                case HotkeyInputType.MouseLeft: return "LMB";
                case HotkeyInputType.MouseRight: return "RMB";
                case HotkeyInputType.MouseMiddle: return "MMB";
                case HotkeyInputType.MouseX1: return "Mouse4";
                case HotkeyInputType.MouseX2: return "Mouse5";
                default: return "Space";
            }
        }

        private bool ZbIsKeyDown(Key dxKey, Keys winKey)
        {
            try
            {
                if (Hud.Input == null)
                    return false;

                Keys key = winKey != Keys.None ? winKey : KeyToWinKeys(dxKey);
                return key != Keys.None && Hud.Input.IsKeyDown(key);
            }
            catch { return false; }
        }

        private Keys KeyToWinKeys(Key k)
        {
            switch (k)
            {
                case Key.D1: return Keys.D1;
                case Key.D2: return Keys.D2;
                case Key.D3: return Keys.D3;
                case Key.D4: return Keys.D4;
                case Key.D5: return Keys.D5;
                case Key.D6: return Keys.D6;
                case Key.D7: return Keys.D7;
                case Key.D8: return Keys.D8;
                case Key.D9: return Keys.D9;
                case Key.D0: return Keys.D0;
                case Key.NumberPad1: return Keys.NumPad1;
                case Key.NumberPad2: return Keys.NumPad2;
                case Key.NumberPad3: return Keys.NumPad3;
                case Key.NumberPad4: return Keys.NumPad4;
                case Key.NumberPad5: return Keys.NumPad5;
                case Key.NumberPad6: return Keys.NumPad6;
                case Key.NumberPad7: return Keys.NumPad7;
                case Key.NumberPad8: return Keys.NumPad8;
                case Key.NumberPad9: return Keys.NumPad9;
                case Key.NumberPad0: return Keys.NumPad0;
                case Key.NumberPadEnter: return Keys.Return;
                case Key.Space: return Keys.Space;
                case Key.Tab: return Keys.Tab;
                case Key.Return: return Keys.Return;
                case Key.Back: return Keys.Back;
                case Key.Insert: return Keys.Insert;
                case Key.Delete: return Keys.Delete;
                case Key.Home: return Keys.Home;
                case Key.End: return Keys.End;
                case Key.Up: return Keys.Up;
                case Key.Down: return Keys.Down;
                case Key.Left: return Keys.Left;
                case Key.Right: return Keys.Right;
                case Key.Minus: return Keys.OemMinus;
                case Key.Equals: return Keys.Oemplus;
                case Key.LeftBracket: return Keys.OemOpenBrackets;
                case Key.RightBracket: return Keys.OemCloseBrackets;
                case Key.Semicolon: return Keys.OemSemicolon;
                case Key.Apostrophe: return Keys.OemQuotes;
                case Key.Grave: return Keys.Oemtilde;
                case Key.Backslash: return Keys.OemPipe;
                case Key.Comma: return Keys.Oemcomma;
                case Key.Period: return Keys.OemPeriod;
                case Key.Slash: return Keys.OemQuestion;
                case Key.LeftShift:
                case Key.RightShift: return Keys.ShiftKey;
                case Key.LeftControl:
                case Key.RightControl: return Keys.ControlKey;
                case Key.LeftAlt:
                case Key.RightAlt: return Keys.Menu;
                case Key.Multiply: return Keys.Multiply;
                case Key.Divide: return Keys.Divide;
                case Key.Subtract: return Keys.Subtract;
                case Key.Add: return Keys.Add;
                case Key.Decimal: return Keys.Decimal;
                case Key.F1: return Keys.F1;
                case Key.F2: return Keys.F2;
                case Key.F3: return Keys.F3;
                case Key.F4: return Keys.F4;
                case Key.F5: return Keys.F5;
                case Key.F6: return Keys.F6;
                case Key.F7: return Keys.F7;
                case Key.F8: return Keys.F8;
                case Key.F9: return Keys.F9;
                case Key.F10: return Keys.F10;
                case Key.F11: return Keys.F11;
                case Key.F12: return Keys.F12;
                case Key.A: return Keys.A;
                case Key.B: return Keys.B;
                case Key.C: return Keys.C;
                case Key.D: return Keys.D;
                case Key.E: return Keys.E;
                case Key.F: return Keys.F;
                case Key.G: return Keys.G;
                case Key.H: return Keys.H;
                case Key.I: return Keys.I;
                case Key.J: return Keys.J;
                case Key.K: return Keys.K;
                case Key.L: return Keys.L;
                case Key.M: return Keys.M;
                case Key.N: return Keys.N;
                case Key.O: return Keys.O;
                case Key.P: return Keys.P;
                case Key.Q: return Keys.Q;
                case Key.R: return Keys.R;
                case Key.S: return Keys.S;
                case Key.T: return Keys.T;
                case Key.U: return Keys.U;
                case Key.V: return Keys.V;
                case Key.W: return Keys.W;
                case Key.X: return Keys.X;
                case Key.Y: return Keys.Y;
                case Key.Z: return Keys.Z;
                default: return Keys.None;
            }
        }

        private string CaptureKeyLabel(Key k)
        {
            if (k == Key.Unknown) return "[None]";
            if (k == Key.LeftBracket) return "[";
            if (k == Key.RightBracket) return "]";

            string s = k.ToString();

            if (s.Length == 2 && s[0] == 'D' && char.IsDigit(s[1]))
                return s.Substring(1);

            s = CompactKeyName(s);

            return "[" + s + "]";
        }

        private static string CompactKeyName(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
                return string.Empty;

            if (string.Equals(s, "NumberPadAdd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "NumPadAdd", StringComparison.OrdinalIgnoreCase)) return "Num+";
            if (string.Equals(s, "NumberPadSubtract", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "NumPadSubtract", StringComparison.OrdinalIgnoreCase)) return "Num-";
            if (string.Equals(s, "NumberPadMultiply", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "NumPadMultiply", StringComparison.OrdinalIgnoreCase)) return "Num*";
            if (string.Equals(s, "NumberPadDivide", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "NumPadDivide", StringComparison.OrdinalIgnoreCase)) return "Num/";
            if (string.Equals(s, "NumberPadDecimal", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "NumPadDecimal", StringComparison.OrdinalIgnoreCase)) return "Num.";

            if (s.StartsWith("NumberPad", StringComparison.OrdinalIgnoreCase))
                s = "NumPad" + s.Substring("NumberPad".Length);

            s = s.Replace("LeftControl", "LCtrl");
            s = s.Replace("RightControl", "RCtrl");
            s = s.Replace("LeftShift", "LShift");
            s = s.Replace("RightShift", "RShift");
            s = s.Replace("LeftAlt", "LAlt");
            s = s.Replace("RightAlt", "RAlt");
            s = s.Replace("Escape", "Esc");
            s = s.Replace("Return", "Enter");
            s = s.Replace("Capital", "Caps");
            s = s.Replace("PageUp", "PgUp");
            s = s.Replace("PageDown", "PgDn");

            return s;
        }

        private bool SaveSettings()
        {
            try
            {
                string path = SettingsPath();
                string dir = Path.GetDirectoryName(path);

                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                var lines = new List<string>();
                lines.Add("# s7o HUD Manager settings");
                lines.Add("SETTINGS_VERSION=" + SettingsVersion.ToString(CultureInfo.InvariantCulture));
                int versionIndex = lines.Count;
                lines.Add(string.Empty);
                lines.Add("VISIBLE=False"); // start closed after HUD restart
                lines.Add("SHOW_DOT=" + _showDot);
                lines.Add("RIFT_INFO_OFFSET_Y=" + _riftInfoOffsetY.ToString(CultureInfo.InvariantCulture));
                lines.Add("XP_TRACKER_ENABLED=" + _xpTrackerEnabled);
                lines.Add("MINIMAP_EXPANDED=" + _minimapExpanded);
                lines.Add("XP_TRACKER_EXPANDED=" + _xpTrackerExpanded);
                lines.Add("PLAYER_BUFFS_EXPANDED=" + _playerBuffsExpanded);
                lines.Add("XP_TRACKER_PERSIST=" + _xpTrackerPersist);
                lines.Add("EDIT_MODE=" + _editMode);
                lines.Add("HOVER_TIPS=" + HoverTipsEnabled);
                lines.Add("MENU_CURSOR=" + _menuCursorEnabled);
                lines.Add("MENU_HOTKEY=" + MenuHotkey);
                lines.Add("DEBUG_LOGGING=" + _debugLogging);
                lines.Add("PAGE=" + _activePage);
                lines.Add("TAB=" + _activeTab);
                lines.Add("WINDOW=" + RectToString(_windowRect));
                lines.Add("DOT=" + RectToString(_dotRect));
                lines.Add("DOT_AUTO=" + _dotAuto);
                lines.Add("VIS_MENU_BUTTON=" +
                    _showDot.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMenuButtonExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _menuButtonClosedSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _menuButtonClosedColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _menuButtonClosedTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _menuButtonOpenSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _menuButtonOpenColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _menuButtonOpenTone.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOGEM_EXPANDED=" + _autoGemExpanded);
                lines.Add("AUTOGEM_SPEC_EXPANDED=" + _autoGemSpecificExpanded);
                lines.Add("AUTOGEM_SPEC_SCROLL=" + _autoGemSpecificScroll.ToString(CultureInfo.InvariantCulture));
                lines.Add("HOTKEYS_EXPANDED=" + _hotkeysExpanded);
                foreach (var fav in _macroFavorites)
                    lines.Add("MACRO_FAVORITE=" + fav);
                foreach (var section in _collapsedMacroSections)
                    lines.Add("MACRO_COLLAPSED_SECTION=" + section);
                foreach (var fav in _visualFavorites)
                    lines.Add("VISUAL_FAVORITE=" + fav);
                // VISUAL overlay settings
                lines.Add("VIS_CLICK=" +
                    _visClickAnimEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visClickAnimExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visClickAnimSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visClickAnimColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visClickAnimTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visClickAnimThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_PLAYER=" +
                    _visPlayerCircleEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visPlayerCircleExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visPlayerCircleYards.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visPlayerCircleColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visPlayerCircleTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visPlayerCircleThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_MOUSE=" +
                    _visMouseCircleEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMouseCircleExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMouseCircleYards.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMouseCircleColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMouseCircleTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMouseCircleThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_LINE=" +
                    _visLineToTargetEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visLineToTargetExpanded.ToString(CultureInfo.InvariantCulture) + "|0|" +
                    _visLineToTargetColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visLineToTargetTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visLineToTargetThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_RETICLE=" +
                    _visTargetReticleEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visTargetReticleExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visTargetReticleSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visTargetReticleColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visTargetReticleTone.ToString(CultureInfo.InvariantCulture) + "|0");

                lines.Add("VIS_OUTLINE=" +
                    _visReticleOutlineEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visReticleOutlineExpanded.ToString(CultureInfo.InvariantCulture) + "|0|" +
                    _visReticleOutlineColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visReticleOutlineTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visReticleOutlineThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_MINION=" +
                    _visMinionCirclesEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMinionCirclesExpanded.ToString(CultureInfo.InvariantCulture) + "|0|" +
                    _visMinionColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMinionTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMinionThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_GUARDIAN_SENTRY=" +
                    _visGuardianSentryEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visGuardianSentryExpanded.ToString(CultureInfo.InvariantCulture) + "|0|" +
                    _visGuardianSentryColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visGuardianSentryTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visGuardianSentryThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_VALLEY_OF_DEATH=" +
                    _visValleyOfDeathEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visValleyOfDeathExpanded.ToString(CultureInfo.InvariantCulture) + "|0|" +
                    _visValleyOfDeathColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visValleyOfDeathTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visValleyOfDeathThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_SIPHON=" +
                    _visSiphonEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visSiphonExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visSiphonDotSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visSiphonColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visSiphonTone.ToString(CultureInfo.InvariantCulture) + "|0");

                lines.Add("VIS_TIPS_HELPER=" +
                    _visTipsHelperEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visTipsHelperExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPrimalEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPrimalArrows.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPrimalText.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPrimalTextColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPrimalTextTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPrimalTextSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPrimalDurationSec.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsAncientEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsAncientArrows.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsAncientText.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsAncientTextColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsAncientTextTone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsAncientTextSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsAncientDurationSec.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsHealthGlobes.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsProgressOrbs.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsHealthDotSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsProgressDotSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayerMarkers.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer1ColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer1Tone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer2ColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer2Tone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer3ColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer3Tone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer4ColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayer4Tone.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayerGroundSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsPlayerMinimapDotSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _tipsBloodIsPowerTracker.ToString(CultureInfo.InvariantCulture));
                lines.Add("VIS_MINIMAP_CURSOR=" + _visMinimapCursorEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("VIS_UNSCATHED=" + _tipsUnscathedEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("VIS_MAP_CURSOR_STYLE=" +
                    _visMapCursorExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMapCursorColorIdx.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMapCursorSize.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visMapCursorThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_ELITE_HEALTH_BARS=" +
                    _visEliteHpBarsEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visEliteHpBarsExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _eliteHpBarWidth.ToString(CultureInfo.InvariantCulture) + "|" +
                    _eliteHpBarHeight.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_ELITE_HITBOX_CIRCLES=" +
                    _visEliteGroundCirclesEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visEliteGroundCirclesExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _eliteGroundCircleThickness.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_SIMULACRUM_HP_BARS=" +
                    _visSimHpBarsEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visSimHpBarsExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _simHpShowOwn.ToString(CultureInfo.InvariantCulture) + "|" +
                    _simHpShowOther.ToString(CultureInfo.InvariantCulture) + "|" +
                    _simHpOwnWidthScale.ToString(CultureInfo.InvariantCulture) + "|" +
                    _simHpOwnHeightScale.ToString(CultureInfo.InvariantCulture) + "|" +
                    _simHpOtherWidthScale.ToString(CultureInfo.InvariantCulture) + "|" +
                    _simHpOtherHeightScale.ToString(CultureInfo.InvariantCulture));

                lines.Add("VIS_DANGEROUS_AFFIX_VISUALS=" + _visDangerousAffixVisualsEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("VIS_DANGEROUS_AFFIX_VISUALS_EXPANDED=" + _visDangerousAffixVisualsExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_PLAGUED=" + _affixPlagued.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_ARCANE_SPAWN=" + _affixArcaneSpawn.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_MOLTEN_EXPLOSION=" + _affixMoltenExplosion.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_DESECRATOR=" + _affixDesecrator.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_THUNDERSTORM=" + _affixThunderstorm.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_FROZEN=" + _affixFrozen.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_FROZEN_PULSE=" + _affixFrozenPulse.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_GHOM=" + _affixGhomGas.ToString(CultureInfo.InvariantCulture));
                lines.Add("EXPLOSIVE_GROTESQUE=" + _explosiveGrotesque.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_ORBITER=" + _affixOrbiter.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_WALLER=" + _affixWaller.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_WORMHOLE_MINES=" + _affixWormholeMines.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_FALLING_ROCKS=" + _affixBossFallingRocks.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_LEAP_TELEGRAPHS=" + _affixBossLeapTelegraphs.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_METEORS=" + _affixBossMeteors.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_ECHOING_NIGHTMARE_METEORS=" + _affixEchoingNightmareMeteors.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_KULLE_HAZARDS=" + _affixBossKulleHazards.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_BLIGHTER_HAZARDS=" + _affixBossBlighterHazards.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_RATKING_HAZARDS=" + _affixBossRatKingHazards.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_ADRIA_GEYSERS=" + _affixBossAdriaGeysers.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_BUTCHER_FIRE=" + _affixBossButcherFire.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_RIME_HAZARDS=" + _affixBossRimeHazards.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_SHOCK_TOWER_HAZARDS=" + _affixShockTowerHazards.ToString(CultureInfo.InvariantCulture));
                lines.Add("AFFIX_BOSS_SANDMONSTER_TURRET_HAZARDS=" + _affixBossSandmonsterTurretHazards.ToString(CultureInfo.InvariantCulture));
                lines.Add("ELITE_AFFIX_LABELS=" + _eliteAffixLabelsEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("DANGEROUS_MONSTER_LABELS=" + _dangerousMonsterLabelsEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("VIS_PLAYER_COE=" +
                    _visPlayerCoeEnabled.ToString(CultureInfo.InvariantCulture) + "|" +
                    _visPlayerCoeExpanded.ToString(CultureInfo.InvariantCulture) + "|" +
                    _playerCoeOpacity.ToString(CultureInfo.InvariantCulture) + "|" +
                    _playerCoeSizeMultiplier.ToString(CultureInfo.InvariantCulture));
                lines.Add("PLAYER_COE_HOTKEY=" + _playerCoeHotkey.ToString());
                lines.Add("PLAYER_COE_ELEMENT_HOTKEY=" + _playerCoeElementHotkey.ToString());
                lines.Add("VIS_PARTY_INSPECTOR_EXPANDED=" + _visPartyInspectorExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("PARTY_INSPECTOR_HOTKEY=" + _partyInspectorHotkey.ToString());
                lines.Add("TIPS_PLAYER_MARKER_HOTKEY=" + _tipsPlayerMarkerHotkey.ToString());

                lines.Add("OPEN_GR_MAP_OVERRIDE=" + _riftMapSelectionHasOverride.ToString(CultureInfo.InvariantCulture));
                lines.Add("OPEN_GR_MAP_IDS=" + string.Join("|", _riftEnabledMapIds.OrderBy(v => v).Select(v => v.ToString(CultureInfo.InvariantCulture)).ToArray()));
                lines.Add("AUTO_LOOT_EXPANDED=" + _autoLootExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("ZDH_HELPER_EXPANDED=" + _zdhHelperExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("SANCTIFIED_MONK_EXPANDED=" + _genMonkExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("RAIMENT_DASH_EXPANDED=" + _monkDashExpanded.ToString(CultureInfo.InvariantCulture));
                foreach (var option in MonkDashMenuOptions)
                {
                    bool value;
                    if (_monkDashOverrides.TryGetValue(option.Id, out value))
                        lines.Add("RAIMENT_DASH_OPTION_" + option.Id.ToUpperInvariant() + "=" + value.ToString(CultureInfo.InvariantCulture));
                }
                lines.Add("SANCTIFIED_IMPALE_EXPANDED=" + _impaleExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_ENABLED=" + _autoLootEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_PAUSE_HOTKEY=" + _autoLootPauseHotkey.ToString());
                lines.Add("AUTO_LOOT_PRIMALS=" + _autoLootPrimals.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_ANCIENTS=" + _autoLootAncients.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_LEGENDARIES=" + _autoLootLegendaries.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_GEMS=" + _autoLootGems.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_GIFTS=" + _autoLootGifts.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_SCREAMS=" + _autoLootScreams.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_TRASH=" + _autoLootTrash.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_MATERIALS=" + _autoLootMaterials.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_DEATHS_BREATH=" + _autoLootDeathsBreath.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_TALK_TO_URSHI=" + _autoLootTalkToUrshi.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_NORMAL_RANGE=" + _autoLootNormalRangeYards.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTO_LOOT_EVENT_RANGE=" + _autoLootEventRangeYards.ToString(CultureInfo.InvariantCulture));


                lines.Add("TOGGLE_CATEGORY=" + _activeToggleCategory);
                lines.Add("TOGGLE_DETAIL_SCROLL=" + _toggleDetailScroll.ToString(CultureInfo.InvariantCulture));
                lines.Add("GLOBAL_TTS_ENABLED=" + _globalTtsEnabled);
                lines.Add("GLOBAL_TTS_VOLUME=" + _globalTtsVolume.ToString(CultureInfo.InvariantCulture));
                lines.Add("WOL_ASSIST_ENABLED=" + _waveOfLightAssistEnabled);
                if (_waveOfLightAssistKey != Key.Unknown)
                    lines.Add("WOL_ASSIST_HOTKEY=" + _waveOfLightAssistKey);
                lines.Add("ZBARB_AUTOSNAP_HOTKEY=" + _zbarbAutoSnapHotkey);
                lines.Add("ZBARB_AUTOSNAP_EXPANDED=" + _zbarbAutoSnapExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("ZBARB_AUTOSNAP_CONE_DEGREES=" + _zbarbAutoSnapConeDegrees.ToString(CultureInfo.InvariantCulture));
                TrimTtsCustomMessages();
                lines.Add("TTS_BROADCAST_EXPANDED=" + _ttsBroadcastExpanded);
                lines.Add("TTS_CUSTOM_DEFAULTS_SEEDED=" + _ttsCustomDefaultsSeeded.ToString(CultureInfo.InvariantCulture));
                lines.Add("TTS_CUSTOM_DEFAULTS_SEED_VERSION=" + _ttsCustomDefaultsSeedVersion.ToString(CultureInfo.InvariantCulture));
                lines.Add("TTS_CUSTOM_COUNT=" + _ttsCustomMessages.Count.ToString(CultureInfo.InvariantCulture));

                for (int i = 0; i < _ttsCustomMessages.Count; i++)
                {
                    var msg = _ttsCustomMessages[i];
                    if (msg == null)
                        continue;

                    lines.Add("TTS_CUSTOM_" + i.ToString(CultureInfo.InvariantCulture) + "_HOTKEY=" + msg.Hotkey);
                    lines.Add("TTS_CUSTOM_" + i.ToString(CultureInfo.InvariantCulture) + "_TEXT=" + EncodeSettingText(msg.Text));
                }

                lines.Add("INVENTORY_DROP_EXPANDED=" + _inventoryDropExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("INVENTORY_DROP_ENABLED=" + _inventoryDropEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("INVENTORY_DROP_NONBOUND_LEGENDARY=" + _inventoryDropNonAccountLegendaries.ToString(CultureInfo.InvariantCulture));
                lines.Add("INVENTORY_DROP_TRASH=" + _inventoryDropTrash.ToString(CultureInfo.InvariantCulture));
                lines.Add("INVENTORY_DROP_GIFTS=" + _inventoryDropGifts.ToString(CultureInfo.InvariantCulture));
                lines.Add("INVENTORY_DROP_SCREAMS=" + _inventoryDropScreams.ToString(CultureInfo.InvariantCulture));
                lines.Add("INVENTORY_DROP_GEMS=" + _inventoryDropGems.ToString(CultureInfo.InvariantCulture));

                lines.Add("PESTILENCE_RGK_EXPANDED=" + _pestilenceRgkExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_NORMAL_STACKS=" + _pestilenceRgkNormalStacks.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_POWER_STACKS=" + _pestilenceRgkPowerStacks.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_AUTOSNAP=" + _pestilenceRgkAutoSnap.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_AUTOSIPHON=" + _pestilenceRgkAutoSiphon.ToString(CultureInfo.InvariantCulture));
            lines.Add("PESTILENCE_RGK_WEAVE=" + _pestilenceRgkWeave.ToString(CultureInfo.InvariantCulture));
            lines.Add("PESTILENCE_RGK_TRAVEL=" + _pestilenceRgkTravel.ToString(CultureInfo.InvariantCulture));
            lines.Add("PESTILENCE_RGK_AUTO_ASSIST=" + _pestilenceRgkAutoAssist.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_LATE_REFRESH=" + _pestilenceRgkLateRefreshAssist.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_DEBUFF_PRIORITY=" + _pestilenceRgkPrioritizeDebuffed.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_INCLUDE_TRASH=" + _pestilenceRgkIncludeTrash.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_CURSOR_RESTORE=" + _pestilenceRgkCursorRestore.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_TARGET_RANGE=" + _pestilenceRgkTargetRange.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_JUGGER_LOCK=" + _pestilenceRgkJuggerHotkeyEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_JUGGER_HOTKEY=" + _pestilenceRgkJuggerHotkeyVk.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_OCULUS_HOTKEY=" + _pestilenceRgkOculusHotkeyVk.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_RG_ASSIST=" + _pestilenceRgkRgAssist.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_TARGET_LINE_RETICLE=" + _pestilenceRgkShowTargetLineReticle.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_ZEI_CIRCLE=" + _pestilenceRgkZeiCircle.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_ZEI_EXPANDED=" + _pestilenceRgkZeiExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_ZEI_COLOR=" + _pestilenceRgkZeiColorIdx.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_ZEI_TONE=" + _pestilenceRgkZeiTone.ToString(CultureInfo.InvariantCulture));
                lines.Add("PESTILENCE_RGK_ZEI_THICKNESS=" + _pestilenceRgkZeiThickness.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_EXPANDED=" + _inariusRgkExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_NORMAL_STACKS=" + _inariusRgkNormalStacks.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_POWER_STACKS=" + _inariusRgkPowerStacks.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_AUTOSNAP=" + _inariusRgkAutoSnap.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_AUTOSIPHON=" + _inariusRgkAutoSiphon.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_LATE_REFRESH=" + _inariusRgkLateRefreshAssist.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_DEBUFF_PRIORITY=" + _inariusRgkPrioritizeDebuffed.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_AGGRESSIVE_SCAN=" + _inariusRgkAggressiveScan.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_INCLUDE_TRASH=" + _inariusRgkIncludeTrash.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_CURSOR_RESTORE=" + _inariusRgkCursorRestore.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_RANGE_INDICATOR=" + _inariusRgkShowRangeIndicator.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_TARGET_LINE_RETICLE=" + _inariusRgkShowTargetLineReticle.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_JUGGER_LOCK=" + _inariusRgkJuggerHotkeyEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_JUGGER_HOTKEY=" + _inariusRgkJuggerHotkeyVk.ToString(CultureInfo.InvariantCulture));
                lines.Add("INARIUS_RGK_RG_ASSIST=" + _inariusRgkRgAssist.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSKILL_KEYBINDS_EXPANDED=" + _autoSkillKeybindsExpanded.ToString(CultureInfo.InvariantCulture));

                // AutoSnap
                lines.Add("AUTOSNAP_EXPANDED=" + _autoSnapExpanded.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_MODE=" + Math.Max(0, Math.Min(1, _autoSnapMode)).ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_MELEE_RANGE=" + Math.Max(0, Math.Min(80, _autoSnapMeleeRangeYards)).ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_RANGED_RANGE=" + Math.Max(0, Math.Min(80, _autoSnapRangedRangeYards)).ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_LEFT_FORCE_STANDSTILL=" + _autoSnapLeftClickForceStandStill.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_RESTORE_CURSOR=" + _autoSnapRestoreCursor.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_IGNORE_JUGGERNAUTS=" + _autoSnapIgnoreJuggernauts.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_IGNORE_MINIONS=" + _autoSnapIgnoreMinions.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_HOTKEYS_ENABLED=" + _asHotkeysEnabled.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_HOTKEYS_ONLY=" + _asHotkeysOnly.ToString(CultureInfo.InvariantCulture));
                lines.Add("AUTOSNAP_HOTKEYS_EXPANDED=" + _autoSnapHotkeysExpanded.ToString(CultureInfo.InvariantCulture));

                for (int i = 0; i < _asEnabled.Length; i++)
                    lines.Add("AUTOSNAP_SLOT_" + i.ToString(CultureInfo.InvariantCulture) + "=" + _asEnabled[i].ToString(CultureInfo.InvariantCulture));

                for (int i = 0; i < _asHotkeyKeys.Length; i++)
                    lines.Add("AUTOSNAP_HOTKEY_" + i.ToString(CultureInfo.InvariantCulture) + "=" + _asHotkeyKeys[i].ToString());

                foreach (var fav in _favorites)
                {
                    if (fav == null || string.IsNullOrWhiteSpace(fav.TypeName)) continue;
                    lines.Add("FAVORITE=" + fav.TypeName + "|" + (fav.DisplayName ?? string.Empty).Replace("|", "/"));
                }
                foreach (var kv in _pluginEnabledOverrides.OrderBy(k => k.Key))
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                        lines.Add("PLUGIN_ENABLED=" + kv.Key + "|" + kv.Value.ToString(CultureInfo.InvariantCulture));
                }

                lock (_settingsWriteGate)
                {
                    lines[versionIndex] = "S7O_VERSION=" + _s7oInstalledVersion;
                    File.WriteAllLines(path, lines.ToArray());
                }
                return true;
            }
            catch (Exception ex)
            {
                LogDebug("Settings save failed: " + ex.Message);
                return false;
            }
        }


        private void ParsePlayerCoeVisualLine(string val)
        {
            string[] p = (val ?? string.Empty).Split('|');
            if (p.Length < 4)
                return;

            _visPlayerCoeEnabled = ParseBool(p[0], _visPlayerCoeEnabled);
            _visPlayerCoeExpanded = ParseBool(p[1], _visPlayerCoeExpanded);
            TryParseFloat(p[2], ref _playerCoeOpacity);
            TryParseFloat(p[3], ref _playerCoeSizeMultiplier);

            _playerCoeOpacity = ViClampF(_playerCoeOpacity, 0.10f, 1.00f);
            _playerCoeSizeMultiplier = ViClampF(_playerCoeSizeMultiplier, 0.20f, 1.50f);
        }

        private void ParseUnscathedSettings(string val)
        {
            string[] p = (val ?? string.Empty).Split('|');
            _tipsUnscathedEnabled = ParseBool(p[0], _tipsUnscathedEnabled);
        }

        private void ParseMapCursorStyle(string val)
        {
            if (string.IsNullOrWhiteSpace(val)) return;
            string[] p = val.Split('|');
            if (p.Length > 0) _visMapCursorExpanded = ParseBool(p[0], _visMapCursorExpanded);
            int color;
            if (p.Length > 1 && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out color))
                _visMapCursorColorIdx = ViClamp(color, 0, 7);
            float value;
            if (p.Length > 2 && float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                !float.IsNaN(value) && !float.IsInfinity(value))
                _visMapCursorSize = ViClampF(value, 0.5f, 3.0f);
            if (p.Length > 3 && float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                !float.IsNaN(value) && !float.IsInfinity(value))
                _visMapCursorThickness = ViClampF(value, 0.5f, 5.0f);
        }

        private static string MigrateMapCursorTypeName(string name)
        {
            return string.Equals(name, "MinimapCursorPlugin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Turbo.Plugins.johnbl.MinimapCursorPlugin", StringComparison.OrdinalIgnoreCase)
                ? "MapCursor" : name;
        }

        private void ParseTipsHelperVisualLine(string val)
        {
            string[] p = (val ?? string.Empty).Split('|');
            if (p.Length < 31)
                return;

            _visTipsHelperEnabled = ParseBool(p[0], _visTipsHelperEnabled);
            _visTipsHelperExpanded = ParseBool(p[1], _visTipsHelperExpanded);
            _tipsPrimalEnabled = ParseBool(p[2], _tipsPrimalEnabled);
            _tipsPrimalArrows = ParseBool(p[3], _tipsPrimalArrows);
            _tipsPrimalText = ParseBool(p[4], _tipsPrimalText);
            TryParseInt(p[5], ref _tipsPrimalTextColorIdx);
            TryParseInt(p[6], ref _tipsPrimalTextTone);
            TryParseFloat(p[7], ref _tipsPrimalTextSize);
            TryParseInt(p[8], ref _tipsPrimalDurationSec);
            _tipsAncientEnabled = ParseBool(p[9], _tipsAncientEnabled);
            _tipsAncientArrows = ParseBool(p[10], _tipsAncientArrows);
            _tipsAncientText = ParseBool(p[11], _tipsAncientText);
            TryParseInt(p[12], ref _tipsAncientTextColorIdx);
            TryParseInt(p[13], ref _tipsAncientTextTone);
            TryParseFloat(p[14], ref _tipsAncientTextSize);
            TryParseInt(p[15], ref _tipsAncientDurationSec);
            _tipsHealthGlobes = ParseBool(p[16], _tipsHealthGlobes);
            _tipsProgressOrbs = ParseBool(p[17], _tipsProgressOrbs);
            TryParseFloat(p[18], ref _tipsHealthDotSize);
            TryParseFloat(p[19], ref _tipsProgressDotSize);
            _tipsPlayerMarkers = ParseBool(p[20], _tipsPlayerMarkers);
            TryParseInt(p[21], ref _tipsPlayer1ColorIdx);
            TryParseInt(p[22], ref _tipsPlayer1Tone);
            TryParseInt(p[23], ref _tipsPlayer2ColorIdx);
            TryParseInt(p[24], ref _tipsPlayer2Tone);
            TryParseInt(p[25], ref _tipsPlayer3ColorIdx);
            TryParseInt(p[26], ref _tipsPlayer3Tone);
            TryParseInt(p[27], ref _tipsPlayer4ColorIdx);
            TryParseInt(p[28], ref _tipsPlayer4Tone);
            TryParseFloat(p[29], ref _tipsPlayerGroundSize);
            TryParseFloat(p[30], ref _tipsPlayerMinimapDotSize);
            if (p.Length > 31)
                _tipsBloodIsPowerTracker = ParseBool(p[31], _tipsBloodIsPowerTracker);

            _tipsPrimalTextColorIdx = ViClamp(_tipsPrimalTextColorIdx, 0, 7);
            _tipsPrimalTextTone = ViClamp(_tipsPrimalTextTone, 0, 10);
            _tipsPrimalTextSize = ViClampF(_tipsPrimalTextSize, 6f, 24f);
            _tipsPrimalDurationSec = ViClamp(_tipsPrimalDurationSec, 0, 10);
            _tipsAncientTextColorIdx = ViClamp(_tipsAncientTextColorIdx, 0, 7);
            _tipsAncientTextTone = ViClamp(_tipsAncientTextTone, 0, 10);
            _tipsAncientTextSize = ViClampF(_tipsAncientTextSize, 6f, 24f);
            _tipsAncientDurationSec = ViClamp(_tipsAncientDurationSec, 0, 10);
            _tipsHealthDotSize = ViClampF(_tipsHealthDotSize, 0.30f, 3.0f);
            _tipsProgressDotSize = ViClampF(_tipsProgressDotSize, 0.30f, 3.5f);
            _tipsPlayer1ColorIdx = ViClamp(_tipsPlayer1ColorIdx, 0, 7);
            _tipsPlayer1Tone = ViClamp(_tipsPlayer1Tone, 0, 10);
            _tipsPlayer2ColorIdx = ViClamp(_tipsPlayer2ColorIdx, 0, 7);
            _tipsPlayer2Tone = ViClamp(_tipsPlayer2Tone, 0, 10);
            _tipsPlayer3ColorIdx = ViClamp(_tipsPlayer3ColorIdx, 0, 7);
            _tipsPlayer3Tone = ViClamp(_tipsPlayer3Tone, 0, 10);
            _tipsPlayer4ColorIdx = ViClamp(_tipsPlayer4ColorIdx, 0, 7);
            _tipsPlayer4Tone = ViClamp(_tipsPlayer4Tone, 0, 10);
            _tipsPlayerGroundSize = ViClampF(_tipsPlayerGroundSize, 12f, 60f);
            _tipsPlayerMinimapDotSize = ViClampF(_tipsPlayerMinimapDotSize, 3f, 14f);
        }

        private void ParseEliteHealthBarsVisualLine(string val)
        {
            string[] p = (val ?? string.Empty).Split('|');
            if (p.Length < 4)
                return;

            _visEliteHpBarsEnabled = ParseBool(p[0], _visEliteHpBarsEnabled);
            _visEliteHpBarsExpanded = ParseBool(p[1], _visEliteHpBarsExpanded);
            TryParseFloat(p[2], ref _eliteHpBarWidth);
            TryParseFloat(p[3], ref _eliteHpBarHeight);

            // Older settings embedded circle state and thickness in this line.
            // The new independent circle feature intentionally starts OFF, but
            // preserve a customized legacy thickness for the user.
            if (p.Length >= 6)
            {
                int thicknessIndex = p.Length >= 8 ? 7 : 5;
                TryParseFloat(p[thicknessIndex], ref _eliteGroundCircleThickness);
            }

            _eliteHpBarWidth = ViClampF(_eliteHpBarWidth, 120.0f, 500.0f);
            _eliteHpBarHeight = ViClampF(_eliteHpBarHeight, 8.0f, 50.0f);
            _eliteGroundCircleThickness = ViClampF(_eliteGroundCircleThickness, 0.5f, 10.0f);
        }

        private void ParseEliteHitboxCirclesVisualLine(string val)
        {
            string[] p = (val ?? string.Empty).Split('|');
            if (p.Length < 3)
                return;

            _visEliteGroundCirclesEnabled = ParseBool(
                p[0], _visEliteGroundCirclesEnabled);
            _visEliteGroundCirclesExpanded = ParseBool(
                p[1], _visEliteGroundCirclesExpanded);
            TryParseFloat(p[2], ref _eliteGroundCircleThickness);
            _eliteGroundCircleThickness = ViClampF(
                _eliteGroundCircleThickness, 0.5f, 10.0f);
        }

        private void ParseSimHpBarsVisualLine(string val)
        {
            string[] p = (val ?? string.Empty).Split('|');
            if (p.Length < 8)
                return;

            _visSimHpBarsEnabled = ParseBool(p[0], _visSimHpBarsEnabled);
            _visSimHpBarsExpanded = ParseBool(p[1], _visSimHpBarsExpanded);
            _simHpShowOwn = ParseBool(p[2], _simHpShowOwn);
            _simHpShowOther = ParseBool(p[3], _simHpShowOther);
            TryParseFloat(p[4], ref _simHpOwnWidthScale);
            TryParseFloat(p[5], ref _simHpOwnHeightScale);
            TryParseFloat(p[6], ref _simHpOtherWidthScale);
            TryParseFloat(p[7], ref _simHpOtherHeightScale);

            _simHpOwnWidthScale = ViClampF(_simHpOwnWidthScale, 0.30f, 2.50f);
            _simHpOwnHeightScale = ViClampF(_simHpOwnHeightScale, 0.50f, 3.00f);
            _simHpOtherWidthScale = ViClampF(_simHpOtherWidthScale, 0.30f, 2.50f);
            _simHpOtherHeightScale = ViClampF(_simHpOtherHeightScale, 0.50f, 3.00f);
        }

        private static void TryParseInt(string raw, ref int value)
        {
            int parsed;
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                value = parsed;
        }

        private static void TryParseFloat(string raw, ref float value)
        {
            float parsed;
            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                value = parsed;
        }
        private static bool IsMacroSection(string section)
        {
            return string.Equals(section, MacroFavoritesSection, StringComparison.OrdinalIgnoreCase)
                || MacroSectionNames.Contains(section, StringComparer.OrdinalIgnoreCase);
        }

        private void LoadSettings()
        {
            bool settingsMigrationApplied = false;
            bool s7oVersionSettingFound = false;
            bool riftInfoOffsetFound = false;
            _riftInfoOffsetY = 0;
            bool updateSavedS7oVersion = false;
            Version bundledVersion = Version.Parse(DefaultS7oVersion);
            _s7oInstalledVersion = DefaultS7oVersion;
            bool? savedDotAuto = null;
            _loadedSettingsVersion = 0;
            _monkDashExpanded = false;
            _monkDashOverrides.Clear();
            _collapsedMacroSections.Clear();
            _favorites.Clear();
            _pluginEnabledOverrides.Clear();
            _ttsCustomMessages.Clear();
            SyncTtsCustomRuntimeLists();
            _ttsCustomMessageHotkeyCaptureIndex = -1;
            _ttsCustomMessageEditIndex = -1;

            string officialPath = SettingsPath();
            string readPath = SelectSettingsReadPath();

            try
            {
                if (!File.Exists(readPath))
                {
                    _activePage = NormalizeMenuPage(_activePage);
                    NormalizePluginsTabForEmptyFavorites();
                    SeedDefaultDisabledPluginOverrides();
                    SeedDefaultTtsCustomMessagesIfNeeded();
                    EnsureAtLeastOneTtsCustomMessageRowIfExpanded();
                    SyncTtsCustomRuntimeLists();
                    RequestPluginCacheRefresh();
                    SaveSettings();
                    return;
                }

                foreach (string raw in File.ReadAllLines(readPath))
                {
                    string line = raw == null ? string.Empty : raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim().ToUpperInvariant();
                    string val = line.Substring(eq + 1).Trim();

                    if (key == "SETTINGS_VERSION")
                    {
                        int iv;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                            _loadedSettingsVersion = iv;
                    }
                    else if (key == "S7O_VERSION")
                    {
                        Version parsed;
                        if (Version.TryParse(val, out parsed))
                        {
                            updateSavedS7oVersion = parsed < bundledVersion;
                            _s7oInstalledVersion = updateSavedS7oVersion ? DefaultS7oVersion : parsed.ToString();
                            s7oVersionSettingFound = true;
                        }
                    }
                    else if (key == "SHOW_DOT") _showDot = ParseBool(val, _showDot);
                    else if (key == "RIFT_INFO_OFFSET_Y")
                    {
                        riftInfoOffsetFound = true;
                        int offset;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset))
                            _riftInfoOffsetY = ViClamp(offset, 0, 500);
                    }
                    else if (key == "XP_TRACKER_ENABLED") _xpTrackerEnabled = ParseBool(val, _xpTrackerEnabled);
                    else if (key == "MINIMAP_EXPANDED") _minimapExpanded = ParseBool(val, _minimapExpanded);
                    else if (key == "XP_TRACKER_EXPANDED") _xpTrackerExpanded = ParseBool(val, _xpTrackerExpanded);
                    else if (key == "PLAYER_BUFFS_EXPANDED") _playerBuffsExpanded = ParseBool(val, _playerBuffsExpanded);
                    else if (key == "XP_TRACKER_PERSIST") _xpTrackerPersist = ParseBool(val, _xpTrackerPersist);
                    else if (key == "EDIT_MODE") _editMode = ParseBool(val, _editMode);
                    else if (key == "HOVER_TIPS") HoverTipsEnabled = ParseBool(val, HoverTipsEnabled);
                    else if (key == "MENU_CURSOR") _menuCursorEnabled = ParseBool(val, _menuCursorEnabled);
                    else if (key == "MENU_HOTKEY")
                    {
                        Key hk;
                        if (Enum.TryParse<Key>(val, true, out hk)) MenuHotkey = hk;
                    }
                    else if (key == "DEBUG_LOGGING") _debugLogging = ParseBool(val, _debugLogging);
                    else if (key == "PAGE")
                    {
                        _activePage = ParseMenuPageSetting(val, _loadedSettingsVersion);
                    }
                    else if (key == "TAB")
                    {
                        ManagerTab tab;
                        if (Enum.TryParse<ManagerTab>(val, true, out tab) &&
                            Enum.IsDefined(typeof(ManagerTab), tab))
                        {
                            _activeTab = tab;
                        }
                    }
                    else if (key == "WINDOW")
                    {
                        _windowRect = ParseRect(val, _windowRect);
                        // Upgrade window height if saved from older/smaller settings
                        if (_windowRect.Height < 750f)
                            _windowRect.Height = 770f;
                    }
                    else if (key == "DOT") _dotRect = ParseRect(val, _dotRect);
                    else if (key == "DOT_AUTO" && bool.TryParse(val, out bool dotAuto)) savedDotAuto = dotAuto;
                    else if (key == "VIS_MENU_BUTTON") ParseMenuButtonVisualLine(val);
                    else if (key == "AUTOGEM_EXPANDED") _autoGemExpanded = ParseBool(val, _autoGemExpanded);
                    else if (key == "AUTOGEM_SPEC_EXPANDED") _autoGemSpecificExpanded = ParseBool(val, _autoGemSpecificExpanded);
                    else if (key == "AUTOGEM_SPEC_SCROLL")
                    {
                        int iv;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                            _autoGemSpecificScroll = Math.Max(0, iv);
                    }
                    else if (key == "HOTKEYS_EXPANDED") _hotkeysExpanded = ParseBool(val, _hotkeysExpanded);
                    else if (key == "MACRO_FAVORITE"  && !string.IsNullOrWhiteSpace(val)) _macroFavorites.Add(val);
                    else if (key == "MACRO_COLLAPSED_SECTION" && IsMacroSection(val)) _collapsedMacroSections.Add(val);
                    else if (key == "VISUAL_FAVORITE" && !string.IsNullOrWhiteSpace(val)) _visualFavorites.Add(val);
                    else if (key == "VIS_CLICK")
                    {
                        ParseVisClickLine(val);
                    }
                    else if (key == "VIS_PLAYER")
                    {
                        ParseVisLine(
                            val,
                            out _visPlayerCircleEnabled,
                            out _visPlayerCircleExpanded,
                            ref _visPlayerCircleYards,
                            ref _visPlayerCircleColorIdx,
                            ref _visPlayerCircleTone,
                            ref _visPlayerCircleThickness);
                    }
                    else if (key == "VIS_MOUSE")
                    {
                        ParseVisLine(
                            val,
                            out _visMouseCircleEnabled,
                            out _visMouseCircleExpanded,
                            ref _visMouseCircleYards,
                            ref _visMouseCircleColorIdx,
                            ref _visMouseCircleTone,
                            ref _visMouseCircleThickness);
                    }
                    else if (key == "VIS_LINE")
                    {
                        float unused = 0f;

                        ParseVisLine(
                            val,
                            out _visLineToTargetEnabled,
                            out _visLineToTargetExpanded,
                            ref unused,
                            ref _visLineToTargetColorIdx,
                            ref _visLineToTargetTone,
                            ref _visLineToTargetThickness);
                    }
                    else if (key == "VIS_RETICLE")
                    {
                        float unused = 0f;

                        ParseVisLine(
                            val,
                            out _visTargetReticleEnabled,
                            out _visTargetReticleExpanded,
                            ref _visTargetReticleSize,
                            ref _visTargetReticleColorIdx,
                            ref _visTargetReticleTone,
                            ref unused);
                    }
                    else if (key == "VIS_OUTLINE")
                    {
                        float unused = 0f;

                        ParseVisLine(
                            val,
                            out _visReticleOutlineEnabled,
                            out _visReticleOutlineExpanded,
                            ref unused,
                            ref _visReticleOutlineColorIdx,
                            ref _visReticleOutlineTone,
                            ref _visReticleOutlineThickness);
                    }
                    else if (key == "VIS_MINION")
                    {
                        float unused = 0f;

                        ParseVisLine(
                            val,
                            out _visMinionCirclesEnabled,
                            out _visMinionCirclesExpanded,
                            ref unused,
                            ref _visMinionColorIdx,
                            ref _visMinionTone,
                            ref _visMinionThickness);
                    }
                    else if (key == "VIS_GUARDIAN_SENTRY")
                    {
                        float unused = 0f;
                        ParseVisLine(val, out _visGuardianSentryEnabled, out _visGuardianSentryExpanded, ref unused, ref _visGuardianSentryColorIdx, ref _visGuardianSentryTone, ref _visGuardianSentryThickness);
                        _visGuardianSentryThickness = ViClampF(_visGuardianSentryThickness, 0.5f, 8f);
                    }
                    else if (key == "VIS_VALLEY_OF_DEATH")
                    {
                        float unused = 0f;
                        ParseVisLine(val, out _visValleyOfDeathEnabled, out _visValleyOfDeathExpanded, ref unused, ref _visValleyOfDeathColorIdx, ref _visValleyOfDeathTone, ref _visValleyOfDeathThickness);
                        _visValleyOfDeathThickness = ViClampF(_visValleyOfDeathThickness, 0.5f, 8f);
                    }
                    else if (key == "VIS_SIPHON")
                    {
                        float unused = 0f;

                        ParseVisLine(
                            val,
                            out _visSiphonEnabled,
                            out _visSiphonExpanded,
                            ref _visSiphonDotSize,
                            ref _visSiphonColorIdx,
                            ref _visSiphonTone,
                            ref unused);
                    }
                    else if (key == "VIS_TIPS_HELPER")
                    {
                        ParseTipsHelperVisualLine(val);
                    }
                    else if (key == "VIS_MINIMAP_CURSOR")
                    {
                        _visMinimapCursorEnabled = ParseBool(val, _visMinimapCursorEnabled);
                    }
                    else if (key == "VIS_UNSCATHED")
                    {
                        ParseUnscathedSettings(val);
                    }
                    else if (key == "VIS_MAP_CURSOR_STYLE")
                    {
                        ParseMapCursorStyle(val);
                    }
                    else if (key == "VIS_ELITE_HEALTH_BARS")
                    {
                        ParseEliteHealthBarsVisualLine(val);
                    }
                    else if (key == "VIS_ELITE_HITBOX_CIRCLES")
                    {
                        ParseEliteHitboxCirclesVisualLine(val);
                    }
                    else if (key == "VIS_SIMULACRUM_HP_BARS")
                    {
                        ParseSimHpBarsVisualLine(val);
                    }
                    else if (key == "VIS_DANGEROUS_AFFIX_VISUALS")
                    {
                        _visDangerousAffixVisualsEnabled = ParseBool(val, _visDangerousAffixVisualsEnabled);
                    }
                    else if (key == "VIS_DANGEROUS_AFFIX_VISUALS_EXPANDED")
                    {
                        _visDangerousAffixVisualsExpanded = ParseBool(val, _visDangerousAffixVisualsExpanded);
                    }
                    // Legacy setting aliases.
                    else if (key == "VIS_DANGER_ZONES")
                    {
                        _visDangerousAffixVisualsEnabled = ParseBool(val, _visDangerousAffixVisualsEnabled);
                    }
                    else if (key == "VIS_DANGER_ZONES_EXPANDED")
                    {
                        _visDangerousAffixVisualsExpanded = ParseBool(val, _visDangerousAffixVisualsExpanded);
                    }
                    else if (key == "AFFIX_PLAGUED")
                    {
                        _affixPlagued = ParseBool(val, _affixPlagued);
                    }
                    else if (key == "AFFIX_ARCANE_SPAWN")
                    {
                        _affixArcaneSpawn = ParseBool(val, _affixArcaneSpawn);
                    }
                    else if (key == "AFFIX_MOLTEN_EXPLOSION")
                    {
                        _affixMoltenExplosion = ParseBool(val, _affixMoltenExplosion);
                    }
                    else if (key == "AFFIX_DESECRATOR")
                    {
                        _affixDesecrator = ParseBool(val, _affixDesecrator);
                    }
                    else if (key == "AFFIX_THUNDERSTORM")
                    {
                        _affixThunderstorm = ParseBool(val, _affixThunderstorm);
                    }
                    else if (key == "AFFIX_FROZEN")
                    {
                        _affixFrozen = ParseBool(val, _affixFrozen);
                    }
                    else if (key == "AFFIX_FROZEN_BALL")
                    {
                        _affixFrozen = ParseBool(val, _affixFrozen);
                    }
                    else if (key == "AFFIX_FROZEN_PULSE")
                    {
                        _affixFrozenPulse = ParseBool(val, _affixFrozenPulse);
                    }
                    else if (key == "AFFIX_GHOM")
                    {
                        _affixGhomGas = ParseBool(val, _affixGhomGas);
                    }
                    else if (key == "EXPLOSIVE_GROTESQUE")
                    {
                        _explosiveGrotesque = ParseBool(val, _explosiveGrotesque);
                    }
                    else if (key == "AFFIX_ORBITER")
                    {
                        _affixOrbiter = ParseBool(val, _affixOrbiter);
                    }
                    else if (key == "AFFIX_WALLER")
                    {
                        _affixWaller = ParseBool(val, _affixWaller);
                    }
                    else if (key == "AFFIX_WORMHOLE_MINES")
                    {
                        _affixWormholeMines = ParseBool(val, _affixWormholeMines);
                    }
                    else if (key == "AFFIX_BOSS_FALLING_ROCKS")
                    {
                        _affixBossFallingRocks = ParseBool(val, _affixBossFallingRocks);
                    }
                    else if (key == "AFFIX_BOSS_LEAP_TELEGRAPHS")
                    {
                        _affixBossLeapTelegraphs = ParseBool(val, _affixBossLeapTelegraphs);
                    }
                    else if (key == "AFFIX_BOSS_METEORS")
                    {
                        _affixBossMeteors = ParseBool(val, _affixBossMeteors);
                    }
                    else if (key == "AFFIX_ECHOING_NIGHTMARE_METEORS")
                    {
                        _affixEchoingNightmareMeteors = ParseBool(val, _affixEchoingNightmareMeteors);
                    }
                    else if (key == "AFFIX_BOSS_KULLE_HAZARDS")
                    {
                        _affixBossKulleHazards = ParseBool(val, _affixBossKulleHazards);
                    }
                    else if (key == "AFFIX_BOSS_BLIGHTER_HAZARDS")
                    {
                        _affixBossBlighterHazards = ParseBool(val, _affixBossBlighterHazards);
                    }
                    else if (key == "AFFIX_BOSS_RATKING_HAZARDS")
                    {
                        _affixBossRatKingHazards = ParseBool(val, _affixBossRatKingHazards);
                    }
                    else if (key == "AFFIX_BOSS_ADRIA_GEYSERS")
                    {
                        _affixBossAdriaGeysers = ParseBool(val, _affixBossAdriaGeysers);
                    }
                    else if (key == "AFFIX_BOSS_BUTCHER_FIRE")
                    {
                        _affixBossButcherFire = ParseBool(val, _affixBossButcherFire);
                    }
                    else if (key == "AFFIX_BOSS_RIME_HAZARDS")
                    {
                        _affixBossRimeHazards = ParseBool(val, _affixBossRimeHazards);
                    }
                    else if (key == "AFFIX_SHOCK_TOWER_HAZARDS")
                    {
                        _affixShockTowerHazards = ParseBool(val, _affixShockTowerHazards);
                    }
                    else if (key == "AFFIX_BOSS_SANDMONSTER_TURRET_HAZARDS")
                    {
                        _affixBossSandmonsterTurretHazards = ParseBool(val, _affixBossSandmonsterTurretHazards);
                    }
                    else if (key == "ELITE_AFFIX_LABELS")
                    {
                        _eliteAffixLabelsEnabled = ParseBool(val, _eliteAffixLabelsEnabled);
                    }
                    else if (key == "DANGEROUS_MONSTER_LABELS")
                    {
                        _dangerousMonsterLabelsEnabled = ParseBool(val, _dangerousMonsterLabelsEnabled);
                    }
                    // Legacy setting aliases.
                    else if (key == "VIS_ELITE_AFFIX_LABELS")
                    {
                        _eliteAffixLabelsEnabled = ParseBool(val, _eliteAffixLabelsEnabled);
                    }
                    else if (key == "VIS_DANGEROUS_MONSTER_LABELS")
                    {
                        _dangerousMonsterLabelsEnabled = ParseBool(val, _dangerousMonsterLabelsEnabled);
                    }
                    else if (key == "VIS_PLAYER_COE")
                    {
                        ParsePlayerCoeVisualLine(val);
                    }
                    else if (key == "PLAYER_COE_HOTKEY")
                    {
                        Key k;
                        if (Enum.TryParse<Key>(val, true, out k) && k != Key.Unknown)
                            _playerCoeHotkey = k;
                    }
                    else if (key == "PLAYER_COE_ELEMENT_HOTKEY")
                    {
                        Key k;
                        if (Enum.TryParse<Key>(val, true, out k) && k != Key.Unknown)
                            _playerCoeElementHotkey = k;
                    }
                    else if (key == "VIS_PARTY_INSPECTOR_EXPANDED")
                    {
                        _visPartyInspectorExpanded = ParseBool(val, _visPartyInspectorExpanded);
                    }
                    else if (key == "PARTY_INSPECTOR_HOTKEY")
                    {
                        Key k;
                        if (Enum.TryParse<Key>(val, true, out k) && k != Key.Unknown)
                            _partyInspectorHotkey = k;
                    }
                    else if (key == "TIPS_PLAYER_MARKER_HOTKEY")
                    {
                        Key k;
                        if (Enum.TryParse<Key>(val, true, out k) && k != Key.Unknown)
                            _tipsPlayerMarkerHotkey = k;
                    }
                    else if (key == "OPEN_GR_MAP_OVERRIDE")
                    {
                        _riftMapSelectionHasOverride = ParseBool(val, _riftMapSelectionHasOverride);
                    }
                    else if (key == "OPEN_GR_MAP_IDS")
                    {
                        ParseOpenGrMapIds(val);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootExpanded = ParseBool(val, _autoLootExpanded);
                    }
                    else if (string.Equals(key, "ZDH_HELPER_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        _zdhHelperExpanded = ParseBool(val, _zdhHelperExpanded);
                    }
                    else if (string.Equals(key, "SANCTIFIED_IMPALE_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        _impaleExpanded = ParseBool(val, _impaleExpanded);
                    }
                    else if (string.Equals(key, "RAIMENT_DASH_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        _monkDashExpanded = ParseBool(val, _monkDashExpanded);
                    }
                    else if (key.StartsWith("RAIMENT_DASH_OPTION_", StringComparison.OrdinalIgnoreCase))
                    {
                        string id = key.Substring("RAIMENT_DASH_OPTION_".Length);
                        bool value;
                        if (bool.TryParse(val, out value) &&
                            MonkDashMenuOptions.Any(o => string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase)))
                            _monkDashOverrides[id] = value;
                    }
                    else if (string.Equals(key, "SANCTIFIED_MONK_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        _genMonkExpanded = ParseBool(val, _genMonkExpanded);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_ENABLED", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootEnabled = ParseBool(val, _autoLootEnabled);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_PAUSE_HOTKEY", StringComparison.OrdinalIgnoreCase))
                    {
                        Key k;
                        if (Enum.TryParse<Key>(val, true, out k) && k != Key.Unknown)
                            _autoLootPauseHotkey = k;
                    }
                    else if (string.Equals(key, "AUTO_LOOT_PRIMALS", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootPrimals = ParseBool(val, _autoLootPrimals);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_ANCIENTS", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootAncients = ParseBool(val, _autoLootAncients);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_LEGENDARIES", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootLegendaries = ParseBool(val, _autoLootLegendaries);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_GEMS", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootGems = ParseBool(val, _autoLootGems);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_GIFTS", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootGifts = ParseBool(val, _autoLootGifts);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_SCREAMS", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootScreams = ParseBool(val, _autoLootScreams);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_TRASH", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootTrash = ParseBool(val, _autoLootTrash);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_MATERIALS", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootMaterials = ParseBool(val, _autoLootMaterials);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_DEATHS_BREATH", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootDeathsBreath = ParseBool(val, _autoLootDeathsBreath);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_TALK_TO_URSHI", StringComparison.OrdinalIgnoreCase))
                    {
                        _autoLootTalkToUrshi = ParseBool(val, _autoLootTalkToUrshi);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_NORMAL_RANGE", StringComparison.OrdinalIgnoreCase))
                    {
                        int iv;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                            _autoLootNormalRangeYards = ClampAutoLootNormalRange(iv);
                    }
                    else if (string.Equals(key, "AUTO_LOOT_EVENT_RANGE", StringComparison.OrdinalIgnoreCase))
                    {
                        int iv;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                            _autoLootEventRangeYards = ClampAutoLootEventRange(iv);
                    }
                    else if (key == "TOGGLE_CATEGORY")
                    {
                        ToggleCategory cat;
                        if (Enum.TryParse<ToggleCategory>(val, true, out cat) &&
                            Enum.IsDefined(typeof(ToggleCategory), cat))
                            _activeToggleCategory = cat;
                        else
                            _activeToggleCategory = ToggleCategory.Visual; // fallback: Experimental/AutoSnap/Alerts → Visual
                    }
                    else if (key == "TOGGLE_DETAIL_SCROLL")
                    {
                        int iv;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                            _toggleDetailScroll = Math.Max(0, iv);
                    }
                    else if (key == "GLOBAL_TTS_ENABLED")
                    {
                        _globalTtsEnabled = ParseBool(val, _globalTtsEnabled);
                    }
                    else if (key == "GLOBAL_TTS_VOLUME")
                    {
                        int iv;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                            _globalTtsVolume = ClampGlobalTtsVolume(iv);
                    }
                    else if (key == "WOL_ASSIST_ENABLED")
                    {
                        _waveOfLightAssistEnabled = ParseBool(val, _waveOfLightAssistEnabled);
                    }
                    else if (key == "WOL_ASSIST_HOTKEY")
                    {
                        if (Enum.TryParse<Key>(val, true, out var wolKey) && KeyToWinKeys(wolKey) != Keys.None)
                            _waveOfLightAssistKey = wolKey;
                    }
                    else if (key == "ZBARB_AUTOSNAP_HOTKEY")
                    {
                        Key k;
                        if (Enum.TryParse<Key>(val, true, out k) && k != Key.Unknown)
                            _zbarbAutoSnapHotkey = k;
                    }
                    else if (key == "ZBARB_AUTOSNAP_EXPANDED")
                    {
                        _zbarbAutoSnapExpanded = ParseBool(val, _zbarbAutoSnapExpanded);
                    }
                    else if (key == "ZBARB_AUTOSNAP_CONE_DEGREES")
                    {
                        int iv;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                            _zbarbAutoSnapConeDegrees = ClampZBarbAutoSnapCone(iv);
                    }
                    else if (key == "TTS_BROADCAST_EXPANDED")
                    {
                        _ttsBroadcastExpanded = ParseBool(val, _ttsBroadcastExpanded);
                    }
                    else if (key == "TTS_CUSTOM_DEFAULTS_SEEDED")
                    {
                        _ttsCustomDefaultsSeeded = ParseBool(val, _ttsCustomDefaultsSeeded);
                    }
                    else if (key == "TTS_CUSTOM_DEFAULTS_SEED_VERSION")
                    {
                        int v;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                            _ttsCustomDefaultsSeedVersion = Math.Max(0, v);
                    }
                    else if (key == "TTS_CUSTOM_COUNT")
                    {
                        int count;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out count))
                        {
                            count = Math.Max(0, Math.Min(MaxTtsCustomMessages, count));
                            while (_ttsCustomMessages.Count < count)
                                _ttsCustomMessages.Add(new TtsCustomMessage());
                            while (_ttsCustomMessages.Count > count)
                                _ttsCustomMessages.RemoveAt(_ttsCustomMessages.Count - 1);
                        }
                    }
                    else if (key.StartsWith("TTS_CUSTOM_", StringComparison.OrdinalIgnoreCase))
                    {
                        TryLoadTtsCustomMessageSetting(key, val);
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inventoryDropExpanded = tmp;
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_ENABLED", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inventoryDropEnabled = tmp;
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_ALL", StringComparison.OrdinalIgnoreCase))
                    {
                        // Legacy setting. Shift+F2 is now always the drop-all hotkey.
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_NONBOUND_LEGENDARY", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inventoryDropNonAccountLegendaries = tmp;
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_TRASH", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inventoryDropTrash = tmp;
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_GIFTS", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inventoryDropGifts = tmp;
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_SCREAMS", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inventoryDropScreams = tmp;
                    }
                    else if (string.Equals(key, "INVENTORY_DROP_GEMS", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inventoryDropGems = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkExpanded = tmp;
                    }
                    else if (key == "PESTILENCE_RGK_NORMAL_STACKS")
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _pestilenceRgkNormalStacks = ClampPestilenceRgkStackTarget(tmp);
                    }
                    else if (key == "PESTILENCE_RGK_POWER_STACKS")
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _pestilenceRgkPowerStacks = ClampPestilenceRgkStackTarget(tmp);
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_AUTOSNAP", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkAutoSnap = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_AUTOSIPHON", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkAutoSiphon = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_WEAVE", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkWeave = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_TRAVEL", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkTravel = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_AUTO_ASSIST", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkAutoAssist = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_LATE_REFRESH", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkLateRefreshAssist = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_DEBUFF_PRIORITY", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkPrioritizeDebuffed = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_INCLUDE_TRASH", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkIncludeTrash = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_CURSOR_RESTORE", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkCursorRestore = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_TARGET_RANGE", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _pestilenceRgkTargetRange = ClampPestilenceRgkTargetRange(tmp);
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_JUGGER_LOCK", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkJuggerHotkeyEnabled = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_JUGGER_HOTKEY", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp) && tmp > 0 && tmp <= ushort.MaxValue)
                            _pestilenceRgkJuggerHotkeyVk = (ushort)tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_OCULUS_HOTKEY", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp) && tmp > 0 && tmp <= ushort.MaxValue)
                            _pestilenceRgkOculusHotkeyVk = (ushort)tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_RG_ASSIST", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkRgAssist = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_TARGET_LINE_RETICLE", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkShowTargetLineReticle = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_ZEI_CIRCLE", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkZeiCircle = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_ZEI_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _pestilenceRgkZeiExpanded = tmp;
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_ZEI_COLOR", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp)) _pestilenceRgkZeiColorIdx = ViClamp(tmp, 0, 7);
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_ZEI_TONE", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp)) _pestilenceRgkZeiTone = ViClamp(tmp, 0, 10);
                    }
                    else if (string.Equals(key, "PESTILENCE_RGK_ZEI_THICKNESS", StringComparison.OrdinalIgnoreCase))
                    {
                        float tmp;
                        if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out tmp)) _pestilenceRgkZeiThickness = ViClampF(tmp, 0.5f, 8.0f);
                    }
                    else if (string.Equals(key, "INARIUS_RGK_EXPANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkExpanded = tmp;
                    }
                    else if (key == "INARIUS_RGK_NORMAL_STACKS")
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _inariusRgkNormalStacks = ClampPestilenceRgkStackTarget(tmp);
                    }
                    else if (key == "INARIUS_RGK_POWER_STACKS")
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _inariusRgkPowerStacks = ClampPestilenceRgkStackTarget(tmp);
                    }
                    else if (string.Equals(key, "INARIUS_RGK_AUTOSNAP", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkAutoSnap = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_AUTOSIPHON", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkAutoSiphon = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_LATE_REFRESH", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkLateRefreshAssist = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_DEBUFF_PRIORITY", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkPrioritizeDebuffed = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_AGGRESSIVE_SCAN", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkAggressiveScan = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_INCLUDE_TRASH", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkIncludeTrash = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_CURSOR_RESTORE", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkCursorRestore = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_RANGE_INDICATOR", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkShowRangeIndicator = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_TARGET_LINE_RETICLE", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkShowTargetLineReticle = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_JUGGER_LOCK", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkJuggerHotkeyEnabled = tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_JUGGER_HOTKEY", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp) && tmp > 0 && tmp <= ushort.MaxValue)
                            _inariusRgkJuggerHotkeyVk = (ushort)tmp;
                    }
                    else if (string.Equals(key, "INARIUS_RGK_RG_ASSIST", StringComparison.OrdinalIgnoreCase))
                    {
                        bool tmp;
                        if (bool.TryParse(val, out tmp)) _inariusRgkRgAssist = tmp;
                    }
                    else if (key == "AUTOSKILL_KEYBINDS_EXPANDED")
                    {
                        _autoSkillKeybindsExpanded = ParseBool(val, _autoSkillKeybindsExpanded);
                    }
                    else if (key == "AUTOSNAP_EXPANDED")
                    {
                        _autoSnapExpanded = ParseBool(val, _autoSnapExpanded);
                    }
                    else if (key == "AUTOSNAP_MODE")
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _autoSnapMode = Math.Max(0, Math.Min(1, tmp));
                    }
                    else if (key == "AUTOSNAP_MELEE_RANGE")
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _autoSnapMeleeRangeYards = Math.Max(0, Math.Min(80, tmp));
                    }
                    else if (key == "AUTOSNAP_RANGED_RANGE")
                    {
                        int tmp;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmp))
                            _autoSnapRangedRangeYards = Math.Max(0, Math.Min(80, tmp));
                    }
                    else if (key == "AUTOSNAP_LEFT_FORCE_STANDSTILL")
                    {
                        _autoSnapLeftClickForceStandStill = ParseBool(val, _autoSnapLeftClickForceStandStill);
                    }
                    else if (key == "AUTOSNAP_RESTORE_CURSOR")
                    {
                        _autoSnapRestoreCursor = ParseBool(val, _autoSnapRestoreCursor);
                    }
                    else if (key == "AUTOSNAP_IGNORE_JUGGERNAUTS")
                    {
                        _autoSnapIgnoreJuggernauts = ParseBool(val, _autoSnapIgnoreJuggernauts);
                    }
                    else if (key == "AUTOSNAP_IGNORE_MINIONS")
                    {
                        _autoSnapIgnoreMinions = ParseBool(val, _autoSnapIgnoreMinions);
                    }
                    else if (key == "AUTOSNAP_HOTKEYS_ENABLED")
                    {
                        _asHotkeysEnabled = ParseBool(val, _asHotkeysEnabled);
                    }
                    else if (key == "AUTOSNAP_HOTKEYS_ONLY")
                    {
                        _asHotkeysOnly = ParseBool(val, _asHotkeysOnly);
                    }
                    else if (key == "AUTOSNAP_HOTKEYS_EXPANDED")
                    {
                        _autoSnapHotkeysExpanded = ParseBool(val, _autoSnapHotkeysExpanded);
                    }
                    else if (key.StartsWith("AUTOSNAP_SLOT_", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx;
                        if (int.TryParse(key.Substring("AUTOSNAP_SLOT_".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                            idx >= 0 && idx < _asEnabled.Length)
                        {
                            _asEnabled[idx] = ParseBool(val, _asEnabled[idx]);
                        }
                    }
                    else if (key.StartsWith("AUTOSNAP_HOTKEY_", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx;
                        if (int.TryParse(key.Substring("AUTOSNAP_HOTKEY_".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                            idx >= 0 && idx < _asHotkeyKeys.Length)
                        {
                            Key k;
                            if (Enum.TryParse<Key>(val, true, out k))
                            {
                                _asHotkeyKeys[idx] = k;
                                _asHotkeyWinKeys[idx] = KeyToWinKeys(k);
                                _asHotkeyLabels[idx] = CaptureKeyLabel(k);
                            }
                        }
                    }
                    else if (key == "PLUGIN_ENABLED")
                    {
                        string[] pe = val.Split(new[]{'|'}, 2);
                        string peName = MigrateMapCursorTypeName(pe.Length > 0 ? pe[0].Trim() : string.Empty);
                        string peState = pe.Length > 1 ? pe[1].Trim() : string.Empty;
                        if (!string.IsNullOrWhiteSpace(peName))
                            _pluginEnabledOverrides[peName] = ParseBool(peState, true);
                    }
                    else if (key == "FAVORITE")
                    {
                        string[] parts = val.Split(new[] { '|' }, 2);
                        string typeName = MigrateMapCursorTypeName(parts.Length > 0 ? parts[0].Trim() : string.Empty);
                        string display = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                        if (!string.IsNullOrWhiteSpace(typeName) && !IsFavorite(typeName))
                            _favorites.Add(new FavoriteEntry { TypeName = typeName, DisplayName = display });
                    }
                }

                _dotAuto = savedDotAuto ?? IsLegacyDefaultMenuButton();
                _activePage = NormalizeMenuPage(_activePage);
                NormalizePluginsTabForEmptyFavorites();

                // Phase-2 stock-overlay defaults were introduced after many users already
                // had persisted plugin states. Migrate those defaults exactly once, then
                // save SettingsVersion 22 so future manual choices remain authoritative.
                if (_loadedSettingsVersion > 0 && _loadedSettingsVersion < 22)
                {
                    ApplyDefaultPluginPolicyMigrationV22();
                    settingsMigrationApplied = true;
                }

                SeedDefaultDisabledPluginOverrides();
                _globalTtsVolume = ClampGlobalTtsVolume(_globalTtsVolume);
                TrimTtsCustomMessages();
                SeedDefaultTtsCustomMessagesIfNeeded();
                EnsureAtLeastOneTtsCustomMessageRowIfExpanded();
                SyncTtsCustomRuntimeLists();
                RequestPluginCacheRefresh();

                // Migrate older OpenGR selector settings.
                if (_loadedSettingsVersion > 0 && _loadedSettingsVersion < 7)
                {
                    _riftMapSelectionHasOverride = true;
                    _riftEnabledMapIds.Clear();
                }

                if (_loadedSettingsVersion > 0 && _loadedSettingsVersion < 13)
                {
                    _inventoryDropNonAccountLegendaries = false;
                    _inventoryDropTrash = true;
                    _inventoryDropGifts = true;
                    _inventoryDropScreams = false;
                    _inventoryDropGems = false;
                }

                // Update each prior default independently. A customized value
                // remains untouched even when the other value still used its old default.
                if (_loadedSettingsVersion > 0 && _loadedSettingsVersion < 21)
                {
                    if (Math.Abs(_playerCoeOpacity - 0.72f) < 0.001f)
                        _playerCoeOpacity = PlayerCoeDefaultOpacity;

                    if (Math.Abs(_playerCoeSizeMultiplier - 0.55f) < 0.001f)
                        _playerCoeSizeMultiplier = PlayerCoeDefaultSizeMultiplier;
                }

                try
                {
                    if (settingsMigrationApplied || !SamePath(readPath, officialPath) || !s7oVersionSettingFound || !riftInfoOffsetFound)
                    {
                        SaveSettings();

                        if (!SamePath(readPath, officialPath))
                            LogDebug("Settings migrated to " + officialPath + " from " + readPath + ".");
                        else if (settingsMigrationApplied)
                            LogDebug("Default plugin policy migrated to settings version " + SettingsVersion.ToString(CultureInfo.InvariantCulture) + ".");
                    }
                    else if (updateSavedS7oVersion)
                        TrySetS7oInstalledVersion(_s7oInstalledVersion);
                }
                catch { }
            }
            catch
            {
                _activePage = NormalizeMenuPage(_activePage);
                NormalizePluginsTabForEmptyFavorites();
                RequestPluginCacheRefresh();
            }
        }

        private void TryLoadTtsCustomMessageSetting(string key, string val)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(key))
                    return;

                string rest = key.Substring("TTS_CUSTOM_".Length);
                int us = rest.IndexOf('_');
                if (us <= 0)
                    return;

                int idx;
                if (!int.TryParse(rest.Substring(0, us), NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                    return;

                if (idx < 0 || idx >= MaxTtsCustomMessages)
                    return;

                while (_ttsCustomMessages.Count <= idx)
                    _ttsCustomMessages.Add(new TtsCustomMessage());

                string field = rest.Substring(us + 1);

                if (string.Equals(field, "HOTKEY", StringComparison.OrdinalIgnoreCase))
                {
                    Key k;
                    if (Enum.TryParse<Key>(val, true, out k))
                        _ttsCustomMessages[idx].Hotkey = k;
                    return;
                }

                if (string.Equals(field, "TEXT", StringComparison.OrdinalIgnoreCase))
                {
                    _ttsCustomMessages[idx].Text = NormalizeTtsCustomMessageForEditor(DecodeSettingText(val));
                    return;
                }
            }
            catch { }
        }


        private string S7oPluginDirectory()
        {
            try
            {
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", "s7o");
            }
            catch
            {
                return ".";
            }
        }

        private string S7oSettingsDirectory()
        {
            try
            {
                string dir = Path.Combine(S7oPluginDirectory(), "settings");
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch
            {
                return S7oPluginDirectory();
            }
        }

        private string TurboHudLogsDirectory()
        {
            try
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch
            {
                return ".";
            }
        }

        private void ResetTurboHudLogsDirectory()
        {
            try
            {
                string baseDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory ?? ".");
                string logsDir = Path.GetFullPath(Path.Combine(baseDir, "logs"));

                if (!string.Equals(new DirectoryInfo(logsDir).Name, "logs", StringComparison.OrdinalIgnoreCase))
                    return;

                if (!logsDir.StartsWith(baseDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return;

                if (Directory.Exists(logsDir))
                {
                    try { Directory.Delete(logsDir, true); }
                    catch { ClearTurboHudLogsDirectory(logsDir); }
                }

                Directory.CreateDirectory(logsDir);
            }
            catch
            {
                // Log cleanup must never block HUD startup.
            }
        }

        private void ClearTurboHudLogsDirectory(string logsDir)
        {
            try
            {
                foreach (string file in Directory.GetFiles(logsDir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); }
                    catch { }
                }

                foreach (string dir in Directory.GetDirectories(logsDir, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
                {
                    try { Directory.Delete(dir, true); }
                    catch { }
                }
            }
            catch { }
        }

        private string SettingsPath()
        {
            try
            {
                return Path.Combine(S7oSettingsDirectory(), SettingsFileName);
            }
            catch
            {
                return SettingsFileName;
            }
        }

        private string LegacySettingsPath()
        {
            try
            {
                return Path.Combine(S7oPluginDirectory(), LegacySettingsFileName);
            }
            catch
            {
                return LegacySettingsFileName;
            }
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
                    return false;

                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\', '/'),
                    Path.GetFullPath(b).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        private string SelectSettingsReadPath()
        {
            string official = SettingsPath();

            try
            {
                if (File.Exists(official))
                    return official;
            }
            catch { }

            string legacy = LegacySettingsPath();

            try
            {
                if (File.Exists(legacy))
                    return legacy;
            }
            catch { }

            return official;
        }

        private string DebugLogPath()
        {
            try
            {
                return Path.Combine(TurboHudLogsDirectory(), DebugLogFileName);
            }
            catch
            {
                return DebugLogFileName;
            }
        }

        private void LogDebug(string message)
        {
            if (!_debugLogging)
                return;

            try
            {
                string path = DebugLogPath();
                string dir = Path.GetDirectoryName(path);

                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                string line =
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
                    " " +
                    (message ?? string.Empty) +
                    Environment.NewLine;

                File.AppendAllText(path, line);
                _debugLogPath = path;
            }
            catch
            {
                // Debug logging must never break HUD rendering or input.
            }
        }

        private void ParseMenuButtonVisualLine(string val)
        {
            try
            {
                string[] parts = (val ?? string.Empty).Split('|');
                if (parts.Length > 0) _showDot = ParseBool(parts[0], _showDot);
                if (parts.Length > 1) _visMenuButtonExpanded = ParseBool(parts[1], _visMenuButtonExpanded);

                float fv;
                int iv;

                if (parts.Length > 2 && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out fv))
                    _menuButtonClosedSize = ViClampF(fv, 18f, 60f);
                if (parts.Length > 3 && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                    _menuButtonClosedColorIdx = ViClamp(iv, 0, 7);
                if (parts.Length > 4 && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                    _menuButtonClosedTone = ViClamp(iv, 0, 10);
                if (parts.Length > 5 && float.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out fv))
                    _menuButtonOpenSize = ViClampF(fv, 18f, 70f);
                if (parts.Length > 6 && int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                    _menuButtonOpenColorIdx = ViClamp(iv, 0, 7);
                if (parts.Length > 7 && int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                    _menuButtonOpenTone = ViClamp(iv, 0, 10);

                _dotRect.Width = _menuButtonClosedSize;
                _dotRect.Height = _menuButtonClosedSize;
            }
            catch { }
        }

        private void ParseVisClickLine(string val)
        {
            if (string.IsNullOrWhiteSpace(val))
                return;

            string[] p = val.Split('|');

            if (p.Length >= 1)
                _visClickAnimEnabled = ParseBool(p[0].Trim(), _visClickAnimEnabled);

            if (p.Length >= 2)
                _visClickAnimExpanded = ParseBool(p[1].Trim(), _visClickAnimExpanded);

            if (p.Length >= 3)
            {
                float v;
                if (float.TryParse(p[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    _visClickAnimSize = ViClampF(v, 0.5f, 4.0f);
            }

            if (p.Length >= 4)
            {
                int v;
                if (int.TryParse(p[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                    _visClickAnimColorIdx = ViClamp(v, 0, 7);
            }

            if (p.Length >= 5)
            {
                int v;
                if (int.TryParse(p[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                    _visClickAnimTone = ViClamp(v, 0, 10);
            }

            if (p.Length >= 6)
            {
                float v;
                if (float.TryParse(p[5].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    _visClickAnimThickness = ViClampF(v, 0.5f, 4.0f);
            }

            // Extra fields from older experimental configs, such as rotate/glow, are intentionally ignored.
        }

        private static void ParseVisLine(
            string val,
            out bool enabled,
            out bool expanded,
            ref float f1,
            ref int ci,
            ref int tone,
            ref float f2)
        {
            enabled = false;
            expanded = false;

            if (string.IsNullOrWhiteSpace(val))
                return;

            string[] p = val.Split('|');

            if (p.Length >= 1)
                enabled = ParseBool(p[0].Trim(), enabled);

            if (p.Length >= 2)
                expanded = ParseBool(p[1].Trim(), expanded);

            if (p.Length >= 3)
            {
                float v;
                if (float.TryParse(p[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    f1 = v;
            }

            if (p.Length >= 4)
            {
                int v;
                if (int.TryParse(p[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                    ci = ViClamp(v, 0, 7);
            }

            if (p.Length >= 5)
            {
                int v;
                if (int.TryParse(p[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                    tone = ViClamp(v, 0, 10);
            }

            if (p.Length >= 6)
            {
                float v;
                if (float.TryParse(p[5].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    f2 = v;
            }

            // If older INI files contain a 7th manual-expand field, it is intentionally ignored.
        }

        private void ParseOpenGrMapIds(string value)
        {
            _riftEnabledMapIds.Clear();

            string[] parts = (value ?? string.Empty).Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < parts.Length; i++)
            {
                uint id;
                // Retired GR maps. Keep the other persisted IDs stable.
                if (uint.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id) && id != 8 && id != 16 && id != 28)
                    _riftEnabledMapIds.Add(id);
            }
        }

        private static bool ParseBool(string value, bool fallback)
        {
            bool b;
            if (bool.TryParse(value, out b)) return b;
            if (string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(value, "0", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(value, "no", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        private static string RectToString(RectangleF r)
        {
            return r.X.ToString(CultureInfo.InvariantCulture) + "," +
                   r.Y.ToString(CultureInfo.InvariantCulture) + "," +
                   r.Width.ToString(CultureInfo.InvariantCulture) + "," +
                   r.Height.ToString(CultureInfo.InvariantCulture);
        }

        private static RectangleF ParseRect(string value, RectangleF fallback)
        {
            try
            {
                string[] parts = (value ?? string.Empty).Split(',');
                if (parts.Length != 4) return fallback;
                float x, y, w, h;
                if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return fallback;
                if (!float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return fallback;
                if (!float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out w)) return fallback;
                if (!float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out h)) return fallback;
                return new RectangleF(x, y, w, h);
            }
            catch
            {
                return fallback;
            }
        }

        private void ClampRectsToScreen()
        {
            ClampWindowOnly();
        }

        private void ClampWindowOnly()
        {
            try
            {
                float sw = Hud != null && Hud.Window != null ? Hud.Window.Size.Width : DefaultDotBaseW;
                float sh = Hud != null && Hud.Window != null ? Hud.Window.Size.Height : DefaultDotBaseH;

                _windowRect.Width = Math.Max(720f, Math.Min(_windowRect.Width, sw - 20f));
                _windowRect.Height = Math.Max(580f, Math.Min(_windowRect.Height, sh - 20f));
                _windowRect.X = Math.Max(4f, Math.Min(_windowRect.X, sw - _windowRect.Width - 4f));
                _windowRect.Y = Math.Max(4f, Math.Min(_windowRect.Y, sh - _windowRect.Height - 4f));
            }
            catch { }
        }

        private bool IsLegacyDefaultMenuButton()
        {
            var viewport = Hud?.Window?.Size ?? new SizeF(DefaultDotBaseW, DefaultDotBaseH);
            float maxX = viewport.Width - Math.Max(24f, _dotRect.Width) - 2f;
            float maxY = viewport.Height - Math.Max(24f, _dotRect.Height) - 2f;
            float scaledX = viewport.Width * (DefaultDotBaseX / DefaultDotBaseW);
            float scaledY = viewport.Height * (DefaultDotBaseY / DefaultDotBaseH);
            return _dotRect.X < 0f || _dotRect.Y < 0f ||
                IsMenuButtonAt(DefaultDotBaseX, DefaultDotBaseY) ||
                IsMenuButtonAt(1470f, 1014f) ||
                IsMenuButtonAt(Math.Max(2f, Math.Min(DefaultDotBaseX, maxX)),
                    Math.Max(2f, Math.Min(DefaultDotBaseY, maxY))) ||
                IsMenuButtonAt(Math.Max(2f, Math.Min(scaledX, maxX)),
                    Math.Max(2f, Math.Min(scaledY, maxY))) ||
                (_loadedSettingsVersion < SettingsVersion && _dotRect.X >= viewport.Width - 130f &&
                    _dotRect.Y >= viewport.Height * 0.35f && _dotRect.Y <= viewport.Height * 0.65f);
        }

        private bool IsMenuButtonAt(float x, float y)
        {
            return Math.Abs(_dotRect.X - x) < 0.5f && Math.Abs(_dotRect.Y - y) < 0.5f;
        }
    }
}
