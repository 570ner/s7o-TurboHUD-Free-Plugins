using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Turbo.Plugins;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.User
{
    public class MonkDashingStrikeHoldPlugin
        : BasePlugin, IInGameTopPainter
    {
        private sealed class Snapshot
        {
            public int InputCode;
            public bool MouseCanCast;
            public Point MousePosition;
            public uint World;
            public int GameTick;
            public int Tick;       // HUD가 값을 읽은 시각(NowMs)
            public int Charges;    // 진격타 충전 수
            public float SpiritCost;
            public bool SpiritDraining;
            public int SpiritX100; // 공력 x100
        }
        private Snapshot snapshot;
        private volatile bool protectionArmed;
        private int lastDrainAt = int.MinValue;

        private const uint ShenlongSet = 563257u, RaimentSet = 755275u;
        private const string HotbarTextPath = "Root.NormalLayer.game_dialog_backgroundScreenPC.game_skill_hotbar_text_";
        private const string GameOptionsPath = "Root.NormalLayer.GameOptions_main.LayoutRoot.OverlayContainer";
        private const string BindingListPath = GameOptionsPath + ".KeyBindings.ListContainer.BindingList.";
        private readonly IUiElement[] hotbarLabels = new IUiElement[4];
        private IUiElement options, gameMenu, chat, secondaryBinding, forceStandBinding;
        private string lastBindingLabel;
        private int lastBindingCode;
        private IntPtr lastBindingLayout;
        private int lastForceStandCode;

        // true limits protection to Greater Rifts. true로 설정하면 대균열에서만 작동합니다.
        public bool OnlyGreaterRifts { get; set; } = false;

        // None detects the binding. Use Keys.RButton or Keys.D1 only if detection fails.
        // None은 자동 감지입니다. 감지에 실패하면 Keys.RButton(우클릭) 또는 Keys.D1(숫자 1)을 지정하세요.
        public Keys DashBindingOverride { get; set; } = Keys.None;

        // Minimum Spirit for held Dash. The cutoff rises with cast cost and HUD delay.
        // 진격타를 계속 누를 때의 최소 공력입니다. 시전 비용과 HUD 지연에 따라 기준이 높아집니다.
        public int MinimumHeldSpirit { get; set; } = 20;

        public int SnapshotMaxAgeMs { get; set; } = 100;
        public int TapHoldMs { get; set; } = 15;
        public int ManualTapMaxMs { get; set; } = 320;

        private KeyboardHookWorker keyboardHook;

        public MonkDashingStrikeHoldPlugin()
        {
            Enabled = true;
            Order = 200000;
        }

        private static int NowMs()
        {
            unchecked
            {
                return (int)(Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency);
            }
        }

        public override void Load(IController hud)
        {
            base.Load(hud);

            for (int i = 0; i < hotbarLabels.Length; i++)
                hotbarLabels[i] = Hud.Render.RegisterUiElement(HotbarTextPath + (i + 1), null, null);
            options = Hud.Render.RegisterUiElement(GameOptionsPath, null, null);
            gameMenu = Hud.Render.RegisterUiElement("Root.NormalLayer.gamemenu_dialog.gamemenu_bkgrnd", null, null);
            chat = Hud.Render.RegisterUiElement("Root.NormalLayer.chatentry_dialog_backgroundScreen.chatentry_content.chat_editline", null, null);
            secondaryBinding = Hud.Render.RegisterUiElement(BindingListPath + "HotKeySecondarySkill.HotKeySecondarySkillPrimaryButton", null, null);
            forceStandBinding = Hud.Render.RegisterUiElement(BindingListPath + "HotKeyForceStandStill.HotKeyForceStandStillPrimaryButton", null, null);

            keyboardHook = new KeyboardHookWorker(
                GetSnapshot, () => Enabled && protectionArmed, SnapshotMaxAgeMs,
                MinimumHeldSpirit,
                TapHoldMs, ManualTapMaxMs);
            keyboardHook.Start();
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        public void PaintTopInGame(ClipState clipState)
        {
            UpdateProtectionSnapshot();
        }

        private Snapshot GetSnapshot()
        {
            return Volatile.Read(ref snapshot);
        }

        // Raiment four-piece makes Dash Spirit-funded. 일천폭풍 4세트 효과가 있어야 공력을 소모해 진격타를 사용합니다.
        private bool HasRaimentChargeRefund(IPlayer player)
        {
            int pieces = player.GetSetItemCount(RaimentSet);
            if (pieces >= 4) return true;
            if (pieces != 3) return false;

            var original = Hud.Sno.SnoItems.Unique_Ring_107_x1;
            var current = Hud.Sno.SnoItems.P3_Unique_Ring_107;
            if ((original != null && player.IsCubed(original))
                || (current != null && player.IsCubed(current))) return true;

            foreach (var item in Hud.Game.Items)
            {
                if ((item.Location != ItemLocation.LeftRing && item.Location != ItemLocation.RightRing)
                    || item.SnoItem == null) continue;
                uint sno = item.SnoItem.Sno;
                if ((original != null && sno == original.Sno) || (current != null && sno == current.Sno)) return true;
            }
            return false;
        }

        private static bool Visible(IUiElement element)
        {
            return element != null && element.Visible;
        }

        private static string ReadNativeLabel(IUiElement element)
        {
            if (element == null) return null;
            try { return element.ReadText(Encoding.UTF8, true); }
            catch { return null; }
        }

        private static int ResolveInputCode(string label, Func<char, short> mapCharacter)
        {
            if (string.IsNullOrWhiteSpace(label)) return 0;
            string name = label.Trim().ToUpperInvariant();
            if (name.Length == 1)
            {
                char c = name[0];
                if ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z')) return c;
                short mapped = mapCharacter(label.Trim()[0]);
                return mapped > 0 && (mapped & 0xFF00) == 0 ? mapped : 0;
            }
            string compact = name.Replace(" ", "").Replace("_", "");
            if (compact.Length >= 2 && compact.Length <= 3 && compact[0] == 'F')
            {
                int function;
                if (int.TryParse(compact.Substring(1), out function) && function >= 1 && function <= 24)
                    return (int)Keys.F1 + function - 1;
            }
            string keypad = compact.StartsWith("NUMPAD", StringComparison.Ordinal) ? compact.Substring(6)
                : compact.StartsWith("NUM", StringComparison.Ordinal) ? compact.Substring(3) : null;
            if (keypad != null && keypad.Length == 1 && keypad[0] >= '0' && keypad[0] <= '9')
                return (int)Keys.NumPad0 + keypad[0] - '0';

            switch (compact)
            {
                case "LMB": case "LEFTMOUSE": case "LEFTMOUSEBUTTON": case "LEFTCLICK":
                case "MOUSEBUTTON1": case "MOUSE1": case "마우스왼쪽버튼":
                case "왼쪽마우스버튼": case "왼쪽버튼": case "좌클릭": return (int)Keys.LButton;
                case "RMB": case "RIGHTMOUSE": case "RIGHTMOUSEBUTTON": case "RIGHTCLICK":
                case "MOUSEBUTTON2": case "MOUSE2": case "마우스오른쪽버튼":
                case "오른쪽마우스버튼": case "마우스오른쪽단추": case "오른쪽마우스단추":
                case "오른쪽버튼": case "오른쪽단추": case "우클릭": case "마우스우클릭":
                case "마우스2": case "마우스버튼2": case "마우스단추2": return (int)Keys.RButton;
                case "MMB": case "MIDDLEMOUSE": case "MIDDLEMOUSEBUTTON": case "MOUSEBUTTON3": case "MOUSE3": return (int)Keys.MButton;
                case "MOUSEBUTTON4": case "MOUSE4": return (int)Keys.XButton1;
                case "MOUSEBUTTON5": case "MOUSE5": return (int)Keys.XButton2;
                case "SPACE": case "SPACEBAR": case "스페이스바": return (int)Keys.Space;
                case "TAB": return (int)Keys.Tab;
                case "BACKSPACE": return (int)Keys.Back;
                case "ENTER": case "RETURN": return (int)Keys.Enter;
                case "UP": case "UPARROW": return (int)Keys.Up;
                case "DOWN": case "DOWNARROW": return (int)Keys.Down;
                case "LEFT": case "LEFTARROW": return (int)Keys.Left;
                case "RIGHT": case "RIGHTARROW": return (int)Keys.Right;
                case "PGUP": case "PAGEUP": return (int)Keys.PageUp;
                case "PGDN": case "PAGEDOWN": return (int)Keys.PageDown;
                case "HOME": return (int)Keys.Home;
                case "END": return (int)Keys.End;
                case "INS": case "INSERT": return (int)Keys.Insert;
                case "DEL": case "DELETE": return (int)Keys.Delete;
                case "NUM+": case "NUMPAD+": return (int)Keys.Add;
                case "NUM-": case "NUMPAD-": return (int)Keys.Subtract;
                case "NUM*": case "NUMPAD*": return (int)Keys.Multiply;
                case "NUM/": case "NUMPAD/": return (int)Keys.Divide;
                case "NUM.": case "NUMPAD.": return (int)Keys.Decimal;
                default: return 0;
            }
        }

        private int DetectDashInput(ActionKey slot, out string label)
        {
            if (slot < ActionKey.LeftSkill || slot > ActionKey.Skill4)
            {
                label = null;
                return 0;
            }

            if (DashBindingOverride != Keys.None)
            {
                int code = (int)DashBindingOverride;
                label = "override " + DashBindingOverride;
                return code > 0 && code <= 0xFE && code != (int)Keys.ShiftKey
                    && code != (int)Keys.ControlKey && code != (int)Keys.Menu ? code : 0;
            }

            if (slot == ActionKey.LeftSkill)
            {
                label = "native left skill";
                return (int)Keys.LButton;
            }
            if (slot == ActionKey.RightSkill)
                label = ReadNativeLabel(secondaryBinding);
            else if (slot >= ActionKey.Skill1 && slot <= ActionKey.Skill4)
            {
                IUiElement element = hotbarLabels[(int)slot - (int)ActionKey.Skill1];
                label = Visible(element) ? ReadNativeLabel(element) : null;
            }
            else label = null;

            if (label != null) label = label.Trim();
            IntPtr layout = label != null && label.Length == 1 && !(label[0] >= '0' && label[0] <= '9')
                && !(label[0] >= 'A' && label[0] <= 'Z') && !(label[0] >= 'a' && label[0] <= 'z')
                ? KeyboardHookWorker.ForegroundKeyboardLayout() : IntPtr.Zero;
            if (!string.Equals(lastBindingLabel, label, StringComparison.Ordinal) || lastBindingLayout != layout)
            {
                lastBindingLabel = label;
                lastBindingLayout = layout;
                lastBindingCode = ResolveInputCode(label, c => KeyboardHookWorker.MapCharacter(c, layout));
            }
            return lastBindingCode;
        }

        private bool CanCastWithMouse(int input)
        {
            if (Visible(Hud.Inventory.InventoryMainUiElement)
                || !Hud.Window.GroundRectangle.Contains(Hud.Window.CursorX, Hud.Window.CursorY))
                return false;
            if (input != (int)Keys.LButton) return true;

            // The primary mouse button also walks and interacts. Capture an attack
            // only when the game shows a monster or Force Stand Still is held.
            if (Hud.Inventory.HoveredItem != null) return false;
            return (lastForceStandCode != 0 && !KeyboardHookWorker.IsMouseInput(lastForceStandCode)
                    && KeyboardHookWorker.IsInputDown(lastForceStandCode))
                || (Hud.Game.SelectedMonster2 != null && Hud.Game.SelectedMonster2.IsAlive);
        }

        private static bool IsShenlongDrainStep(int dropX100)
        {
            // The live drain arrived in roughly 13-Spirit steps, often with regeneration in the same sample.
            return dropX100 >= 1180 && dropX100 <= 1325;
        }

        private static bool IsExactDebit(int dropX100, float cost)
        {
            return cost > 0 && Math.Abs(dropX100 / 100f - cost) <= 0.20f;
        }

        private void UpdateProtectionSnapshot()
        {
            try
            {
                var me = Hud.Game.Me;
                bool channelingPylon = me != null && Hud.Game.IsInGame && me.Powers != null
                    && me.Powers.BuffIsActive(Hud.Sno.SnoPowers.Generic_PagesBuffInfiniteCasting.Sno);
                bool settingsOpen = Visible(options);
                if (settingsOpen)
                {
                    IntPtr layout = KeyboardHookWorker.ForegroundKeyboardLayout();
                    lastForceStandCode = ResolveInputCode(ReadNativeLabel(forceStandBinding),
                        c => KeyboardHookWorker.MapCharacter(c, layout));
                }
                string gate = me == null || me.HeroClassDefinition.HeroClass != HeroClass.Monk ? "not-monk"
                    : channelingPylon ? "channeling-pylon"
                    : OnlyGreaterRifts && !me.InGreaterRift && Hud.Game.SpecialArea != SpecialArea.GreaterRift
                        ? "outside-greater-rift"
                    : !Hud.Game.IsInGame || Hud.Game.IsLoading || Hud.Render.UiHidden || settingsOpen
                        || Visible(gameMenu) || Visible(chat) || Visible(Hud.Render.ActMapUiElement)
                        || Visible(Hud.Render.WorldMapUiElement) || Hud.Game.MapMode == MapMode.Map
                        || Hud.Game.MapMode == MapMode.WaypointMap || Hud.Game.MapMode == MapMode.ActMap
                        ? "game-ui-unavailable"
                    : me.GetSetItemCount(ShenlongSet) < 2 ? "shenlong-pair-missing"
                    : !HasRaimentChargeRefund(me) ? "raiment-four-piece-missing" : "armed";
                protectionArmed = gate == "armed";
                if (!protectionArmed)
                {
                    Volatile.Write(ref snapshot, null);
                    lastDrainAt = int.MinValue;
                    KeyboardHookWorker offHook = keyboardHook;
                    if (offHook != null)
                        offHook.ResetHud(releaseCapture: channelingPylon);
                    return;
                }

                int gameTick = Hud.Game.CurrentGameTick;
                Snapshot previous = GetSnapshot();
                uint world = me.WorldId;
                if (previous != null && previous.World != world)
                {
                    previous = null;
                    lastDrainAt = int.MinValue;
                    if (keyboardHook != null) keyboardHook.ResetHud();
                }
                if (previous != null && previous.GameTick == gameTick) return;
                var dash = me.Powers.UsedMonkPowers.DashingStrike;
                string label;
                ActionKey slot = dash == null ? ActionKey.Unknown : dash.Key;
                int input = DetectDashInput(slot, out label);
                if (input == 0)
                {
                    Volatile.Write(ref snapshot, null);
                    if (keyboardHook != null) keyboardHook.ResetHud();
                    return;
                }
                int now = NowMs();
                float cost = dash.GetResourceRequirement(25f);
                int spirit = (int)(me.Stats.ResourceCurSpirit * 100f);
                if (previous != null)
                {
                    int ticks = unchecked(gameTick - previous.GameTick);
                    int drop = previous.SpiritX100 - spirit;
                    // A cost-sized 13-Spirit step alone cannot prove Shenlong drain.
                    bool exactCost = IsExactDebit(drop, cost);
                    float maxSpirit = me.Stats.ResourceMaxSpirit;
                    bool startedFull = maxSpirit > 0 && previous.SpiritX100 >= (maxSpirit - 0.5f) * 100f;
                    if (ticks > 0 && ticks <= 8 && drop > 0
                        && ((!exactCost && drop <= 125 * ticks + 25)
                            || (IsShenlongDrainStep(drop) && (!exactCost || previous.SpiritDraining || startedFull))))
                        lastDrainAt = now;
                    else if (ticks < 0)
                    {
                        lastDrainAt = int.MinValue;
                        if (keyboardHook != null) keyboardHook.ResetHud();
                    }
                }
                Snapshot snap = new Snapshot
                {
                    World = world,
                    InputCode = input,
                    MouseCanCast = KeyboardHookWorker.IsMouseInput(input) && CanCastWithMouse(input),
                    MousePosition = KeyboardHookWorker.IsMouseInput(input) ? Cursor.Position : Point.Empty,
                    Tick = now,
                    GameTick = gameTick,
                    Charges = dash.Charges,
                    SpiritCost = cost,
                    SpiritDraining = lastDrainAt != int.MinValue && unchecked(now - lastDrainAt) <= 320,
                    SpiritX100 = spirit
                };
                Volatile.Write(ref snapshot, snap);

                // 스냅샷을 먼저 공개한 뒤 반영 처리를 한다. (순서가 반대면 오래된 공력으로 허용할 수 있다.)
                KeyboardHookWorker hook = keyboardHook;
                if (hook != null)
                    hook.OnHudFrame(snap);

            }
            catch
            {
                protectionArmed = false;
                Volatile.Write(ref snapshot, null);
                if (keyboardHook != null) keyboardHook.ResetHud();
            }
        }

        private void OnProcessExit(object sender, EventArgs e)
        {
            if (keyboardHook != null)
            {
                keyboardHook.Stop(); // 눌린 채로 남은 키도 여기서 뗀다.
                keyboardHook = null;
            }
        }

        private sealed class KeyboardHookWorker
        {
            private const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
            private const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_INSTALL_MOUSE_HOOK = 0x8001;
            private const uint INPUT_MOUSE = 0, LLMHF_INJECTED = 1;
            private const int WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
            private const uint LLKHF_INJECTED = 0x10, INPUT_KEYBOARD = 1;
            private const uint KEYEVENTF_EXTENDEDKEY = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_SCANCODE = 8;

            private static readonly int InputSize = Marshal.SizeOf(typeof(INPUT));

            private readonly Func<Snapshot> getSnapshot;
            private readonly Func<bool> armed;
            private const float HeldSpiritMargin = 0.5f, ShenlongDrainStep = 13f;
            // One cast can cross the cutoff before HUD reports it. Budget two more queued casts.
            // 공력 기준을 넘긴 시전과, 이미 대기 중일 수 있는 추가 두 번의 비용을 남깁니다.
            private const int NativeHoldCastBudget = 3;
            private const int RecoveryTapMs = 25, RecoveryObservationMs = 200;
            private const int ManualTapLifetimeMs = 500, ManualTapMinGapMs = 75, ManualRetryGapMs = 25;
            private const uint HighResolutionTimer = 2, TimerAccess = 0x00100002;

            private readonly int maxAge, minimumHeldSpirit, tapHold, manualTapMax;
            private const int NativeHoldPollMs = 16, NativeHoldSnapshotMaxAgeMs = 65;

            private sealed class NativeHold
            {
                public int InputCode, Generation, Sequence, Charges;
                public uint ScanCode;
                public string ReleaseReason;
                public bool ReleaseFailed;
            }

            private NativeHold nativeHold;
            private int nativeReleaseAt = int.MinValue;

            private readonly Queue<int> manualTaps = new Queue<int>(2);
            private readonly LowLevelInputProc callback, mouseCallback;
            private int bindingCode, pressCode, bypassUntilUp;
            private readonly object sync = new object();
            private readonly AutoResetEvent signal = new AutoResetEvent(false);
            private Thread hookThread, workerThread;
            private IntPtr hookHandle, mouseHookHandle;
            private bool mouseHookRequested;
            private int mouseHookRetryAt = int.MinValue;
            private volatile uint hookThreadId;
            private volatile bool stopping;
            private volatile int gamePid;
            private bool physicalDown, capturedPress, physicalHeld, waitForPhysicalRelease;
            private bool pressSent;
            private int recoveryLowSpiritX100 = -1, recoveryReleaseAt;
            private bool recoveryNeedsGain;
            private int pressSequence, sendingHoldPress, deferredTapAt;
            private bool deferredTap;
            private bool hasPulse, awaitingRelease;
            private int manualRetryAt = int.MinValue;
            private int pressAt, sessionGeneration;
            private int lastAt;

            public KeyboardHookWorker(Func<Snapshot> getSnapshot, Func<bool> armed,
                int maxAge, int minimumHeldSpirit, int tapHold, int manualTapMax)
            {
                this.getSnapshot = getSnapshot;
                this.armed = armed;
                this.maxAge = maxAge;
                this.minimumHeldSpirit = Math.Max(0, minimumHeldSpirit);
                this.tapHold = Math.Max(10, Math.Min(50, tapHold));
                this.manualTapMax = Math.Max(50, Math.Min(400, manualTapMax));
                callback = HookCallback;
                mouseCallback = MouseHookCallback;
            }

            public void Start()
            {
                hookThread = new Thread(MessageLoop) { IsBackground = true, Name = "MonkDash Key Hook" };
                workerThread = new Thread(TapLoop) { IsBackground = true, Name = "MonkDash Tap Worker" };
                hookThread.Start();
                workerThread.Start();
            }

            public void Stop()
            {
                stopping = true;
                signal.Set();
                if (hookThreadId != 0) PostThreadMessage(hookThreadId, 0x12, UIntPtr.Zero, IntPtr.Zero);
                if (workerThread != null && Thread.CurrentThread != workerThread) workerThread.Join(500);
                if (hookThread != null && Thread.CurrentThread != hookThread) hookThread.Join(500);
            }

            private void ResetPulseHistoryLocked()
            {
                nativeReleaseAt = int.MinValue;
                sessionGeneration++;
                hasPulse = awaitingRelease = false;
                sendingHoldPress = 0;
                deferredTap = false;
            }

            public void ResetHud(bool releaseCapture = false)
            {
                lock (sync)
                {
                    CancelGestureLocked();
                    // Yield the current hold to native input during Channeling.
                    // 자원 소모 제거 수정탑 효과 중에는 기본 입력을 그대로 통과시킵니다.
                    if (releaseCapture) capturedPress = false;
                    bindingCode = bypassUntilUp = 0;
                    ResetPulseHistoryLocked();
                    if (nativeHold != null) signal.Set();
                }
            }

            public void OnHudFrame(Snapshot snap)
            {
                lock (sync)
                {
                    if (bindingCode != snap.InputCode)
                    {
                        CancelGestureLocked();
                        ResetPulseHistoryLocked();
                        bindingCode = snap.InputCode;
                        bypassUntilUp = IsInputDown(bindingCode) ? bindingCode : 0;
                    }
                    if (IsMouseInput(bindingCode) && !mouseHookRequested && hookThreadId != 0
                        && (mouseHookRetryAt == int.MinValue || unchecked(snap.Tick - mouseHookRetryAt) >= 0))
                    {
                        mouseHookRequested = PostThreadMessage(hookThreadId, WM_INSTALL_MOUSE_HOOK, UIntPtr.Zero, IntPtr.Zero);
                        if (!mouseHookRequested) mouseHookRetryAt = unchecked(snap.Tick + 1000);
                    }
                    if (nativeHold != null && nativeHold.Generation == sessionGeneration
                        && nativeHold.Sequence == pressSequence && nativeHold.ReleaseReason == null)
                    {
                        if (snap.Charges < nativeHold.Charges) nativeHold.ReleaseReason = "charge-spent";
                        else nativeHold.Charges = snap.Charges;
                    }
                    if (recoveryLowSpiritX100 >= 0 && unchecked(snap.Tick - recoveryReleaseAt) >= 0)
                        recoveryLowSpiritX100 = Math.Min(recoveryLowSpiritX100, snap.SpiritX100);
                    if (physicalHeld || manualTaps.Count != 0) signal.Set();
                }
            }

            private void CancelGestureLocked()
            {
                physicalHeld = false;
                recoveryLowSpiritX100 = -1;
                manualTaps.Clear();
                manualRetryAt = int.MinValue;
            }

            private float NativeHoldCutoff(Snapshot snap)
            {
                float drain = snap.SpiritDraining ? ShenlongDrainStep : 0f;
                return Math.Max(minimumHeldSpirit, NativeHoldCastBudget * snap.SpiritCost + HeldSpiritMargin + drain);
            }

            private string HoldBlockReason(Snapshot snap, int now)
            {
                if (!IsFreshNativeHoldSnapshot(snap, now)) return "stale";
                if (snap.Charges <= 0) return "charges-zero";
                if (float.IsNaN(snap.SpiritCost) || float.IsInfinity(snap.SpiritCost) || snap.SpiritCost <= 0)
                    return "cost-unavailable";
                return snap.SpiritX100 / 100f <= NativeHoldCutoff(snap) ? "spirit-cutoff" : null;
            }

            private bool IsFreshNativeHoldSnapshot(Snapshot snap, int now)
            {
                return snap != null && unchecked(now - snap.Tick) <= Math.Min(maxAge, NativeHoldSnapshotMaxAgeMs);
            }

            private string NativeHoldReleaseReason(NativeHold hold, Snapshot snap, int now, bool contextValid)
            {
                if (!contextValid || hold.Generation != sessionGeneration) return "context";
                if (!physicalHeld || pressSequence != hold.Sequence) return "physical-release";
                if (!IsFreshNativeHoldSnapshot(snap, now) || snap.InputCode != hold.InputCode) return "stale";
                if (IsMouseInput(hold.InputCode) && !snap.MouseCanCast) return "binding-unavailable";
                if (snap.Charges < hold.Charges) return "charge-spent";
                return HoldBlockReason(snap, now);
            }

            private bool ServiceNativeHold(bool forceRelease = false)
            {
                NativeHold hold;
                Snapshot releaseSnapshot;
                lock (sync)
                {
                    hold = nativeHold;
                    if (hold == null) return false;
                    Snapshot snap = getSnapshot();
                    int now = NowMs();
                    bool contextValid = !forceRelease && !stopping && armed() && IsDiabloForeground()
                        && !DashModifiersHeld();
                    if (hold.ReleaseReason == null)
                        hold.ReleaseReason = NativeHoldReleaseReason(hold, snap, now, contextValid);
                    if (hold.ReleaseReason == null) return true;
                    releaseSnapshot = snap;

                    if (!contextValid && hold.Generation == sessionGeneration && hold.Sequence == pressSequence)
                        CancelGestureLocked();
                }

                // Keep the original key and scan code until its UP is accepted. No new DOWN
                // can be sent while the release is pending, even after a change of binding.
                bool released = SendInputPulse(hold.InputCode, hold.ScanCode, false)
                    || SendInputPulse(hold.InputCode, hold.ScanCode, false);
                lock (sync)
                {
                    if (released)
                    {
                        nativeHold = null;
                        if (hold.Generation == sessionGeneration)
                        {
                            nativeReleaseAt = NowMs();
                            if ((hold.ReleaseReason == "spirit-cutoff" || hold.ReleaseReason == "charge-spent")
                                && releaseSnapshot != null && physicalHeld && hold.Sequence == pressSequence)
                            {
                                BeginRecovery(releaseSnapshot, nativeReleaseAt, needsGain: false);
                            }
                        }
                        if (physicalHeld || manualTaps.Count != 0) signal.Set();
                    }
                    else hold.ReleaseFailed = true;
                }
                return true;
            }

            private void BeginRecovery(Snapshot baseline, int releasedAt, bool needsGain)
            {
                Snapshot latest = getSnapshot();
                if (latest == null || latest.InputCode != baseline.InputCode || latest.World != baseline.World) return;
                recoveryLowSpiritX100 = Math.Min(baseline.SpiritX100, latest.SpiritX100);
                recoveryReleaseAt = releasedAt;
                recoveryNeedsGain = needsGain;
            }

            private bool CanStartNativeHold(Snapshot snap, int now)
            {
                // Let a new hold run at full speed when it has room for the first queued cast.
                return !pressSent && HoldBlockReason(snap, now) == null
                    && snap.SpiritX100 / 100f > NativeHoldCutoff(snap) + snap.SpiritCost;
            }

            private bool CanStartRecoveryTap(Snapshot snap, int now)
            {
                if (!IsFreshNativeHoldSnapshot(snap, now) || snap.Charges <= 0
                    || float.IsNaN(snap.SpiritCost) || float.IsInfinity(snap.SpiritCost) || snap.SpiritCost <= 0)
                    return false;
                float drain = snap.SpiritDraining ? ShenlongDrainStep : 0f;
                if ((nativeReleaseAt != int.MinValue && unchecked(snap.Tick - nativeReleaseAt) < RecoveryObservationMs)
                    || (hasPulse && unchecked(snap.Tick - lastAt) < RecoveryObservationMs)) return false;
                float singleCastFloor = Math.Max(minimumHeldSpirit, snap.SpiritCost + HeldSpiritMargin + drain);
                // Budget one funded tap after the last input settles, even with one native charge left.
                // 충전이 하나 남아 있어도 이전 입력이 반영되고 공력이 충분하면 한 번 시전합니다.
                return snap.SpiritX100 / 100f >= singleCastFloor
                    && (!pressSent || (recoveryLowSpiritX100 >= 0
                        && unchecked(snap.Tick - recoveryReleaseAt) >= RecoveryObservationMs
                        && (!recoveryNeedsGain || snap.SpiritX100 - recoveryLowSpiritX100 >= 100)));
            }

            private int NativeReleaseWaitMs(int now, int gap)
            {
                return nativeReleaseAt == int.MinValue ? 0 : Math.Max(0, gap - unchecked(now - nativeReleaseAt));
            }

            private int ManualWaitMs(int now)
            {
                int retry = manualRetryAt == int.MinValue ? 0 : Math.Max(0, unchecked(manualRetryAt - now));
                retry = Math.Max(retry, NativeReleaseWaitMs(now, ManualTapMinGapMs));
                if (!hasPulse) return retry;
                int elapsed = unchecked(now - lastAt);
                return Math.Max(retry, Math.Max(tapHold + 20, ManualTapMinGapMs) - elapsed);
            }

            private void QueueManualTapLocked(int now)
            {
                if (manualTaps.Count == 2)
                {
                    return;
                }
                manualTaps.Enqueue(now);
                signal.Set();
            }

            private void FinishHeldDispatchLocked(int sequence, bool sent)
            {
                if (sequence != sendingHoldPress) return;
                if (sent && sequence == pressSequence)
                {
                    pressSent = true;
                    recoveryLowSpiritX100 = -1;
                }
                if (!sent && deferredTap) QueueManualTapLocked(deferredTapAt);
                sendingHoldPress = 0;
                deferredTap = false;
            }

            private void CompleteManualDispatchLocked(int queuedAt, int now, bool sent)
            {
                if (manualTaps.Count == 0 || manualTaps.Peek() != queuedAt) return;
                if (sent)
                {
                    manualTaps.Dequeue();
                    manualRetryAt = int.MinValue;
                }
                else manualRetryAt = unchecked(now + ManualRetryGapMs);
            }

            private bool HandleBoundInputLocked(int code, bool down, bool eligible, int now, bool gameFocused, bool canQueueTap)
            {
                if (physicalDown && pressCode == code)
                {
                    if (!down && bypassUntilUp == code) bypassUntilUp = 0;
                    bool intercepted = HandlePhysicalKeyLocked(down, eligible, now, gameFocused, canQueueTap);
                    if (!down) pressCode = 0;
                    return intercepted;
                }
                if (code != bindingCode) return false;
                if (bypassUntilUp == code || physicalDown)
                {
                    bypassUntilUp = down ? code : 0;
                    return false;
                }
                if (!down) return false;
                pressCode = code;
                return HandlePhysicalKeyLocked(true, eligible, now, gameFocused, canQueueTap);
            }

            private bool HandlePhysicalKeyLocked(bool down, bool eligible, int now, bool gameFocused, bool canQueueTap)
            {
                if (!gameFocused) CancelGestureLocked();
                bool ownsInput = capturedPress && gameFocused && !waitForPhysicalRelease;
                if (down)
                {
                    // Keep ownership through a stale HUD frame until the physical key is released.
                    // HUD 갱신이 잠시 늦어도 실제 키를 뗄 때까지 자동 반복 입력을 막습니다.
                    if (physicalDown) return ownsInput;
                    physicalDown = true;
                    if (!eligible || waitForPhysicalRelease) return false;

                    capturedPress = physicalHeld = true;
                    pressAt = now;
                    if (++pressSequence == 0) pressSequence++;
                    pressSent = false;
                    recoveryLowSpiritX100 = -1;
                    signal.Set();
                    return true;
                }

                // Pair the intercepted key-down with its key-up. Forward the real release if
                // a synthetic release failed, or if this gesture never belonged to the plugin.
                bool swallow = ownsInput && (nativeHold == null || !nativeHold.ReleaseFailed);
                // If an injected UP failed, let the next real UP reach the game.
                awaitingRelease = false;
                physicalDown = capturedPress = waitForPhysicalRelease = false;
                bool wasHeld = physicalHeld;
                physicalHeld = false;
                recoveryLowSpiritX100 = -1;
                if (wasHeld) signal.Set();
                if (!canQueueTap || !wasHeld) return swallow;

                int duration = unchecked(now - pressAt);
                if (!pressSent && duration <= manualTapMax)
                {
                    if (sendingHoldPress == pressSequence)
                    {
                        deferredTap = true;
                        deferredTapAt = now;
                    }
                    else QueueManualTapLocked(now);
                }
                return swallow;
            }

            private bool TryStartInputLocked(int now, Snapshot snap, out bool manual, out int waitMs)
            {
                waitMs = 100;
                while (manualTaps.Count != 0 && unchecked(now - manualTaps.Peek()) > ManualTapLifetimeMs)
                {
                    manualTaps.Dequeue();
                }
                if (awaitingRelease)
                {
                    manual = false;
                    return false;
                }
                manual = manualTaps.Count != 0;
                if (manual)
                {
                    int retry = ManualWaitMs(now);
                    if (retry > 0)
                    {
                        waitMs = Math.Min(waitMs, retry);
                        return false;
                    }
                }
                else
                {
                    return physicalHeld && (CanStartNativeHold(snap, now) || CanStartRecoveryTap(snap, now));
                }
                return true;
            }

            private void TapLoop()
            {
                IntPtr timer = CreateWaitableTimerEx(IntPtr.Zero, null, HighResolutionTimer, TimerAccess);
                try { RunTapLoop(timer); }
                finally
                {
                    ServiceNativeHold(forceRelease: true);
                    if (timer != IntPtr.Zero) CloseHandle(timer);
                }
            }

            private void RunTapLoop(IntPtr timer)
            {
                int lastRefresh = 0, waitMs = 100;
                bool first = true;
                while (!stopping)
                {
                    if (nativeHold == null && (first || unchecked(NowMs() - lastRefresh) >= 1000))
                    {
                        RefreshGameProcessId();
                        lastRefresh = NowMs();
                        first = false;
                    }
                    signal.WaitOne(waitMs);
                    waitMs = 100;
                    if (stopping) return;

                    if (ServiceNativeHold())
                    {
                        waitMs = NativeHoldPollMs;
                        continue;
                    }

                    Snapshot snap;
                    bool manual;
                    int generation, width, selectedPress, queuedAt;
                    lock (sync)
                    {
                        if (!IsDiabloForeground() || !armed())
                        {
                            CancelGestureLocked();
                            continue;
                        }
                        snap = getSnapshot();
                        if (!CanUseBinding(snap, bindingCode, NowMs()))
                        {
                            // Pause on stale data. Retire a mouse tap once its target is lost.
                            if (snap != null && IsMouseInput(bindingCode) && !snap.MouseCanCast)
                                CancelGestureLocked();
                            continue;
                        }
                        if (!TryStartInputLocked(NowMs(), snap, out manual, out waitMs)) continue;
                        queuedAt = manual ? manualTaps.Peek() : 0;
                        selectedPress = pressSequence;
                        generation = sessionGeneration;
                        width = tapHold;
                    }

                    int inputCode = snap.InputCode;
                    uint scanCode = IsMouseInput(inputCode) ? 0 : MapVirtualKeyEx((uint)inputCode, 4, ForegroundKeyboardLayout());
                    bool eligible, continuous = false;
                    lock (sync)
                    {
                        int now = NowMs();
                        Snapshot latest = getSnapshot();
                        eligible = generation == sessionGeneration && !stopping && armed()
                            && IsDiabloForeground() && !DashModifiersHeld() && CanUseBinding(latest, inputCode, now)
                            && (manual ? manualTaps.Count != 0 && manualTaps.Peek() == queuedAt
                                    && unchecked(now - queuedAt) <= ManualTapLifetimeMs
                                : physicalHeld && selectedPress == pressSequence
                                    && ((continuous = CanStartNativeHold(latest, now)) || CanStartRecoveryTap(latest, now)));
                        if (eligible)
                        {
                            snap = latest;
                            if (!manual)
                            {
                                sendingHoldPress = selectedPress;
                                if (!continuous) width = RecoveryTapMs;
                            }
                        }
                    }
                    long downStarted = Stopwatch.GetTimestamp();
                    bool down = eligible && SendInputPulse(inputCode, scanCode, true);
                    long downAccepted = Stopwatch.GetTimestamp();
                    if (eligible)
                    {
                        lock (sync)
                        {
                            if (generation == sessionGeneration)
                            {
                                if (manual) CompleteManualDispatchLocked(queuedAt, NowMs(), down);
                                else FinishHeldDispatchLocked(selectedPress, down);
                            }
                        }
                    }
                    if (!down)
                    {
                        continue;
                    }

                    if (continuous)
                    {
                        lock (sync)
                        {
                            nativeHold = new NativeHold
                            {
                                InputCode = inputCode, ScanCode = scanCode,
                                Generation = generation, Sequence = selectedPress, Charges = snap.Charges
                            };
                        }
                        // A release or context change may have happened during SendInput.
                        ServiceNativeHold();
                        waitMs = NativeHoldPollMs;
                        continue;
                    }

                    // Release the accepted input even if the context changes during the pulse.
                    WaitForPulseWidth(timer, width, downAccepted);
                    bool released = SendInputPulse(inputCode, scanCode, false);
                    if (!released)
                    {
                        released = SendInputPulse(inputCode, scanCode, false);
                    }
                    lock (sync)
                    {
                        if (generation == sessionGeneration)
                        {
                            if (!released)
                            {
                                CancelGestureLocked();
                                awaitingRelease = true;
                                waitForPhysicalRelease = true;
                            }
                            else if (!manual && physicalHeld && selectedPress == pressSequence)
                            {
                                BeginRecovery(snap, NowMs(), needsGain: true);
                            }
                            hasPulse = true;
                            lastAt = (int)(downStarted * 1000L / Stopwatch.Frequency);
                        }
                        if (physicalHeld || manualTaps.Count != 0) signal.Set();
                    }
                }
            }

            private static void WaitForPulseWidth(IntPtr timer, int width, long downAccepted)
            {
                long remaining = downAccepted + width * Stopwatch.Frequency / 1000 - Stopwatch.GetTimestamp();
                if (timer != IntPtr.Zero && remaining > 0)
                {
                    long due = -Math.Max(1L, remaining * 10000000L / Stopwatch.Frequency);
                    if (SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                        WaitForSingleObject(timer, (uint)(width + 20));
                }
                // Bound the fallback to this pulse. A coarse sleep could add a scheduler tick.
                while (Stopwatch.GetTimestamp() - downAccepted < width * Stopwatch.Frequency / 1000)
                    Thread.Yield();
            }

            public static bool IsMouseInput(int code)
            {
                return code == (int)Keys.LButton || code == (int)Keys.RButton || code == (int)Keys.MButton
                    || code == (int)Keys.XButton1 || code == (int)Keys.XButton2;
            }

            public static bool IsInputDown(int code)
            {
                return code != 0 && (GetAsyncKeyState(code) & 0x8000) != 0;
            }

            public static IntPtr ForegroundKeyboardLayout()
            {
                uint pid;
                IntPtr window = GetForegroundWindow();
                return GetKeyboardLayout(GetWindowThreadProcessId(window, out pid));
            }

            public static short MapCharacter(char value, IntPtr layout)
            {
                return VkKeyScanEx(value, layout);
            }

            private bool CanUseBinding(Snapshot snap, int code, int now)
            {
                if (snap == null || code == 0 || snap.InputCode != code || unchecked(now - snap.Tick) > maxAge) return false;
                if (!IsMouseInput(code)) return true;
                if (!snap.MouseCanCast) return false;
                Point pointer = Cursor.Position;
                return Math.Abs(pointer.X - snap.MousePosition.X) <= 12 && Math.Abs(pointer.Y - snap.MousePosition.Y) <= 12;
            }

            private static bool SendInputPulse(int code, uint mapped, bool down)
            {
                INPUT input = new INPUT();
                if (IsMouseInput(code))
                {
                    input.type = INPUT_MOUSE;
                    uint flag;
                    switch ((Keys)code)
                    {
                        case Keys.LButton: flag = 0x0002; break;
                        case Keys.RButton: flag = 0x0008; break;
                        case Keys.MButton: flag = 0x0020; break;
                        default:
                            flag = 0x0080;
                            input.data.mouse.mouseData = code == (int)Keys.XButton2 ? 2u : 1u;
                            break;
                    }
                    input.data.mouse.dwFlags = down ? flag : flag << 1;
                }
                else
                {
                    ushort scan = (ushort)(mapped & 0xFF);
                    uint prefix = mapped >> 8;
                    uint flags = scan != 0 && (prefix == 0 || prefix == 0xE0)
                        ? KEYEVENTF_SCANCODE | (prefix == 0xE0 ? KEYEVENTF_EXTENDEDKEY : 0) : 0;
                    input.type = INPUT_KEYBOARD;
                    input.data.keyboard = new KEYBDINPUT
                    {
                        wVk = flags == 0 ? (ushort)code : (ushort)0,
                        wScan = flags == 0 ? (ushort)0 : scan,
                        dwFlags = flags | (down ? 0u : KEYEVENTF_KEYUP)
                    };
                }
                return SendInput(1, ref input, InputSize) == 1;
            }

            private void MessageLoop()
            {
                try
                {
                    hookThreadId = GetCurrentThreadId();
                    MSG msg;
                    PeekMessage(out msg, IntPtr.Zero, 0, 0, 0);
                    hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, callback, GetModuleHandle(null), 0);
                    if (hookHandle == IntPtr.Zero)
                    {
                        return;
                    }
                    while (!stopping && GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        if (msg.message == WM_INSTALL_MOUSE_HOOK && mouseHookHandle == IntPtr.Zero)
                        {
                            mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, mouseCallback, GetModuleHandle(null), 0);
                            if (mouseHookHandle == IntPtr.Zero)
                            {
                                lock (sync)
                                {
                                    mouseHookRequested = false;
                                    mouseHookRetryAt = unchecked(NowMs() + 1000);
                                }
                            }
                            continue;
                        }
                        TranslateMessage(ref msg);
                        DispatchMessage(ref msg);
                    }
                }
                catch { }
                finally
                {
                    if (mouseHookHandle != IntPtr.Zero) UnhookWindowsHookEx(mouseHookHandle);
                    if (hookHandle != IntPtr.Zero) UnhookWindowsHookEx(hookHandle);
                }
            }

            private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
            {
                if (nCode >= 0)
                {
                    try
                    {
                        int message = wParam.ToInt32();
                        bool down = message == WM_KEYDOWN || message == WM_SYSKEYDOWN;
                        bool up = message == WM_KEYUP || message == WM_SYSKEYUP;
                        if (down || up)
                        {
                            var key = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                            if ((key.flags & LLKHF_INJECTED) == 0
                                && HandleHookInput((int)key.vkCode, down)) return new IntPtr(1);
                        }
                    }
                    catch { }
                }
                return CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
            {
                if (nCode >= 0)
                {
                    try
                    {
                        int message = wParam.ToInt32();
                        int code;
                        switch (message)
                        {
                            case 0x201: case 0x202: code = (int)Keys.LButton; break;
                            case 0x204: case 0x205: code = (int)Keys.RButton; break;
                            case 0x207: case 0x208: code = (int)Keys.MButton; break;
                            case 0x20B: case 0x20C: code = 0; break;
                            default: return CallNextHookEx(mouseHookHandle, nCode, wParam, lParam);
                        }
                        var mouse = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                        if ((mouse.flags & LLMHF_INJECTED) == 0)
                        {
                            if (code == 0) code = (mouse.mouseData >> 16) == 2 ? (int)Keys.XButton2 : (int)Keys.XButton1;
                            bool down = message == 0x201 || message == 0x204 || message == 0x207 || message == 0x20B;
                            if (HandleHookInput(code, down)) return new IntPtr(1);
                        }
                    }
                    catch { }
                }
                return CallNextHookEx(mouseHookHandle, nCode, wParam, lParam);
            }

            private static bool DashModifiersHeld()
            {
                return IsInputDown((int)Keys.Menu) || IsInputDown((int)Keys.ControlKey)
                    || IsInputDown((int)Keys.LWin) || IsInputDown((int)Keys.RWin);
            }

            private bool HandleHookInput(int code, bool down)
            {
                lock (sync)
                {
                    if (code != bindingCode && code != pressCode) return false;
                    int now = NowMs();
                    bool gameFocused = !stopping && IsDiabloForeground();
                    bool sameBinding = gameFocused && armed() && code == bindingCode && !DashModifiersHeld();
                    bool eligible = sameBinding && CanUseBinding(getSnapshot(), code, now);
                    bool canQueueTap = sameBinding && (eligible || !IsMouseInput(code));
                    return HandleBoundInputLocked(code, down, eligible, now, gameFocused, canQueueTap);
                }
            }

            private void RefreshGameProcessId()
            {
                int pid = 0;
                try
                {
                    foreach (Process process in Process.GetProcessesByName("Diablo III64"))
                    {
                        try { if (pid == 0) pid = process.Id; }
                        finally { process.Dispose(); }
                    }
                }
                catch { }
                gamePid = pid;
            }

            private bool IsDiabloForeground()
            {
                int pid = gamePid;
                if (pid == 0) return false;
                IntPtr foreground = GetForegroundWindow();
                if (foreground == IntPtr.Zero) return false;
                uint foregroundPid;
                GetWindowThreadProcessId(foreground, out foregroundPid);
                return foregroundPid == (uint)pid;
            }

            private delegate IntPtr LowLevelInputProc(int nCode, IntPtr wParam, IntPtr lParam);

            [StructLayout(LayoutKind.Sequential)]
            private struct KBDLLHOOKSTRUCT
            {
                public uint vkCode;
                public uint scanCode;
                public uint flags;
                public uint time;
                public UIntPtr dwExtraInfo;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct MSLLHOOKSTRUCT
            {
                public POINT pt;
                public uint mouseData, flags, time;
                public UIntPtr dwExtraInfo;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct KEYBDINPUT
            {
                public ushort wVk;
                public ushort wScan;
                public uint dwFlags;
                public uint time;
                public UIntPtr dwExtraInfo;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct MOUSEINPUT
            {
                public int dx;
                public int dy;
                public uint mouseData;
                public uint dwFlags;
                public uint time;
                public UIntPtr dwExtraInfo;
            }

            [StructLayout(LayoutKind.Explicit)]
            private struct INPUTUNION
            {
                [FieldOffset(0)] public KEYBDINPUT keyboard;
                [FieldOffset(0)] public MOUSEINPUT mouse;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct INPUT
            {
                public uint type;
                public INPUTUNION data;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct POINT { public int x; public int y; }

            [StructLayout(LayoutKind.Sequential)]
            private struct MSG
            {
                public IntPtr hwnd;
                public uint message;
                public UIntPtr wParam;
                public IntPtr lParam;
                public uint time;
                public POINT pt;
                public uint lPrivate;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period,
                IntPtr completion, IntPtr argument, bool resume);
            [DllImport("kernel32.dll")]
            private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
            [DllImport("kernel32.dll")]
            private static extern bool CloseHandle(IntPtr handle);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr GetModuleHandle(string moduleName);

            [DllImport("user32.dll", SetLastError = true)]
            private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelInputProc callback, IntPtr hMod, uint threadId);
            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool UnhookWindowsHookEx(IntPtr hook);
            [DllImport("user32.dll")]
            private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
            [DllImport("user32.dll", SetLastError = true)]
            private static extern uint SendInput(uint nInputs, ref INPUT inputs, int size);
            [DllImport("user32.dll")]
            private static extern short GetAsyncKeyState(int code);
            [DllImport("user32.dll")]
            private static extern IntPtr GetKeyboardLayout(uint threadId);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern short VkKeyScanEx(char value, IntPtr layout);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);
            [DllImport("user32.dll")]
            private static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
            [DllImport("user32.dll")]
            private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
            [DllImport("user32.dll")]
            private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
            [DllImport("user32.dll")]
            private static extern bool TranslateMessage(ref MSG msg);
            [DllImport("user32.dll")]
            private static extern IntPtr DispatchMessage(ref MSG msg);
            [DllImport("user32.dll")]
            private static extern bool PostThreadMessage(uint threadId, uint message, UIntPtr wParam, IntPtr lParam);
            [DllImport("kernel32.dll")]
            private static extern uint GetCurrentThreadId();
        }

    }
}

