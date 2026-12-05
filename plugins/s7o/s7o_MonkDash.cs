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
            public uint World, Area, RiftFloor;
            public int GameTick, SampleGapMs;
            public byte DashAnimation;
            public float X, Y, Z;
            public int Tick;       // HUD가 값을 읽은 시각(NowMs)
            public int Charges;    // 진격타 충전 수
            public float SpiritCost;
            public bool SpiritDraining, RecoveryDrainCleared, Channeling, FlyingDragon, InNewTristram;
            public int SpiritX100; // 공력 x100
            public TravelPosition TravelLocation => new TravelPosition(X, Y, Z);
        }
        private Snapshot snapshot;
        private volatile bool protectionArmed;
        private int lastDrainAt = int.MinValue;
        private int lastAnimationId = int.MinValue;
        private byte lastDashAnimation;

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

        private static bool RecoveryDrainClearedAfterSample(bool wasCleared, float spirit, float maxSpirit, bool observedDrain)
        {
            if (!(maxSpirit > 0f) || float.IsInfinity(maxSpirit) || !(spirit >= 0f) || float.IsInfinity(spirit))
                return false;

            // Zero Spirit ends Shenlong drain. A quiet sample by itself cannot clear the risk.
            // Reaching full Spirit can restart drain before the next observed drop.
            return spirit == 0f || (wasCleared && !observedDrain && spirit < maxSpirit - 0.5f);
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

        private byte ReadDashAnimation(AnimSnoEnum animation)
        {
            int id = (int)animation;
            if (lastAnimationId == id) return lastDashAnimation;
            lastAnimationId = id;
            string name = animation.ToString();
            lastDashAnimation = name.IndexOf("dashing", StringComparison.OrdinalIgnoreCase) < 0 ? (byte)0
                : name.IndexOf("_end", StringComparison.OrdinalIgnoreCase) >= 0 ? (byte)2 : (byte)1;
            return lastDashAnimation;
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
                    : channelingPylon && !UseAimedLevelPortals && !OpenTravelDoors ? "channeling-pylon"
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
                    {
                        RecordPortalOutcome(me, Hud.Game.IsLoading);
                        offHook.ResetHud(releaseCapture: gate == "channeling-pylon",
                            preservePortal: Hud.Game.IsLoading && Hud.Window.IsForeground);
                        if (!offHook.ReadTravel().Busy) FinishTravelCursor(false);
                    }
                    return;
                }

                int gameTick = Hud.Game.CurrentGameTick;
                Snapshot previous = GetSnapshot();
                uint world = me.WorldId;
                if (previous != null && previous.World != world)
                {
                    previous = null;
                    lastDrainAt = int.MinValue;
                    if (keyboardHook != null) keyboardHook.ResetHud(preservePortal: Hud.Window.IsForeground);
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
                float spiritAmount = me.Stats.ResourceCurSpirit;
                float maxSpirit = me.Stats.ResourceMaxSpirit;
                int spirit = (int)(spiritAmount * 100f);
                bool observedDrain = false;
                bool recoveryDrainCleared = previous != null && previous.RecoveryDrainCleared;
                if (previous != null)
                {
                    int ticks = unchecked(gameTick - previous.GameTick);
                    int drop = previous.SpiritX100 - spirit;
                    // A cost-sized 13-Spirit step alone cannot prove Shenlong drain.
                    bool exactCost = IsExactDebit(drop, cost);
                    bool startedFull = maxSpirit > 0 && previous.SpiritX100 >= (maxSpirit - 0.5f) * 100f;
                    if (ticks > 0 && ticks <= 8 && drop > 0
                        && ((!exactCost && drop <= 125 * ticks + 25)
                            || (IsShenlongDrainStep(drop) && (!exactCost || previous.SpiritDraining || startedFull))))
                    {
                        lastDrainAt = now;
                        observedDrain = true;
                    }
                    else if (ticks < 0)
                    {
                        lastDrainAt = int.MinValue;
                        recoveryDrainCleared = false;
                        if (keyboardHook != null) keyboardHook.ResetHud(preservePortal: Hud.Window.IsForeground);
                    }
                }
                var flyingDragonTime = me.Powers.GetBuff(Hud.Sno.SnoPowers.FlyingDragon.Sno)?.TimeLeftSeconds;
                var position = me.FloorCoordinate;
                Snapshot snap = new Snapshot
                {
                    World = world,
                    Area = me.SnoArea == null ? 0u : me.SnoArea.Sno,
                    RiftFloor = RiftFloorId(me.SnoArea),
                    DashAnimation = ReadDashAnimation(me.Animation),
                    X = position == null ? float.NaN : position.X,
                    Y = position == null ? float.NaN : position.Y,
                    Z = position == null ? float.NaN : position.Z,
                    InputCode = input,
                    MouseCanCast = KeyboardHookWorker.IsMouseInput(input) && CanCastWithMouse(input),
                    MousePosition = KeyboardHookWorker.IsMouseInput(input) ? Cursor.Position : Point.Empty,
                    Tick = now,
                    GameTick = gameTick,
                    SampleGapMs = previous == null ? 0 : unchecked(now - previous.Tick),
                    FlyingDragon = flyingDragonTime != null && flyingDragonTime.Length > 1 && flyingDragonTime[1] > 0,
                    InNewTristram = Hud.Game.IsInTown && IsNewTristram(me.SnoArea),
                    Charges = dash.Charges,
                    SpiritCost = cost,
                    Channeling = channelingPylon,
                    SpiritDraining = lastDrainAt != int.MinValue && unchecked(now - lastDrainAt) <= 320,
                    RecoveryDrainCleared = RecoveryDrainClearedAfterSample(recoveryDrainCleared, spiritAmount, maxSpirit, observedDrain),
                    SpiritX100 = spirit
                };
                Volatile.Write(ref snapshot, snap);

                // 스냅샷을 먼저 공개한 뒤 반영 처리를 한다. (순서가 반대면 오래된 공력으로 허용할 수 있다.)
                KeyboardHookWorker hook = keyboardHook;
                if (hook != null)
                {
                    hook.OnHudFrame(snap);
                    try
                    {
                        bool configured = TravelAssistMode != 0 || OpenTravelDoors || UseAimedLevelPortals;
                        if (configured || travelWasConfigured || travelCursor != null) UpdateTravel(snap, me);
                        travelWasConfigured = configured;
                    }
                    catch (Exception ex)
                    {
                        var travel = hook.ReadTravel();
                        hook.SetTravelCommand(travel.Press, true, null);
                        if (!travel.Busy) FinishTravelCursor(true);
                        planAim = null;
                        planBlocked = false;
                        lastPlanFrom = null;
                        hook.SetTravelCommand(travel.Press, travel.Busy, null);
                        TravelLog("geometry-unavailable type=" + ex.GetType().Name);
                    }
                }

            }
            catch
            {
                protectionArmed = false;
                Volatile.Write(ref snapshot, null);
                if (keyboardHook != null) keyboardHook.ResetHud();
            }
        }


        // 0: off, 1: preserve on obstruction, 2: steer then preserve. 0: 끔, 1: 충전 보호, 2: 경로 보정.
        public int TravelAssistMode { get; set; } = 2;
        public bool OpenTravelDoors { get; set; } = true;
        public bool UseAimedLevelPortals { get; set; } = true;

        private const string TravelOwner = "MonkDashTravel";
        private const int TravelClaim = -7123;
        private static readonly Func<bool> ClaimCursor = () => true;
        private const int TravelSettleMs = 250;
        private const float DashRange = 49.5f, PortalClickRange = 20f, PortalEngageRange = 40f, DoorWalkRange = 32f;
        private const float DoorEngageRange = 20f;
        private const int DoorOpenRetryMs = 350, PortalIntentHoldMs = 90;
        private const int PortalProbeMs = 520, PortalCarryMs = 2500, PortalWalkCarryMs = 8000;
        private const int PortalClickProgressMs = 450, PortalMaxClickAttempts = 3, WalkProgressMs = 1250;
        private static readonly Point[] PortalProbeOffsets =
        {
            new Point(0, -17), new Point(-12, -9), new Point(12, -9),
            new Point(0, 8), new Point(-12, 3), new Point(12, 3)
        };
        private static readonly float[] LaneAngles = { 12f, -12f, 24f, -24f };
        private static readonly Point[] HoverOffsets =
        {
            new Point(0, 0), new Point(0, -14), new Point(-10, -8),
            new Point(10, -8), new Point(0, -25)
        };


        private struct TravelPosition
        {
            public readonly float X, Y, Z;

            public TravelPosition(float x, float y, float z)
            {
                X = x;
                Y = y;
                Z = z;
            }

            public bool Known => !float.IsNaN(X) && !float.IsInfinity(X)
                && !float.IsNaN(Y) && !float.IsInfinity(Y) && !float.IsNaN(Z) && !float.IsInfinity(Z);

            public double DistanceTo(TravelPosition other)
            {
                double dx = X - other.X, dy = Y - other.Y;
                return Math.Sqrt(dx * dx + dy * dy);
            }

            public override string ToString() => FormattableString.Invariant($"{X:F2},{Y:F2},{Z:F2}");
        }

        private static TravelPosition SampleTravelPosition(IWorldCoordinate point)
        {
            return point == null ? new TravelPosition(float.NaN, float.NaN, float.NaN)
                : new TravelPosition(point.X, point.Y, point.Z);
        }

        private sealed class TravelRelease
        {
            private readonly Snapshot origin;
            private Snapshot previous;
            private readonly int acceptedAt;
            private int calmFrames, portalIdleFrames, lastActivityAt, lastPortalDashAt;
            private bool sawMovement, sawCast;

            public TravelRelease(Snapshot before, int acceptedAt)
            {
                origin = previous = before;
                this.acceptedAt = lastActivityAt = lastPortalDashAt = acceptedAt;
                sawCast = before != null && before.DashAnimation != 0;
            }

            public bool Ready { get; private set; }

            public bool IsFor(Snapshot snap)
            {
                return origin != null && snap.World == origin.World && snap.Area == origin.Area && snap.InputCode == origin.InputCode;
            }

            public bool CanResumeNative(Snapshot snap, int now)
            {
                // Native input does not move the cursor. A walking player can keep the
                // geometry ticket unsettled long after the previous Dash has released.
                return snap != null && IsFor(snap) && ReferenceEquals(previous, snap)
                    && unchecked(snap.Tick - acceptedAt) >= TravelSettleMs
                    && unchecked(now - snap.Tick) >= 0 && snap.DashAnimation != 1;
            }

            public bool CanClickPortal(Snapshot snap, int now)
            {
                return snap != null && IsFor(snap) && ReferenceEquals(previous, snap)
                    && unchecked(now - snap.Tick) >= 0 && snap.TravelLocation.Known
                    && snap.DashAnimation == 0 && portalIdleFrames >= 2
                    && unchecked(snap.Tick - acceptedAt) >= 65
                    && unchecked(snap.Tick - lastPortalDashAt) >= 30;
            }

            public string Observe(Snapshot snap)
            {
                if (!IsFor(snap) || unchecked(snap.GameTick - previous.GameTick) <= 0
                    || unchecked(snap.Tick - acceptedAt) < 0) return null;

                int drop = previous.SpiritX100 - snap.SpiritX100;
                int ticks = unchecked(snap.GameTick - previous.GameTick);
                bool debit = snap.Charges != previous.Charges
                    || (drop > 125 * ticks + 50 && !(snap.SpiritDraining && IsShenlongDrainStep(drop)));
                var position = snap.TravelLocation;
                var last = previous.TravelLocation;
                var start = origin.TravelLocation;
                bool move = position.Known && last.Known && (position.DistanceTo(last) >= 0.8
                    || Math.Abs(position.Z - last.Z) >= 0.75f);
                sawMovement |= position.Known && start.Known && position.DistanceTo(start) >= 2;
                sawCast |= snap.DashAnimation != 0 || debit;
                // Walking can move the camera during portal probing. Only Dash activity
                // resets click readiness. Geometry-based Dash corrections still need a settled position.
                if (debit || snap.DashAnimation != 0)
                {
                    portalIdleFrames = 0;
                    lastPortalDashAt = snap.Tick;
                }
                else portalIdleFrames++;
                if (move || debit || snap.DashAnimation == 1)
                {
                    calmFrames = 0;
                    lastActivityAt = snap.Tick;
                }
                else if (snap.DashAnimation == 0) calmFrames++;
                previous = snap;

                // End animation can arrive before movement. Require a fresh settled position
                // or a quiet idle interval. An observed cast with no movement gets the watchdog.
                int elapsed = unchecked(snap.Tick - acceptedAt);
                bool quiet = calmFrames >= 2 && position.Known && snap.DashAnimation == 0;
                string evidence = !quiet ? null
                    : sawMovement && elapsed >= 40 && unchecked(snap.Tick - lastActivityAt) >= 20 ? "movement"
                    : !sawCast && elapsed >= 110 && unchecked(snap.Tick - lastActivityAt) >= 80 ? "quiet"
                    : elapsed >= TravelSettleMs ? "watchdog" : null;
                bool changed = Ready != (evidence != null);
                Ready = evidence != null;
                return changed ? evidence ?? "pending" : null;
            }
        }

        private static bool TravelArrived(TravelPosition origin, TravelPosition goal, TravelPosition current)
        {
            return origin.Known && goal.Known && current.Known && origin.DistanceTo(current) >= 2
                && current.DistanceTo(goal) <= 4 && Math.Abs(current.Z - goal.Z) <= 2;
        }

        private enum TravelAction { Dash, Open, Punch, Portal, Walk }

        private sealed class TravelCommand
        {
            public int Id, Press, Tick, Code, HoverGameTick;
            public bool ReadyDoorHover, PortalWalk, PortalToTown;
            public uint World, Area, TargetFloor;
            public TravelAction Action;
            public Point Cursor;
            public Rectangle Client;
            public IntPtr Window;
        }

        private struct TravelStatus
        {
            public int Press, HeldMs, Issued, ReleasedAt;
            public uint ArrivalReturnFloor;
            public bool DashDown, Busy, Funded, DashBudgeted, Sent, Consumed, GeometryReady, PortalClickReady, TravelCommitted;
        }

        private sealed class TravelAim
        {
            public TravelAction Action;
            public IWorldCoordinate Landing;
            public bool PortalApproach, PortalWalk, DoorStrike, DoorWalk;
            public IActor Actor;
            public int Code;
        }

        private sealed class CursorLease
        {
            public Point Original, Staged, PortalAnchor;
            public Rectangle Client;
            public IntPtr Window;
            public int Press, Tick, Started, Id, Probe, PortalProbeStart;
            public uint World, Area;
            public TravelAim Aim;
            public TravelPosition Origin, Goal;
            public bool CursorMovedByUs;
            public HashSet<Point> VisitedPortalProbes;
        }

        private CursorLease travelCursor;
        private int travelPress, travelId, travelTick, lastPlanAt;
#if MONKDASH_TRAVEL_DIAGNOSTIC
        private readonly HashSet<uint> reportedPortals = new HashSet<uint>();
        private string lastTravelDecision, lastTravelWait, lastPortalDecision;
