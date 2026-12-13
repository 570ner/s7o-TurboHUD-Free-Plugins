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
            public uint World, Area, PortalArea;
            public int GameTick, SampleGapMs;
            public byte DashAnimation;
            public float X, Y, Z;
            public int Tick;       // HUD가 값을 읽은 시각(NowMs)
            public int Charges;    // 진격타 충전 수
            public float SpiritCost, MaxSpirit, PassiveRegenRate;
            public int StopRegen;
            public bool HasShenlong, SpiritDraining, RecoveryDrainCleared, Channeling, FlyingDragon, InTown, WatchRecoveryWalls;
            public int SpiritX100; // 공력 x100
            public TravelPosition TravelLocation => new TravelPosition(X, Y, Z);
        }
        private Snapshot snapshot;
        private volatile bool protectionArmed;
        private const int DrainObservationMs = 320;
        private const float ShenlongDrainStep = 13f;
        private int lastDrainAt = int.MinValue, passiveRegenAt = int.MinValue;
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

        // Minimum Spirit for continuous native hold, not single recovery Dashes.
        // 연속 진격타 유지 기준이며, 단일 회복 시전에는 적용되지 않습니다.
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

        private bool RecoveryDrainClearedAfterSample(Snapshot previous, float spirit, float maxSpirit,
            int spiritX100, float passiveRate, int stopRegen, bool observedDrain, int gameTick, int now)
        {
            bool valid = maxSpirit > 0f && !float.IsInfinity(maxSpirit) && spirit >= 0f && !float.IsInfinity(spirit);
            bool continuous = previous != null && previous.HasShenlong && previous.MaxSpirit == maxSpirit
                && unchecked(gameTick - previous.GameTick) > 0 && unchecked(gameTick - previous.GameTick) <= 8
                && unchecked(now - previous.Tick) >= 0 && unchecked(now - previous.Tick) <= 65;
            // A missed sample may conceal a full-Spirit activation. Never clear on quiet samples alone.
            if (!valid || stopRegen > 0 || observedDrain || spirit >= maxSpirit - ShenlongDrainStep - 0.5f)
            {
                passiveRegenAt = int.MinValue;
                return valid && spirit == 0f && stopRegen <= 0;
            }
            if (spirit == 0f || (continuous && previous.RecoveryDrainCleared))
            {
                passiveRegenAt = int.MinValue;
                return true;
            }
            // Corroborate passive regeneration with actual small gains, not generator bursts.
            // Shenlong disables passive regeneration while draining.
            if (continuous && passiveRate > 0f && previous.PassiveRegenRate == passiveRate
                && previous.StopRegen == stopRegen && previous.SpiritX100 < (maxSpirit - ShenlongDrainStep - 0.5f) * 100f
                && (lastDrainAt == int.MinValue || unchecked(now - lastDrainAt) > DrainObservationMs))
            {
                float expected = passiveRate * unchecked(gameTick - previous.GameTick) / 60f;
                float gain = (spiritX100 - previous.SpiritX100) / 100f;
                if (gain > 0f && Math.Abs(gain - expected) <= Math.Max(0.06f, expected * 0.25f))
                {
                    if (passiveRegenAt == int.MinValue) passiveRegenAt = previous.Tick;
                    return unchecked(now - passiveRegenAt) >= DrainObservationMs;
                }
            }
            passiveRegenAt = int.MinValue;
            return false;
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
                    : !HasRaimentChargeRefund(me) ? "raiment-four-piece-missing" : "armed";
                protectionArmed = gate == "armed";
                if (!protectionArmed)
                {
                    Volatile.Write(ref snapshot, null);
                    lastDrainAt = passiveRegenAt = int.MinValue;
                    KeyboardHookWorker offHook = keyboardHook;
                    if (offHook != null)
                    {
                        RecordPortalOutcome(me, Hud.Game.IsLoading);
                        offHook.ResetHud(releaseCapture: gate == "channeling-pylon",
                            preservePortal: Hud.Window?.IsForeground == true);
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
                    lastDrainAt = passiveRegenAt = int.MinValue;
                    if (keyboardHook != null) keyboardHook.ResetHud(preservePortal: Hud.Window?.IsForeground == true);
                }
                if (previous != null && previous.GameTick == gameTick) return;
                var dash = me.Powers.UsedMonkPowers.DashingStrike;
                string label;
                ActionKey slot = dash == null ? ActionKey.Unknown : dash.Key;
                int input = DetectDashInput(slot, out label);
                if (input == 0)
                {
                    Volatile.Write(ref snapshot, null);
                    if (keyboardHook != null) keyboardHook.ResetHud(preservePortal: Hud.Window?.IsForeground == true);
                    return;
                }
                int now = NowMs();
                float cost = dash.GetResourceRequirement(25f);
                float spiritAmount = me.Stats.ResourceCurSpirit;
                float maxSpirit = me.Stats.ResourceMaxSpirit;
                int spirit = (int)(spiritAmount * 100f);
                bool hasShenlong = me.GetSetItemCount(ShenlongSet) >= 2;
                if (!hasShenlong || previous?.HasShenlong != hasShenlong)
                    lastDrainAt = passiveRegenAt = int.MinValue;
                if (previous?.HasShenlong != hasShenlong)
                    TravelLog("build raiment-four-piece=True shenlong=" + hasShenlong
                        + " area=" + me.SnoArea?.Code + " doors=" + OpenTravelDoors
                        + " doorArea=" + IsTravelArea(me.SnoArea));
                bool observedDrain = false;
                int stopRegen = -1;
                float passiveRate = 0f;
                if (hasShenlong)
                {
                    try
                    {
                        int resource = me.GetAttributeValueAsInt(Hud.Sno.Attributes.Resource_Type_Primary, 0u, -1);
                        if (resource >= 0)
                            stopRegen = me.GetAttributeValueAsInt(Hud.Sno.Attributes.Resource_Regen_Stop_Regen, (uint)resource, -1);
                    }
                    catch { stopRegen = -1; }
                    // If the native flag is unavailable, only corroborate regeneration outside combat.
                    if (stopRegen <= 0 && (stopRegen == 0 || !me.InCombat)
                        && (me.AnimationState == AcdAnimationState.Idle || me.AnimationState == AcdAnimationState.Running))
                    {
                        float rate = me.Stats.ResourceRegSpirit;
                        if (rate > 0f && !float.IsInfinity(rate)) passiveRate = rate;
                    }
                }
                if (previous != null)
                {
                    int ticks = unchecked(gameTick - previous.GameTick);
                    int drop = previous.SpiritX100 - spirit;
                    // A cost-sized 13-Spirit step alone cannot prove Shenlong drain.
                    bool exactCost = IsExactDebit(drop, cost);
                    bool startedFull = maxSpirit > 0 && previous.SpiritX100 >= (maxSpirit - 0.5f) * 100f;
                    if (hasShenlong && previous.HasShenlong && ticks > 0 && ticks <= 8 && drop > 0
                        && ((!exactCost && drop <= 125 * ticks + 25)
                            || (IsShenlongDrainStep(drop) && (!exactCost || previous.SpiritDraining || startedFull))))
                    {
                        lastDrainAt = now;
                        observedDrain = true;
                    }
                    else if (ticks < 0)
                    {
                        lastDrainAt = passiveRegenAt = int.MinValue;
                        if (keyboardHook != null) keyboardHook.ResetHud(preservePortal: Hud.Window?.IsForeground == true);
                    }
                }
                var flyingDragonTime = me.Powers.GetBuff(Hud.Sno.SnoPowers.FlyingDragon.Sno)?.TimeLeftSeconds;
                var position = me.FloorCoordinate;
                Snapshot snap = new Snapshot
                {
                    World = world,
                    Area = me.SnoArea == null ? 0u : me.SnoArea.Sno,
                    PortalArea = PortalAreaId(me.SnoArea),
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
                    InTown = Hud.Game.IsInTown,
                    Charges = dash.Charges,
                    SpiritCost = cost,
                    MaxSpirit = maxSpirit, PassiveRegenRate = passiveRate, StopRegen = stopRegen,
                    Channeling = channelingPylon,
                    WatchRecoveryWalls = TravelAssistMode != 0 && !Hud.Game.IsInTown && !channelingPylon,
                    HasShenlong = hasShenlong,
                    SpiritDraining = hasShenlong && (stopRegen > 0 || (lastDrainAt != int.MinValue && unchecked(now - lastDrainAt) <= DrainObservationMs)),
                    RecoveryDrainCleared = !hasShenlong || RecoveryDrainClearedAfterSample(previous, spiritAmount, maxSpirit,
                        spirit, passiveRate, stopRegen, observedDrain, gameTick, now),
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
                if (keyboardHook != null) keyboardHook.ResetHud(preservePortal: Hud.Window?.IsForeground == true);
            }
        }


        // 0: off, 1: preserve on obstruction, 2: steer then preserve. 0: 끔, 1: 충전 보호, 2: 경로 보정.
        public int TravelAssistMode { get; set; } = 2;
        public bool OpenTravelDoors { get; set; } = true;
        public bool UseAimedLevelPortals { get; set; } = true;

        private const string TravelOwner = "MonkDashTravel";
        private const int TravelClaim = -7123;
        private static readonly Func<bool> ClaimCursor = () => true;
        private const int TravelSettleMs = 250, RecoveryWallAimTolerancePx = 6;
        private const float DashRange = 49.5f, PortalClickRange = 20f, PortalEngageRange = 65f, DoorWalkRange = 32f;
        private const float PortalBroadAimRange = 48f, PortalCloseAcquireRange = PortalClickRange, PortalReclickRange = 6f;
        private const float PortalRetentionRange = PortalEngageRange + DashRange;
        private const float PortalEliteRange = 30f;
        private const int PortalMotionWindowMs = 350;
        private const float PortalStairElevation = 1.5f;
        private const float DoorEngageRange = 20f;
        private const int DoorOpenRetryMs = 350, DoorHoverMs = 320, PortalIntentHoldMs = 90;
        private const int PortalProbeMs = 520, PortalProbeRestageMs = 45, PortalStableRestageLimit = 2, PortalCarryMs = 2500, PortalWalkCarryMs = 8000;
        private const int PortalClickStartMs = 300, PortalWalkStartMs = 500, PortalClickProgressMs = 450, WalkProgressMs = 1250;
        private const int PortalArrivalSettleMs = 160, PortalProbeRetryMs = 120;
        private const int PortalStationaryMs = 200, PortalRouteFallbackMs = 180, PortalWarmMs = 100;
        // Grace for a temporarily missing actor, not a deadline for an owned portal.
        private const int PortalStageGraceMs = PortalProbeMs + PortalProbeRetryMs + 260;
        private const int PortalActorScanMs = 100;
        private static readonly Point[] PortalRetryHoverOffsets =
        {
            new Point(-8, 0), new Point(8, 0), new Point(0, 10), Point.Empty
        };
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
            private Point? recoveryAim;
            private bool recoveryDebit, recoveryBlockReviewed, paidSpirit, spentCharge;

            public TravelRelease(Snapshot before, int acceptedAt)
            {
                origin = previous = before;
                this.acceptedAt = lastActivityAt = lastPortalDashAt = acceptedAt;
                sawCast = before != null && before.DashAnimation != 0;
            }

            public bool Ready { get; private set; }
            public bool RecoveryPaid(Snapshot snap) => paidSpirit && !spentCharge && snap != null
                && IsFor(snap) && ReferenceEquals(previous, snap);
            public Point? RecoveryBlockAim => Ready && recoveryDebit && !sawMovement && !recoveryBlockReviewed
                && TravelPositionNear(previous.TravelLocation, origin.TravelLocation, 2f, 1f)
                ? recoveryAim : null;
            public TravelPosition RecoveryOrigin => origin.TravelLocation;

            public void WatchRecoveryAim(Point aim) { recoveryAim = aim; }

            public bool NeedsRecoveryWallReview(Snapshot snap, int now)
            {
                return recoveryAim.HasValue && recoveryDebit && !sawMovement && !recoveryBlockReviewed && IsFor(snap)
                    && (RecoveryBlockAim.HasValue || unchecked(now - acceptedAt) < TravelSettleMs * 2);
            }

            public bool ReviewRecoveryBlock()
            {
                if (!RecoveryBlockAim.HasValue) return false;
                recoveryBlockReviewed = true;
                return true;
            }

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
                sawMovement |= position.Known && start.Known && (position.DistanceTo(start) >= 2
                    || (recoveryAim.HasValue && Math.Abs(position.Z - start.Z) >= 1f));
                bool draining = origin.SpiritDraining || previous.SpiritDraining || snap.SpiritDraining;
                bool exactDebit = IsExactDebit(drop, origin.SpiritCost)
                    && (!draining || (drop > 125 * ticks + 50 && !IsShenlongDrainStep(drop)));
                spentCharge |= snap.Charges < previous.Charges || snap.Charges < origin.Charges;
                // A 13-Spirit drop alone is ambiguous. Do not use it to bypass the gain guard.
                paidSpirit |= exactDebit && !IsShenlongDrainStep(drop) && snap.Charges == previous.Charges;
                if (recoveryAim.HasValue && !recoveryDebit)
                    recoveryDebit = snap.Charges < previous.Charges || exactDebit;
                sawCast |= snap.DashAnimation != 0 || debit || recoveryDebit;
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
        private enum PortalSourceYield { None, StalledOutsideRange, InClickRange, DashAvailable }

        private struct PortalLocation
        {
            public uint World, Area;

            public PortalLocation(uint world, uint area)
            {
                World = world;
                Area = area;
            }
        }

        private sealed class TravelCommand
        {
            public int Id, Press, Tick, Code, HoverGameTick;
            public bool ReadyDoorHover, PortalWalk, PortalDirect;
            public TravelPosition PortalGoal;
            public uint World, Area;
            public PortalLocation PortalDestination;
            public TravelAction Action;
            public Point Cursor;
            public Rectangle Client;
            public IntPtr Window;
        }

        private struct TravelStatus
        {
            public int Press, HeldMs, Issued, ReleasedAt;
            public PortalLocation ArrivalReturn;
            public Point? RecoveryBlockAim;
            public TravelPosition RecoveryBlockOrigin;
            public bool DashDown, Busy, Funded, DashBudgeted, Sent, Consumed, GeometryReady, PortalClickReady, TravelCommitted;
        }

        private sealed class TravelAim
        {
            public TravelAction Action;
            public IWorldCoordinate Landing;
            public bool PortalApproach, PortalOwned, PortalWalk, DoorStrike, DoorWalk;
            public bool PortalEscape, PortalDirect;
            public float PortalClearance;
            public IActor Actor;
            public List<Point> PortalHints;
            public int Code;
        }

        private sealed class CursorLease
        {
            public Point Original, Staged, PortalAnchor;
            public Rectangle Client;
            public IntPtr Window;
            public int Press, Tick, Started, Id, Probe, PortalProbeStart, PortalProbeRestagedAt, PortalStableRestages;
            public uint World, Area;
            public TravelAim Aim;
            public TravelPosition Origin, Goal;
            public bool CursorMovedByUs, PortalProbeRestaged;
            public int ApproachReprojects;
            public HashSet<Point> MissedPortalProbes;
        }

        private CursorLease travelCursor, deferredPortalProbe;
        private int travelPress, travelId, travelTick, lastPlanAt;
        private int portalActorScanAt = int.MinValue, portalHintScanAt = int.MinValue, portalApproachScanAt = int.MinValue;
#if MONKDASH_TRAVEL_DIAGNOSTIC
        private readonly HashSet<uint> reportedPortals = new HashSet<uint>();
        private string lastTravelDecision, lastTravelWait, lastPortalDecision;
        private int portalCandidatePress, lastTravelWaitPress, portalSourcePress;
        private int portalSnapshotAt, portalRouteReportAt, portalAccessReportAt, portalScanReportAt;
        private uint portalSnapshotActor, portalRouteReportActor;
        private string portalRouteReportPhase;
        private uint portalSourceActor;
        private readonly Dictionary<uint, string> portalCandidateReasons = new Dictionary<uint, string>();
#endif
        private uint travelArea, travelWorld, travelFloor, triedDoor, failedDoor, failedPortal, struckDoor;
        private uint retriedDoor, punchDoor;
        private TravelPosition failedDoorFrom;
        private Point failedDoorAim;
        private bool doorDashFunded, travelWasConfigured;
        private enum PortalPhase { Evaluate, Route, Hover }

        private sealed class PortalRouteState
        {
            public uint Actor;
            public int Hops, Candidate, Started, WarmAt = int.MinValue;
            public PortalPhase Phase;
            public bool Blocked, Alternate, EscapeTried, Narrow, ClickWalk, DirectTried;
            public IWorldCoordinate Basis, Goal, StagingEntrance;
            public string WaitReason;
            public float ProgressDistance = float.PositiveInfinity;
            public TravelPosition? StallPosition, EscapeGoal;
            public readonly List<TravelPosition> Rejected = new List<TravelPosition>();
            public readonly List<TravelPosition> EscapeVisited = new List<TravelPosition>();
        }

        private PortalRouteState portalRoute;
        private uint landingPortal, committedPortal;
        private int portalClickAttempts, portalSeenAt = int.MinValue;
        private Point portalClickPointer, portalClickAnchor;
        private bool portalRetryPending, portalRetryStalled;
        private Point previousWallPointer;
        private bool haveWallPointer, wallAimSteady, recoveryWallBlock;
        private float doorHealthBefore;
        private int doorPunches, doorActedAt;
        private TravelAim walkingAim;
        private bool portalCommittedFromClick;
        private TravelPosition walkGoal, walkOrigin, walkPosition;
        private Point walkAimPointer;
        private int walkProgressAt, walkStarted;
        private uint portalClickedActor, portalClickWorld, portalClickArea;
        private TravelPosition portalMotionOrigin;
        private float portalMotionX, portalMotionY;
        private int portalMotionAt = int.MinValue;
        private bool portalOutcomeReported;
        private TravelPosition failedPortalFrom, portalClickFrom;
        private int failedPortalAt, failedPortalDelay, failedPortalProbe;
        private readonly Dictionary<uint, int> travelDoorHops = new Dictionary<uint, int>();
        private IWorldCoordinate failedSteerFrom;
        private TravelPosition lastTravelLanding, lastTravelOrigin;
        private bool travelLandingPending;
        private uint lastTravelDoor;
        private Point failedSteerAim;
        private IWorldCoordinate watchedFrom, blockedFrom, mapWallFrom, lastPlanFrom;
        private Point mapWallAim;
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

        private const string RiftFloorPrefix = "X1_LR_Level_";

        private static ISnoArea RiftFloorArea(ISnoArea area)
        {
            for (int i = 0; area != null && i < 4; i++, area = area.HostSnoArea)
            {
                if (area.IsTown) return null;
                if (area.Code != null && area.Code.StartsWith(RiftFloorPrefix, StringComparison.OrdinalIgnoreCase)) return area;
            }
            return null;
        }

        private static int RiftFloorNumber(ISnoArea area)
        {
            var floor = RiftFloorArea(area);
            if (floor == null || floor.Sno == 0) return 0;
            int offset = RiftFloorPrefix.Length;
            string code = floor.Code;
            if (code.Length != offset + 2) return 0;
            int tens = code[offset] - '0', units = code[offset + 1] - '0';
            return tens >= 0 && tens <= 9 && units >= 0 && units <= 9 ? 10 * tens + units : 0;
        }

        private static bool IsTravelArea(ISnoArea area)
        {
            return area != null && !area.IsTown;
        }

        private static uint PortalAreaId(ISnoArea area)
        {
            return (RiftFloorArea(area) ?? area)?.Sno ?? 0u;
        }

        private IEnumerable<IPortal> TravelPortals()
        {
            // Known-ID lookups must still find a target if the dedicated collection drops it.
            foreach (var portal in Hud.Game.Portals ?? Array.Empty<IPortal>())
                if (portal != null) yield return portal;
            foreach (var portal in TravelActorPortals()) yield return portal;
        }

        private IEnumerable<IPortal> TravelActorPortals()
        {
            foreach (var actor in Hud.Game.Actors ?? Array.Empty<IActor>())
                if (actor is IPortal portal) yield return portal;
        }

        private IPortal AimedPortal(IPlayer me, IWorldCoordinate from, IWorldCoordinate aim,
            Point raw, Rectangle client, PortalLocation returnFloor, int diagnosticPress = 0, bool proximityOnly = false,
            float proximityRange = PortalCloseAcquireRange)
        {
            if (!UseAimedLevelPortals || !IsTravelArea(me.SnoArea)) return null;
            proximityOnly |= !client.Contains(raw);

            var selected = Hud.Game.SelectedActor;
            var monster = Hud.Game.SelectedMonster2;
            bool item = Hud.Inventory.HoveredItem != null;
            var hoveredPortal = selected as IPortal;
            bool nativeHover = !proximityOnly && CanTargetPortal(hoveredPortal, me, from, returnFloor)
                && PortalHoverMatches(hoveredPortal, selected, monster, item);
            // An item at the starting cursor only vetoes the distant, cursor-aimed path.
            proximityOnly |= item;
            var portal = SelectAimedPortal(Hud.Game.Portals, me, from, aim, raw, client, returnFloor,
                diagnosticPress, out bool listed, out bool ambiguous, proximityOnly, proximityRange);
            if (portal != null || ambiguous) return portal;
            if (nativeHover)
            {
                ReportPortalSource(diagnosticPress, hoveredPortal.AcdId, "native-hover");
                return hoveredPortal;
            }

            // An unrelated entry in the dedicated list does not rule out a portal in the actor list.
            int now = NowMs();
            int scanInterval = planBlocked ? PortalActorScanMs / 2 : PortalActorScanMs;
            if (listed && committedPortal == 0 && portalActorScanAt != int.MinValue
                && unchecked((uint)(now - portalActorScanAt)) < scanInterval) return null;
            portalActorScanAt = now;
            portal = SelectAimedPortal(TravelActorPortals(), me, from, aim, raw, client, returnFloor,
                diagnosticPress, out _, out ambiguous, proximityOnly, proximityRange);
            if (portal != null) ReportPortalSource(diagnosticPress, portal.AcdId, "actor-list");
            else if (!ambiguous) ReportPortalCandidate(diagnosticPress, null, raw, "no-aimed-actor-portal");
            return portal;
        }

        private IPortal SelectAimedPortal(IEnumerable<IPortal> portals, IPlayer me, IWorldCoordinate from,
            IWorldCoordinate aim, Point raw, Rectangle client, PortalLocation returnFloor, int diagnosticPress,
            out bool listed, out bool ambiguous, bool proximityOnly, float proximityRange)
        {
            IPortal match = null, directional = null, close = null, nativeHover = null;
            listed = ambiguous = false;
            bool directionAmbiguous = false, closeAmbiguous = false;
            var selected = Hud.Game.SelectedActor;
            var monster = Hud.Game.SelectedMonster2;
            var hoveredMonster = monster ?? selected as IMonster;
            bool otherActorHovered = selected != null && !SameActor(selected, hoveredMonster);
            int aimRadius = PortalAimRadius(client.Width);
            var playerScreen = proximityOnly ? Point.Empty : ProjectTravel(from, client);

            foreach (var portal in portals ?? Array.Empty<IPortal>())
            {
                if (portal == null) continue;
                listed = true;
#if MONKDASH_TRAVEL_DIAGNOSTIC
                if (portal.AcdId != 0 && portal.WorldId == me.WorldId &&
                    ValidTravelPoint(portal.FloorCoordinate) && from.XYDistanceTo(portal.FloorCoordinate) <= PortalEngageRange
                    && reportedPortals.Count < 64 && reportedPortals.Add(portal.AcdId))
                {
                    TravelLog("portal-seen actor=" + portal.AcdId + " kind=" + portal.GizmoType
                        + " available=" + portal.ActorAvailable + " clickable=" + portal.IsClickable
                        + " target=" + (portal.TargetArea == null ? "(unknown)" : portal.TargetArea.Code)
                        + " world=" + portal.TargetWorldId + " yards=" + from.XYDistanceTo(portal.FloorCoordinate).ToString("0.0")
                        + " actorSno=" + portal.SnoActor?.Sno + " actorCode=" + portal.SnoActor?.Code
                        + " eligible=" + IsFloorLink(portal, me));
                }
#endif
                if (!CanTargetPortal(portal, me, from, returnFloor))
                {
#if MONKDASH_TRAVEL_DIAGNOSTIC
                    if (diagnosticPress != 0 && portal.WorldId == me.WorldId && ValidTravelPoint(portal.FloorCoordinate)
                        && from.XYDistanceTo(portal.FloorCoordinate) <= PortalEngageRange)
                        ReportPortalCandidate(diagnosticPress, portal, raw, !IsFloorLink(portal, me) ? "link-ineligible"
                            : IsReturnPortal(portal, me, returnFloor) ? "return-link" : "out-of-range");
#endif
                    continue;
                }
                var position = portal.FloorCoordinate;
                if (!proximityOnly && PortalHoverMatches(portal, selected, monster, false)) nativeHover = portal;
                float distance = from.XYDistanceTo(position);
                if (proximityOnly && distance > proximityRange) continue;
                var floorScreen = ProjectTravel(position, client);
                var targetScreen = ProjectTravel(position.Offset(0, 0, 1.25f), client);
                var actorScreen = ProjectScreen(portal.ScreenCoordinate, client);
                bool inViewport = PortalInViewport(client, floorScreen, targetScreen, actorScreen);
                // A unique nearby portal can take over even after a Dash passes its center.
                if (distance <= proximityRange && inViewport)
                {
                    closeAmbiguous |= close != null && !SameActor(close, portal);
                    close = portal;
                }
                if (proximityOnly) continue;
                bool nearIntent = distance <= PortalBroadAimRange && PortalAheadForInteraction(from, aim, position);
                bool pointerMatch = NearPointer(raw, floorScreen, aimRadius)
                    || NearPointer(raw, targetScreen, aimRadius) || NearPointer(raw, actorScreen, aimRadius);
                bool worldLine = PortalOnTravelLine(from, aim, position);
                bool forward = worldLine
                    || PortalOnScreenLine(playerScreen, raw, actorScreen, client, aimRadius)
                    || PortalOnScreenLine(playerScreen, raw, targetScreen, client, aimRadius);
                // Ground unprojection can land on a different level from the visible arch on stairs.
                bool stairsAim = distance <= PortalBroadAimRange && !otherActorHovered
                    && Math.Abs(from.ZDiffTo(position)) >= PortalStairElevation
                    && (PortalOnScreenLine(playerScreen, raw, actorScreen, client, aimRadius, true)
                        || PortalOnScreenLine(playerScreen, raw, targetScreen, client, aimRadius, true)
                        || PortalOnScreenLine(playerScreen, raw, floorScreen, client, aimRadius, true));
                // Extended zoom exposes portals beyond one Dash. Require a visible, intentional target there.
                if (distance > PortalBroadAimRange && (!inViewport || (!pointerMatch && !forward)))
                {
                    ReportPortalCandidate(diagnosticPress, portal, raw, "lookahead-not-aligned");
                    continue;
                }
                // Acquire a uniquely aimed offscreen actor for a verified approach only.
                if (!inViewport && !PortalEligibleForHiddenApproach(distance, worldLine, otherActorHovered))
                {
                    ReportPortalCandidate(diagnosticPress, portal, raw, "offscreen");
                    continue;
                }
                if (otherActorHovered && !(pointerMatch && forward))
                {
                    ReportPortalCandidate(diagnosticPress, portal, raw, "other-gizmo-hover");
                    continue;
                }
                if (pointerMatch)
                {
                    ambiguous |= match != null && !SameActor(match, portal);
                    match = portal;
                }
                else if (nearIntent || forward || stairsAim)
                {
                    directionAmbiguous |= directional != null && !SameActor(directional, portal);
                    directional = portal;
                    if (stairsAim && !nearIntent && !forward)
                        ReportPortalSource(diagnosticPress, portal.AcdId, "stair-screen-aim");
                }
                else if (!SameActor(close, portal))
                    ReportPortalCandidate(diagnosticPress, portal, raw, ValidTravelPoint(aim) ? "off-aim" : "no-world-aim");
            }
            if (close != null && !closeAmbiguous)
            {
                ambiguous = false;
                ReportPortalSource(diagnosticPress, close.AcdId, "close-proximity");
                return close;
            }
            if (nativeHover != null)
            {
                ambiguous = false;
                return nativeHover;
            }
            ambiguous |= match == null && (directionAmbiguous || (directional == null && closeAmbiguous));
            if (ambiguous)
            {
                ReportPortalCandidate(diagnosticPress, null, raw, "ambiguous");
                return null;
            }
            return match ?? directional;
        }

        private static bool PortalHintModel(ISnoActor actor)
        {
            string code = actor?.Code;
            return !string.IsNullOrEmpty(code) && code.StartsWith("g_portal_", StringComparison.OrdinalIgnoreCase)
                && code.IndexOf("townportal", StringComparison.OrdinalIgnoreCase) < 0
                && (code.IndexOf("blue", StringComparison.OrdinalIgnoreCase) >= 0
                    || code.IndexOf("orange", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private TravelAim PlanPortalHint(IPlayer me, IWorldCoordinate from, IWorldCoordinate aim,
            Point raw, Rectangle client, int now)
        {
            if (!IsTravelArea(me.SnoArea) || !SafeTravelPointer(raw, client)
                || Hud.Inventory.HoveredItem != null || Hud.Game.SelectedActor is IPortal
                || (portalHintScanAt != int.MinValue && unchecked((uint)(now - portalHintScanAt)) < PortalStageGraceMs))
                return null;

            portalHintScanAt = now;
            IActor target = null;
            IWorldCoordinate location = null;
            foreach (var actor in Hud.Game.Actors ?? Array.Empty<IActor>())
            {
                if (actor == null || actor is IPortal || actor.AcdId == 0 || actor.WorldId != me.WorldId
                    || actor.IsDisabled || actor.IsOperated || !PortalHintModel(actor.SnoActor)
                    || !PortalHintMatchesAim(from, aim, raw, client, actor.FloorCoordinate, actor.ScreenCoordinate)) continue;
                if (target != null && !SameActor(target, actor)) return null;
                target = actor;
                location = actor.FloorCoordinate;
            }
            if (target == null)
            {
                foreach (var marker in Hud.Game.Markers ?? Array.Empty<IMarker>())
                {
                    if (marker == null || marker.WorldId != me.WorldId || marker.IsUsed || !PortalHintModel(marker.SnoActor)
                        || !PortalHintMatchesAim(from, aim, raw, client, marker.FloorCoordinate, null)) continue;
                    if (location != null && location.XYDistanceTo(marker.FloorCoordinate) > 3f) return null;
                    location = marker.FloorCoordinate;
                }
            }
            if (location == null || !PortalApproachRangeAllowed(from.XYDistanceTo(location), me.WorldId)) return null;

            // A live typed portal already rejected by the normal planner owns that spot.
            foreach (var listed in TravelPortals())
                if (listed.WorldId == me.WorldId && ValidTravelPoint(listed.FloorCoordinate)
                    && (target != null ? SameActor(listed, target) : listed.FloorCoordinate.XYDistanceTo(location) <= 4f))
                    return null;

            var probes = new List<Point>(12);
            AddPortalHintPoints(probes, ProjectScreen(target?.ScreenCoordinate, client), client);
            if (ValidTravelPoint(target?.CollisionCoordinate))
                AddPortalHintPoints(probes, ProjectScreen(target.CollisionCoordinate.ToScreenCoordinate(false, true), client), client);
            AddPortalHintPoints(probes, ProjectScreen(location.ToScreenCoordinate(false, true), client), client);
            AddPortalHintPoints(probes, ProjectTravel(location.Offset(0, 0, 1.25f), client), client);
            return probes.Count == 0 ? null : new TravelAim { Action = TravelAction.Portal, Actor = target,
                Landing = location, PortalHints = probes, Code = (int)Keys.LButton };
        }

        private static bool PortalHintMatchesAim(IWorldCoordinate from, IWorldCoordinate aim, Point raw,
            Rectangle client, IWorldCoordinate point, IScreenCoordinate actorPoint)
        {
            if (!ValidTravelPoint(point) || from.XYDistanceTo(point) > PortalBroadAimRange) return false;
            var floor = ProjectScreen(point.ToScreenCoordinate(false, true), client);
            var screen = ProjectScreen(actorPoint, client);
            int radius = PortalAimRadius(client.Width);
            return (client.Contains(floor) || client.Contains(screen)) &&
                (NearPointer(raw, floor, radius) || NearPointer(raw, screen, radius)
                 || PortalOnTravelLine(from, aim, point) || PortalOnScreenLine(ProjectTravel(from, client), raw, floor, client, radius));
        }

        private void AddPortalHintPoints(List<Point> probes, Point anchor, Rectangle client)
        {
            if (!client.Contains(anchor)) return;
            foreach (int offset in PortalHintOffsets)
            {
                var point = new Point(anchor.X, anchor.Y + offset);
                if (SafeTravelPointer(point, client) && !probes.Contains(point)) probes.Add(point);
            }
        }

        private static readonly int[] PortalHintOffsets = { 0, 24, 56, -18 };

        private IPortal ConfirmPortalHint(TravelAim hint, IPlayer me, PortalLocation returnFloor)
        {
            var selected = Hud.Game.SelectedActor;
            if (selected == null || Hud.Game.SelectedMonster2 != null || Hud.Inventory.HoveredItem != null) return null;
            if (hint.Actor != null && !SameActor(hint.Actor, selected)) return null;
            var portal = selected as IPortal ?? LivePortal(selected, me);
            return CanTargetPortal(portal, me, me.FloorCoordinate, returnFloor) 
                && portal.FloorCoordinate.XYDistanceTo(hint.Landing) <= 5f
                && Math.Abs(portal.FloorCoordinate.ZDiffTo(hint.Landing)) <= 4f ? portal : null;
        }

        private bool AdvancePortalHint(CursorLease lease, IPlayer me, Snapshot snap, TravelStatus status)
        {
            // Candidates only move the cursor. The normal dispatcher requires a live, typed hover.
            var pointer = Cursor.Position;
            bool nativeClick = KeyboardHookWorker.IsInputDown((int)Keys.LButton);
            if (unchecked(NowMs() - lease.Started) > PortalProbeMs || !SafeTravelPointer(pointer, lease.Client)
                || !NearPointer(pointer, lease.Staged, PortalAimRadius(lease.Client.Width) * 2) || nativeClick)
            {
                FinishTravelCursor(!nativeClick);
                lastPlanFrom = null;
                return false;
            }
            if (snap.GameTick == lease.Tick) return false;
            if (pointer == lease.Staged && PortalPointerMatchesHud(pointer, lease.Client))
            {
                var portal = ConfirmPortalHint(lease.Aim, me, status.ArrivalReturn);
                if (portal != null)
                {
                    if (!keyboardHook.BeginPortalMouseHold(lease.Press, lease.Id, lease.Window, lease.Staged,
                        unchecked(lease.Started + PortalProbeMs))) return false;
                    lease.Aim.Actor = portal;
                    lease.Aim.PortalOwned = true;
                    lease.Aim.Landing = portal.FloorCoordinate;
                    lease.Aim.PortalHints = null;
                    lease.Aim.PortalWalk = !PortalReady(portal, me, me.FloorCoordinate)
                        || Math.Abs(me.FloorCoordinate.ZDiffTo(portal.FloorCoordinate)) > 4f;
                    lease.Probe = 0;
                    lease.PortalProbeRestaged = false;
                    lease.PortalAnchor = ProjectTravel(portal.FloorCoordinate, lease.Client);
                    committedPortal = portal.AcdId;

                    portalSeenAt = NowMs();
                    TravelLog("portal-hint-confirmed press=" + lease.Press + " actor=" + portal.AcdId);
                    return true;
                }
            }
            if (pointer != lease.Staged)
            {
                lease.Original = pointer;
                if (!lease.PortalProbeRestaged)
                {
                    MoveTravelProbe(lease, lease.Staged, snap.GameTick);
                    lease.PortalProbeRestaged = true;
                    return false;
                }
            }
            if (++lease.Probe < lease.Aim.PortalHints.Count)
                MoveTravelProbe(lease, lease.Aim.PortalHints[lease.Probe], snap.GameTick);
            else
            {
                FinishTravelCursor(true);
                lastPlanFrom = null;
            }
            return false;
        }

        private IPortal FindPendingPortalStage(IPlayer me, IWorldCoordinate from, PortalLocation returnFloor, int now)
        {
            if (committedPortal == 0) return null;
            foreach (var portal in TravelPortals())
                if (portal.AcdId == committedPortal && CanTargetPortal(portal, me, from, returnFloor, PortalRetentionRange))
                {
                    portalSeenAt = now;
                    return portal;
                }
            var hovered = Hud.Game.SelectedActor as IPortal;
            if (hovered != null && hovered.AcdId == committedPortal && CanTargetPortal(hovered, me, from, returnFloor, PortalRetentionRange))
            {
                portalSeenAt = now;
                return hovered;
            }
            if (!PortalStageIntentIsRecent(now, portalSeenAt)) ClearPortalCommitment();
            return null;
        }

        private static bool PortalEligibleForHiddenApproach(float distance, bool worldLine, bool otherActorHovered)
        {
            return distance <= PortalBroadAimRange && worldLine && !otherActorHovered;
        }

        private static bool PortalStageIntentIsRecent(int now, int intent)
        {
            return intent != int.MinValue && unchecked((uint)(now - intent)) < PortalStageGraceMs;
        }

        private bool TravelStagePointerReady(Point planned, Point current, Rectangle client, bool portalClick,
            bool portalProximity)
        {
            return portalProximity || current == planned || (portalClick && client.Contains(current)
                && SafeTravelPointer(current, client) && NearPointer(planned, current, PortalAimRadius(client.Width) * 2));
        }

        private IPortal FindClickedPortalForRetry(IPlayer me, IWorldCoordinate from, PortalLocation previous)
        {
            if (portalClickedActor == 0) return null;
            foreach (var portal in TravelPortals())
                if (portal.AcdId == portalClickedActor && CanTargetPortal(portal, me, from, previous, PortalRetentionRange)) return portal;
            var hovered = Hud.Game.SelectedActor as IPortal;
            return hovered != null && hovered.AcdId == portalClickedActor && CanTargetPortal(hovered, me, from, previous, PortalRetentionRange) ? hovered : null;
        }

        private bool TryRearmClickedPortal(IPlayer me, IWorldCoordinate from, PortalLocation previous,
            int now, PortalSourceYield sourceYield)
        {
            var portal = FindClickedPortalForRetry(me, from, previous);
            // Temporary actor loss is handled by the ownership lookup, not a retry blacklist.
            if (portalClickedActor == 0) return false;
            var position = SampleTravelPosition(from);
            var goal = SampleTravelPosition(portal?.FloorCoordinate);
            if (portal != null && PortalRecoveryPositionChanged(portalClickFrom, position, goal)
                && PortalBudgetProgress(position, goal))
            {
                ResetPortalRecoveryBudget(portal.AcdId);
                TravelLog("portal-recovery-budget-reset actor=" + portal.AcdId + " press=" + travelPress
                    + " from=" + portalClickFrom + " position=" + position);
            }
            bool dashAvailable = sourceYield == PortalSourceYield.DashAvailable;
            portalRetryPending = !dashAvailable;
            portalRetryStalled = !dashAvailable && (sourceYield != PortalSourceYield.InClickRange || portalClickAttempts >= 2);
            if (dashAvailable && portalRoute?.Actor == portalClickedActor)
                portalRoute.Phase = PortalPhase.Evaluate;
            if (portalRoute?.Actor == portalClickedActor)
                portalRoute.StallPosition = portalRetryStalled ? (TravelPosition?)SampleTravelPosition(from) : null;
            committedPortal = portalClickedActor;
            portalSeenAt = now;
            TravelLog("portal-result actor=" + portalClickedActor + " state=retry outcome=" + sourceYield
                + " nextAttempt=" + (portalClickAttempts + 1) + " route=" + portalRetryStalled);
            return true;
        }

        private bool ExactPortalHoverAt(IPortal portal, Point pointer, Rectangle client)
        {
            return portal != null && SafeTravelPointer(pointer, client)
                && PortalPointerMatchesHud(pointer, client) && CurrentPortalHover(portal);
        }

        private static bool PortalProbeWithinTime(int now, int started)
        {
            return unchecked((uint)(now - started)) < PortalProbeMs;
        }

        private bool CanResumePortalProbe(CursorLease lease, IPlayer me, Snapshot snap,
            TravelStatus status, Rectangle client, int now)
        {
            if (lease == null || lease.Aim.Action != TravelAction.Portal || !(lease.Aim.Actor is IPortal target)
                || status.Press == 0 || status.Press != lease.Press || lease.World != snap.World
                || lease.Area != snap.Area || client != lease.Client
                || committedPortal != target.AcdId || !PortalProbeWithinTime(now, lease.Started))
                return false;

            var portal = LivePortal(target, me);
            return CanTargetPortal(portal, me, me.FloorCoordinate, status.ArrivalReturn);
        }

        private void ClearPortalCommitment()
        {
            if (committedPortal != 0 && failedPortal == committedPortal) failedPortal = 0;
            committedPortal = 0;
            portalSeenAt = int.MinValue;
            portalRoute = null;
            portalRetryPending = portalRetryStalled = false;
            deferredPortalProbe = null;
        }

        private void ResetPortalRecoveryBudget(uint actor)
        {
            if (portalClickedActor == actor) portalClickAttempts = 0;
            if (failedPortal == actor) failedPortal = 0;
        }

        private bool PortalBudgetProgress(TravelPosition current, TravelPosition goal)
        {
            return PortalPositionNear(current, goal, PortalReclickRange) || portalRoute == null
                || current.DistanceTo(goal) + 2f < portalRoute.ProgressDistance;
        }

        private static bool PortalRecoveryPositionChanged(TravelPosition previous, TravelPosition current, TravelPosition goal)
        {
            if (!previous.Known || !current.Known || !goal.Known) return false;
            bool arrived = PortalPositionNear(current, goal, PortalReclickRange)
                && !PortalPositionNear(previous, goal, PortalReclickRange);
            return arrived || (current.DistanceTo(previous) > 3f
                && current.DistanceTo(goal) + 2f < previous.DistanceTo(goal));
        }

        private static bool PortalInteractionPositionChanged(TravelPosition previous, TravelPosition current, TravelPosition goal)
        {
            return PortalRecoveryPositionChanged(previous, current, goal)
                || (previous.Known && PortalPositionNear(current, goal, PortalClickRange)
                    && !TravelPositionNear(current, previous, 3f, 1.5f));
        }

        private static bool PortalPositionNear(TravelPosition current, TravelPosition goal, float radial)
        {
            return current.Known && goal.Known && current.DistanceTo(goal) <= radial;
        }

        private bool IsStalledPortalRetry(IActor portal)
        {
            return portalRetryPending && portalRetryStalled && portal != null && portal.AcdId == portalClickedActor;
        }

        private void FinishPortalApproach(uint actor, TravelPosition goal, bool arrived)
        {
            var route = portalRoute;
            if (route == null || route.Actor != actor) return;
            route.Hops++;
            bool escape = route.EscapeGoal.HasValue && TravelPositionNear(goal, route.EscapeGoal.Value, 2.5f, 2f);
            route.EscapeGoal = null;
            if (arrived)
            {
                // A detour is valid movement, but revisiting the same escape is not recovery progress.
                if (escape)
                {
                    if (route.EscapeVisited.Count >= 8) route.EscapeVisited.RemoveAt(0);
                    route.EscapeVisited.Add(goal);
                }
                else
                {
                    route.EscapeTried = route.DirectTried = false;
                    portalRetryStalled = false;
                    route.StallPosition = null;
                    route.Started = NowMs();
                }
                if (route.Goal != null && TravelPositionNear(goal, SampleTravelPosition(route.Goal), 2.5f, 2f))
                    AdvancePortalRouteGoal(route);
            }
            else
            {
                if (goal.Known)
                {
                    if (route.Rejected.Count >= 12) route.Rejected.RemoveAt(0);
                    route.Rejected.Add(goal);
                }
                route.Blocked = route.Alternate = true;
                route.Started = NowMs();
                route.Basis = route.Goal = route.StagingEntrance = null;
                route.Candidate = 0;
                route.Narrow = route.EscapeTried = false;
            }
            route.Phase = PortalPhase.Route;
            committedPortal = actor;
            portalSeenAt = NowMs();
            TravelLog("portal-route-result actor=" + actor + " arrived=" + arrived + " hop=" + route.Hops
                + " goal=" + goal + " rejected=" + route.Rejected.Count);
        }

        private static void AdvancePortalRouteGoal(PortalRouteState route)
        {
            if (route.StagingEntrance != null && !ReferenceEquals(route.Goal, route.StagingEntrance))
            {
                route.Goal = route.StagingEntrance;
                route.Narrow = false;
                return;
            }
            route.Goal = route.Basis = route.StagingEntrance = null;
            route.Alternate = route.Narrow = false;
            route.Candidate = 0;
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

        private static bool PortalOnScreenLine(Point player, Point pointer, Point portal, Rectangle client, int radius,
            bool stairs = false)
        {
            if (!client.Contains(player) || !client.Contains(pointer) || !client.Contains(portal)) return false;
            double dx = portal.X - player.X, dy = portal.Y - player.Y;
            double ax = pointer.X - player.X, ay = pointer.Y - player.Y;
            double targetLength = Math.Sqrt(dx * dx + dy * dy);
            double aimLength = Math.Sqrt(ax * ax + ay * ay);
            if (targetLength < radius || aimLength < Math.Max(radius, targetLength * (stairs ? 0.45 : 0.62))) return false;
            double along = (dx * ax + dy * ay) / aimLength;
            double lateral = Math.Abs(dx * ay - dy * ax) / aimLength;
            return along >= targetLength * (stairs ? 0.88 : 0.94)
                && lateral <= Math.Max(radius, targetLength * (stairs ? 0.42 : 0.22));
        }

        private static int PortalAimRadius(int width)
        {
            return Math.Max(26, Math.Min(56, width / 48));
        }

        private static bool IsFloorLink(IPortal portal, IPlayer me)
        {
            if (portal == null || !IsTravelArea(me.SnoArea) || portal.WorldId != me.WorldId
                || !portal.ActorAvailable || portal.IsDisabled || portal.IsOperated || portal.AcdId == 0
                || (portal.GizmoType != GizmoType.Portal && portal.GizmoType != GizmoType.DungeonPortal)
                || !ValidTravelPoint(portal.FloorCoordinate))
                return false;

            var actor = portal.SnoActor;
            // Hell Rift can use the red Town Portal model for its authored exit.
            // Its destination must be the next real Rift floor before it can be aimed at.
            if (actor?.Sno == ActorSnoEnum._g_portal_townportal_red)
            {
                int sourceFloor = RiftFloorNumber(me.SnoArea);
                return sourceFloor > 0 && RiftFloorNumber(portal.TargetArea) == sourceFloor + 1;
            }
            string code = actor?.Code;
            if (code != null && code.IndexOf("TownPortal", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            uint targetArea = PortalAreaId(portal.TargetArea);
            return (targetArea != 0 && targetArea != PortalAreaId(me.SnoArea))
                || (portal.TargetWorldId != 0 && portal.TargetWorldId != me.WorldId);
        }

        private static bool IsReturnPortal(IPortal portal, IPlayer me, PortalLocation previous)
        {
            uint targetArea = PortalAreaId(portal.TargetArea);
            // The destination area can lag behind the live world instance after a transition.
            if (previous.Area != 0 && targetArea == previous.Area)
                return true;
            return targetArea == 0 && previous.World != 0 && portal.TargetWorldId == previous.World;
        }

        private static bool CanTargetPortal(IPortal portal, IPlayer me, IWorldCoordinate from, PortalLocation previous,
            float range = PortalEngageRange)
        {
            return IsFloorLink(portal, me) && !IsReturnPortal(portal, me, previous)
                && from.XYDistanceTo(portal.FloorCoordinate) <= range;
        }

        private static bool ArrivedAtPortalDestination(PortalLocation source, PortalLocation target, PortalLocation current)
        {
            if (current.World == source.World && current.Area == source.Area)
                return false;
            if (target.Area != 0 && target.Area != source.Area)
                return current.Area == target.Area;
            return target.World != 0 && target.World != source.World && current.World == target.World;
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
            return IsFloorLink(portal, me) && from.XYDistanceTo(portal.FloorCoordinate) <= PortalClickRange;
        }

        private bool PortalClickTargetInView(IPortal portal, IPlayer me, IWorldCoordinate from, Rectangle client)
        {
            if (!CanTargetPortal(portal, me, from, default(PortalLocation))) return false;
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

        private bool PortalPointerMatchesHud(Point pointer, Rectangle client)
        {
            return Hud.Window.CursorX == pointer.X - client.X && Hud.Window.CursorY == pointer.Y - client.Y;
        }

        private static bool PortalProbeCanRestage(CursorLease lease, int now)
        {
            return !lease.PortalProbeRestaged || unchecked(now - lease.PortalProbeRestagedAt) >= PortalProbeRestageMs;
        }

        private enum PortalProbeStep { Wait, Confirm, Restage, Advance }

        private static PortalProbeStep DisplacedPortalProbeStep(bool fresh, bool sampledProbe, bool exactHover, bool restageReady)
        {
            if (!fresh) return PortalProbeStep.Wait;
            if (sampledProbe) return exactHover ? PortalProbeStep.Confirm : PortalProbeStep.Advance;
            return restageReady ? PortalProbeStep.Restage : PortalProbeStep.Wait;
        }

        private static IWorldCoordinate PortalNearSide(IPortal portal, IWorldCoordinate from)
        {
            var center = portal.FloorCoordinate;
            float distance = from.XYDistanceTo(center);
            if (distance <= 1f) return from;
            float fraction = Math.Min(1f, (PortalRadius(portal) + 3f) / distance);
            return center.Offset((from.X - center.X) * fraction, (from.Y - center.Y) * fraction, 0f);
        }

        private uint PortalRouteBlocker(IWorldCoordinate front, IWorldCoordinate from, bool confirmedFootprint)
        {
            var segment = TravelLine("segment", from, front, 0.65f);
            return SegmentTravelBlocker(segment, from, confirmedFootprint);
        }

        private Point PortalProbe(IPortal portal, Rectangle client, int probe)
        {
            var center = portal.FloorCoordinate;
            int baseCount = PortalBaseProbeCount(portal);
            if (probe >= baseCount)
            {
                // Retry offsets supplement the current model and floor points.
                var anchor = ProjectTravel(center, client);
                if (!portalRetryPending || portalClickedActor != portal.AcdId
                    || !client.Contains(anchor) || !client.Contains(portalClickAnchor))
                    return ProjectScreen(null, client);
                var offset = PortalRetryHoverOffsets[probe - baseCount];
                return new Point(portalClickPointer.X + anchor.X - portalClickAnchor.X + offset.X,
                    portalClickPointer.Y + anchor.Y - portalClickAnchor.Y + offset.Y);
            }
            bool scanBody = PortalUsesBodyProbes(portal);
            if (probe == 0 || (scanBody && probe <= 3))
            {
                var model = PortalModelPoint(portal, client);
                if (probe == 0) return model;
                var basePoint = ProjectTravel(center, client);
                if (client.Contains(model) && client.Contains(basePoint) && basePoint.Y - model.Y >= 24)
                    return new Point(model.X + (basePoint.X - model.X) * probe / 4,
                        model.Y + (basePoint.Y - model.Y) * probe / 4);

                // When the model point is the base, look up the arch at the same XY.
                var lifted = ProjectTravel(center.Offset(0, 0, 1.5f * probe), client);
                if (client.Contains(lifted) && lifted != basePoint) return lifted;
                if (!client.Contains(basePoint)) return model;
                basePoint.Offset(0, -Math.Max(12, Math.Min(36, client.Height / 45)) * probe);
                return basePoint;
            }
            if (scanBody) probe -= 3;
            if (probe == 1) return ValidTravelPoint(portal.CollisionCoordinate)
                ? ProjectTravel(portal.CollisionCoordinate, client) : ProjectScreen(null, client);
            if (probe == 2) return ProjectTravel(center.Offset(0, 0, 1.25f), client);

            var floor = ProjectTravel(center, client);
            if (probe > 3) floor.Offset(PortalProbeOffsets[probe - 4]);
            return floor;
        }

        private static int PortalProbeIndex(IPortal portal, int start, int offset)
        {
            return (start + offset) % PortalProbeCount(portal);
        }

        private Point PortalModelPoint(IPortal portal, Rectangle client)
        {
            var screen = ProjectScreen(portal.ScreenCoordinate, client);
            if (client.Contains(screen)) return screen;
            foreach (var actor in Hud.Game.Actors)
                if (SameActor(portal, actor)) return ProjectScreen(actor.ScreenCoordinate, client);
            return screen;
        }

        private static bool PortalUsesBodyProbes(IPortal portal)
        {
            var code = portal.SnoActor?.Code;
            return code != null && (code.IndexOf("ArchTall", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("PandemoniumPortal", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static int PortalBaseProbeCount(IPortal portal)
        {
            return 4 + PortalProbeOffsets.Length + (PortalUsesBodyProbes(portal) ? 3 : 0);
        }

        private static int PortalProbeCount(IPortal portal)
        {
            return PortalBaseProbeCount(portal) + PortalRetryHoverOffsets.Length;
        }

        private TravelAim PlanPortalTravel(IPortal portal, IPlayer me, IWorldCoordinate from,
            Snapshot snap, bool funded, bool budgeted, bool geometryReady, Rectangle client)
        {
            if (portalRoute == null || portalRoute.Actor != portal.AcdId)
                portalRoute = new PortalRouteState { Actor = portal.AcdId };
            var route = portalRoute;
            var center = portal.FloorCoordinate;
            float distance = from.XYDistanceTo(center);
            bool inView = PortalClickTargetInView(portal, me, from, client);
            bool near = distance <= PortalClickRange;
            // Keep the selected interaction while waiting for key-up, cursor ownership or a HUD sample.
            if (route.Phase == PortalPhase.Hover)
            {
                if (inView) return PortalClickAim(portal, route.ClickWalk);
                route.Phase = PortalPhase.Evaluate;
            }
            var position = SampleTravelPosition(from);
            var goal = SampleTravelPosition(center);
            if (distance + 8f < route.ProgressDistance)
            {
                if (!float.IsPositiveInfinity(route.ProgressDistance)) ResetPortalRecoveryBudget(portal.AcdId);
                route.ProgressDistance = distance;
                route.Rejected.Clear();
                route.EscapeVisited.Clear();
                route.Hops = 0;
                route.Started = NowMs();
            }
            if (route.StallPosition.HasValue && PortalInteractionPositionChanged(route.StallPosition.Value, position, goal))
            {
                if (PortalRecoveryPositionChanged(route.StallPosition.Value, position, goal) && PortalBudgetProgress(position, goal))
                    ResetPortalRecoveryBudget(portal.AcdId);
                route.StallPosition = null;
                portalRetryStalled = false;
            }
            if (failedPortal == portal.AcdId && PortalInteractionPositionChanged(failedPortalFrom, position, goal))
                failedPortal = 0;
            bool stalled = IsStalledPortalRetry(portal);
            bool hoverFailed = failedPortal == portal.AcdId;
            bool freshHover = inView && ExactPortalHoverAt(portal, Cursor.Position, client);
            bool close = distance <= PortalReclickRange;
            bool shortStep = distance < PortalRadius(portal) + 7f;
            // Click at the entrance, or when Spirit cannot fund another Dash. Settlement is not a resource shortage.
            if (inView && !stalled && (close || shortStep || !budgeted) && (!hoverFailed || !geometryReady)
                && (route.StagingEntrance == null || close || freshHover))
                return PortalClickAim(portal, !close);
            if (freshHover && (close || shortStep || !budgeted) && (hoverFailed || Cursor.Position != portalClickPointer))
                return PortalClickAim(portal, stalled || !close);

            bool mapped = TryTravelMap(snap.GameTick, portal.WorldId);
            var front = PortalNearSide(portal, from);
            if (mapped) front = PortalFloor(front) ?? PortalFloor(front.Offset(0, 0, from.Z - front.Z)) ?? front;
            var access = mapped ? PortalAccess(portal, from) : null;
            bool blocked = Equals(TravelValue(access, "state"), "BlockedCandidate");
            bool clear = MapTrue(access, "ok");
            route.Blocked |= blocked;
            if (blocked) ReportPortalRoute(portal, from, front, access, "access-blocked");
            if (route.Phase != PortalPhase.Route)
            {
                route.Phase = PortalPhase.Route;
                route.Started = NowMs();
            }
            int routeAge = unchecked(NowMs() - route.Started);
            route.WaitReason = "route-await-geometry";
            if (route.Hops >= 12 || routeAge >= PortalCarryMs)
                return CyclePortalRecovery(portal, from, inView, "route-budget");

            if (budgeted && (!geometryReady || !funded))
            {
                if (mapped) WarmPortalRoute(portal, from, route);
                // Normally the previous Dash settles in a few samples. Do not turn that into walking.
                if (routeAge < TravelSettleMs || !geometryReady && !inView) return null;
                if (inView && !stalled && !hoverFailed) return PortalClickAim(portal, true);
            }
            if (!geometryReady)
            {
                if (mapped) WarmPortalRoute(portal, from, route);
                return inView && !stalled && !hoverFailed ? PortalClickAim(portal, true) : null;
            }

            if (funded && !route.Alternate && !stalled && !hoverFailed && !close && !blocked)
            {
                var direct = PortalDirectAim(portal, from, snap, client, route, mapped, true);
                if (direct != null)
                {
                    if (mapped) WarmPortalRoute(portal, from, route);
                    return direct;
                }
            }
            // A known obstruction uses the existing verified routes. Unknown geometry is not a wall.
            if (!mapped)
                return inView ? PortalClickAim(portal, !close) : null;
            bool nativeFallback = inView && !stalled && !hoverFailed && routeAge >= PortalRouteFallbackMs;
            if (!budgeted && inView && !stalled && !hoverFailed)
                return PortalClickAim(portal, !close);

            if (!route.Alternate)
            {
                var result = RequestPortalApproach(portal, from, route);
                string state = TravelValue(result, "state") as string;
                route.WaitReason = "route-" + (state ?? "unavailable");
                ReportPortalRoute(portal, from, front, result, route.WaitReason);
                if (state == "Pending") return nativeFallback ? PortalClickAim(portal, !close) : null;
                if (state == "AtApproach" && MapTrue(result, "ok") && inView && !stalled && !hoverFailed)
                    return PortalClickAim(portal, false);
                if (MapTrue(result, "requiresDoor") && TravelValue(result, "doorAcd") is uint approachDoor)
                {
                    var doorAim = PlanTravelDoor(me, from, approachDoor, snap.InputCode);
                    if (doorAim != null) return doorAim;
                }
                else
                {
                    var move = PortalMoveAim(portal, from, TravelWaypoint(result), snap, funded, client, route);
                    if (move != null) return move;
                }
                if (!route.EscapeTried && (state == "NativeRecovery" || Equals(TravelValue(result, "reason"), "NoConnectedStart")))
                {
                    route.Blocked = route.EscapeTried = true;
                    var escape = PortalEscapeAim(portal, from, snap, funded, client, route);
                    if (escape != null) return escape;
                }
                if (nativeFallback) return PortalClickAim(portal, !close);
                if (!route.Narrow && (state == "NoRoute" || state == "NativeRecovery"))
                {
                    route.Narrow = true;
                    return null;
                }
                route.Alternate = true;
                route.Narrow = false;
                route.Basis = PortalNearSide(portal, from);
            }

            // Keep a stable destination until the asynchronous path query resolves.
            if (route.Goal == null)
            {
                route.Basis = route.Basis ?? PortalNearSide(portal, from);
                route.Goal = NextPortalEntrance(portal, from, route);
                route.Narrow = false;
            }
            if (route.Goal != null)
            {
                if (TravelPositionNear(SampleTravelPosition(from), SampleTravelPosition(route.Goal), 2.5f, 2f))
                {
                    AdvancePortalRouteGoal(route);
                    if (route.Goal == null && inView && near && clear) return PortalClickAim(portal, false);
                    return null;
                }
                var move = PortalMoveAim(portal, from, route.Goal, snap, funded, client, route);
                if (move != null) return move;
                var result = TravelLine("path", from, route.Goal, route.Narrow ? 0.35f : 0.75f);
                string state = TravelValue(result, "state") as string;
                route.WaitReason = "route-alternate-" + (state ?? "unavailable");
                ReportPortalRoute(portal, from, route.Goal, result, route.WaitReason);
                if (state == "Pending") return nativeFallback ? PortalClickAim(portal, !close) : null;
                if (MapTrue(result, "requiresDoor") && TravelValue(result, "doorAcd") is uint pathDoor)
                {
                    var doorAim = PlanTravelDoor(me, from, pathDoor, snap.InputCode);
                    if (doorAim != null) return doorAim;
                    if (OpenTravelDoors && pathDoor != 0 && pathDoor != failedDoor && pathDoor != triedDoor) return null;
                }
                else
                {
                    move = PortalMoveAim(portal, from, TravelWaypoint(result), snap, funded, client, route);
                    if (move != null) return move;
                }
                if (!route.Narrow && (state == "NoRoute" || state == "NativeRecovery"))
                {
                    route.Narrow = true;
                    return null;
                }
                route.Goal = route.StagingEntrance = null;
                return nativeFallback ? PortalClickAim(portal, !close) : null;
            }

            if (route.Candidate < 24) return nativeFallback ? PortalClickAim(portal, !close) : null;
            uint door = blocked ? PortalRouteBlocker(front, from, stalled) : 0u;
            if (door != 0)
            {
                var doorAim = PlanTravelDoor(me, from, door, snap.InputCode);
                if (doorAim != null) return doorAim;
            }
            route.Blocked |= stalled;
            if (!route.EscapeTried)
            {
                route.EscapeTried = true;
                var escape = PortalEscapeAim(portal, from, snap, funded, client, route);
                if (escape != null) return escape;
            }
            return CyclePortalRecovery(portal, from, inView, "route-no-verified-step");
        }

        private Dictionary<string, object> RequestPortalApproach(IPortal portal, IWorldCoordinate from, PortalRouteState route)
        {
            float width = route.Narrow ? 0.35f : 0.75f;
            var result = travelMap("approach", new object[] { travelEpoch, from.X, from.Y, from.Z,
                portal.AcdId, Math.Max(PortalReclickRange, PortalRadius(portal) + 3f), width }) as Dictionary<string, object>;
            if (!Equals(TravelValue(result, "reason"), "ApproachActorUnknown")) return result;
            var front = PortalNearSide(portal, from);
            front = PortalFloor(front) ?? PortalFloor(front.Offset(0, 0, from.Z - front.Z));
            return ValidTravelPoint(front) ? TravelLine("path", from, front, width) : result;
        }

        private void WarmPortalRoute(IPortal portal, IWorldCoordinate from, PortalRouteState route)
        {
            int now = NowMs();
            if (route == null || route.Alternate || route.Actor != portal.AcdId
                || (route.WarmAt != int.MinValue && unchecked(now - route.WarmAt) < PortalWarmMs)) return;
            route.WarmAt = now;
            RequestPortalApproach(portal, from, route);
        }

        private TravelAim PortalClickAim(IPortal portal, bool walk)
        {
            portalRoute.Phase = PortalPhase.Hover;
            portalRoute.ClickWalk = walk;
            portalRoute.Goal = portalRoute.Basis = portalRoute.StagingEntrance = null;
            portalRoute.Alternate = portalRoute.Narrow = false;
            portalRoute.Candidate = 0;
            portalRoute.WaitReason = null;
            return new TravelAim { Action = TravelAction.Portal, Actor = portal, Code = (int)Keys.LButton, PortalWalk = walk };
        }

        private TravelAim CyclePortalRecovery(IPortal portal, IWorldCoordinate from, bool inView, string reason)
        {
            var route = portalRoute;
            // The action budget is exhausted, not the portal. Try native interaction, or refresh the route.
            route.Hops = route.Candidate = 0;
            route.Goal = route.Basis = route.StagingEntrance = null;
            route.Alternate = route.Narrow = route.EscapeTried = false;
            route.EscapeGoal = null;
            route.Phase = PortalPhase.Evaluate;
            route.WaitReason = reason;
            TravelLog("portal-recovery-cycle actor=" + portal.AcdId + " reason=" + reason
                + " nativeFallback=" + inView + " position=" + SampleTravelPosition(from));
            if (inView) return PortalClickAim(portal, true);
            SchedulePortalRetry(portal.AcdId, SampleTravelPosition(from),
                failedPortal == portal.AcdId ? failedPortalProbe : 0, PortalProbeRetryMs, NowMs());
            return null;
        }

        private Dictionary<string, object> PortalAccess(IPortal portal, IWorldCoordinate from)
        {
            var center = portal.FloorCoordinate;
            float distance = from.XYDistanceTo(center);
            float fraction = distance < 0.1f ? 1f : Math.Min(1f, (PortalRadius(portal) + 1f) / distance);
            var edge = center.Offset((from.X - center.X) * fraction, (from.Y - center.Y) * fraction, 0);
            edge = PortalFloor(edge) ?? PortalFloor(edge.Offset(0, 0, from.Z - edge.Z)) ?? edge;
            var result = TravelLine("corridor", from, edge, 0.75f);
            if (Equals(TravelValue(result, "state"), "BlockedCandidate"))
            {
                var tight = TravelLine("corridor", from, edge, 0.35f);
                if (MapTrue(tight, "ok")) return tight;
            }
            return result;
        }

        private static bool RejectedPortalStep(PortalRouteState route, IWorldCoordinate point)
        {
            var position = SampleTravelPosition(point);
            foreach (var rejected in route.Rejected)
                if (TravelPositionNear(position, rejected, 2.5f, 2f)) return true;
            return false;
        }

        private IWorldCoordinate PortalFloor(IWorldCoordinate point)
        {
            if (!ValidTravelPoint(point)) return null;
            var height = travelMap("height", new object[] { travelEpoch, point.X, point.Y, point.Z }) as Dictionary<string, object>;
            if (!MapTrue(height, "ok") || !(TravelValue(height, "height") is float z)
                || Math.Abs(z - point.Z) > 4f) return null;
            return point.Offset(0, 0, z - point.Z);
        }

        private static bool PortalStepInRange(IPortal portal, IWorldCoordinate from, IWorldCoordinate step)
        {
            float distance = step.XYDistanceTo(portal.FloorCoordinate);
            return distance <= PortalEngageRange || (distance <= PortalRetentionRange
                && distance < from.XYDistanceTo(portal.FloorCoordinate));
        }

        private TravelAim PortalDirectAim(IPortal portal, IWorldCoordinate from, Snapshot snap,
            Rectangle client, PortalRouteState route, bool mapped, bool allowUnknown)
        {
            var front = PortalNearSide(portal, from);
            float length = from.XYDistanceTo(front);
            if (length < 4f) return null;
            float scale = Math.Min(1f, DashRange / length);
            for (int part = 4; part >= 1; part--)
            {
                float fraction = scale * part / 4f;
                var point = from.Offset((front.X - from.X) * fraction, (front.Y - from.Y) * fraction,
                    (front.Z - from.Z) * fraction);
                if (!ValidTravelPoint(point)) continue;
                if (mapped) point = PortalFloor(point) ?? point;
                if (from.XYDistanceTo(point) < 4f) break;
                if (!SafeTravelPointer(ProjectTravel(point, client), client) || RejectedPortalStep(route, point)) continue;
                if (mapped)
                {
                    var verified = PortalMoveAim(portal, from, point, snap, true, client, route);
                    if (verified?.Action == TravelAction.Dash) return verified;
                    if (!allowUnknown || route.DirectTried || route.Blocked) return null;
                }
                if (!allowUnknown || route.DirectTried || route.Blocked
                    || !PortalDirectAllowed(portal, from, point, mapped)) return null;
                return new TravelAim { Action = TravelAction.Dash, Actor = portal, Landing = point,
                    Code = snap.InputCode, PortalApproach = true, PortalDirect = true, PortalClearance = 0.75f };
            }
            return null;
        }

        private bool PortalDirectAllowed(IPortal portal, IWorldCoordinate from, IWorldCoordinate point, bool mapped)
        {
            if (!ValidTravelPoint(point) || !ValidTravelPoint(from) || portal == null
                || Math.Abs(from.ZDiffTo(point)) > 2.5f
                || Math.Abs(from.ZDiffTo(portal.FloorCoordinate)) > 2.5f
                || from.XYDistanceTo(point) < 3f || from.XYDistanceTo(point) > DashRange + 0.01f
                || point.XYDistanceTo(portal.FloorCoordinate) >= from.XYDistanceTo(portal.FloorCoordinate)
                || !PortalStepInRange(portal, from, point)) return false;
            if (!mapped) return true;
            var corridor = TravelLine("corridor", from, point, 0.75f);
            var landing = TravelLine("corridor", point, point, 0.75f);
            if (Equals(TravelValue(corridor, "state"), "BlockedCandidate")
                || Equals(TravelValue(landing, "state"), "BlockedCandidate")) return false;
            // Missing coverage permits one direct attempt, never a known blocked corridor or landing.
            bool knownLanding = MapTrue(landing, "ok");
            if (knownLanding && !ExactTravelLanding(TravelWaypoint(TravelLine("dash", from, point, 0.75f)), point))
                return false;
            return true;
        }

        private TravelAim PortalMoveAim(IPortal portal, IWorldCoordinate from, IWorldCoordinate target,
            Snapshot snap, bool funded, Rectangle client, PortalRouteState route, bool wideOnly = false)
        {
            var step = PortalFloor(target);
            if (!ValidTravelPoint(step) || RejectedPortalStep(route, step)
                || !MapTrue(TravelLine("corridor", from, step, 0.35f), "ok")) return null;
            // Clip only a verified route leg to the viewport, not a blocked ray toward a wall.
            for (int part = 4; part >= 1; part--)
            {
                float fraction = part / 4f;
                var point = part == 4 ? step : PortalFloor(from.Offset((step.X - from.X) * fraction,
                    (step.Y - from.Y) * fraction, (step.Z - from.Z) * fraction));
                if (!ValidTravelPoint(point)) continue;
                float distance = from.XYDistanceTo(point);
                if (distance < 3f) return null;
                if (distance > DashRange || !PortalStepInRange(portal, from, point)
                    || !SafeTravelPointer(ProjectTravel(point, client), client)) continue;
                if (RejectedPortalStep(route, point)) return null;
                TravelAim walk = null;
                for (int width = 0; width < 3; width++)
                {
                    float radius = width == 0 ? 2f : width == 1 ? 0.75f : 0.35f;
                    float landingRadius = wideOnly ? 2f : radius;
                    if (!MapTrue(TravelLine("corridor", from, point, radius), "ok")
                        || !MapTrue(TravelLine("corridor", point, point, landingRadius), "ok")) continue;
                    walk = walk ?? new TravelAim { Action = TravelAction.Walk, Actor = portal, Landing = point,
                        Code = (int)Keys.LButton, PortalApproach = true, PortalClearance = radius };
                    if (!funded || distance < 4f) return walk;
                    var landing = TravelWaypoint(TravelLine("dash", from, point, landingRadius));
                    if (!ExactTravelLanding(landing, point) || RejectedPortalStep(route, landing)
                        || !PortalStepInRange(portal, from, landing)
                        || !SafeTravelPointer(ProjectTravel(landing, client), client)
                        || !MapTrue(TravelLine("corridor", from, landing, radius), "ok")
                        || !MapTrue(TravelLine("corridor", landing, landing, landingRadius), "ok")) continue;
                    return new TravelAim { Action = TravelAction.Dash, Actor = portal, Landing = landing,
                        Code = snap.InputCode, PortalApproach = true, PortalClearance = radius };
                }
                return walk;
            }
            return null;
        }

        private IWorldCoordinate NextPortalEntrance(IPortal portal, IWorldCoordinate from, PortalRouteState route)
        {
            var center = portal.FloorCoordinate;
            var basis = route.Basis ?? PortalNearSide(portal, from);
            float dx = basis.X - center.X, dy = basis.Y - center.Y;
            float length = (float)Math.Sqrt(dx * dx + dy * dy);
            if (length < 0.1f) { dx = 1; dy = 0; }
            else { dx /= length; dy /= length; }
            float reach = Math.Max(5f, PortalRadius(portal) + 3f);
            for (int checkedAngles = 0; route.Candidate < 24 && checkedAngles < 4; checkedAngles++)
            {
                int index = route.Candidate++;
                int turn = index % 8;
                double angle = ((turn + 1) / 2) * (turn % 2 == 0 ? 1 : -1) * Math.PI / 4;
                float c = (float)Math.Cos(angle), s = (float)Math.Sin(angle);
                float x = dx * c - dy * s, y = dy * c + dx * s;
                var innerPoint = center.Offset(x * reach, y * reach, 0);
                var inner = PortalFloor(innerPoint) ?? PortalFloor(innerPoint.Offset(0, 0, from.Z - innerPoint.Z));
                if (!ValidTravelPoint(inner) || !MapTrue(PortalAccess(portal, inner), "ok")) continue;
                bool staging = index >= 16;
                // A staging point must have a clear forward ray to the inner entrance, not merely a safe landing.
                var goal = staging ? PortalFloor(center.Offset(x * 20f, y * 20f, from.Z - center.Z))
                    ?? PortalFloor(center.Offset(x * 20f, y * 20f, 0)) : inner;
                if (!ValidTravelPoint(goal) || from.XYDistanceTo(goal) < 2.5f || RejectedPortalStep(route, goal)
                    || !MapTrue(TravelLine("corridor", goal, goal, index < 8 || staging ? 2f : 0.35f), "ok")
                    || (staging && !MapTrue(TravelLine("corridor", goal, inner, 0.75f), "ok"))) continue;
                route.StagingEntrance = staging ? inner : null;
                TravelLog("portal-entrance actor=" + portal.AcdId + " candidate=" + index
                    + " staging=" + staging + " goal=" + SampleTravelPosition(goal) + " inner=" + SampleTravelPosition(inner));
                return goal;
            }
            return null;
        }

        private TravelAim PortalEscapeAim(IPortal portal, IWorldCoordinate from, Snapshot snap,
            bool funded, Rectangle client, PortalRouteState route)
        {
            if (!route.Blocked || MapTrue(TravelLine("corridor", from, from, 2f), "ok")) return null;
            TravelAim best = null;
            float score = float.MaxValue;
            for (int i = 0; i < 8; i++)
            {
                double angle = i * Math.PI / 4;
                var target = from.Offset((float)Math.Cos(angle) * 6f, (float)Math.Sin(angle) * 6f, 0);
                var move = PortalMoveAim(portal, from, target, snap, funded, client, route, true);
                if (move == null || route.EscapeVisited.Exists(p => TravelPositionNear(p,
                    SampleTravelPosition(move.Landing), 3f, 2f))) continue;
                float distance = move.Landing.XYDistanceTo(portal.FloorCoordinate);
                if (distance >= score) continue;
                best = move; score = distance;
            }
            if (best != null)
            {
                route.Alternate = route.Narrow = false;
                route.Candidate = 0;
                route.Goal = route.Basis = route.StagingEntrance = null;
                best.PortalEscape = true;
                route.EscapeGoal = SampleTravelPosition(best.Landing);
            }
            return best;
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
                || actor.SnoActor.Type != ActorType.Gizmo || actor.SnoActor.Kind == ActorKind.Shrine
                || actor.SnoActor.Kind == ActorKind.Portal || actor.IsDisabled || actor.IsOperated
                || !ValidTravelPoint(actor.FloorCoordinate)) return false;
            var sno = actor.SnoActor.Sno;
            if (sno == ActorSnoEnum._a2dun_zolt_sand_wall || sno == ActorSnoEnum._a2dunswr_gates_causeway_gates_non_op
                || sno == ActorSnoEnum._a1dun_leor_jail_door_superlocked_a_fake || sno == ActorSnoEnum._p76_trout_oldtristram_exit_gate)
                return false;
            if (BreakableTravelDoor(actor)) return actor.Hitpoints > 0 && !actor.Untargetable;
            if (TravelBridgeSwitch(sno)) return actor.IsClickable;
            // Some native gates acknowledge a hover before the generic clickable flag is populated.
            bool doorOrGate = actor.GizmoType == GizmoType.Door || actor.GizmoType == GizmoType.Gate;
            return (doorOrGate || (actor.IsClickable && TravelBridge(sno)))
                && actor.GetAttributeValueAsInt(Hud.Sno.Attributes.Door_Locked, 0u, 0) == 0;
        }

        private static bool IsGenericTravelObstacle(IActor actor)
        {
            var sno = actor.SnoActor.Sno;
            return (actor.GizmoType == GizmoType.DestroyableObject || actor.GizmoType == GizmoType.ReformingDestroyableObject)
                && sno != ActorSnoEnum._trdun_cath_barricade_a;
        }

        private static bool BreakableTravelDoor(IActor actor)
        {
            return actor.GizmoType == GizmoType.BreakableDoor || IsGenericTravelObstacle(actor)
                || actor.SnoActor.Sno == ActorSnoEnum._a3dun_keep_door_destructable
                || actor.SnoActor.Sno == ActorSnoEnum._p4_ruins_frost_breakable_door
                || actor.SnoActor.Sno == ActorSnoEnum._trdun_cath_wooddoor_a_barricaded
                || actor.SnoActor.Sno == ActorSnoEnum._trdun_cath_barricade_a
                || actor.SnoActor.Sno == ActorSnoEnum._a1dun_leor_jail_door_breakable_a
                || actor.SnoActor.Sno == ActorSnoEnum._p1_cesspools_door_breakable
                || actor.SnoActor.Sno == ActorSnoEnum._cemetary_gate_trout_wilderness_no_lock;
        }

        private static uint SegmentDoor(Dictionary<string, object> segment, IWorldCoordinate from)
        {
            return SegmentTravelBlocker(segment, from, false);
        }

        private static uint SegmentTravelBlocker(Dictionary<string, object> segment, IWorldCoordinate from, bool confirmedFootprint)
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
                    if (!IsSupportedTravelBlocker(kind, key == "nativeCollisionCandidates", TravelValue(hit, "sno"))
                        && !(confirmedFootprint && kind == "Destroyable")) continue;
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

        private static bool IsSupportedTravelBlocker(string kind, bool nativeBox, object sno)
        {
            return kind == "Door" || kind == "Gate" || kind == "BreakableDoor"
                || (kind == "Destroyable" && (nativeBox || Equals(sno, (uint)ActorSnoEnum._trdun_cath_barricade_a)))
                || (kind == "Bridge" && sno is uint actorSno && TravelBridge((ActorSnoEnum)actorSno));
        }

        private uint NearbyTravelBlocker(IPlayer me, IWorldCoordinate from, IWorldCoordinate aim)
        {
            uint best = 0;
            float score = float.MaxValue, runnerUp = float.MaxValue;
            foreach (var door in Hud.Game.Actors)
            {
                if (door == null || door.WorldId != me.WorldId || door.AcdId == 0 || !door.IsOnScreen
                    || door.SnoActor == null || !ValidTravelPoint(door.FloorCoordinate)
                    || door.AcdId == failedDoor || door.AcdId == triedDoor || Math.Abs(from.ZDiffTo(door.FloorCoordinate)) > 3f)
                    continue;
                bool declaredDoor = IsClosedTravelDoor(door, me.WorldId) && !IsGenericTravelObstacle(door);
                var sno = door.SnoActor.Sno;
                bool bridgeSpan = !door.IsClickable && !door.IsOperated && TravelBridge(sno) && !TravelBridgeSwitch(sno);
                if (!declaredDoor && !bridgeSpan) continue;
                var point = door.FloorCoordinate;
                float distance = from.XYDistanceTo(point);
                bool localBlocker = declaredDoor && distance <= DoorReach(door) + 3f;
                if (distance > 45f || !ForwardTravel(point.X - from.X, point.Y - from.Y,
                    aim.X - from.X, aim.Y - from.Y, 1f, localBlocker ? 0.60f : 0.86f))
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

        private TravelAim AimedTravelDoor(IPlayer me, IWorldCoordinate from, Point raw, Rectangle client,
            int dashCode, IActor approachedDoor)
        {
            if (!OpenTravelDoors || !IsTravelArea(me.SnoArea) || Hud.Inventory.HoveredItem != null
                || !SafeTravelPointer(raw, client)) return null;

            var selected = Hud.Game.SelectedActor;
            bool exactHover = DoorInEngageRange(selected, me, from) && !IsGenericTravelObstacle(selected)
                && PortalPointerMatchesHud(raw, client);
            IActor door = exactHover ? selected : null;
            if (door == null && DoorInEngageRange(approachedDoor, me, from)
                && from.XYDistanceTo(approachedDoor.FloorCoordinate) <= DoorReach(approachedDoor))
                door = approachedDoor;
            if (door == null)
            {
                if (Hud.Game.SelectedMonster2 != null || (selected != null && selected.IsClickable))
                    return null;
                // The gate's body and floor projections can be far apart. A screen guess still needs native hover.
                int radius = Math.Min(28, PortalAimRadius(client.Width) / 2 + 4);
                foreach (var actor in Hud.Game.Actors)
                {
                    if (!DoorInEngageRange(actor, me, from) || IsGenericTravelObstacle(actor)) continue;
                    bool aimed = false;
                    for (int probe = 0; probe < DoorBaseProbeCount && !aimed; probe++)
                    {
                        var point = DoorProbe(actor, client, probe);
                        aimed = client.Contains(point) && NearPointer(raw, point, radius);
                    }
                    if (!aimed) continue;
                    if (door != null) return null;
                    door = actor;
                }
            }

            if (door == null) return null;
            bool breakable = BreakableTravelDoor(door);
            if (from.XYDistanceTo(door.FloorCoordinate) <= DoorReach(door))
                return CloseTravelDoorAction(door, me, dashCode);

            if (TryTravelMap(Hud.Game.CurrentGameTick, me.WorldId))
            {
                var approach = PlanTravelDoor(me, from, door.AcdId, dashCode);
                if (approach != null) return approach;
            }

            // With an exact actor hint, an operable door can use the game's own short walk.
            return breakable ? null : new TravelAim
            { Action = TravelAction.Open, Actor = door, Code = (int)Keys.LButton, DoorWalk = true };
        }

        private TravelAim CloseTravelDoorAction(IActor door, IPlayer me, int dashCode)
        {
            bool breakable = BreakableTravelDoor(door);
            int code = breakable ? TravelPunchBinding(me, dashCode) : (int)Keys.LButton;
            return code == 0 ? null : new TravelAim
            { Action = breakable ? TravelAction.Punch : TravelAction.Open, Actor = door, Code = code };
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
            if (!OpenTravelDoors || acd == 0 || acd == triedDoor || acd == failedDoor
                || !IsTravelArea(me.SnoArea)) return null;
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
            float distanceToDoor = from.XYDistanceTo(door.FloorCoordinate);
            int code = breakable ? TravelPunchBinding(me, dashCode) : (int)Keys.LButton;
            // The current blocker can be interacted with from the near side even if no route was built.
            if (code != 0 && distanceToDoor <= reach && Math.Abs(from.ZDiffTo(door.FloorCoordinate)) <= 2f)
                return CloseTravelDoorAction(door, me, dashCode);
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
            if (code == 0 && breakable) return null;
            if (state != "Ready" && !breakable && distanceToDoor <= 10f
                && Math.Abs(from.ZDiffTo(door.FloorCoordinate)) <= 2f)
                return new TravelAim { Action = TravelAction.Open, Actor = door, Code = code, DoorWalk = true };
            int hops;
            travelDoorHops.TryGetValue(door.AcdId, out hops);
            if (hops >= 3) return null;
            if (state != "Ready")
            {
                if (doorDashFunded || !breakable || distanceToDoor > DoorEngageRange
                    || distanceToDoor <= reach || Math.Abs(from.ZDiffTo(door.FloorCoordinate)) > 2f)
                    return null;
                var center = door.FloorCoordinate;
                float portion = (reach - 0.75f) / distanceToDoor;
                var step = center.Offset((from.X - center.X) * portion, (from.Y - center.Y) * portion, 0f);
                return MapTrue(TravelLine("corridor", from, step, 0.55f), "ok")
                    ? DoorWalkAim(door, from, step, true) : null;
            }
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
            Rectangle client, int dashCode, bool observedBlock, out bool blocked, out bool nearWall)
        {
            nearWall = false;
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
            var nearReason = confirmedBlock ? TravelValue(TravelLine("corridor", from, near, 0.45f), "reason") as string : null;
            nearWall = nearReason == "NativeWalkGap" || nearReason == "NativeWallClearance"
                || nearReason == "NativeCollisionBox" || nearReason == "NativeElevationStep" || nearReason == "ObstacleFootprint";
            blocked = observedBlock || nearWall;
            uint door = 0;
            if (OpenTravelDoors && IsTravelArea(me.SnoArea))
            {
                door = SegmentDoor(TravelLine("segment", from, end, 0.65f), from);
                if (door == 0 && (observedBlock || nearWall)) door = NearbyTravelBlocker(me, from, target);
                if (door == 0 && confirmedBlock && len <= 110f)
                {
                    var route = TravelLine("path", from, target, 0.75f);
                    if (MapTrue(route, "requiresDoor") && TravelValue(route, "doorAcd") is uint routeDoor) door = routeDoor;
                }
                blocked |= door != 0;
                if (door != 0) nearWall = false;
                var doorAim = PlanTravelDoor(me, from, door, dashCode);
                if (doorAim != null) return doorAim;
            }
            if (TravelAssistMode == 0 && door == 0) { blocked = false; nearWall = false; }
            if (!confirmedBlock || TravelAssistMode != 2 || door != 0 || !wallAimSteady || recoveryWallBlock) return null;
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
            if (blockedFrom != null && (!NearPointer(raw, blockedAim, recoveryWallBlock ? RecoveryWallAimTolerancePx : 18)
                || from.XYDistanceTo(blockedFrom) > 3f || Math.Abs(from.ZDiffTo(blockedFrom)) > 1.5f))
            {
                if (recoveryWallBlock) TravelLog("collision-cleared press=" + status.Press + " source=recovery");
                blockedFrom = null;
                recoveryWallBlock = false;
                lastPlanFrom = null;
            }
            if (blockedFrom == null && TryApplyRecoveryWallBlock(from, aim, raw, status))
                return;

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

        private bool TryApplyRecoveryWallBlock(IWorldCoordinate from, IWorldCoordinate aim, Point raw, TravelStatus status)
        {
            if (TravelAssistMode == 0 || !status.RecoveryBlockAim.HasValue || !ValidTravelPoint(aim)
                || from.XYDistanceTo(aim) < 6f || !NearPointer(raw, status.RecoveryBlockAim.Value, RecoveryWallAimTolerancePx)
                || !TravelPositionNear(SampleTravelPosition(from), status.RecoveryBlockOrigin, 2f, 1f))
                return false;

            blockedFrom = from.Offset(0, 0, 0);
            blockedAim = status.RecoveryBlockAim.Value;
            recoveryWallBlock = true;
            lastPlanFrom = watchedFrom = null;
            TravelLog("collision press=" + status.Press + " source=recovery aim=" + blockedAim
                + " position=" + from.ToStringCompact());
            return true;
        }

        private void FinishTravelCursor(bool restore)
        {
            var lease = travelCursor;
            travelCursor = null;
            if (lease == null) return;
            keyboardHook?.EndPortalMouseHold(lease.Id);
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

        private void PlanTravel(IPlayer me, Snapshot snap, TravelStatus status, Point raw, Rectangle client,
            TravelPointerMode pointerMode, IActor approachedDoor)
        {
            var from = me.FloorCoordinate;
            int now = NowMs();
            if (mapWallFrom != null && !KeepTravelWallBlock(from, mapWallFrom, raw, mapWallAim))
                mapWallFrom = null;

            doorDashFunded = status.Funded || (status.DashDown && status.DashBudgeted);
            bool portalIntent = UseAimedLevelPortals && (committedPortal != 0 || status.HeldMs >= PortalIntentHoldMs || status.TravelCommitted);
            bool proximityOnly = pointerMode == TravelPointerMode.Blocked;
            bool navigation = pointerMode == TravelPointerMode.Assist && (TravelAssistMode != 0 || OpenTravelDoors);
            var portal = portalIntent ? FindPendingPortalStage(me, from, status.ArrivalReturn, now) : null;
            bool pendingStage = portal != null;
            if (portalIntent && !pendingStage && committedPortal != 0)
            {
                planAim = null;
                planBlocked = true;
                lastPlanFrom = null;
                ReportPortalDecision(status.Press, committedPortal, "portal-await-actor");
                return;
            }
            var aim = !pendingStage && pointerMode == TravelPointerMode.Assist && (portalIntent || navigation)
                ? Hud.Window.CreateScreenCoordinate(raw.X - client.X, raw.Y - client.Y)?.ToWorldCoordinate() : null;
            if (portalIntent && !pendingStage)
            {
                portal = AimedPortal(me, from, aim, raw, client, status.ArrivalReturn, status.Press, proximityOnly);
                if (portal == null)
                {
                    portal = FindForwardPortal(me, from, client, status.ArrivalReturn, now);
                    if (portal != null)
                    {
                        ReportPortalSource(status.Press, portal.AcdId, "forward-travel");
                    }
                }
                if (portal != null)
                {
                    portalSeenAt = now;
                    committedPortal = portal.AcdId;
                }
            }
            if (portal != null && !pendingStage && !PortalApproachRangeAllowed(from.XYDistanceTo(portal.FloorCoordinate), me.WorldId))
            {
                ReportPortalCandidate(status.Press, portal, raw, "portal-range-or-nearby-elite");
                ClearPortalCommitment();
                portal = null;
            }
            var position = SampleTravelPosition(from);
            if (portal != null)
            {
                keyboardHook.SetTravelCommand(status.Press, true, null);
                ReportPortalSnapshot(portal, from, raw, client, pointerMode, status, snap, now);
                if (PortalRetryCoolingDown(portal.AcdId, position, now) && !ExactPortalHoverAt(portal, raw, client))
                {
                    planAim = null;
                    planBlocked = true;
                    lastPlanFrom = null;
                    ReportPortalDecision(status.Press, portal.AcdId, "retry-cooldown");
                    return;
                }
                var portalAim = deferredPortalProbe != null && SameActor(portal, deferredPortalProbe.Aim.Actor)
                    ? deferredPortalProbe.Aim : PlanPortalTravel(portal, me, from, snap, status.Funded, status.DashBudgeted,
                        status.GeometryReady && !status.DashDown, client);
                if (portalAim != null)
                {
                    portalAim.PortalOwned = true;
                    planAim = portalAim;
                    planBlocked = true;
                    lastPlanFrom = null;
                    ReportPortalDecision(status.Press, portal.AcdId, pendingStage ? "pending-stage-" + portalAim.Action : portalAim.Action.ToString());
                    return;
                }
                // A pending or failed strategy must not release a live committed target.
                planAim = null;
                planBlocked = true;
                lastPlanFrom = null;
                ReportPortalDecision(status.Press, portal.AcdId, portalRoute?.WaitReason ?? "portal-await-view");
                return;
            }

            if (proximityOnly)
            {
                if (portalIntent && !doorDashFunded) ReportUnfundedPortalScan(status, snap, from, raw, pointerMode, now);
                planAim = null;
                planBlocked = true;
                lastPlanFrom = null;
                return;
            }

            if (portal == null && portalIntent)
            {
                ClearPortalCommitment();
                var hint = PlanPortalHint(me, from, aim, raw, client, now);
                if (hint != null)
                {
                    planAim = hint;
                    planBlocked = true;
                    lastPlanFrom = null;
                    ReportPortalDecision(status.Press, hint.Actor?.AcdId ?? 0, hint.Actor == null ? "marker-probe" : "generic-actor-probe");
                    return;
                }
                ReportPortalDecision(status.Press, 0, "no-qualified-aim");
                if (!doorDashFunded) ReportUnfundedPortalScan(status, snap, from, raw, pointerMode, now);
            }
            var aimedDoor = status.HeldMs >= ManualTapMaxMs || status.TravelCommitted
                ? AimedTravelDoor(me, from, raw, client, snap.InputCode, approachedDoor) : null;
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
                planBlocked = !snap.Channeling && TravelAssistMode != 0
                    && (mapWallFrom != null || KeepTravelWallBlock(from, blockedFrom, raw, blockedAim));
                if (!planBlocked) { blockedFrom = null; recoveryWallBlock = false; }
                if (snap.Channeling || TravelAssistMode == 0) mapWallFrom = null;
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
            planBlocked = blockedFrom != null || mapWallFrom != null;
            planAim = null;
            if (ValidTravelPoint(aim) && TryTravelMap(snap.GameTick, snap.World))
            {
                planAim = MapTravelAim(me, from, aim, client, snap.InputCode, blockedFrom != null,
                    out planBlocked, out bool nearWall);
                if (nearWall && mapWallFrom == null)
                    TravelLog("wall-confirmed press=" + status.Press + " aim=" + raw + " position=" + from.ToStringCompact());
                mapWallFrom = nearWall ? from.Offset(0, 0, 0) : null;
                if (nearWall) mapWallAim = raw;
            }
            lastPlanFrom = from.Offset(0, 0, 0);
        }

        private static bool KeepTravelWallBlock(IWorldCoordinate from, IWorldCoordinate previous, Point raw, Point aim)
        {
            return previous != null && NearPointer(raw, aim, 18)
                && from.XYDistanceTo(previous) <= 3f && Math.Abs(from.ZDiffTo(previous)) <= 1.5f;
        }

        private void ObservePortalMotion(IWorldCoordinate from, int now)
        {
            var position = SampleTravelPosition(from);
            if (!portalMotionOrigin.Known)
            {
                portalMotionOrigin = position;
                return;
            }
            if (position.DistanceTo(portalMotionOrigin) < 1.5) return;
            portalMotionX = position.X - portalMotionOrigin.X;
            portalMotionY = position.Y - portalMotionOrigin.Y;
            portalMotionOrigin = position;
            portalMotionAt = now;
        }

        private bool PortalMotionIsRecent(int now)
        {
            return portalMotionAt != int.MinValue && unchecked((uint)(now - portalMotionAt)) <= PortalMotionWindowMs;
        }

        private static bool IsForwardPortalMotion(float x, float y, float motionX, float motionY)
        {
            float cosine = x * x + y * y > PortalBroadAimRange * PortalBroadAimRange ? 0.90f : 0.70f;
            return ForwardTravel(x, y, motionX, motionY, 0.5f, cosine);
        }

        private IPortal FindForwardPortal(IPlayer me, IWorldCoordinate from, Rectangle client,
            PortalLocation previous, int now)
        {
            if (!PortalMotionIsRecent(now)
                || (portalApproachScanAt != int.MinValue && unchecked((uint)(now - portalApproachScanAt)) < 50))
                return null;
            portalApproachScanAt = now;

            IPortal unique = null;
            foreach (var portal in TravelPortals())
            {
                if (!CanTargetPortal(portal, me, from, previous)) continue;
                var center = portal.FloorCoordinate;
                float dx = center.X - from.X, dy = center.Y - from.Y;
                float lengthSquared = portalMotionX * portalMotionX + portalMotionY * portalMotionY;
                float along = dx * portalMotionX + dy * portalMotionY;
                bool passed = lengthSquared >= 144f && lengthSquared <= 65f * 65f
                    && along <= 0f && along >= -lengthSquared
                    && Math.Abs(dx * portalMotionY - dy * portalMotionX) <= 12f * Math.Sqrt(lengthSquared);
                if (from.XYDistanceTo(center) > PortalEngageRange
                    || (!passed && !IsForwardPortalMotion(dx, dy, portalMotionX, portalMotionY))
                    || !PortalClickTargetInView(portal, me, from, client))
                    continue;
                if (unique != null && !SameActor(unique, portal)) return null;
                unique = portal;
            }
            return unique;
        }

        private bool PortalApproachRangeAllowed(float distance, uint world)
        {
            if (distance <= PortalCloseAcquireRange) return true;
            if (distance > PortalEngageRange) return false;
            foreach (var monster in Hud.Game.AliveMonsters ?? Array.Empty<IMonster>())
            {
                if (monster == null || monster.WorldId != world || monster.Illusion
                    || monster.CentralXyDistanceToMe > PortalEliteRange) continue;
                var rarity = monster.Rarity;
                if (rarity == ActorRarity.Champion || rarity == ActorRarity.Rare
                    || rarity == ActorRarity.Unique || rarity == ActorRarity.Boss) return false;
            }
            return true;
        }

        private void RearmPortalAfterApproachCancel(IPortal portal, IPlayer me, PortalLocation returnFloor, int now)
        {
            if (!CanTargetPortal(portal, me, me.FloorCoordinate, returnFloor, PortalRetentionRange)) return;
            committedPortal = portal.AcdId;
            portalSeenAt = now;
            TravelLog("portal-approach-fallback press=" + travelPress + " actor=" + portal.AcdId + " reason=replan");
        }

        private void AdvanceTravelCursor(IPlayer me, Snapshot snap, TravelStatus status, CursorLease lease)
        {
            if (lease.Aim.PortalHints != null && !AdvancePortalHint(lease, me, snap, status)) return;
            if (status.Issued == lease.Id)
            {
                if (status.Busy || unchecked(NowMs() - status.ReleasedAt) < 12) return;
                if (lease.Aim.PortalApproach)
                {
                    if (status.Sent)
                    {
                        if (lease.Aim.Action == TravelAction.Walk) BeginTravelWalk(lease);
                        if (lease.Aim.PortalEscape && portalRoute?.Actor == lease.Aim.Actor.AcdId)
                            portalRoute.EscapeGoal = lease.Goal;
                        committedPortal = lease.Aim.Actor.AcdId;
                        portalSeenAt = NowMs();
                        TravelLog("portal-stage-rearm press=" + lease.Press + " actor=" + committedPortal + " reason=approach-sent");
                    }
                    else RememberFailedTravelHover(lease);
                }
                else if (lease.Aim.DoorStrike)
                {
                    struckDoor = lease.Aim.Actor.AcdId;
                    if (status.Sent)
                    {
                        triedDoor = struckDoor;
                        doorActedAt = NowMs();
                    }
                    TravelLog("door-strike actor=" + struckDoor + " sent=" + status.Sent);
                }
                else if (lease.Aim.Actor != null && lease.Aim.Action != TravelAction.Portal)
                {
                    if (!status.Sent) MarkTravelDoorFailed(lease.Aim.Actor.AcdId, lease.Origin, lease.Original);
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
                        if (lease.Aim.Action == TravelAction.Punch)
                        {
                            if (punchDoor != triedDoor) { punchDoor = triedDoor; doorPunches = 0; }
                            doorPunches++;
                        }
                    }
                }
                if (status.Sent && lease.Aim.PortalOwned && !lease.Aim.PortalApproach)
                    portalSeenAt = NowMs();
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
            int now = NowMs();
            bool expired = unchecked(now - lease.Started) > (portalClick ? PortalProbeMs : doorInteraction ? DoorHoverMs : 160);
            if (!expired && lease.Aim.PortalOwned && KeyboardHookWorker.IsInputDown((int)Keys.LButton))
            {
                keyboardHook.SetTravelCommand(status.Press, true, null);
                return;
            }
            if (!expired && doorInteraction && pointerMoved && !moved
                && DoorInEngageRange(lease.Aim.Actor, me, me.FloorCoordinate)
                && SafeTravelPointer(pointer, lease.Client) && SafeTravelPointer(lease.Staged, lease.Client)
                && !KeyboardHookWorker.IsInputDown((int)Keys.LButton))
            {
                keyboardHook.SetTravelCommand(status.Press, true, null);
                lease.Original = pointer;
                if (PortalPointerMatchesHud(pointer, lease.Client) && SameActor(lease.Aim.Actor, Hud.Game.SelectedActor))
                {
                    lease.Staged = pointer;
                    keyboardHook.SetPortalMouseTarget(lease.Id, pointer);
                    lease.CursorMovedByUs = false;
                    pointerMoved = false;
                }
                else
                {
                    MoveTravelProbe(lease, lease.Staged, snap.GameTick);
                    TravelLog("door-cursor press=" + lease.Press + " actor=" + lease.Aim.Actor.AcdId + " reason=restaged");
                    return;
                }
            }
            bool displacedPortal = pointerMoved && portalInReach;
            bool sameHover = displacedPortal && PortalPointerMatchesHud(pointer, lease.Client) && CurrentPortalHover(portal);
            bool proximityOwner = lease.Aim.PortalOwned && portal != null && committedPortal == portal.AcdId;
            if (!expired && lease.Aim.PortalApproach && proximityOwner && pointerMoved && !moved
                && SafeTravelPointer(lease.Staged, lease.Client)
                && !KeyboardHookWorker.IsInputDown((int)Keys.LButton))
            {
                // Keep the verified landing if mouse motion reached the HUD before the cursor lease began.
                keyboardHook.SetTravelCommand(status.Press, true, null);
                lease.Original = pointer;
                MoveTravelProbe(lease, lease.Staged, snap.GameTick);
                return;
            }
            bool portalSteeredAway = displacedPortal && !proximityOwner;
            bool movedWithinPortal = false;
            if (!expired && displacedPortal && !portalSteeredAway)
            {
                if (sameHover)
                {
                    // The worker still requires the same tick and the exact current pointer before it sends.
                    keyboardHook.SetTravelCommand(status.Press, true, null);
                    if (snap.GameTick == lease.Tick) return;
                    committedPortal = portal.AcdId;
                    lease.Original = lease.Staged = pointer;
                    keyboardHook.SetPortalMouseTarget(lease.Id, pointer);
                    lease.CursorMovedByUs = false;
                    lease.PortalProbeRestaged = false;
                    portalSeenAt = now;
                    movedWithinPortal = true;
                    TravelLog("portal-steer-hover press=" + lease.Press + " actor=" + portal.AcdId);
                }
                else
                {
                    bool sampledProbe = PortalPointerMatchesHud(lease.Staged, lease.Client);
                    var step = DisplacedPortalProbeStep(snap.GameTick != lease.Tick, sampledProbe,
                        sampledProbe && CurrentPortalHover(portal), PortalProbeCanRestage(lease, now));
                    keyboardHook.SetTravelCommand(status.Press, true, null);
                    lease.Original = pointer;
                    if (step == PortalProbeStep.Wait) return;

                    if (step == PortalProbeStep.Confirm && SafeTravelPointer(lease.Staged, lease.Client))
                    {
                        // Restore the exact verified point without aging the hover into a different game tick.
                        Cursor.Position = lease.Staged;
                        lease.CursorMovedByUs = true;
                        movedWithinPortal = true;
                        TravelLog("portal-probe-confirmed press=" + lease.Press + " actor=" + portal.AcdId
                            + " probe=" + lease.Probe + " cursor=" + lease.Staged);
                    }
                    else
                    {
                        if (step == PortalProbeStep.Restage &&
                            (RefreshPortalProbe(lease, portal, pointer, snap.GameTick, now, true)
                             || lease.PortalStableRestages < PortalStableRestageLimit)) return;
                        if (step == PortalProbeStep.Advance) lease.MissedPortalProbes?.Add(lease.Staged);
                        if (StageTravelProbe(lease, portal, snap.GameTick)) return;
                        RememberFailedTravelHover(lease);
                        FinishTravelCursor(false);
                        lastPlanFrom = null;
                        TravelLog("portal-probes-exhausted press=" + lease.Press + " actor=" + portal.AcdId);
                        return;
                    }
                }
            }
            bool stalePosition = moved && !portalClick;
            if (expired || (pointerMoved && !movedWithinPortal) || stalePosition || (portalClick && !portalInReach))
            {
                bool projectionLost = portalClick && !portalInReach && !expired
                    && proximityOwner
                    && CanTargetPortal(portal, me, me.FloorCoordinate, status.ArrivalReturn)
                    && !KeyboardHookWorker.IsInputDown((int)Keys.LButton);
                if (portalSteeredAway)
                {
                    if (committedPortal == portal.AcdId) ClearPortalCommitment();
                    if (failedPortal == portal.AcdId) failedPortal = 0;
                    if (portalClickedActor == portal.AcdId) portalRetryPending = false;
                }
                else if (projectionLost)
                {
                    // Keep the original deadline and continue from the next probe when the camera catches up.
                    if (pointerMoved) lease.Original = pointer;
                    RememberFailedTravelHover(lease, 0);
                }
                else if (!expired && (pointerMoved || stalePosition) && lease.Aim.PortalApproach)
                {
                    RearmPortalAfterApproachCancel(portal, me, status.ArrivalReturn, now);
                }
                else if (pointerMoved && lease.Aim.Actor == null)
                {
                    failedSteerFrom = me.FloorCoordinate;
                    failedSteerAim = pointer;
                }
                else if ((!pointerMoved && !stalePosition && (!portalClick || portalInReach))
                    || (portalInReach && proximityOwner))
                {
                    bool resumeProbe = portalClick && pointerMoved;
                    if (resumeProbe) lease.Original = pointer;
                    RememberFailedTravelHover(lease, resumeProbe ? 0 : PortalProbeRetryMs);
                }
                keyboardHook.SetTravelCommand(status.Press, true, null);
                TravelLog("stage-cancel press=" + lease.Press + " action=" + lease.Aim.Action + " reason=" +
                    (expired ? "hover-timeout" : pointerMoved ? "pointer-moved" : stalePosition ? "position-changed"
                        : portalClick && !portalInReach ? "portal-out-of-reach" : "hover-timeout"));
                FinishTravelCursor(!pointerMoved);
                // Replan a displaced portal approach before allowing another native Dash.
                bool recheckPortalAim = (pointerMoved && (portalClick || lease.Aim.PortalApproach))
                    || (!expired && stalePosition && lease.Aim.PortalApproach
                        && portal != null && committedPortal == portal.AcdId);
                keyboardHook.SetTravelCommand(status.Press, proximityOwner || projectionLost || recheckPortalAim
                    || (planBlocked && !pointerMoved && !stalePosition), null);
                lastPlanFrom = null;
                return;
            }
            if (portalClick && KeyboardHookWorker.IsInputDown((int)Keys.LButton))
            {
                keyboardHook.SetTravelCommand(status.Press, true, null);
                ReportTravelWait(status.Press, "portal-native-click-held");
                return;
            }
            if (snap.GameTick == lease.Tick || !SafeTravelPointer(lease.Staged, lease.Client)) return;
            bool sampledPortal = portalClick && PortalPointerMatchesHud(lease.Staged, lease.Client);
            bool portalHover = portalInReach && (movedWithinPortal || (sampledPortal && CurrentPortalHover(portal)));
            if (portalClick && !portalHover)
            {
                if (sampledPortal)
                {
                    lease.MissedPortalProbes?.Add(lease.Staged);
                    TravelLog("portal-probe-miss actor=" + portal?.AcdId + " point=" + lease.Staged
                        + " selected=" + Hud.Game.SelectedActor?.AcdId + " monster=" + Hud.Game.SelectedMonster2?.AcdId
                        + " item=" + (Hud.Inventory.HoveredItem != null));
                }
                if (RefreshPortalProbe(lease, portal, pointer, snap.GameTick, now, false)) return;
                if (!sampledPortal)
                {
                    ReportTravelWait(lease.Press, "portal-await-hud-sample");
                    return;
                }
            }
            if ((doorInteraction || lease.Aim.DoorStrike || lease.Aim.PortalApproach)
                && !PortalPointerMatchesHud(lease.Staged, lease.Client))
            {
                ReportTravelWait(lease.Press, lease.Aim.PortalApproach ? "portal-approach-await-hud-sample" : "door-await-hud-sample");
                return;
            }
            var target = lease.Aim.Actor;
            var selected = Hud.Game.SelectedActor;
            var monster = Hud.Game.SelectedMonster2;
            bool item = Hud.Inventory.HoveredItem != null;
            bool ground = (lease.Aim.Action == TravelAction.Dash && !lease.Aim.DoorStrike) || lease.Aim.Action == TravelAction.Walk;
            var hoveredMonster = monster ?? selected as IMonster;
            bool valid = ground
                ? GroundTravelHoverAllowed(lease.Aim.Action == TravelAction.Dash, lease.Aim.PortalApproach,
                    selected, hoveredMonster, item, lease.Origin, lease.Goal, lease.World)
                : portalClick ? portalHover
                : SameActor(target, selected) && IsClosedTravelDoor(selected, me.WorldId)
                    && !item;
            if (ground && target != null)
                valid = lease.Aim.PortalApproach
                    ? portal != null && valid
                    : valid && IsClosedTravelDoor(target, me.WorldId);
            if (valid && lease.Aim.DoorStrike)
                valid = status.Funded && CanStrikeTravelDoor(selected, me.FloorCoordinate);
            if (!valid)
            {
                bool walkMonsterHover = lease.Aim.Action == TravelAction.Walk && !item && hoveredMonster != null
                    && hoveredMonster.IsAlive && hoveredMonster.WorldId == lease.World
                    && (selected == null || SameActor(selected, hoveredMonster));
                if (lease.Aim.PortalApproach && PortalClickTargetInView(portal, me, me.FloorCoordinate, lease.Client)
                    && (ExactPortalHoverAt(portal, lease.Staged, lease.Client)
                        || (walkMonsterHover && !IsStalledPortalRetry(portal) && failedPortal != portal.AcdId)))
                {
                    PortalClickAim(portal, me.FloorCoordinate.XYDistanceTo(portal.FloorCoordinate) > PortalReclickRange);
                    TravelLog("portal-approach-hover actor=" + portal.AcdId + " reason="
                        + (walkMonsterHover ? "walk-monster-use-native-interaction" : "use-native-interaction"));
                    keyboardHook.SetTravelCommand(status.Press, true, null);
                    FinishTravelCursor(true);
                    lastPlanFrom = null;
                    return;
                }
                if (!ground && (!portalClick || portalInReach) && StageTravelProbe(lease, portal, snap.GameTick))
                    return;
                TravelLog("hover-rejected press=" + lease.Press + " action=" + lease.Aim.Action + " probes=" + lease.Probe
                    + " selected=" + selected?.AcdId + " monster=" + monster?.AcdId + " item=" + item
                    + " origin=" + origin + " goal=" + lease.Goal);
                RememberFailedTravelHover(lease);
                keyboardHook.SetTravelCommand(status.Press, true, null);
                FinishTravelCursor(true);
                keyboardHook.SetTravelCommand(status.Press, planBlocked, null);
                lastPlanFrom = null;
                return;
            }

            if (lease.Aim.PortalApproach)
            {
                if (!status.GeometryReady || status.Busy) return;
                var destination = lease.Aim.Landing;
                var projected = ProjectTravel(destination, lease.Client);
                if (!NearPointer(projected, lease.Staged, 7))
                {
                    if (lease.ApproachReprojects < 2 && NearPointer(projected, lease.Staged, 24)
                        && SafeTravelPointer(projected, lease.Client))
                    {
                        lease.ApproachReprojects++;
                        keyboardHook.SetTravelCommand(status.Press, true, null);
                        MoveTravelProbe(lease, projected, snap.GameTick);
                        TravelLog("portal-approach-restaged actor=" + portal?.AcdId + " cursor=" + projected);
                        return;
                    }
                    TravelLog("portal-approach-reproject actor=" + portal?.AcdId + " expected=" + lease.Staged
                        + " actual=" + projected);
                    RearmPortalAfterApproachCancel(portal, me, status.ArrivalReturn, now);
                    keyboardHook.SetTravelCommand(status.Press, true, null);
                    FinishTravelCursor(true);
                    lastPlanFrom = null;
                    return;
                }
                // Monsters are passable; a targeted Dash may land at the monster rather than the projected floor point.
                bool monsterDash = lease.Aim.Action == TravelAction.Dash && hoveredMonster != null;
                var from = me.FloorCoordinate;
                if (monsterDash) destination = hoveredMonster.FloorCoordinate;
                var route = portalRoute;
                bool targetAllowed = ValidTravelPoint(destination) && (!monsterDash || (
                    from.XYDistanceTo(destination) >= 3f && from.XYDistanceTo(destination) <= DashRange + 0.01f
                    && destination.XYDistanceTo(lease.Aim.Landing) < from.XYDistanceTo(lease.Aim.Landing)
                    && PortalStepInRange(portal, from, destination)
                    && route != null && route.Actor == portal.AcdId && !RejectedPortalStep(route, destination)
                    && (!lease.Aim.PortalEscape || !route.EscapeVisited.Exists(p =>
                        TravelPositionNear(p, SampleTravelPosition(destination), 3f, 2f)))));
                float width = lease.Aim.PortalClearance;
                bool mapped = targetAllowed && TryTravelMap(snap.GameTick, snap.World);
                bool pathAllowed = targetAllowed && (lease.Aim.PortalDirect
                    ? PortalDirectAllowed(portal, from, destination, mapped)
                    : mapped && MapTrue(TravelLine("corridor", from, destination, width), "ok")
                        && MapTrue(TravelLine("corridor", destination, destination, lease.Aim.PortalEscape ? 2f : width), "ok")
                        && (lease.Aim.Action != TravelAction.Dash || ExactTravelLanding(
                            TravelWaypoint(TravelLine("dash", from, destination, lease.Aim.PortalEscape ? 2f : width)), destination)));
                if (!pathAllowed)
                {
                    if (monsterDash) TravelLog("portal-monster-dash actor=" + portal.AcdId + " monster=" + hoveredMonster.AcdId
                        + " state=rejected reason=" + (targetAllowed ? "terrain" : "route-target") + " goal=" + SampleTravelPosition(destination));
                    RememberFailedTravelHover(lease);
                    keyboardHook.SetTravelCommand(status.Press, true, null);
                    FinishTravelCursor(true);
                    lastPlanFrom = null;
                    return;
                }
                lease.Goal = SampleTravelPosition(destination);
                if (monsterDash) TravelLog("portal-monster-dash actor=" + portal.AcdId + " monster=" + hoveredMonster.AcdId
                    + " state=ready planned=" + SampleTravelPosition(lease.Aim.Landing) + " goal=" + lease.Goal);
            }
            if (portalClick)
            {
                if (!status.PortalClickReady || status.DashDown || status.Busy)
                {
                    ReportTravelWait(status.Press, "portal-hover-await-release");
                    return;
                }
                lease.PortalAnchor = ProjectTravel(portal.FloorCoordinate, lease.Client);
                TravelLog("portal-hover press=" + status.Press + " actor=" + portal.AcdId
                    + " probe=" + PortalProbeIndex(portal, lease.PortalProbeStart, lease.Probe)
                    + " ms=" + unchecked(NowMs() - lease.Started) + " cursor=" + lease.Staged);
            }
            lease.Origin = origin;

            keyboardHook.SetTravelCommand(status.Press, true, new TravelCommand
            {
                Id = lease.Id, Press = status.Press, Tick = snap.Tick, Code = lease.Aim.Code, Action = lease.Aim.Action,
                World = snap.World, Area = snap.Area, HoverGameTick = snap.GameTick,
                PortalDestination = portalClick ? new PortalLocation(portal.TargetWorldId, PortalAreaId(portal.TargetArea))
                    : default(PortalLocation),
                PortalGoal = portalClick ? SampleTravelPosition(portal.FloorCoordinate) : default(TravelPosition),
                ReadyDoorHover = doorInteraction && DoorInEngageRange(selected, me, me.FloorCoordinate), PortalWalk = lease.Aim.PortalWalk,
                PortalDirect = lease.Aim.PortalDirect,
                Cursor = lease.Staged, Client = lease.Client, Window = lease.Window
            });
        }

        private static bool GroundTravelHoverAllowed(bool dash, bool portalApproach, IActor selected, IMonster monster,
            bool item, TravelPosition origin, TravelPosition landing, uint world)
        {
            if (item) return false;
            if (selected == null && monster == null) return true;
            // LButton on a monster can attack instead of walking; use native portal interaction when available.
            if (!dash || monster == null || !monster.IsAlive || monster.WorldId != world ||
                (selected != null && !SameActor(selected, monster))) return false;
            if (portalApproach) return ValidTravelPoint(monster.FloorCoordinate);

            var occupied = SampleTravelPosition(monster.FloorCoordinate);
            return occupied.Known && landing.Known && origin.Known && occupied.DistanceTo(landing) <= 4f
                && Math.Abs(occupied.Z - landing.Z) <= 2f && occupied.DistanceTo(origin) <= DashRange + 0.5f;
        }

        private const int DoorBaseProbeCount = 5;

        private static Point DoorProbe(IActor actor, Rectangle client, int probe)
        {
            var model = ProjectScreen(actor.ScreenCoordinate, client);
            if (probe == 0) return model;
            var body = ValidTravelPoint(actor.CollisionCoordinate) ? ProjectTravel(actor.CollisionCoordinate, client) : model;
            if (probe == 1) return body;

            var floor = ProjectTravel(actor.FloorCoordinate, client);
            if (probe == 2) return floor;
            if (probe < DoorBaseProbeCount && client.Contains(body) && client.Contains(floor)
                && Math.Abs(floor.Y - body.Y) >= 35)
                return new Point((floor.X + body.X) / 2 + (probe == 3 ? 0 : 10), (floor.Y + body.Y) / 2);
            if (probe < DoorBaseProbeCount)
                return new Point(floor.X + (probe == 3 ? -12 : 12), floor.Y - 8);

            floor.Offset(HoverOffsets[probe - DoorBaseProbeCount]);
            return floor;
        }

        private bool RefreshPortalProbe(CursorLease lease, IPortal portal, Point pointer, int gameTick, int now,
            bool displaced)
        {
            if (!PortalProbeCanRestage(lease, now)) return false;
            var anchor = ProjectTravel(portal.FloorCoordinate, lease.Client);
            bool cameraMoved = lease.Client.Contains(anchor) && !NearPointer(anchor, lease.PortalAnchor, 7);
            if (!cameraMoved && !displaced) return false;

            // Camera motion can invalidate the cursor point before the HUD ever samples it.
            Point probe = cameraMoved
                ? PortalProbe(portal, lease.Client, PortalProbeIndex(portal, lease.PortalProbeStart, lease.Probe))
                : lease.Staged;
            if (!SafeTravelPointer(probe, lease.Client) || lease.MissedPortalProbes?.Contains(probe) == true)
                probe = lease.Staged;
            bool samePoint = probe == lease.Staged;
            if ((samePoint && (probe == pointer || lease.PortalStableRestages >= PortalStableRestageLimit))
                || !SafeTravelPointer(probe, lease.Client) || lease.MissedPortalProbes?.Contains(probe) == true) return false;

            int stableRestages = samePoint ? lease.PortalStableRestages + 1 : 0;
            keyboardHook.SetTravelCommand(lease.Press, true, null);
            lease.PortalAnchor = anchor;
            if (probe == pointer)
            {
                keyboardHook.SetPortalMouseTarget(lease.Id, probe);
                lease.Staged = probe;
                lease.Tick = gameTick;
                lease.CursorMovedByUs = false;
            }
            else MoveTravelProbe(lease, probe, gameTick);

            lease.PortalProbeRestaged = true;
            lease.PortalStableRestages = stableRestages;
            lease.PortalProbeRestagedAt = now;
            TravelLog("portal-cursor press=" + lease.Press + " actor=" + portal.AcdId
                + " reason=" + (cameraMoved ? "reprojected" : "restaged") + " from=" + pointer
                + " target=" + probe + " actual=" + Cursor.Position + " hud=" + Hud.Window.CursorX + "," + Hud.Window.CursorY);
            return true;
        }

        private bool StageTravelProbe(CursorLease lease, IPortal portal, int gameTick)
        {
            int count = portal != null ? PortalProbeCount(portal) : HoverOffsets.Length + DoorBaseProbeCount;
            while (++lease.Probe < count)
            {
                Point next = portal != null ? PortalProbe(portal, lease.Client, PortalProbeIndex(portal, lease.PortalProbeStart, lease.Probe))
                    : DoorProbe(lease.Aim.Actor, lease.Client, lease.Probe);
                if (next == lease.Staged || !SafeTravelPointer(next, lease.Client)
                    || (lease.MissedPortalProbes != null && lease.MissedPortalProbes.Contains(next))) continue;
                MoveTravelProbe(lease, next, gameTick);
                TravelLog((portal != null ? "portal-probe" : "door-probe") + " press=" + lease.Press
                    + " actor=" + lease.Aim.Actor.AcdId + " probe=" + lease.Probe + " cursor=" + next);
                return true;
            }
            return false;
        }

        private void MoveTravelProbe(CursorLease lease, Point point, int gameTick)
        {
            keyboardHook?.SetPortalMouseTarget(lease.Id, point);
            Cursor.Position = point;
            lease.Staged = point;
            lease.Tick = gameTick;
            lease.CursorMovedByUs = true;
            lease.PortalProbeRestaged = false;
            lease.PortalStableRestages = 0;
        }

        private void RememberFailedTravelHover(CursorLease lease, int portalDelay = PortalProbeRetryMs)
        {
            if (lease.Aim.Actor is IPortal portal && (lease.Aim.PortalApproach || lease.Aim.Action == TravelAction.Portal))
            {
                if (lease.Aim.PortalApproach)
                {
                    FinishPortalApproach(portal.AcdId, lease.Goal, false);
                    return;
                }
                int nextProbe = PortalProbeIndex(portal, lease.PortalProbeStart, lease.Probe + 1);
                SchedulePortalRetry(portal.AcdId, lease.Origin, nextProbe, portalDelay, NowMs());
            }
            else if (lease.Aim.DoorStrike) struckDoor = lease.Aim.Actor.AcdId;
            else if (lease.Aim.Actor != null) MarkTravelDoorFailed(lease.Aim.Actor.AcdId, lease.Origin, lease.Original);
            else
            {
                failedSteerFrom = Hud.Window.CreateWorldCoordinate(lease.Origin.X, lease.Origin.Y, lease.Origin.Z);
                failedSteerAim = lease.Original;
            }
        }

        private void SchedulePortalRetry(uint portal, TravelPosition from, int probe, int delay, int now)
        {
            if (portalRoute != null && portalRoute.Actor == portal && portalRoute.Phase == PortalPhase.Hover)
                portalRoute.Phase = PortalPhase.Evaluate;
            failedPortal = portal;
            failedPortalFrom = from;
            failedPortalProbe = probe;
            failedPortalAt = now;
            failedPortalDelay = delay;
            TravelLog("portal-retry-scheduled actor=" + portal + " probe=" + probe + " delayMs=" + delay);
        }

        private bool PortalRetryCoolingDown(uint portal, TravelPosition from, int now)
        {
            return portal == failedPortal && unchecked(now - failedPortalAt) < failedPortalDelay
                && TravelPositionNear(from, failedPortalFrom, 3f, 1.5f);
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
                        portalClickFrom = travelCursor.Origin;
                        if (failedPortal == portal.AcdId) failedPortal = 0;
                        portalRetryPending = portalRetryStalled = false;
                        if (portalRoute != null && portalRoute.Actor == portal.AcdId) portalRoute.Phase = PortalPhase.Evaluate;
                        portalClickWorld = travelCursor.World;
                        portalClickArea = travelCursor.Area;
                        portalClickPointer = travelCursor.Staged;
                        portalClickAnchor = travelCursor.PortalAnchor;
                        portalSeenAt = NowMs();
                        portalCommittedFromClick = true;
                        portalOutcomeReported = false;
                    }
                    else RememberFailedTravelHover(travelCursor);
                    TravelLog("portal-send actor=" + travelCursor.Aim.Actor.AcdId + " accepted=" + status.Sent
                        + " press=" + status.Press + " walk=" + travelCursor.Aim.PortalWalk + " attempt=" + portalClickAttempts);
                    FinishTravelCursor(!status.Sent && !loading);
                }
            }
            if (portalCommittedFromClick && !portalOutcomeReported && !loading && me != null
                && (me.WorldId != portalClickWorld || (me.SnoArea != null && me.SnoArea.Sno != portalClickArea)))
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
            walkPosition = walkOrigin = lease.Origin;
            walkAimPointer = lease.Original;
            walkProgressAt = walkStarted = NowMs();
        }

        private bool TravelWalkOwnsMovement(IPlayer me, IWorldCoordinate from, Point raw, Rectangle client, int now,
            Snapshot snap, TravelStatus status, out IActor approachedDoor)
        {
            approachedDoor = null;
            var walk = walkingAim;
            if (walk == null) return false;
            var position = SampleTravelPosition(from);
            uint acd = walk.Actor.AcdId;
            if (walk.PortalApproach)
            {
                var portal = LivePortal(walk.Actor, me);
                bool live = UseAimedLevelPortals && portal != null;
                bool arrived = TravelPositionNear(position, walkGoal, 2.5f, 2f)
                    && walkOrigin.Known && walkOrigin.DistanceTo(position) >= 2f;
                if (live && !arrived && portalRoute?.Actor == acd && status.Funded && status.GeometryReady
                    && from.XYDistanceTo(walk.Landing) >= 8f && TryTravelMap(snap.GameTick, snap.World)
                    && PortalMoveAim(portal, from, walk.Landing, snap, true, client, portalRoute)?.Action == TravelAction.Dash)
                {
                    portalRoute.Goal = walk.Landing;
                    portalRoute.Alternate = true;
                    walkingAim = null;
                    lastPlanFrom = null;
                    TravelLog("portal-walk-upgrade actor=" + acd + " state=dash-ready");
                    return false;
                }
                if (live && !arrived && ObserveTravelWalkProgress(position, now)) return true;
                walkingAim = null;
                lastPlanFrom = null;
                if (live) FinishPortalApproach(acd, walkGoal, arrived);
                TravelLog("portal-walk-result actor=" + acd + " reason=" + (!live ? "cancelled" : arrived ? "finished" : "stalled"));
                return false;
            }
            IActor door = null;
            foreach (var actor in Hud.Game.Actors)
                if (actor != null && actor.AcdId == acd && IsClosedTravelDoor(actor, me.WorldId))
                { door = actor; break; }
            bool keepsAim = OpenTravelDoors && door != null && (walk.PortalOwned || NearPointer(raw, walkAimPointer, PortalAimRadius(client.Width)));
            bool inReach = keepsAim && DoorInEngageRange(door, me, from)
                && from.XYDistanceTo(door.FloorCoordinate) <= DoorReach(door);
            if (inReach && walk.Action == TravelAction.Walk) approachedDoor = door;
            bool finished = !keepsAim || (walk.Action == TravelAction.Walk
                && (inReach || TravelPositionNear(position, walkGoal, 2.5f, 2f)));
            if (!finished && ObserveTravelWalkProgress(position, now)) return true;
            if (!finished) MarkTravelDoorFailed(acd, position, raw);
            walkingAim = null;
            lastPlanFrom = null;
            if (walk.PortalOwned) portalSeenAt = now;
            return false;
        }

        private bool ObserveTravelWalkProgress(TravelPosition position, int now)
        {
            if (position.DistanceTo(walkPosition) >= 0.8f || Math.Abs(position.Z - walkPosition.Z) >= 0.75f)
            {
                if (!walkingAim.PortalApproach || position.DistanceTo(walkGoal) < walkPosition.DistanceTo(walkGoal)
                    || Math.Abs(position.Z - walkGoal.Z) < Math.Abs(walkPosition.Z - walkGoal.Z)) walkProgressAt = now;
                walkPosition = position;
            }
            return unchecked(now - walkProgressAt) < WalkProgressMs && unchecked(now - walkStarted) < 6500;
        }

        private void MarkTravelDoorFailed(uint actor, TravelPosition from, Point raw)
        {
            failedDoor = actor;
            failedDoorFrom = from;
            failedDoorAim = raw;
        }

        private static bool TravelDoorCanRearm(TravelPosition from, TravelPosition failedFrom, Point raw, Point failedAim)
        {
            return !NearPointer(raw, failedAim, 30)
                || (from.Known && failedFrom.Known && !TravelPositionNear(from, failedFrom, 3f, 1.5f));
        }

        private static bool RetryTravelDoor(bool inReach, bool damaged, int punches, bool retried)
        {
            return inReach && punches < 4 && (damaged || !retried);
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
            if (available && status.Press != 0 && ((UseAimedLevelPortals && IsTravelArea(me.SnoArea))
                || (OpenTravelDoors && IsTravelArea(me.SnoArea)))) hook.PreparePortalMouse();
            if (status.Consumed && travelCursor == null && !status.Busy)
            {
                bool safeSource = safeTravel && !inTown && !ownerBusy;
                bool dashReady = false;
                int warmNow = NowMs();
                if (safeSource && UseAimedLevelPortals && portalCommittedFromClick && travelWorld == snap.World
                    && travelFloor == snap.PortalArea && status.Press == travelPress && portalRoute != null
                    && (portalRoute.WarmAt == int.MinValue || unchecked(warmNow - portalRoute.WarmAt) >= PortalWarmMs)
                    && !KeyboardHookWorker.IsInputDown((int)Keys.LButton))
                {
                    var portal = FindClickedPortalForRetry(me, from, status.ArrivalReturn);
                    if (portal != null && portalRoute?.Actor == portal.AcdId && TryTravelMap(snap.GameTick, snap.World))
                    {
                        WarmPortalRoute(portal, from, portalRoute);
                        if (status.DashBudgeted && status.PortalClickReady && snap.DashAnimation == 0
                            && from.XYDistanceTo(portal.FloorCoordinate) > PortalClickRange
                            && MapTrue(PortalAccess(portal, from), "ok"))
                            dashReady = PortalDirectAim(portal, from, snap, client, portalRoute, true, false) != null;
                    }
                    else portalRoute.WarmAt = warmNow;
                }
                if (hook.UpdatePortalCarry(snap, safeSource, UseAimedLevelPortals, dashReady, out PortalSourceYield sourceYield) || safeSource || inTown)
                {
                    if (!safeSource) planBlocked = true;
                    status = hook.ReadTravel();
                    if (portalCommittedFromClick && !status.Consumed)
                    {
                        if (travelWorld == snap.World && travelFloor == snap.PortalArea)
                        {
                            bool sameHold = status.Press != 0 && status.Press == travelPress;
                            if (!safeTravel || inTown || !UseAimedLevelPortals || !sameHold ||
                                !TryRearmClickedPortal(me, from, status.ArrivalReturn, NowMs(), sourceYield))
                                ClearPortalCommitment();
                        }
                        portalCommittedFromClick = false;
                    }
                }
            }
            bool safePortalProbe = safeTravel && !inTown && UseAimedLevelPortals && !status.Consumed;
            if (deferredPortalProbe != null || (ownerBusy && travelCursor?.Aim.Action == TravelAction.Portal))
            {
                int probeNow = NowMs();
                safePortalProbe &= !KeyboardHookWorker.IsInputDown((int)Keys.LButton);
                if (deferredPortalProbe != null && (!safePortalProbe
                    || !CanResumePortalProbe(deferredPortalProbe, me, snap, status, client, probeNow)))
                {
                    if (safePortalProbe && status.Press == deferredPortalProbe.Press && snap.World == deferredPortalProbe.World
                        && snap.Area == deferredPortalProbe.Area)
                        RememberFailedTravelHover(deferredPortalProbe, 0);
                    deferredPortalProbe = null;
                }
                if (safePortalProbe && ownerBusy && !status.Busy
                    && CanResumePortalProbe(travelCursor, me, snap, status, client, probeNow))
                {
                    hook.SetTravelCommand(status.Press, true, null);
                    status = hook.ReadTravel();
                    if (!status.Busy && status.Issued != travelCursor.Id && status.Press == travelCursor.Press)
                    {
                        deferredPortalProbe = travelCursor;
                        TravelLog("portal-probe-yield press=" + status.Press + " actor=" + travelCursor.Aim.Actor.AcdId
                            + " probe=" + travelCursor.Probe);
                        FinishTravelCursor(true);
                    }
                    return;
                }
                if (ownerBusy && deferredPortalProbe != null)
                {
                    hook.SetTravelCommand(status.Press, true, null);
                    return;
                }
            }
            bool active = available && status.Press != 0 && !status.Consumed;
            if (!active)
            {
                if (!safeTravel || inTown || !UseAimedLevelPortals || status.Press == 0)
                    ClearPortalCommitment();
                if (inTown)
                {
                    planBlocked = false;
                    planAim = null;
                }
                hook.SetTravelCommand(status.Press,
                    status.Press != 0 && (TravelAssistMode != 0 || OpenTravelDoors || UseAimedLevelPortals) && planBlocked, null);
                if (!status.Busy)
                {
                    if (travelCursor?.Aim.Action == TravelAction.Portal)
                        TravelLog("portal-probe-interrupted press=" + travelCursor.Press + " held=" + (status.Press != 0)
                            + " safe=" + safeTravel + " ownerBusy=" + ownerBusy);
                    FinishTravelCursor(true);
                }
                return;
            }
            if (travelPress != status.Press || travelArea != area || travelWorld != snap.World || travelFloor != snap.PortalArea)
            {
                if (status.Busy) return;
                FinishTravelCursor(true);
                deferredPortalProbe = null;
                watchedFrom = blockedFrom = mapWallFrom = lastPlanFrom = null;
                recoveryWallBlock = false;
                triedDoor = failedDoor = failedPortal = struckDoor = retriedDoor = punchDoor = 0;
                landingPortal = committedPortal = portalClickedActor = 0;
                portalRoute = null;
                portalClickAttempts = 0;
                portalMotionOrigin = SampleTravelPosition(null);
                portalMotionAt = int.MinValue;
                portalSeenAt = portalActorScanAt = portalHintScanAt = portalApproachScanAt = int.MinValue;
                portalRetryPending = portalRetryStalled = false;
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
                travelFloor = snap.PortalArea;
                travelTick = unchecked(snap.GameTick - 1);
            }
            if (travelTick == snap.GameTick) return;
            travelTick = snap.GameTick;
            if (UseAimedLevelPortals) ObservePortalMotion(from, NowMs());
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
            if (pointerMode == TravelPointerMode.Blocked && !UseAimedLevelPortals)
            {
                ClearPortalCommitment();
                ReportTravelWait(status.Press, "raw-pointer-blocked");
                hook.SetTravelCommand(status.Press, true, null);
                return;
            }
            bool nativeOnly = pointerMode == TravelPointerMode.Native;
            if (failedDoor != 0 && TravelDoorCanRearm(SampleTravelPosition(from), failedDoorFrom, raw, failedDoorAim))
            {
                TravelLog("door-result actor=" + failedDoor + " state=rearmed-after-input");
                travelDoorHops.Remove(failedDoor);
                if (struckDoor == failedDoor) struckDoor = 0;
                if (retriedDoor == failedDoor) retriedDoor = 0;
                if (punchDoor == failedDoor) { punchDoor = 0; doorPunches = 0; }
                failedDoor = 0;
                lastPlanFrom = null;
            }

            if (travelLandingPending && landingPortal != 0 && !status.GeometryReady)
            {
                var portal = FindPendingPortalStage(me, from, status.ArrivalReturn, NowMs());
                if (portal != null && portalRoute?.Actor == portal.AcdId && TryTravelMap(snap.GameTick, snap.World))
                    WarmPortalRoute(portal, from, portalRoute);
                hook.SetTravelCommand(status.Press, true, null);
                ReportTravelWait(status.Press, "portal-await-landing");
                return;
            }
            if (travelLandingPending && status.GeometryReady)
            {
                var current = SampleTravelPosition(from);
                bool arrived = TravelArrived(lastTravelOrigin, lastTravelLanding, current);
                if (landingPortal != 0)
                    FinishPortalApproach(landingPortal, lastTravelLanding, arrived);
                else if (!arrived)
                {
                    if (lastTravelDoor != 0) MarkTravelDoorFailed(lastTravelDoor, current, raw);
                    else if (current.DistanceTo(lastTravelOrigin) <= 3f)
                    {
                        if (NearPointer(raw, failedSteerAim, 18))
                            failedSteerFrom = from.Offset(0, 0, 0);
                    }
                }
                TravelLog("landing press=" + status.Press + " arrived=" + arrived + " door=" + lastTravelDoor
                    + " origin=" + lastTravelOrigin + " current=" + current + " expected=" + lastTravelLanding);
                travelLandingPending = false;
                landingPortal = 0;
                lastPlanFrom = null;
            }
            if (TravelWalkOwnsMovement(me, from, raw, client, NowMs(), snap, status, out IActor approachedDoor))
            {
                ReportTravelWait(status.Press, walkingAim.PortalApproach ? "portal-walk-approach" : "door-walk");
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
                    blockedFrom = mapWallFrom = failedSteerFrom = lastPlanFrom = null;
                    recoveryWallBlock = false;
                }
                else if (unchecked(NowMs() - doorActedAt) >= DoorOpenRetryMs)
                {
                    bool breakable = BreakableTravelDoor(closed);
                    bool damaged = breakable && closed.Hitpoints < doorHealthBefore;
                    bool inReach = from.XYDistanceTo(closed.FloorCoordinate) <= DoorReach(closed);
                    bool retry = triedDoor != failedDoor
                        && RetryTravelDoor(inReach, damaged, punchDoor == triedDoor ? doorPunches : 0, triedDoor == retriedDoor);
                    if (retry && !damaged) retriedDoor = triedDoor;
                    if (!retry) MarkTravelDoorFailed(triedDoor, SampleTravelPosition(from), raw);
                    TravelLog("door-result actor=" + triedDoor + " state=" + (retry ? "retry" : "stalled")
                        + " damaged=" + damaged + " punches=" + doorPunches);
                    triedDoor = 0;
                    lastPlanFrom = null;
                }
                else
                {
                    hook.SetTravelCommand(status.Press, true, null);
                    ReportTravelWait(status.Press, "door-confirmation");
                    return;
                }
            }
            PlanTravel(me, snap, status, raw, client, pointerMode, approachedDoor);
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
            bool keepPortalPause = planBlocked && (portalProbe || aim.PortalApproach || aim.PortalOwned);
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
            if (aim.PortalHints != null) staged = aim.PortalHints[0];
            var resumeProbe = aimedPortal != null && SameActor(aimedPortal, deferredPortalProbe?.Aim.Actor)
                ? deferredPortalProbe : null;
            bool existingPortalHover = ExactPortalHoverAt(aimedPortal, raw, client);
            int probeStart = resumeProbe != null
                ? PortalProbeIndex(aimedPortal, resumeProbe.PortalProbeStart, resumeProbe.Probe)
                : aimedPortal != null && failedPortal == aimedPortal.AcdId
                    ? PortalProbeIndex(aimedPortal, failedPortalProbe, 0)
                    : aimedPortal != null && portalRetryPending && portalClickedActor == aimedPortal.AcdId
                        ? PortalProbeCount(aimedPortal) - 1 : 0;
            if (aimedPortal != null)
            {
                staged = existingPortalHover ? raw : PortalProbe(aimedPortal, client, probeStart);
                int count = PortalProbeCount(aimedPortal);
                while (!SafeTravelPointer(staged, client) && ++probe < count)
                    staged = PortalProbe(aimedPortal, client, PortalProbeIndex(aimedPortal, probeStart, probe));
                if (probe >= count)
                {
                    SchedulePortalRetry(aimedPortal.AcdId, SampleTravelPosition(from),
                        PortalProbeIndex(aimedPortal, probeStart, 1), PortalProbeRetryMs, now);
                    deferredPortalProbe = null;
                    hook.SetTravelCommand(status.Press, true, null);
                    ReportTravelWait(status.Press, "portal-stage-no-safe-probe");
                    return;
                }
            }
            else if (doorInteraction || aim.DoorStrike)
            {
                staged = existingDoorHover || (aim.DoorStrike && SameActor(aim.Actor, Hud.Game.SelectedActor))
                    ? raw : DoorProbe(aim.Actor, client, probe);
                while (!SafeTravelPointer(staged, client) && ++probe < HoverOffsets.Length + DoorBaseProbeCount)
                    staged = DoorProbe(aim.Actor, client, probe);
            }
            IntPtr window = KeyboardHookWorker.ActiveWindow();
            Point currentPointer = Cursor.Position;
            bool safeStaged = client.Contains(staged) && SafeTravelPointer(staged, client);
            bool matchingClient = safeStaged && KeyboardHookWorker.ClientMatches(window, client);
            if (!safeStaged || !matchingClient || !TravelStagePointerReady(raw, currentPointer, client, portalProbe, aim.PortalOwned))
            {
                hook.SetTravelCommand(status.Press, keepPortalPause || (planBlocked && currentPointer == raw), null);
                ReportTravelWait(status.Press, !keepPortalPause ? "viewport-or-pointer-moved" :
                    !safeStaged ? "portal-stage-unsafe-probe" : !matchingClient ? "portal-stage-client-changed" : "portal-stage-pointer-moved");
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
            currentPointer = Cursor.Position;
            bool pointerReady = TravelStagePointerReady(raw, currentPointer, client, portalProbe, aim.PortalOwned);
            if (status.Press != travelPress || status.DashDown || status.Busy || !pointerReady
                || (portalProbe && KeyboardHookWorker.IsInputDown((int)Keys.LButton)))
            {
                if (releaseTravelCursor != null) releaseTravelCursor(TravelOwner, TravelClaim, ClaimCursor);
                if (!pointerReady) hook.SetTravelCommand(status.Press, keepPortalPause, null);
                return;
            }
            if (resumeProbe != null && !PortalProbeWithinTime(NowMs(), resumeProbe.Started))
            {
                if (releaseTravelCursor != null) releaseTravelCursor(TravelOwner, TravelClaim, ClaimCursor);
                RememberFailedTravelHover(resumeProbe, 0);
                deferredPortalProbe = null;
                hook.SetTravelCommand(status.Press, true, null);
                return;
            }
            // A borrowed point must earn a fresh hover when the user moved during staging.
            existingPortalHover &= currentPointer == raw;
            bool existingActionHover = existingPortalHover || existingDoorHover;
            if (aim.Action == TravelAction.Punch || aim.DoorStrike) doorHealthBefore = aim.Actor.Hitpoints;
            if (aim.PortalDirect && portalRoute?.Actor == aim.Actor.AcdId) portalRoute.DirectTried = true;
            travelCursor = new CursorLease
            {
                Aim = aim, Client = client, Window = window, Original = currentPointer, Staged = staged, Press = status.Press,
                Origin = SampleTravelPosition(from), Goal = SampleTravelPosition(pos), CursorMovedByUs = staged != currentPointer,
                Tick = existingActionHover ? unchecked(snap.GameTick - 1) : snap.GameTick,
                PortalAnchor = aimedPortal == null ? Point.Empty : ProjectTravel(pos, client),
                MissedPortalProbes = portalProbe ? new HashSet<Point>() : null,
                Started = resumeProbe?.Started ?? now, Id = ++travelId,
                World = snap.World, Area = area, Probe = probe, PortalProbeStart = probeStart
            };
            if (aimedPortal != null || aim.PortalApproach || doorInteraction)
            {
                bool mouseHeld = hook.BeginPortalMouseHold(status.Press, travelCursor.Id, window, staged,
                    unchecked(travelCursor.Started + (aimedPortal != null ? PortalProbeMs : doorInteraction ? DoorHoverMs : 160)));
                if (!mouseHeld && (aimedPortal != null || aim.PortalApproach || aim.PortalOwned))
                {
                    FinishTravelCursor(false);
                    hook.SetTravelCommand(status.Press, true, null);
                    ReportTravelWait(status.Press, "portal-mouse-await-owner");
                    return;
                }
            }
            if (resumeProbe != null)
            {
                deferredPortalProbe = null;
                TravelLog("portal-probe-resumed press=" + status.Press + " actor=" + aimedPortal.AcdId
                    + " probe=" + PortalProbeIndex(aimedPortal, probeStart, probe) + " existingHover=" + existingPortalHover);
            }
            if (staged != currentPointer)
            {
                Cursor.Position = staged;
                if (portalProbe)
                    TravelLog("portal-cursor press=" + status.Press + " actor=" + (aimedPortal?.AcdId ?? 0)
                        + " reason=staged from=" + currentPointer + " target=" + staged
                        + " actual=" + Cursor.Position + " hud=" + Hud.Window.CursorX + "," + Hud.Window.CursorY);
            }
            ReportTravelWait(status.Press, null);
            TravelLog("stage press=" + status.Press + " action=" + aim.Action + " spirit=" + snap.SpiritX100 / 100f
                + " charges=" + snap.Charges + " actor=" + (aim.Actor == null ? 0 : aim.Actor.AcdId)
                + " origin=" + from.ToStringCompact() + " goal=" + pos.ToStringCompact() + " raw=" + currentPointer + " staged=" + staged
                + (aim.PortalApproach ? " route-clearance=" + aim.PortalClearance + " escape=" + aim.PortalEscape
                    + " directUnknown=" + aim.PortalDirect : string.Empty)
                + (aimedPortal == null ? string.Empty : " attempt=" + (aimedPortal.AcdId == portalClickedActor ? portalClickAttempts + 1 : 1)
                    + " probe=" + PortalProbeIndex(aimedPortal, probeStart, probe) + " existingHover=" + existingPortalHover));
            if (existingActionHover) AdvanceTravelCursor(me, snap, status, travelCursor);
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportUnfundedPortalScan(TravelStatus status, Snapshot snap, IWorldCoordinate from,
            Point raw, TravelPointerMode mode, int now)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            if (unchecked(now - portalScanReportAt) < 350) return;
            portalScanReportAt = now;
            TravelLog("portal-scan press=" + status.Press + " heldMs=" + status.HeldMs
                + " charges=" + snap.Charges + " spirit=" + (snap.SpiritX100 / 100f).ToString("F2")
                + " from=" + SampleTravelPosition(from) + " cursor=" + raw + " pointerMode=" + mode
                + " geometryReady=" + status.GeometryReady + " clickReady=" + status.PortalClickReady);
#endif
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportPortalSnapshot(IPortal portal, IWorldCoordinate from, Point raw, Rectangle client,
            TravelPointerMode pointerMode, TravelStatus status, Snapshot snap, int now)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            if (portalSnapshotActor == portal.AcdId && unchecked(now - portalSnapshotAt) < 200) return;
            portalSnapshotActor = portal.AcdId;
            portalSnapshotAt = now;
            var center = portal.FloorCoordinate;
            TravelLog("portal-snapshot press=" + status.Press + " actor=" + portal.AcdId + " from=" + SampleTravelPosition(from)
                + " goal=" + SampleTravelPosition(center) + " xy=" + from.XYDistanceTo(center).ToString("F2")
                + " dz=" + from.ZDiffTo(center).ToString("F2") + " cursor=" + raw + " pointerMode=" + pointerMode
                + " model=" + PortalModelPoint(portal, client) + " floor=" + ProjectTravel(center, client)
                + " collision=" + (ValidTravelPoint(portal.CollisionCoordinate) ? ProjectTravel(portal.CollisionCoordinate, client).ToString() : "unknown")
                + " hover=" + Hud.Game.SelectedActor?.AcdId + " item=" + (Hud.Inventory.HoveredItem != null)
                + " phase=" + portalRoute?.Phase + " attempts=" + portalClickAttempts + " stalled=" + portalRetryStalled + " probeFailure=" + (failedPortal == portal.AcdId)
                + " heldMs=" + status.HeldMs + " charges=" + snap.Charges + " spirit=" + (snap.SpiritX100 / 100f).ToString("F2")
                + " funded=" + status.Funded + " budgeted=" + status.DashBudgeted
                + " geometryReady=" + status.GeometryReady + " clickReady=" + status.PortalClickReady
                + " directTried=" + portalRoute?.DirectTried
                + " dashDown=" + status.DashDown + " busy=" + status.Busy + " escapes=" + portalRoute?.EscapeVisited.Count);
#endif
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportPortalRoute(IPortal portal, IWorldCoordinate from, IWorldCoordinate goal,
            Dictionary<string, object> result, string phase)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            int now = NowMs();
            if (phase == "access-blocked")
            {
                if (unchecked(now - portalAccessReportAt) < 200) return;
                portalAccessReportAt = now;
            }
            if (portalRouteReportActor == portal.AcdId && unchecked(now - portalRouteReportAt) < 100
                && (portalRouteReportPhase == phase || phase.EndsWith("Pending", StringComparison.Ordinal))) return;
            portalRouteReportPhase = phase;
            portalRouteReportActor = portal.AcdId;
            portalRouteReportAt = now;
            TravelLog("portal-route actor=" + portal.AcdId + " phase=" + phase + " reason=" + TravelValue(result, "reason")
                + " from=" + SampleTravelPosition(from) + " goal=" + SampleTravelPosition(goal)
                + " waypoint=" + SampleTravelPosition(TravelWaypoint(result)) + " door=" + TravelValue(result, "doorAcd")
                + " candidate=" + portalRoute.Candidate + " hops=" + portalRoute.Hops + " rejected=" + portalRoute.Rejected.Count);
#endif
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
        private void ReportPortalSource(int press, uint actor, string source)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            if (press == 0 || (portalSourcePress == press && portalSourceActor == actor)) return;
            portalSourcePress = press;
            portalSourceActor = actor;
            TravelLog("portal-source press=" + press + " actor=" + actor + " source=" + source);
#endif
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportPortalCandidate(int press, IPortal portal, Point pointer, string reason)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            if (press == 0) return;
            if (portalCandidatePress != press)
            {
                portalCandidatePress = press;
                portalCandidateReasons.Clear();
            }
            uint actor = portal?.AcdId ?? 0;
            if (portalCandidateReasons.TryGetValue(actor, out var previous) ? previous == reason : portalCandidateReasons.Count >= 16)
                return;
            portalCandidateReasons[actor] = reason;
            TravelLog("portal-candidate press=" + press + " actor=" + actor + " rejected=" + reason + " raw=" + pointer
                + (portal == null ? string.Empty : " from=" + SampleTravelPosition(Hud.Game.Me?.FloorCoordinate)
                    + " goal=" + SampleTravelPosition(portal.FloorCoordinate) + " xy=" + SampleTravelPosition(Hud.Game.Me?.FloorCoordinate)
                        .DistanceTo(SampleTravelPosition(portal.FloorCoordinate)).ToString("F2")));
#endif
        }

        [Conditional("MONKDASH_TRAVEL_DIAGNOSTIC")]
        private void ReportTravelWait(int press, string reason)
        {
#if MONKDASH_TRAVEL_DIAGNOSTIC
            if (reason == lastTravelWait && press == lastTravelWaitPress) return;
            lastTravelWait = reason;
            lastTravelWaitPress = press;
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
            private const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_MOUSEMOVE = 0x200, WM_INSTALL_MOUSE_HOOK = 0x8001;
            private const uint INPUT_MOUSE = 0, LLMHF_INJECTED = 1;
            private const int WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
            private const uint LLKHF_INJECTED = 0x10, INPUT_KEYBOARD = 1;
            private const uint KEYEVENTF_EXTENDEDKEY = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_SCANCODE = 8;

            private static readonly int InputSize = Marshal.SizeOf(typeof(INPUT));

            private readonly Func<Snapshot> getSnapshot;
            private readonly Func<bool> armed;
            private const float HeldSpiritMargin = 0.5f, RecoverySpiritMargin = 0.15f;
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
            private volatile bool mouseHookReady;
            private volatile int portalMouseLease;
            private IntPtr portalMouseWindow;
            private Point portalMouseTarget;
            private int portalMousePress, portalMouseDeadline;
#if MONKDASH_TRAVEL_DIAGNOSTIC
            private int portalMouseBlockedMoves;
#endif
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
            private int pendingTravelUp;
            private uint pendingTravelScan;
            private TravelRelease travelRelease;
            private bool travelCommitted;
            private bool travelPause, travelResume, travelReserveLocked, travelBusy, travelSent, normalSendBusy;
            private TravelCommand travelCommand;


            private sealed class PortalCarry
            {
                public int Press, InputCode, Started, FromCharges, ProgressAt;
                public int IdleSince = int.MinValue, ArrivalTick, ArrivalSamples;
                public uint ArrivalWorld;
                public PortalLocation Source, Destination;
                public bool Released, ReserveLocked, Draining, Walking, Moved;
                public TravelPosition Position, Goal, IdlePosition;
                public double BestDistance = double.PositiveInfinity;
            }

            private PortalCarry portalCarry;
            private PortalLocation arrivalReturn;
            private int arrivalDrainUntil = int.MinValue;

            private bool PortalDrainGuard(int now)
            {
                return arrivalDrainUntil != int.MinValue && unchecked(arrivalDrainUntil - now) > 0;
            }

            private static int PortalCarryRetryMs(PortalCarry carry, Snapshot snap, bool near)
            {
                if (near) return carry.Moved ? PortalArrivalSettleMs : PortalClickStartMs;
                bool stationary = carry.Moved && snap.DashAnimation == 0 && carry.IdleSince != int.MinValue
                    && unchecked(snap.Tick - carry.IdleSince) >= PortalStationaryMs
                    && snap.TravelLocation.Known && carry.Goal.Known
                    && snap.TravelLocation.DistanceTo(carry.Goal) > 10f;
                return stationary ? PortalStationaryMs : carry.Moved ? PortalClickProgressMs
                    : carry.Walking ? PortalWalkStartMs : PortalClickStartMs;
            }

            private static bool ConfirmPortalWorld(PortalCarry carry, Snapshot snap)
            {
                if (snap.World == 0 || snap.World == carry.Source.World || !snap.TravelLocation.Known || snap.DashAnimation != 0)
                {
                    carry.ArrivalSamples = 0;
                    return false;
                }
                if (carry.ArrivalWorld != snap.World || carry.ArrivalSamples == 0)
                {
                    carry.ArrivalWorld = snap.World;
                    carry.ArrivalTick = snap.GameTick;
                    carry.ArrivalSamples = 1;
                }
                else if (unchecked(snap.GameTick - carry.ArrivalTick) > 0)
                {
                    carry.ArrivalTick = snap.GameTick;
                    carry.ArrivalSamples++;
                }
                return carry.ArrivalSamples >= 2;
            }

            public bool UpdatePortalCarry(Snapshot snap, bool safe, bool enabled, bool dashReady, out PortalSourceYield sourceYield)
            {
                sourceYield = PortalSourceYield.None;
                lock (sync)
                {
                    var carry = portalCarry;
                    if (carry == null || snap == null) return false;
                    if (!carry.Released || nativeHold != null || travelBusy || normalSendBusy ||
                        pendingTravelUp != 0 || awaitingRelease) return false;

                    int now = NowMs();
                    var current = new PortalLocation(snap.World, snap.PortalArea);
                    bool sameSource = current.World == carry.Source.World && current.Area == carry.Source.Area;
                    bool samePress = carry.Press == pressSequence && physicalDown && capturedPress
                        && pressCode == carry.InputCode && snap.InputCode == carry.InputCode;
                    bool fresh = IsFreshNativeHoldSnapshot(snap, now);
                    bool expired = unchecked(now - carry.Started) >= (carry.Walking ? PortalWalkCarryMs : PortalCarryMs);
                    int noProgressMs = unchecked(now - carry.ProgressAt);
                    bool reachedPortal = PortalPositionNear(snap.TravelLocation, carry.Goal, PortalReclickRange);
                    int retryMs = PortalCarryRetryMs(carry, snap, reachedPortal);
                    double distance = snap.TravelLocation.Known && carry.Goal.Known
                        ? snap.TravelLocation.DistanceTo(carry.Goal) : double.NaN;
                    bool overshot = sameSource && snap.DashAnimation == 0 && carry.BestDistance <= PortalClickRange
                        && distance > PortalEngageRange && distance - carry.BestDistance >= 40f;
                    bool stalled = carry.ProgressAt != 0 && noProgressMs >= retryMs;
                    if (!samePress)
                    {
                        portalCarry = null;
                        travelPause = false;
                        travelCommand = null;
                        return false;
                    }
                    if (!fresh) return false;
                    if (snap.InTown)
                    {
                        portalCarry = null;
                        travelPause = false;
                        travelCommand = null;
                        physicalHeld = false;
                        TravelWorkerLog("portal-carry state=town-arrived press=" + pressSequence);
                        return false;
                    }
                    if (!safe)
                    {
                        if (!expired) return false;
                        portalCarry = null;
                        ResumeAfterPortal(snap, carry, now);
                        if (!sameSource) arrivalReturn = carry.Source;
                        // Keep the held press armed, with input paused until the HUD has a safe plan.
                        travelPause = true;
                        TravelWorkerLog("portal-carry state=expired-unsafe press=" + pressSequence);
                        return true;
                    }
                    bool arrived = ArrivedAtPortalDestination(carry.Source, carry.Destination, current)
                        || ConfirmPortalWorld(carry, snap);
                    bool upgrade = sameSource && enabled && carry.Walking && dashReady && !reachedPortal
                        && snap.DashAnimation == 0 && unchecked(now - carry.Started) >= RecoveryObservationMs
                        && CanBudgetTravelDash(snap, now);
                    if (enabled && !arrived && !expired && !(sameSource && (stalled || overshot || upgrade))) return false;

                    portalCarry = null;
                    ResumeAfterPortal(snap, carry, now);
                    if (!sameSource) arrivalReturn = carry.Source;
                    // Only the next qualified HUD plan can issue input after a handoff.
                    travelPause = true;
                    if (sameSource && enabled)
                    {
                        if (upgrade) sourceYield = PortalSourceYield.DashAvailable;
                        else if (stalled || overshot)
                            sourceYield = reachedPortal ? PortalSourceYield.InClickRange : PortalSourceYield.StalledOutsideRange;
                        TravelWorkerLog("portal-result state=source-yield press=" + pressSequence
                            + " moved=" + carry.Moved + " reachedPortal=" + reachedPortal + " noProgressMs=" + noProgressMs
                            + " retryMs=" + retryMs + " dashUpgrade=" + upgrade
                            + " overshot=" + overshot + " xy=" + distance.ToString("F2"));
                    }
                    else
                        TravelWorkerLog("portal-carry state=" + (arrived ? "resumed" : "returned-to-travel")
                            + " press=" + pressSequence + " floor=" + snap.PortalArea + " reserve=" + travelReserveLocked
                            + " worldConfirmed=" + (carry.ArrivalSamples >= 2));
                    signal.Set();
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
                        ArrivalReturn = arrivalReturn,
                        DashDown = nativeHold != null,
                        RecoveryBlockAim = snap?.WatchRecoveryWalls == true ? travelRelease?.RecoveryBlockAim : null,
                        RecoveryBlockOrigin = travelRelease == null ? default(TravelPosition) : travelRelease.RecoveryOrigin,
                        Busy = travelBusy || pendingTravelUp != 0 || awaitingRelease || normalSendBusy,
                        Funded = physicalHeld && CanFundTravel(snap, now),
                        DashBudgeted = physicalHeld && CanBudgetTravelDash(snap, now),
                        Sent = travelSent,
                        Consumed = portalCarry?.Press == pressSequence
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
                return !RecoveryBlockAwaitingHud(snap, now) && (TravelGeometryReady() || travelRelease.CanResumeNative(snap, now));
            }

            private bool RecoveryBlockAwaitingHud(Snapshot snap, int now)
            {
                return snap?.WatchRecoveryWalls == true && travelRelease?.NeedsRecoveryWallReview(snap, now) == true;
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
                    bool reviewed = travelRelease?.ReviewRecoveryBlock() == true;
                    bool changed = reviewed || travelPause != pause || (travelCommand == null && command != null);
                    travelForPress = press;
                    travelPause = pause;
                    travelCommand = command;
                    if (changed) signal.Set();
                }
            }

            private void RequestMouseHookLocked(int now)
            {
                if (mouseHookRequested || hookThreadId == 0 ||
                    (mouseHookRetryAt != int.MinValue && unchecked(now - mouseHookRetryAt) < 0)) return;
                mouseHookRequested = PostThreadMessage(hookThreadId, WM_INSTALL_MOUSE_HOOK, UIntPtr.Zero, IntPtr.Zero);
                if (!mouseHookRequested) mouseHookRetryAt = unchecked(now + 1000);
            }

            public void PreparePortalMouse()
            {
                if (mouseHookReady) return;
                lock (sync) RequestMouseHookLocked(NowMs());
            }

            public bool BeginPortalMouseHold(int press, int lease, IntPtr window, Point target, int deadline)
            {
                lock (sync)
                {
                    int now = NowMs();
                    if (!mouseHookReady || stopping || !physicalDown || !physicalHeld || press != pressSequence
                        || window == IntPtr.Zero || unchecked(deadline - now) <= 0) return false;
                    portalMouseWindow = window;
                    portalMouseTarget = target;
                    portalMousePress = press;
                    portalMouseDeadline = deadline;
                    portalMouseLease = lease;
#if MONKDASH_TRAVEL_DIAGNOSTIC
                    portalMouseBlockedMoves = 0;
#endif
                    TravelWorkerLog("portal-mouse press=" + press + " state=held");
                    return true;
                }
            }

            public void SetPortalMouseTarget(int lease, Point target)
            {
                if (portalMouseLease == 0) return;
                lock (sync)
                    if (portalMouseLease == lease) portalMouseTarget = target;
            }

            public void EndPortalMouseHold(int lease)
            {
                if (portalMouseLease == 0) return;
                lock (sync)
                    if (portalMouseLease == lease) EndPortalMouseHoldLocked();
            }

            private void EndPortalMouseHoldLocked()
            {
                if (portalMouseLease == 0) return;
                portalMouseLease = 0;
#if MONKDASH_TRAVEL_DIAGNOSTIC
                TravelWorkerLog("portal-mouse press=" + portalMousePress + " state=released blocked=" + portalMouseBlockedMoves);
#endif
            }

            private bool PortalMouseMoveShouldBeBlocked(IntPtr foreground, Point destination, int now)
            {
                if (portalMouseLease == 0 || stopping || !physicalDown || !physicalHeld || portalMousePress != pressSequence
                    || foreground != portalMouseWindow || unchecked(portalMouseDeadline - now) <= 0
                    || destination == portalMouseTarget || !armed()) return false;
                var snap = getSnapshot();
                return IsFreshNativeHoldSnapshot(snap, now) && unchecked(now - snap.Tick) >= 0;
            }

            private bool TryBlockPortalMouseMove(MSLLHOOKSTRUCT movement)
            {
                if ((movement.flags & LLMHF_INJECTED) != 0 || !Monitor.TryEnter(sync)) return false;
                try
                {
                    if (!PortalMouseMoveShouldBeBlocked(GetForegroundWindow(),
                        new Point(movement.pt.x, movement.pt.y), NowMs())) return false;
#if MONKDASH_TRAVEL_DIAGNOSTIC
                    portalMouseBlockedMoves++;
#endif
                    return true;
                }
                finally { Monitor.Exit(sync); }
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
                        && snap.SpiritX100 / 100f >= RecoverySpiritFloor(snap)));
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
                    if (portalCarry != null && !IsDiabloForeground())
                    {
                        portalCarry = null;
                        CancelGestureLocked();
                    }
                    if (!physicalHeld || (!TravelPausesHold() && portalCarry?.Press != pressSequence)) return false;
                    command = travelCommand;
                    snap = getSnapshot();
                    int now = NowMs();
                    if (portalCarry?.Press == pressSequence || command == null || command.Press != pressSequence ||
                        travelIssued == command.Id || awaitingRelease || snap == null ||
                        !(TravelGeometryReady() || (command.Action == TravelAction.Portal && TravelPortalClickReady(snap, now))
                            || (command.ReadyDoorHover &&
                            (command.Action == TravelAction.Punch || command.Action == TravelAction.Open)
                            && TravelNativeInputReady(snap, now))) ||
                        snap.World != command.World || snap.Area != command.Area ||
                        ((command.Action == TravelAction.Portal || command.Action == TravelAction.Open
                            || command.Action == TravelAction.Punch || command.PortalDirect)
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
                        // Every consumed click needs a source-side timeout, even with incomplete destination data.
                        portalCarry = new PortalCarry
                        {
                            Press = pressSequence, InputCode = snap.InputCode, Started = now,
                            Source = new PortalLocation(snap.World, snap.PortalArea), Destination = command.PortalDestination,
                            FromCharges = snap.Charges, Walking = command.PortalWalk,
                            ProgressAt = now, Position = snap.TravelLocation, IdlePosition = snap.TravelLocation, Goal = command.PortalGoal,
                            BestDistance = snap.TravelLocation.Known && command.PortalGoal.Known
                                ? snap.TravelLocation.DistanceTo(command.PortalGoal) : double.PositiveInfinity,
                            ReserveLocked = travelReserveLocked, Draining = snap.HasShenlong && (snap.SpiritDraining || PortalDrainGuard(now))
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
                    if (portalMouseLease == command.Id && (command.Action == TravelAction.Portal
                        || command.Action == TravelAction.Open || command.Action == TravelAction.Punch)) EndPortalMouseHoldLocked();
                    travelSent = down && released;
                    if (command.Action == TravelAction.Portal && portalCarry != null && portalCarry.Press == command.Press)
                    {
                        if (travelSent) portalCarry.Released = true;
                        else if (!down) portalCarry = null;
                    }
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
                    if (IsMouseInput(bindingCode)) RequestMouseHookLocked(snap.Tick);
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
                    if (portalCarry != null && snap.PortalArea == portalCarry.Source.Area && snap.World == portalCarry.Source.World)
                    {
                        portalCarry.ReserveLocked |= travelReserveLocked || snap.Charges < portalCarry.FromCharges;
                        portalCarry.Draining |= snap.SpiritDraining;
                        var current = snap.TravelLocation;
                        if (!current.Known || snap.DashAnimation != 0
                            || !TravelPositionNear(current, portalCarry.IdlePosition, 0.35f, 0.35f)
                            || snap.SampleGapMs > NativeHoldSnapshotMaxAgeMs)
                        {
                            portalCarry.IdleSince = int.MinValue;
                            portalCarry.IdlePosition = current;
                        }
                        else if (portalCarry.IdleSince == int.MinValue) portalCarry.IdleSince = snap.Tick;
                        if (current.Known && portalCarry.Goal.Known)
                            portalCarry.BestDistance = Math.Min(portalCarry.BestDistance, current.DistanceTo(portalCarry.Goal));
                        if (current.Known && !TravelPositionNear(current, portalCarry.Position, 0.8f, 0.75f))
                        {
                            // Only movement toward the portal extends the retry wait.
                            if (portalCarry.Position.Known && portalCarry.Goal.Known
                                && current.DistanceTo(portalCarry.Goal) < portalCarry.Position.DistanceTo(portalCarry.Goal))
                                portalCarry.ProgressAt = snap.Tick;
                            portalCarry.Position = current;
                            portalCarry.Moved = true;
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
                    {
                        if (recoveryLowSpiritX100 == int.MaxValue) recoveryReleaseAt = snap.Tick;
                        recoveryLowSpiritX100 = Math.Min(recoveryLowSpiritX100, snap.SpiritX100);
                    }
                    if (physicalHeld || manualTaps.Count != 0) signal.Set();
                }
            }

            private void CancelGestureLocked()
            {
                EndPortalMouseHoldLocked();
                physicalHeld = false;
                recoveryLowSpiritX100 = -1;
                manualTaps.Clear();
                manualRetryAt = int.MinValue;
            }

            private static int HoldCastBudget(Snapshot snap)
            {
                return NativeHoldCastBudget + (snap.FlyingDragon || snap.SampleGapMs >= SlowHoldSampleMs ? 1 : 0);
            }

            private bool DrainRisk(Snapshot snap, int now)
            {
                return snap.HasShenlong && (!snap.RecoveryDrainCleared || snap.SpiritDraining || PortalDrainGuard(now));
            }

            private float NativeHoldCutoff(Snapshot snap, int now)
            {
                float drain = DrainRisk(snap, now) ? ShenlongDrainStep : 0f;
                // Allow one additional drain tick while queued casts settle.
                if (snap.SpiritDraining) drain += ShenlongDrainStep;
                return Math.Max(minimumHeldSpirit, HoldCastBudget(snap) * snap.SpiritCost + HeldSpiritMargin + drain);
            }

            private static float RecoverySpiritFloor(Snapshot snap)
            {
                // Cover one drain tick during a recovery tap. Normal regeneration uses the live cost.
                return snap.SpiritCost + RecoverySpiritMargin + (snap.SpiritDraining ? ShenlongDrainStep : 0f);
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
                                if (hold.ReleaseReason != "travel") travelReserveLocked = true;
                                travelResume = !travelReserveLocked;
                                BeginRecovery(releaseSnapshot, nativeReleaseAt, needsGain: hold.ReleaseReason == "charge-spent");
                            }
                            TravelWorkerLog("dash-up reason=" + hold.ReleaseReason + " press=" + hold.Sequence);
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
                recoveryReleaseAt = releasedAt;
                recoveryNeedsGain = needsGain;
                // No matching release sample: anchor recovery on the next fresh HUD frame.
                recoveryLowSpiritX100 = baseline == null || latest == null || latest.InputCode != baseline.InputCode
                    || latest.World != baseline.World ? int.MaxValue : Math.Min(baseline.SpiritX100, latest.SpiritX100);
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
                if (RecoveryBlockAwaitingHud(snap, now) || (travelResume && !TravelNativeInputReady(snap, now)) ||
                    !IsFreshNativeHoldSnapshot(snap, now) || snap.Channeling || snap.Charges <= 0 || snap.DashAnimation == 1
                    || float.IsNaN(snap.SpiritCost) || float.IsInfinity(snap.SpiritCost) || snap.SpiritCost <= 0)
                    return false;
                if ((nativeReleaseAt != int.MinValue && unchecked(snap.Tick - nativeReleaseAt) < RecoveryObservationMs)
                    || (hasPulse && unchecked(snap.Tick - lastAt) < RecoveryObservationMs)) return false;
                // Budget one funded tap after the last input settles, even with one native charge left.
                // 충전이 하나 남아 있어도 이전 입력이 반영되고 공력이 충분하면 한 번 시전합니다.
                bool paid = travelRelease != null && travelRelease.RecoveryPaid(snap) && TravelNativeInputReady(snap, now);
                // Retain the original gain guard unless the previous payment is confirmed.
                int observation = recoveryNeedsGain && !paid ? TravelSettleMs : RecoveryObservationMs;
                return snap.SpiritX100 / 100f >= RecoverySpiritFloor(snap)
                    && (!pressSent || (recoveryLowSpiritX100 >= 0 && recoveryLowSpiritX100 != int.MaxValue
                        && unchecked(snap.Tick - recoveryReleaseAt) >= observation
                        && (!recoveryNeedsGain || paid || snap.SpiritX100 - recoveryLowSpiritX100 >= 100)));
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
                    if (portalCarry?.Press == pressSequence)
                    {
                        if (!gameFocused || !down) portalCarry = null;
                        if (!gameFocused) CancelGestureLocked();
                        if (down) return gameFocused;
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
                    arrivalReturn = default(PortalLocation);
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
                EndPortalMouseHoldLocked();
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
                    Point? recoveryAim = eligible && !manual && !continuous && snap.WatchRecoveryWalls
                        ? (Point?)Cursor.Position : null;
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
                            if (recoveryAim.HasValue && generation == sessionGeneration)
                                travelRelease.WatchRecoveryAim(recoveryAim.Value);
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
                            mouseHookReady = mouseHookHandle != IntPtr.Zero;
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
                    mouseHookReady = false;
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
                        if (message == WM_MOUSEMOVE)
                        {
                            if (portalMouseLease != 0 &&
                                TryBlockPortalMouseMove((MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT))))
                                return new IntPtr(1);
                            return CallNextHookEx(mouseHookHandle, nCode, wParam, lParam);
                        }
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

