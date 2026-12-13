// s7o ZoomAware
// FreeHUD native zoom-aware projection + extended camera zoom
// Compatible source target: TurboHUD Free / FreeHUD v1.4.3.0 and LightningMOD v7.6.
//
// WHAT IT DOES
// - FreeHUD: adds extended camera zoom and replaces FreeHUD's stock fixed world projection
//   with Diablo III's live View * Projection camera matrix, so world overlays stay aligned.
// - LightningMOD: Lightning already has zoom-aware projection, so this plugin skips the
//   projection hook and provides only the extended zoom controls.
// - TurboHUD.exe is NOT modified on disk. FreeHUD projection methods are detoured only in
//   the running TurboHUD process. The zoom controller writes Diablo III camera memory.
//
// IMPORTANT ABOUT LIGHTNINGMOD FREE
// This plugin uses kernel32 P/Invoke for Diablo camera-memory access and the FreeHUD runtime
// detour. LightningMOD tiers that forbid DllImport/PInvoke cannot load this source. There is
// no supported public TurboHUD/Lightning API for writing the camera zoom value, so this file
// intentionally does not attempt to bypass that restriction.
//
// DEFAULT HOTKEYS
//   Z            -> toggle between 0.00 and this hero's saved custom zoom
//                   (Diablo also owns Z; ZoomAware reconciles its target on key release)
//   8            -> one zoom step IN (non-zero selections are saved for this HeroId)
//   9            -> one zoom step OUT (non-zero selections are saved for this HeroId)
//
// 8 / 9 are physical DirectInput number-row keys, so the defaults remain the same on
// English and Spanish keyboard layouts and avoid punctuation/dead-accent key differences.
//
// PER-HERO CUSTOM ZOOM
// Non-zero zoom levels selected with 8/9 are stored by HeroId in:
//   plugins/s7o/settings/s7o_ZoomAware.ini
// HeroActiveZoom separately stores the last normal zoom, including 0.00.
// Older HeroZoom entries are Z preferences only and never imply an active zoom.
//
// EASY CUSTOMIZATION EXAMPLES
//   ToggleZoomKey = Key.F8;              // change the default/custom toggle key
//   ZoomInKey = Key.PageUp;              // change zoom-in
//   ZoomOutKey = Key.PageDown;           // change zoom-out
//   ZoomKeyBehavior = ZoomKeyMode.ToggleDefaultSelected; // DEFAULT: 0.00 <-> saved hero zoom
//   ZoomKeyBehavior = ZoomKeyMode.CyclePresets;          // toggle key cycles all presets
//   ZoomKeyBehavior = ZoomKeyMode.GameDefault;           // leave Diablo's original Z behavior alone
//   DefaultCustomZoom = -1.00f;                          // first-use hero preference
//   PersistHeroZoom = false;                             // disable per-HeroId INI persistence
//   ShowZoomPopup = false;                               // hide the zoom-level notification
//
// EXTENDED-ZOOM MEMORY NOTE
// Credit to DevOps Enhanced Zoom for the Diablo III zoom-memory location technique
// used as a reference. ZoomAware substantially reimplements and hardens that mechanism and
// adds FreeHUD zoom-aware projection, per-Hero persistence, additional controls, and
// compatibility handling.
// The live DevOps zoom structure can move between games while Diablo.exe keeps the same PID.
// ZoomAware never carries its absolute address across game/hero sessions and never writes
// during a lifecycle transition. Discovery starts only after a stable in-game HeroId exists.
// Before every write, the original DevOps signature is revalidated at the cached address.
//
// CURRENT FREEHUD CAMERA MAINTENANCE NOTES
//   camera = *(ObjectManager + 0xB10)
//   View matrix       = camera + 336
//   Projection matrix = camera + 400
//   world projection  = absolute XYZ row-vector * (View * Projection)
//
// If a future Diablo patch moves the camera pointer, verify ObjectManager first, then inspect
// nearby ObjectManager pointer slots for an orthonormal View matrix at +336 followed by the
// sparse perspective Projection matrix at +400. At zoom 0.00, a valid replacement should
// reproduce FreeHUD's stock world projection within a few pixels. Note that the valid D3
// perspective matrix is intentionally sparse (five significant non-zero values), so do not
// reject it using a generic "many non-zero values" matrix test.
//
// Do not run this together with another Enhanced Zoom / old ZoomAware plugin.
//
// UPDATE SAFETY
// Because FreeHUD projection is detoured in memory, restart TurboHUD after replacing/updating
// this source file. Do not hot-reload modified copies of this plugin in the same process.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SharpDX.DirectInput;
using Turbo.Plugins;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.User
{
    public class s7o_ZoomAware : BasePlugin, IAfterCollectHandler, IBeforeRenderHandler,
        INewAreaHandler, IInGameTopPainter, IKeyEventHandler
    {
        public enum ZoomKeyMode
        {
            ToggleDefaultSelected,
            ResetToDefault,
            CyclePresets,
            GameDefault,
            Disabled,
        }

        // ---------------------------- User configuration ----------------------------

        public float[] ZoomLevels =
        {
            +0.50f,
            +0.25f,
             0.00f,
            -0.25f,
            -0.50f,
            -0.75f,
            -1.00f,
            -1.25f,
            -1.50f,
            -1.75f,
            -2.00f,
            -2.25f,
            -2.50f,
            -2.75f,
            -3.00f,
        };

        public ZoomKeyMode ZoomKeyBehavior = ZoomKeyMode.ToggleDefaultSelected;
        public Key ToggleZoomKey = Key.Z;
        public Key ZoomInKey = Key.D8;
        public Key ZoomOutKey = Key.D9;

        public float DefaultCustomZoom = -1.00f;
        public bool PersistHeroZoom = true;
        public bool ShowZoomPopup = true;
        public bool ShowCompatibilityWarnings = true;
        public int ZoomPopupFrames = 55;

        // 8/9 do not collide with Diablo. Z does, so its target is committed on key release
        // after Diablo has processed the native toggle, then watched briefly for native overwrite.
        // Pending enforcement rewrites only when the live target actually drifts, so it does not
        // continuously restart Diablo's camera interpolation.
        public int ZoomEnforceMs = 220;
        // Diablo's native Z can occasionally land late after a hitch. This is only a
        // corrective watch window: no rewrite occurs while the live value is on target.
        public int ToggleReconcileMs = 1200;
        public int ZoomEnforceIntervalMs = 20;

        // Character/game transitions recreate the zoom structure. Wait until FreeHUD has a
        // stable in-game HeroId before scanning; never scan the menu/transition state.
        public int ZoomDiscoveryDelayMs = 1000;
        public int ZoomDiscoveryRetryMs = 5000;

        // ---------------------------- Runtime state ----------------------------

        private readonly ZoomMemory _zoomMemory = new ZoomMemory();
        private readonly CameraReader _cameraReader = new CameraReader();
        private readonly InputGuard _inputGuard = new InputGuard();
        private readonly Dictionary<uint, float> _heroZoom = new Dictionary<uint, float>();

        private const string SettingsFileName = "s7o_ZoomAware.ini";
        private const int CustomMin = -1000, CustomMax = 50;
        private const int PulseHoldMs = 500, PulseReturnMs = 1400, PulseUpdateMs = 40;
        private string _settingsPath;
        private bool _zoomAwareEnabled, _zoomOutEnabled = true, _customIntervals, _menuCapture;
        private bool _pulseLastPreset;
        private int _pulseStarted, _lastPulseWrite;
        private float _pulsePeak;
        private float? _pulseReturnZoom;
        private Key _menuReleaseKey = Key.Unknown;
        private readonly List<int> _customLevels = new List<int>();
        private float[] _defaultLevels;
        private bool ZoomAwareActive { get { return Enabled && _zoomAwareEnabled; } }

        public float ActiveZoomLevel() { return ZoomAwareActive ? _lastExactZoom ?? 0f : 0f; }

        public Tuple<bool, bool, bool, Key, Key, Key, int[], Tuple<bool>> GetZoomMenuSettings()
        {
            return Tuple.Create(ZoomAwareActive, _zoomOutEnabled, _customIntervals,
                ToggleZoomKey, ZoomInKey, ZoomOutKey, _customLevels.ToArray(), _pulseLastPreset);
        }

        private int NormalPresetCount
        {
            get { return _customLevels.Count - (_pulseLastPreset && _customLevels.Count != 0 ? 1 : 0); }
        }

        public bool ConfigureZoomMenu(string action, int index, Key key)
        {
            switch (action)
            {
                case "toggle":
                    if (ZoomAwareActive && !TryResetZoomBeforeDisable()) return false;
                    StopZoomPulse(false);
                    _zoomAwareEnabled = !ZoomAwareActive;
                    if (_zoomAwareEnabled) Enabled = true;
                    SetProjectionActive();
                    if (!_zoomAwareEnabled)
                    {
                        _zoomMemory.ResetGameSession();
                        _cameraReader.ResetGameSession();
                        RuntimeProjectionHook.Camera = null;
                        _lastExactZoom = null;
                        _activeHeroId = 0;
                        _zoomDiscoveryDueTick = int.MinValue;
                    }
                    break;
                case "zoomout":
                    StopZoomPulse(true);
                    _zoomOutEnabled = !_zoomOutEnabled;
                    break;
                case "custom": _customIntervals = !_customIntervals; ApplyIntervals(); break;
                case "pulse":
                    if (!_customIntervals || _customLevels.Count == 0) return false;
                    _pulseLastPreset = !_pulseLastPreset;
                    ApplyIntervals();
                    break;
                case "add":
                    int value = -75;
                    int insertAt = NormalPresetCount;
                    if (insertAt != 0 || _customLevels.Count != 0)
                    {
                        int previous = insertAt == 0 ? 0 : _customLevels[insertAt - 1];
                        value = NextFreePreset(previous, -1);
                        if (value < CustomMin) value = NextFreePreset(previous, 1);
                        if (value > CustomMax) return false;
                    }
                    _customLevels.Insert(insertAt, value);
                    ApplyIntervals();
                    break;
                case "delete":
                case "minus":
                case "plus":
                    if (index < 0 || index >= _customLevels.Count) return false;
                    if (action == "delete")
                    {
                        if (_pulseLastPreset && index == _customLevels.Count - 1) _pulseLastPreset = false;
                        _customLevels.RemoveAt(index);
                    }
                    else
                    {
                        int direction = action == "minus" ? -1 : 1;
                        int next = NextFreePreset(_customLevels[index], direction);
                        if (next < CustomMin || next > CustomMax) return false;
                        _customLevels[index] = next;
                    }
                    ApplyIntervals();
                    break;
                case "capture": _menuCapture = true; CancelZoomInput(); return true;
                case "cancel": _menuCapture = false; return true;
                case "key":
                    if (index < 0 || index > 2 || !ValidZoomKey(key) ||
                        (index != 0 && key == ToggleZoomKey) || (index != 1 && key == ZoomInKey) ||
                        (index != 2 && key == ZoomOutKey)) return false;
                    if (index == 0) ToggleZoomKey = key;
                    else if (index == 1) ZoomInKey = key;
                    else ZoomOutKey = key;
                    _menuReleaseKey = key;
                    _menuCapture = false;
                    break;
                default: return false;
            }
            if ((!ZoomAwareActive || !_zoomOutEnabled) && _lastHeroId != 0)
                _rejoinZoom.Remove(_lastHeroId);
            CancelZoomInput();
            SaveSettings();
            return true;
        }

        private static bool ValidZoomKey(Key key)
        {
            return Enum.IsDefined(typeof(Key), key) && key != Key.Unknown && key != Key.Escape;
        }

        private int NextFreePreset(int level, int direction)
        {
            do
            {
                level = AdjacentPreset(level, direction);
            }
            while (level >= CustomMin && level <= CustomMax && (level == 0 || _customLevels.Contains(level)));
            return level;
        }

        private static int AdjacentPreset(int level, int direction)
        {
            // At a breakpoint, use the interval on the side we are moving into.
            int step = level < -500 || (level == -500 && direction < 0) ? 50 : 25;
            double steps = (double)level / step;
            int boundary = (int)(direction < 0 ? Math.Ceiling(steps) : Math.Floor(steps));
            return (boundary + direction) * step;
        }

        private void ApplyIntervals()
        {
            if (!_customIntervals) ZoomLevels = _defaultLevels;
            else
            {
                var presets = new List<float>(_customLevels.Count + 1) { 0f };
                int count = NormalPresetCount;
                for (int i = 0; i < count; i++) presets.Add(_customLevels[i] / 100f);
                presets.Sort((a, b) => b.CompareTo(a));
                ZoomLevels = presets.ToArray();
            }
            if (_activeHeroId != 0)
            {
                float saved;
                _selectedCustomZoom = NormalizeCustomZoom(
                    _heroZoom.TryGetValue(_activeHeroId, out saved) ? saved : DefaultCustomZoom);
            }
        }

        private void CancelZoomInput()
        {
            _restoreOnJoin = false;
            StopZoomPulse(true);
            _pendingZoom = false;
            _toggleCommitPending = false;
            _popupFramesLeft = 0;
            ResetHotkeyLatches();
        }

        private bool TryResetZoomBeforeDisable()
        {
            // Zoom Out can be disabled when another tool owns the game camera.
            if (!_zoomOutEnabled || _activeHeroId == 0 || Hud?.Game == null ||
                !Hud.Game.IsInGame || Hud.Game.IsLoading || CurrentHeroId() != _activeHeroId)
                return true;

            float? liveZoom = _zoomMemory.TryReadZoom();
            if (!liveZoom.HasValue)
            {
                // Keep projection active if the current game last showed custom zoom
                // and the address has to be rediscovered before it can be reset.
                return !_pulseReturnZoom.HasValue && !_customZoomActive && !(_lastExactZoom < -0.015f);
            }

            bool custom = liveZoom.Value < -0.015f || (_customZoomActive && liveZoom.Value > 0.015f);
            return !custom || _zoomMemory.TryWriteZoom(0f);
        }

        private void SetProjectionActive()
        {
            if (!ZoomAwareActive) return;
            if (_runtime == RuntimeKind.FreeHud)
            {
                string error;
                _compatibilityWarning = RuntimeProjectionHook.Install(Hud, this, out error)
                    ? null : "ZoomAware projection disabled: " + error;
            }
            else if (_runtime == RuntimeKind.Unknown)
                _compatibilityWarning = "ZoomAware: unknown TurboHUD runtime; projection hook not installed.";
        }
        // Only remember successful normal zoom writes. Pulse and transition values are transient.
        private readonly Dictionary<uint, float> _rejoinZoom = new Dictionary<uint, float>();
        private bool _restoreOnJoin;
        private uint _lastHeroId;
        private bool _switchingHero;
        private uint _activeHeroId;
        private float _selectedCustomZoom;

        private RuntimeKind _runtime;
        private IFont _popupFont;
        private string _compatibilityWarning;
        private bool _projectionUnavailable;

        private bool _toggleKeyDown;
        private bool _zoomInKeyDown;
        private bool _zoomOutKeyDown;
        private bool _blockedUntilRelease;

        private bool _customZoomActive;
        private bool _toggleCommitPending;
        private float _toggleCommitTarget;
        private bool _toggleCommitRememberCustom;

        private bool _pendingZoom;
        private float _pendingZoomValue;
        private bool _pendingRememberCustom;
        private int _pendingEnforceMs;
        private int _pendingZoomUntil = int.MinValue;
        private int _lastPendingWrite = int.MinValue;

        private int _popupFramesLeft;
        private float _popupZoom;
        private float? _lastExactZoom;

        private int _zoomDiscoveryDueTick = int.MinValue;

        public s7o_ZoomAware()
        {
            Enabled = true;
        }

        public override void Load(IController hud)
        {
            base.Load(hud);
            Order = int.MinValue + 500;

            _runtime = RuntimeDetector.Detect();
            _popupFont = Hud.Render.CreateFont("tahoma", 15f, 255, 255, 255, 255, true, false, true);
            _inputGuard.Load(Hud);
            ResolveSettingsPath();
            _defaultLevels = ZoomLevels;
            LoadSettings();
            ApplyIntervals();
            _selectedCustomZoom = NormalizeCustomZoom(DefaultCustomZoom);
            SetProjectionActive();
        }

        public void OnNewArea(bool newGame, ISnoArea area)
        {
            if (!newGame)
                return;

            _restoreOnJoin = false;
            StopZoomPulse(false);
            // Never write to an outgoing game's cached address. Diablo can recycle that
            // structure before this callback; carrying or normalizing it is unsafe.
            _zoomMemory.ResetGameSession();
            _zoomDiscoveryDueTick = int.MinValue;

            _pendingZoom = false;
            _pendingRememberCustom = false;
            _pendingEnforceMs = 0;
            _toggleCommitPending = false;
            _customZoomActive = false;
            _lastExactZoom = null;
            ResetHotkeyLatches();

            if (_runtime == RuntimeKind.FreeHud)
            {
                _cameraReader.ResetGameSession();
                RuntimeProjectionHook.Camera = null;
            }

            _activeHeroId = 0;
        }

        public void AfterCollect()
        {
            if (!ZoomAwareActive || Hud == null || Hud.Game == null)
                return;

            if (!Hud.Game.IsInGame || Hud.Game.IsLoading || Hud.Game.Me == null)
            {
                if (!Hud.Game.IsInGame && _activeHeroId != 0) OnNewArea(true, null);
                return;
            }

            if (Hud.Window == null || !Hud.Window.IsForeground)
                ResetHotkeyLatches();

            EnsureHeroPreference();
            EnsureZoomDiscovery();
            AdvanceZoomPulse(Environment.TickCount);
            HandlePendingZoom();

            float? exactZoom = _zoomMemory.TryReadZoom();
            if (_restoreOnJoin && RestoreZoomAfterJoin(exactZoom))
                exactZoom = _zoomMemory.TryReadZoom();
            _lastExactZoom = exactZoom;

            if (exactZoom.HasValue &&
                !_toggleKeyDown &&
                !_toggleCommitPending &&
                !_pendingZoom &&
                !_pulseReturnZoom.HasValue)
            {
                if (Math.Abs(exactZoom.Value) <= 0.015f && ToggleZoomKey != Key.Z)
                    _customZoomActive = false;
                else if (Math.Abs(exactZoom.Value - _selectedCustomZoom) <= 0.015f)
                    _customZoomActive = true;
            }

            if (_runtime == RuntimeKind.FreeHud)
            {
                CameraSnapshot camera;
                if (_cameraReader.Update(Hud, exactZoom, true, out camera))
                    RuntimeProjectionHook.Camera = camera;
                else if (!_cameraReader.HasUsableSnapshot)
                    RuntimeProjectionHook.Camera = null;

                _projectionUnavailable =
                    exactZoom.HasValue &&
                    Math.Abs(exactZoom.Value) > 0.015f &&
                    RuntimeProjectionHook.Camera == null;
            }

        }

        public void BeforeRender()
        {
            if (!ZoomAwareActive || _runtime != RuntimeKind.FreeHud || Hud == null || Hud.Game == null ||
                !Hud.Game.IsInGame || Hud.Game.IsLoading)
                return;

            CameraSnapshot camera;
            if (_cameraReader.Update(Hud, _lastExactZoom, false, out camera))
                RuntimeProjectionHook.Camera = camera;
        }

        public void OnKeyEvent(IKeyEvent keyEvent)
        {
            if (keyEvent == null) return;
            if (keyEvent.Key == _menuReleaseKey && _menuReleaseKey != Key.Unknown)
            {
                if (!keyEvent.IsPressed) _menuReleaseKey = Key.Unknown;
                return;
            }
            if (!ZoomAwareActive || !_zoomOutEnabled || _menuCapture) return;

            HotkeyAction action = IdentifyAction(keyEvent);
            if (action == HotkeyAction.None)
                return;

            if (!keyEvent.IsPressed)
            {
                bool commitToggle =
                    action == HotkeyAction.Toggle &&
                    _toggleKeyDown &&
                    _toggleCommitPending;

                ReleaseAction(action);

                if (commitToggle)
                {
                    if (_activeHeroId != 0 && CurrentHeroId() == _activeHeroId && _inputGuard.CanUseHotkeys(Hud))
                        CommitPreparedToggle();
                    else
                        _toggleCommitPending = false;
                }

                if (!_toggleKeyDown && !_zoomInKeyDown && !_zoomOutKeyDown)
                    _blockedUntilRelease = false;
                return;
            }

            if (IsActionAlreadyDown(action))
                return;

            EnsureHeroPreference();
            SetActionDown(action, true);

            if (_blockedUntilRelease || !_inputGuard.CanUseHotkeys(Hud))
            {
                _blockedUntilRelease = true;
                _toggleCommitPending = false;
                return;
            }

            _restoreOnJoin = false;
            switch (action)
            {
                case HotkeyAction.Toggle:
                    PrepareToggleKey();
                    break;
                case HotkeyAction.ZoomIn:
                    StepZoom(+1);
                    break;
                case HotkeyAction.ZoomOut:
                    StepZoom(-1);
                    break;
            }
        }

        public void PaintTopInGame(ClipState clipState)
        {
            if (!ZoomAwareActive || clipState != ClipState.BeforeClip || Hud == null || Hud.Window == null)
                return;

            if (ShowCompatibilityWarnings && _popupFont != null)
            {
                string warning = _compatibilityWarning;
                if (string.IsNullOrEmpty(warning) && _projectionUnavailable)
                    warning = "ZoomAware camera unavailable - press Z to reset or update the camera offset.";

                if (!string.IsNullOrEmpty(warning))
                {
                    DrawTopCentered(_popupFont, warning);
                    return;
                }
            }

            if (!ShowZoomPopup || _popupFramesLeft <= 0 || _popupFont == null)
                return;

            _popupFramesLeft--;
            string text = "Zoom " + _popupZoom.ToString("+0.00;-0.00;0.00");
            DrawTopCentered(_popupFont, text);
        }

        private void DrawTopCentered(IFont font, string text)
        {
            if (font == null || string.IsNullOrEmpty(text) || Hud == null || Hud.Window == null)
                return;

            var layout = font.GetTextLayout(text);
            float x = (Hud.Window.Size.Width - layout.Metrics.Width) * 0.5f;
            float y = Math.Max(12f, Hud.Window.Size.Height * 0.065f);
            font.DrawText(layout, x, y);
        }

        // ---------------------------- Zoom controls ----------------------------

        private void PrepareToggleKey()
        {
            StopZoomPulse(true);
            _toggleCommitPending = false;

            switch (ZoomKeyBehavior)
            {
                case ZoomKeyMode.ToggleDefaultSelected:
                    EnsureHeroPreference();
                    _toggleCommitTarget = _customZoomActive ? 0.0f : _selectedCustomZoom;
                    _toggleCommitRememberCustom = false;
                    _toggleCommitPending = true;
                    break;

                case ZoomKeyMode.ResetToDefault:
                    _toggleCommitTarget = 0.0f;
                    _toggleCommitRememberCustom = false;
                    _toggleCommitPending = true;
                    break;

                case ZoomKeyMode.CyclePresets:
                    PrepareCycleZoom();
                    break;

                case ZoomKeyMode.GameDefault:
                    // Diablo owns Z completely in this mode.
                    _pendingZoom = false;
                    _pendingRememberCustom = false;
                    _pendingEnforceMs = 0;
                    break;

                case ZoomKeyMode.Disabled:
                    break;
            }
        }

        private void CommitPreparedToggle()
        {
            if (!_toggleCommitPending)
                return;

            float target = _toggleCommitTarget;
            bool rememberCustom = _toggleCommitRememberCustom;
            _toggleCommitPending = false;

            RequestZoom(target, rememberCustom, ToggleReconcileMs);
        }

        private void PrepareCycleZoom()
        {
            if (ZoomLevels == null || ZoomLevels.Length == 0)
                return;

            float current = _lastExactZoom ?? (_zoomMemory.TryReadZoom() ?? 0f);
            int nearest = FindNearestZoomIndex(current);
            int next = nearest + 1;
            if (next >= ZoomLevels.Length)
                next = 0;

            _toggleCommitTarget = ZoomLevels[next];
            _toggleCommitRememberCustom = Math.Abs(_toggleCommitTarget) > 0.015f;
            _toggleCommitPending = true;
        }

        private void StepZoom(int direction)
        {
            EnsureHeroPreference();

            if (_pulseReturnZoom.HasValue && direction < 0) return;
            float? current = _pulseReturnZoom ?? _zoomMemory.TryReadZoom();
            if (!current.HasValue) return;
            StopZoomPulse(true);

            float target = GetAdjacentZoom(current.Value, direction);
            if (Math.Abs(target - current.Value) <= 0.001f)
            {
                float? peak = PulseTarget(current.Value, direction);
                if (peak.HasValue) StartZoomPulse(current.Value, peak.Value);
                return;
            }

            RequestZoom(target, Math.Abs(target) > 0.015f);
        }

        private float? PulseTarget(float current, int direction)
        {
            if (direction >= 0 || !_customIntervals || !_pulseLastPreset || _customLevels.Count == 0)
                return null;

            float peak = _customLevels[_customLevels.Count - 1] / 100f;
            return peak < current - 0.015f ? peak : (float?)null;
        }

        private void StartZoomPulse(float current, float peak)
        {
            if (!_zoomMemory.TryWriteZoom(peak)) return;

            _pendingZoom = false;
            _pulseReturnZoom = current;
            _pulsePeak = peak;
            _pulseStarted = _lastPulseWrite = Environment.TickCount;
            _popupZoom = peak;
            _popupFramesLeft = ZoomPopupFrames;
        }

        private void AdvanceZoomPulse(int now)
        {
            if (!_pulseReturnZoom.HasValue) return;
            int elapsed = unchecked(now - _pulseStarted);
            if (elapsed < PulseHoldMs || Elapsed(now, _lastPulseWrite) < PulseUpdateMs) return;

            float target = PulseZoomAt(_pulsePeak, _pulseReturnZoom.Value, elapsed);
            _lastPulseWrite = now;
            bool returned = _zoomMemory.TryWriteZoom(target) && elapsed >= PulseHoldMs + PulseReturnMs;
            if (returned || elapsed >= PulseHoldMs + PulseReturnMs + 2000)
                StopZoomPulse(false);
        }

        private static float PulseZoomAt(float peak, float start, int elapsed)
        {
            if (elapsed >= PulseHoldMs + PulseReturnMs) return start;
            float t = Math.Max(0f, (elapsed - PulseHoldMs) / (float)PulseReturnMs);
            return peak + (start - peak) * (t * t * (3f - 2f * t));
        }

        private void StopZoomPulse(bool restore)
        {
            if (!_pulseReturnZoom.HasValue) return;
            float original = _pulseReturnZoom.Value;
            _pulseReturnZoom = null;
            if (restore && ZoomAwareActive && _zoomOutEnabled && _activeHeroId != 0 &&
                Hud.Game.IsInGame && !Hud.Game.IsLoading && CurrentHeroId() == _activeHeroId)
                _zoomMemory.TryWriteZoom(original);
        }

        private int FindNearestZoomIndex(float current)
        {
            int best = 0;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < ZoomLevels.Length; i++)
            {
                float distance = Math.Abs(ZoomLevels[i] - current);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }
            return best;
        }

        private float GetAdjacentZoom(float current, int direction)
        {
            if (ZoomLevels == null || ZoomLevels.Length == 0)
                return current;

            float result = current;
            bool found = false;

            if (direction > 0)
            {
                float smallestGreater = float.MaxValue;
                for (int i = 0; i < ZoomLevels.Length; i++)
                {
                    float level = ZoomLevels[i];
                    if (level > current + 0.001f && level < smallestGreater)
                    {
                        smallestGreater = level;
                        result = level;
                        found = true;
                    }
                }
                if (!found)
                    result = GetMaximumZoom();
            }
            else
            {
                float largestSmaller = float.MinValue;
                for (int i = 0; i < ZoomLevels.Length; i++)
                {
                    float level = ZoomLevels[i];
                    if (level < current - 0.001f && level > largestSmaller)
                    {
                        largestSmaller = level;
                        result = level;
                        found = true;
                    }
                }
                if (!found)
                    result = GetMinimumZoom();
            }

            return result;
        }

        private float GetMaximumZoom()
        {
            float value = ZoomLevels[0];
            for (int i = 1; i < ZoomLevels.Length; i++)
                if (ZoomLevels[i] > value)
                    value = ZoomLevels[i];
            return value;
        }

        private float GetMinimumZoom()
        {
            float value = ZoomLevels[0];
            for (int i = 1; i < ZoomLevels.Length; i++)
                if (ZoomLevels[i] < value)
                    value = ZoomLevels[i];
            return value;
        }

        private void RequestZoom(float zoom, bool rememberCustom)
        {
            RequestZoom(zoom, rememberCustom, ZoomEnforceMs);
        }

        private void RequestZoom(float zoom, bool rememberCustom, int enforceMs)
        {
            // Only explicit hotkeys use the reconciliation window.
            if (_activeHeroId == 0 || CurrentHeroId() != _activeHeroId || !ZoomMemory.IsSupportedZoom(zoom))
                return;

            // If the stable-session address is still being discovered, retain the user's
            // exact request and apply it once discovery completes.
            int now = Environment.TickCount;

            _pendingZoom = true;
            _pendingZoomValue = zoom;
            _pendingRememberCustom = rememberCustom;
            _pendingEnforceMs = Math.Max(0, enforceMs);
            _pendingZoomUntil = unchecked(
                now + Math.Max(_pendingEnforceMs, Math.Max(7000, ZoomDiscoveryDelayMs + ZoomDiscoveryRetryMs)));
            _lastPendingWrite = int.MinValue;

            if (!_zoomMemory.TryWriteZoom(zoom))
            {
                EnsureZoomDiscovery();
                return;
            }

            AcceptZoomWrite(zoom, rememberCustom);
            _pendingZoomUntil = unchecked(now + _pendingEnforceMs);
            _lastPendingWrite = now;
        }

        private void AcceptZoomWrite(float zoom, bool rememberCustom)
        {
            _customZoomActive = Math.Abs(zoom) > 0.015f;
            if (_activeHeroId != 0 && CurrentHeroId() == _activeHeroId)
            {
                float old;
                bool changed = !_rejoinZoom.TryGetValue(_activeHeroId, out old) || Math.Abs(old - zoom) > 0.001f;
                _rejoinZoom[_activeHeroId] = zoom;
                if (rememberCustom && _customZoomActive)
                {
                    _selectedCustomZoom = NormalizeCustomZoom(zoom);
                    if (PersistHeroZoom)
                    {
                        changed |= !_heroZoom.TryGetValue(_activeHeroId, out old) || Math.Abs(old - _selectedCustomZoom) > 0.001f;
                        _heroZoom[_activeHeroId] = _selectedCustomZoom;
                    }
                }
                if (changed && PersistHeroZoom) SaveSettings();
            }

            _popupZoom = zoom;
            _popupFramesLeft = ZoomPopupFrames;
        }

        private void HandlePendingZoom()
        {
            if (!_pendingZoom)
                return;

            int now = Environment.TickCount;
            if (unchecked(_pendingZoomUntil - now) <= 0)
            {
                _pendingZoom = false;
                _pendingRememberCustom = false;
                _pendingEnforceMs = 0;
                return;
            }

            float? liveZoom = _zoomMemory.TryReadZoom();
            if (liveZoom.HasValue && Math.Abs(liveZoom.Value - _pendingZoomValue) <= 0.001f)
                return;

            if (_lastPendingWrite != int.MinValue &&
                Elapsed(now, _lastPendingWrite) < Math.Max(1, ZoomEnforceIntervalMs))
                return;

            if (_zoomMemory.TryWriteZoom(_pendingZoomValue))
            {
                AcceptZoomWrite(_pendingZoomValue, _pendingRememberCustom);
                _pendingZoomUntil = unchecked(now + _pendingEnforceMs);
                _lastPendingWrite = now;
            }
            else
            {
                EnsureZoomDiscovery();
            }
        }

        private void EnsureZoomDiscovery()
        {
            if (_activeHeroId == 0 || Hud == null || Hud.Game == null ||
                !Hud.Game.IsInGame || Hud.Game.IsLoading || Hud.Game.Me == null ||
                Hud.Game.Me.HeroId != _activeHeroId)
                return;

            if (_zoomMemory.IsReady)
            {
                _switchingHero = false;
                _zoomDiscoveryDueTick = int.MinValue;
                return;
            }

            int now = Environment.TickCount;
            if (_zoomDiscoveryDueTick == int.MinValue)
                _zoomDiscoveryDueTick = unchecked(now + Math.Max(0, ZoomDiscoveryDelayMs));

            if (unchecked(now - _zoomDiscoveryDueTick) < 0)
                return;

            if (_zoomMemory.IsDiscoveryRunning)
            {
                _zoomDiscoveryDueTick = unchecked(now + 250);
                return;
            }

            _zoomMemory.BeginDiscovery(_switchingHero);
            _zoomDiscoveryDueTick = unchecked(now + Math.Max(250, ZoomDiscoveryRetryMs));
        }

        // ---------------------------- Per-hero settings ----------------------------

        private void ResolveSettingsPath()
        {
            try
            {
                string dir = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    "plugins", "s7o", "settings");
                Directory.CreateDirectory(dir);
                _settingsPath = Path.Combine(dir, SettingsFileName);
            }
            catch
            {
                _settingsPath = null;
            }
        }

        private void LoadSettings()
        {
            _heroZoom.Clear();
            _rejoinZoom.Clear();
            if (string.IsNullOrEmpty(_settingsPath) || !File.Exists(_settingsPath))
                return;

            try
            {
                foreach (string raw in File.ReadAllLines(_settingsPath))
                {
                    string line = (raw ?? string.Empty).Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    switch (key)
                    {
                        case "Enabled": bool.TryParse(value, out _zoomAwareEnabled); continue;
                        case "ZoomOut": bool zoomOut; if (bool.TryParse(value, out zoomOut)) _zoomOutEnabled = zoomOut; continue;
                        case "CustomIntervals": bool.TryParse(value, out _customIntervals); continue;
                        case "PulseLastPreset": bool.TryParse(value, out _pulseLastPreset); continue;
                        case "Levels":
                            foreach (string level in value.Split(','))
                            {
                                int number;
                                if (!int.TryParse(level, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
                                    || number < -2000 || number > CustomMax || number == 0) continue;
                                // Older versions allowed -20.00. Collapse any deeper presets to the new floor.
                                number = Math.Max(CustomMin, number);
                                if (!_customLevels.Contains(number)) _customLevels.Add(number);
                            }
                            continue;
                        case "ToggleKey": case "InKey": case "OutKey":
                            Key parsed;
                            if (Enum.TryParse(value, true, out parsed) && ValidZoomKey(parsed))
                            {
                                if (key == "ToggleKey") ToggleZoomKey = parsed;
                                else if (key == "InKey") ZoomInKey = parsed;
                                else ZoomOutKey = parsed;
                            }
                            continue;
                    }
                    bool active = key.Equals("HeroActiveZoom", StringComparison.OrdinalIgnoreCase);
                    if (!active && !key.Equals("HeroZoom", StringComparison.OrdinalIgnoreCase)) continue;
                    string[] parts = value.Split('|');
                    uint heroId;
                    float zoom;
                    if (parts.Length == 2 &&
                        uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out heroId) &&
                        float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out zoom) &&
                        heroId != 0 && Finite(zoom))
                    {
                        if (active)
                        {
                            if (PersistHeroZoom && ZoomMemory.IsSupportedZoom(zoom)) _rejoinZoom[heroId] = zoom;
                        }
                        else if (Math.Abs(zoom) > 0.015f) _heroZoom[heroId] = zoom;
                    }
                }
            }
            catch { }
        }

        private void SaveSettings()
        {
            if (string.IsNullOrEmpty(_settingsPath))
                return;

            try
            {
                string dir = Path.GetDirectoryName(_settingsPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var heroIds = new List<uint>(_heroZoom.Keys);
                heroIds.Sort();

                var lines = new List<string>(heroIds.Count + 4)
                {
                    "# s7o ZoomAware per-hero custom zoom",
                    "# HeroZoom=HeroId|ZoomLevel",
                    "SettingsVersion=2",
                    "Enabled=" + _zoomAwareEnabled,
                    "ZoomOut=" + _zoomOutEnabled,
                    "CustomIntervals=" + _customIntervals,
                    "PulseLastPreset=" + _pulseLastPreset,
                    "Levels=" + string.Join(",", _customLevels),
                    "ToggleKey=" + ToggleZoomKey,
                    "InKey=" + ZoomInKey,
                    "OutKey=" + ZoomOutKey,
                };

                for (int i = 0; i < heroIds.Count; i++)
                {
                    uint heroId = heroIds[i];
                    lines.Add(
                        "HeroZoom=" +
                        heroId.ToString(CultureInfo.InvariantCulture) +
                        "|" +
                        _heroZoom[heroId].ToString("0.00", CultureInfo.InvariantCulture));
                }

                if (PersistHeroZoom)
                    foreach (var pair in _rejoinZoom)
                        lines.Add("HeroActiveZoom=" + pair.Key.ToString(CultureInfo.InvariantCulture) +
                            "|" + pair.Value.ToString("0.00", CultureInfo.InvariantCulture));
                File.WriteAllLines(_settingsPath, lines.ToArray());
            }
            catch { }
        }

        private void EnsureHeroPreference()
        {
            uint heroId = CurrentHeroId();
            if (heroId == _activeHeroId)
                return;

            // OnNewArea clears the active ID. Keep the last nonzero ID solely to
            // distinguish a rejoin from a different hero, including two of one class.
            bool sameHero = heroId != 0 && heroId == _lastHeroId;
            _switchingHero = heroId != 0 && _lastHeroId != 0 && !sameHero;
            if (heroId != 0) _lastHeroId = heroId;
            StopZoomPulse(false);
            ResetHotkeyLatches();
            _popupFramesLeft = 0;
            _activeHeroId = heroId;
            _restoreOnJoin = heroId != 0 && _zoomOutEnabled && !_menuCapture && _rejoinZoom.ContainsKey(heroId);

            // Re-discover in the new game. Never reuse a character's absolute address.
            _zoomMemory.ResetGameSession();
            _zoomDiscoveryDueTick = unchecked(Environment.TickCount + (sameHero ? 0 : Math.Max(0, ZoomDiscoveryDelayMs)));
            if (_runtime == RuntimeKind.FreeHud)
            {
                _cameraReader.ResetGameSession();
                RuntimeProjectionHook.Camera = null;
            }

            float saved;
            _selectedCustomZoom =
                heroId != 0 && _heroZoom.TryGetValue(heroId, out saved)
                    ? NormalizeCustomZoom(saved)
                    : NormalizeCustomZoom(DefaultCustomZoom);

            _customZoomActive = false;
            _toggleCommitPending = false;
            _pendingZoom = false;
            _pendingRememberCustom = false;
            _pendingEnforceMs = 0;
            _lastExactZoom = null;
        }

        private bool RestoreZoomAfterJoin(float? live)
        {
            if (!_zoomOutEnabled || _menuCapture || _pendingZoom || _toggleCommitPending || _pulseReturnZoom.HasValue)
            {
                _restoreOnJoin = false;
                return false;
            }
            if (!live.HasValue || Hud.Window == null || !Hud.Window.IsForeground ||
                !Hud.Game.IsInGame || Hud.Game.IsLoading || CurrentHeroId() != _activeHeroId)
                return false;

            _restoreOnJoin = false;
            float target;
            if (!_rejoinZoom.TryGetValue(_activeHeroId, out target) || ZoomLevels == null ||
                Array.IndexOf(ZoomLevels, target) < 0) return false;
            if (Math.Abs(live.Value - target) <= 0.001f)
            {
                _customZoomActive = Math.Abs(target) > 0.015f;
                return false;
            }
            // A newly loaded hero starts at native zoom. Never enforce an outgoing
            // request against a non-default camera or replay it on a later collection.
            if (Math.Abs(live.Value) > 0.015f || !_zoomMemory.TryWriteZoom(target, true)) return false;
            AcceptZoomWrite(target, false);
            return true;
        }

        private uint CurrentHeroId()
        {
            try
            {
                return Hud != null && Hud.Game != null && Hud.Game.Me != null
                    ? Hud.Game.Me.HeroId
                    : 0u;
            }
            catch
            {
                return 0u;
            }
        }

        private float NormalizeCustomZoom(float zoom)
        {
            if (ZoomLevels == null || ZoomLevels.Length == 0)
                return Math.Abs(zoom) > 0.015f ? zoom : -1.00f;

            if (float.IsNaN(zoom) || float.IsInfinity(zoom)) zoom = DefaultCustomZoom;
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < ZoomLevels.Length; i++)
            {
                float level = ZoomLevels[i];
                if (Math.Abs(level) <= 0.015f)
                    continue;

                float distance = Math.Abs(level - zoom);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }

            return best >= 0 ? ZoomLevels[best] : 0f;
        }

        // ---------------------------- Hotkey mapping ----------------------------

        private HotkeyAction IdentifyAction(IKeyEvent e)
        {
            if (e == null)
                return HotkeyAction.None;

            if (e.Key == ToggleZoomKey && !e.ControlPressed && !e.AltPressed && !e.ShiftPressed)
            {
                if (ZoomKeyBehavior != ZoomKeyMode.Disabled)
                    return HotkeyAction.Toggle;
            }

            if (MatchesZoomIn(e))
                return HotkeyAction.ZoomIn;
            if (MatchesZoomOut(e))
                return HotkeyAction.ZoomOut;

            // Release events are matched by physical key so held-state suppression is
            // always cleared even if modifier state changed while the key was held.
            if (!e.IsPressed)
            {
                if (e.Key == ZoomInKey)
                    return HotkeyAction.ZoomIn;
                if (e.Key == ZoomOutKey)
                    return HotkeyAction.ZoomOut;
                if (e.Key == ToggleZoomKey)
                    return HotkeyAction.Toggle;
            }

            return HotkeyAction.None;
        }

        private bool MatchesZoomIn(IKeyEvent e)
        {
            return e.Key == ZoomInKey &&
                   !e.ControlPressed &&
                   !e.AltPressed &&
                   !e.ShiftPressed;
        }

        private bool MatchesZoomOut(IKeyEvent e)
        {
            return e.Key == ZoomOutKey &&
                   !e.ControlPressed &&
                   !e.AltPressed &&
                   !e.ShiftPressed;
        }

        private bool IsActionAlreadyDown(HotkeyAction action)
        {
            switch (action)
            {
                case HotkeyAction.Toggle: return _toggleKeyDown;
                case HotkeyAction.ZoomIn: return _zoomInKeyDown;
                case HotkeyAction.ZoomOut: return _zoomOutKeyDown;
                default: return false;
            }
        }

        private void SetActionDown(HotkeyAction action, bool down)
        {
            switch (action)
            {
                case HotkeyAction.Toggle: _toggleKeyDown = down; break;
                case HotkeyAction.ZoomIn: _zoomInKeyDown = down; break;
                case HotkeyAction.ZoomOut: _zoomOutKeyDown = down; break;
            }
        }

        private void ReleaseAction(HotkeyAction action)
        {
            SetActionDown(action, false);
        }

        private void ResetHotkeyLatches()
        {
            _toggleKeyDown = false;
            _zoomInKeyDown = false;
            _zoomOutKeyDown = false;
            _blockedUntilRelease = false;
            _toggleCommitPending = false;
        }

        private static int Elapsed(int now, int then)
        {
            int value = unchecked(now - then);
            return value < 0 ? int.MaxValue : value;
        }

        private enum HotkeyAction
        {
            None,
            Toggle,
            ZoomIn,
            ZoomOut,
        }

        // ---------------------------- Input safety ----------------------------

        private sealed class InputGuard
        {
            private readonly List<IUiElement> _textOrDialogBlockers = new List<IUiElement>();

            internal void Load(IController hud)
            {
                if (hud == null || hud.Render == null)
                    return;

                Register(hud, "Root.NormalLayer.chatentry_dialog_backgroundScreen.chatentry_content.chat_editline");

                // Use page-specific visible controls rather than vendor/social root containers.
                // Root containers can remain logically visible outside their actual dialog and
                // would suppress ZoomAware globally. These craft buttons are present only while
                // their quantity-entry page is active, so 8/9 remain normal zoom hotkeys elsewhere.
                Register(hud, "Root.NormalLayer.vendor_dialog_mainPage.gemcombine_dialog.craft_button");
                Register(hud, "Root.NormalLayer.vendor_dialog_mainPage.craftarmor_dialog.craft_button");
                Register(hud, "Root.NormalLayer.vendor_dialog_mainPage.craftweapons_dialog.craft_button");

                Register(hud, "Root.NormalLayer.equipmentManager_mainPage");
                Register(hud, "Root.TopLayer.confirmation.subdlg");
                Register(hud, "Root.TopLayer.BattleNetSocialDialogs_main.LayoutRoot.DialogWriteNote");
                Register(hud, "Root.TopLayer.BattleNetSocialDialogs_main.LayoutRoot.DialogWriteNote.DialogWriteNoteTitle");
            }

            internal bool CanUseHotkeys(IController hud)
            {
                if (hud == null || hud.Game == null || hud.Window == null)
                    return false;
                if (!hud.Window.IsForeground || !hud.Game.IsInGame || hud.Game.IsLoading)
                    return false;

                for (int i = 0; i < _textOrDialogBlockers.Count; i++)
                    if (IsVisible(_textOrDialogBlockers[i]))
                        return false;

                // Blocking the stash as a whole is intentionally conservative: current and future
                // stash/storage search boxes are then safe even if their private UI path changes.
                try
                {
                    if (hud.Inventory != null && IsVisible(hud.Inventory.StashMainUiElement))
                        return false;
                }
                catch { }

                return true;
            }

            private void Register(IController hud, string path)
            {
                try
                {
                    IUiElement element = hud.Render.RegisterUiElement(path, null, null);
                    if (element != null)
                        _textOrDialogBlockers.Add(element);
                }
                catch { }
            }

            private static bool IsVisible(IUiElement element)
            {
                try
                {
                    if (element == null)
                        return false;
                    element.Refresh();
                    return element.Visible;
                }
                catch
                {
                    return false;
                }
            }
        }

        // ---------------------------- Runtime detection ----------------------------

        private enum RuntimeKind
        {
            Unknown,
            FreeHud,
            LightningMod,
        }

        private static class RuntimeDetector
        {
            internal static RuntimeKind Detect()
            {
                try
                {
                    MethodInfo[] methods = typeof(IScreenCoordinate).GetMethods();
                    for (int i = 0; i < methods.Length; i++)
                    {
                        if (methods[i].Name == "ToWorldCoordinate" && methods[i].GetParameters().Length == 1)
                            return RuntimeKind.LightningMod;
                    }
                    return RuntimeKind.FreeHud;
                }
                catch
                {
                    return RuntimeKind.Unknown;
                }
            }
        }

        // ---------------------------- FreeHUD camera reader ----------------------------

        private sealed class CameraReader
        {
            private const int DefaultCameraPointerOffset = 0xB10;
            private const int FallbackScanStart = 0x800;
            private const int FallbackScanEnd = 0xE00;
            private const int ViewMatrixOffset = 336;
            private const int ProjectionMatrixOffset = 400;
            private const int ResolveIntervalMs = 1000;
            private const int ConsecutiveReadMissesBeforeResolve = 4;
            private const float NativeValidationLimitPixels = 3.0f;

            private Process _process;
            private int _processId;
            private FieldInfo _dafField;
            private object _daf;
            private FieldInfo _objectManagerField;
            private ulong _lastObjectManager;
            private int _cameraPointerOffset = DefaultCameraPointerOffset;
            private int _consecutiveReadMisses;
            private int _lastResolveTick = int.MinValue;
            private CameraSnapshot _lastSnapshot;

            internal bool HasUsableSnapshot
            {
                get { return _lastSnapshot != null && _lastSnapshot.IsFresh; }
            }

            internal void ResetGameSession()
            {
                // FreeHUD can replace its DAF/game-memory collector when switching heroes
                // without changing the Diablo process ID. Never carry that collector or
                // ObjectManager state into the next hero/game session.
                _daf = null;
                _objectManagerField = null;
                _lastObjectManager = 0;
                _cameraPointerOffset = DefaultCameraPointerOffset;
                _consecutiveReadMisses = 0;
                _lastResolveTick = int.MinValue;
                _lastSnapshot = null;
            }

            internal bool Update(IController hud, float? exactZoom, bool allowResolve, out CameraSnapshot snapshot)
            {
                snapshot = null;
                if (hud == null || hud.Game == null || hud.Window == null ||
                    !hud.Game.IsInGame || hud.Game.IsLoading)
                    return false;

                if (!EnsureProcess())
                    return HoldLast(out snapshot);

                ulong objectManager;
                if (!TryGetObjectManager(out objectManager))
                    return HoldLast(out snapshot);

                if (_lastObjectManager != objectManager)
                {
                    _lastObjectManager = objectManager;
                    _consecutiveReadMisses = 0;
                    _lastSnapshot = null;
                }

                CameraSnapshot current;
                if (TryReadCamera(objectManager, _cameraPointerOffset, hud.Window, out current))
                {
                    _consecutiveReadMisses = 0;
                    _lastSnapshot = current;
                    snapshot = current;
                    return true;
                }

                _consecutiveReadMisses++;
                if (_consecutiveReadMisses < ConsecutiveReadMissesBeforeResolve)
                    return HoldLast(out snapshot);

                if (!allowResolve)
                    return HoldLast(out snapshot);

                int now = Environment.TickCount;
                if (_lastResolveTick != int.MinValue && Elapsed(now, _lastResolveTick) < ResolveIntervalMs)
                    return HoldLast(out snapshot);
                _lastResolveTick = now;

                int resolvedOffset;
                if (TryResolveNearbyCamera(hud.Window, objectManager, exactZoom, out resolvedOffset))
                {
                    _cameraPointerOffset = resolvedOffset;
                    _consecutiveReadMisses = 0;
                    if (TryReadCamera(objectManager, _cameraPointerOffset, hud.Window, out current))
                    {
                        _lastSnapshot = current;
                        snapshot = current;
                        return true;
                    }
                }

                return HoldLast(out snapshot);
            }

            private bool HoldLast(out CameraSnapshot snapshot)
            {
                snapshot = _lastSnapshot;
                return snapshot != null && snapshot.IsFresh;
            }

            private bool TryReadCamera(ulong objectManager, int pointerOffset, IWindow window, out CameraSnapshot snapshot)
            {
                snapshot = null;
                ulong camera;
                if (!TryReadUInt64(objectManager + (ulong)pointerOffset, out camera) || !ValidPointer(camera))
                    return false;

                byte[] bytes;
                if (!TryReadBytes(camera + (ulong)ViewMatrixOffset, 128, out bytes))
                    return false;

                Matrix4 view = Matrix4.FromBytes(bytes, 0);
                Matrix4 projection = Matrix4.FromBytes(bytes, 64);
                float ignored;
                if (!LooksLikeCameraPair(view, projection, GetViewportAspect(window), out ignored))
                    return false;

                Matrix4 combined = Matrix4.Multiply(view, projection);
                if (!combined.IsFiniteBounded)
                    return false;

                snapshot = new CameraSnapshot(combined, Environment.TickCount);
                return true;
            }

            private bool TryResolveNearbyCamera(IWindow window, ulong objectManager, float? exactZoom, out int resolvedOffset)
            {
                resolvedOffset = -1;
                int length = FallbackScanEnd - FallbackScanStart + 8;
                byte[] pointers;
                if (!TryReadBytes(objectManager + (ulong)FallbackScanStart, length, out pointers))
                    return false;

                float viewportAspect = GetViewportAspect(window);
                bool nativeZoom = exactZoom.HasValue && Math.Abs(exactZoom.Value) <= 0.015f;
                int candidateCount = 0;
                int uniqueOffset = -1;
                float bestError = float.MaxValue;
                int bestOffset = -1;

                for (int local = 0, offset = FallbackScanStart;
                     local + 8 <= pointers.Length;
                     local += 8, offset += 8)
                {
                    ulong camera = BitConverter.ToUInt64(pointers, local);
                    if (!ValidPointer(camera))
                        continue;

                    byte[] bytes;
                    if (!TryReadBytes(camera + (ulong)ViewMatrixOffset, 128, out bytes))
                        continue;

                    Matrix4 view = Matrix4.FromBytes(bytes, 0);
                    Matrix4 projection = Matrix4.FromBytes(bytes, 64);
                    float structuralScore;
                    if (!LooksLikeCameraPair(view, projection, viewportAspect, out structuralScore))
                        continue;

                    candidateCount++;
                    uniqueOffset = offset;

                    if (nativeZoom)
                    {
                        CameraSnapshot candidate = new CameraSnapshot(Matrix4.Multiply(view, projection), Environment.TickCount);
                        float error = CameraProjection.CalibrationError(window, candidate);
                        if (Finite(error) && error < bestError)
                        {
                            bestError = error;
                            bestOffset = offset;
                        }
                    }
                }

                if (nativeZoom && bestOffset >= 0 && bestError <= NativeValidationLimitPixels)
                {
                    resolvedOffset = bestOffset;
                    return true;
                }

                // At extended zoom there is no correct FreeHUD stock projection to compare against.
                // Accept only an unambiguous structural match; otherwise wait for a 0.00 validation.
                if (!nativeZoom && candidateCount == 1)
                {
                    resolvedOffset = uniqueOffset;
                    return true;
                }

                return false;
            }

            private bool TryGetObjectManager(out ulong objectManager)
            {
                objectManager = 0;
                try
                {
                    if (_dafField == null)
                    {
                        Type coreType = FindRuntimeType("work.CoreCollector");
                        if (coreType == null)
                            return false;

                        FieldInfo[] fields = coreType.GetFields(
                            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

                        for (int i = 0; i < fields.Length; i++)
                        {
                            if (fields[i].FieldType != null &&
                                fields[i].FieldType.FullName == "work.DAF")
                            {
                                _dafField = fields[i];
                                break;
                            }
                        }

                        if (_dafField == null)
                            return false;
                    }

                    object currentDaf = _dafField.GetValue(null);
                    if (currentDaf == null)
                        return false;

                    if (!object.ReferenceEquals(_daf, currentDaf))
                    {
                        _daf = currentDaf;
                        _objectManagerField = _daf.GetType().GetField(
                            "<ObjectManagerAddress>k__BackingField",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                        if (_objectManagerField == null)
                        {
                            _daf = null;
                            return false;
                        }

                        // A replacement DAF means a replacement FreeHUD game-memory session
                        // even when Diablo kept the same PID (for example after hero switching).
                        _lastObjectManager = 0;
                        _cameraPointerOffset = DefaultCameraPointerOffset;
                        _consecutiveReadMisses = 0;
                        _lastResolveTick = int.MinValue;
                        _lastSnapshot = null;
                    }

                    object raw = _objectManagerField.GetValue(_daf);
                    if (raw is long)
                        objectManager = unchecked((ulong)(long)raw);
                    else if (raw is ulong)
                        objectManager = (ulong)raw;
                    else
                        objectManager = Convert.ToUInt64(raw);

                    return ValidPointer(objectManager);
                }
                catch
                {
                    return false;
                }
            }

            private bool TryReadUInt64(ulong address, out ulong value)
            {
                value = 0;
                byte[] bytes;
                if (!TryReadBytes(address, 8, out bytes))
                    return false;
                value = BitConverter.ToUInt64(bytes, 0);
                return true;
            }

            private bool TryReadBytes(ulong address, int size, out byte[] bytes)
            {
                bytes = null;
                if (!EnsureProcess() || !ValidPointer(address) || size <= 0)
                    return false;
                return NativeMethods.TryRead(_process.Handle, address, size, out bytes);
            }

            private bool EnsureProcess()
            {
                try
                {
                    if (_process != null)
                    {
                        try
                        {
                            if (!_process.HasExited)
                                return true;
                        }
                        catch { }

                        DisposeProcess(_process);
                        _process = null;
                        _processId = 0;
                        ResetGameSession();
                    }

                    Process[] processes = Process.GetProcessesByName("Diablo III64");
                    if (processes == null || processes.Length == 0)
                        return false;

                    Process current = processes[0];
                    for (int i = 1; i < processes.Length; i++)
                        DisposeProcess(processes[i]);

                    if (current == null || current.HasExited)
                    {
                        DisposeProcess(current);
                        return false;
                    }

                    _process = current;
                    _processId = current.Id;
                    ResetGameSession();
                    return true;
                }
                catch
                {
                    DisposeProcess(_process);
                    _process = null;
                    _processId = 0;
                    ResetGameSession();
                    return false;
                }
            }

            private static void DisposeProcess(Process process)
            {
                if (process == null)
                    return;

                try { process.Dispose(); }
                catch { }
            }

            private static float GetViewportAspect(IWindow window)
            {
                if (window == null || window.Size.Height <= 0)
                    return 0f;
                return (float)window.Size.Width / window.Size.Height;
            }

            private static bool LooksLikeCameraPair(Matrix4 view, Matrix4 projection, float viewportAspect, out float score)
            {
                score = float.MaxValue;
                if (!view.IsFiniteBounded || !LooksLikeProjection(projection, viewportAspect))
                    return false;

                if (Math.Abs(view.M03) > 0.05f ||
                    Math.Abs(view.M13) > 0.05f ||
                    Math.Abs(view.M23) > 0.05f ||
                    Math.Abs(view.M33 - 1f) > 0.05f)
                    return false;

                float r0 = Length3(view.M00, view.M01, view.M02);
                float r1 = Length3(view.M10, view.M11, view.M12);
                float r2 = Length3(view.M20, view.M21, view.M22);
                float d01 = Math.Abs(Dot3(view.M00, view.M01, view.M02, view.M10, view.M11, view.M12));
                float d02 = Math.Abs(Dot3(view.M00, view.M01, view.M02, view.M20, view.M21, view.M22));
                float d12 = Math.Abs(Dot3(view.M10, view.M11, view.M12, view.M20, view.M21, view.M22));

                if (Math.Abs(r0 - 1f) > 0.10f ||
                    Math.Abs(r1 - 1f) > 0.10f ||
                    Math.Abs(r2 - 1f) > 0.10f ||
                    d01 > 0.10f || d02 > 0.10f || d12 > 0.10f)
                    return false;

                float matrixAspect = projection.M11 / projection.M00;
                float aspectError = viewportAspect > 0.1f ? Math.Abs(matrixAspect - viewportAspect) : 0f;
                score = aspectError * 4f +
                        Math.Abs(r0 - 1f) + Math.Abs(r1 - 1f) + Math.Abs(r2 - 1f) +
                        d01 + d02 + d12;
                return Finite(score);
            }

            private static bool LooksLikeProjection(Matrix4 p, float viewportAspect)
            {
                // D3's valid perspective matrix is sparse. Only finite/bounded values plus its
                // perspective signature are required here.
                if (!p.IsFiniteBounded)
                    return false;

                if (p.M00 <= 0.1f || p.M00 >= 10f ||
                    p.M11 <= 0.1f || p.M11 >= 10f ||
                    Math.Abs(p.M23 + 1f) > 0.10f ||
                    Math.Abs(p.M33) > 0.10f)
                    return false;

                const float zero = 0.02f;
                if (Math.Abs(p.M01) > zero || Math.Abs(p.M02) > zero || Math.Abs(p.M03) > zero ||
                    Math.Abs(p.M10) > zero || Math.Abs(p.M12) > zero || Math.Abs(p.M13) > zero ||
                    Math.Abs(p.M20) > zero || Math.Abs(p.M21) > zero ||
                    Math.Abs(p.M30) > zero || Math.Abs(p.M31) > zero)
                    return false;

                if (viewportAspect > 0.1f)
                {
                    float matrixAspect = p.M11 / p.M00;
                    if (!Finite(matrixAspect) || Math.Abs(matrixAspect - viewportAspect) > 0.05f)
                        return false;
                }

                return true;
            }

            private static float Length3(float x, float y, float z)
            {
                return (float)Math.Sqrt(x * x + y * y + z * z);
            }

            private static float Dot3(float ax, float ay, float az, float bx, float by, float bz)
            {
                return ax * bx + ay * by + az * bz;
            }
        }

        // ---------------------------- Projection math ----------------------------

        private sealed class CameraSnapshot
        {
            internal readonly Matrix4 Matrix;
            private readonly int _tick;

            internal CameraSnapshot(Matrix4 matrix, int tick)
            {
                Matrix = matrix;
                _tick = tick;
            }

            internal bool IsFresh
            {
                get { return Elapsed(Environment.TickCount, _tick) <= 1000; }
            }
        }

        private struct Matrix4
        {
            internal float M00, M01, M02, M03;
            internal float M10, M11, M12, M13;
            internal float M20, M21, M22, M23;
            internal float M30, M31, M32, M33;

            internal bool IsFiniteBounded
            {
                get
                {
                    return MatrixValueOk(M00) && MatrixValueOk(M01) && MatrixValueOk(M02) && MatrixValueOk(M03) &&
                           MatrixValueOk(M10) && MatrixValueOk(M11) && MatrixValueOk(M12) && MatrixValueOk(M13) &&
                           MatrixValueOk(M20) && MatrixValueOk(M21) && MatrixValueOk(M22) && MatrixValueOk(M23) &&
                           MatrixValueOk(M30) && MatrixValueOk(M31) && MatrixValueOk(M32) && MatrixValueOk(M33);
                }
            }

            internal static Matrix4 FromBytes(byte[] bytes, int offset)
            {
                return new Matrix4
                {
                    M00 = BitConverter.ToSingle(bytes, offset + 0),
                    M01 = BitConverter.ToSingle(bytes, offset + 4),
                    M02 = BitConverter.ToSingle(bytes, offset + 8),
                    M03 = BitConverter.ToSingle(bytes, offset + 12),
                    M10 = BitConverter.ToSingle(bytes, offset + 16),
                    M11 = BitConverter.ToSingle(bytes, offset + 20),
                    M12 = BitConverter.ToSingle(bytes, offset + 24),
                    M13 = BitConverter.ToSingle(bytes, offset + 28),
                    M20 = BitConverter.ToSingle(bytes, offset + 32),
                    M21 = BitConverter.ToSingle(bytes, offset + 36),
                    M22 = BitConverter.ToSingle(bytes, offset + 40),
                    M23 = BitConverter.ToSingle(bytes, offset + 44),
                    M30 = BitConverter.ToSingle(bytes, offset + 48),
                    M31 = BitConverter.ToSingle(bytes, offset + 52),
                    M32 = BitConverter.ToSingle(bytes, offset + 56),
                    M33 = BitConverter.ToSingle(bytes, offset + 60),
                };
            }

            internal static Matrix4 Multiply(Matrix4 a, Matrix4 b)
            {
                return new Matrix4
                {
                    M00 = a.M00*b.M00 + a.M01*b.M10 + a.M02*b.M20 + a.M03*b.M30,
                    M01 = a.M00*b.M01 + a.M01*b.M11 + a.M02*b.M21 + a.M03*b.M31,
                    M02 = a.M00*b.M02 + a.M01*b.M12 + a.M02*b.M22 + a.M03*b.M32,
                    M03 = a.M00*b.M03 + a.M01*b.M13 + a.M02*b.M23 + a.M03*b.M33,
                    M10 = a.M10*b.M00 + a.M11*b.M10 + a.M12*b.M20 + a.M13*b.M30,
                    M11 = a.M10*b.M01 + a.M11*b.M11 + a.M12*b.M21 + a.M13*b.M31,
                    M12 = a.M10*b.M02 + a.M11*b.M12 + a.M12*b.M22 + a.M13*b.M32,
                    M13 = a.M10*b.M03 + a.M11*b.M13 + a.M12*b.M23 + a.M13*b.M33,
                    M20 = a.M20*b.M00 + a.M21*b.M10 + a.M22*b.M20 + a.M23*b.M30,
                    M21 = a.M20*b.M01 + a.M21*b.M11 + a.M22*b.M21 + a.M23*b.M31,
                    M22 = a.M20*b.M02 + a.M21*b.M12 + a.M22*b.M22 + a.M23*b.M32,
                    M23 = a.M20*b.M03 + a.M21*b.M13 + a.M22*b.M23 + a.M23*b.M33,
                    M30 = a.M30*b.M00 + a.M31*b.M10 + a.M32*b.M20 + a.M33*b.M30,
                    M31 = a.M30*b.M01 + a.M31*b.M11 + a.M32*b.M21 + a.M33*b.M31,
                    M32 = a.M30*b.M02 + a.M31*b.M12 + a.M32*b.M22 + a.M33*b.M32,
                    M33 = a.M30*b.M03 + a.M31*b.M13 + a.M32*b.M23 + a.M33*b.M33,
                };
            }

            private static bool MatrixValueOk(float value)
            {
                return !float.IsNaN(value) && !float.IsInfinity(value) && Math.Abs(value) <= 1000000f;
            }
        }

        private static class CameraProjection
        {
            internal static bool ProjectNative(CameraSnapshot camera, IWindow window,
                float worldX, float worldY, float worldZ,
                out float screenX, out float screenY, out float normalX, out float normalY, out float depth)
            {
                screenX = screenY = normalX = normalY = depth = 0f;
                if (camera == null || window == null || window.Size.Width <= 0 || window.Size.Height <= 0)
                    return false;

                Matrix4 m = camera.Matrix;
                float clipX = worldX * m.M00 + worldY * m.M10 + worldZ * m.M20 + m.M30;
                float clipY = worldX * m.M01 + worldY * m.M11 + worldZ * m.M21 + m.M31;
                float clipW = worldX * m.M03 + worldY * m.M13 + worldZ * m.M23 + m.M33;

                depth = clipW;
                float denominator = clipW < 1f ? 1f : clipW;
                if (!Finite(denominator))
                    return false;

                normalX = clipX / denominator;
                normalY = clipY / denominator;
                if (!Finite(normalX) || !Finite(normalY))
                    return false;

                screenX = (normalX + 1f) * 0.5f * window.Size.Width;
                screenY = (1f - normalY) * 0.5f * window.Size.Height;
                return Finite(screenX) && Finite(screenY);
            }

            internal static bool ProjectStock(IWindow window,
                float worldX, float worldY, float worldZ,
                out float screenX, out float screenY, out float normalX, out float normalY, out float depth)
            {
                screenX = screenY = normalX = normalY = depth = 0f;
                if (window == null || window.Center == null || window.Size.Width <= 0 || window.Size.Height <= 0)
                    return false;

                IWorldCoordinate center = window.Center;
                float dx = worldX - center.X;
                float dy = worldY - center.Y;
                float dz = worldZ - center.Z;

                float d = -0.515f * dx - 0.514f * dy - 0.686f * dz + 97.985f;
                depth = d;
                if (d < 1f)
                    d = 1f;

                float projectedX = (-1.682f * dx + 1.683f * dy + 0.007045f) / d;
                float projectedY = (-1.540f * dx - 1.539f * dy + 2.307f * dz + 6.161f) / d;

                float aspect = window.Aspect;
                if (!Finite(aspect) || Math.Abs(aspect) < 0.00001f)
                    return false;

                normalX = projectedX / aspect;
                normalY = projectedY;
                screenX = (normalX + 1f) * 0.5f * window.Size.Width;
                screenY = (1f - normalY) * 0.5f * window.Size.Height;
                return Finite(screenX) && Finite(screenY);
            }

            internal static bool UnprojectNative(CameraSnapshot camera, IWindow window,
                float screenX, float screenY, float worldZ, out float worldX, out float worldY)
            {
                worldX = worldY = 0f;
                if (camera == null || window == null || window.Size.Width <= 0 || window.Size.Height <= 0)
                    return false;

                float nx = 2f * screenX / window.Size.Width - 1f;
                float ny = 1f - 2f * screenY / window.Size.Height;
                Matrix4 m = camera.Matrix;

                float a = m.M00 - nx * m.M03;
                float b = m.M10 - nx * m.M13;
                float c = m.M01 - ny * m.M03;
                float d = m.M11 - ny * m.M13;
                float rhsX = nx * (worldZ * m.M23 + m.M33) - (worldZ * m.M20 + m.M30);
                float rhsY = ny * (worldZ * m.M23 + m.M33) - (worldZ * m.M21 + m.M31);

                float determinant = a * d - b * c;
                if (!Finite(determinant) || Math.Abs(determinant) < 0.0000001f)
                    return false;

                worldX = (rhsX * d - b * rhsY) / determinant;
                worldY = (a * rhsY - rhsX * c) / determinant;
                return Finite(worldX) && Finite(worldY);
            }

            internal static bool UnprojectStock(IWindow window,
                float screenX, float screenY, float worldZ, out float worldX, out float worldY)
            {
                worldX = worldY = 0f;
                if (window == null || window.Center == null || window.Size.Width <= 0 || window.Size.Height <= 0)
                    return false;

                IWorldCoordinate center = window.Center;
                float u = (2f * screenX / window.Size.Width - 1f) * window.Aspect;
                float v = 1f - 2f * screenY / window.Size.Height;
                float dz = worldZ - center.Z;

                float a = -1.682f + 0.515f * u;
                float b = 1.683f + 0.514f * u;
                float rhs1 = u * (97.985f - 0.686f * dz) - 0.007045f;
                float c = -1.540f + 0.515f * v;
                float d = -1.539f + 0.514f * v;
                float rhs2 = v * (97.985f - 0.686f * dz) - (2.307f * dz + 6.161f);

                float determinant = a * d - b * c;
                if (!Finite(determinant) || Math.Abs(determinant) < 0.0000001f)
                    return false;

                float dx = (rhs1 * d - b * rhs2) / determinant;
                float dy = (a * rhs2 - rhs1 * c) / determinant;
                worldX = center.X + dx;
                worldY = center.Y + dy;
                return Finite(worldX) && Finite(worldY);
            }

            internal static float CalibrationError(IWindow window, CameraSnapshot camera)
            {
                if (window == null || window.Center == null || camera == null)
                    return float.NaN;

                IWorldCoordinate c = window.Center;
                float[,] samples =
                {
                    { 0f, 0f, 0f }, { 10f, 0f, 0f }, { -10f, 0f, 0f },
                    { 0f, 10f, 0f }, { 0f, -10f, 0f }, { 20f, 15f, 0f },
                    { -18f, 12f, 0f }, { 8f, 6f, 5f },
                };

                double total = 0.0;
                int count = 0;
                for (int i = 0; i < samples.GetLength(0); i++)
                {
                    float wx = c.X + samples[i, 0];
                    float wy = c.Y + samples[i, 1];
                    float wz = c.Z + samples[i, 2];
                    float sxStock, syStock, nxStock, nyStock, dStock;
                    float sxNative, syNative, nxNative, nyNative, dNative;

                    if (!ProjectStock(window, wx, wy, wz, out sxStock, out syStock, out nxStock, out nyStock, out dStock) ||
                        !ProjectNative(camera, window, wx, wy, wz, out sxNative, out syNative, out nxNative, out nyNative, out dNative))
                        return float.NaN;

                    double dx = sxNative - sxStock;
                    double dy = syNative - syStock;
                    total += Math.Sqrt(dx * dx + dy * dy);
                    count++;
                }

                return count == 0 ? float.NaN : (float)(total / count);
            }
        }

        // ---------------------------- FreeHUD runtime projection hook ----------------------------

        private static class RuntimeProjectionHook
        {
            private const uint PageExecuteReadWrite = 0x40;
            private const int JumpSize = 12;

            private static readonly List<HookPatch> Patches = new List<HookPatch>();
            private static readonly object Sync = new object();
            private static IController _hud;
            private static s7o_ZoomAware _owner;

            internal static volatile CameraSnapshot Camera;
            internal static bool IsInstalled { get; private set; }

            internal static bool Install(IController hud, s7o_ZoomAware owner, out string error)
            {
                lock (Sync)
                {
                    error = null;
                    _owner = owner;
                    if (IsInstalled)
                        return true;

                    try
                    {
                        if (IntPtr.Size != 8)
                        {
                            error = "x64 runtime required";
                            return false;
                        }

                        Type windowType = FindRuntimeType("work.Window");
                        Type screenType = FindRuntimeType("work.ScreenCoordinate");
                        if (windowType == null || screenType == null)
                        {
                            error = "FreeHUD internal coordinate types not found";
                            return false;
                        }

                        Version version = windowType.Assembly.GetName().Version;
                        if (version == null || version.ToString() != "1.4.3.0")
                        {
                            error = "unsupported FreeHUD runtime " + (version == null ? "?" : version.ToString());
                            return false;
                        }

                        MethodInfo direct = FindDirectWorldToScreen(windowType);
                        MethodInfo set = FindSetScreenCoordinate(windowType);
                        MethodInfo inverse = FindInverse(screenType);
                        if (direct == null || set == null || inverse == null)
                        {
                            error = "FreeHUD projection signatures changed";
                            return false;
                        }

                        _hud = hud;
                        Patches.Add(HookPatch.Create(direct, GetHook("HookDirectWorldToScreen")));
                        Patches.Add(HookPatch.Create(set, GetHook("HookSetScreenCoordinate")));
                        Patches.Add(HookPatch.Create(inverse, GetHook("HookToWorldCoordinate")));

                        for (int i = 0; i < Patches.Count; i++)
                            Patches[i].Apply();

                        IsInstalled = true;
                        return true;
                    }
                    catch (Exception ex)
                    {
                        for (int i = Patches.Count - 1; i >= 0; i--)
                        {
                            try { Patches[i].Restore(); } catch { }
                        }
                        Patches.Clear();
                        _hud = null;
                        IsInstalled = false;
                        error = ex.GetType().Name + ": " + ex.Message;
                        return false;
                    }
                }
            }

            private static MethodInfo GetHook(string name)
            {
                return typeof(RuntimeProjectionHook).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            }

            private static MethodInfo FindDirectWorldToScreen(Type type)
            {
                MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (m.Name != "WorldToScreenCoordinate" || m.ReturnType != typeof(void))
                        continue;
                    ParameterInfo[] p = m.GetParameters();
                    if (p.Length == 5 &&
                        p[0].ParameterType == typeof(float) &&
                        p[1].ParameterType == typeof(float) &&
                        p[2].ParameterType == typeof(float) &&
                        p[3].ParameterType == typeof(float).MakeByRefType() &&
                        p[4].ParameterType == typeof(float).MakeByRefType())
                        return m;
                }
                return null;
            }

            private static MethodInfo FindSetScreenCoordinate(Type type)
            {
                MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (m.Name != "SetScreenCoordinate" || m.ReturnType != typeof(void))
                        continue;
                    ParameterInfo[] p = m.GetParameters();
                    if (p.Length == 6 &&
                        typeof(IScreenCoordinate).IsAssignableFrom(p[0].ParameterType) &&
                        p[1].ParameterType == typeof(float) &&
                        p[2].ParameterType == typeof(float) &&
                        p[3].ParameterType == typeof(float) &&
                        p[4].ParameterType == typeof(bool) &&
                        p[5].ParameterType == typeof(bool))
                        return m;
                }
                return null;
            }

            private static MethodInfo FindInverse(Type type)
            {
                MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < methods.Length; i++)
                    if (methods[i].Name == "ToWorldCoordinate" && methods[i].GetParameters().Length == 0)
                        return methods[i];
                return null;
            }

            private static void HookDirectWorldToScreen(object self,
                float worldX, float worldY, float worldZ, out float screenX, out float screenY)
            {
                IWindow window = self as IWindow;
                float nx, ny, depth;
                if (window == null || !Project(window, worldX, worldY, worldZ,
                        out screenX, out screenY, out nx, out ny, out depth))
                {
                    screenX = 0f;
                    screenY = 0f;
                }
            }

            private static void HookSetScreenCoordinate(object self, IScreenCoordinate coordinate,
                float worldX, float worldY, float worldZ, bool raw, bool ultraPrecise)
            {
                IWindow window = self as IWindow;
                if (window == null || coordinate == null)
                    return;

                float sx, sy, nx, ny, depth;
                if (raw)
                {
                    if (Project(window, worldX, worldY, worldZ, out sx, out sy, out nx, out ny, out depth))
                        coordinate.Set(sx, sy);
                    return;
                }

                IWorldCoordinate center = window.Center;
                if (center == null)
                    return;

                float dx = worldX - center.X;
                float dy = worldY - center.Y;
                float dz = worldZ - center.Z;
                float factor = ultraPrecise ? 0.995f : 0.980f;
                float x = worldX;
                float y = worldY;
                float z = worldZ;

                for (int i = 0; i < 1024; i++)
                {
                    if (!Project(window, x, y, z, out sx, out sy, out nx, out ny, out depth))
                        return;
                    if (Math.Abs(nx) < 1f && Math.Abs(ny) < 1f && depth > 0.0001f)
                    {
                        coordinate.Set(sx, sy);
                        return;
                    }

                    dx *= factor;
                    dy *= factor;
                    dz *= factor;
                    x = center.X + dx;
                    y = center.Y + dy;
                    z = center.Z + dz;
                }

                if (Project(window, x, y, z, out sx, out sy, out nx, out ny, out depth))
                    coordinate.Set(sx, sy);
            }

            private static IWorldCoordinate HookToWorldCoordinate(object self)
            {
                IScreenCoordinate screen = self as IScreenCoordinate;
                IWindow window = _hud == null ? null : _hud.Window;
                if (screen == null || window == null || window.Center == null)
                    return null;

                IWorldCoordinate center = window.Center;
                float worldX, worldY;
                CameraSnapshot camera = _owner != null && _owner.ZoomAwareActive ? Camera : null;
                if (camera != null && camera.IsFresh &&
                    CameraProjection.UnprojectNative(camera, window, screen.X, screen.Y, center.Z, out worldX, out worldY))
                    return window.CreateWorldCoordinate(worldX, worldY, center.Z);

                if (CameraProjection.UnprojectStock(window, screen.X, screen.Y, center.Z, out worldX, out worldY))
                    return window.CreateWorldCoordinate(worldX, worldY, center.Z);

                return window.CreateWorldCoordinate(center.X, center.Y, center.Z);
            }

            private static bool Project(IWindow window,
                float worldX, float worldY, float worldZ,
                out float screenX, out float screenY, out float normalX, out float normalY, out float depth)
            {
                CameraSnapshot camera = _owner != null && _owner.ZoomAwareActive ? Camera : null;
                if (camera != null && camera.IsFresh &&
                    CameraProjection.ProjectNative(camera, window, worldX, worldY, worldZ,
                        out screenX, out screenY, out normalX, out normalY, out depth))
                    return true;

                return CameraProjection.ProjectStock(window, worldX, worldY, worldZ,
                    out screenX, out screenY, out normalX, out normalY, out depth);
            }

            private sealed class HookPatch
            {
                private readonly IntPtr _target;
                private readonly byte[] _original;
                private readonly byte[] _jump;
                private bool _applied;

                private HookPatch(IntPtr target, byte[] original, byte[] jump)
                {
                    _target = target;
                    _original = original;
                    _jump = jump;
                }

                internal static HookPatch Create(MethodInfo target, MethodInfo replacement)
                {
                    if (target == null || replacement == null)
                        throw new ArgumentNullException();

                    RuntimeHelpers.PrepareMethod(target.MethodHandle);
                    RuntimeHelpers.PrepareMethod(replacement.MethodHandle);
                    IntPtr targetPtr = target.MethodHandle.GetFunctionPointer();
                    IntPtr replacementPtr = replacement.MethodHandle.GetFunctionPointer();
                    if (targetPtr == IntPtr.Zero || replacementPtr == IntPtr.Zero)
                        throw new InvalidOperationException("JIT entry point unavailable");

                    byte[] original = new byte[JumpSize];
                    Marshal.Copy(targetPtr, original, 0, original.Length);

                    byte[] jump = new byte[JumpSize];
                    jump[0] = 0x48;
                    jump[1] = 0xB8;
                    byte[] address = BitConverter.GetBytes(replacementPtr.ToInt64());
                    Array.Copy(address, 0, jump, 2, 8);
                    jump[10] = 0xFF;
                    jump[11] = 0xE0;
                    return new HookPatch(targetPtr, original, jump);
                }

                internal void Apply()
                {
                    if (_applied)
                        return;
                    WriteBytes(_target, _jump);
                    _applied = true;
                }

                internal void Restore()
                {
                    if (!_applied)
                        return;
                    WriteBytes(_target, _original);
                    _applied = false;
                }

                private static void WriteBytes(IntPtr address, byte[] bytes)
                {
                    uint oldProtect;
                    if (!NativeMethods.VirtualProtect(address, new UIntPtr((uint)bytes.Length), PageExecuteReadWrite, out oldProtect))
                        throw new InvalidOperationException("VirtualProtect failed " + Marshal.GetLastWin32Error());

                    try
                    {
                        Marshal.Copy(bytes, 0, address, bytes.Length);
                        NativeMethods.FlushInstructionCache(
                            NativeMethods.GetCurrentProcess(), address, new UIntPtr((uint)bytes.Length));
                    }
                    finally
                    {
                        uint ignored;
                        NativeMethods.VirtualProtect(address, new UIntPtr((uint)bytes.Length), oldProtect, out ignored);
                    }
                }
            }
        }

        // ---------------------------- Extended zoom memory ----------------------------

        private sealed class ZoomMemory
        {
            private static readonly byte[] ZoomPattern =
            {
                0x7F, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x80, 0x3F,
                0x00, 0x00, 0x80, 0x3F,
            };

            private const ulong ExpectedRegionSize = 0x38001000UL;
            private const uint PageReadWrite = 0x04;
            private const int ZoomValueDelta = 0x13;
            private const int ScanChunkSize = 2 * 1024 * 1024;
            private const float MinimumSupportedZoom = CustomMin / 100f;
            private const float MaximumSupportedZoom = +1.0f;

            private readonly object _sync = new object();
            private Process _process;
            private ulong _zoomAddress;
            private Task _discoverTask;
            private byte[] _scanBuffer;
            private int _generation;

            internal bool IsReady
            {
                get
                {
                    lock (_sync)
                        return _zoomAddress != 0 && ProcessAlive(_process);
                }
            }

            internal bool IsDiscoveryRunning
            {
                get
                {
                    lock (_sync)
                        return _discoverTask != null && !_discoverTask.IsCompleted;
                }
            }

            internal void ResetGameSession()
            {
                Process oldProcess;

                lock (_sync)
                {
                    _generation++;
                    _zoomAddress = 0;
                    oldProcess = _process;
                    _process = null;
                }

                DisposeProcess(oldProcess);
            }

            internal bool BeginDiscovery(bool freshGame)
            {
                lock (_sync)
                {
                    if (_zoomAddress != 0 && ProcessAlive(_process))
                        return false;

                    if (_discoverTask != null && !_discoverTask.IsCompleted)
                        return false;

                    int generation = _generation;
                    _discoverTask = Task.Run(() => Discover(generation, freshGame));
                    return true;
                }
            }

            internal float? TryReadZoom()
            {
                Process process;
                ulong address;
                lock (_sync)
                {
                    process = _process;
                    address = _zoomAddress;
                }

                // address==0/process==null means discovery is still pending, not that a
                // previously-valid session address failed. Do not invalidate the discovery
                // generation while its background scan is still trying to publish a result.
                if (process == null || address == 0)
                    return null;

                if (!ProcessAlive(process))
                {
                    Invalidate();
                    return null;
                }

                byte[] bytes;
                if (!NativeMethods.TryRead(process.Handle, address, 4, out bytes))
                {
                    Invalidate();
                    return null;
                }

                float value = BitConverter.ToSingle(bytes, 0);
                if (!IsSupportedZoom(value))
                {
                    // A moved or repurposed field must not remain marked ready. This is
                    // read-only recovery; a later stable-session scan reacquires it.
                    Invalidate();
                    return null;
                }
                return value;
            }

            internal static bool IsSupportedZoom(float zoom)
            {
                return Finite(zoom) &&
                       zoom >= MinimumSupportedZoom &&
                       zoom <= MaximumSupportedZoom;
            }

            internal bool TryWriteZoom(float zoom, bool requireDefault = false)
            {
                if (!IsSupportedZoom(zoom))
                    return false;

                Process process;
                ulong address;
                lock (_sync)
                {
                    process = _process;
                    address = _zoomAddress;
                }

                if (process == null || address == 0)
                    return false;

                if (!ProcessAlive(process) ||
                    !SignatureStillValid(process, address) ||
                    !PlausibleLiveZoom(process, address))
                {
                    Invalidate();
                    return false;
                }

                byte[] bytes = BitConverter.GetBytes(zoom);
                lock (_sync)
                {
                    if (_process != process || _zoomAddress != address) return false;
                    if (requireDefault)
                    {
                        float? current = TryReadZoom();
                        if (!current.HasValue || Math.Abs(current.Value) > 0.015f) return false;
                    }
                    if (NativeMethods.TryWrite(process.Handle, address, bytes)) return true;
                }

                Invalidate();
                return false;
            }

            private void Discover(int generation, bool freshGame)
            {
                Process process = null;
                bool published = false;

                try
                {
                    Process[] processes = Process.GetProcessesByName("Diablo III64");
                    if (processes == null || processes.Length != 1)
                    {
                        if (processes != null) foreach (var item in processes) DisposeProcess(item);
                        return;
                    }
                    process = processes[0];

                    if (!ProcessAlive(process) || !IsCurrentGeneration(generation))
                        return;

                    NativeMethods.MemoryBasicInformation info;
                    if (!FindZoomRegion(process, generation, out info))
                        return;

                    ulong patternAddress;
                    if (!FindPattern(process, info.BaseAddress, info.RegionSize, generation, freshGame, out patternAddress))
                        return;

                    ulong zoomAddress = patternAddress + ZoomValueDelta;

                    // The verified zoom value can already contain a deep preset after a HUD restart.
                    if (!SignatureStillValid(process, zoomAddress) ||
                        !PlausibleLiveZoom(process, zoomAddress))
                        return;

                    lock (_sync)
                    {
                        if (generation != _generation)
                            return;

                        Process oldProcess = _process;
                        _process = process;
                        _zoomAddress = zoomAddress;
                        published = true;

                        if (oldProcess != null && !ReferenceEquals(oldProcess, process))
                            DisposeProcess(oldProcess);
                    }
                }
                catch { }
                finally
                {
                    if (!published)
                        DisposeProcess(process);
                }
            }

            private bool FindZoomRegion(Process process, int generation, out NativeMethods.MemoryBasicInformation found)
            {
                found = new NativeMethods.MemoryBasicInformation();
                ulong address = 0;
                int infoSize = Marshal.SizeOf(typeof(NativeMethods.MemoryBasicInformation));

                for (int guard = 0; guard < 100000; guard++)
                {
                    if (!IsCurrentGeneration(generation))
                        return false;

                    NativeMethods.MemoryBasicInformation info;
                    int result = NativeMethods.VirtualQueryEx(
                        process.Handle, new UIntPtr(address), out info, (uint)infoSize);
                    if (result == 0 || info.RegionSize == 0)
                        return false;

                    if (info.RegionSize == ExpectedRegionSize && info.Protect == PageReadWrite)
                    {
                        found = info;
                        return true;
                    }

                    ulong next = address + info.RegionSize;
                    if (next <= address)
                        return false;
                    address = next;
                }

                return false;
            }

            private bool FindPattern(
                Process process,
                ulong baseAddress,
                ulong regionSize,
                int generation,
                bool freshGame,
                out ulong found)
            {
                found = 0;

                int overlap = ZoomPattern.Length - 1;
                int bufferSize = ScanChunkSize + overlap;
                byte[] buffer = _scanBuffer;
                if (buffer == null || buffer.Length != bufferSize)
                {
                    buffer = new byte[bufferSize];
                    _scanBuffer = buffer;
                }

                ulong logicalOffset = 0;

                while (logicalOffset < regionSize)
                {
                    if (!IsCurrentGeneration(generation))
                        return false;

                    ulong readOffset = logicalOffset == 0
                        ? 0
                        : logicalOffset - (ulong)overlap;

                    int wanted = (int)Math.Min(
                        (ulong)buffer.Length,
                        regionSize - readOffset);

                    int bytesRead;
                    if (!NativeMethods.TryReadInto(
                            process.Handle,
                            baseAddress + readOffset,
                            buffer,
                            wanted,
                            out bytesRead))
                        return false;

                    int limit = bytesRead - ZoomPattern.Length;
                    for (int i = 0; i <= limit; i++)
                    {
                        if (buffer[i] != ZoomPattern[0] ||
                            buffer[i + ZoomPattern.Length - 1] != ZoomPattern[ZoomPattern.Length - 1])
                            continue;

                        bool match = true;
                        for (int j = 1; j < ZoomPattern.Length - 1; j++)
                        {
                            if (buffer[i + j] != ZoomPattern[j])
                            {
                                match = false;
                                break;
                            }
                        }

                        if (match)
                        {
                            ulong location = baseAddress + readOffset + (ulong)i;
                            // A previous hero's zoomed-out record can survive the transition.
                            // Skip it without scanning the rest of the region after a valid hit.
                            byte[] data;
                            if (!NativeMethods.TryRead(process.Handle, location + ZoomValueDelta, 4, out data))
                                continue;
                            float value = BitConverter.ToSingle(data, 0);
                            if (!IsSupportedZoom(value) || (freshGame && value < -0.015f)) continue;
                            found = location;
                            return true;
                        }
                    }

                    logicalOffset += (ulong)ScanChunkSize;
                }

                return false;
            }

            private bool SignatureStillValid(Process process, ulong zoomAddress)
            {
                if (zoomAddress < (ulong)ZoomValueDelta)
                    return false;

                byte[] bytes;
                if (!NativeMethods.TryRead(
                        process.Handle,
                        zoomAddress - (ulong)ZoomValueDelta,
                        ZoomPattern.Length,
                        out bytes))
                    return false;

                for (int i = 0; i < ZoomPattern.Length; i++)
                    if (bytes[i] != ZoomPattern[i])
                        return false;

                return true;
            }

            private static bool PlausibleLiveZoom(Process process, ulong zoomAddress)
            {
                byte[] bytes;
                if (!NativeMethods.TryRead(process.Handle, zoomAddress, 4, out bytes))
                    return false;

                return IsSupportedZoom(BitConverter.ToSingle(bytes, 0));
            }

            private bool IsCurrentGeneration(int generation)
            {
                lock (_sync)
                    return generation == _generation;
            }

            private static bool ProcessAlive(Process process)
            {
                if (process == null)
                    return false;
                try { return !process.HasExited; }
                catch { return false; }
            }

            private static void DisposeProcess(Process process)
            {
                if (process == null)
                    return;

                try { process.Dispose(); }
                catch { }
            }

            private void Invalidate()
            {
                Process oldProcess;

                lock (_sync)
                {
                    _generation++;
                    _zoomAddress = 0;
                    oldProcess = _process;
                    _process = null;
                }

                DisposeProcess(oldProcess);
            }

        }

        // ---------------------------- Native methods ----------------------------

        private static class NativeMethods
        {
            [StructLayout(LayoutKind.Sequential)]
            internal struct MemoryBasicInformation
            {
                internal ulong BaseAddress;
                internal ulong AllocationBase;
                internal uint AllocationProtect;
                internal uint Alignment1;
                internal ulong RegionSize;
                internal uint State;
                internal uint Protect;
                internal uint Type;
                internal uint Alignment2;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern int VirtualQueryEx(
                IntPtr hProcess,
                UIntPtr lpAddress,
                out MemoryBasicInformation lpBuffer,
                uint dwLength);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool ReadProcessMemory(
                IntPtr hProcess,
                UIntPtr lpBaseAddress,
                [Out] byte[] lpBuffer,
                int dwSize,
                out UIntPtr lpNumberOfBytesRead);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool WriteProcessMemory(
                IntPtr hProcess,
                UIntPtr lpBaseAddress,
                byte[] lpBuffer,
                UIntPtr nSize,
                out UIntPtr lpNumberOfBytesWritten);

            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool VirtualProtect(
                IntPtr lpAddress,
                UIntPtr dwSize,
                uint flNewProtect,
                out uint lpflOldProtect);

            [DllImport("kernel32.dll")]
            internal static extern IntPtr GetCurrentProcess();

            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool FlushInstructionCache(
                IntPtr hProcess,
                IntPtr lpBaseAddress,
                UIntPtr dwSize);

            internal static bool TryReadInto(
                IntPtr processHandle,
                ulong address,
                byte[] buffer,
                int size,
                out int bytesRead)
            {
                bytesRead = 0;
                if (processHandle == IntPtr.Zero || !ValidPointer(address) ||
                    buffer == null || size <= 0 || size > buffer.Length)
                    return false;

                UIntPtr read;
                if (!ReadProcessMemory(
                        processHandle,
                        new UIntPtr(address),
                        buffer,
                        size,
                        out read))
                    return false;

                ulong count = read.ToUInt64();
                if (count > int.MaxValue)
                    return false;

                bytesRead = (int)count;
                return bytesRead > 0;
            }

            internal static bool TryRead(IntPtr processHandle, ulong address, int size, out byte[] bytes)
            {
                bytes = null;
                if (processHandle == IntPtr.Zero || !ValidPointer(address) || size <= 0)
                    return false;

                byte[] buffer = new byte[size];
                UIntPtr read;
                if (!ReadProcessMemory(
                        processHandle,
                        new UIntPtr(address),
                        buffer,
                        size,
                        out read) ||
                    read.ToUInt64() < (ulong)size)
                    return false;

                bytes = buffer;
                return true;
            }

            internal static bool TryWrite(IntPtr processHandle, ulong address, byte[] bytes)
            {
                if (processHandle == IntPtr.Zero || !ValidPointer(address) || bytes == null || bytes.Length == 0)
                    return false;

                UIntPtr written;
                return WriteProcessMemory(
                           processHandle,
                           new UIntPtr(address),
                           bytes,
                           new UIntPtr((uint)bytes.Length),
                           out written) &&
                       written.ToUInt64() == (ulong)bytes.Length;
            }
        }

        private static Type FindRuntimeType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    Type type = assemblies[i].GetType(fullName, false, false);
                    if (type != null)
                        return type;
                }
                catch { }
            }
            return null;
        }

        private static bool ValidPointer(ulong address)
        {
            return address >= 0x10000UL && address <= 0x00007FFFFFFFFFFFUL;
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