#endif
        private uint travelArea, travelWorld, travelFloor, triedDoor, failedDoor, failedPortal, struckDoor;
        private uint retriedDoor;
        private bool doorDashFunded, travelWasConfigured;
        private uint landingPortal, committedPortal, portalDashUsed;
        private int portalClickAttempts, portalClickProbe;
        private Point portalClickPointer, committedPortalAim;
        private bool portalRetryPending;
        private Point previousWallPointer;
        private bool haveWallPointer, wallAimSteady;
        private float doorHealthBefore;
        private int doorPunches, doorActedAt;
        private TravelAim walkingAim;
        private bool portalCommittedFromClick;
        private TravelPosition walkGoal, walkPosition;
        private Point walkAimPointer;
        private int walkProgressAt, walkStarted;
        private uint portalClickedActor, portalClickWorld, portalClickArea;
        private bool portalOutcomeReported;
        private Point failedPortalAim;
        private TravelPosition failedPortalFrom;
        private readonly Dictionary<uint, int> travelDoorHops = new Dictionary<uint, int>();
        private IWorldCoordinate failedSteerFrom;
        private TravelPosition lastTravelLanding, lastTravelOrigin;
        private bool travelLandingPending;
        private uint lastTravelDoor;
        private Point failedSteerAim;
        private IWorldCoordinate watchedFrom, blockedFrom, lastPlanFrom;
        private Point watchedAim, blockedAim, lastPlanAim;
        private int watchedAt;
        private bool sawTravelDash, planBlocked;
        private TravelAim planAim;
        private IPlugin travelMapPlugin;
        private Func<string, object[], object> travelMap;
        private object travelEpoch;
        private long travelEpochId = long.MinValue;
        private int lastMapScan = int.MinValue;
        private IPlugin travelGenMonk, travelLoot, travelFishing;
        private IMouseClickBlocker travelMenu;
        private System.Reflection.FieldInfo travelGenMonkKey;
        private Func<bool> travelLootBusy, travelFishingBusy;
        private Func<string, bool> travelOtherOwner;
        private Func<string, int, Func<bool>, bool> claimTravelCursor, releaseTravelCursor;
        private bool travelOwnersBound;

        private void BindTravelOwners()
        {
            if (travelOwnersBound) return;
            travelOwnersBound = true;
            foreach (var plugin in Hud.AllPlugins)
            {
                var type = plugin.GetType();
                switch (type.Name)
                {
                    case "s7o_HUD_MENU": travelMenu = plugin as IMouseClickBlocker; break;
                    case "s7o_GenMonk":
                        travelGenMonk = plugin;
                        travelGenMonkKey = type.GetField("MeleeAssistVirtualKey");
                        break;
                    case "s7o_AutoLoot":
                        travelLoot = plugin;
                        travelLootBusy = BindBoolGetter(plugin, "HasPendingPickupInput");
                        break;
                    case "s7o_RiftFishing":
                        travelFishing = plugin;
                        travelFishingBusy = BindBoolGetter(plugin, "Running");
                        break;
                }
                if (travelOtherOwner == null)
                {
                    var arbiter = type.Assembly.GetType("Turbo.Plugins.s7o.s7o_InputReleaseArbiter");
                    var ownerCheck = arbiter == null ? null : arbiter.GetMethod("HasOtherOwner");
                    var claim = arbiter == null ? null : arbiter.GetMethod("Down");
                    var release = arbiter == null ? null : arbiter.GetMethod("Up");
                    if (ownerCheck != null && claim != null && release != null)
                    {
                        travelOtherOwner = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), ownerCheck);
                        claimTravelCursor = (Func<string, int, Func<bool>, bool>)Delegate.CreateDelegate(
                            typeof(Func<string, int, Func<bool>, bool>), claim);
                        releaseTravelCursor = (Func<string, int, Func<bool>, bool>)Delegate.CreateDelegate(
                            typeof(Func<string, int, Func<bool>, bool>), release);
                    }
                }
            }
        }

        private static Func<bool> BindBoolGetter(IPlugin plugin, string name)
        {
            var property = plugin.GetType().GetProperty(name);
            var getter = property == null ? null : property.GetGetMethod();
            return getter == null ? null : (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), plugin, getter);
        }

        private bool TravelOwnerBusy()
        {
            BindTravelOwners();
            if (travelOtherOwner != null && travelOtherOwner(TravelOwner)) return true;
            if (travelLoot != null && travelLoot.Enabled && travelLootBusy != null && travelLootBusy()) return true;
            if (travelFishing != null && travelFishing.Enabled && travelFishingBusy != null && travelFishingBusy()) return true;
            return travelGenMonk != null && travelGenMonk.Enabled && travelGenMonkKey != null
                && KeyboardHookWorker.IsInputDown((ushort)travelGenMonkKey.GetValue(travelGenMonk));
        }

        private bool SafeTravelPointer(Point point, Rectangle client)
        {
            Point local = new Point(point.X - client.X, point.Y - client.Y);
            return Hud.Window.GroundRectangle.Contains(local) && !HudMenuBlocksTravelPointer(local);
        }

        private bool HudMenuBlocksTravelPointer(Point local)
        {
            return travelMenu != null && travelMenu.Enabled &&
                travelMenu.MouseClickShouldBeBlocked(MouseButtons.Left, local.X, local.Y);
        }

        private enum TravelPointerMode { Blocked, Native, Assist }

        private static TravelPointerMode ClassifyTravelPointer(bool insideClient, bool menuBlocks, bool ground, bool mouseBinding)
        {
            if (!insideClient || menuBlocks) return TravelPointerMode.Blocked;
            if (ground) return TravelPointerMode.Assist;
            return mouseBinding ? TravelPointerMode.Blocked : TravelPointerMode.Native;
        }

        private TravelPointerMode GetTravelPointerMode(Point pointer, Rectangle client, int inputCode)
        {
            var local = new Point(pointer.X - client.X, pointer.Y - client.Y);
            return ClassifyTravelPointer(client.Contains(pointer), HudMenuBlocksTravelPointer(local),
                Hud.Window.GroundRectangle.Contains(local), KeyboardHookWorker.IsMouseInput(inputCode));
        }

        private static bool NearPointer(Point a, Point b, int pixels)
        {
            return Math.Abs(a.X - b.X) <= pixels && Math.Abs(a.Y - b.Y) <= pixels;
        }

        private static bool ValidTravelPoint(IWorldCoordinate point)
        {
            return point != null && point.IsValid && !float.IsNaN(point.X) && !float.IsInfinity(point.X)
                && !float.IsNaN(point.Y) && !float.IsInfinity(point.Y)
                && !float.IsNaN(point.Z) && !float.IsInfinity(point.Z);
        }

        private static bool ForwardTravel(float dx, float dy, float ax, float ay, float minimum, float cosine)
        {
            double length = Math.Sqrt(dx * dx + dy * dy);
            double intended = Math.Sqrt(ax * ax + ay * ay);
            if (length <= 0 || intended <= 0) return false;
            double forward = (dx * ax + dy * ay) / intended;
            return forward >= minimum && forward / length >= cosine;
        }

        private static bool MayResumeTravel(bool sent, bool travelOnly, bool reserveLocked)
        {
            return !reserveLocked && (!sent || travelOnly);
        }


        private static ISnoArea RiftFloorArea(ISnoArea area)
        {
            for (int i = 0; area != null && i < 4; i++, area = area.HostSnoArea)
            {
                if (area.IsTown) return null;
                if (area.Code != null && area.Code.StartsWith("X1_LR_Level_", StringComparison.OrdinalIgnoreCase)) return area;
            }
            return null;
        }

        private static bool RiftFloor(ISnoArea area) { return RiftFloorArea(area) != null; }

        private static uint RiftFloorId(ISnoArea area)
        {
            var floor = RiftFloorArea(area);
            return floor == null ? 0u : floor.Sno;
        }

        private IEnumerable<IPortal> TravelPortals()
        {
            bool foundTyped = false;
            foreach (var portal in Hud.Game.Portals)
            {
                if (portal == null) continue;
                foundTyped = true;
                yield return portal;
            }
            if (!foundTyped)
                foreach (var actor in Hud.Game.Actors)
                    if (actor is IPortal portal) yield return portal;
        }

        private IPortal AimedPortal(IPlayer me, IWorldCoordinate from, IWorldCoordinate aim,
            Point raw, Rectangle client, uint returnFloor)
        {
            if (!UseAimedLevelPortals || !RiftFloor(me.SnoArea)) return null;
            IPortal match = null, directional = null, committed = null;
            bool ambiguous = false, directionAmbiguous = false;
            IActor selected = Hud.Game.SelectedActor;
            var monster = Hud.Game.SelectedMonster2;
            bool item = Hud.Inventory.HoveredItem != null;
            int aimRadius = PortalAimRadius(client.Width);
            var playerScreen = ProjectTravel(from, client);
            if (!NearPointer(raw, committedPortalAim, aimRadius)) committedPortal = 0;

            // Native selection may be populated before the portal collection.
            var hoveredPortal = selected as IPortal;
            if (CanTargetPortal(hoveredPortal, me, from, returnFloor) &&
                PortalHoverMatches(hoveredPortal, selected, monster, item)) return hoveredPortal;

            foreach (var portal in TravelPortals())
            {
#if MONKDASH_TRAVEL_DIAGNOSTIC
                if (portal != null && portal.AcdId != 0 && portal.WorldId == me.WorldId &&
                    portal.CentralXyDistanceToMe <= PortalEngageRange && reportedPortals.Count < 64 && reportedPortals.Add(portal.AcdId))
                {
                    TravelLog("portal-seen actor=" + portal.AcdId + " kind=" + portal.GizmoType
                        + " available=" + portal.ActorAvailable + " clickable=" + portal.IsClickable
                        + " target=" + (portal.TargetArea == null ? "(unknown)" : portal.TargetArea.Code)
                        + " world=" + portal.TargetWorldId + " yards=" + portal.CentralXyDistanceToMe.ToString("0.0")
                        + " actorSno=" + portal.SnoActor?.Sno + " actorCode=" + portal.SnoActor?.Code
                        + " eligible=" + IsFloorLink(portal, me));
                }
#endif
                if (!CanTargetPortal(portal, me, from, returnFloor)) continue;
                var position = portal.FloorCoordinate;
                if (PortalHoverMatches(portal, selected, monster, item)) return portal;
                if (item) continue;
                var hoveredMonster = monster ?? selected as IMonster;
                bool otherActorHovered = selected != null && !SameActor(selected, hoveredMonster);
                bool nearIntent = PortalAheadForInteraction(from, aim, position);
                var floorScreen = ProjectTravel(position, client);
                var targetScreen = ProjectTravel(position.Offset(0, 0, 1.25f), client);
                var actorScreen = ProjectScreen(portal.ScreenCoordinate, client);
                bool pointerMatch = NearPointer(raw, floorScreen, aimRadius)
                    || NearPointer(raw, targetScreen, aimRadius) || NearPointer(raw, actorScreen, aimRadius);
                bool forward = PortalOnTravelLine(from, aim, position)
                    || PortalOnScreenLine(playerScreen, raw, actorScreen, client, aimRadius)
                    || PortalOnScreenLine(playerScreen, raw, targetScreen, client, aimRadius);
                if (!PortalInViewport(client, floorScreen, targetScreen, actorScreen)
                    || (otherActorHovered && !(pointerMatch && forward))) continue;
                if (portal.AcdId == committedPortal) committed = portal;
                if (pointerMatch)
                {
                    ambiguous |= match != null;
                    match = portal;
                }
                else if (nearIntent || forward)
                {
                    directionAmbiguous |= directional != null;
                    directional = portal;
                }
            }
            if (ambiguous) return null;
            return match ?? committed ?? (directionAmbiguous ? null : directional);
        }

        private IPortal FindPortalRetryTarget(IPlayer me, IWorldCoordinate from, Point raw, Rectangle client, uint returnFloor)
        {
            if (!portalRetryPending || !NearPointer(raw, committedPortalAim, PortalAimRadius(client.Width)))
                return null;
            foreach (var portal in TravelPortals())
                if (portal != null && portal.AcdId == portalClickedActor && CanTargetPortal(portal, me, from, returnFloor))
                    return portal;
            return null;
        }

        private bool StillAimingAtClickedPortal(IPlayer me, IWorldCoordinate from, Point pointer, Rectangle client, uint returnFloor)
        {
            if (!SafeTravelPointer(pointer, client)) return false;
            if (NearPointer(pointer, portalClickPointer, PortalAimRadius(client.Width))) return true;

            var aim = Hud.Window.CreateScreenCoordinate(pointer.X - client.X, pointer.Y - client.Y)?.ToWorldCoordinate();
            return AimedPortal(me, from, aim, pointer, client, returnFloor)?.AcdId == portalClickedActor;
        }

        private static bool PortalAheadForInteraction(IWorldCoordinate from, IWorldCoordinate aim, IWorldCoordinate portal)
        {
            if (!ValidTravelPoint(aim)) return false;
            float distance = from.XYDistanceTo(portal);
            if (from.XYDistanceTo(aim) < Math.Max(3f, distance * 0.30f)) return false;
            return ForwardTravel(portal.X - from.X, portal.Y - from.Y, aim.X - from.X, aim.Y - from.Y,
                1f, distance <= PortalClickRange ? 0.82f : 0.9f);
        }

        private static bool PortalOnTravelLine(IWorldCoordinate from, IWorldCoordinate aim, IWorldCoordinate portal)
        {
            if (!ValidTravelPoint(aim)) return false;
            float distance = from.XYDistanceTo(portal);
            float aimDistance = from.XYDistanceTo(aim);
            if (distance > PortalEngageRange || aimDistance < Math.Max(6f, distance * 0.6f)) return false;

            float ax = (aim.X - from.X) / aimDistance, ay = (aim.Y - from.Y) / aimDistance;
            float dx = portal.X - from.X, dy = portal.Y - from.Y;
            return dx * ax + dy * ay > 0f && Math.Abs(dx * ay - dy * ax) <= 2.5f + 0.1f * distance;
        }

        private static bool PortalOnScreenLine(Point player, Point pointer, Point portal, Rectangle client, int radius)
        {
            if (!client.Contains(player) || !client.Contains(pointer) || !client.Contains(portal)) return false;
            double dx = portal.X - player.X, dy = portal.Y - player.Y;
            double ax = pointer.X - player.X, ay = pointer.Y - player.Y;
            double targetLength = Math.Sqrt(dx * dx + dy * dy);
            double aimLength = Math.Sqrt(ax * ax + ay * ay);
            if (targetLength < radius || aimLength < Math.Max(radius, targetLength * 0.62)) return false;
            double along = (dx * ax + dy * ay) / aimLength;
            double lateral = Math.Abs(dx * ay - dy * ax) / aimLength;
            return along >= targetLength * 0.94 && lateral <= Math.Max(radius, targetLength * 0.22);
        }

        private static int PortalAimRadius(int width)
        {
            return Math.Max(26, Math.Min(56, width / 48));
        }

        private static bool IsNewTristram(ISnoArea area)
        {
            for (int i = 0; area != null && i < 4; i++, area = area.HostSnoArea)
                if (area.IsTown && string.Equals(area.Code,
                    "a1_tristram_adventure_mode_hub", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool IsFloorLink(IPortal portal, IPlayer me)
        {
            return portal != null && portal.WorldId == me.WorldId && portal.ActorAvailable
                && !portal.IsDisabled && !portal.IsOperated && portal.AcdId != 0
                && (portal.GizmoType == GizmoType.Portal || portal.GizmoType == GizmoType.DungeonPortal)
                && ValidTravelPoint(portal.FloorCoordinate)
                && (RiftFloor(portal.TargetArea) || (RiftFloor(me.SnoArea) && IsNewTristram(portal.TargetArea)
                    && !string.IsNullOrEmpty(portal.SnoActor?.Code)
                    && portal.SnoActor.Code.IndexOf("TownPortal", StringComparison.OrdinalIgnoreCase) < 0));
        }

        private static bool CanTargetPortal(IPortal portal, IPlayer me, IWorldCoordinate from, uint returnFloor)
        {
            return IsFloorLink(portal, me) && (returnFloor == 0 || RiftFloorId(portal.TargetArea) != returnFloor)
                && from.XYDistanceTo(portal.FloorCoordinate) <= PortalEngageRange;
        }

        private static bool PortalInViewport(Rectangle client, Point floor, Point target, Point actor)
        {
            return client.Contains(floor) || client.Contains(target) || client.Contains(actor);
        }

        private static float PortalRadius(IPortal portal)
        {
            float radius = portal.RadiusBottom;
            return float.IsNaN(radius) || float.IsInfinity(radius) ? 0f : Math.Max(0f, Math.Min(3f, radius));
        }

        private static bool PortalReady(IPortal portal, IPlayer me, IWorldCoordinate from)
        {
            return IsFloorLink(portal, me) && from.XYDistanceTo(portal.FloorCoordinate) <= PortalClickRange
                && Math.Abs(from.ZDiffTo(portal.FloorCoordinate)) <= 4f;
        }

        private bool PortalClickTargetInView(IPortal portal, IPlayer me, IWorldCoordinate from, Rectangle client)
        {
            if (!CanTargetPortal(portal, me, from, 0)) return false;
            var floor = portal.FloorCoordinate;
            return CurrentPortalHover(portal) || PortalInViewport(client, ProjectTravel(floor, client),
                ProjectTravel(floor.Offset(0, 0, 1.25f), client), ProjectScreen(portal.ScreenCoordinate, client));
        }

        private IPortal LivePortal(IActor target, IPlayer me)
        {
            foreach (var portal in TravelPortals())
                if (SameActor(portal, target) && IsFloorLink(portal, me)) return portal;
            var hovered = Hud.Game.SelectedActor as IPortal;
            return SameActor(hovered, target) && IsFloorLink(hovered, me) ? hovered : null;
        }


        private static bool PortalHoverMatches(IPortal portal, IActor selected, IMonster monster, bool item)
        {
            return portal != null && monster == null && !item &&
                (SameActor(portal, selected) || (selected == null && portal.IsSelected));
        }

        private bool CurrentPortalHover(IPortal portal)
        {
            return PortalHoverMatches(portal, Hud.Game.SelectedActor, Hud.Game.SelectedMonster2,
                Hud.Inventory.HoveredItem != null);
        }

        private static IWorldCoordinate PortalNearSide(IPortal portal, IWorldCoordinate from)
        {
            var center = portal.FloorCoordinate;
            float distance = from.XYDistanceTo(center);
            if (distance <= 1f) return from;
            float fraction = Math.Min(1f, (PortalRadius(portal) + 3f) / distance);
            return center.Offset((from.X - center.X) * fraction, (from.Y - center.Y) * fraction, 0f);
        }

        private uint PortalRouteBlocker(IPortal portal, IWorldCoordinate from)
        {
            var segment = TravelLine("segment", from, PortalNearSide(portal, from), 0.6f);
            return SegmentDoor(segment, from);
        }

        private Point PortalProbe(IPortal portal, Rectangle client, int probe)
        {
            var center = portal.FloorCoordinate;
            if (probe == 0)
            {
                var screen = ProjectScreen(portal.ScreenCoordinate, client);
                if (client.Contains(screen)) return screen;
                foreach (var actor in Hud.Game.Actors)
                    if (SameActor(portal, actor)) return ProjectScreen(actor.ScreenCoordinate, client);
                return screen;
            }
            if (probe == 1) return ValidTravelPoint(portal.CollisionCoordinate)
                ? ProjectTravel(portal.CollisionCoordinate, client) : ProjectScreen(null, client);
            if (probe == 2) return ProjectTravel(center.Offset(0, 0, 1.25f), client);

            int normalCount = 4 + PortalProbeOffsets.Length;
            if (probe >= normalCount)
            {
                var point = ProjectScreen(portal.ScreenCoordinate, client);
                point.Offset(0, 24 * (probe - normalCount + 1));
                return point;
            }
            var floor = ProjectTravel(center, client);
            if (probe > 3) floor.Offset(PortalProbeOffsets[probe - 4]);
            return floor;
        }

        private static int PortalProbeIndex(IPortal portal, int start, int offset)
        {
            return (start + offset) % PortalProbeCount(portal);
        }

        private static int PortalProbeCount(IPortal portal)
        {
            var code = portal.SnoActor?.Code;
            bool tall = !string.IsNullOrEmpty(code) && code.IndexOf("Tall", StringComparison.OrdinalIgnoreCase) >= 0;
            return 4 + PortalProbeOffsets.Length + (tall ? 3 : 0);
        }

        private TravelAim PlanPortalTravel(IPortal portal, IPlayer me, IWorldCoordinate from,
            Snapshot snap, bool funded, Rectangle client)
        {
            if (!PortalClickTargetInView(portal, me, from, client)
                || (portalClickedActor == portal.AcdId && portalClickAttempts >= PortalMaxClickAttempts)) return null;

            bool near = PortalReady(portal, me, from);
            if (!near && funded && portalDashUsed != portal.AcdId
                && !(portalRetryPending && portalClickedActor == portal.AcdId)
                && Math.Abs(from.ZDiffTo(portal.FloorCoordinate)) <= 4f && TryTravelMap(snap.GameTick, portal.WorldId))
            {
                uint door = PortalRouteBlocker(portal, from);
                if (door != 0)
                {
                    var doorAim = PlanTravelDoor(me, from, door, snap.InputCode);
                    if (doorAim != null) return doorAim;
                }
                else
                {
                    var center = portal.FloorCoordinate;
                    var goal = PortalNearSide(portal, from);
                    var landing = ClearPortalDash(from, center) ? center : ClearPortalDash(from, goal) ? goal : null;
                    if (landing != null)
                        return new TravelAim { Action = TravelAction.Dash, Actor = portal,
                            Landing = landing, Code = snap.InputCode, PortalApproach = true };
                }
            }

            // Native pathfinding can follow a stair or doorway even when MapViewer has no route.
            // AdvanceTravelCursor still requires the exact portal hover before it sends the click.
            return new TravelAim { Action = TravelAction.Portal, Actor = portal, Code = (int)Keys.LButton, PortalWalk = !near };
        }

        private bool ClearPortalDash(IWorldCoordinate from, IWorldCoordinate landing)
        {
            return from.XYDistanceTo(landing) <= DashRange
                && MapTrue(TravelLine("corridor", from, landing, 0.75f), "ok")
                && ExactTravelLanding(TravelWaypoint(TravelLine("dash", from, landing, 0.8f)), landing);
        }

        private static bool SameActor(IActor a, IActor b)
        {
            return a != null && b != null && a.AcdId != 0 && a.AcdId == b.AcdId && a.WorldId == b.WorldId
                && (a.AnnId == 0 || b.AnnId == 0 || a.AnnId == b.AnnId);
        }

        private static Point ProjectTravel(IWorldCoordinate world, Rectangle client)
        {
            return ProjectScreen(world.ToScreenCoordinate(true, true), client);
        }

        private static Point ProjectScreen(IScreenCoordinate screen, Rectangle client)
        {
            if (screen == null || !(screen.X >= 0 && screen.Y >= 0 && screen.X < client.Width && screen.Y < client.Height))
                return new Point(int.MinValue / 2, int.MinValue / 2);
            return new Point(client.X + (int)Math.Round(screen.X), client.Y + (int)Math.Round(screen.Y));
        }

        private bool TryTravelMap(int gameTick, uint world)
        {
            if (travelMap == null || travelMapPlugin == null || !travelMapPlugin.Enabled)
            {
                travelMap = null;
                if (lastMapScan != int.MinValue && gameTick >= lastMapScan && gameTick - lastMapScan < 60) return false;
                lastMapScan = gameTick;
                foreach (var plugin in Hud.AllPlugins)
                {
                    var exports = plugin as IEnumerable<KeyValuePair<string, Func<string, object[], object>>>;
                    if (exports == null || !plugin.Enabled) continue;
                    foreach (var export in exports)
                        if (export.Key == "s7o.MapViewer.v1") { travelMap = export.Value; break; }
                    if (travelMap != null) { travelMapPlugin = plugin; break; }
                }
            }
            if (travelMap == null) return false;
            var status = travelMap("player", new object[0]) as Dictionary<string, object>;
            travelEpoch = TravelValue(status, "epoch");
            if (!MapTrue(status, "ok") || travelEpoch == null || !object.Equals(TravelValue(status, "worldId"), world)) return false;
            long epoch = Convert.ToInt64(travelEpoch);
            if (travelEpochId != epoch)
            {
                travelEpochId = epoch;
                lastPlanFrom = null;
            }
            return true;
        }

        private static object TravelValue(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value : null;
        }

        private static bool MapTrue(Dictionary<string, object> data, string key)
        {
            return object.Equals(TravelValue(data, key), true);
        }

        private Dictionary<string, object> TravelLine(string method, IWorldCoordinate a, IWorldCoordinate b, float width)
        {
            return travelMap(method, new object[] { travelEpoch, a.X, a.Y, a.Z, b.X, b.Y, b.Z, width }) as Dictionary<string, object>;
        }

        private IWorldCoordinate TravelWaypoint(Dictionary<string, object> result)
        {
            var point = TravelValue(result, "waypoint") as float[];
            return !MapTrue(result, "ok") || point == null || point.Length != 3 ? null :
                Hud.Window.CreateWorldCoordinate(point[0], point[1], point[2]);
        }

        private static bool ExactTravelLanding(IWorldCoordinate landing, IWorldCoordinate goal)
        {
            return ValidTravelPoint(landing) && ValidTravelPoint(goal) && landing.XYDistanceTo(goal) <= 1f
                && Math.Abs(landing.ZDiffTo(goal)) <= 2.5f;
        }


        private static bool TravelBridgeSwitch(ActorSnoEnum sno)
        {
            return sno == ActorSnoEnum._a3dun_keep_bridge_switch || sno == ActorSnoEnum._a3dun_keep_bridge_switch_b;
        }

        private static bool TravelBridge(ActorSnoEnum sno)
        {
            return TravelBridgeSwitch(sno) || sno == ActorSnoEnum._a3dun_keep_bridge
                || sno == ActorSnoEnum._a3dun_keep_bridge_icy || sno == ActorSnoEnum._x1_westm_bridge
                || sno == ActorSnoEnum._x1_westm_bridge_scoundrel || sno == ActorSnoEnum._a3dun_keep_siegetowerdoor_a;
        }

        private IActor FindTravelBridgeControl(IActor bridge, uint world)
        {
            if (bridge == null || bridge.SnoActor == null || !TravelBridge(bridge.SnoActor.Sno)
                || bridge.IsOperated || !ValidTravelPoint(bridge.FloorCoordinate)) return null;
            IActor control = null;
            foreach (var actor in Hud.Game.Actors)
            {
                if (!IsClosedTravelDoor(actor, world) || !TravelBridgeSwitch(actor.SnoActor.Sno)
                    || !actor.IsOnScreen || actor.FloorCoordinate.XYDistanceTo(bridge.FloorCoordinate) > 10f
                    || Math.Abs(actor.FloorCoordinate.ZDiffTo(bridge.FloorCoordinate)) > 3f) continue;
                if (control != null) return null;
                control = actor;
            }
            return control;
        }

        private bool CanStrikeTravelDoor(IActor door, IWorldCoordinate from)
        {
            if (!doorDashFunded || door.AcdId == struckDoor) return false;
            var center = door.FloorCoordinate;
            float distance = from.XYDistanceTo(center);
            float reach = DoorRadius(door) + 2.5f;
            if (distance <= reach || distance > 20f) return false;
            float fraction = reach / distance;
            var near = center.Offset((from.X - center.X) * fraction, (from.Y - center.Y) * fraction, 0);
            if (!MapTrue(TravelLine("corridor", from, near, 0.75f), "ok")) return false;
            var landing = TravelWaypoint(TravelLine("dash", from, near, 0.75f));
            uint blocker = SegmentDoor(TravelLine("segment", from, center, 0.5f), from);
            return ExactTravelLanding(landing, near) && blocker == door.AcdId;
        }

        private static float DoorRadius(IActor door)
        {
            float radius = door.RadiusScaled;
            return float.IsNaN(radius) || float.IsInfinity(radius) ? 0f : Math.Max(0f, Math.Min(3f, radius));
        }

        private bool IsClosedTravelDoor(IActor actor, uint world)
        {
            if (actor == null || actor.WorldId != world || actor.AcdId == 0 || actor.SnoActor == null
                || actor.SnoActor.Type != ActorType.Gizmo || actor.IsDisabled || actor.IsOperated
                || !ValidTravelPoint(actor.FloorCoordinate)) return false;
            var sno = actor.SnoActor.Sno;
            if (sno == ActorSnoEnum._a2dun_zolt_sand_wall || sno == ActorSnoEnum._a2dunswr_gates_causeway_gates_non_op
                || sno == ActorSnoEnum._a1dun_leor_jail_door_superlocked_a_fake || sno == ActorSnoEnum._p76_trout_oldtristram_exit_gate)
                return false;
            if (BreakableTravelDoor(actor)) return actor.Hitpoints > 0 && !actor.Untargetable;
            return actor.IsClickable && (TravelBridgeSwitch(sno) ||
                ((actor.GizmoType == GizmoType.Door || actor.GizmoType == GizmoType.Gate || TravelBridge(sno))
                    && actor.GetAttributeValueAsInt(Hud.Sno.Attributes.Door_Locked, 0u, 0) == 0));
        }

        private static bool BreakableTravelDoor(IActor actor)
        {
            return actor.GizmoType == GizmoType.BreakableDoor
                || actor.SnoActor.Sno == ActorSnoEnum._a3dun_keep_door_destructable
                || actor.SnoActor.Sno == ActorSnoEnum._p4_ruins_frost_breakable_door
                || actor.SnoActor.Sno == ActorSnoEnum._trdun_cath_wooddoor_a_barricaded
                || actor.SnoActor.Sno == ActorSnoEnum._a1dun_leor_jail_door_breakable_a
                || actor.SnoActor.Sno == ActorSnoEnum._p1_cesspools_door_breakable
                || actor.SnoActor.Sno == ActorSnoEnum._cemetary_gate_trout_wilderness_no_lock;
        }

        private static uint SegmentDoor(Dictionary<string, object> segment, IWorldCoordinate from)
        {
            uint match = 0;
            float best = float.MaxValue;
            foreach (string key in new[] { "obstacleCandidates", "nativeCollisionCandidates" })
            {
                if (!(TravelValue(segment, key) is IEnumerable<object> hits)) continue;
                foreach (var item in hits)
                {
                    var hit = item as Dictionary<string, object>;
                    string kind = TravelValue(hit, "kind") as string;
                    if (kind != "Door" && kind != "Gate" && kind != "BreakableDoor") continue;
                    if (MapTrue(hit, "operated") || !(TravelValue(hit, "acdId") is uint id) || id == 0) continue;
                    var position = TravelValue(hit, "position") as float[];
                    if (position == null || position.Length != 3 || Math.Abs(position[2] - from.Z) > 4f) continue;
                    float distance = from.XYDistanceTo(position[0], position[1]);
                    if (distance >= best) continue;
                    best = distance;
                    match = id;
                }
            }
            return match;
        }

        private uint NearbyTravelBlocker(IPlayer me, IWorldCoordinate from, IWorldCoordinate aim)
        {
            uint best = 0;
            float score = float.MaxValue, runnerUp = float.MaxValue;
            foreach (var door in Hud.Game.Actors)
            {
                if (!IsClosedTravelDoor(door, me.WorldId) || !door.IsOnScreen || door.AcdId == failedDoor
                    || door.AcdId == triedDoor || Math.Abs(from.ZDiffTo(door.FloorCoordinate)) > 3f) continue;
                var point = door.FloorCoordinate;
                float distance = from.XYDistanceTo(point);
                if (distance > 45f || !ForwardTravel(point.X - from.X, point.Y - from.Y, aim.X - from.X, aim.Y - from.Y, 1, 0.86f))
                    continue;
                float next = distance + 0.5f * point.XYDistanceTo(aim);
                if (next < score) { runnerUp = score; score = next; best = door.AcdId; }
                else if (next < runnerUp) runnerUp = next;
            }
            return runnerUp - score >= 5 ? best : 0;
        }

        private int TravelPunchBinding(IPlayer me, int dashCode)
        {
            var powers = me.Powers.UsedMonkPowers;
            foreach (var skill in new[] { powers.FistsOfThunder, powers.DeadlyReach, powers.CripplingWave, powers.WayOfTheHundredFists })
            {
                if (skill == null || skill.Key < ActionKey.LeftSkill || skill.Key > ActionKey.Skill4) continue;
                var key = skill.Key;
                string label = key == ActionKey.RightSkill ? ReadNativeLabel(secondaryBinding)
                    : key == ActionKey.LeftSkill ? null : ReadNativeLabel(hotbarLabels[(int)key - (int)ActionKey.Skill1]);
                IntPtr layout = KeyboardHookWorker.ForegroundKeyboardLayout();
                int code = key == ActionKey.LeftSkill ? (int)Keys.LButton :
                    ResolveInputCode(label, c => KeyboardHookWorker.MapCharacter(c, layout));
                if (code != 0 && code != dashCode && code != (int)Keys.LWin && code != (int)Keys.RWin) return code;
            }
            return 0;
        }

        private TravelAim AimedTravelDoor(IPlayer me, IWorldCoordinate from, Point raw, Rectangle client, int dashCode)
        {
            if (!OpenTravelDoors || !RiftFloor(me.SnoArea)
                || Hud.Game.SelectedMonster2 != null || Hud.Inventory.HoveredItem != null
                || !SafeTravelPointer(raw, client)) return null;
            var door = Hud.Game.SelectedActor;
            if (door == null)
            {
                // With no native hover, require an unambiguous, precise screen aim.
                // The eventual interaction still requires an exact native hover.
                int radius = Math.Min(28, PortalAimRadius(client.Width) / 2 + 4);
                foreach (var actor in Hud.Game.Actors)
                {
                    if (!DoorInEngageRange(actor, me, from) ||
                        !(NearPointer(raw, ProjectScreen(actor.ScreenCoordinate, client), radius) ||
                          NearPointer(raw, ProjectTravel(actor.FloorCoordinate, client), radius))) continue;
                    if (door != null) return null;
                    door = actor;
                }
            }
            else if (!DoorInEngageRange(door, me, from)) return null;
            if (door == null) return null;

            float distance = from.XYDistanceTo(door.FloorCoordinate);
            bool breakable = BreakableTravelDoor(door);
            if (distance <= DoorReach(door))
            {
                int code = breakable ? TravelPunchBinding(me, dashCode) : (int)Keys.LButton;
                return code == 0 ? null : new TravelAim
                { Action = breakable ? TravelAction.Punch : TravelAction.Open, Actor = door, Code = code };
            }

            if (TryTravelMap(Hud.Game.CurrentGameTick, me.WorldId))
            {
                var approach = PlanTravelDoor(me, from, door.AcdId, dashCode);
                if (approach != null) return approach;
            }

            // A verified click on an operable door lets Diablo do the short walk.
            // A breakable door still requires an attack path and never uses this fallback.
            return breakable ? null : new TravelAim
            { Action = TravelAction.Open, Actor = door, Code = (int)Keys.LButton, DoorWalk = true };
        }

        private bool DoorInEngageRange(IActor door, IPlayer me, IWorldCoordinate from)
        {
            return IsClosedTravelDoor(door, me.WorldId) && door.AcdId != triedDoor && door.AcdId != failedDoor
                && from.XYDistanceTo(door.FloorCoordinate) <= DoorEngageRange
                && Math.Abs(from.ZDiffTo(door.FloorCoordinate)) <= 2f;
        }

        private float DoorReach(IActor door)
        {
            return (BreakableTravelDoor(door) ? 5.5f : 3.5f) + DoorRadius(door);
        }

        private static TravelAim DoorWalkAim(IActor door, IWorldCoordinate from, IWorldCoordinate approach, bool breakable)
        {
            if (!ValidTravelPoint(approach) || from.XYDistanceTo(approach) > DoorWalkRange) return null;
            return breakable
                ? new TravelAim { Action = TravelAction.Walk, Actor = door, Landing = approach, Code = (int)Keys.LButton, DoorWalk = true }
                : new TravelAim { Action = TravelAction.Open, Actor = door, Code = (int)Keys.LButton, DoorWalk = true };
        }

        private TravelAim PlanTravelDoor(IPlayer me, IWorldCoordinate from, uint acd, int dashCode)
        {
            if (!OpenTravelDoors || acd == 0 || acd == triedDoor || acd == failedDoor || !RiftFloor(me.SnoArea)) return null;
            IActor door = null;
            foreach (var actor in Hud.Game.Actors)
                if (actor != null && actor.AcdId == acd && actor.WorldId == me.WorldId)
                {
                    door = IsClosedTravelDoor(actor, me.WorldId) ? actor : FindTravelBridgeControl(actor, me.WorldId);
                    break;
                }
            if (door == null || door.AcdId == triedDoor || door.AcdId == failedDoor || !door.IsOnScreen || Math.Abs(from.ZDiffTo(door.FloorCoordinate)) > 3f ||
                from.XYDistanceTo(door.FloorCoordinate) > 55f) return null;
            bool breakable = BreakableTravelDoor(door);
            float reach = DoorReach(door);
            if (!breakable && TravelBridgeSwitch(door.SnoActor.Sno))
            {
                // Controls may be absent from MapViewer's obstacle list. Use a short verified approach.
                var center = door.FloorCoordinate;
                float distance = from.XYDistanceTo(center);
                float fraction = distance <= 0.1f ? 1f : Math.Min(1f, (DoorRadius(door) + 2f) / distance);
                var near = center.Offset((from.X - center.X) * fraction, (from.Y - center.Y) * fraction, 0f);
                if (!MapTrue(TravelLine("corridor", from, near, 0.65f), "ok")) return null;
                if (distance <= reach)
                    return new TravelAim { Action = TravelAction.Open, Actor = door, Code = (int)Keys.LButton };
                if (travelDoorHops.ContainsKey(door.AcdId) || from.XYDistanceTo(near) > DashRange) return null;
                if (!doorDashFunded) return DoorWalkAim(door, from, near, false);
                var landing = TravelWaypoint(TravelLine("dash", from, near, 0.65f));
                return ExactTravelLanding(landing, near)
                    ? new TravelAim { Action = TravelAction.Dash, Actor = door, Landing = landing, Code = dashCode } : null;
            }
            var route = travelMap("approach", new object[] { travelEpoch, from.X, from.Y, from.Z, door.AcdId, reach, 0.75f })
                as Dictionary<string, object>;
            if (MapTrue(route, "requiresDoor")) return null;
            string state = TravelValue(route, "state") as string;
            if (breakable && (state == "Ready" || state == "AtApproach") && MapTrue(route, "ok")
                && CanStrikeTravelDoor(door, from))
                return new TravelAim { Action = TravelAction.Dash, Actor = door, Code = dashCode, DoorStrike = true };
            int code = breakable ? TravelPunchBinding(me, dashCode) : (int)Keys.LButton;
            if (code == 0) return null;
            if (state == "AtApproach" && MapTrue(route, "ok") && from.XYDistanceTo(door.FloorCoordinate) <= reach)
                return new TravelAim { Action = breakable ? TravelAction.Punch : TravelAction.Open, Actor = door, Code = code };
            int hops;
            travelDoorHops.TryGetValue(door.AcdId, out hops);
            if (state != "Ready" || hops >= 3) return null;
            var approach = TravelWaypoint(route);
            if (!ValidTravelPoint(approach) || from.XYDistanceTo(approach) < 3f || from.XYDistanceTo(approach) > DashRange
                || approach.XYDistanceTo(door.FloorCoordinate) >= from.XYDistanceTo(door.FloorCoordinate) - 2f
                || !MapTrue(TravelLine("corridor", from, approach, 0.75f), "ok")) return null;
            if (!doorDashFunded) return DoorWalkAim(door, from, approach,
                breakable || approach.XYDistanceTo(door.FloorCoordinate) > reach + 1f);
            return ExactTravelLanding(TravelWaypoint(TravelLine("dash", from, approach, 0.75f)), approach)
                ? new TravelAim { Action = TravelAction.Dash, Landing = approach, Actor = door, Code = dashCode } : null;
        }


        private TravelAim MapTravelAim(IPlayer me, IWorldCoordinate from, IWorldCoordinate target,
            Rectangle client, int dashCode, bool observedBlock, out bool blocked)
        {
            blocked = observedBlock;
            float len = from.XYDistanceTo(target);
            if (len < 3f) return null;
            float ax = (target.X - from.X) / len, ay = (target.Y - from.Y) / len;
            float range = Math.Min(len, DashRange);
            var end = len <= DashRange ? target : from.Offset(ax * range, ay * range, (target.Z - from.Z) * range / len);
            var direct = TravelWaypoint(TravelLine("dash", from, end, 0.8f));
            if (!observedBlock && ExactTravelLanding(direct, end))
            {
                blocked = false;
                return null;
            }
            // Only a confirmed obstruction can interrupt native movement.
            bool confirmedBlock = observedBlock
                || object.Equals(TravelValue(TravelLine("corridor", from, end, 0.45f), "state"), "BlockedCandidate");
            // A wall near the end of a full-length ray can still leave a useful native approach.
            var near = len <= 8f ? end : from.Offset(ax * 8f, ay * 8f, (end.Z - from.Z) * 8f / range);
            blocked = observedBlock || (confirmedBlock && object.Equals(
                TravelValue(TravelLine("corridor", from, near, 0.45f), "state"), "BlockedCandidate"));
            uint door = 0;
            if (OpenTravelDoors && RiftFloor(me.SnoArea))
            {
                door = SegmentDoor(TravelLine("segment", from, end, 0.65f), from);
                if (door == 0 && confirmedBlock && len <= 110f)
                {
                    var route = TravelLine("path", from, target, 0.75f);
                    if (MapTrue(route, "requiresDoor") && TravelValue(route, "doorAcd") is uint routeDoor) door = routeDoor;
                }
                if (door == 0 && observedBlock) door = NearbyTravelBlocker(me, from, target);
                blocked |= door != 0;
                var doorAim = PlanTravelDoor(me, from, door, dashCode);
                if (doorAim != null) return doorAim;
            }
            if (TravelAssistMode == 0 && door == 0) blocked = false;
            if (!confirmedBlock || TravelAssistMode != 2 || door != 0 || !wallAimSteady) return null;
            if (failedSteerFrom != null && from.XYDistanceTo(failedSteerFrom) <= 3f
                && Math.Abs(from.ZDiffTo(failedSteerFrom)) <= 1.5f && NearPointer(lastPlanAim, failedSteerAim, 18)) return null;
            IWorldCoordinate best = null;
            float bestScore = float.MinValue;
            // Buffered endpoints favor the middle of a curve. Narrow clearance is a fallback.
            for (int i = -1; i < LaneAngles.Length; i++)
            {
                float theta = (i < 0 ? 0f : LaneAngles[i]) * (float)(Math.PI / 180.0);
                float x = ax * (float)Math.Cos(theta) - ay * (float)Math.Sin(theta);
                float y = ax * (float)Math.Sin(theta) + ay * (float)Math.Cos(theta);
                var ray = from.Offset(x * range, y * range, end.Z - from.Z);
                var landing = TravelWaypoint(TravelLine("dash", from, ray, 1.75f));
                bool roomy = TravelCandidate(from, landing, ax, ay, range, client);
                if (!roomy)
                    landing = i < 0 ? direct : TravelWaypoint(TravelLine("dash", from, ray, 0.8f));
                if (!TravelCandidate(from, landing, ax, ay, range, client)) continue;
                if ((observedBlock && ExactTravelLanding(landing, end))
                    || !MapTrue(TravelLine("corridor", from, landing, 0.45f), "ok")) continue;
                float dx = landing.X - from.X, dy = landing.Y - from.Y;
                float score = dx * ax + dy * ay - (float)Math.Abs(dx * ay - dy * ax) * 0.25f
                    + (roomy ? 4f : 0f);
                if (score <= bestScore) continue;
                best = landing;
                bestScore = score;
            }
            return best == null ? null : new TravelAim { Action = TravelAction.Dash, Landing = best, Code = dashCode };
        }

        private bool TravelCandidate(IWorldCoordinate from, IWorldCoordinate landing, float ax, float ay, float range, Rectangle client)
        {
            return ValidTravelPoint(landing) && Math.Abs(from.ZDiffTo(landing)) <= 3.5f
                && ForwardTravel(landing.X - from.X, landing.Y - from.Y, ax, ay, Math.Min(7f, range * 0.6f), 0.9f)
                && SafeTravelPointer(ProjectTravel(landing, client), client);
        }

        private void ObserveTravelBlock(IPlayer me, IWorldCoordinate from, IWorldCoordinate aim, Point raw, TravelStatus status, int now)
        {
            if (blockedFrom != null && (!NearPointer(raw, blockedAim, 18) || from.XYDistanceTo(blockedFrom) > 3f
                || Math.Abs(from.ZDiffTo(blockedFrom)) > 1.5f)) blockedFrom = null;
            if (!status.DashDown || !ValidTravelPoint(aim) || from.XYDistanceTo(aim) < 6f)
            {
                watchedFrom = null;
                return;
            }
            if (watchedFrom == null || !NearPointer(raw, watchedAim, 18) || from.XYDistanceTo(watchedFrom) >= 2f
                || Math.Abs(from.ZDiffTo(watchedFrom)) >= 1f)
            {
                watchedFrom = from.Offset(0, 0, 0);
                watchedAim = raw;
                watchedAt = now;
                sawTravelDash = false;
            }
            sawTravelDash |= me.Animation.ToString().IndexOf("dashing", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!sawTravelDash || blockedFrom != null || unchecked(now - watchedAt) < TravelSettleMs) return;
            blockedFrom = from.Offset(0, 0, 0);
            blockedAim = raw;
            lastPlanFrom = null;
            TravelLog("collision press=" + status.Press + " aim=" + raw + " position=" + from.ToStringCompact());
        }

        private void FinishTravelCursor(bool restore)
        {
            var lease = travelCursor;
            travelCursor = null;
            if (lease == null) return;
            try
            {
                if (restore && lease.CursorMovedByUs && Cursor.Position == lease.Staged && Hud.Window != null
                    && Hud.Window.IsForeground && !Hud.Game.IsLoading && Hud.Game.Me != null
                    && Hud.Game.Me.WorldId == lease.World && (Hud.Game.Me.SnoArea == null ? 0u : Hud.Game.Me.SnoArea.Sno) == lease.Area
                    && KeyboardHookWorker.ClientMatches(lease.Window, lease.Client))
                    Cursor.Position = lease.Original;
            }
            finally
            {
                if (releaseTravelCursor != null) releaseTravelCursor(TravelOwner, TravelClaim, ClaimCursor);
            }
        }

        private void PlanTravel(IPlayer me, Snapshot snap, TravelStatus status, Point raw, Rectangle client, bool nativeOnly)
        {
            var from = me.FloorCoordinate;
            int now = NowMs();

            doorDashFunded = status.Funded || (status.DashDown && status.DashBudgeted);
            bool portalIntent = UseAimedLevelPortals && (status.HeldMs >= PortalIntentHoldMs || status.TravelCommitted);
            bool navigation = !nativeOnly && (TravelAssistMode != 0 || OpenTravelDoors);
            var aim = portalIntent || navigation
                ? Hud.Window.CreateScreenCoordinate(raw.X - client.X, raw.Y - client.Y).ToWorldCoordinate() : null;
            var portal = portalIntent ? AimedPortal(me, from, aim, raw, client, status.ArrivalReturnFloor)
                ?? FindPortalRetryTarget(me, from, raw, client, status.ArrivalReturnFloor) : null;
            var position = SampleTravelPosition(from);
            if (portal != null && (portal.AcdId != failedPortal || !NearPointer(raw, failedPortalAim, 18)
                || !TravelPositionNear(position, failedPortalFrom, 3f, 1.5f)))
            {
                if (committedPortal != portal.AcdId)
                {
                    committedPortal = portal.AcdId;
                    committedPortalAim = raw;
                }
                var portalAim = PlanPortalTravel(portal, me, from, snap, doorDashFunded, client);
                if (portalAim != null)
                {
                    planAim = portalAim;
                    ObserveTravelBlock(me, from, aim, raw, status, now);
                    planBlocked = true;
                    lastPlanFrom = null;
                    ReportPortalDecision(status.Press, portal.AcdId, portalAim.Action.ToString());
                    return;
                }
                ReportPortalDecision(status.Press, portal.AcdId,
                    portalClickedActor == portal.AcdId && portalClickAttempts >= PortalMaxClickAttempts
                        ? "click-budget-exhausted" : "portal-out-of-view");
                RememberPortalFailure(portal.AcdId, raw, position);
            }

            if (portal == null && portalIntent) ReportPortalDecision(status.Press, 0, "no-qualified-aim");
            var aimedDoor = status.HeldMs >= ManualTapMaxMs || status.TravelCommitted
                ? AimedTravelDoor(me, from, raw, client, snap.InputCode) : null;
            if (aimedDoor != null)
            {
                planAim = aimedDoor;
                planBlocked = true;
                lastPlanFrom = null;
                return;
            }

            if (!navigation || snap.Channeling)
            {
                planAim = null;
                planBlocked = false;
                lastPlanFrom = watchedFrom = null;
                if (snap.Channeling && OpenTravelDoors && ValidTravelPoint(aim) && TryTravelMap(snap.GameTick, snap.World))
                {
                    float distance = from.XYDistanceTo(aim);
                    if (distance < 1f) return;
                    float fraction = Math.Min(1f, DashRange / distance);
                    var end = from.Offset((aim.X - from.X) * fraction, (aim.Y - from.Y) * fraction, (aim.Z - from.Z) * fraction);
                    uint door = SegmentDoor(TravelLine("segment", from, end, 0.65f), from);
                    planAim = PlanTravelDoor(me, from, door, snap.InputCode);
                    planBlocked = planAim != null;
                }
                return;
            }
            ObserveTravelBlock(me, from, aim, raw, status, now);
            if (lastPlanFrom != null && NearPointer(raw, lastPlanAim, 5) && from.XYDistanceTo(lastPlanFrom) < 2f
                && Math.Abs(from.ZDiffTo(lastPlanFrom)) < 1f && unchecked(now - lastPlanAt) < (planBlocked ? 50 : 90)) return;
            lastPlanAim = raw;
            lastPlanAt = now;
            planBlocked = blockedFrom != null;
            planAim = null;
            if (ValidTravelPoint(aim) && TryTravelMap(snap.GameTick, snap.World))
                planAim = MapTravelAim(me, from, aim, client, snap.InputCode, planBlocked, out planBlocked);
            lastPlanFrom = from.Offset(0, 0, 0);
        }

        private void AdvanceTravelCursor(IPlayer me, Snapshot snap, TravelStatus status, CursorLease lease)
        {
            if (status.Issued == lease.Id)
            {
                if (status.Busy || unchecked(NowMs() - status.ReleasedAt) < 12) return;
                if (lease.Aim.PortalApproach)
                {
                    if (status.Sent)
                    {
                        portalDashUsed = lease.Aim.Actor.AcdId;
                        committedPortal = lease.Aim.Actor.AcdId;
                        committedPortalAim = lease.Original;
                    }
                    else RememberFailedTravelHover(lease);
                }
                else if (lease.Aim.DoorStrike)
                {
                    struckDoor = lease.Aim.Actor.AcdId;
                    TravelLog("door-strike actor=" + struckDoor + " sent=" + status.Sent);
                }
                else if (lease.Aim.Actor != null && lease.Aim.Action != TravelAction.Portal)
                {
                    if (!status.Sent) failedDoor = lease.Aim.Actor.AcdId;
                    else if (lease.Aim.DoorWalk)
                    {
                        BeginTravelWalk(lease);
                        uint door = lease.Aim.Actor.AcdId;
                        int hops;
                        travelDoorHops.TryGetValue(door, out hops);
                        travelDoorHops[door] = hops + 1;
                        if (lease.Aim.Action == TravelAction.Open)
                        {
                            triedDoor = door;
                            doorActedAt = NowMs();
                        }
                    }
                    else if (lease.Aim.Action == TravelAction.Dash)
                    {
                        int hops;
                        travelDoorHops.TryGetValue(lease.Aim.Actor.AcdId, out hops);
                        travelDoorHops[lease.Aim.Actor.AcdId] = hops + 1;
                    }
                    else
                    {
                        triedDoor = lease.Aim.Actor.AcdId;
                        doorActedAt = NowMs();
                        if (lease.Aim.Action == TravelAction.Punch) doorPunches++;
                    }
                }
                if (status.Sent && lease.Aim.Action == TravelAction.Dash && !lease.Aim.DoorStrike)
                {
                    lastTravelOrigin = lease.Origin;
                    lastTravelLanding = lease.Goal;
                    travelLandingPending = true;
                    lastTravelDoor = lease.Aim.Actor == null || lease.Aim.PortalApproach ? 0u : lease.Aim.Actor.AcdId;
                    landingPortal = lease.Aim.PortalApproach ? lease.Aim.Actor.AcdId : 0u;
                    failedSteerAim = lease.Original;
                }
                TravelLog("action-result press=" + lease.Press + " action=" + lease.Aim.Action + " sent=" + status.Sent);
                FinishTravelCursor(lease.Aim.Action != TravelAction.Portal);
                lastPlanFrom = null;
                return;
            }

            bool portalClick = lease.Aim.Action == TravelAction.Portal;
            bool doorInteraction = lease.Aim.Action == TravelAction.Open || lease.Aim.Action == TravelAction.Punch;
            var portal = portalClick || lease.Aim.PortalApproach ? LivePortal(lease.Aim.Actor, me) : null;
            var origin = SampleTravelPosition(me.FloorCoordinate);
            bool moved = !origin.Known || lease.Origin.DistanceTo(origin) > 2.5;
            bool portalInReach = portalClick && PortalClickTargetInView(portal, me, me.FloorCoordinate, lease.Client);
            var pointer = Cursor.Position;
            bool pointerMoved = pointer != lease.Staged;
            bool expired = unchecked(NowMs() - lease.Started) > (portalClick ? PortalProbeMs : doorInteraction ? 320 : 160);
            if (!expired && pointerMoved && portalInReach && SafeTravelPointer(pointer, lease.Client) &&
                (NearPointer(pointer, lease.Staged, PortalAimRadius(lease.Client.Width) / 2 + 2) || CurrentPortalHover(portal)))
            {
                // Let small corrections feed the existing hover probe. Only exact hover can authorize a click.
                lease.Staged = pointer;
                keyboardHook.SetTravelCommand(status.Press, true, null);
                lease.Tick = snap.GameTick;
                lease.CursorMovedByUs = false;
                return;
            }
            bool stalePosition = moved && !portalClick;
            if (expired || pointerMoved || stalePosition || (portalClick && !portalInReach))
            {
                if (pointerMoved && lease.Aim.Actor == null)
                {
                    failedSteerFrom = me.FloorCoordinate;
                    failedSteerAim = pointer;
                }
                else if (!pointerMoved && !stalePosition && (!portalClick || portalInReach))
                    RememberFailedTravelHover(lease);
                keyboardHook.SetTravelCommand(status.Press, true, null);
                TravelLog("stage-cancel press=" + lease.Press + " action=" + lease.Aim.Action + " reason=" +
                    (pointerMoved ? "pointer-moved" : stalePosition ? "position-changed"
                        : portalClick && !portalInReach ? "portal-out-of-reach" : "hover-timeout"));
                FinishTravelCursor(!pointerMoved);
                // A moved pointer needs a fresh aim decision before native Dash can resume.
                // Replanning on the next HUD sample lets a correction keep the same portal.
                bool recheckPortalAim = pointerMoved && (portalClick || lease.Aim.PortalApproach);
                keyboardHook.SetTravelCommand(status.Press, recheckPortalAim || (planBlocked && !pointerMoved && !stalePosition), null);
                lastPlanFrom = null;
                return;
            }
            if (snap.GameTick == lease.Tick || !SafeTravelPointer(lease.Staged, lease.Client)) return;
            bool portalHover = portalInReach && CurrentPortalHover(portal);
            if (portalClick && !portalHover)
            {
                var anchor = ProjectTravel(portal.FloorCoordinate, lease.Client);
                if (!NearPointer(anchor, lease.PortalAnchor, 7))
                {
                    lease.PortalAnchor = anchor;
                    // Reproject the current probe after camera motion. Keep the original scan deadline.
                    var updated = PortalProbe(portal, lease.Client, PortalProbeIndex(portal, lease.PortalProbeStart, lease.Probe));
                    if (updated != pointer && SafeTravelPointer(updated, lease.Client)
                        && (lease.VisitedPortalProbes == null || lease.VisitedPortalProbes.Add(updated)))
                    {
                        keyboardHook.SetTravelCommand(status.Press, true, null);
                        MoveTravelProbe(lease, updated, snap.GameTick);
                        return;
                    }
                }
            }
            var target = lease.Aim.Actor;
            var selected = Hud.Game.SelectedActor;
            var monster = Hud.Game.SelectedMonster2;
            bool item = Hud.Inventory.HoveredItem != null;
            bool ground = (lease.Aim.Action == TravelAction.Dash && !lease.Aim.DoorStrike) || lease.Aim.Action == TravelAction.Walk;
            bool valid = ground
                ? GroundTravelHoverAllowed(lease.Aim.Action == TravelAction.Dash, selected, monster, item, lease.Origin, lease.Goal, lease.World)
                : portalClick ? portalHover
                : SameActor(target, selected) && IsClosedTravelDoor(selected, me.WorldId)
                    && Hud.Game.SelectedMonster2 == null && Hud.Inventory.HoveredItem == null;
            if (ground && target != null)
                valid = lease.Aim.PortalApproach
                    ? portal != null && (valid || (lease.Aim.Action == TravelAction.Dash && PortalHoverMatches(portal, selected, monster, item)))
                    : valid && IsClosedTravelDoor(target, me.WorldId);
            if (valid && lease.Aim.DoorStrike)
                valid = status.Funded && CanStrikeTravelDoor(selected, me.FloorCoordinate);
            if (!valid)
            {
                if (!ground && (!portalClick || portalInReach) && StageTravelProbe(lease, portal, snap.GameTick))
                    return;
                TravelLog("hover-rejected press=" + lease.Press + " action=" + lease.Aim.Action + " probes=" + lease.Probe);
                RememberFailedTravelHover(lease);
                keyboardHook.SetTravelCommand(status.Press, true, null);
                FinishTravelCursor(true);
                keyboardHook.SetTravelCommand(status.Press, planBlocked, null);
                lastPlanFrom = null;
                return;
            }

            if (portalClick)
            {
                if (!status.PortalClickReady || status.DashDown || status.Busy)
                {
                    ReportTravelWait(status.Press, "portal-hover-await-release");
                    return;
                }
                TravelLog("portal-hover press=" + status.Press + " actor=" + portal.AcdId
                    + " probe=" + PortalProbeIndex(portal, lease.PortalProbeStart, lease.Probe)
                    + " ms=" + unchecked(NowMs() - lease.Started) + " cursor=" + lease.Staged);
            }
            lease.Origin = origin;

            keyboardHook.SetTravelCommand(status.Press, true, new TravelCommand
            {
                Id = lease.Id, Press = status.Press, Tick = snap.Tick, Code = lease.Aim.Code, Action = lease.Aim.Action,
                World = snap.World, Area = snap.Area, TargetFloor = portalClick ? RiftFloorId(portal.TargetArea) : 0,
                PortalToTown = portalClick && IsNewTristram(portal.TargetArea), HoverGameTick = snap.GameTick,
                ReadyDoorHover = doorInteraction && DoorInEngageRange(selected, me, me.FloorCoordinate), PortalWalk = lease.Aim.PortalWalk,
                Cursor = lease.Staged, Client = lease.Client, Window = lease.Window
            });
        }


        private static bool GroundTravelHoverAllowed(bool guided, IActor selected, IMonster monster,
            bool item, TravelPosition origin, TravelPosition landing, uint world)
        {
            if (item) return false;
            if (selected == null && monster == null) return true;
            if (!guided) return false;
            if (monster == null) monster = selected as IMonster;
            if (monster == null || !monster.IsAlive || monster.WorldId != world ||
                (selected != null && !SameActor(selected, monster))) return false;

            var occupied = SampleTravelPosition(monster.FloorCoordinate);
            return occupied.Known && landing.Known && origin.Known && occupied.DistanceTo(landing) <= 4f
                && Math.Abs(occupied.Z - landing.Z) <= 2f && occupied.DistanceTo(origin) <= DashRange + 0.5f;
        }

        private static Point DoorProbe(IActor actor, Rectangle client, int probe)
        {
            if (probe == 0) return ProjectScreen(actor.ScreenCoordinate, client);
            var point = probe == 1 && ValidTravelPoint(actor.CollisionCoordinate)
                ? actor.CollisionCoordinate : actor.FloorCoordinate;
            var screen = ProjectTravel(point, client);
            if (probe >= 2) screen.Offset(HoverOffsets[probe - 2]);
            return screen;
        }

        private bool StageTravelProbe(CursorLease lease, IPortal portal, int gameTick)
        {
            int count = portal != null ? PortalProbeCount(portal) : HoverOffsets.Length + 2;
            while (++lease.Probe < count)
            {
                Point next = portal != null ? PortalProbe(portal, lease.Client, PortalProbeIndex(portal, lease.PortalProbeStart, lease.Probe))
                    : DoorProbe(lease.Aim.Actor, lease.Client, lease.Probe);
                if (next == lease.Staged || !SafeTravelPointer(next, lease.Client)
                    || (lease.VisitedPortalProbes != null && !lease.VisitedPortalProbes.Add(next))) continue;
                MoveTravelProbe(lease, next, gameTick);
                TravelLog((portal != null ? "portal-probe" : "door-probe") + " press=" + lease.Press
                    + " actor=" + lease.Aim.Actor.AcdId + " probe=" + lease.Probe + " cursor=" + next);
                return true;
            }
            return false;
        }

        private static void MoveTravelProbe(CursorLease lease, Point point, int gameTick)
        {
            Cursor.Position = point;
            lease.Staged = point;
            lease.Tick = gameTick;
            lease.CursorMovedByUs = true;
        }

        private void RememberFailedTravelHover(CursorLease lease)
        {
            if (lease.Aim.PortalApproach || lease.Aim.Action == TravelAction.Portal)
                RememberPortalFailure(lease.Aim.Actor.AcdId, lease.Original, lease.Origin);
            else if (lease.Aim.DoorStrike) struckDoor = lease.Aim.Actor.AcdId;
            else if (lease.Aim.Actor != null) failedDoor = lease.Aim.Actor.AcdId;
            else
            {
                failedSteerFrom = Hud.Window.CreateWorldCoordinate(lease.Origin.X, lease.Origin.Y, lease.Origin.Z);
                failedSteerAim = lease.Original;
            }
        }

        private void RememberPortalFailure(uint portal, Point aim, TravelPosition from)
        {
            failedPortal = portal;
            if (portalClickedActor == portal) portalRetryPending = false;
            failedPortalAim = aim;
            failedPortalFrom = from;
            committedPortal = 0;
        }

        private void RecordPortalOutcome(IPlayer me, bool loading)
        {
            if (travelCursor != null && travelCursor.Aim.Action == TravelAction.Portal && keyboardHook != null)
            {
                var status = keyboardHook.ReadTravel();
                if (status.Issued == travelCursor.Id && !status.Busy)
                {
                    if (status.Sent)
                    {
                        var portal = (IPortal)travelCursor.Aim.Actor;
                        if (portalClickedActor != portal.AcdId) portalClickAttempts = 0;
                        portalClickedActor = portal.AcdId;
                        portalClickAttempts++;
                        portalClickProbe = PortalProbeIndex(portal, travelCursor.PortalProbeStart, travelCursor.Probe);
                        portalRetryPending = false;
                        portalClickWorld = travelCursor.World;
                        portalClickArea = travelCursor.Area;
                        portalClickPointer = travelCursor.Staged;
                        portalCommittedFromClick = true;
                        portalOutcomeReported = false;
                    }
                    else RememberFailedTravelHover(travelCursor);
                    TravelLog("portal-send actor=" + travelCursor.Aim.Actor.AcdId + " accepted=" + status.Sent
                        + " walk=" + travelCursor.Aim.PortalWalk + " attempt=" + portalClickAttempts);
                    FinishTravelCursor(!status.Sent && !loading);
                }
            }
            if (portalCommittedFromClick && !portalOutcomeReported && (loading || (me != null &&
                (me.WorldId != portalClickWorld || (me.SnoArea != null && me.SnoArea.Sno != portalClickArea)))))
            {
                portalOutcomeReported = true;
                TravelLog("portal-result actor=" + portalClickedActor + " state=" + (loading ? "loading" : "area-changed"));
            }
        }

        private static bool TravelPositionNear(TravelPosition current, TravelPosition goal, float radial, float vertical)
        {
            return current.Known && goal.Known && current.DistanceTo(goal) <= radial && Math.Abs(current.Z - goal.Z) <= vertical;
        }

        private bool TravelFeatureEnabled(TravelAim aim)
        {
            if (aim.Action == TravelAction.Portal || aim.PortalApproach) return UseAimedLevelPortals;
            return aim.Actor != null ? OpenTravelDoors : TravelAssistMode == 2;
        }

        private void BeginTravelWalk(CursorLease lease)
        {
            walkingAim = lease.Aim;
            walkGoal = lease.Goal;
            walkPosition = lease.Origin;
            walkAimPointer = lease.Original;
            walkProgressAt = walkStarted = NowMs();
        }

        private bool TravelWalkOwnsMovement(IPlayer me, IWorldCoordinate from, Point raw, Rectangle client, int now)
        {
            var walk = walkingAim;
            if (walk == null) return false;
            var position = SampleTravelPosition(from);
            uint acd = walk.Actor.AcdId;
            IActor door = null;
            foreach (var actor in Hud.Game.Actors)
                if (actor != null && actor.AcdId == acd && IsClosedTravelDoor(actor, me.WorldId))
                { door = actor; break; }
            bool finished = !OpenTravelDoors || door == null || !NearPointer(raw, walkAimPointer, PortalAimRadius(client.Width))
                || (walk.Action == TravelAction.Walk
                && (from.XYDistanceTo(door.FloorCoordinate) <= DoorReach(door) || TravelPositionNear(position, walkGoal, 2.5f, 2f)));
            if (!finished && (position.DistanceTo(walkPosition) >= 0.8f || Math.Abs(position.Z - walkPosition.Z) >= 0.75f))
            {
                walkProgressAt = now;
                walkPosition = position;
            }
            if (!finished && unchecked(now - walkProgressAt) < WalkProgressMs && unchecked(now - walkStarted) < 6500) return true;
            if (!finished) failedDoor = acd;
            walkingAim = null;
            lastPlanFrom = null;
            return false;
        }

        private void UpdateTravel(Snapshot snap, IPlayer me)
        {
            var hook = keyboardHook;
            if (hook == null) return;
            RecordPortalOutcome(me, false);
            var from = me.FloorCoordinate;
            uint area = me.SnoArea == null ? 0u : me.SnoArea.Sno;
            var client = new Rectangle(Hud.Window.Offset, Hud.Window.Size);
            bool inTown = Hud.Game.IsInTown;
            bool safeTravel = snap.InputCode != (int)Keys.LButton
                && Hud.Window.IsForeground && !Hud.Game.IsPaused && !me.IsDeadSafeCheck
                && !Visible(Hud.Inventory.InventoryMainUiElement) && ValidTravelPoint(from);
            bool configured = TravelAssistMode != 0 || OpenTravelDoors || UseAimedLevelPortals;
            TravelStatus status = hook.ReadTravel();
            bool ownerBusy = safeTravel && !inTown && (status.Press != 0 || status.Consumed) && TravelOwnerBusy();
            bool available = safeTravel && !inTown && configured && !ownerBusy && (status.Press != 0 || status.Consumed);
            if (status.Consumed && travelCursor == null && !status.Busy)
            {
                bool safeSource = safeTravel && !inTown && !ownerBusy
                    && GetTravelPointerMode(Cursor.Position, client, snap.InputCode) != TravelPointerMode.Blocked;
                if (inTown || safeSource || !UseAimedLevelPortals)
                {
                    hook.UpdatePortalCarry(snap, safeSource, UseAimedLevelPortals);
                    status = hook.ReadTravel();
                    if (portalCommittedFromClick && !status.Consumed)
                    {
                        if (travelWorld == snap.World && travelFloor == snap.RiftFloor)
                        {
                            Point pointer = Cursor.Position;
                            portalRetryPending = safeSource && !portalOutcomeReported
                                && portalClickAttempts < PortalMaxClickAttempts
                                && StillAimingAtClickedPortal(me, from, pointer, client, status.ArrivalReturnFloor);
                            if (portalRetryPending)
                            {
                                committedPortal = portalClickedActor;
                                committedPortalAim = pointer;
                                TravelLog("portal-result actor=" + portalClickedActor + " state=retry nextAttempt=" + (portalClickAttempts + 1));
                            }
                            else RememberPortalFailure(portalClickedActor, pointer, SampleTravelPosition(from));
                        }
                        portalCommittedFromClick = false;
                    }
                }
            }
            bool active = available && status.Press != 0 && !status.Consumed;
            if (!active)
            {
                if (inTown)
                {
                    planBlocked = false;
                    planAim = null;
                }
                hook.SetTravelCommand(status.Press,
                    status.Press != 0 && (TravelAssistMode != 0 || OpenTravelDoors || UseAimedLevelPortals) && planBlocked, null);
                if (!status.Busy) FinishTravelCursor(true);
                return;
            }
            if (travelPress != status.Press || travelArea != area || travelWorld != snap.World || travelFloor != snap.RiftFloor)
            {
                if (status.Busy) return;
                FinishTravelCursor(true);
                watchedFrom = blockedFrom = lastPlanFrom = null;
                triedDoor = failedDoor = failedPortal = struckDoor = retriedDoor = 0;
                landingPortal = committedPortal = portalDashUsed = portalClickedActor = 0;
                portalClickAttempts = portalClickProbe = 0;
                portalRetryPending = false;
                portalCommittedFromClick = false;
                haveWallPointer = wallAimSteady = false;
                doorPunches = 0;
                walkingAim = null;
                travelDoorHops.Clear();
                failedSteerFrom = null;
                travelLandingPending = false;
                planBlocked = false;
                planAim = null;
                travelPress = status.Press;
                travelArea = area;
                travelWorld = snap.World;
                travelFloor = snap.RiftFloor;
                travelTick = unchecked(snap.GameTick - 1);
            }
            if (travelTick == snap.GameTick) return;
            travelTick = snap.GameTick;
            if (travelCursor != null)
            {
                if (!TravelFeatureEnabled(travelCursor.Aim))
                {
                    hook.SetTravelCommand(status.Press, true, null);
                    if (!status.Busy) FinishTravelCursor(true);
                    hook.SetTravelCommand(status.Press, status.Busy, null);
                    lastPlanFrom = null;
                    return;
                }
                if (travelCursor.Client != client || !KeyboardHookWorker.ClientMatches(travelCursor.Window, client))
                {
                    hook.SetTravelCommand(status.Press, true, null);
                    if (!status.Busy) FinishTravelCursor(false);
                    haveWallPointer = wallAimSteady = false;
                    hook.SetTravelCommand(status.Press, status.Busy, null);
                    return;
                }
                AdvanceTravelCursor(me, snap, status, travelCursor);
                return;
            }
            var raw = Cursor.Position;
            wallAimSteady = haveWallPointer && NearPointer(raw, previousWallPointer, 5);
            previousWallPointer = raw;
            haveWallPointer = true;
            var pointerMode = GetTravelPointerMode(raw, client, snap.InputCode);
            if (pointerMode == TravelPointerMode.Blocked)
            {
                ReportTravelWait(status.Press, "raw-pointer-blocked");
                hook.SetTravelCommand(status.Press, true, null);
                return;
            }
            bool nativeOnly = pointerMode == TravelPointerMode.Native;

            if (travelLandingPending && status.GeometryReady)
            {
                var current = SampleTravelPosition(from);
                bool arrived = TravelArrived(lastTravelOrigin, lastTravelLanding, current);
                if (!arrived)
                {
                    if (lastTravelDoor != 0) failedDoor = lastTravelDoor;
                    else if (current.DistanceTo(lastTravelOrigin) <= 3f)
                    {
                        if (landingPortal == 0 && NearPointer(raw, failedSteerAim, 18))
                            failedSteerFrom = from.Offset(0, 0, 0);
                    }
                }
                TravelLog("landing press=" + status.Press + " arrived=" + arrived + " door=" + lastTravelDoor
                    + " origin=" + lastTravelOrigin + " current=" + current + " expected=" + lastTravelLanding);
                travelLandingPending = false;
                lastPlanFrom = null;
            }
            if (TravelWalkOwnsMovement(me, from, raw, client, NowMs()))
            {
                ReportTravelWait(status.Press, "door-walk");
                hook.SetTravelCommand(status.Press, true, null);
                return;
            }
            if (triedDoor != 0)
            {
                IActor closed = null;
                foreach (var actor in Hud.Game.Actors)
                    if (actor != null && actor.AcdId == triedDoor && IsClosedTravelDoor(actor, me.WorldId)) { closed = actor; break; }
                if (closed == null)
                {
                    TravelLog("door-result actor=" + triedDoor + " state=open-or-removed");
                    triedDoor = 0;
                    doorPunches = 0;
                    blockedFrom = failedSteerFrom = lastPlanFrom = null;
                }
                else if (doorPunches == 1 && unchecked(NowMs() - doorActedAt) >= TravelSettleMs &&
                    BreakableTravelDoor(closed) && closed.Hitpoints < doorHealthBefore)
                {
                    TravelLog("door-result actor=" + triedDoor + " state=damaged");
                    triedDoor = 0;
                    lastPlanFrom = null;
                }
                else if (!BreakableTravelDoor(closed) && triedDoor != failedDoor && triedDoor != retriedDoor
                    && from.XYDistanceTo(closed.FloorCoordinate) <= DoorReach(closed)
                    && unchecked(NowMs() - doorActedAt) >= DoorOpenRetryMs)
                {
                    TravelLog("door-result actor=" + triedDoor + " state=retry");
                    retriedDoor = triedDoor;
                    triedDoor = 0;
                    lastPlanFrom = null;
                }
            }
            PlanTravel(me, snap, status, raw, client, nativeOnly);
            ReportTravelDecision(status.Press);
            var aim = planAim;
            int now = NowMs();
            if (aim != null && !TravelFeatureEnabled(aim))
            {
                planAim = null;
                planBlocked = false;
                lastPlanFrom = null;
                hook.SetTravelCommand(status.Press, false, null);
                return;
            }
            if (aim == null || status.Press != travelPress)
            {
                hook.SetTravelCommand(status.Press, planBlocked, null);
                ReportTravelWait(status.Press, planBlocked ? "no-safe-landing"
                    : nativeOnly ? "native-outside-assist-region" : null);
                return;
            }
            bool doorInteraction = aim.Action == TravelAction.Open || aim.Action == TravelAction.Punch;
            bool existingDoorHover = doorInteraction && SameActor(aim.Actor, Hud.Game.SelectedActor)
                && Hud.Game.SelectedMonster2 == null && Hud.Inventory.HoveredItem == null && SafeTravelPointer(raw, client);
            bool portalProbe = aim.Action == TravelAction.Portal;
            if (aim.Action == TravelAction.Dash && aim.Actor == null && !wallAimSteady)
            {
                hook.SetTravelCommand(status.Press, planBlocked, null);
                return;
            }
            if (aim.Action == TravelAction.Dash && !status.Funded &&
                (!status.DashBudgeted || (!status.DashDown && status.GeometryReady)))
            {
                hook.SetTravelCommand(status.Press, planBlocked, null);
                ReportTravelWait(status.Press, status.DashBudgeted ? "await-settle" : "under-reserve");
                return;
            }
            int interactionHold = portalProbe || aim.PortalApproach ? PortalIntentHoldMs : ManualTapMaxMs;
            if ((aim.Action != TravelAction.Dash && !status.TravelCommitted && status.HeldMs < interactionHold)
                || KeyboardHookWorker.IsInputDown((int)Keys.LButton))
            {
                hook.SetTravelCommand(status.Press, planBlocked, null);
                return;
            }
            var pos = aim.Landing ?? aim.Actor.FloorCoordinate;
            int probe = 0;
            var staged = ProjectTravel(pos, client);
            var aimedPortal = aim.Action == TravelAction.Portal ? aim.Actor as IPortal : null;
            bool retryPortal = aimedPortal != null && portalRetryPending && portalClickedActor == aimedPortal.AcdId;
            int probeStart = retryPortal ? PortalProbeIndex(aimedPortal, portalClickProbe, 1) : 0;
            bool existingPortalHover = aimedPortal != null && !retryPortal && CurrentPortalHover(aimedPortal) && SafeTravelPointer(raw, client);
            bool existingActionHover = existingPortalHover || existingDoorHover;
            if (aimedPortal != null)
            {
                staged = existingPortalHover ? raw : PortalProbe(aimedPortal, client, probeStart);
                int count = PortalProbeCount(aimedPortal);
                while ((!SafeTravelPointer(staged, client) || (retryPortal && staged == portalClickPointer))
                    && ++probe < count)
                    staged = PortalProbe(aimedPortal, client, PortalProbeIndex(aimedPortal, probeStart, probe));
                if (probe >= count)
                {
                    // The previous confirmed point is still a valid last resort on a thin portal.
                    if (!retryPortal || !SafeTravelPointer(portalClickPointer, client))
                    {
                        RememberPortalFailure(aimedPortal.AcdId, raw, SampleTravelPosition(from));
                        hook.SetTravelCommand(status.Press, false, null);
                        return;
                    }
                    probe = 0;
                    staged = portalClickPointer;
                }
            }
            else if (doorInteraction || aim.DoorStrike)
            {
                staged = existingDoorHover || (aim.DoorStrike && SameActor(aim.Actor, Hud.Game.SelectedActor))
                    ? raw : DoorProbe(aim.Actor, client, probe);
                while (!SafeTravelPointer(staged, client) && ++probe < HoverOffsets.Length + 2)
                    staged = DoorProbe(aim.Actor, client, probe);
            }
            IntPtr window = KeyboardHookWorker.ActiveWindow();
            if (!client.Contains(staged) || !SafeTravelPointer(staged, client) ||
                !KeyboardHookWorker.ClientMatches(window, client) || Cursor.Position != raw)
            {
                hook.SetTravelCommand(status.Press, planBlocked && Cursor.Position == raw, null);
                ReportTravelWait(status.Press, "viewport-or-pointer-moved");
                return;
            }
            if (status.DashDown || status.Busy || !(status.GeometryReady || portalProbe || doorInteraction))
            {
                hook.SetTravelCommand(status.Press, true, null);
                ReportTravelWait(status.Press, status.DashDown || status.Busy ? "await-up" : "await-geometry");
                return;
            }
            if (claimTravelCursor != null && !claimTravelCursor(TravelOwner, TravelClaim, ClaimCursor))
            {
                hook.SetTravelCommand(status.Press, planBlocked, null);
                return;
            }
            hook.SetTravelCommand(status.Press, true, null);
            status = hook.ReadTravel();
            if (status.Press != travelPress || status.DashDown || status.Busy || Cursor.Position != raw)
            {
                if (releaseTravelCursor != null) releaseTravelCursor(TravelOwner, TravelClaim, ClaimCursor);
                if (Cursor.Position != raw) hook.SetTravelCommand(status.Press, false, null);
                return;
            }
            if (aim.Action == TravelAction.Punch) doorHealthBefore = aim.Actor.Hitpoints;
            travelCursor = new CursorLease
            {
                Aim = aim, Client = client, Window = window, Original = raw, Staged = staged, Press = status.Press,
                Origin = SampleTravelPosition(from), Goal = SampleTravelPosition(pos), CursorMovedByUs = staged != raw,
                Tick = existingActionHover ? unchecked(snap.GameTick - 1) : snap.GameTick,
                PortalAnchor = aimedPortal == null ? Point.Empty : ProjectTravel(pos, client),
                VisitedPortalProbes = aimedPortal == null ? null : new HashSet<Point> { staged },
                Started = now, Id = ++travelId, World = snap.World, Area = area, Probe = probe, PortalProbeStart = probeStart
            };
            if (staged != raw) Cursor.Position = staged;
            ReportTravelWait(status.Press, null);
            TravelLog("stage press=" + status.Press + " action=" + aim.Action + " spirit=" + snap.SpiritX100 / 100f
                + " charges=" + snap.Charges + " actor=" + (aim.Actor == null ? 0 : aim.Actor.AcdId)
                + " origin=" + from.ToStringCompact() + " goal=" + pos.ToStringCompact() + " raw=" + raw + " staged=" + staged
                + (aimedPortal == null ? string.Empty : " attempt=" + (aimedPortal.AcdId == portalClickedActor ? portalClickAttempts + 1 : 1)
                    + " probe=" + PortalProbeIndex(aimedPortal, probeStart, probe) + " existingHover=" + existingPortalHover));
            if (existingActionHover) AdvanceTravelCursor(me, snap, status, travelCursor);
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportPortalDecision(int press, uint actor, string reason)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            string state = "press=" + press + " actor=" + actor + " reason=" + reason;
            if (state == lastPortalDecision) return;
            lastPortalDecision = state;
            TravelLog("portal-plan " + state);
#endif
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportTravelWait(int press, string reason)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            if (reason == lastTravelWait) return;
            lastTravelWait = reason;
            if (reason != null) TravelLog("wait press=" + press + " reason=" + reason);
#endif
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportTravelDecision(int press)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            string state = !planBlocked ? "native" : planAim == null ? "paused" : planAim.Action.ToString();
            if (state == lastTravelDecision) return;
            lastTravelDecision = state;
            TravelLog("decision press=" + press + " state=" + state + " epoch=" + travelEpochId);
#endif
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void TravelLog(string message)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            QueueDiagnostic("travel " + message);
#endif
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
            private const int NativeHoldCastBudget = 3, SlowHoldSampleMs = 40;
            private const int RecoveryTapMs = 25, RecoveryObservationMs = 200;
            private const int ManualTapLifetimeMs = 500, ManualTapMinGapMs = 75, ManualRetryGapMs = 25;
            private const uint HighResolutionTimer = 2, TimerAccess = 0x00100002;

            private readonly int maxAge, minimumHeldSpirit, tapHold, manualTapMax;
            private const int NativeHoldPollMs = 16, NativeHoldSnapshotMaxAgeMs = 65;

            private sealed class NativeHold
            {
                public int InputCode, Generation, Sequence, Charges;
                public uint ScanCode;
                public TravelPosition Origin;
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


            private int travelForPress, travelIssued, travelReleasedAt = int.MinValue, travelCharges = -1;
            private int consumedPortalPress, pendingTravelUp;
            private uint pendingTravelScan;
            private TravelRelease travelRelease;
            private bool travelCommitted;
            private bool travelPause, travelResume, travelReserveLocked, travelBusy, travelSent, normalSendBusy;
            private TravelCommand travelCommand;


            private sealed class PortalCarry
            {
                public int Press, InputCode, Started, FromCharges, ProgressAt;
                public uint FromFloor, FromWorld, TargetFloor;
                public bool Released, ReserveLocked, Draining, Walking, ToTown;
                public TravelPosition Position;
            }

            private PortalCarry portalCarry;
            private uint arrivalReturnFloor;
            private int arrivalDrainUntil = int.MinValue;

            private bool PortalDrainGuard(int now)
            {
                return arrivalDrainUntil != int.MinValue && unchecked(arrivalDrainUntil - now) > 0;
            }

            public bool UpdatePortalCarry(Snapshot snap, bool safe, bool enabled)
            {
                lock (sync)
                {
                    var carry = portalCarry;
                    if (carry == null || snap == null) return false;
                    if (!carry.Released || nativeHold != null || travelBusy || normalSendBusy ||
                        pendingTravelUp != 0 || awaitingRelease) return false;

                    int now = NowMs();
                    bool sameSource = snap.World == carry.FromWorld && snap.RiftFloor == carry.FromFloor;
                    bool samePress = carry.Press == pressSequence && physicalDown && capturedPress
                        && pressCode == carry.InputCode && snap.InputCode == carry.InputCode;
                    bool fresh = IsFreshNativeHoldSnapshot(snap, now);
                    bool expired = unchecked(now - carry.Started) >= (carry.Walking ? PortalWalkCarryMs : PortalCarryMs);
                    bool stalled = carry.ProgressAt != 0 && unchecked(now - carry.ProgressAt) >= PortalClickProgressMs;
                    if (!samePress || (carry.ToTown && snap.InNewTristram && fresh) || !enabled || expired
                        || (sameSource && safe && stalled))
                    {
                        portalCarry = null;
                        travelPause = false;
                        travelCommand = null;
                        if (samePress && sameSource && safe && fresh)
                        {
                            consumedPortalPress = 0;
                            ResumeAfterPortal(snap, carry, now);
                            travelPause = true; // Wait for HUD aim before resuming or retrying the portal.
                            signal.Set();
                            TravelWorkerLog("portal-result state=source-yield press=" + pressSequence);
                            return true;
                        }
                        physicalHeld = false;
                        TravelWorkerLog("portal-result state=" + (snap.InNewTristram ? "town-arrived" : "ended")
                            + " press=" + carry.Press);
                        return false;
                    }
                    if (!safe || !fresh || carry.ToTown || sameSource || snap.RiftFloor == 0 ||
                        snap.RiftFloor != carry.TargetFloor) return false;

                    consumedPortalPress = 0;
                    portalCarry = null;
                    ResumeAfterPortal(snap, carry, now);
                    arrivalReturnFloor = carry.FromFloor;
                    travelPause = true; // The next HUD aim authorizes input on this floor.
                    TravelWorkerLog("portal-carry state=resumed press=" + pressSequence + " floor=" + snap.RiftFloor
                        + " reserve=" + travelReserveLocked + " spiritX100=" + snap.SpiritX100);
                    return true;
                }
            }

            private void ResumeAfterPortal(Snapshot snap, PortalCarry carry, int now)
            {
                physicalHeld = true;
                pressSent = true;
                travelCharges = snap.Charges;
                travelReserveLocked = carry.ReserveLocked || (!snap.Channeling && snap.Charges < carry.FromCharges)
                    || HoldBlockReason(snap, now) != null;
                travelResume = !travelReserveLocked;
                travelCommitted = true;
                if (carry.Draining) arrivalDrainUntil = unchecked(now + 320);
                nativeReleaseAt = travelReleasedAt = int.MinValue;
                travelRelease = null;
                travelForPress = pressSequence;
                travelCommand = null;
                BeginRecovery(snap, unchecked(snap.Tick - RecoveryObservationMs), needsGain: false);
            }

            public TravelStatus ReadTravel()
            {
                lock (sync)
                {
                    var snap = getSnapshot();
                    int now = NowMs();
                    return new TravelStatus
                    {
                        Press = physicalHeld ? pressSequence : 0,
                        HeldMs = physicalHeld ? unchecked(now - pressAt) : 0,
                        Issued = travelIssued,
                        ReleasedAt = travelReleasedAt,
                        GeometryReady = TravelGeometryReady(),
                        PortalClickReady = TravelPortalClickReady(snap, now),
                        TravelCommitted = travelCommitted,
                        ArrivalReturnFloor = arrivalReturnFloor,
                        DashDown = nativeHold != null,
                        Busy = travelBusy || pendingTravelUp != 0 || awaitingRelease || normalSendBusy,
                        Funded = physicalHeld && CanFundTravel(snap, now),
                        DashBudgeted = physicalHeld && CanBudgetTravelDash(snap, now),
                        Sent = travelSent,
                        Consumed = consumedPortalPress != 0 && consumedPortalPress == pressSequence
                    };
                }
            }

            private void BeginTravelRelease(Snapshot before)
            {
                travelReleasedAt = NowMs();
                travelRelease = before == null ? null : new TravelRelease(before, travelReleasedAt);
            }

            private bool TravelGeometryReady()
            {
                return travelRelease == null || travelRelease.Ready;
            }

            private bool TravelNativeInputReady(Snapshot snap, int now)
            {
                return TravelGeometryReady() || travelRelease.CanResumeNative(snap, now);
            }

            private bool TravelPortalClickReady(Snapshot snap, int now)
            {
                return TravelGeometryReady() || travelRelease.CanClickPortal(snap, now);
            }

            public void SetTravelCommand(int press, bool pause, TravelCommand command)
            {
                lock (sync)
                {
                    if (!physicalHeld || press != pressSequence) return;
                    bool changed = travelPause != pause || (travelCommand == null && command != null);
                    travelForPress = press;
                    travelPause = pause;
                    travelCommand = command;
                    if (changed) signal.Set();
                }
            }

            private bool TravelPausesHold()
            {
                return travelForPress == pressSequence && travelPause;
            }

            private void ObserveTravelReserve(Snapshot snap)
            {
                if (snap.Channeling || !physicalHeld || (!TravelPausesHold() && !travelResume && !travelBusy)) return;
                bool spent = travelCharges >= 0 && snap.Charges < travelCharges;
                travelCharges = snap.Charges;
                if (travelReserveLocked || (!spent && (!pressSent ||
                    (snap.Charges > 0 && HoldBlockReason(snap, NowMs()) != "spirit-cutoff")))) return;
                travelReserveLocked = true;
                travelResume = false;
                if (nativeHold == null && pressSent && recoveryLowSpiritX100 < 0)
                    BeginRecovery(snap, NowMs(), needsGain: false);
            }

            private bool CanBudgetTravelDash(Snapshot snap, int now)
            {
                return IsFreshNativeHoldSnapshot(snap, now) && (snap.Channeling ||
                    (snap.Charges > 0 && snap.SpiritCost > 0 && !float.IsInfinity(snap.SpiritCost)
                        && snap.SpiritX100 / 100f >= RecoverySpiritFloor(snap, now)));
            }

            private bool CanFundTravel(Snapshot snap, int now)
            {
                if (snap == null) return false;
                if (snap.Channeling) return IsFreshNativeHoldSnapshot(snap, now);
                // A well-funded correction can continue the travel hold after its release settles.
                if (MayResumeTravel(pressSent, travelResume, travelReserveLocked) && HoldBlockReason(snap, now) == null)
                    return true;
                return CanStartRecoveryTap(snap, now);
            }

            private bool ServiceTravelUp()
            {
                int code;
                uint scan;
                lock (sync) { code = pendingTravelUp; scan = pendingTravelScan; }
                if (code == 0) return false;
                if (SendInputPulse(code, scan, false))
                {
                    lock (sync)
                    {
                        pendingTravelUp = 0;
                        if (portalCarry != null && portalCarry.Press == pressSequence)
                        {
                            portalCarry.Released = true;
                            portalCarry.ProgressAt = NowMs();
                            travelSent = true;
                        }
                        BeginTravelRelease(getSnapshot());
                    }
                }
                return true;
            }

            private bool ServiceTravel(IntPtr timer)
            {
                if (ServiceTravelUp()) return true;
                Snapshot snap;
                TravelCommand command;
                bool fundedRecovery = false;
                uint scan;
                lock (sync)
                {
                    if (portalCarry != null && !IsDiabloForeground()) portalCarry = null;
                    if (!physicalHeld || (!TravelPausesHold() && consumedPortalPress != pressSequence)) return false;
                    command = travelCommand;
                    snap = getSnapshot();
                    int now = NowMs();
                    if (consumedPortalPress == pressSequence || command == null || command.Press != pressSequence ||
                        travelIssued == command.Id || awaitingRelease || snap == null ||
                        !(TravelGeometryReady() || (command.Action == TravelAction.Portal && TravelPortalClickReady(snap, now))
                            || (command.ReadyDoorHover &&
                            (command.Action == TravelAction.Punch || command.Action == TravelAction.Open)
                            && TravelNativeInputReady(snap, now))) ||
                        snap.World != command.World || snap.Area != command.Area ||
                        ((command.Action == TravelAction.Portal || command.Action == TravelAction.Open
                            || command.Action == TravelAction.Punch)
                            && command.HoverGameTick != snap.GameTick) ||
                        unchecked(now - command.Tick) > NativeHoldSnapshotMaxAgeMs ||
                        !armed() || !IsDiabloForeground() || DashModifiersHeld() || Cursor.Position != command.Cursor
                        || !ClientMatches(command.Window, command.Client) || IsInputDown((int)Keys.LButton)) return true;
                    if (command.Action == TravelAction.Dash &&
                        (!CanUseBinding(snap, command.Code, now) || !CanFundTravel(snap, now))) return true;
                    if (command.Action == TravelAction.Punch && IsInputDown(command.Code)) return true;
                    fundedRecovery = command.Action == TravelAction.Dash && !snap.Channeling &&
                        (!MayResumeTravel(pressSent, travelResume, travelReserveLocked) || HoldBlockReason(snap, now) != null);
                    travelCharges = snap.Charges;
                    travelIssued = command.Id;
                    travelBusy = true;
                    travelCommand = null;
                    if (command.Action == TravelAction.Portal)
                    {
                        consumedPortalPress = pressSequence;
                        if (snap.RiftFloor != 0 && (command.PortalToTown || (command.TargetFloor != 0 && command.TargetFloor != snap.RiftFloor)))
                            portalCarry = new PortalCarry
                            {
                                Press = pressSequence, InputCode = snap.InputCode, Started = now, FromFloor = snap.RiftFloor,
                                FromWorld = snap.World, TargetFloor = command.TargetFloor,
                                FromCharges = snap.Charges, Walking = command.PortalWalk, ToTown = command.PortalToTown,
                                ProgressAt = now, Position = snap.TravelLocation,
                                ReserveLocked = travelReserveLocked, Draining = snap.SpiritDraining || PortalDrainGuard(now)
                            };
                    }
                    pressSent = true;
                    scan = IsMouseInput(command.Code) ? 0 :
                        MapVirtualKeyEx((uint)command.Code, 4, ForegroundKeyboardLayout());
                }

                bool down = SendInputPulse(command.Code, scan, true);
                bool released = true;
                if (down)
                {
                    // A single funded Dash or generator press. Interact uses the existing short tap width.
                    WaitForPulseWidth(timer, command.Action == TravelAction.Dash ? RecoveryTapMs : tapHold, Stopwatch.GetTimestamp());
                    released = SendInputPulse(command.Code, scan, false) || SendInputPulse(command.Code, scan, false);
                }
                lock (sync)
                {
                    travelBusy = false;
                    travelSent = down && released;
                    if (command.Action == TravelAction.Portal && portalCarry != null && portalCarry.Press == command.Press)
                    {
                        if (travelSent) portalCarry.Released = true;
                        else if (!down) portalCarry = null;
                    }
                    if (!down && command.Action == TravelAction.Portal && consumedPortalPress == command.Press)
                        consumedPortalPress = 0;
                    if (command.Press == pressSequence && command.Action == TravelAction.Dash && down && released)
                    {
                        BeginTravelRelease(snap);
                        travelCommitted = true;
                    }
                    else travelReleasedAt = NowMs();
                    if (!released)
                    {
                        pendingTravelUp = command.Code;
                        pendingTravelScan = scan;
                        travelReserveLocked = true;
                        travelResume = false;
                    }
                    if (physicalHeld && command.Press == pressSequence && command.Action == TravelAction.Dash)
                    {
                        Snapshot latest = getSnapshot();
                        bool spent = !snap.Channeling && latest != null && (latest.Charges < snap.Charges ||
                            HoldBlockReason(latest, travelReleasedAt) == "spirit-cutoff");
                        travelReserveLocked |= spent || fundedRecovery;
                        travelResume = !travelReserveLocked && released;
                        hasPulse = down;
                        lastAt = travelReleasedAt;
                        BeginRecovery(snap, travelReleasedAt, needsGain: down);
                    }
                }
                TravelWorkerLog("send action=" + command.Action + " press=" + command.Press + " accepted=" + down
                    + " released=" + released + " tick=" + snap.GameTick + " spiritX100=" + snap.SpiritX100
                    + " charges=" + snap.Charges + " reserve=" + travelReserveLocked);
                return true;
            }

            [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
            private void TravelWorkerLog(string message)
            {
#if MONKDASH_TRAVEL_DIAGNOSTIC
                report("travel " + message);
#endif
            }

            public static IntPtr ActiveWindow() { return GetForegroundWindow(); }

            public static bool ClientMatches(IntPtr window, Rectangle expected)
            {
                NativeClientRect rect;
                Point origin = Point.Empty;
                return window != IntPtr.Zero && window == GetForegroundWindow() && GetClientRect(window, out rect)
                    && ClientToScreen(window, ref origin) && expected.Location == origin
                    && expected.Width == rect.Right && expected.Height == rect.Bottom;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct NativeClientRect { public int Left, Top, Right, Bottom; }
            [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeClientRect rect);
            [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);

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
                travelRelease = null;
                sessionGeneration++;
                hasPulse = awaitingRelease = false;
                sendingHoldPress = 0;
                deferredTap = false;
            }

            public void ResetHud(bool releaseCapture = false, bool preservePortal = false)
            {
                lock (sync)
                {
                    CancelGestureLocked();
                    // Non-assisted Channeling uses the game's input directly.
                    // 이동 보조를 사용하지 않는 자원 소모 제거 수정탑 상태에서는 기본 입력을 그대로 통과시킵니다.
                    if (releaseCapture) capturedPress = false;
                    if (!preservePortal || releaseCapture) portalCarry = null;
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
                        if (!snap.Channeling && snap.Charges < nativeHold.Charges) nativeHold.ReleaseReason = "charge-spent";
                        else nativeHold.Charges = snap.Charges;
                    }
                    if (nativeHold != null && nativeHold.Generation == sessionGeneration &&
                        nativeHold.Sequence == pressSequence && snap.DashAnimation != 0 &&
                        snap.TravelLocation.Known && nativeHold.Origin.Known &&
                        snap.TravelLocation.DistanceTo(nativeHold.Origin) >= 2)
                        travelCommitted = true;
                    ObserveTravelReserve(snap);
                    if (portalCarry != null && snap.RiftFloor == portalCarry.FromFloor && snap.World == portalCarry.FromWorld)
                    {
                        portalCarry.ReserveLocked |= travelReserveLocked || snap.Charges < portalCarry.FromCharges;
                        portalCarry.Draining |= snap.SpiritDraining;
                        var current = snap.TravelLocation;
                        if (current.Known && !TravelPositionNear(current, portalCarry.Position, 0.8f, 0.75f))
                        {
                            portalCarry.Position = current;
                            portalCarry.ProgressAt = snap.Tick;
                        }
                    }
                    if (physicalHeld && travelRelease != null)
                    {
                        if (!travelRelease.IsFor(snap)) BeginTravelRelease(snap);
                        string evidence = travelRelease.Observe(snap);
                        if (evidence != null)
                            TravelWorkerLog("release-evidence press=" + pressSequence + " state=" + evidence
                                + " elapsedMs=" + unchecked(snap.Tick - travelReleasedAt));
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

            private static int HoldCastBudget(Snapshot snap)
            {
                return NativeHoldCastBudget + (snap.FlyingDragon || snap.SampleGapMs >= SlowHoldSampleMs ? 1 : 0);
            }

            private float NativeHoldCutoff(Snapshot snap, int now)
            {
                float drain = snap.SpiritDraining || PortalDrainGuard(now) ? ShenlongDrainStep : 0f;
                return Math.Max(minimumHeldSpirit, HoldCastBudget(snap) * snap.SpiritCost + HeldSpiritMargin + drain);
            }

            private float RecoverySpiritFloor(Snapshot snap, int now)
            {
                float drain = !snap.RecoveryDrainCleared || snap.SpiritDraining || PortalDrainGuard(now)
                    ? ShenlongDrainStep : 0f;
                return Math.Max(minimumHeldSpirit, snap.SpiritCost + HeldSpiritMargin + drain);
            }

            private string HoldBlockReason(Snapshot snap, int now)
            {
                if (!IsFreshNativeHoldSnapshot(snap, now)) return "stale";
                if (snap.Channeling) return null;
                if (snap.Charges <= 0) return "charges-zero";
                if (float.IsNaN(snap.SpiritCost) || float.IsInfinity(snap.SpiritCost) || snap.SpiritCost <= 0)
                    return "cost-unavailable";
                return snap.SpiritX100 / 100f <= NativeHoldCutoff(snap, now) ? "spirit-cutoff" : null;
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
                if (!snap.Channeling && snap.Charges < hold.Charges) return "charge-spent";
                return HoldBlockReason(snap, now) ?? (TravelPausesHold() ? "travel" : null);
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
                            if (physicalHeld && hold.Sequence == pressSequence)
                            {
                                BeginTravelRelease(releaseSnapshot);
                                travelCommitted |= releaseSnapshot != null && unchecked(releaseSnapshot.Tick - pressAt) >= 90;
                                travelCharges = releaseSnapshot == null ? hold.Charges : releaseSnapshot.Charges;
                                if (hold.ReleaseReason == "spirit-cutoff" || hold.ReleaseReason == "charge-spent")
                                {
                                    travelReserveLocked = true;
                                    travelResume = false;
                                }
                                else if (hold.ReleaseReason == "travel" && !travelReserveLocked)
                                {
                                    travelResume = true;
                                    if (releaseSnapshot != null)
                                        BeginRecovery(releaseSnapshot, nativeReleaseAt, needsGain: false);
                                }
                            }
                            TravelWorkerLog("dash-up reason=" + hold.ReleaseReason + " press=" + hold.Sequence);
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
                if (snap != null && snap.Channeling)
                    return IsFreshNativeHoldSnapshot(snap, now) && TravelNativeInputReady(snap, now);
                // Let a new hold run at full speed when it has room for the first queued cast.
                return MayResumeTravel(pressSent, travelResume, travelReserveLocked)
                    && (!travelResume || TravelNativeInputReady(snap, now))
                    && HoldBlockReason(snap, now) == null
                    && snap.SpiritX100 / 100f > NativeHoldCutoff(snap, now) + snap.SpiritCost;
            }

            private bool CanStartRecoveryTap(Snapshot snap, int now)
            {
                if ((travelResume && !TravelNativeInputReady(snap, now)) ||
                    !IsFreshNativeHoldSnapshot(snap, now) || snap.Channeling || snap.Charges <= 0
                    || float.IsNaN(snap.SpiritCost) || float.IsInfinity(snap.SpiritCost) || snap.SpiritCost <= 0)
                    return false;
                if ((nativeReleaseAt != int.MinValue && unchecked(snap.Tick - nativeReleaseAt) < RecoveryObservationMs)
                    || (hasPulse && unchecked(snap.Tick - lastAt) < RecoveryObservationMs)) return false;
                // Budget one funded tap after the last input settles, even with one native charge left.
                // 충전이 하나 남아 있어도 이전 입력이 반영되고 공력이 충분하면 한 번 시전합니다.
                return snap.SpiritX100 / 100f >= RecoverySpiritFloor(snap, now)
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
                    if (consumedPortalPress != 0 && consumedPortalPress == pressSequence)
                    {
                        if (!gameFocused || !down) portalCarry = null;
                        if (down) return gameFocused;
                        consumedPortalPress = 0;
                        HandlePhysicalKeyLocked(false, false, now, gameFocused, false);
                        pressCode = 0;
                        return gameFocused;
                    }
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
                    travelPause = travelResume = travelReserveLocked = false;
                    travelForPress = travelIssued = 0;
                    travelReleasedAt = int.MinValue;
                    travelRelease = null;
                    travelCommitted = false;
                    portalCarry = null;
                    arrivalReturnFloor = 0;
                    arrivalDrainUntil = int.MinValue;
                    travelCharges = -1;
                    travelCommand = null;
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
                    ServiceTravelUp();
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

                    if (ServiceTravel(timer))
                    {
                        waitMs = NativeHoldPollMs;
                        continue;
                    }

                    Snapshot snap;
                    bool manual;
                    int generation, width, selectedPress, queuedAt;
                    lock (sync)
                    {
                        bool foreground = IsDiabloForeground();
                        if (!foreground || !armed())
                        {
                            if (!foreground) portalCarry = null;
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
                                : physicalHeld && selectedPress == pressSequence && !TravelPausesHold()
                                    && ((continuous = CanStartNativeHold(latest, now)) || CanStartRecoveryTap(latest, now)));
                        if (eligible)
                        {
                            normalSendBusy = true;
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
                        lock (sync) normalSendBusy = false;
                        continue;
                    }

                    if (continuous)
                    {
                        lock (sync)
                        {
                            normalSendBusy = false;
                            travelRelease = null;
                            nativeHold = new NativeHold
                            {
                                InputCode = inputCode, ScanCode = scanCode,
                                Generation = generation, Sequence = selectedPress, Charges = snap.Charges,
                                Origin = snap.TravelLocation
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
                        normalSendBusy = false;
                        if (released && !manual && physicalHeld && selectedPress == pressSequence)
                        {
                            BeginTravelRelease(snap);
                            travelCommitted |= unchecked(travelReleasedAt - pressAt) >= manualTapMax;
                        }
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

