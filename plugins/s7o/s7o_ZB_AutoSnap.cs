using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using SharpDX.DirectInput;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    /*
        ZB AutoSnap (clean)
        - Keeps the v1 one-shot cast feel: one SPACE edge -> one snap -> one spear
        - Unstacked elite leaders first, then forward in-lane elite leaders, then far trash/density once leaders are stacked
        - Revalidates course-correction targets against the current cone and stacked-pack suppression before casting
        - Solves one native RadiusBottom ray across elite leaders first, then density after leaders are stacked
        - Uses native validity filters: illusion, knockback immunity, elite affixes, obstacles / elite walls
        - Restores the cursor before restoring any paused Whirlwind input
        - Consumes SPACE while Urshi conversation/gem UI is visible so synthetic handoff input cannot cast Spear
        - One physical Space edge triggers one spear; no retry queue or repeat casting
    */
    public class s7o_ZB_AutoSnap : BasePlugin, IKeyEventHandler, IAfterCollectHandler, IInGameWorldPainter, INewAreaHandler
    {
        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private const byte VK_SHIFT = 0x10;


        // =========================
        // USER SETTINGS
        // =========================

        public float MinPlayerDistanceYards { get; set; } = 0f;
        public float MaxPlayerDistanceYards { get; set; } = 0f;

        public float CursorWorldRadiusYards { get; set; } = 22f;
        public float CursorWorldRadiusFallbackYards { get; set; } = 45f;
        public float CursorWorldConeDegrees { get; set; } = 95f;

        public float ForwardEliteScanMaxYards { get; set; } = 90f;
        public float ForwardEliteCommittedMaxYards { get; set; } = 90f;
        public float PreferredVisibleEliteMaxYards { get; set; } = 85f;
        public float ForwardEliteConeDegrees { get; set; } = 50f;

        public float HitboxRadiusPx { get; set; } = 65f;
        public int MaxCandidates { get; set; } = 10;
        public float TrashClusterRadiusYards { get; set; } = 12f;

        // Trash-only pulls stay conservative, but a strong straight-line density lane is often safer
        // than snapping sideways to a circular clump. This only runs after elite leader targets fail.
        public bool EnableLinearTrashDensityPull { get; set; } = true;
        public float LinearTrashLaneHalfWidthYards { get; set; } = 6.25f;
        public float LinearTrashMaxYards { get; set; } = 90f;
        public float LinearTrashMaxAngleDegrees { get; set; } = 28f;
        public int LinearTrashMinBodies { get; set; } = 4;
        public int LinearTrashPreferWithinBodies { get; set; } = 2;

        // Actual Ancient Spear input hold time.
        // 45ms is long enough to register one press, but far below the range where a second skill use should occur.
        public int SpearInputHoldMs { get; set; } = 45;

        // Optional tiny shift pre-hold for left/right skill fallback.
        public int ShiftPreHoldMs { get; set; } = 4;

        // Keep held movement/channel input intact across the temporary spear cursor takeover.
        public bool RestoreCursorAfterSpear { get; set; } = true;
        public bool PauseWhirlwindForSpear { get; set; } = true;
        public bool PreferNativeHitboxPullPlan { get; set; } = true;

        // Rare minions are never standalone priority by default, but may contribute to a local yellow-pack overlap.
        public bool IncludeEliteMinions { get; set; } = false;
        public bool IgnoreJuggernaut { get; set; } = true;
        public bool IgnoreShieldingWhenActive { get; set; } = true;
        public bool IgnoreIllusions { get; set; } = true;
        public bool IgnoreKnownUnpullables { get; set; } = true;
        public bool IgnoreKnockbackImmune { get; set; } = true;
        public bool AllowAutoShiftFallback { get; set; } = true;

        public Key Hotkey { get; set; } = Key.Space;

        public void SetHotkey(Key key)
        {
            // HUD Menu reapplies the saved binding during its startup refresh.
            if (key == Key.Unknown || key == Hotkey)
                return;

            Hotkey = key;
            ResetTransientState(false, "hotkey-change");
        }

        public Key GetHotkey()
        {
            return Hotkey;
        }

        public string GetHotkeyLabel()
        {
            return FormatHotkeyLabel(Hotkey);
        }

        public void ConfigureAimCone(float coneHalfAngleDegrees)
        {
            float angle = ClampFloat(coneHalfAngleDegrees, 8f, 45f);
            MaxSnapAngleDegrees = angle;
            LinearTrashMaxAngleDegrees = ClampFloat(angle - 2f, 8f, 43f);
        }

        public float GetAimConeHalfAngleDegrees()
        {
            return ClampFloat(MaxSnapAngleDegrees, 8f, 45f);
        }

        public void ForceStopForDisable()
        {
            ResetTransientState(false, "disabled");
        }

        private static string FormatHotkeyLabel(Key key)
        {
            if (key == Key.Unknown) return "[None]";
            if (key == Key.LeftBracket) return "[";
            if (key == Key.RightBracket) return "]";
            string s = key.ToString();
            if (s.Length == 2 && s[0] == 'D' && char.IsDigit(s[1])) return s.Substring(1);
            return "[" + s + "]";
        }

        private static float ClampFloat(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        public bool PreferHighValueTrash { get; set; } = true;
        public float HighValueTrashMinRiftProgression { get; set; } = 0.80f;
        public bool PreferNamedBigTrash { get; set; } = true;

        public float StraightPathPenaltyScale { get; set; } = 0.90f;
        public float NearbyAlternativeRadiusPx { get; set; } = 110f;
        public float MaxSnapAngleDegrees { get; set; } = 40f;
        public bool UseGeometrySafety { get; set; } = true;
        public float MapPullClearance { get; set; } = 1.25f; // Optional straight pull corridor, not a route.
        private IPlugin _mapPlugin;
        private Func<string,object[],object> _mapGet;
        private int _mapLookupTick=int.MinValue;
        // Reachability participates in selection only; it never changes input ownership.
        private bool _mapPullSelecting;
        private readonly Dictionary<uint,bool> _mapPullBlockedTargets=new Dictionary<uint,bool>();
        private IWorldCoordinate _pendingMapRayEnd;
        private bool _pendingManualAim;

        // Elite course correction is a small aim assist for near-miss spear casts.
        // It only corrects within the player's current spear direction, so it should not snap sideways.
        public bool EnableEliteCourseCorrection { get; set; } = true;
        public float EliteCourseCorrectScreenRadiusPx { get; set; } = 260f;
        public float EliteCourseCorrectWorldRadiusYards { get; set; } = 28f;
        public float EliteCourseCorrectLaneHalfWidthYards { get; set; } = 18f;
        public float EliteCourseCorrectMaxAngleDegrees { get; set; } = 58f;
        public int EliteCourseCorrectCacheMaxTicks { get; set; } = 1;
        public float EliteCourseCorrectCacheCursorMaxPx { get; set; } = 24f;

        // Visible elites close to the cursor are treated as committed targets before normal ray scoring.
        // This is the main autosnap guarantee: obvious elite near-misses should not fly past the elite.
        public bool EnableCommittedVisibleEliteSnap { get; set; } = true;
        public float CommittedEliteScreenRadiusPx { get; set; } = 210f;
        public float CommittedEliteFarScreenRadiusPx { get; set; } = 360f;
        public float CommittedEliteFarStartYards { get; set; } = 30f;
        public float CommittedEliteWorldRadiusYards { get; set; } = 30f;
        public float CommittedEliteLaneYards { get; set; } = 24f;
        public float CommittedEliteSoftSafetyGrace { get; set; } = 12f;

        // Lean blocker awareness. These are hard evidence sources only; no large flow/heatmap system.
        public bool IncludePylonsAsPullBlockers { get; set; } = true;
        public bool IncludeWallerAsPullBlockers { get; set; } = true;
        public bool IncludeProjectileBlockingActors { get; set; } = true;
        public bool EnableSpearImpactMemory { get; set; } = true;
        public int SpearImpactProbeWindowMs { get; set; } = 850;
        public int SpearImpactMemoryMs { get; set; } = 7500;
        public float SpearImpactUnsafeRadiusYards { get; set; } = 5.0f;
        public float SpearImpactMinShortfallYards { get; set; } = 8.0f;
        public float SpearImpactUnsafePenaltyWeight { get; set; } = 20f;

        // If there is no meaningful multi-elite line-up, aim closer to the elite core to avoid edge misses.
        public bool EnableSingleEliteCoreBias { get; set; } = true;
        public float SingleEliteCoreBiasSafetyGrace { get; set; } = 4.0f;

        // Small delay after moving the cursor before tapping spear. This gives the game one brief moment
        // to sample the corrected cursor position before the skill key is pressed.
        public int SpearPreCastSettleMs { get; set; } = 12;

        public bool DrawCastMarker { get; set; } = true;
        public int MarkerDurationTicks { get; set; } = 60;
        public float MarkerCircleRadiusYards { get; set; } = 22f;

        // =========================
        // INTERNAL CONSTANTS
        // =========================

        private const float SimpleLaneHalfWidthYards = 5.25f;
        private const float SimpleClampAimDistanceYards = 48f;
        private const float SimpleMaxClampAimDistanceYards = 72f;
        private const float SimpleDirectAimDistanceYards = 32f;
        private const float SimpleDirectAimScreenMarginPx = 96f;
        private const float SimpleManualCommitCursorYards = 7f;
        private const float SimpleFarIntentStartYards = 24f;
        private const float SimpleNearPlayerPenaltyYards = 18f;
        private const float SimpleNearPlayerPenalty = 280f;
        private const float StackedLeaderSuppressYards = 22f;
        private const float HitboxLineExtraYards = 0.75f;
        private const float CoursePackRadiusYards = 30f;
        private const float CoursePackSafetyGrace = 4f;
        private const float CoursePackMinionAngleGrace = 6f;
        private const float CourseLeaderSecureRadiusScale = 0.75f;
        private const float CourseLeaderSecureExtraYards = 0.75f;
        private const float SimpleLateralWeight = 13.0f;
        private const float SimpleCursorDistanceWeight = 0.85f;
        private const float SimpleFarPreferenceWeight = 0.60f;
        private const float SimpleSafetyPenaltyWeight = 2.90f;
        private const float SimpleExtraEliteLineBonus = 28f;
        private const float SimpleLineCountLaneWidthYards = 5.75f;
        private const float SimplePathRejectThreshold = 18f;
        private const float SimpleFarEliteBandYards = 18f;
        private const float PullRayExtraRadiusYards = 0.85f;
        private const int PullMovementProbeLimit = 20;
        private const int PullMovementProbeBudgetMs = 7;
        private static readonly float[] PullLaneOffsetDegrees = { -0.75f, 0.75f, -1.5f, 1.5f, -3f, 3f };
        private const float PullPlanMaximumReachYards = 90f;
        private const float PullPlanMinimumAimYards = 48f;
        private const float PullPlanMaximumAimYards = 72f;

        private const float ObstaclePenaltyWeight = 10f;
        private const float EliteWallPenaltyWeight = 16f;
        private const float BlockerSafetyMarginYards = 0.90f;

        // =========================
        // INTERNAL STATE
        // =========================

        private IController Hud;
        private IUiElement _chatEdit;
        private IUiElement _urshiConversationMain;
        private IUiElement _urshiGemPane;
        private readonly List<IUiElement> _textInputBlockers = new List<IUiElement>();

        private bool _hotkeyDownLatched;
        private int _hotkeyPressedEvent;
        private int _hotkeyReleasedEvent;
        private bool _castingNow;

        private const int SpearRepeatStartMs = 180, SpearRepeatIntervalMs = 160;
        private const int SpearRepeatRecheckMs = 45, WhirlwindStartupHandoffMs = 75;
        private const int SpearTapMaxAgeMs = 280, SpearTapQueueSize = 4;
        private readonly Queue<long> _spearTapRequests = new Queue<long>(SpearTapQueueSize);
        private int _lastSpearTapAttemptTick = -1;
        private bool _retrySpearTapOnCursor;
        private long _spearHeldSinceMs = -1, _nextSpearRepeatMs;
        private int _lastSpearInputTick = -1, _lastSpearRepeatTick = -1;
        private bool _pendingSpearRepeat, _waitingOnWhirlwindStart;
        private float _spearIntentX, _spearIntentY, _spearScreenIntentX, _spearScreenIntentY;
        private const int RecentSpearPullProtectionMs = 1200;
        private long _spearGesture;
        private bool _spearWarpKnown;
        private float _spearWarpX, _spearWarpY, _spearUserX, _spearUserY;
        private readonly List<uint> _expiredSpearElites = new List<uint>(16);
        private uint _nativePlanTargetAcdId;
        private float _nativePlanSafetyDistance;
        private bool _nativePlanKeepLane;
        private readonly Dictionary<uint, HeldSpearElite> _heldSpearElites = new Dictionary<uint, HeldSpearElite>();
        private readonly List<IMonster> _spearRayElites = new List<IMonster>(8);

        private sealed class HeldSpearElite
        {
            public int Attempts, Tick;
            public long ReviewAtMs, ProtectUntilMs, LastShotMs, Gesture;
            public float StartX, StartY, DirectionX, DirectionY, StartedDistance;
            public bool Protected;
        }

        private enum CastPhase
        {
            Idle,
            CursorSettle,
            InputHold,
        }

        private CastPhase _castPhase;
        private long _castPhaseDeadlineMs;
        private long _castStartedMs;
        private IWorldCoordinate _pendingMarkerWorld;
        private uint _pendingMarkerTargetAcdId;
        private bool _pendingMarkerFailed;
        private bool _nativePullPlanUsed;
        private float _savedCursorX;
        private float _savedCursorY;
        private bool _cursorRestorePending;
        private const string SpearInputOwner = "s7o_ZB_AutoSnap";
        private int _spearInputCode, _syntheticSpearCode, _syntheticStandstillCode;
        private float _spearClickX, _spearClickY;
        private int _spearRetryAimTick = -1;
        private bool _whirlwindResumePending, _checkAreaWhirlwindResume;
        private uint _pausedWhirlwindWorldId;
        private readonly List<IUiElement> _spearClickUi = new List<IUiElement>();
        private s7o_HUD_MENU _spearHudMenu;
        private WhirlwindInputHook _whirlwindHook, _pausedWhirlwind;
        private int _nextWhirlwindBindingCheck;
        private bool _whirlwindResumeHoverSafe;

        private ActionKey _spearKey = ActionKey.Unknown;
        private int _lastObservedGameTick = -1;

        private IWorldCoordinate _markerWorld;
        private uint _markerTargetAcdId;
        private int _markerStartTick;
        private int _markerUntilTick;
        private bool _markerFailed;

        private bool _courseCorrectCacheValid;
        private int _courseCorrectCacheTick;
        private float _courseCorrectCacheCursorX;
        private float _courseCorrectCacheCursorY;
        private float _courseCorrectCacheAimX;
        private float _courseCorrectCacheAimY;
        private IWorldCoordinate _courseCorrectCacheMarkerWorld;
        private uint _courseCorrectCacheTargetAcdId;

        private SpearImpactProbe _spearImpactProbe;
        private readonly List<UnsafeImpactSample> _unsafeImpactSamples = new List<UnsafeImpactSample>(12);

        // Reused native-plan scratch space. Dense pulls can evaluate hundreds of aim
        // candidates from the same actor snapshot; keep that work allocation-free.
        private readonly List<PullBody> _pullBodies = new List<PullBody>(96);
        private readonly List<float> _pullRelativeCandidates = new List<float>(384);
        private readonly List<float> _pullEvaluationAngles = new List<float>(768);
        private readonly Dictionary<int, int> _pullPackAliveCounts = new Dictionary<int, int>();
        private int[] _pullPackMovement = new int[16];
        private int[] _pullPackClearMembers = new int[16];
        private readonly Dictionary<IMonsterPack, int> _pullPackGroupIds = new Dictionary<IMonsterPack, int>();
        private int[] _pullPackHitMarks = new int[16];
        private int _pullPackHitStamp;

        // Geometry blockers are a property of the collected game tick, not of each aim
        // candidate. One merged actor pass per used tick replaces repeated full actor
        // scans and transient blocker allocations inside ComputeLineSafetyPenalty().
        private int _geometryBlockerSnapshotTick = int.MinValue;
        private readonly List<BlockerCircle> _cachedPylonBlockers = new List<BlockerCircle>(8);
        private readonly List<BlockerCircle> _cachedWallerBlockers = new List<BlockerCircle>(24);
        private readonly List<BlockerCircle> _cachedProjectileBlockers = new List<BlockerCircle>(32);
        private readonly List<BlockerCircle> _cachedSandWallBlockers = new List<BlockerCircle>(8);

        private struct SpearImpactProbe
        {
            public bool Active;
            public int CastTick;
            public int ExpireTick;
            public float FromX;
            public float FromY;
            public float ToX;
            public float ToY;
            public float DirX;
            public float DirY;
            public float Distance;
            public uint TargetAcdId;
        }

        private struct UnsafeImpactSample
        {
            public float X;
            public float Y;
            public int ExpireTick;
        }

        private struct EliteCourseCandidate
        {
            public IMonster Monster;
            public float Score;
            public float ScreenX;
            public float ScreenY;
            public IWorldCoordinate MarkerWorld;
            public uint TargetAcdId;
        }

        private enum PullTravel { Blocked, Peel, Unknown, Clear }

        private struct PullBody
        {
            public IMonster Monster;
            public float RelX;
            public float RelY;
            public float Angle;
            public float Distance;
            public float Radius;
            public int Tier;
            public int PackGroup;
            public float Progression;
            public bool Fresh;
            public bool OnScreen;
            public int AlivePackLeaders;
            public PullTravel Travel;        }

        private struct PullPlan
        {
            public bool Valid;
            public float Angle;
            public float AimDistance;
            public float SafetyDistance;
            public float LeaderDistance;
            public float LargestHitRadius;
            public int CompletePack;
            public int PackMovementValue;
            public int LeaderMovementValue;
            public int PullDensity;
            public int ClearHits;
            public int PeelHits;
            public int BlockedHits;
            public PullTravel LeaderTravel;
            public float LeaderCoreOffset;
            public int BodiesAheadOfLeader;
            public bool LeaderFresh;
            public bool LeaderOnScreen;
            public int PackHits;
            public int LeaderHits;
            public int FreshLeaderHits;
            public int MinionHits;
            public int HighTrashHits;
            public int TrashHits;
            public float Progression;
            public float Safety;
            public float ManualDeviation;
            public IMonster Marker;

            public int BodyHits => LeaderHits + MinionHits + HighTrashHits + TrashHits;
            public int WeightedDensity => (HighTrashHits * 3) + TrashHits;
        }

        private struct BlockerCircle
        {
            public float X;
            public float Y;
            public float Radius;
        }

        private GroundCircleDecorator _circleGreen;
        private GroundCircleDecorator _dotGreen;
        private GroundCircleDecorator _circleRed;
        private GroundCircleDecorator _dotRed;

        private enum LocalAimResult
        {
            None,
            Chosen,
            ForwardPreferred,
        }

        public s7o_ZB_AutoSnap()
        {
            Enabled = false;
        }

        public override void Load(IController hud)
        {
            base.Load(hud);
            Hud = hud;

            _chatEdit = Hud.Render.GetUiElement("Root.NormalLayer.chatentry_dialog_backgroundScreen.chatentry_content.chat_editline");
            _urshiConversationMain = Hud.Render.RegisterUiElement("Root.NormalLayer.conversation_dialog_main", null, null);
            _urshiGemPane = Hud.Render.RegisterUiElement("Root.NormalLayer.vendor_dialog_mainPage.riftReward_dialog.LayoutRoot.gemUpgradePane", null, null);
            RegisterTextInputBlocker("Root.NormalLayer.equipmentManager_mainPage");
            RegisterTextInputBlocker("Root.TopLayer.confirmation.subdlg");
            RegisterTextInputBlocker("Root.TopLayer.BattleNetSocialDialogs_main.LayoutRoot.DialogWriteNote.DialogWriteNoteTitle");
            RegisterSpearClickUi();
            _spearHudMenu = Hud.GetPlugin<s7o_HUD_MENU>();
            AppDomain.CurrentDomain.ProcessExit += (_, __) => StopWhirlwindHook();

            _circleGreen = new GroundCircleDecorator(Hud)
            {
                Enabled = true,
                Radius = MarkerCircleRadiusYards,
                Brush = Hud.Render.CreateBrush(180, 0, 255, 0, 2.5f),
                HasShadow = true,
            };
            _dotGreen = new GroundCircleDecorator(Hud)
            {
                Enabled = true,
                Radius = 1.5f,
                Brush = Hud.Render.CreateBrush(230, 0, 255, 0, 4.0f),
                HasShadow = false,
            };

            _circleRed = new GroundCircleDecorator(Hud)
            {
                Enabled = true,
                Radius = MarkerCircleRadiusYards,
                Brush = Hud.Render.CreateBrush(200, 255, 0, 0, 2.5f),
                HasShadow = true,
            };
            _dotRed = new GroundCircleDecorator(Hud)
            {
                Enabled = true,
                Radius = 1.5f,
                Brush = Hud.Render.CreateBrush(240, 255, 0, 0, 4.0f),
                HasShadow = false,
            };
        }

        // =========================
        // PIPELINE
        // =========================

        public void OnKeyEvent(IKeyEvent keyEvent)
        {
            if (!Enabled || keyEvent == null || keyEvent.Key != Hotkey) return;
            if (_syntheticSpearCode != 0 && (int)KeyToWinKeys(Hotkey) == _syntheticSpearCode) return;
            if (keyEvent.IsPressed)
                System.Threading.Interlocked.Exchange(ref _hotkeyPressedEvent, 1);
            else
                System.Threading.Interlocked.Exchange(ref _hotkeyReleasedEvent, 1);
        }


        public void OnNewArea(bool newGame, ISnoArea area)
        {
            // Release owned inputs now. Recheck the existing Whirlwind hold on the next scene snapshot.
            bool checkResume = !newGame && _pausedWhirlwind != null && _pausedWhirlwindWorldId != 0;
            ResetTransientState(true, newGame ? "new-game" : "area-change", checkResume);
        }

        public void AfterCollect()
        {
            if (Hud == null) return;
            if (!Enabled)
            {
                StopSpearHold("disabled");
                ClearPendingCastOnly(false);
                StopWhirlwindHook();
                return;
            }

            int tick = 0;
            try
            {
                tick = Hud.Game.CurrentGameTick;
                long nowMs = Hud.Game.CurrentRealTimeMilliseconds;

                if (_lastObservedGameTick >= 0 && tick < _lastObservedGameTick)
                    ResetTransientState(false, "tick-reset");
                _lastObservedGameTick = tick;

                bool hotkeyDown = IsHotkeyPhysicallyDownNative();
                bool eventPress = System.Threading.Interlocked.Exchange(ref _hotkeyPressedEvent, 0) != 0;
                bool eventRelease = System.Threading.Interlocked.Exchange(ref _hotkeyReleasedEvent, 0) != 0;

                string runBlock = GetSpearRunBlock();
                if (runBlock != null)
                {
                    // If the key is held while the plugin cannot run, consume that hold.
                    // It must not fire later when CanRun() becomes true.
                    _hotkeyDownLatched = hotkeyDown;
                    StopSpearHold(runBlock);
                    ClearPendingCastOnly(false);
                    if (!Hud.Window.IsForeground || !Hud.Game.IsInGame) StopWhirlwindHook();
                    ClearEliteCourseCorrectionCache();
                    return;
                }

                if (s7o_InputReleaseArbiter.HasPendingRelease) s7o_InputReleaseArbiter.RetryPending(Environment.TickCount);
                UpdateWhirlwindHook();
                if (_spearHeldSinceMs >= 0 && (!hotkeyDown || eventRelease))
                    StopSpearHold("released");
                if (_spearHeldSinceMs >= 0 && _pausedWhirlwind != null && !_pausedWhirlwind.RefreshPause())
                {
                    TracePull("CAST_RECHECK", "reason=ww-watchdog");
                    FinishWhirlwindPause(false);
                    ClearPendingCastOnly();
                }
                if (_pendingSpearRepeat && _castPhase != CastPhase.InputHold && _spearHeldSinceMs < 0)
                    ClearPendingCastOnly();

                if (_castPhase != CastPhase.Idle && _castStartedMs > 0
                    && nowMs - _castStartedMs > 750)
                {
                    TracePull("CAST_RECHECK", "reason=cast-watchdog");
                    ClearPendingCastOnly();
                }
                ProcessPendingCast(tick, nowMs);
                if (_castPhase == CastPhase.Idle && _spearHeldSinceMs < 0)
                    FinishWhirlwindPause(true);
                if (PreferNativeHitboxPullPlan)
                    ClearEliteCourseCorrectionCache();
                else
                    UpdateEliteCourseCorrectionCache(tick);
                UpdateSpearImpactProbe(tick);
                PruneUnsafeImpactSamples(tick);

                if (Hud.Game.IsPaused) ClearSpearTapRequests();
                PruneSpearTapRequests(nowMs);
                if (!hotkeyDown || (eventRelease && eventPress)) _hotkeyDownLatched = false;
                if ((eventPress || hotkeyDown) && !_hotkeyDownLatched)
                {
                    _hotkeyDownLatched = hotkeyDown;
                    BeginSpearGesture(nowMs);
                    if (hotkeyDown)
                    {
                        _spearHeldSinceMs = nowMs;
                        _nextSpearRepeatMs = nowMs + SpearRepeatStartMs;
                    }
                    if (_pendingSpearRepeat && _castPhase != CastPhase.InputHold) ClearPendingCastOnly();
                    if (!Hud.Game.IsPaused && _spearTapRequests.Count < SpearTapQueueSize)
                    {
                        _spearTapRequests.Enqueue(nowMs);
                        TracePull("TAP_REQUEST", "pending=" + _spearTapRequests.Count);
                    }
                }

                if (_spearTapRequests.Count != 0)
                {
                    if (_castPhase == CastPhase.Idle && !_castingNow && tick != _lastSpearTapAttemptTick
                        && tick != _lastSpearInputTick && !s7o_InputReleaseArbiter.HasPendingRelease)
                    {
                        _lastSpearTapAttemptTick = tick;
                        bool cursorOnly = _retrySpearTapOnCursor;
                        _retrySpearTapOnCursor = true;
                        StartOneCast(tick, nowMs, false, cursorOnly);
                    }
                    return;
                }

                if (_spearHeldSinceMs >= 0 && _castPhase == CastPhase.Idle
                    && !Hud.Game.IsPaused && !s7o_InputReleaseArbiter.HasPendingRelease
                    && RepeatSpearReady(tick, nowMs, _lastSpearInputTick, _lastSpearRepeatTick, _nextSpearRepeatMs))
                {
                    _lastSpearRepeatTick = tick;
                    // A veto earns a short recheck. Only an actual input earns the full interval.
                    _nextSpearRepeatMs = nowMs + SpearRepeatRecheckMs;
                    if (_pausedWhirlwind == null && _spearKey != ActionKey.Unknown
                        && WhirlwindInputHook.IsUsableBinding(_spearInputCode))
                        TryPauseWhirlwind();
                    StartOneCast(tick, nowMs, true);
                }
            }
            catch
            {
                HardCleanup();
            }
        }


        private static bool RepeatSpearReady(int tick, long nowMs, int inputTick, int repeatTick, long dueMs)
        {
            return tick != inputTick && tick != repeatTick && nowMs >= dueMs;
        }

        private void StopSpearHold(string reason)
        {
            if (_spearHeldSinceMs >= 0) TracePull("HOLD_STOP", "reason=" + reason);
            _spearHeldSinceMs = -1;
            _lastSpearRepeatTick = -1;
            if (reason != "released")
            {
                _spearWarpKnown = false;
                _heldSpearElites.Clear();
                ClearSpearTapRequests();
            }
        }

        private void BeginSpearGesture(long nowMs)
        {
            _spearGesture++;
            _expiredSpearElites.Clear();
            foreach (var pair in _heldSpearElites)
                if (nowMs >= pair.Value.LastShotMs + RecentSpearPullProtectionMs && nowMs >= pair.Value.ProtectUntilMs)
                    _expiredSpearElites.Add(pair.Key);
            foreach (uint id in _expiredSpearElites) _heldSpearElites.Remove(id);
        }

        private void ClearSpearTapRequests()
        {
            _spearTapRequests.Clear();
            _retrySpearTapOnCursor = false;
            _lastSpearTapAttemptTick = -1;
        }

        private void PruneSpearTapRequests(long nowMs)
        {
            while (_spearTapRequests.Count != 0 && nowMs - _spearTapRequests.Peek() >= SpearTapMaxAgeMs)
            {
                // A late, unsubmitted tap must not turn into a cast after the fight moved on.
                if (!_pendingSpearRepeat && _castPhase == CastPhase.CursorSettle) ClearPendingCastOnly();
                _spearTapRequests.Dequeue();
                _retrySpearTapOnCursor = false;
                TracePull("CAST_WAIT", "reason=tap-expired");
            }
        }

        private void StartOneCast(int tick, long nowMs, bool repeat, bool cursorOnly = false)
        {
            if (_castingNow || _castPhase != CastPhase.Idle)
                return;

            _castingNow = true;

            try
            {
                var skill = FindSpearSkill();
                _spearKey = skill?.Key ?? ActionKey.Unknown;

                _spearInputCode = ResolveActionBinding(_spearKey);
                if (!WhirlwindInputHook.IsUsableBinding(_spearInputCode)
                    || _spearInputCode == (int)KeyToWinKeys(Hotkey))
                {
                    return;
                }

                var me = Hud.Game.Me;
                if (me == null || !CheckSpearReadiness(skill, nowMs))
                    return;

                _mapPullBlockedTargets.Clear();
                _mapPullSelecting = true;
                _pendingSpearRepeat = repeat;
                _nativePlanTargetAcdId = 0;
                _nativePlanSafetyDistance = 0f;
                float aimX;
                float aimY;
                IWorldCoordinate markerWorld;
                bool failed;

                if (!GetCursorPos(out var pointer)) return;
                float actualCursorX = pointer.X - Hud.Window.Offset.X;
                float actualCursorY = pointer.Y - Hud.Window.Offset.Y;
                if (!IsSpearAimInWindow(actualCursorX, actualCursorY)) return;
                bool ownPreviousAim = _spearWarpKnown
                    && MatchesSpearPoint(actualCursorX, actualCursorY, _spearWarpX, _spearWarpY);
                float cursorX = ownPreviousAim ? _spearUserX : actualCursorX;
                float cursorY = ownPreviousAim ? _spearUserY : actualCursorY;
                if (!ownPreviousAim) _spearWarpKnown = false;
                var origin = me.FloorCoordinate;
                if (origin == null) return;
                var intent = GetScreenWorld(cursorX, cursorY);
                _spearIntentX = intent == null ? 0f : intent.X - origin.X;
                _spearIntentY = intent == null ? 0f : intent.Y - origin.Y;
                var originScreen = origin.ToScreenCoordinate(true, true);
                _spearScreenIntentX = originScreen == null ? 0f : cursorX - originScreen.X;
                _spearScreenIntentY = originScreen == null ? 0f : cursorY - originScreen.Y;
                UpdateHeldSpearElites(tick, nowMs);
                bool unsafeSource = SpearUsesMouse
                    && (!IsSafeSpearClick(cursorX, cursorY, false) || !IsSpearWorldHoverSafe());

                if (unsafeSource || cursorOnly)
                {
                    // Keep the user's direction when their pointer is over an interactive element.
                    aimX = cursorX;
                    aimY = cursorY;
                    markerWorld = intent;
                    _nativePullPlanUsed = false;
                    TracePull("AIM_FALLBACK", "reason=" + (unsafeSource ? "unsafe-source" : "tap-retry-on-cursor")
                        + ";repeat=" + repeat + ";cursor=" + cursorX + "," + cursorY);
                    failed = true;
                }
                else if (repeat)
                {
                    var cursorWorld = intent;
                    _nativePullPlanUsed = TryNativeHitboxPullPlan(origin, cursorWorld,
                        cursorX, cursorY, out aimX, out aimY, out markerWorld, true);
                    failed = !_nativePullPlanUsed;
                    if (failed)
                    {
                        // Continue with the actual cursor ray when no automatic lane qualifies.
                        TracePull("AIM_FALLBACK", "reason=no-native-repeat-plan;projected=" + (cursorWorld != null));
                        aimX = cursorX;
                        aimY = cursorY;
                        markerWorld = cursorWorld;
                    }
                }
                else
                    ComputeAimNearCursor(me.FloorCoordinate, cursorX, cursorY,
                        out aimX, out aimY, out markerWorld, out failed);

                uint courseCorrectTargetAcdId = 0;
                if (!cursorOnly && !unsafeSource && !repeat && !_nativePullPlanUsed)
                {
                    TryApplyEliteCourseCorrection(
                        me.FloorCoordinate,
                        cursorX,
                        cursorY,
                        tick,
                        ref aimX,
                        ref aimY,
                        ref markerWorld,
                        ref failed,
                        out courseCorrectTargetAcdId);
                }

                IWorldCoordinate finalMarkerWorld = markerWorld ?? GetScreenWorld(aimX, aimY) ?? me.FloorCoordinate;
                uint finalMarkerTargetAcdId = ResolveSpearTarget(unsafeSource || cursorOnly, repeat, courseCorrectTargetAcdId,
                    finalMarkerWorld, aimX, aimY, failed);

                // Legacy fallback candidates can extend outside the viewport. Fit the
                // chosen ray before geometry validation, never by clamping its axes.
                if (!TryFitSpearAimToWindow(me.FloorCoordinate, ref aimX, ref aimY))
                {
                    TracePull("AIM_FALLBACK", "reason=aim-outside-window;target=" + finalMarkerTargetAcdId);
                    _nativePullPlanUsed = false;
                    aimX = cursorX;
                    aimY = cursorY;
                    if (!IsSpearAimInWindow(aimX, aimY)) return;
                    finalMarkerWorld = GetScreenWorld(aimX, aimY) ?? me.FloorCoordinate;
                    finalMarkerTargetAcdId = 0;
                    failed = true;
                }
                var mapRayEnd = MapPullRayEnd(me.FloorCoordinate, aimX, aimY, finalMarkerWorld,
                    _nativePullPlanUsed ? _nativePlanSafetyDistance : 0f);
                _pendingManualAim = unsafeSource || cursorOnly || (finalMarkerTargetAcdId == 0
                    && MatchesSpearPoint(aimX, aimY, cursorX, cursorY));
                if (!_pendingManualAim && SpearPullRayBlocked(me.FloorCoordinate, mapRayEnd))
                {
                    TracePull("AIM_VETO", "prepared-ray-blocked;target=" + finalMarkerTargetAcdId);
                    _nativePullPlanUsed = false;
                    if (!repeat && TryMapReachablePullFallback(me.FloorCoordinate, cursorX, cursorY,
                        out aimX, out aimY, out finalMarkerWorld, out finalMarkerTargetAcdId))
                    {
                        mapRayEnd = MapPullRayEnd(me.FloorCoordinate, aimX, aimY, finalMarkerWorld);
                        failed = false;
                    }
                    else
                    {
                        // A wall vetoes the automatic lane. The held hotkey can still aim manually.
                        var cursorWorld = GetScreenWorld(cursorX, cursorY);
                        TracePull("AIM_FALLBACK", "reason=blocked-automatic-ray;target=" + finalMarkerTargetAcdId);
                        _pendingManualAim = true;
                        aimX = cursorX;
                        aimY = cursorY;
                        finalMarkerWorld = cursorWorld;
                        finalMarkerTargetAcdId = 0;
                        mapRayEnd = MapPullRayEnd(me.FloorCoordinate, aimX, aimY, cursorWorld);
                        failed = true;
                    }
                }
                if (_pendingManualAim)
                    _nativePullPlanUsed = false;
                if (!IsSpearAimInWindow(aimX, aimY)) return;
                if (SpearUsesMouse && !TryMoveSpearClickInward(origin, ref mapRayEnd, ref aimX, ref aimY, unsafeSource))
                {
                    if (_pendingManualAim) { TracePull("CAST_WAIT", "reason=no-safe-world-click"); return; }
                    _pendingManualAim = true;
                    _nativePullPlanUsed = false;
                    aimX = cursorX;
                    aimY = cursorY;
                    finalMarkerWorld = intent ?? origin;
                    finalMarkerTargetAcdId = 0;
                    mapRayEnd = intent;
                    if (!TryMoveSpearClickInward(origin, ref mapRayEnd, ref aimX, ref aimY))
                    { TracePull("CAST_WAIT", "reason=no-safe-world-click"); return; }
                }
                _spearClickX = aimX;
                _spearClickY = aimY;
                _pendingMapRayEnd=mapRayEnd;
                _castStartedMs = nowMs;
                _savedCursorX = cursorX;
                _savedCursorY = cursorY;
                _pendingMarkerWorld = finalMarkerWorld;
                _pendingMarkerTargetAcdId = finalMarkerTargetAcdId;
                _pendingMarkerFailed = failed;
                // The cursor can move for a snap or an inward click that preserves the aim.
                bool needsSnap = Dist(aimX, aimY, actualCursorX, actualCursorY) > 0.5f;
                TryPauseWhirlwind();
                if (needsSnap && !SafeMouseMove(aimX, aimY))
                {
                    ClearPendingCastOnly();
                    return;
                }
                _cursorRestorePending = needsSnap;
                if (needsSnap) RememberSpearWarp(aimX, aimY);
                if (unsafeSource) _spearRetryAimTick = tick;

                int aimSettle = needsSnap ? ClampInt(SpearPreCastSettleMs, 0, 35) : 0;
                int standstillSettle = AllowAutoShiftFallback && TryOwnSpearStandstill()
                    ? ClampInt(ShiftPreHoldMs, 0, 25) : 0;
                _castPhase = CastPhase.CursorSettle;
                _castPhaseDeadlineMs = nowMs + Math.Max(aimSettle, standstillSettle);
                ProcessPendingCast(tick, nowMs);
            }
            catch
            {
                ClearPendingCastOnly();
            }
            finally
            {
                _mapPullSelecting = false;
                if (_castPhase == CastPhase.Idle)
                {
                    _castingNow = false;
                    _pendingSpearRepeat = false;
                    _nativePlanTargetAcdId = 0;
                }
            }
        }

        private void ProcessPendingCast(int tick, long nowMs)
        {
            if (_castPhase == CastPhase.Idle)
                return;

            if (nowMs < _castPhaseDeadlineMs)
                return;

            if (_castPhase == CastPhase.CursorSettle)
            {
                BeginPendingSpearInput(tick, nowMs);
                return;
            }

            if (_castPhase == CastPhase.InputHold)
                CompletePendingCast(tick, nowMs);
        }

        private void BeginPendingSpearInput(int tick, long nowMs)
        {
            if (!Hud.Window.IsForeground)
            {
                ClearPendingCastOnly();
                return;
            }
            SpearClickCheck check = CheckSpearClick(tick, out float cursorX, out float cursorY);
            if (check == SpearClickCheck.Wait) return;
            if (check == SpearClickCheck.Veto)
            {
                ClearPendingCastOnly();
                return;
            }
            var skill = FindSpearSkill();
            if (skill == null || skill.Key != _spearKey || !CheckSpearReadiness(skill, nowMs))
            {
                ClearPendingCastOnly();
                return;
            }
            if (WaitForWhirlwindStartupExit(nowMs, Hud.Game.Me.Animation)) return;
            // Check the actual rounded cursor ray, including actors beyond the click point.
            bool observeHold = _spearHeldSinceMs >= 0 && IsHotkeyPhysicallyDownNative();
            if (Hud.Game.IsPaused || s7o_InputReleaseArbiter.HasPendingRelease
                || (_pendingSpearRepeat ? !observeHold : _spearTapRequests.Count == 0
                    || nowMs - _spearTapRequests.Peek() >= SpearTapMaxAgeMs))
            {
                ClearPendingCastOnly();
                return;
            }
            var origin = Hud.Game.Me.FloorCoordinate;
            if (origin == null) { ClearPendingCastOnly(); return; }
            var castAim = GetScreenWorld(cursorX, cursorY);
            UpdateHeldSpearElites(tick, nowMs);
            bool planForward = (_pendingManualAim && !_cursorRestorePending)
                || IsPreparedSpearForward(origin, castAim, cursorX, cursorY);
            bool targetAvailable = _pendingManualAim || (planForward && ObserveSpearRay(castAim));
            if (planForward && !targetAvailable && TryRefreshPendingEliteAim(tick, origin, cursorX, cursorY, null))
                return;
            string mapState = _pendingManualAim || !planForward ? null
                : MapPullCorridorState(origin, _pendingMapRayEnd, MapPullClearance);
            if (!planForward || (!_pendingManualAim && (!targetAvailable || mapState == "BlockedCandidate")))
            {
                // A failed snap changes the aim source, never the pending cast.
                TracePull("AIM_FALLBACK", "reason=" + (planForward ? "plan-unavailable-at-send" : "opposite-snap"));
                if (!TryUsePendingPlayerAim(tick, origin, ref cursorX, ref cursorY)) return;
                castAim = GetScreenWorld(cursorX, cursorY);
                mapState = null;
            }
            if (!_pendingManualAim)
                MapPullFeedback("pull-"+(mapState??"native"),_pendingMarkerTargetAcdId,_pendingMapRayEnd);

            if (!Hud.Window.IsForeground || (_pendingSpearRepeat
                && (Volatile.Read(ref _hotkeyReleasedEvent) != 0 || !IsHotkeyPhysicallyDownNative())))
            {
                ClearPendingCastOnly();
                return;
            }
            if (!GetCursorPos(out var finalPointer))
            {
                ClearPendingCastOnly();
                return;
            }
            float liveX = finalPointer.X - Hud.Window.Offset.X, liveY = finalPointer.Y - Hud.Window.Offset.Y;
            if (liveX != cursorX || liveY != cursorY)
            {
                // User motion wins over a prepared snap. Cast at the live pointer if it is safe.
                _cursorRestorePending = _spearWarpKnown = false;
                cursorX = liveX;
                cursorY = liveY;
                castAim = GetScreenWorld(liveX, liveY);
                SetManualSpearRay(origin, liveX, liveY, castAim);
                var liveCheck = CheckSpearClickAt(tick, ref cursorX, ref cursorY);
                if (liveCheck != SpearClickCheck.Ready)
                {
                    if (liveCheck == SpearClickCheck.Veto) ClearPendingCastOnly();
                    return;
                }
                // Run actor/range accounting after the input so it cannot delay the live shot.
                _spearRayElites.Clear();
                mapState = null;
            }
            bool inputStarted = !WhirlwindInputHook.IsBindingDown(_spearInputCode)
                && SendOwnedSpearInput(_spearInputCode, true);
            if (inputStarted) _syntheticSpearCode = _spearInputCode;

            if (!inputStarted)
            {
                ClearPendingCastOnly();
                return;
            }
            _lastSpearInputTick = tick;
            if (!_pendingSpearRepeat)
            {
                _spearTapRequests.Dequeue();
                _retrySpearTapOnCursor = false;
            }
            if (_spearHeldSinceMs >= 0) _nextSpearRepeatMs = Math.Max(
                _nextSpearRepeatMs, nowMs + SpearRepeatIntervalMs);
            _castPhase = CastPhase.InputHold;
            _castPhaseDeadlineMs = nowMs + ClampInt(SpearInputHoldMs, 20, 90);
            try
            {
                if (_pendingManualAim) ObserveSpearRay(castAim);
                RememberHeldSpearElites(tick, nowMs);
            }
            catch { _spearRayElites.Clear(); }

            TracePull("CAST_SENT", "repeat=" + _pendingSpearRepeat + ";target=" + _pendingMarkerTargetAcdId
                + ";manual=" + _pendingManualAim + ";nativePlan=" + _nativePullPlanUsed
                + ";map=" + (mapState ?? "native") + ";cursor=" + cursorX + "," + cursorY
                + ";intent=" + _spearIntentX.ToString("0.00") + "," + _spearIntentY.ToString("0.00")
                + (castAim == null ? "" : ";ray=" + (castAim.X - origin.X).ToString("0.00") + "," + (castAim.Y - origin.Y).ToString("0.00"))
                + ";rune=" + skill.RuneNameEnglish + ";standstill=" + (_syntheticStandstillCode != 0));
            BeginSpearImpactProbe(tick, Hud.Game.Me.FloorCoordinate, _pendingMarkerWorld, _pendingMarkerTargetAcdId);

            if (DrawCastMarker)
            {
                _markerWorld = _pendingMarkerWorld;
                _markerTargetAcdId = _pendingMarkerTargetAcdId;
                _markerStartTick = tick;
                _markerUntilTick = tick + MarkerDurationTicks;
                _markerFailed = _pendingMarkerFailed;
            }

        }

        private bool IsPreparedSpearForward(IWorldCoordinate origin, IWorldCoordinate aim, float x, float y)
        {
            bool worldIntent = _spearIntentX*_spearIntentX + _spearIntentY*_spearIntentY > 0.01f;
            if (worldIntent && (aim == null || !SpearRayIsForward(_spearIntentX, _spearIntentY, aim.X-origin.X, aim.Y-origin.Y)))
                return false;
            if (!worldIntent && !_pendingManualAim) return false;
            var screen = origin.ToScreenCoordinate(true, true);
            return screen == null || SpearScreenRayIsForward(_spearScreenIntentX, _spearScreenIntentY, x-screen.X, y-screen.Y);
        }

        private void SetManualSpearRay(IWorldCoordinate origin, float x, float y, IWorldCoordinate aim)
        {
            _pendingManualAim = true;
            _nativePullPlanUsed = false;
            _nativePlanTargetAcdId = 0;
            _pendingMarkerWorld = aim ?? origin;
            _pendingMarkerTargetAcdId = 0;
            _pendingMapRayEnd = aim == null ? null : MapPullRayEnd(origin, x, y, aim);
            var screen = origin.ToScreenCoordinate(true, true);
            _spearIntentX = aim == null ? 0f : aim.X - origin.X;
            _spearIntentY = aim == null ? 0f : aim.Y - origin.Y;
            _spearScreenIntentX = screen == null ? 0f : x - screen.X;
            _spearScreenIntentY = screen == null ? 0f : y - screen.Y;
            _spearClickX = x;
            _spearClickY = y;
        }

        private bool TryUsePendingPlayerAim(int tick, IWorldCoordinate origin, ref float x, ref float y)
        {
            bool ownsPoint = (_cursorRestorePending && MatchesSpearPoint(x,y,_spearClickX,_spearClickY))
                || (_spearWarpKnown && MatchesSpearPoint(x,y,_spearWarpX,_spearWarpY));
            if (ownsPoint)
            {
                x = (float)Math.Round(_savedCursorX);
                y = (float)Math.Round(_savedCursorY);
                if (!IsSpearAimInWindow(x, y) || !SafeMouseMove(x, y))
                {
                    ClearPendingCastOnly();
                    return false;
                }
                _cursorRestorePending = _spearWarpKnown = false;
                _spearRetryAimTick = -1;
                SetManualSpearRay(origin, x, y, GetScreenWorld(x, y));
                if (SpearUsesMouse)
                {
                    // Wait for the game's hover sample after moving back from an automatic snap.
                    _spearRetryAimTick = tick;
                    return false;
                }
            }
            else SetManualSpearRay(origin, x, y, GetScreenWorld(x, y));
            var check = CheckSpearClickAt(tick, ref x, ref y);
            if (check == SpearClickCheck.Veto) ClearPendingCastOnly();
            return check == SpearClickCheck.Ready;
        }

        private bool TryOwnSpearStandstill()
        {
            int code = Hud.GetPlugin<s7o_AutoSkill>()?.ForceStandstillVirtualKey ?? VK_SHIFT;
            if (code == _spearInputCode || WhirlwindInputHook.IsMouseBinding(code)
                || !WhirlwindInputHook.IsUsableBinding(code) || WhirlwindInputHook.IsBindingDown(code)
                || !SendOwnedSpearInput(code, true)) return false;
            _syntheticStandstillCode = code;
            return true;
        }

        private static bool SendOwnedSpearInput(int code, bool down)
        {
            int identity = WhirlwindInputHook.IsMouseBinding(code) ? 0x10000 + code : code;
            Func<bool> emit = () => WhirlwindInputHook.SendGameInput(code, down);
            return down ? s7o_InputReleaseArbiter.Down(SpearInputOwner, identity, emit)
                : s7o_InputReleaseArbiter.Up(SpearInputOwner, identity, emit);
        }

        private void CompletePendingCast(int tick, long nowMs)
        {
            ReleaseSyntheticInput();
            RestoreOwnedCursor();
            FinishWhirlwindPause(true);
            ClearPendingCastState();
        }

        private void ReleaseSyntheticInput()
        {
            if (_syntheticSpearCode != 0)
            {
                SendOwnedSpearInput(_syntheticSpearCode, false);
                _syntheticSpearCode = 0;
            }
            if (_syntheticStandstillCode != 0)
            {
                SendOwnedSpearInput(_syntheticStandstillCode, false);
                _syntheticStandstillCode = 0;
            }
        }

        private void RememberSpearWarp(float x, float y)
        {
            _spearWarpKnown = true;
            _spearWarpX = (float)Math.Round(x);
            _spearWarpY = (float)Math.Round(y);
            _spearUserX = _savedCursorX;
            _spearUserY = _savedCursorY;
        }

        private void RestoreOwnedCursor()
        {
            if (!_cursorRestorePending) return;
            _cursorRestorePending = false;
            if (RestoreCursorAfterSpear && Hud?.Window != null && Hud.Window.IsForeground
                && GetCursorPos(out var pointer)
                && MatchesSpearPoint(pointer.X - Hud.Window.Offset.X, pointer.Y - Hud.Window.Offset.Y,
                    _spearClickX, _spearClickY)
                && SafeMouseMove(_savedCursorX, _savedCursorY))
                _spearWarpKnown = false;
        }




        // =========================
        // AIM PIPELINE
        // =========================

        private void ComputeAimNearCursor(IWorldCoordinate mePos, float cursorX, float cursorY, out float aimX, out float aimY, out IWorldCoordinate markerWorld, out bool failed)
        {
            aimX = cursorX;
            aimY = cursorY;
            failed = false;
            _nativePullPlanUsed = false;

            var cursorWorld = GetScreenWorld(cursorX, cursorY);
            markerWorld = cursorWorld ?? mePos;
            if (cursorWorld == null) return;

            bool nativePlanReady = false;
            try
            {
                nativePlanReady = PreferNativeHitboxPullPlan
                    && TryNativeHitboxPullPlan(mePos, cursorWorld, cursorX, cursorY,
                        out aimX, out aimY, out markerWorld);
            }
            catch
            {
                aimX = cursorX;
                aimY = cursorY;
                markerWorld = cursorWorld;
            }

            if (nativePlanReady)
            {
                _nativePullPlanUsed = true;
                return;
            }

            float vx = cursorWorld.X - mePos.X;
            float vy = cursorWorld.Y - mePos.Y;
            float vlen = (float)Math.Sqrt(vx * vx + vy * vy);

            bool useCone = (CursorWorldConeDegrees < 179.5f) && (vlen > 0.1f);
            if (vlen > 0.1f)
            {
                vx /= vlen;
                vy /= vlen;
            }

            float cosTh = (float)Math.Cos(CursorWorldConeDegrees * Math.PI / 180.0);

            LocalAimResult result;

            result = TryLocalAim(mePos, cursorWorld, useCone, vx, vy, cosTh, CursorWorldRadiusYards, cursorX, cursorY, true, out aimX, out aimY, out markerWorld, out failed);
            if (result == LocalAimResult.Chosen) return;
            if (result == LocalAimResult.ForwardPreferred && TrySimpleForwardEliteAim(mePos, cursorWorld, useCone, vx, vy, cursorX, cursorY, out aimX, out aimY, out markerWorld))
                return;

            result = TryLocalAim(mePos, cursorWorld, useCone, vx, vy, cosTh, CursorWorldRadiusYards, cursorX, cursorY, false, out aimX, out aimY, out markerWorld, out failed);
            if (result == LocalAimResult.Chosen) return;

            result = TryLocalAim(mePos, cursorWorld, useCone, vx, vy, cosTh, CursorWorldRadiusFallbackYards, cursorX, cursorY, true, out aimX, out aimY, out markerWorld, out failed);
            if (result == LocalAimResult.Chosen) return;
            if (result == LocalAimResult.ForwardPreferred && TrySimpleForwardEliteAim(mePos, cursorWorld, useCone, vx, vy, cursorX, cursorY, out aimX, out aimY, out markerWorld))
                return;

            result = TryLocalAim(mePos, cursorWorld, useCone, vx, vy, cosTh, CursorWorldRadiusFallbackYards, cursorX, cursorY, false, out aimX, out aimY, out markerWorld, out failed);
            if (result == LocalAimResult.Chosen) return;

            if (!TrySimpleForwardEliteAim(mePos, cursorWorld, useCone, vx, vy, cursorX, cursorY,
                out aimX, out aimY, out markerWorld))
            {
                aimX = cursorX;
                aimY = cursorY;
                markerWorld = cursorWorld;
            }
        }

        private float GetSpearPlanReach()
        {
            float range = ClampFloat(Math.Max(ForwardEliteScanMaxYards,
                Math.Max(ForwardEliteCommittedMaxYards, LinearTrashMaxYards)), 30f, PullPlanMaximumReachYards);
            return MaxPlayerDistanceYards > 0f ? Math.Min(range, MaxPlayerDistanceYards) : range;
        }

        private bool TryNativeHitboxPullPlan(
            IWorldCoordinate mePos,
            IWorldCoordinate cursorWorld,
            float cursorX,
            float cursorY,
            out float aimX,
            out float aimY,
            out IWorldCoordinate markerWorld, bool repeat = false)
        {
            aimX = cursorX;
            aimY = cursorY;
            markerWorld = cursorWorld;
            _nativePlanTargetAcdId = 0;
            _nativePlanKeepLane = false;

            if (mePos == null || cursorWorld == null || Hud?.Game?.AliveMonsters == null)
                return false;

            bool mapAvailable=MapPullStatus()!=null;
            float manualX = cursorWorld.X - mePos.X;
            float manualY = cursorWorld.Y - mePos.Y;
            float manualDistance = (float)Math.Sqrt((manualX * manualX) + (manualY * manualY));
            if (manualDistance <= 0.1f)
                return false;

            float manualAngle = (float)Math.Atan2(manualY, manualX);
            float maximumAngle = ClampFloat(MaxSnapAngleDegrees, 8f, 45f) * (float)Math.PI / 180f;
            float maximumReach = GetSpearPlanReach();
            long repeatNowMs = Hud.Game.CurrentRealTimeMilliseconds;


            bool aimingPastStack = manualDistance > StackedLeaderSuppressYards + 3f;
            List<PullBody> bodies = _pullBodies;
            bodies.Clear();
            _pullPackGroupIds.Clear();
            _pullPackAliveCounts.Clear();
            int nextPackGroup = 0;
            bool hasLeader = false;
            int leaderCount = 0;
            IMonster singleLeader = null;

            foreach (IMonster monster in Hud.Game.AliveMonsters)
            {
                if (monster == null || !monster.IsAlive || monster.FloorCoordinate == null)
                    continue;

                float relX = monster.FloorCoordinate.X - mePos.X;
                float relY = monster.FloorCoordinate.Y - mePos.Y;
                float distance = (float)Math.Sqrt((relX * relX) + (relY * relY));
                if (!(distance > 1.5f) || (MaxPlayerDistanceYards > 0f && distance > MaxPlayerDistanceYards))
                    continue;
                if (MinPlayerDistanceYards > 0f && distance < MinPlayerDistanceYards)
                    continue;

                float radius = Math.Max(0.35f, GetMonsterRadiusBottom(monster));
                if (distance > maximumReach + radius + PullRayExtraRadiusYards) continue;
                float angle = (float)Math.Atan2(relY, relX);
                float relativeAngle = NormalizeAngle(angle - manualAngle);
                float halfWidth = (float)Math.Asin(Math.Min(0.95f, (radius + PullRayExtraRadiusYards) / distance));
                if (relativeAngle + halfWidth < -maximumAngle || relativeAngle - halfWidth > maximumAngle)
                    continue;

                bool recentlyPulled = IsHeldEliteProtected(monster.AcdId, repeatNowMs);
                int tier;
                if (IsLeaderElite(monster))
                {
                    if (IsEliteBlocked(monster) || !IsEliteAllowed(monster))
                        continue;
                    if (aimingPastStack && IsStackedLeaderElite(monster, mePos))
                        continue;
                    tier = 3;
                }
                else if (IsEliteMinion(monster))
                {
                    if (!IsPullableTrashAllowed(monster))
                        continue;
                    tier = 2;
                }
                else
                {
                    if (!monster.IsOnScreen || !IsPullableTrashAllowed(monster))
                        continue;
                    tier = IsHighValueTrash(monster) ? 1 : 0;
                }

                float progression = 0f;
                try
                {
                    if (monster.SnoMonster != null && monster.SnoMonster.RiftProgression > 0f)
                        progression = monster.SnoMonster.RiftProgression;
                }
                catch { }

                int packGroup = -1;
                if (tier == 3)
                {
                    hasLeader = true;
                    IMonsterPack pack = null;
                    try { pack = monster.Pack; } catch { }

                    if (pack != null)
                    {
                        if (!_pullPackGroupIds.TryGetValue(pack, out packGroup))
                        {
                            packGroup = nextPackGroup++;
                            _pullPackGroupIds[pack] = packGroup;
                            if (mapAvailable)
                            {
                                try { _pullPackAliveCounts[packGroup] = pack.MonstersAlive?.Count(IsLeaderElite) ?? 0; }
                                catch { }
                            }
                        }
                    }
                    else
                    {
                        // Preserve the previous behavior: leaders without a Pack object
                        // count independently for pull-plan pack coverage.
                        packGroup = nextPackGroup++;
                    }
                }

                _pullPackAliveCounts.TryGetValue(packGroup, out int alivePackLeaders);
                bodies.Add(new PullBody
                {
                    Monster = monster,
                    RelX = relX,
                    RelY = relY,
                    Angle = angle,
                    Distance = distance,
                    Radius = radius,
                    Tier = tier,
                    PackGroup = packGroup,
                    Progression = progression,
                    Fresh = !recentlyPulled,
                    OnScreen = tier == 3 && monster.IsOnScreen,
                    AlivePackLeaders = alivePackLeaders,
                    Travel = PullTravel.Unknown,
                });
                if (tier == 3) { leaderCount++; singleLeader = monster; }
            }

            if (!hasLeader)
            {
                if (repeat && !EnableLinearTrashDensityPull)
                {
                    TracePull("PLAN_SKIP", "reason=trash-repeat-disabled");
                    return false;
                }
                for (int i = bodies.Count - 1; i >= 0; i--)
                    if (bodies[i].Tier == 2)
                        bodies.RemoveAt(i);
            }
            if (bodies.Count == 0)
            {
                if (repeat) TracePull("PLAN_SKIP", "reason=no-eligible-bodies");
                return false;
            }

            var hovered = Hud.Game.SelectedMonster2;
            bool exactHover = IsLeaderElite(hovered) && hovered.FloorCoordinate != null
                && MatchesSpearPoint(cursorX,cursorY,Hud.Window.CursorX,Hud.Window.CursorY)
                && IsEliteAllowed(hovered,checkTargetCorridor:false) && !IsEliteBlocked(hovered);
            bool checkLaneWidth = mapAvailable && UseGeometrySafety;
            if (!checkLaneWidth && EnableSingleEliteCoreBias && bodies.Count == 1 && exactHover
                && TrySpearCoreContact(mePos,hovered,cursorX,cursorY,out float hoverContact))
            {
                _nativePlanTargetAcdId = hovered.AcdId;
                _nativePlanSafetyDistance = hoverContact;
                markerWorld = hovered.FloorCoordinate;
                TracePull("PLAN", "hovered-elite;target=" + hovered.AcdId);
                return true;
            }
            var coreTarget = exactHover ? hovered : leaderCount==1 ? singleLeader : null;
            if (!checkLaneWidth && EnableSingleEliteCoreBias && bodies.Count == 1 && coreTarget?.FloorCoordinate != null
                && (exactHover || !repeat || !IsHeldEliteProtected(coreTarget.AcdId,repeatNowMs)))
            {
                var center = coreTarget.FloorCoordinate;
                float angle = (float)Math.Atan2(center.Y - mePos.Y, center.X - mePos.X);
                float distance = Math.Min(mePos.XYDistanceTo(center),PullPlanMaximumAimYards);
                if (Math.Abs(NormalizeAngle(angle-manualAngle)) <= maximumAngle
                    && TryProjectSpearRayOnScreen(mePos,angle,distance,out float coreX,out float coreY)
                    && TrySpearCoreContact(mePos,coreTarget,coreX,coreY,out float coreContact))
                {
                    aimX=coreX;
                    aimY=coreY;
                    markerWorld=center;
                    _nativePlanTargetAcdId=coreTarget.AcdId;
                    _nativePlanSafetyDistance=coreContact;
                    TracePull("PLAN", "single-elite-center;target=" + coreTarget.AcdId);
                    return true;
                }
            }

            if (hasLeader)
                bodies.Sort((left, right) => left.Distance.CompareTo(right.Distance));
            if (checkLaneWidth)
                ProbePullTravel(bodies, mePos);

            List<float> relativeCandidates = _pullRelativeCandidates;
            relativeCandidates.Clear();
            relativeCandidates.Add(-maximumAngle);
            relativeCandidates.Add(0f);
            relativeCandidates.Add(maximumAngle);

            foreach (PullBody body in bodies)
            {
                float relativeAngle = NormalizeAngle(body.Angle - manualAngle);
                float halfWidth = (float)Math.Asin(Math.Min(0.95f,
                    (body.Radius + PullRayExtraRadiusYards) / body.Distance));
                relativeCandidates.Add(ClampFloat(relativeAngle, -maximumAngle, maximumAngle));
                relativeCandidates.Add(ClampFloat(relativeAngle - halfWidth, -maximumAngle, maximumAngle));
                relativeCandidates.Add(ClampFloat(relativeAngle + halfWidth, -maximumAngle, maximumAngle));
                if(mapAvailable) {
                    if (body.Tier == 3)
                    {
                        float coreAngle = (float)Math.Asin(Math.Min(0.95f, body.Radius * 0.40f / body.Distance));
                        relativeCandidates.Add(ClampFloat(relativeAngle - coreAngle, -maximumAngle, maximumAngle));
                        relativeCandidates.Add(ClampFloat(relativeAngle + coreAngle, -maximumAngle, maximumAngle));
                    }
                    // Nearby angular samples let a straight ray use the middle of a doorway.
                    // These stay inside the existing user aim cone and must hit eligible bodies.
                    float degree=(float)Math.PI/180f;
                    for(int offset=1;offset<=4;offset*=2) {
                        relativeCandidates.Add(ClampFloat(relativeAngle-offset*degree,-maximumAngle,maximumAngle));
                        relativeCandidates.Add(ClampFloat(relativeAngle+offset*degree,-maximumAngle,maximumAngle));
                    }
                }
            }

            relativeCandidates.Sort();
            int uniqueCount = 0;
            for (int i = 0; i < relativeCandidates.Count; i++)
            {
                float value = relativeCandidates[i];
                if (uniqueCount == 0 || Math.Abs(relativeCandidates[uniqueCount - 1] - value) > 0.00025f)
                    relativeCandidates[uniqueCount++] = value;
            }
            if (uniqueCount < relativeCandidates.Count)
                relativeCandidates.RemoveRange(uniqueCount, relativeCandidates.Count - uniqueCount);

            List<float> evaluationAngles = _pullEvaluationAngles;
            evaluationAngles.Clear();
            for (int i = 0; i < relativeCandidates.Count; i++)
            {
                evaluationAngles.Add(relativeCandidates[i]);
                if (i + 1 < relativeCandidates.Count)
                    evaluationAngles.Add((relativeCandidates[i] + relativeCandidates[i + 1]) * 0.5f);
            }

            EnsurePullPackHitCapacity(nextPackGroup);
            int minimumTrashBodies = Math.Max(2, LinearTrashMinBodies);
#if S7O_ZB_PULL_DIAGNOSTICS
            int underMinimum = 0;
            int safetyRejected = 0;
#endif

            bool allowSparseRepeat = repeat && EnableLinearTrashDensityPull && _heldSpearElites.Count != 0;
            PullPlan manualPlan = EvaluatePullPlanGeometry(
                bodies, manualAngle, manualAngle, maximumReach, hasLeader, checkLaneWidth);
            if (HasMinimumPullHits(manualPlan, hasLeader, minimumTrashBodies))
                FinalizePullPlanSafety(ref manualPlan, mePos, maximumReach);

            PullPlan bestPlan = new PullPlan();
            PullPlan sparseRepeat = new PullPlan();
            foreach (float relativeAngle in evaluationAngles)
            {
                float angle = manualAngle + relativeAngle;
                PullPlan candidate = EvaluatePullPlanGeometry(
                    bodies, angle, manualAngle, maximumReach, hasLeader && !allowSparseRepeat, checkLaneWidth);

                if (!HasMinimumPullHits(candidate, hasLeader, minimumTrashBodies))
                {
                    // If the density threshold rules out every lane, keep one useful forward
                    // alternative. Geometry still rejects a lane that intersects a protected elite.
                    if (allowSparseRepeat && candidate.Marker != null && candidate.LeaderHits == 0
                        && candidate.ManualDeviation <= 18f * ((float)Math.PI / 180f)
                        && (sparseRepeat.Marker == null || candidate.BodyHits > sparseRepeat.BodyHits
                            || (candidate.BodyHits == sparseRepeat.BodyHits && candidate.ManualDeviation < sparseRepeat.ManualDeviation)))
                        sparseRepeat = candidate;
#if S7O_ZB_PULL_DIAGNOSTICS
                    if (!hasLeader && candidate.BodyHits > 0) underMinimum++;
#endif
                    continue;
                }

                // Safety is the expensive portion (world-coordinate creation plus blocker
                // intersection work). A geometry result that already loses on the metrics
                // ranked ahead of Safety can never become the winner, so reject it before
                // doing that work.
                if (!IsPullPlanGeometryCompetitive(candidate, bestPlan, hasLeader))
                    continue;

                FinalizePullPlanSafety(ref candidate, mePos, maximumReach);
                if (IsBetterPullPlan(candidate, bestPlan, hasLeader))
                    bestPlan = candidate;
            }

            if (!bestPlan.Valid && sparseRepeat.Marker != null)
            {
                FinalizePullPlanSafety(ref sparseRepeat, mePos, maximumReach);
                if (sparseRepeat.Valid) bestPlan = sparseRepeat;
            }
#if S7O_ZB_PULL_DIAGNOSTICS
            PullPlan rankedPlan = bestPlan;
#endif
            if (!bestPlan.Valid)
            {
#if S7O_ZB_PULL_DIAGNOSTICS
                TracePullPlan("no-qualified-ray", bestPlan, rankedPlan, manualPlan,
                    evaluationAngles.Count, underMinimum, safetyRejected, minimumTrashBodies, repeat, mapAvailable);
#endif
                return false;
            }

            if (!hasLeader)
            {
                int preserveWithin = Math.Max(0, LinearTrashPreferWithinBodies);
                if (manualPlan.Valid
                    && manualPlan.WeightedDensity + preserveWithin >= bestPlan.WeightedDensity
                    && manualPlan.BodyHits + preserveWithin >= bestPlan.BodyHits
                    && (!checkLaneWidth || manualPlan.PullDensity >= bestPlan.PullDensity)
                    && (!mapAvailable||manualPlan.Safety<=bestPlan.Safety+0.01f))
                    bestPlan = manualPlan;
            }

            if (bestPlan.Marker == null)
                return false;

            if (checkLaneWidth && HasMinimumPullHits(bestPlan, hasLeader, minimumTrashBodies))
                _nativePlanKeepLane = TryCenterPullLane(ref bestPlan, bodies, mePos, manualAngle,
                    maximumAngle, maximumReach, hasLeader, minimumTrashBodies);

            if (bestPlan.ManualDeviation > 0.00025f
                && !TryProjectSpearRayOnScreen(mePos, bestPlan.Angle, bestPlan.AimDistance, out aimX, out aimY))
            {
                TracePull("PLAN_SKIP", "reason=ray-projection-failed;target=" + bestPlan.Marker.AcdId);
                return false;
            }

            _nativePlanTargetAcdId = bestPlan.Marker.AcdId;
            _nativePlanSafetyDistance = bestPlan.SafetyDistance;
            markerWorld = bestPlan.Marker.FloorCoordinate;
#if S7O_ZB_PULL_DIAGNOSTICS
            TracePullPlan("selected", bestPlan, rankedPlan, manualPlan,
                evaluationAngles.Count, underMinimum, safetyRejected, minimumTrashBodies, repeat, mapAvailable);
#endif
            return true;
        }

        private bool TrySpearCoreContact(IWorldCoordinate origin, IMonster target, float x, float y, out float contact)
        {
            contact = 0f;
            if (!IsSpearAimInWindow(x,y) || (SpearUsesMouse && !IsSafeSpearClick(x,y,false))) return false;
            var aim=GetScreenWorld((float)Math.Round(x),(float)Math.Round(y));
            if (aim==null) return false;
            float dx=aim.X-origin.X,dy=aim.Y-origin.Y;
            float length=(float)Math.Sqrt(dx*dx+dy*dy);
            if (!(length>0.1f)) return false;
            dx/=length; dy/=length;
            var center=target.FloorCoordinate;
            float tx=center.X-origin.X,ty=center.Y-origin.Y;
            float radius=Math.Max(0.35f,GetMonsterRadiusBottom(target));
            if (!SpearRayPassesCore(tx,ty,radius,dx,dy)
                || !SpearRayHits(tx,ty,radius,dx,dy,GetSpearPlanReach(),out _,out contact)) return false;
            var front=Hud.Window.CreateWorldCoordinate(origin.X+dx*contact,origin.Y+dy*contact,origin.Z);
            return front!=null && !SpearPullRayBlocked(origin,front)
                && (!UseGeometrySafety || ComputeLineSafetyPenalty(origin,front)<SimplePathRejectThreshold);
        }

        private static bool SpearRayPassesCore(float x,float y,float radius,float dx,float dy)
        {
            return x * dx + y * dy > 0f && Math.Abs(x * dy - y * dx) <= radius * 0.50f;
        }

        private static bool SpearRayHits(float x, float y, float radius, float dx, float dy,
            float reach, out float projection, out float contact)
        {
            projection = x * dx + y * dy;
            contact = 0f;
            float hitRadius = radius + PullRayExtraRadiusYards;
            if (projection < 1.5f || projection > reach + hitRadius) return false;
            float lateral = Math.Abs(x * dy - y * dx);
            if (lateral > hitRadius) return false;
            contact = Math.Max(1.5f, projection - (float)Math.Sqrt(
                Math.Max(0f, hitRadius * hitRadius - lateral * lateral)));
            return contact <= reach;
        }

        private bool IsHeldEliteProtected(uint id, long nowMs)
        {
            return _heldSpearElites.TryGetValue(id, out var state)
                && (nowMs < state.ProtectUntilMs || (state.Gesture == _spearGesture
                    ? nowMs < state.ReviewAtMs || state.Protected || state.Attempts >= 2
                    : nowMs < state.LastShotMs + RecentSpearPullProtectionMs));
        }

        private static bool SpearRayIsForward(float intentX, float intentY, float rayX, float rayY)
        {
            double dot = (double)intentX * rayX + (double)intentY * rayY;
            return dot > 0d && !double.IsInfinity(dot);
        }

        private static bool SpearScreenRayIsForward(float intentX, float intentY, float rayX, float rayY)
        {
            // A click nearly on the player has no reliable screen direction.
            return intentX*intentX+intentY*intentY<64f || SpearRayIsForward(intentX,intentY,rayX,rayY);
        }

        private bool ObserveSpearRay(IWorldCoordinate aim)
        {
            _spearRayElites.Clear();
            var origin = Hud.Game.Me.FloorCoordinate;
            var monsters = Hud.Game.AliveMonsters;
            if (origin == null || aim == null || monsters == null) return false;
            float dx = aim.X - origin.X, dy = aim.Y - origin.Y;
            float length = (float)Math.Sqrt(dx * dx + dy * dy);
            if (!(length >= 0.1f) || float.IsInfinity(length)) return false;
            dx /= length;
            dy /= length;
            float reach = GetSpearPlanReach();
            uint intendedTarget = _nativePullPlanUsed && !_pendingManualAim ? _pendingMarkerTargetAcdId : 0;
            float distanceToCheck = intendedTarget == 0
                ? Math.Min(reach, origin.XYDistanceTo(_pendingMapRayEnd ?? aim))
                : _nativePlanSafetyDistance;
            bool intendedHit = intendedTarget == 0;
            foreach (var monster in monsters)
            {
                if (monster == null || !monster.IsAlive || monster.FloorCoordinate == null) continue;
                bool intended = intendedTarget != 0 && monster.AcdId == intendedTarget;
                if (!intended && !IsLeaderElite(monster)) continue;
                var point = monster.FloorCoordinate;
                float radius = Math.Max(0.35f, GetMonsterRadiusBottom(monster));
                bool leader = IsLeaderElite(monster);
                if (intended && leader && !SpearRayPassesCore(point.X - origin.X, point.Y - origin.Y, radius, dx, dy))
                    continue;
                // A user scan limit changes target selection. The real spear still reaches farther.
                if (!SpearRayHits(point.X - origin.X, point.Y - origin.Y, radius, dx, dy,
                    leader ? PullPlanMaximumReachYards : reach, out _, out float contact)) continue;
                if (leader ? (!IsEliteAllowed(monster, checkTargetCorridor: false) || IsEliteBlocked(monster))
                    : !IsPullableTrashAllowed(monster, checkTargetCorridor: false)) continue;

                // Validate the rounded cast ray even when the actor center is behind a jamb.
                var contactPoint = Hud.Window.CreateWorldCoordinate(origin.X + dx * contact,
                    origin.Y + dy * contact, origin.Z);
                if (contactPoint == null || SpearPullRayBlocked(origin, contactPoint))
                {
                    if (intended) TracePull("PLAN_REJECT", "contact-blocked;target=" + monster.AcdId
                        + ";contact=" + contact.ToString("0.00"));
                    continue;
                }
                if (leader) _spearRayElites.Add(monster);
                if (contact > reach) continue;
                if (intended) TraceDoorwayContact(origin, point, contact, monster.AcdId);
                intendedHit |= intended;
                distanceToCheck = Math.Max(distanceToCheck, contact);
            }
            if (intendedTarget == 0) return true;
            if (!intendedHit)
            {
                TracePull("PLAN_REJECT", "no-reachable-intended-hit;target=" + intendedTarget);
                return false;
            }

            _pendingMapRayEnd = Hud.Window.CreateWorldCoordinate(origin.X + dx * distanceToCheck,
                origin.Y + dy * distanceToCheck, origin.Z);
            if (_pendingMapRayEnd == null || (!_pendingManualAim && SpearPullRayBlocked(origin, _pendingMapRayEnd)))
            {
                TracePull("PLAN_REJECT", "full-lane-blocked;target=" + intendedTarget
                    + ";reach=" + distanceToCheck.ToString("0.00"));
                return false;
            }
            return true;
        }

        private void RememberHeldSpearElites(int tick, long nowMs)
        {
            var origin = Hud.Game.Me.FloorCoordinate;
            foreach (var monster in _spearRayElites)
            {
                var point = monster.FloorCoordinate;
                if (origin == null || point == null) continue;
                float dx = origin.X - point.X, dy = origin.Y - point.Y;
                float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                if (distance < 1.5f) continue;
                if (!_heldSpearElites.TryGetValue(monster.AcdId, out var state))
                {
                    state = new HeldSpearElite();
                    _heldSpearElites.Add(monster.AcdId, state);
                }
                if (state.Gesture != _spearGesture) state.Attempts = 0;
                state.Gesture = _spearGesture;
                state.LastShotMs = nowMs;
                state.Attempts++;
                state.Tick = tick;
                state.StartX = point.X;
                state.StartY = point.Y;
                state.StartedDistance = distance;
                state.DirectionX = dx / distance;
                state.DirectionY = dy / distance;
                state.ReviewAtMs = nowMs + (distance > 55f ? 500 : 380);
                state.Protected = distance <= StackedLeaderSuppressYards;
                if (state.Protected) state.ProtectUntilMs = nowMs + RecentSpearPullProtectionMs;
            }
        }

        private static bool HasObservedSpearPull(float startDistance, float toward, float across)
        {
            return toward >= ClampFloat(startDistance * 0.24f, 4f, 12f)
                && Math.Abs(across) <= Math.Max(4f, toward * 0.55f);
        }

        private void UpdateHeldSpearElites(int tick, long nowMs)
        {
            if (_heldSpearElites.Count == 0) return;
            foreach (var monster in Hud.Game.AliveMonsters)
            {
                if (monster?.FloorCoordinate == null
                    || !_heldSpearElites.TryGetValue(monster.AcdId, out var state)
                    || state.Protected || tick <= state.Tick
                    || (state.Gesture != _spearGesture && nowMs >= state.LastShotMs + RecentSpearPullProtectionMs)) continue;
                var point = monster.FloorCoordinate;
                float dx = point.X - state.StartX, dy = point.Y - state.StartY;
                float toward = dx * state.DirectionX + dy * state.DirectionY;
                float across = dx * state.DirectionY - dy * state.DirectionX;
                if (!HasObservedSpearPull(state.StartedDistance, toward, across)) continue;
                state.Protected = true;
                state.ProtectUntilMs = nowMs + RecentSpearPullProtectionMs;
                TracePull("PULL_MOVED", "target=" + monster.AcdId + ";toward=" + toward.ToString("0.0")
                    + ";across=" + across.ToString("0.0") + ";attempt=" + state.Attempts);
            }
        }

        private bool SpearUsesMouse => WhirlwindInputHook.IsMouseBinding(_spearInputCode);

        private void RegisterSpearClickUi()
        {
            foreach (var slot in new[] { ActionKey.LeftSkill, ActionKey.RightSkill, ActionKey.Skill1, ActionKey.Skill2,
                ActionKey.Skill3, ActionKey.Skill4, ActionKey.Heal })
            {
                try { AddSpearClickUi(Hud.Render.GetPlayerSkillUiElement(slot)); }
                catch { }
            }
            AddSpearClickUi(Hud.Render.MinimapUiElement);
            AddSpearClickUi(Hud.Render.ParagonLevelUpSplashTextUiElement);
            foreach (string path in new[] {
                "Root.NormalLayer.game_notify_dialog_backgroundScreen.dialog_new_paragon_button",
                "Root.NormalLayer.Paragon_main.LayoutRoot.ParagonPointSelect",
                "Root.NormalLayer.SkillPane_main.LayoutRoot.SkillsList",
                "Root.NormalLayer.gamemenu_dialog.gamemenu_bkgrnd",
                "Root.NormalLayer.BattleNetProfile_main.LayoutRoot.OverlayContainer",
                "Root.NormalLayer.BattleNetLeaderboard_main.LayoutRoot.OverlayContainer",
                "Root.NormalLayer.BattleNetAchievements_main.LayoutRoot.OverlayContainer",
                "Root.NormalLayer.BattleNetStore_main.LayoutRoot.OverlayContainer",
                "Root.NormalLayer.Guild_main.LayoutRoot.OverlayContainer",
                "Root.TopLayer.follower_swap" })
            {
                try { AddSpearClickUi(Hud.Render.RegisterUiElement(path, null, null)); }
                catch { }
            }
        }

        private void AddSpearClickUi(IUiElement element)
        {
            if (element != null && !_spearClickUi.Contains(element)) _spearClickUi.Add(element);
        }

        private static bool InsideSpearUi(System.Drawing.RectangleF rect, float x, float y)
        {
            return rect.Width > 0 && rect.Height > 0 && x >= rect.Left - 2 && x <= rect.Right + 2
                && y >= rect.Top - 2 && y <= rect.Bottom + 2;
        }

        private bool IsSafeSpearClick(float x, float y, bool keepEdgeMargin)
        {
            if (!IsSpearAimInWindow(x, y)) return false;
            try
            {
                float w = Hud.Window.Size.Width, h = Hud.Window.Size.Height, scale = h / 1080f;
                if (keepEdgeMargin && (x < 28 * scale || x > w - 28 * scale
                    || y < 28 * scale || y > h - 45 * scale)) return false;

                if (_spearHudMenu != null && _spearHudMenu.IsAutomationLeftClickBlocked(x, y))
                    return false;
                if (Hud.Render.UiHidden) return true;
                foreach (var element in _spearClickUi)
                    if (element.Visible && InsideSpearUi(element.Rectangle, x, y)) return false;
                foreach (var player in Hud.Game.Players)
                {
                    var portrait = player?.PortraitUiElement;
                    if (portrait != null && portrait.Visible && InsideSpearUi(portrait.Rectangle, x, y))
                        return false;
                }
                // Native party portraits are handled above. The follower portrait has no equivalent API.
                return !InsideSpearUi(new System.Drawing.RectangleF(34f * scale, 57f * scale, 58f * scale, 61f * scale), x, y)
                    && !InsideSpearUi(new System.Drawing.RectangleF(w / 2f - 350f * scale, h - 205f * scale, 715f * scale, 205f * scale), x, y)
                    && !InsideSpearUi(new System.Drawing.RectangleF(0, h - 107f * scale, 93f * scale, 107f * scale), x, y)
                    && !InsideSpearUi(new System.Drawing.RectangleF(w - 166f * scale, h - 130f * scale, 166f * scale, 130f * scale), x, y);
            }
            catch { return false; }
        }

        private static readonly float[] SpearClickFractions = { 0.72f, 0.5f, 0.32f, 0.2f, 0.12f };

        private static bool TryKeepSpearRay(float originalX, float originalY, float cursorX, float cursorY,
            out float rayX, out float rayY)
        {
            rayX = rayY = 0;
            float cursorLength = (float)Math.Sqrt(cursorX * cursorX + cursorY * cursorY);
            float originalLength = (float)Math.Sqrt(originalX * originalX + originalY * originalY);
            if (!(cursorLength >= 3f) || !(originalLength >= 3f)
                || originalX * cursorX + originalY * cursorY <= 0
                || Math.Abs(originalX * cursorY - originalY * cursorX) / cursorLength > 0.65f)
                return false;
            rayX = cursorX / cursorLength * originalLength;
            rayY = cursorY / cursorLength * originalLength;
            return true;
        }

        private bool TryMoveSpearClickInward(IWorldCoordinate origin, ref IWorldCoordinate rayEnd,
            ref float x, ref float y, bool requireRelocation = false)
        {
            if (!requireRelocation && IsSafeSpearClick(x, y, !_pendingManualAim)) return true;
            if (origin == null || rayEnd == null) return false;
            float dx = rayEnd.X - origin.X, dy = rayEnd.Y - origin.Y;
            foreach (float distance in SpearClickFractions)
            {
                var candidate = Hud.Window.CreateWorldCoordinate(origin.X + dx * distance, origin.Y + dy * distance, origin.Z);
                var screen = candidate?.ToScreenCoordinate();
                if (screen == null) continue;
                float px = (float)Math.Round(screen.X), py = (float)Math.Round(screen.Y);
                if (!IsSafeSpearClick(px, py, true) || (requireRelocation && MatchesSpearPoint(px, py, x, y)))
                    continue;
                var check = GetScreenWorld(px, py);
                if (check == null || !TryKeepSpearRay(dx, dy, check.X - origin.X, check.Y - origin.Y,
                    out float rayX, out float rayY)) continue;
                var fullRay = Hud.Window.CreateWorldCoordinate(origin.X + rayX, origin.Y + rayY, rayEnd.Z);
                if (!_pendingManualAim && SpearPullRayBlocked(origin, fullRay)) continue;
                x = px;
                y = py;
                rayEnd = fullRay;
                return true;
            }
            // The margin is a preference. Actual UI bounds still veto edge clicks.
            bool safeEdge = !requireRelocation && IsSafeSpearClick(x, y, false);
            return safeEdge;
        }

        private enum SpearClickCheck { Veto, Wait, Ready }

        private static bool MatchesSpearPoint(float x, float y, float expectedX, float expectedY)
        { return Math.Abs(x - expectedX) <= 2f && Math.Abs(y - expectedY) <= 2f; }

        private SpearClickCheck CheckSpearClick(int tick, out float x, out float y)
        {
            x = y = 0f;
            if (_spearRetryAimTick == tick) return SpearClickCheck.Wait;
            if (!GetCursorPos(out var cursor)) return SpearClickCheck.Veto;
            x = cursor.X - Hud.Window.Offset.X;
            y = cursor.Y - Hud.Window.Offset.Y;
            return CheckSpearClickAt(tick, ref x, ref y);
        }

        private SpearClickCheck CheckSpearClickAt(int tick, ref float x, ref float y)
        {
            if (!IsSpearAimInWindow(x, y))
            {
                _cursorRestorePending = false;
                return SpearClickCheck.Veto;
            }

            if (!MatchesSpearPoint(x, y, _spearClickX, _spearClickY))
            {
                var origin = Hud.Game.Me.FloorCoordinate;
                var actual = GetScreenWorld(x, y);
                if (origin == null) return SpearClickCheck.Veto;
                if (actual != null && _cursorRestorePending && _pendingMapRayEnd != null
                    && (!SpearUsesMouse || IsSafeSpearClick(x, y, false))
                    && TryKeepSpearRay(_pendingMapRayEnd.X - origin.X, _pendingMapRayEnd.Y - origin.Y,
                        actual.X - origin.X, actual.Y - origin.Y, out float rayX, out float rayY))
                {
                    _pendingMapRayEnd = Hud.Window.CreateWorldCoordinate(origin.X + rayX, origin.Y + rayY, _pendingMapRayEnd.Z);
                }
                else
                {
                    if (actual != null && TryRefreshPendingEliteAim(tick, origin, x, y, actual))
                        return SpearClickCheck.Wait;
                    if (!_pendingManualAim)
                        TracePull("AIM_FALLBACK", "reason=live-cursor-off-ray;target=" + _pendingMarkerTargetAcdId
                            + ";expected=" + _spearClickX + "," + _spearClickY + ";actual=" + x + "," + y);
                    _cursorRestorePending = false;
                    _spearWarpKnown = false;
                    SetManualSpearRay(origin, x, y, actual);
                }
            }

            if (!SpearUsesMouse || (IsSafeSpearClick(x, y, false) && IsSpearWorldHoverSafe()))
                return SpearClickCheck.Ready;
            if (_spearRetryAimTick >= 0) return SpearClickCheck.Veto;

            // A follower or UI hover can become visible in the snapshot after preparation.
            // Move once along the same ray and wait for a fresh hover before sending input.
            if (!_cursorRestorePending)
            {
                _savedCursorX = x;
                _savedCursorY = y;
                _whirlwindResumeHoverSafe = false;
            }
            if (TryMoveSpearClickInward(Hud.Game.Me.FloorCoordinate, ref _pendingMapRayEnd, ref x, ref y, true)
                && TrySettleSpearAimOnce(x, y, tick))
                return SpearClickCheck.Wait;
            return SpearClickCheck.Veto;
        }

        private bool TryRefreshPendingEliteAim(int tick, IWorldCoordinate origin, float x, float y,
            IWorldCoordinate liveAim)
        {
            if (_pendingManualAim || !_nativePullPlanUsed || _nativePlanKeepLane
                || _pendingMarkerTargetAcdId == 0 || _spearRetryAimTick >= 0)
                return false;

            var target = Hud.Game.AliveMonsters.FirstOrDefault(monster => monster != null && monster.AcdId == _pendingMarkerTargetAcdId);
            if (!IsLeaderElite(target) || !target.IsAlive || target.FloorCoordinate == null
                || IsEliteBlocked(target) || !IsEliteAllowed(target, checkTargetCorridor: false))
                return false;

            var center = target.FloorCoordinate;
            float dx = center.X - origin.X, dy = center.Y - origin.Y;
            float angle = (float)Math.Atan2(dy, dx);
            float maxAngle = ClampFloat(MaxSnapAngleDegrees, 8f, 45f) * (float)Math.PI / 180f;
            if (!SpearRayIsForward(_spearIntentX, _spearIntentY, dx, dy)
                || Math.Abs(NormalizeAngle(angle - (float)Math.Atan2(_spearIntentY, _spearIntentX))) > maxAngle)
                return false;

            if (liveAim != null)
            {
                float liveX = liveAim.X - origin.X, liveY = liveAim.Y - origin.Y;
                if (!SpearRayIsForward(liveX, liveY, dx, dy)
                    || Math.Abs(NormalizeAngle(angle - (float)Math.Atan2(liveY, liveX))) > maxAngle)
                    return false;
            }

            float distance = Math.Min(origin.XYDistanceTo(center), PullPlanMaximumAimYards);
            if (!TryProjectSpearRayOnScreen(origin, angle, distance, out float coreX, out float coreY)
                || MatchesSpearPoint(x, y, coreX, coreY)
                || !TrySpearCoreContact(origin, target, coreX, coreY, out float contact))
                return false;
            var rayEnd = MapPullRayEnd(origin, coreX, coreY, center, contact);
            if (rayEnd == null || SpearPullRayBlocked(origin, rayEnd)
                || !TrySettleSpearAimOnce(coreX, coreY, tick))
                return false;

            if (liveAim != null)
            {
                _savedCursorX = _spearUserX = x;
                _savedCursorY = _spearUserY = y;
            }
            _pendingMarkerWorld = center;
            _pendingMapRayEnd = rayEnd;
            _nativePlanSafetyDistance = contact;
            TracePull("AIM_REFRESH", "target=" + target.AcdId + ";reason="
                + (liveAim == null ? "core-moved" : "cursor-drift"));
            return true;
        }

        private bool TrySettleSpearAimOnce(float x, float y, int tick)
        {
            if (_spearRetryAimTick >= 0 || !SafeMouseMove(x, y)) return false;
            RememberSpearWarp(x, y);
            _spearRetryAimTick = tick;
            _spearClickX = x;
            _spearClickY = y;
            _cursorRestorePending = true;
            return true;
        }

        private bool IsSpearWorldHoverSafe() => IsSpearWorldHoverTargetSafe(Hud.Game.SelectedActor);

        private static bool IsSpearWorldHoverTargetSafe(IActor hovered)
        {
            if (hovered == null) return true;

            var kind = hovered.SnoActor?.Kind ?? ActorKind.None;
            if (hovered is IPlayer || kind == ActorKind.Player || kind == ActorKind.Follower) return false;
            if (hovered is IMonster) return true;

            return !hovered.IsClickable && hovered.GizmoType != GizmoType.Portal
                && hovered.GizmoType != GizmoType.BossPortal && kind != ActorKind.Shrine && kind != ActorKind.Portal;
        }

        private int ReadWhirlwindBinding()
        {
            var powers = Hud.Game.Me?.Powers;
            if (powers?.CurrentSkills == null) return 0;
            uint sno = Hud.Sno.SnoPowers.Barbarian_Whirlwind.Sno;
            foreach (var skill in powers.CurrentSkills)
            {
                if (skill?.SnoPower?.Sno != sno) continue;
                return ResolveActionBinding(skill.Key);
            }
            return 0;
        }

        private int ResolveActionBinding(ActionKey slot)
        {
            switch (slot)
            {
                case ActionKey.LeftSkill: return (int)Keys.LButton;
                case ActionKey.RightSkill: return (int)Keys.RButton;
                case ActionKey.Skill1:
                case ActionKey.Skill2:
                case ActionKey.Skill3:
                case ActionKey.Skill4:
                    return Hud.GetPlugin<s7o_AutoSkill>()?.GetCastVirtualKey(slot) ?? 0;
                default: return 0;
            }
        }

        private void UpdateWhirlwindHook()
        {
            if (!PauseWhirlwindForSpear)
            {
                StopWhirlwindHook();
                return;
            }
            int now = Environment.TickCount;
            if (_nextWhirlwindBindingCheck != 0 && unchecked(now - _nextWhirlwindBindingCheck) < 0) return;
            _nextWhirlwindBindingCheck = unchecked(now + 250);
            int key = ReadWhirlwindBinding();
            if (_whirlwindHook != null && _whirlwindHook.Key == key && !_whirlwindHook.Stopped) return;
            if (_pausedWhirlwind != null) return;
            StopWhirlwindHook();
            if (!WhirlwindInputHook.IsUsableBinding(key) || !Hud.Window.IsForeground) return;
            IntPtr gameWindow = WhirlwindInputHook.GetDiabloWindow();
            if (gameWindow != IntPtr.Zero) _whirlwindHook = new WhirlwindInputHook(key, gameWindow);
        }

        private void TryPauseWhirlwind()
        {
            if (_pausedWhirlwind != null)
            {
                // A previous cast can be waiting for a safe resume over UI.
                _whirlwindResumePending = false;
                _whirlwindResumeHoverSafe = IsSpearWorldHoverSafe();
                return;
            }
            var hook = _whirlwindHook;
            // During a fast resume the buff can lag behind the physical channel.
            if (!PauseWhirlwindForSpear || !Hud.Window.IsForeground || hook == null || !hook.PhysicalDown
                || hook.Key == _spearInputCode || hook.Key == (int)KeyToWinKeys(Hotkey)
                || hook.Key != ReadWhirlwindBinding())
                return;
            _whirlwindResumeHoverSafe = !hook.UsesMouse || IsSpearWorldHoverSafe();
            if (hook.TryPause())
            {
                _pausedWhirlwind = hook;
                _pausedWhirlwindWorldId = Hud.Game.Me.WorldId;
            }
        }

        private static bool IsSameWhirlwindWorld(uint pausedWorldId, uint currentWorldId)
        {
            return pausedWorldId != 0 && pausedWorldId == currentWorldId;
        }

        private void FinishWhirlwindPause(bool mayResume)
        {
            var hook = _pausedWhirlwind;
            if (hook == null) return;
            if (mayResume && _spearHeldSinceMs >= 0 && IsHotkeyPhysicallyDownNative()) return;
            bool allowed = mayResume && PauseWhirlwindForSpear && Enabled && CanRun() && hook.CanResumeHeld()
                && (!_checkAreaWhirlwindResume || (IsSameWhirlwindWorld(_pausedWhirlwindWorldId, Hud.Game.Me.WorldId)
                    && ReadWhirlwindBinding() == hook.Key));
            if (allowed && (s7o_InputReleaseArbiter.HasPendingRelease
                || (hook.UsesMouse && !CanResumeWhirlwindAtPointer())))
            {
                _whirlwindResumePending = true;
                return;
            }

            _pausedWhirlwind = null;
            _pausedWhirlwindWorldId = 0;
            _checkAreaWhirlwindResume = false;
            _whirlwindResumePending = false;
            hook.Resume(allowed);
        }

        private bool CanResumeWhirlwindAtPointer()
        {
            if (!GetCursorPos(out var cursor)) return false;
            float x = cursor.X - Hud.Window.Offset.X, y = cursor.Y - Hud.Window.Offset.Y;
            if (!IsSafeSpearClick(x, y, false)) return false;
            // Immediately after a restore, the native hover can still describe the spear point.
            if (!_whirlwindResumePending && MatchesSpearPoint(x, y, _savedCursorX, _savedCursorY))
                return _whirlwindResumeHoverSafe;
            return IsSpearWorldHoverSafe();
        }

        private void StopWhirlwindHook()
        {
            FinishWhirlwindPause(false);
            var hook = _whirlwindHook;
            _whirlwindHook = null;
            hook?.Dispose();
        }

        private sealed class WhirlwindInputHook : IDisposable
        {
            private const int KeyboardHook = 13, MouseHook = 14, PauseExpiryMs = 750;
            private readonly HookCallback _callback;
            private readonly bool _mouse;
            private readonly IntPtr _gameWindow;
            private volatile bool _running, _stopping, _stopped;
            private int _threadId, _physicalDown, _pauseTick;
            private IntPtr _pausedWindow;

            public int Key { get; }
            public bool Running => _running;
            public bool Stopped => _stopped;
            public bool UsesMouse => _mouse;
            public bool PhysicalDown => Volatile.Read(ref _physicalDown) != 0;

            public WhirlwindInputHook(int key, IntPtr gameWindow)
            {
                Key = key;
                _gameWindow = gameWindow;
                _mouse = IsMouseBinding(key);
                _callback = OnInput;
                var thread = new Thread(Run) { IsBackground = true, Name = "s7o AutoSnap Whirlwind handoff" };
                thread.Start();
            }

            public static bool IsMouseBinding(int key)
            { return key == 1 || key == 2 || key == 4 || key == 5 || key == 6; }

            public static bool IsUsableBinding(int key) { return key > 0 && key < 255 && key != 3; }

            public static bool IsBindingDown(int key)
            { return key != 0 && (GetAsyncKeyState(key) & 0x8000) != 0; }

            public static IntPtr GetDiabloWindow()
            {
                IntPtr window = GetForegroundWindow();
                if (window == IntPtr.Zero) return IntPtr.Zero;
                GetWindowThreadProcessId(window, out uint pid);
                if (pid == 0) return IntPtr.Zero;
                try
                {
                    using (var process = System.Diagnostics.Process.GetProcessById((int)pid))
                    {
                        string name = process.ProcessName;
                        return name == "Diablo III64" || name == "Diablo III" ? window : IntPtr.Zero;
                    }
                }
                catch { return IntPtr.Zero; }
            }

            public bool TryPause()
            {
                if (!_running || _stopping || !PhysicalDown) return false;
                IntPtr gameWindow = _gameWindow;
                if (GetForegroundWindow() != gameWindow) return false;
                Volatile.Write(ref _pauseTick, Environment.TickCount);
                if (Interlocked.CompareExchange(ref _pausedWindow, gameWindow, IntPtr.Zero) != IntPtr.Zero)
                    return false;
                if (GetForegroundWindow() == gameWindow && SendGameInput(Key, false)) return true;
                Interlocked.Exchange(ref _pausedWindow, IntPtr.Zero);
                return false;
            }

            public bool RefreshPause()
            {
                int now = Environment.TickCount;
                if (!_running || _stopping || !IsPauseActive(Volatile.Read(ref _pausedWindow), GetForegroundWindow(),
                    unchecked(now - Volatile.Read(ref _pauseTick)))) return false;
                Volatile.Write(ref _pauseTick, now);
                return true;
            }

            public bool CanResumeHeld()
            {
                return _running && !_stopping && CanResume(Volatile.Read(ref _pausedWindow), GetForegroundWindow(),
                    Volatile.Read(ref _physicalDown) != 0, unchecked(Environment.TickCount - Volatile.Read(ref _pauseTick)));
            }

            public bool Resume(bool allowed)
            {
                IntPtr window = Interlocked.Exchange(ref _pausedWindow, IntPtr.Zero);
                if (!allowed || !_running || !CanResume(window, GetForegroundWindow(),
                    Volatile.Read(ref _physicalDown) != 0, unchecked(Environment.TickCount - Volatile.Read(ref _pauseTick))))
                    return false;
                if (!SendGameInput(Key, true)) return false;
                // An up or focus change can race the synthetic down. Pair that down immediately.
                if (Volatile.Read(ref _physicalDown) != 0 && GetForegroundWindow() == window) return true;
                if (!SendGameInput(Key, false)) SendGameInput(Key, false);
                return false;
            }

            private static bool CanResume(IntPtr pausedWindow, IntPtr foreground, bool held, int elapsed)
            { return IsPauseActive(pausedWindow, foreground, elapsed) && held; }

            private static bool IsPauseActive(IntPtr pausedWindow, IntPtr foreground, int elapsed)
            { return pausedWindow != IntPtr.Zero && foreground == pausedWindow && elapsed >= 0 && elapsed <= PauseExpiryMs; }

            private bool ObservePhysicalInput(int key, bool down, IntPtr foreground, int now)
            {
                if (key != Key) return false;
                Volatile.Write(ref _physicalDown, down ? 1 : 0);
                return !_stopping && IsPauseActive(Volatile.Read(ref _pausedWindow), foreground,
                    unchecked(now - Volatile.Read(ref _pauseTick)));
            }

            public void Dispose()
            {
                _stopping = true;
                Interlocked.Exchange(ref _pausedWindow, IntPtr.Zero);
                int id = Volatile.Read(ref _threadId);
                if (id != 0) PostThreadMessage(unchecked((uint)id), 0x0012, UIntPtr.Zero, IntPtr.Zero);
            }

            private void Run()
            {
                IntPtr hook = IntPtr.Zero;
                try
                {
                    PeekMessage(out NativeMessage message, IntPtr.Zero, 0, 0, 0);
                    Volatile.Write(ref _threadId, unchecked((int)GetCurrentThreadId()));
                    if (_stopping) return;
                    hook = SetWindowsHookEx(_mouse ? MouseHook : KeyboardHook, _callback, GetModuleHandle(null), 0);
                    if (hook == IntPtr.Zero) return;
                    Volatile.Write(ref _physicalDown, (GetAsyncKeyState(Key) & 0x8000) != 0 ? 1 : 0);
                    _running = true;
                    while (!_stopping && GetMessage(out message, IntPtr.Zero, 0, 0) > 0) { }
                }
                catch { }
                finally
                {
                    _running = false;
                    Interlocked.Exchange(ref _pausedWindow, IntPtr.Zero);
                    if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
                    Volatile.Write(ref _threadId, 0);
                    _stopped = true;
                }
            }

            private IntPtr OnInput(int code, IntPtr message, IntPtr data)
            {
                if (code == 0 && !_stopping)
                {
                    try
                    {
                        int msg = message.ToInt32(), key;
                        bool down;
                        if (_mouse && ((msg >= 0x201 && msg <= 0x208) || msg == 0x20B || msg == 0x20C))
                        {
                            var input = Marshal.PtrToStructure<MouseHookData>(data);
                            if ((input.Flags & 1) == 0 && DecodeMouseButton(msg, input.MouseData, out key, out down)
                                && key == Key && ObservePhysicalInput(key, down, GetForegroundWindow(), Environment.TickCount))
                                return (IntPtr)1;
                        }
                        else if (!_mouse && (msg == 0x100 || msg == 0x101 || msg == 0x104 || msg == 0x105))
                        {
                            var input = Marshal.PtrToStructure<KeyboardHookData>(data);
                            key = unchecked((int)input.VirtualKey);
                            if ((input.Flags & 0x10) == 0 && key == Key && ObservePhysicalInput(key,
                                msg == 0x100 || msg == 0x104, GetForegroundWindow(), Environment.TickCount))
                                return (IntPtr)1;
                        }
                    }
                    catch { }
                }
                return CallNextHookEx(IntPtr.Zero, code, message, data);
            }

            private static bool DecodeMouseButton(int message, uint data, out int key, out bool down)
            {
                down = message == 0x201 || message == 0x204 || message == 0x207 || message == 0x20B;
                switch (message)
                {
                    case 0x201: case 0x202: key = 1; return true;
                    case 0x204: case 0x205: key = 2; return true;
                    case 0x207: case 0x208: key = 4; return true;
                    case 0x20B: case 0x20C: key = (data >> 16) == 1 ? 5 : 6; return true;
                    default: key = 0; return false;
                }
            }

            public static bool SendGameInput(int key, bool down)
            {
                if (!IsUsableBinding(key)) return false;
                bool mouse = IsMouseBinding(key);
                var input = new NativeInput { Type = mouse ? 0u : 1u };
                if (mouse)
                {
                    switch (key)
                    {
                        case 1: input.Data.Mouse.Flags = down ? 0x0002u : 0x0004u; break;
                        case 2: input.Data.Mouse.Flags = down ? 0x0008u : 0x0010u; break;
                        case 4: input.Data.Mouse.Flags = down ? 0x0020u : 0x0040u; break;
                        default:
                            input.Data.Mouse.Flags = down ? 0x0080u : 0x0100u;
                            input.Data.Mouse.MouseData = key == 5 ? 1u : 2u;
                            break;
                    }
                }
                else
                {
                    input.Data.Keyboard.VirtualKey = (ushort)key;
                    uint scan = MapVirtualKey((uint)key, 4);
                    input.Data.Keyboard.Flags = ((scan & 0xFF00u) == 0xE000u ? 1u : 0u) | (down ? 0u : 2u);
                }
                return SendInput(1, ref input, NativeInputSize) == 1;
            }

            private static readonly int NativeInputSize = Marshal.SizeOf(typeof(NativeInput));
            private delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);

            [StructLayout(LayoutKind.Sequential)]
            private struct NativeMessage
            { public IntPtr Window; public uint Message; public UIntPtr WParam; public IntPtr LParam; public uint Time; public SpearCursorPoint Point; public uint Private; }
            [StructLayout(LayoutKind.Sequential)]
            private struct MouseHookData
            { public SpearCursorPoint Point; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo; }
            [StructLayout(LayoutKind.Sequential)]
            private struct KeyboardHookData
            { public uint VirtualKey, ScanCode, Flags, Time; public UIntPtr ExtraInfo; }
            [StructLayout(LayoutKind.Sequential)]
            private struct NativeInput
            { public uint Type; public NativeInputData Data; }
            [StructLayout(LayoutKind.Explicit)]
            private struct NativeInputData
            {
                [FieldOffset(0)] public MouseInput Mouse;
                [FieldOffset(0)] public KeyboardInput Keyboard;
            }
            [StructLayout(LayoutKind.Sequential)]
            private struct MouseInput
            { public int X, Y; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo; }
            [StructLayout(LayoutKind.Sequential)]
            private struct KeyboardInput
            { public ushort VirtualKey, ScanCode; public uint Flags, Time; public UIntPtr ExtraInfo; }

            [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
            private static extern IntPtr SetWindowsHookEx(int id, HookCallback callback, IntPtr module, uint thread);
            [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
            [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
            [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
            [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
            [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")] private static extern uint MapVirtualKey(uint key, uint mode);
            [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref NativeInput input, int size);
            [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, UIntPtr wParam, IntPtr lParam);
            [DllImport("user32.dll")] private static extern bool PeekMessage(out NativeMessage message, IntPtr window, uint min, uint max, uint remove);
            [DllImport("user32.dll")] private static extern int GetMessage(out NativeMessage message, IntPtr window, uint min, uint max);
            [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string name);
            [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SpearCursorPoint { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out SpearCursorPoint point);

        private bool IsSpearAimInWindow(float x, float y)
        {
            var size = Hud.Window.Size;
            return x >= 0f && y >= 0f && x <= size.Width - 1f && y <= size.Height - 1f;
        }

        private bool TryFitSpearAimToWindow(IWorldCoordinate from, ref float x, ref float y,
            IWorldCoordinate directTarget = null)
        {
            if (IsSpearAimInWindow(x, y)) return true;
            if (from == null || float.IsNaN(x) || float.IsNaN(y)
                || float.IsInfinity(x) || float.IsInfinity(y)) return false;

            var world = directTarget;
            if (world == null)
            {
                // A blended screen aim is not necessarily the marker's centre. Intersect
                // its ray with the viewport first, then recover the actual world direction.
                var origin = from.ToScreenCoordinate();
                var size = Hud.Window.Size;
                const float margin = 18f;
                if (origin == null || !IsComfortableScreenAim(origin.X, origin.Y, margin)) return false;
                float dx = x - origin.X, dy = y - origin.Y;
                float tx = dx > 0f ? (size.Width - margin - origin.X) / dx
                    : dx < 0f ? (margin - origin.X) / dx : float.PositiveInfinity;
                float ty = dy > 0f ? (size.Height - margin - origin.Y) / dy
                    : dy < 0f ? (margin - origin.Y) / dy : float.PositiveInfinity;
                float scale = Math.Min(tx, ty);
                if (!(scale > 0f && scale <= 1f)) return false;
                world = GetScreenWorld(origin.X + dx * scale, origin.Y + dy * scale);
            }
            if (world == null) return false;
            float wx = world.X - from.X, wy = world.Y - from.Y;
            float distance = (float)Math.Sqrt(wx * wx + wy * wy);
            if (!(distance > 0.1f) || float.IsInfinity(distance)) return false;
            float px, py;
            if (!TryProjectSpearRayOnScreen(from, (float)Math.Atan2(wy, wx),
                Math.Min(distance, PullPlanMaximumAimYards), out px, out py)) return false;
            x = px;
            y = py;
            return true;
        }

        private bool TryProjectSpearRayOnScreen(IWorldCoordinate from, float angle, float requestedDistance,
            out float screenX, out float screenY)
        {
            screenX = screenY = 0f;
            if (from == null || Hud?.Window == null) return false;
            float margin = 18f;
            float width = Hud.Window.Size.Width, height = Hud.Window.Size.Height;
            if (width <= margin * 2f || height <= margin * 2f) return false;
            float dx = (float)Math.Cos(angle), dy = (float)Math.Sin(angle);
            float low = 0f, high = Math.Max(4f, requestedDistance);
            float bestX = 0f, bestY = 0f;
            bool found = false;
            try
            {
                for (int iteration = 0; iteration < 12; iteration++)
                {
                    float distance = iteration == 0 ? high : (low + high) * 0.5f;
                    var world = Hud.Window.CreateWorldCoordinate(from.X + dx * distance,
                        from.Y + dy * distance, from.Z);
                    var screen = world?.ToScreenCoordinate();
                    bool inside = screen != null && screen.X >= margin && screen.Y >= margin
                        && screen.X <= width - margin && screen.Y <= height - margin;
                    if (inside)
                    {
                        bestX = screen.X; bestY = screen.Y;
                        low = distance; found = true;
                        if (iteration == 0) break;
                    }
                    else high = distance;
                }
                if (!found) return false;
                var check = GetScreenWorld(bestX, bestY);
                if (check == null) return false;
                float observed = (float)Math.Atan2(check.Y - from.Y, check.X - from.X);
                if (Math.Abs(NormalizeAngle(observed - angle)) > 3f * (float)Math.PI / 180f)
                    return false;
                screenX = bestX; screenY = bestY;
                return true;
            }
            catch { return false; }
        }

        private PullPlan EvaluatePullPlanGeometry(
            List<PullBody> bodies,
            float angle,
            float manualAngle,
            float maximumReach,
            bool requireLeader, bool scoreTravel = false)
        {
            var plan = new PullPlan
            {
                Angle = angle,
                ManualDeviation = Math.Abs(NormalizeAngle(angle - manualAngle)),
                AimDistance = PullPlanMinimumAimYards,
                SafetyDistance = PullPlanMinimumAimYards,
                Safety = float.MaxValue,
            };

            float directionX = (float)Math.Cos(angle);
            float directionY = (float)Math.Sin(angle);
            float farthestProjection = 0f;
            float farthestContact = 0f;
            float usefulContact = 0f;
            float leaderContact = 0f;
            int packHitStamp = NextPullPackHitStamp();
            float markerPriority = float.MinValue;
            IMonster leaderAnchor = null;
            int bodiesHit = 0;

            for (int i = 0; i < bodies.Count; i++)
            {
                PullBody body = bodies[i];
                if (!SpearRayHits(body.RelX, body.RelY, body.Radius, directionX, directionY,
                    maximumReach, out float projection, out float contact))
                    continue;
                plan.LargestHitRadius = Math.Max(plan.LargestHitRadius, body.Radius);
                farthestProjection = Math.Max(farthestProjection, projection);
                farthestContact = Math.Max(farthestContact, contact);
                plan.Progression += body.Progression;

                bool physicalHit = Math.Abs(body.RelX * directionY - body.RelY * directionX) <= body.Radius;
                int movementValue = scoreTravel && physicalHit ? PullMovementValue(body.Travel) : 0;
                if (scoreTravel && physicalHit)
                {
                    int weight = body.Tier == 1 ? 3 : body.Tier == 2 ? 2 : 1;
                    plan.PullDensity += movementValue * weight;
                    if (body.Travel == PullTravel.Clear) plan.ClearHits++;
                    else if (body.Travel == PullTravel.Peel) plan.PeelHits++;
                    else if (body.Travel == PullTravel.Blocked) plan.BlockedHits++;
                    if (movementValue > 0) usefulContact = Math.Max(usefulContact, contact);
                }

                if (body.Tier == 3)
                {
                    plan.LeaderMovementValue += movementValue;
                    plan.LeaderHits++;
                    if (body.Fresh) plan.FreshLeaderHits++;
                    if (SpearRayPassesCore(body.RelX, body.RelY, body.Radius, directionX, directionY))
                    {
                        float coreOffset = Math.Abs(body.RelX * directionY - body.RelY * directionX) / body.Radius;
                        if (leaderAnchor == null || (body.OnScreen && !plan.LeaderOnScreen)
                            || (body.OnScreen == plan.LeaderOnScreen && ((body.Fresh && !plan.LeaderFresh)
                                || (body.Fresh == plan.LeaderFresh && (body.Travel > plan.LeaderTravel
                                    || (body.Travel == plan.LeaderTravel && (coreOffset < plan.LeaderCoreOffset
                                        || (coreOffset == plan.LeaderCoreOffset && body.Distance < plan.LeaderDistance))))))))
                        {
                            leaderAnchor = body.Monster;
                            plan.LeaderTravel = body.Travel;
                            leaderContact = contact;
                            plan.LeaderFresh = body.Fresh;
                            plan.LeaderOnScreen = body.OnScreen;
                            plan.LeaderDistance = body.Distance;
                            plan.LeaderCoreOffset = coreOffset;
                            plan.BodiesAheadOfLeader = bodiesHit;
                        }
                    }
                    int group = body.PackGroup;
                    if (group >= 0 && group < _pullPackHitMarks.Length)
                    {
                        if (_pullPackHitMarks[group] != packHitStamp)
                        {
                            _pullPackHitMarks[group] = packHitStamp;
                            _pullPackMovement[group] = 0;
                            _pullPackClearMembers[group] = 0;
                            plan.PackHits++;
                        }

                        _pullPackMovement[group] += movementValue;
                        plan.PackMovementValue = Math.Max(plan.PackMovementValue, _pullPackMovement[group]);
                        if (physicalHit && body.Travel == PullTravel.Clear)
                        {
                            int clearMembers = ++_pullPackClearMembers[group];
                            if (body.AlivePackLeaders >= 2 && clearMembers == body.AlivePackLeaders)
                                plan.CompletePack = Math.Max(plan.CompletePack, clearMembers);
                        }
                    }
                }
                else if (body.Tier == 2)
                    plan.MinionHits++;
                else if (body.Tier == 1)
                    plan.HighTrashHits++;
                else
                    plan.TrashHits++;

                bodiesHit++;
                float markerScore = (body.Tier * 1000f) + (body.Progression * 100f) + projection;
                if (markerScore > markerPriority)
                {
                    markerPriority = markerScore;
                    plan.Marker = body.Monster;
                }
            }

            if (requireLeader && leaderAnchor == null)
            {
                plan.Marker = null;
                return plan;
            }
            if (leaderAnchor != null)
                plan.Marker = leaderAnchor;
            if (!requireLeader && plan.BodyHits <= 0)
                return plan;

            plan.AimDistance = ClampFloat(
                farthestProjection + 4f,
                PullPlanMinimumAimYards,
                PullPlanMaximumAimYards);
            // A grazing hit or a body stuck behind a prop must not extend the selected lane.
            float usefulReach = Math.Max(leaderContact, usefulContact);
            plan.SafetyDistance = scoreTravel && usefulReach > 0f ? usefulReach : farthestContact;
            return plan;
        }

        private void ProbePullTravel(List<PullBody> bodies, IWorldCoordinate origin)
        {
            long deadline = System.Diagnostics.Stopwatch.GetTimestamp()
                + System.Diagnostics.Stopwatch.Frequency * PullMovementProbeBudgetMs / 1000;
            int probes = 0;
            // Reuse the same movement estimate for all angles in this cast.
            for (int tier = 3; tier >= 0; tier--)
            {
                for (int i = 0; i < bodies.Count; i++)
                {
                    var body = bodies[i];
                    if (body.Tier != tier) continue;
                    if (probes >= PullMovementProbeLimit || System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                        return;
                    body.Travel = GetPullTravel(body, origin);
                    bodies[i] = body;
                    probes++;
                }
            }
        }

        private PullTravel GetPullTravel(PullBody body, IWorldCoordinate origin)
        {
            var center = body.Monster.FloorCoordinate;
            if (center == null || body.Distance <= 1.5f) return PullTravel.Unknown;

            float radius = ClampFloat(body.Radius + 0.20f, 0.6f, 3f);
            float inset = Math.Min(radius / body.Distance, 0.30f);
            var nearPlayer = Hud.Window.CreateWorldCoordinate(origin.X + body.RelX * inset,
                origin.Y + body.RelY * inset, origin.Z);
            string path = MapPullCorridorState(nearPlayer, center, radius);
            if (path == "ClearCandidate") return PullTravel.Clear;
            if (path != "BlockedCandidate") return PullTravel.Unknown;
            if (body.Tier != 3) return PullTravel.Blocked;

            // A leader may leave the wall now even though the full line to the player is pinched.
            float retreat = Math.Min(7f / body.Distance, 0.40f);
            var exit = Hud.Window.CreateWorldCoordinate(center.X - body.RelX * retreat,
                center.Y - body.RelY * retreat, center.Z);
            if (MapPullCorridorState(center, exit, 0.15f) == "ClearCandidate"
                && MapPullCorridorState(exit, exit, radius) == "ClearCandidate")
                return PullTravel.Peel;
            return PullTravel.Blocked;
        }

        private static int PullMovementValue(PullTravel travel)
        {
            switch (travel)
            {
                case PullTravel.Clear: return 4;
                case PullTravel.Unknown: return 2;
                case PullTravel.Peel: return 1;
                default: return 0;
            }
        }

        private bool TryCenterPullLane(ref PullPlan best, List<PullBody> bodies, IWorldCoordinate origin,
            float manualAngle, float maximumAngle, float reach, bool hasLeader, int minimumTrashBodies)
        {
            PullPlan original = best;
            int originalRoom = MeasurePullLane(original, origin);
            if (originalRoom < 0 || originalRoom == 3)
                return false;

            int bestRoom = originalRoom;
            foreach (float degrees in PullLaneOffsetDegrees)
            {
                float angle = original.Angle + degrees * (float)(Math.PI / 180.0);
                if (Math.Abs(NormalizeAngle(angle - manualAngle)) > maximumAngle)
                    continue;

                var candidate = EvaluatePullPlanGeometry(bodies, angle, manualAngle, reach, hasLeader, scoreTravel: true);
                if (!HasMinimumPullHits(candidate, hasLeader, minimumTrashBodies)
                    || !CanCenterPullLane(candidate, original, hasLeader))
                    continue;

                int room = MeasurePullLane(candidate, origin);
                if (room < bestRoom || room <= originalRoom)
                    continue;

                FinalizePullPlanSafety(ref candidate, origin, reach);
                if (!candidate.Valid || (room == bestRoom && !IsBetterPullPlan(candidate, best, hasLeader))
                    || !TryProjectSpearRayOnScreen(origin, candidate.Angle, candidate.AimDistance, out _, out _))
                    continue;

                best = candidate;
                bestRoom = room;
            }

            if (bestRoom == originalRoom)
                return false;

            TracePull("LANE_CENTER", "target=" + best.Marker.AcdId + ";room=" + originalRoom + "->" + bestRoom
                + ";radius=" + best.LargestHitRadius.ToString("0.00")
                + ";shiftDegrees=" + (NormalizeAngle(best.Angle - original.Angle) * 180 / Math.PI).ToString("0.00"));
            return true;
        }

        private static bool CanCenterPullLane(PullPlan candidate, PullPlan original, bool hasLeader)
        {
            if (hasLeader && (!ReferenceEquals(candidate.Marker, original.Marker)
                || candidate.LeaderOnScreen != original.LeaderOnScreen
                || candidate.LeaderFresh != original.LeaderFresh
                || candidate.CompletePack < original.CompletePack
                || candidate.LeaderMovementValue < original.LeaderMovementValue))
                return false;

            // The wider lane may give up a few edge hits. Keep the main pull and its density.
            return candidate.PullDensity + Math.Max(3, original.PullDensity / 5) >= original.PullDensity
                && (original.PullDensity > 0 || candidate.BodyHits + 1 >= original.BodyHits);
        }

        private int MeasurePullLane(PullPlan plan, IWorldCoordinate origin)
        {
            float dx = (float)Math.Cos(plan.Angle), dy = (float)Math.Sin(plan.Angle);
            float radius = ClampFloat(Math.Max(MapPullClearance + 0.6f, plan.LargestHitRadius + 0.25f), 0.6f, 3f);
            // Measure the usable middle of the lane, clear of the player's own wall-side position.
            float start = Math.Min(radius, plan.SafetyDistance * 0.25f);
            var laneStart = Hud.Window.CreateWorldCoordinate(origin.X + dx * start, origin.Y + dy * start, origin.Z);
            var laneEnd = Hud.Window.CreateWorldCoordinate(origin.X + dx * plan.SafetyDistance,
                origin.Y + dy * plan.SafetyDistance, origin.Z);
            string lane = MapPullCorridorState(laneStart, laneEnd, radius);
            if (lane != "ClearCandidate" && lane != "BlockedCandidate")
                return -1;

            var center = plan.Marker?.FloorCoordinate;
            if (center == null)
                return -1;

            // A wall-side monster needs room in the direction it will move once hit.
            // Allow its first few yards to leave the wall, then check the body-width corridor.
            float exitDistance = Math.Min(4f, origin.XYDistanceTo(center) * 0.3f);
            var exit = Hud.Window.CreateWorldCoordinate(center.X - dx * exitDistance,
                center.Y - dy * exitDistance, center.Z);
            var afterExit = Hud.Window.CreateWorldCoordinate(center.X - dx * (exitDistance + radius),
                center.Y - dy * (exitDistance + radius), center.Z);
            string departure = MapPullCorridorState(exit, afterExit, radius);
            if (departure == "ClearCandidate"
                && MapPullCorridorState(center, exit, 0f) == "BlockedCandidate")
                departure = "BlockedCandidate";

            return ScorePullLane(lane, departure);
        }

        private static int ScorePullLane(string lane, string departure)
        {
            if (lane != "ClearCandidate" && lane != "BlockedCandidate")
                return -1;
            return (lane == "ClearCandidate" ? 2 : 0) + (departure == "ClearCandidate" ? 1 : 0);
        }

        private static bool HasMinimumPullHits(PullPlan plan, bool requireLeader, int minimumTrashBodies)
        {
            return requireLeader ? plan.LeaderDistance > 0f : plan.BodyHits >= minimumTrashBodies;
        }

        private void FinalizePullPlanSafety(ref PullPlan plan, IWorldCoordinate mePos, float maximumReach)
        {
            if (mePos == null)
                return;

            if (!UseGeometrySafety)
            {
                plan.Safety = 0f;
                plan.Valid = true;
                return;
            }

            float directionX = (float)Math.Cos(plan.Angle);
            float directionY = (float)Math.Sin(plan.Angle);
            float safetyDistance = Math.Min(maximumReach, Math.Max(0f, plan.SafetyDistance));
            IWorldCoordinate aimWorld = Hud.Window.CreateWorldCoordinate(
                mePos.X + (directionX * safetyDistance),
                mePos.Y + (directionY * safetyDistance),
                mePos.Z);
            if (aimWorld == null)
                return;

            plan.Safety = Math.Max(0f, ComputeLineSafetyPenalty(mePos, aimWorld));
            if (plan.Safety >= SimplePathRejectThreshold)
                return;

            plan.Valid = true;
        }

        private static bool IsPullPlanGeometryCompetitive(PullPlan candidate, PullPlan current, bool leadersPresent)
        {
            return !current.Valid || ComparePullPlanGeometry(candidate, current, leadersPresent) >= 0;
        }

        private static int ComparePullPlanGeometry(PullPlan candidate, PullPlan current, bool leadersPresent)
        {
            int comparison;
            if (leadersPresent)
            {
                comparison = candidate.LeaderOnScreen.CompareTo(current.LeaderOnScreen);
                if (comparison != 0) return comparison;
                comparison = candidate.LeaderFresh.CompareTo(current.LeaderFresh);
                if (comparison != 0) return comparison;
                // Prefer the player's lane while allowing density to decide between nearby rays.
                const float aimBand = (float)(10.0 * Math.PI / 180.0);
                comparison = ((int)(current.ManualDeviation / aimBand))
                    .CompareTo((int)(candidate.ManualDeviation / aimBand));
                if (comparison != 0) return comparison;
                comparison = candidate.CompletePack.CompareTo(current.CompletePack);
                if (comparison != 0) return comparison;
                comparison = candidate.PackMovementValue.CompareTo(current.PackMovementValue);
                if (comparison != 0) return comparison;
                comparison = candidate.LeaderMovementValue.CompareTo(current.LeaderMovementValue);
                if (comparison != 0) return comparison;
                comparison = candidate.FreshLeaderHits.CompareTo(current.FreshLeaderHits);
                if (comparison != 0) return comparison;
                if (candidate.FreshLeaderHits > 0)
                {
                    int candidateProtected = candidate.LeaderHits - candidate.FreshLeaderHits;
                    int currentProtected = current.LeaderHits - current.FreshLeaderHits;
                    comparison = currentProtected.CompareTo(candidateProtected);
                    if (comparison != 0) return comparison;
                }
                comparison = candidate.PullDensity.CompareTo(current.PullDensity);
                if (comparison != 0) return comparison;
                comparison = candidate.PackHits.CompareTo(current.PackHits);
                if (comparison != 0) return comparison;
                comparison = candidate.LeaderHits.CompareTo(current.LeaderHits);
                if (comparison != 0) return comparison;
                comparison = candidate.BodiesAheadOfLeader.CompareTo(current.BodiesAheadOfLeader);
                if (comparison != 0) return comparison;
                comparison = candidate.MinionHits.CompareTo(current.MinionHits);
                if (comparison != 0) return comparison;
                comparison = candidate.HighTrashHits.CompareTo(current.HighTrashHits);
                if (comparison != 0) return comparison;
                comparison = candidate.TrashHits.CompareTo(current.TrashHits);
                if (comparison != 0) return comparison;
            }
            else
            {
                comparison = candidate.PullDensity.CompareTo(current.PullDensity);
                if (comparison != 0) return comparison;
                comparison = candidate.WeightedDensity.CompareTo(current.WeightedDensity);
                if (comparison != 0) return comparison;
                comparison = candidate.BodyHits.CompareTo(current.BodyHits);
                if (comparison != 0) return comparison;
            }

            if (Math.Abs(candidate.Progression - current.Progression) > 0.001f)
                return candidate.Progression.CompareTo(current.Progression);
            return 0;
        }

        private void EnsurePullPackHitCapacity(int required)
        {
            if (required <= _pullPackHitMarks.Length)
                return;

            int size = _pullPackHitMarks.Length;
            while (size < required)
                size *= 2;
            Array.Resize(ref _pullPackHitMarks, size);
            Array.Resize(ref _pullPackMovement, size);
            Array.Resize(ref _pullPackClearMembers, size);
        }

        private int NextPullPackHitStamp()
        {
            if (_pullPackHitStamp == int.MaxValue)
            {
                Array.Clear(_pullPackHitMarks, 0, _pullPackHitMarks.Length);
                _pullPackHitStamp = 1;
                return _pullPackHitStamp;
            }

            return ++_pullPackHitStamp;
        }

        private static bool IsBetterPullPlan(PullPlan candidate, PullPlan current, bool leadersPresent)
        {
            if (!candidate.Valid) return false;
            if (!current.Valid) return true;

            int comparison = ComparePullPlanGeometry(candidate, current, leadersPresent);
            if (comparison != 0) return comparison > 0;
            if (Math.Abs(candidate.Safety - current.Safety) > 0.01f)
                return candidate.Safety < current.Safety;
            if (leadersPresent && candidate.LeaderCoreOffset != current.LeaderCoreOffset)
                return candidate.LeaderCoreOffset < current.LeaderCoreOffset;
            return candidate.ManualDeviation < current.ManualDeviation;
        }

        private static float NormalizeAngle(float angle)
        {
            while (angle > Math.PI) angle -= (float)(Math.PI * 2.0);
            while (angle < -Math.PI) angle += (float)(Math.PI * 2.0);
            return angle;
        }

        private LocalAimResult TryLocalAim(
            IWorldCoordinate mePos,
            IWorldCoordinate cursorWorld,
            bool useCone,
            float vx,
            float vy,
            float cosTh,
            float radius,
            float baseCursorX,
            float baseCursorY,
            bool deferLowerTiersToForward,
            out float aimX,
            out float aimY,
            out IWorldCoordinate markerWorld,
            out bool failed)
        {
            aimX = baseCursorX;
            aimY = baseCursorY;
            markerWorld = cursorWorld;
            failed = false;

            var leaders = new List<IMonster>(16);
            var minions = new List<IMonster>(24);
            var highTrash = new List<IMonster>(24);
            var trash = new List<IMonster>(48);

            IMonster nearestEliteAny = null;
            float nearestEliteDist = float.MaxValue;
            bool nearestEliteHardInvalid = false;

            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (m == null || !m.IsAlive || !m.IsOnScreen) continue;
                if (!IsWithinWindow(m.ScreenCoordinate?.X ?? -999f, m.ScreenCoordinate?.Y ?? -999f)) continue;

                float distToMe = m.FloorCoordinate.XYDistanceTo(mePos);
                if (MinPlayerDistanceYards > 0 && distToMe < MinPlayerDistanceYards) continue;
                if (MaxPlayerDistanceYards > 0 && distToMe > MaxPlayerDistanceYards) continue;

                float dCursor = m.FloorCoordinate.XYDistanceTo(cursorWorld);
                if (dCursor > radius) continue;

                if (useCone)
                {
                    float tx = m.FloorCoordinate.X - mePos.X;
                    float ty = m.FloorCoordinate.Y - mePos.Y;
                    float tlen = (float)Math.Sqrt(tx * tx + ty * ty);
                    if (tlen > 0.1f)
                    {
                        tx /= tlen;
                        ty /= tlen;
                        float dot = tx * vx + ty * vy;
                        if (dot < cosTh) continue;
                    }
                }

                if (MapPullTargetBlocked(m)) continue;

                if (m.IsElite)
                {
                    if (IsEliteMinion(m))
                    {
                        if (IsPullableTrashAllowed(m))
                            minions.Add(m);
                        continue;
                    }

                    if (dCursor < nearestEliteDist)
                    {
                        nearestEliteDist = dCursor;
                        nearestEliteAny = m;
                        nearestEliteHardInvalid = IsEliteHardInvalidForPull(m);
                    }

                    if (IsEliteBlocked(m) || !IsEliteAllowed(m))
                        continue;

                    if (IsLeaderElite(m))
                        leaders.Add(m);
                }
                else
                {
                    if (!IsPullableTrashAllowed(m))
                        continue;

                    if (IsHighValueTrash(m))
                        highTrash.Add(m);
                    else
                        trash.Add(m);
                }
            }

            if (nearestEliteAny != null && nearestEliteHardInvalid)
                failed = true;

            leaders = leaders.OrderBy(e => e.FloorCoordinate.XYDistanceTo(cursorWorld)).Take(MaxCandidates).ToList();
            minions = minions.OrderBy(e => e.FloorCoordinate.XYDistanceTo(cursorWorld)).Take(MaxCandidates).ToList();
            highTrash = highTrash.OrderByDescending(GetHighValueTrashScore).ThenBy(t => t.FloorCoordinate.XYDistanceTo(cursorWorld)).Take(MaxCandidates).ToList();
            trash = trash.OrderByDescending(GetTrashDensityScore).ThenBy(t => t.FloorCoordinate.XYDistanceTo(cursorWorld)).Take(MaxCandidates).ToList();

            bool aimingPastStack = cursorWorld.XYDistanceTo(mePos) > StackedLeaderSuppressYards + 3f;
            if (aimingPastStack && leaders.Count > 0)
            {
                var unstacked = leaders.Where(e => !IsStackedLeaderElite(e, mePos)).ToList();
                leaders = unstacked.Count > 0 ? unstacked : new List<IMonster>(0);
            }

            // Rare minions only refine a pull that still contains a valid leader.
            // They must not steal far-trash pulls after the leader stack is already grouped.
            if (leaders.Count == 0)
                minions.Clear();

            uint primaryLeaderId;

            if (leaders.Count > 0)
            {
                if (ComputeLocalOverlapAimPoint(leaders, minions, highTrash, trash, true, false, mePos, baseCursorX, baseCursorY,
                    out aimX, out aimY, out primaryLeaderId))
                {
                    if (primaryLeaderId != 0)
                    {
                        for (int i = 0; i < leaders.Count; i++)
                            if (leaders[i].AcdId == primaryLeaderId)
                            {
                                markerWorld = leaders[i].FloorCoordinate;
                                return LocalAimResult.Chosen;
                            }
                    }

                    markerWorld = leaders[0].FloorCoordinate;
                    return LocalAimResult.Chosen;
                }
            }

            if (deferLowerTiersToForward && HasAnyForwardEliteCandidate(mePos, cursorWorld, useCone, vx, vy))
                return LocalAimResult.ForwardPreferred;

            if (EnableLinearTrashDensityPull && (highTrash.Count > 0 || trash.Count > 0))
            {
                if (TryLinearTrashDensityAim(mePos, cursorWorld, useCone, vx, vy, cosTh, highTrash, trash, baseCursorX, baseCursorY,
                    out aimX, out aimY, out markerWorld))
                {
                    return LocalAimResult.Chosen;
                }
            }

            if (highTrash.Count > 0)
            {
                if (ComputeLocalOverlapAimPoint(leaders, minions, highTrash, trash, false, true, mePos, baseCursorX, baseCursorY,
                    out aimX, out aimY, out primaryLeaderId))
                {
                    markerWorld = highTrash.OrderByDescending(GetHighValueTrashScore).ThenBy(t => t.FloorCoordinate.XYDistanceTo(cursorWorld)).First().FloorCoordinate;
                    return LocalAimResult.Chosen;
                }
            }

            if (trash.Count > 0)
            {
                if (ComputeLocalOverlapAimPoint(leaders, minions, highTrash, trash, false, false, mePos, baseCursorX, baseCursorY,
                    out aimX, out aimY, out primaryLeaderId))
                {
                    markerWorld = trash.OrderByDescending(GetTrashDensityScore).ThenBy(t => t.FloorCoordinate.XYDistanceTo(cursorWorld)).First().FloorCoordinate;
                    return LocalAimResult.Chosen;
                }
            }

            if (nearestEliteAny != null && nearestEliteHardInvalid)
            {
                bool hasNearbyAlternative = HasNearbyValidEliteAlternative(nearestEliteAny, leaders, minions, NearbyAlternativeRadiusPx);
                if (!hasNearbyAlternative)
                {
                    aimX = baseCursorX;
                    aimY = baseCursorY;
                    markerWorld = nearestEliteAny.FloorCoordinate;
                    failed = true;
                    return LocalAimResult.Chosen;
                }
            }

            return LocalAimResult.None;
        }

        // =========================
        // ELITE COURSE CORRECTION
        // =========================

        private void UpdateEliteCourseCorrectionCache(int tick)
        {
            try
            {
                if (!EnableEliteCourseCorrection || Hud?.Game?.Me == null)
                {
                    ClearEliteCourseCorrectionCache();
                    return;
                }

                float cursorX = Hud.Window.CursorX;
                float cursorY = Hud.Window.CursorY;
                float aimX;
                float aimY;
                IWorldCoordinate markerWorld;
                uint targetAcdId;

                var mePos = Hud.Game.Me.FloorCoordinate;
                if (TryComputeEliteCourseCorrection(mePos, cursorX, cursorY, out aimX, out aimY, out markerWorld, out targetAcdId) &&
                    IsEliteCourseCorrectionValidForCurrentIntent(mePos, cursorX, cursorY, aimX, aimY, targetAcdId))
                {
                    _courseCorrectCacheValid = true;
                    _courseCorrectCacheTick = tick;
                    _courseCorrectCacheCursorX = cursorX;
                    _courseCorrectCacheCursorY = cursorY;
                    _courseCorrectCacheAimX = aimX;
                    _courseCorrectCacheAimY = aimY;
                    _courseCorrectCacheMarkerWorld = markerWorld;
                    _courseCorrectCacheTargetAcdId = targetAcdId;
                }
                else
                {
                    ClearEliteCourseCorrectionCache();
                }
            }
            catch
            {
                ClearEliteCourseCorrectionCache();
            }
        }

        private void ClearEliteCourseCorrectionCache()
        {
            _courseCorrectCacheValid = false;
            _courseCorrectCacheTick = 0;
            _courseCorrectCacheCursorX = 0f;
            _courseCorrectCacheCursorY = 0f;
            _courseCorrectCacheAimX = 0f;
            _courseCorrectCacheAimY = 0f;
            _courseCorrectCacheMarkerWorld = null;
            _courseCorrectCacheTargetAcdId = 0;
        }

        private bool TryApplyEliteCourseCorrection(
            IWorldCoordinate mePos,
            float cursorX,
            float cursorY,
            int tick,
            ref float aimX,
            ref float aimY,
            ref IWorldCoordinate markerWorld,
            ref bool failed,
            out uint targetAcdId)
        {
            targetAcdId = 0;

            try
            {
                if (!EnableEliteCourseCorrection)
                    return false;

                float originalAimX = aimX;
                float originalAimY = aimY;
                float cachedAimX;
                float cachedAimY;
                IWorldCoordinate cachedMarkerWorld;
                uint cachedTargetAcdId;
                if (TryGetCachedEliteCourseCorrection(tick, cursorX, cursorY, out cachedAimX, out cachedAimY, out cachedMarkerWorld, out cachedTargetAcdId))
                {
                    if (IsEliteCourseCorrectionValidForCurrentIntent(mePos, cursorX, cursorY, cachedAimX, cachedAimY, cachedTargetAcdId) &&
                        DoesCourseCorrectionPreserveLeaderHits(mePos, cursorX, cursorY, originalAimX, originalAimY, cachedAimX, cachedAimY))
                    {
                        aimX = cachedAimX;
                        aimY = cachedAimY;
                        markerWorld = cachedMarkerWorld ?? markerWorld;
                        failed = false;
                        targetAcdId = cachedTargetAcdId;
                        return true;
                    }

                    ClearEliteCourseCorrectionCache();
                }

                if (TryComputeEliteCourseCorrection(mePos, cursorX, cursorY, out cachedAimX, out cachedAimY, out cachedMarkerWorld, out cachedTargetAcdId) &&
                    IsEliteCourseCorrectionValidForCurrentIntent(mePos, cursorX, cursorY, cachedAimX, cachedAimY, cachedTargetAcdId) &&
                    DoesCourseCorrectionPreserveLeaderHits(mePos, cursorX, cursorY, originalAimX, originalAimY, cachedAimX, cachedAimY))
                {
                    aimX = cachedAimX;
                    aimY = cachedAimY;
                    markerWorld = cachedMarkerWorld ?? markerWorld;
                    failed = false;
                    targetAcdId = cachedTargetAcdId;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private bool TryGetCachedEliteCourseCorrection(
            int tick,
            float cursorX,
            float cursorY,
            out float aimX,
            out float aimY,
            out IWorldCoordinate markerWorld,
            out uint targetAcdId)
        {
            aimX = cursorX;
            aimY = cursorY;
            markerWorld = null;
            targetAcdId = 0;

            try
            {
                if (!_courseCorrectCacheValid || _courseCorrectCacheTargetAcdId == 0)
                    return false;

                int maxTicks = ClampInt(EliteCourseCorrectCacheMaxTicks, 0, 10);
                if (maxTicks <= 0 || tick - _courseCorrectCacheTick > maxTicks)
                    return false;

                float maxCursor = EliteCourseCorrectCacheCursorMaxPx;
                if (maxCursor < 0f) maxCursor = 0f;
                if (maxCursor > 80f) maxCursor = 80f;

                if (Dist(cursorX, cursorY, _courseCorrectCacheCursorX, _courseCorrectCacheCursorY) > maxCursor)
                    return false;

                aimX = _courseCorrectCacheAimX;
                aimY = _courseCorrectCacheAimY;
                markerWorld = _courseCorrectCacheMarkerWorld;
                targetAcdId = _courseCorrectCacheTargetAcdId;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool IsEliteCourseCorrectionValidForCurrentIntent(
            IWorldCoordinate mePos,
            float cursorX,
            float cursorY,
            float aimX,
            float aimY,
            uint targetAcdId)
        {
            if (mePos == null || targetAcdId == 0)
                return false;

            var target = FindAliveMonsterByAcdId(targetAcdId);
            if (target == null || target.FloorCoordinate == null || !IsLeaderElite(target) || IsEliteBlocked(target) || !IsEliteAllowed(target))
                return false;

            var cursorWorld = GetScreenWorld(cursorX, cursorY);
            var aimWorld = GetScreenWorld(aimX, aimY);
            if (cursorWorld == null || aimWorld == null)
                return false;

            float intendedDistance = cursorWorld.XYDistanceTo(mePos);
            if (intendedDistance > StackedLeaderSuppressYards + 3f && IsStackedElitePullTarget(target, mePos))
                return false;

            if (!IsWithinMaxSnapAngle(mePos, cursorWorld, target.FloorCoordinate, MaxSnapAngleDegrees))
                return false;

            if (!IsWithinMaxSnapAngle(mePos, cursorWorld, aimWorld, MaxSnapAngleDegrees))
                return false;

            return IsMonsterSecurelyOnAimRay(mePos, aimWorld, target);
        }

        private bool DoesCourseCorrectionPreserveLeaderHits(
            IWorldCoordinate mePos,
            float cursorX,
            float cursorY,
            float currentAimX,
            float currentAimY,
            float candidateAimX,
            float candidateAimY)
        {
            var candidateWorld = GetScreenWorld(candidateAimX, candidateAimY);
            if (mePos == null || candidateWorld == null)
                return false;

            var currentWorld = GetScreenWorld(currentAimX, currentAimY);
            var cursorWorld = GetScreenWorld(cursorX, cursorY);
            bool aimingPastStack = cursorWorld != null &&
                cursorWorld.XYDistanceTo(mePos) > StackedLeaderSuppressYards + 3f;

            int currentLeaderHits = 0;
            int candidateLeaderHits = 0;

            foreach (var leader in BuildEliteLeaderListForCourseCorrection())
            {
                if (aimingPastStack && IsStackedLeaderElite(leader, mePos))
                    continue;

                if (currentWorld != null && IsMonsterOnAimRay(mePos, currentWorld, leader, SimpleLineCountLaneWidthYards))
                    currentLeaderHits++;

                if (IsMonsterOnAimRay(mePos, candidateWorld, leader, SimpleLineCountLaneWidthYards))
                    candidateLeaderHits++;
            }

            return candidateLeaderHits > 0 &&
                (currentLeaderHits <= 0 || candidateLeaderHits >= currentLeaderHits);
        }

        private IMonster FindAliveMonsterByAcdId(uint acdId)
        {
            if (acdId == 0 || Hud?.Game?.AliveMonsters == null)
                return null;

            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (m == null || !m.IsAlive)
                    continue;

                if ((uint)m.AcdId == acdId)
                    return m;
            }

            return null;
        }

        private bool TryComputeEliteCourseCorrection(
            IWorldCoordinate mePos,
            float cursorX,
            float cursorY,
            out float aimX,
            out float aimY,
            out IWorldCoordinate markerWorld,
            out uint targetAcdId)
        {
            aimX = cursorX;
            aimY = cursorY;
            markerWorld = null;
            targetAcdId = 0;

            try
            {
                if (!EnableEliteCourseCorrection || mePos == null || Hud?.Game?.AliveMonsters == null)
                    return false;

                var cursorWorld = GetScreenWorld(cursorX, cursorY);
                if (cursorWorld == null)
                    return false;

                float vx = cursorWorld.X - mePos.X;
                float vy = cursorWorld.Y - mePos.Y;
                float vlen = (float)Math.Sqrt(vx * vx + vy * vy);
                if (vlen <= 0.1f)
                    return false;
                vx /= vlen;
                vy /= vlen;

                float normalReach = ForwardEliteScanMaxYards;
                if (MaxPlayerDistanceYards > 0)
                    normalReach = Math.Min(normalReach, MaxPlayerDistanceYards);
                if (normalReach <= 0f)
                    normalReach = 90f;

                float committedReach = Math.Max(normalReach, ForwardEliteCommittedMaxYards);
                if (MaxPlayerDistanceYards > 0)
                    committedReach = Math.Min(committedReach, MaxPlayerDistanceYards);

                float maxAngle = EliteCourseCorrectMaxAngleDegrees;
                if (maxAngle < 5f) maxAngle = 5f;
                if (maxAngle > 75f) maxAngle = 75f;
                float angleCos = (float)Math.Cos(maxAngle * Math.PI / 180.0);

                float screenRadius = EliteCourseCorrectScreenRadiusPx;
                if (screenRadius < 0f) screenRadius = 0f;
                if (screenRadius > 420f) screenRadius = 420f;

                float worldRadius = EliteCourseCorrectWorldRadiusYards;
                if (worldRadius < 0f) worldRadius = 0f;
                if (worldRadius > 55f) worldRadius = 55f;

                float laneWidth = EliteCourseCorrectLaneHalfWidthYards;
                if (laneWidth < 0f) laneWidth = 0f;
                if (laneWidth > 32f) laneWidth = 32f;

                var validElitesForLineScore = BuildEliteListForCourseCorrection();
                var validLeaderElitesForLineScore = BuildEliteLeaderListForCourseCorrection();

                EliteCourseCandidate bestCommitted = new EliteCourseCandidate { Score = float.MaxValue };
                EliteCourseCandidate bestReliable = new EliteCourseCandidate { Score = float.MaxValue };
                EliteCourseCandidate bestQuestionable = new EliteCourseCandidate { Score = float.MaxValue };

                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || !m.IsElite || m.FloorCoordinate == null) continue;
                    if (!IsLeaderElite(m)) continue;
                    if (IsEliteBlocked(m) || !IsEliteAllowed(m)) continue;
                    if (cursorWorld.XYDistanceTo(mePos) > StackedLeaderSuppressYards + 3f && IsStackedLeaderElite(m, mePos)) continue;

                    float relX = m.FloorCoordinate.X - mePos.X;
                    float relY = m.FloorCoordinate.Y - mePos.Y;
                    float distToMe = (float)Math.Sqrt(relX * relX + relY * relY);
                    if (distToMe <= 0.1f) continue;
                    if (MinPlayerDistanceYards > 0 && distToMe < MinPlayerDistanceYards) continue;

                    float sx;
                    float sy;
                    if (!TryGetScreen(m, out sx, out sy)) continue;
                    float screenDistToCursor = Dist(sx, sy, cursorX, cursorY);
                    bool visibleInWindow = IsWithinWindow(sx, sy);
                    float committedScreenRadius = distToMe >= CommittedEliteFarStartYards
                        ? CommittedEliteFarScreenRadiusPx
                        : CommittedEliteScreenRadiusPx;
                    if (committedScreenRadius < 60f) committedScreenRadius = 60f;
                    if (committedScreenRadius > 460f) committedScreenRadius = 460f;

                    bool screenCommitted = EnableCommittedVisibleEliteSnap && screenDistToCursor <= committedScreenRadius;
                    if (distToMe > normalReach && (!screenCommitted || distToMe > committedReach)) continue;

                    float proj = relX * vx + relY * vy;
                    if (proj <= 0.1f) continue;

                    float dot = proj / Math.Max(0.001f, distToMe);
                    bool normalAngleOk = dot >= angleCos;
                    bool generallyForward = dot >= 0.18f;
                    if (!normalAngleOk && (!screenCommitted || !generallyForward)) continue;

                    float lateral = Math.Abs(relX * vy - relY * vx);
                    float effectiveLateral = Math.Max(0f, lateral - GetMonsterRadiusBottom(m));
                    float worldDistToCursor = m.FloorCoordinate.XYDistanceTo(cursorWorld);

                    bool screenNear = screenRadius > 0f && screenDistToCursor <= screenRadius && (visibleInWindow || screenCommitted);
                    bool worldNear = worldRadius > 0f && worldDistToCursor <= worldRadius;
                    bool laneNear = laneWidth > 0f && effectiveLateral <= laneWidth;
                    bool committed = screenCommitted || (worldDistToCursor <= CommittedEliteWorldRadiusYards && effectiveLateral <= CommittedEliteLaneYards && generallyForward);

                    if (!committed && !screenNear && !worldNear && !laneNear)
                        continue;

                    float safetyPenalty = Math.Max(0f, ComputeLineSafetyPenalty(mePos, m.FloorCoordinate));
                    float hardPenalty = Math.Max(0f, ComputeHardBlockerPenalty(mePos, m.FloorCoordinate));
                    if (hardPenalty >= SimplePathRejectThreshold)
                        continue;
                    if (!committed && safetyPenalty >= SimplePathRejectThreshold)
                        continue;
                    if (committed && safetyPenalty >= SimplePathRejectThreshold + CommittedEliteSoftSafetyGrace)
                        continue;

                    int lineHits = CountSimpleLineHits(IsLeaderElite(m) ? validLeaderElitesForLineScore : validElitesForLineScore, mePos, m, SimpleLineCountLaneWidthYards);
                    bool reliableVisible = visibleInWindow && distToMe <= PreferredVisibleEliteMaxYards;
                    bool questionable = !reliableVisible && (distToMe > PreferredVisibleEliteMaxYards || !visibleInWindow);

                    float score = (effectiveLateral * 8.0f)
                                + (worldDistToCursor * 2.4f)
                                + (screenDistToCursor * 0.018f)
                                + (safetyPenalty * 4.0f)
                                + (hardPenalty * 8.0f)
                                - (lineHits * 42.0f);

                    if (IsLeaderElite(m)) score -= 65f;
                    else score -= 24f;
                    if (committed) score -= 260f;
                    if (screenNear) score -= 45f;
                    if (worldNear) score -= 28f;
                    if (laneNear) score -= 18f;
                    if (reliableVisible) score -= 55f;
                    if (questionable && !committed) score += 145f;
                    if (distToMe < SimpleNearPlayerPenaltyYards && !committed)
                        score += 180f + ((SimpleNearPlayerPenaltyYards - distToMe) * 12f);

                    EliteCourseCandidate candidate = new EliteCourseCandidate
                    {
                        Monster = m,
                        Score = score,
                        ScreenX = sx,
                        ScreenY = sy,
                        MarkerWorld = m.FloorCoordinate,
                        TargetAcdId = (uint)m.AcdId,
                    };

                    if (committed)
                    {
                        if (candidate.Score < bestCommitted.Score)
                            bestCommitted = candidate;
                    }
                    else if (reliableVisible)
                    {
                        if (candidate.Score < bestReliable.Score)
                            bestReliable = candidate;
                    }
                    else
                    {
                        if (candidate.Score < bestQuestionable.Score)
                            bestQuestionable = candidate;
                    }
                }

                EliteCourseCandidate best = bestCommitted.Monster != null
                    ? bestCommitted
                    : (bestReliable.Monster != null ? bestReliable : bestQuestionable);

                if (best.Monster == null)
                    return false;

                aimX = best.ScreenX;
                aimY = best.ScreenY;
                if (!TryFitSpearAimToWindow(mePos, ref aimX, ref aimY, best.MarkerWorld))
                    return false;
                TryRefineCourseCorrectionToPack(mePos, cursorWorld, best.Monster, cursorX, cursorY, ref aimX, ref aimY);
                markerWorld = best.MarkerWorld;
                targetAcdId = best.TargetAcdId;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryRefineCourseCorrectionToPack(
            IWorldCoordinate mePos,
            IWorldCoordinate cursorWorld,
            IMonster requiredLeader,
            float cursorX,
            float cursorY,
            ref float aimX,
            ref float aimY)
        {
            try
            {
                if (mePos == null || cursorWorld == null || requiredLeader == null || !IsLeaderElite(requiredLeader))
                    return false;

                float targetX;
                float targetY;
                if (!TryGetScreen(requiredLeader, out targetX, out targetY) || !IsWithinWindow(targetX, targetY))
                    return false;

                var baselineWorld = GetScreenWorld(aimX, aimY);
                if (baselineWorld == null || !IsMonsterSecurelyOnAimRay(mePos, baselineWorld, requiredLeader))
                    return false;

                var leaders = new List<IMonster>(8);
                var minions = new List<IMonster>(12);

                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || m.FloorCoordinate == null || !m.IsOnScreen) continue;
                    if (!IsWithinMaxSnapAngle(mePos, cursorWorld, m.FloorCoordinate, MaxSnapAngleDegrees)) continue;
                    if (m.FloorCoordinate.XYDistanceTo(requiredLeader.FloorCoordinate) > CoursePackRadiusYards) continue;

                    if (IsLeaderElite(m))
                    {
                        if (!IsEliteBlocked(m) && IsEliteAllowed(m))
                            leaders.Add(m);
                    }
                    else if (IsEliteMinion(m) && IsPullableTrashAllowed(m))
                    {
                        minions.Add(m);
                    }
                }

                if (!leaders.Any(m => (uint)m.AcdId == (uint)requiredLeader.AcdId))
                    leaders.Add(requiredLeader);

                leaders = leaders.OrderBy(m => m.FloorCoordinate.XYDistanceTo(requiredLeader.FloorCoordinate)).Take(MaxCandidates).ToList();
                minions = minions.OrderBy(m => m.FloorCoordinate.XYDistanceTo(requiredLeader.FloorCoordinate)).Take(MaxCandidates).ToList();

                int baselineLeaderHits;
                int baselineMinionHits;
                CountEliteAimRayHits(mePos, baselineWorld, leaders, minions, out baselineLeaderHits, out baselineMinionHits);
                int baselineEliteHits = baselineLeaderHits + baselineMinionHits;

                float candidateX;
                float candidateY;
                uint primaryLeaderId;
                if (!ComputeLocalOverlapAimPoint(
                    leaders, minions, new List<IMonster>(0), new List<IMonster>(0), true, false,
                    mePos, cursorX, cursorY, out candidateX, out candidateY, out primaryLeaderId))
                    return false;

                var candidateWorld = GetScreenWorld(candidateX, candidateY);
                if (candidateWorld == null || !IsMonsterSecurelyOnAimRay(mePos, candidateWorld, requiredLeader))
                    return false;

                int candidateLeaderHits;
                int candidateMinionHits;
                CountEliteAimRayHits(mePos, candidateWorld, leaders, minions, out candidateLeaderHits, out candidateMinionHits);
                int candidateEliteHits = candidateLeaderHits + candidateMinionHits;

                if (candidateLeaderHits < baselineLeaderHits)
                    return false;
                if (candidateLeaderHits == baselineLeaderHits && candidateEliteHits <= baselineEliteHits)
                    return false;

                float baselineSafety = Math.Max(0f, ComputeLineSafetyPenalty(mePos, baselineWorld));
                float candidateSafety = Math.Max(0f, ComputeLineSafetyPenalty(mePos, candidateWorld));
                if (candidateSafety >= SimplePathRejectThreshold || candidateSafety > baselineSafety + CoursePackSafetyGrace)
                    return false;

                if (candidateLeaderHits == baselineLeaderHits)
                {
                    float baselineAngle = GetAimAngleDegrees(mePos, cursorWorld, baselineWorld);
                    float candidateAngle = GetAimAngleDegrees(mePos, cursorWorld, candidateWorld);
                    if (candidateAngle > baselineAngle + CoursePackMinionAngleGrace)
                        return false;
                }

                aimX = candidateX;
                aimY = candidateY;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void CountEliteAimRayHits(
            IWorldCoordinate mePos,
            IWorldCoordinate aimWorld,
            List<IMonster> leaders,
            List<IMonster> minions,
            out int leaderHits,
            out int minionHits)
        {
            leaderHits = 0;
            minionHits = 0;

            if (leaders != null)
                foreach (var m in leaders)
                    if (IsMonsterOnAimRay(mePos, aimWorld, m, SimpleLineCountLaneWidthYards)) leaderHits++;

            if (minions != null)
                foreach (var m in minions)
                    if (IsMonsterOnAimRay(mePos, aimWorld, m, SimpleLineCountLaneWidthYards)) minionHits++;
        }

        private uint FindPrimaryLeaderOnAimRay(
            IWorldCoordinate mePos,
            IWorldCoordinate aimWorld,
            List<IMonster> leaders)
        {
            if (mePos == null || aimWorld == null || leaders == null || leaders.Count == 0)
                return 0;

            float dx = aimWorld.X - mePos.X;
            float dy = aimWorld.Y - mePos.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len <= 0.001f)
                return 0;

            float nx = dx / len;
            float ny = dy / len;
            uint bestId = 0;
            float bestLateral = float.MaxValue;
            float bestProjection = float.MaxValue;

            foreach (var m in leaders)
            {
                if (!IsMonsterOnAimRay(mePos, aimWorld, m, SimpleLineCountLaneWidthYards))
                    continue;

                float rx = m.FloorCoordinate.X - mePos.X;
                float ry = m.FloorCoordinate.Y - mePos.Y;
                float projection = rx * nx + ry * ny;
                float lateral = Math.Max(0f, Math.Abs(rx * ny - ry * nx) - GetMonsterRadiusBottom(m));

                if (lateral < bestLateral - 0.01f ||
                    (Math.Abs(lateral - bestLateral) <= 0.01f && projection < bestProjection))
                {
                    bestId = (uint)m.AcdId;
                    bestLateral = lateral;
                    bestProjection = projection;
                }
            }

            return bestId;
        }

        private bool IsMonsterOnAimRay(
            IWorldCoordinate mePos,
            IWorldCoordinate aimWorld,
            IMonster monster,
            float laneWidthYards)
        {
            if (mePos == null || aimWorld == null || monster == null || monster.FloorCoordinate == null || !monster.IsAlive)
                return false;

            float dx = aimWorld.X - mePos.X;
            float dy = aimWorld.Y - mePos.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len <= 0.001f)
                return false;

            float nx = dx / len;
            float ny = dy / len;
            float rx = monster.FloorCoordinate.X - mePos.X;
            float ry = monster.FloorCoordinate.Y - mePos.Y;
            float proj = rx * nx + ry * ny;
            float maxReach = Math.Max(ForwardEliteScanMaxYards, ForwardEliteCommittedMaxYards);
            if (MaxPlayerDistanceYards > 0f) maxReach = Math.Min(maxReach, MaxPlayerDistanceYards);
            if (proj < 1.0f || proj > maxReach + 8f)
                return false;

            float lateral = Math.Max(0f, Math.Abs(rx * ny - ry * nx) - GetMonsterRadiusBottom(monster));
            return lateral <= laneWidthYards + HitboxLineExtraYards;
        }

        private bool IsMonsterSecurelyOnAimRay(
            IWorldCoordinate mePos,
            IWorldCoordinate aimWorld,
            IMonster monster)
        {
            if (mePos == null || aimWorld == null || monster == null || monster.FloorCoordinate == null || !monster.IsAlive)
                return false;

            float dx = aimWorld.X - mePos.X;
            float dy = aimWorld.Y - mePos.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len <= 0.001f)
                return false;

            float nx = dx / len;
            float ny = dy / len;
            float rx = monster.FloorCoordinate.X - mePos.X;
            float ry = monster.FloorCoordinate.Y - mePos.Y;
            float proj = rx * nx + ry * ny;

            float maxReach = Math.Max(ForwardEliteScanMaxYards, ForwardEliteCommittedMaxYards);
            if (MaxPlayerDistanceYards > 0f)
                maxReach = Math.Min(maxReach, MaxPlayerDistanceYards);
            if (proj < 1.0f || proj > maxReach + 8f)
                return false;

            float rawLateral = Math.Abs(rx * ny - ry * nx);
            float secureRadius = Math.Max(
                CourseLeaderSecureExtraYards,
                (GetMonsterRadiusBottom(monster) * CourseLeaderSecureRadiusScale) + CourseLeaderSecureExtraYards);

            return rawLateral <= secureRadius;
        }

        private static float GetAimAngleDegrees(IWorldCoordinate mePos, IWorldCoordinate cursorWorld, IWorldCoordinate aimWorld)
        {
            if (mePos == null || cursorWorld == null || aimWorld == null) return 999f;

            float cx = cursorWorld.X - mePos.X;
            float cy = cursorWorld.Y - mePos.Y;
            float ax = aimWorld.X - mePos.X;
            float ay = aimWorld.Y - mePos.Y;
            float clen = (float)Math.Sqrt(cx * cx + cy * cy);
            float alen = (float)Math.Sqrt(ax * ax + ay * ay);
            if (clen <= 0.001f || alen <= 0.001f) return 999f;

            float dot = (cx * ax + cy * ay) / (clen * alen);
            if (dot > 1f) dot = 1f;
            if (dot < -1f) dot = -1f;
            return (float)(Math.Acos(dot) * 180.0 / Math.PI);
        }

        private List<IMonster> BuildEliteLeaderListForCourseCorrection()
        {
            var list = new List<IMonster>(16);
            try
            {
                if (Hud?.Game?.AliveMonsters == null) return list;
                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || !m.IsElite || m.FloorCoordinate == null) continue;
                    if (!IsLeaderElite(m)) continue;
                    if (IsEliteBlocked(m) || !IsEliteAllowed(m)) continue;
                    list.Add(m);
                }
            }
            catch { }
            return list;
        }

        private List<IMonster> BuildEliteListForCourseCorrection()
        {
            var list = new List<IMonster>(24);
            try
            {
                if (Hud?.Game?.AliveMonsters == null) return list;
                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || !m.IsElite || m.FloorCoordinate == null) continue;
                    if (!IsEliteBlocked(m) && IsEliteAllowed(m))
                        list.Add(m);
                }
            }
            catch { }
            return list;
        }

        // =========================
        // FORWARD ELITE ASSIST
        // =========================

        private bool HasAnyForwardEliteCandidate(IWorldCoordinate mePos, IWorldCoordinate cursorWorld, bool useCone, float vx, float vy)
        {
            if (Hud?.Game?.AliveMonsters == null) return false;

            float maxReach = ForwardEliteScanMaxYards;
            if (MaxPlayerDistanceYards > 0)
                maxReach = Math.Min(maxReach, MaxPlayerDistanceYards);

            float coneCos = (float)Math.Cos(ForwardEliteConeDegrees * Math.PI / 180.0);

            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (m == null || !m.IsAlive || !m.IsElite) continue;
                if (!IsLeaderElite(m)) continue;
                if (IsEliteBlocked(m) || !IsEliteAllowed(m)) continue;
                if (cursorWorld.XYDistanceTo(mePos) > StackedLeaderSuppressYards + 3f && IsStackedLeaderElite(m, mePos)) continue;

                float distToMe = m.FloorCoordinate.XYDistanceTo(mePos);
                if (MinPlayerDistanceYards > 0 && distToMe < MinPlayerDistanceYards) continue;
                if (maxReach > 0 && distToMe > maxReach) continue;

                float relX = m.FloorCoordinate.X - mePos.X;
                float relY = m.FloorCoordinate.Y - mePos.Y;
                float proj = relX * vx + relY * vy;
                if (proj <= 0.1f) continue;

                float lateral = Math.Max(0f, Math.Abs(relX * vy - relY * vx) - GetMonsterRadiusBottom(m));
                if (lateral > SimpleLaneHalfWidthYards + HitboxLineExtraYards) continue;

                if (useCone)
                {
                    float dot = proj / Math.Max(0.001f, distToMe);
                    if (dot < coneCos) continue;
                }

                return true;
            }

            return false;
        }

        private bool TrySimpleForwardEliteAim(
            IWorldCoordinate mePos,
            IWorldCoordinate cursorWorld,
            bool useCone,
            float vx,
            float vy,
            float cursorX,
            float cursorY,
            out float aimX,
            out float aimY,
            out IWorldCoordinate markerWorld)
        {
            aimX = cursorX;
            aimY = cursorY;
            markerWorld = cursorWorld;

            if (Hud?.Game?.AliveMonsters == null) return false;

            float intendedDist = cursorWorld.XYDistanceTo(mePos);
            float maxReach = ForwardEliteScanMaxYards;
            if (MaxPlayerDistanceYards > 0)
                maxReach = Math.Min(maxReach, MaxPlayerDistanceYards);

            float forwardConeCos = (float)Math.Cos(ForwardEliteConeDegrees * Math.PI / 180.0);

            var leaders = new List<IMonster>(16);

            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (m == null || !m.IsAlive || !m.IsElite) continue;
                if (!IsLeaderElite(m)) continue;
                if (IsEliteBlocked(m) || !IsEliteAllowed(m)) continue;
                if (cursorWorld.XYDistanceTo(mePos) > StackedLeaderSuppressYards + 3f && IsStackedLeaderElite(m, mePos)) continue;

                float distToMe = m.FloorCoordinate.XYDistanceTo(mePos);
                if (MinPlayerDistanceYards > 0 && distToMe < MinPlayerDistanceYards) continue;
                if (maxReach > 0 && distToMe > maxReach) continue;

                float relX = m.FloorCoordinate.X - mePos.X;
                float relY = m.FloorCoordinate.Y - mePos.Y;
                float proj = relX * vx + relY * vy;
                if (proj <= 0.1f) continue;

                float lateral = Math.Max(0f, Math.Abs(relX * vy - relY * vx) - GetMonsterRadiusBottom(m));
                if (lateral > SimpleLaneHalfWidthYards + HitboxLineExtraYards) continue;

                if (useCone)
                {
                    float dot = proj / Math.Max(0.001f, distToMe);
                    if (dot < forwardConeCos) continue;
                }

                leaders.Add(m);
            }

            IMonster chosen;
            if (TrySimplePickForwardElite(leaders, mePos, cursorWorld, vx, vy, intendedDist, out chosen))
            {
                return TrySimpleBuildLaneAimPoint(mePos, cursorWorld, cursorX, cursorY, chosen, out aimX, out aimY, out markerWorld);
            }

            return false;
        }

        private bool TrySimplePickForwardElite(
            List<IMonster> candidates,
            IWorldCoordinate mePos,
            IWorldCoordinate cursorWorld,
            float vx,
            float vy,
            float intendedDist,
            out IMonster chosen)
        {
            chosen = null;
            if (candidates == null || candidates.Count == 0) return false;

            bool preferFar = intendedDist >= SimpleFarIntentStartYards;

            var manualPool = new List<IMonster>(candidates.Count);
            foreach (var m in candidates)
            {
                float cursorDist = m.FloorCoordinate.XYDistanceTo(cursorWorld);
                if (cursorDist <= SimpleManualCommitCursorYards)
                    manualPool.Add(m);
            }

            var pool = manualPool.Count > 0 ? manualPool : candidates;

            if (manualPool.Count == 0 && preferFar && pool.Count > 1)
            {
                float farthestProj = float.MinValue;
                foreach (var m in pool)
                {
                    float relX = m.FloorCoordinate.X - mePos.X;
                    float relY = m.FloorCoordinate.Y - mePos.Y;
                    float proj = relX * vx + relY * vy;
                    if (proj > farthestProj) farthestProj = proj;
                }

                float minProj = Math.Max(SimpleFarIntentStartYards, farthestProj - SimpleFarEliteBandYards);
                var farPool = new List<IMonster>(pool.Count);
                foreach (var m in pool)
                {
                    float relX = m.FloorCoordinate.X - mePos.X;
                    float relY = m.FloorCoordinate.Y - mePos.Y;
                    float proj = relX * vx + relY * vy;
                    if (proj + 0.01f >= minProj)
                        farPool.Add(m);
                }

                if (farPool.Count > 0)
                    pool = farPool;
            }

            float bestCleanScore = float.MaxValue;
            int bestCleanLineHits = -1;
            float bestCleanProj = float.MinValue;
            IMonster bestClean = null;

            float bestAnyScore = float.MaxValue;
            int bestAnyLineHits = -1;
            float bestAnyProj = float.MinValue;
            IMonster bestAny = null;

            foreach (var m in pool)
            {
                float relX = m.FloorCoordinate.X - mePos.X;
                float relY = m.FloorCoordinate.Y - mePos.Y;
                float playerDist = (float)Math.Sqrt(relX * relX + relY * relY);
                float proj = relX * vx + relY * vy;
                float lateral = Math.Max(0f, Math.Abs(relX * vy - relY * vx) - GetMonsterRadiusBottom(m));
                float cursorDist = m.FloorCoordinate.XYDistanceTo(cursorWorld);

                int lineHits = CountSimpleLineHits(candidates, mePos, m, SimpleLineCountLaneWidthYards);
                float safetyPenalty = Math.Max(0f, ComputeLineSafetyPenalty(mePos, m.FloorCoordinate));
                bool severeBlock = safetyPenalty >= SimplePathRejectThreshold;

                float score = (lateral * SimpleLateralWeight)
                            + (cursorDist * SimpleCursorDistanceWeight)
                            + (safetyPenalty * SimpleSafetyPenaltyWeight);

                if (manualPool.Count == 0 && preferFar)
                {
                    score -= Math.Min(proj, ForwardEliteScanMaxYards) * (SimpleFarPreferenceWeight * 2.0f);
                    if (proj + 4f < intendedDist)
                        score += (intendedDist - proj) * 0.85f;
                }
                else
                {
                    score += Math.Abs(playerDist - intendedDist) * 0.18f;
                }

                if (playerDist < SimpleNearPlayerPenaltyYards)
                    score += SimpleNearPlayerPenalty + ((SimpleNearPlayerPenaltyYards - playerDist) * 18f);

                score -= Math.Max(0, lineHits - 1) * SimpleExtraEliteLineBonus;

                bool betterAny =
                    (lineHits > bestAnyLineHits) ||
                    (lineHits == bestAnyLineHits && proj > bestAnyProj + 0.75f) ||
                    (lineHits == bestAnyLineHits && Math.Abs(proj - bestAnyProj) <= 0.75f && score < bestAnyScore);

                if (betterAny)
                {
                    bestAnyLineHits = lineHits;
                    bestAnyProj = proj;
                    bestAnyScore = score;
                    bestAny = m;
                }

                if (severeBlock)
                    continue;

                bool betterClean =
                    (lineHits > bestCleanLineHits) ||
                    (lineHits == bestCleanLineHits && proj > bestCleanProj + 0.75f) ||
                    (lineHits == bestCleanLineHits && Math.Abs(proj - bestCleanProj) <= 0.75f && score < bestCleanScore);

                if (betterClean)
                {
                    bestCleanLineHits = lineHits;
                    bestCleanProj = proj;
                    bestCleanScore = score;
                    bestClean = m;
                }
            }

            chosen = bestClean ?? bestAny;
            return chosen != null;
        }

        private int CountSimpleLineHits(List<IMonster> candidates, IWorldCoordinate mePos, IMonster anchor, float laneWidthYards)
        {
            if (candidates == null || candidates.Count == 0 || mePos == null || anchor == null) return 0;

            float ax = anchor.FloorCoordinate.X - mePos.X;
            float ay = anchor.FloorCoordinate.Y - mePos.Y;
            float alen = (float)Math.Sqrt(ax * ax + ay * ay);
            if (alen <= 0.001f) return 0;

            float nx = ax / alen;
            float ny = ay / alen;
            int count = 0;

            foreach (var m in candidates)
            {
                if (m == null || !m.IsAlive) continue;

                float rx = m.FloorCoordinate.X - mePos.X;
                float ry = m.FloorCoordinate.Y - mePos.Y;
                float proj = rx * nx + ry * ny;
                if (proj < 1.5f || proj > alen + 4f) continue;

                float lateral = Math.Max(0f, Math.Abs(rx * ny - ry * nx) - GetMonsterRadiusBottom(m));
                if (lateral <= laneWidthYards + HitboxLineExtraYards)
                    count++;
            }

            return count;
        }

        private bool TrySimpleBuildLaneAimPoint(
            IWorldCoordinate mePos,
            IWorldCoordinate cursorWorld,
            float baseCursorX,
            float baseCursorY,
            IMonster target,
            out float aimX,
            out float aimY,
            out IWorldCoordinate markerWorld)
        {
            aimX = baseCursorX;
            aimY = baseCursorY;
            markerWorld = target?.FloorCoordinate ?? mePos;
            if (target == null) return false;

            float tx;
            float ty;
            if (!TryGetScreen(target, out tx, out ty))
                return false;

            var meScreen = mePos.ToScreenCoordinate();

            float relX = target.FloorCoordinate.X - mePos.X;
            float relY = target.FloorCoordinate.Y - mePos.Y;
            float playerDist = (float)Math.Sqrt(relX * relX + relY * relY);

            float manualDx = cursorWorld.X - mePos.X;
            float manualDy = cursorWorld.Y - mePos.Y;
            float manualDist = (float)Math.Sqrt(manualDx * manualDx + manualDy * manualDy);
            float nx;
            float ny;

            if (manualDist > 0.001f)
            {
                nx = manualDx / manualDist;
                ny = manualDy / manualDist;
            }
            else if (playerDist > 0.001f)
            {
                nx = relX / playerDist;
                ny = relY / playerDist;
            }
            else
            {
                nx = 1f;
                ny = 0f;
            }

            float proj = relX * nx + relY * ny;
            float lateral = Math.Abs(relX * ny - relY * nx);
            float directPenalty = Math.Max(0f, ComputeLineSafetyPenalty(mePos, target.FloorCoordinate));

            bool directCenterOk =
                directPenalty < (SimplePathRejectThreshold * 0.90f) &&
                ((playerDist <= SimpleDirectAimDistanceYards) ||
                 (lateral <= 2.75f &&
                  target.IsOnScreen &&
                  IsWithinWindow(tx, ty) &&
                  playerDist <= 52f &&
                  IsComfortableScreenAim(tx, ty, SimpleDirectAimScreenMarginPx)));

            if (directCenterOk || (!IsSpearAimInWindow(tx, ty)
                && directPenalty < SimplePathRejectThreshold
                && IsWithinMaxSnapAngle(mePos, cursorWorld, target.FloorCoordinate, MaxSnapAngleDegrees)))
            {
                aimX = tx;
                aimY = ty;
                if (TryFitSpearAimToWindow(mePos, ref aimX, ref aimY, target.FloorCoordinate))
                    return true;
            }

            float laneDist = proj > 0.001f ? proj : playerDist;
            if (laneDist < SimpleClampAimDistanceYards) laneDist = SimpleClampAimDistanceYards;
            if (laneDist > SimpleMaxClampAimDistanceYards) laneDist = SimpleMaxClampAimDistanceYards;

            float screenRatio = laneDist / Math.Max(manualDist, 0.001f);
            if (screenRatio > 1.20f) screenRatio = 1.20f;
            if (screenRatio < 0.35f) screenRatio = 0.35f;

            aimX = meScreen.X + ((baseCursorX - meScreen.X) * screenRatio);
            aimY = meScreen.Y + ((baseCursorY - meScreen.Y) * screenRatio);

            float snapBlend = playerDist >= 42f ? 0.20f : 0.32f;
            if (directPenalty >= SimplePathRejectThreshold)
                snapBlend *= 0.40f;

            aimX = (aimX * (1f - snapBlend)) + (tx * snapBlend);
            aimY = (aimY * (1f - snapBlend)) + (ty * snapBlend);

            return TryFitSpearAimToWindow(mePos, ref aimX, ref aimY);
        }

        private bool IsComfortableScreenAim(float x, float y, float margin)
        {
            if (Hud?.Window?.Size == null) return true;
            return x >= margin && y >= margin && x <= Hud.Window.Size.Width - margin && y <= Hud.Window.Size.Height - margin;
        }

        // =========================
        // LOCAL OVERLAP SOLVER
        // =========================

        private bool ComputeLocalOverlapAimPoint(
            List<IMonster> leaders,
            List<IMonster> minions,
            List<IMonster> highTrash,
            List<IMonster> trash,
            bool requireLeaderHit,
            bool requireHighTrashHit,
            IWorldCoordinate mePos,
            float baseCursorX,
            float baseCursorY,
            out float aimX,
            out float aimY,
            out uint primaryLeaderId)
        {
            aimX = baseCursorX;
            aimY = baseCursorY;
            primaryLeaderId = 0;

            var leaderCenters = BuildScreenCenters(leaders);
            var minionCenters = BuildScreenCenters(minions);
            var highTrashCenters = BuildScreenCenters(highTrash);
            var trashCenters = BuildScreenCenters(trash);

            if (leaderCenters.Count == 0 && minionCenters.Count == 0 && highTrashCenters.Count == 0 && trashCenters.Count == 0)
                return false;

            float curX = baseCursorX;
            float curY = baseCursorY;
            var manualWorld = GetScreenWorld(baseCursorX, baseCursorY);

            var pts = BuildLocalCandidatePoints(leaderCenters, minionCenters, highTrashCenters, trashCenters, curX, curY);

            int bestLeaderHits = -1;
            int bestEliteHits = -1;
            int bestMinionHits = -1;
            int bestHighTrashHits = -1;
            int bestTrashHits = -1;
            float bestSafetyPenalty = float.MaxValue;
            float bestCursorDelta = float.MaxValue;
            float bestStraightPenalty = float.MaxValue;
            float bestX = curX;
            float bestY = curY;
            uint bestLeader = 0;

            foreach (var p in pts)
            {
                int screenLeaderHitCount;
                int screenMinionHitCount;
                int highTrashHitCount;
                int trashHitCount;
                uint screenLeaderId;

                CountHitsAtPoint(p.x, p.y, leaderCenters, minionCenters, highTrashCenters, trashCenters,
                    out screenLeaderHitCount, out screenMinionHitCount, out highTrashHitCount, out trashHitCount, out screenLeaderId);

                var aimWorld = GetScreenWorld(p.x, p.y);
                if (aimWorld == null || !IsWithinMaxSnapAngle(mePos, manualWorld, aimWorld, MaxSnapAngleDegrees))
                    continue;

                int leaderHitCount;
                int minionHitCount;
                CountEliteAimRayHits(mePos, aimWorld, leaders, minions, out leaderHitCount, out minionHitCount);
                uint hitLeaderId = FindPrimaryLeaderOnAimRay(mePos, aimWorld, leaders);

                if (requireLeaderHit && leaderHitCount <= 0) continue;
                if (!requireLeaderHit && requireHighTrashHit && highTrashHitCount <= 0) continue;
                if (!requireLeaderHit && !requireHighTrashHit && leaderHitCount == 0 && highTrashHitCount == 0 && trashHitCount == 0) continue;

                float safetyPenalty = Math.Max(0f, ComputeLineSafetyPenalty(mePos, aimWorld));
                bool severe = safetyPenalty >= SimplePathRejectThreshold;

                float cursorDelta = Dist(p.x, p.y, curX, curY);
                float straightPenalty = ComputeStraightPathPenalty(mePos, curX, curY, p.x, p.y);

                int eliteHitCount = leaderHitCount + minionHitCount;

                bool better =
                    (leaderHitCount > bestLeaderHits) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount > bestEliteHits) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount == bestEliteHits && !severe && bestSafetyPenalty >= SimplePathRejectThreshold) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount == bestEliteHits && safetyPenalty < bestSafetyPenalty - 0.01f) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount == bestEliteHits && Math.Abs(safetyPenalty - bestSafetyPenalty) <= 0.01f && minionHitCount > bestMinionHits) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount == bestEliteHits && minionHitCount == bestMinionHits && highTrashHitCount > bestHighTrashHits) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount == bestEliteHits && minionHitCount == bestMinionHits && highTrashHitCount == bestHighTrashHits && trashHitCount > bestTrashHits) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount == bestEliteHits && minionHitCount == bestMinionHits && highTrashHitCount == bestHighTrashHits && trashHitCount == bestTrashHits && Math.Abs(safetyPenalty - bestSafetyPenalty) <= 0.01f && straightPenalty < bestStraightPenalty - 0.01f) ||
                    (leaderHitCount == bestLeaderHits && eliteHitCount == bestEliteHits && minionHitCount == bestMinionHits && highTrashHitCount == bestHighTrashHits && trashHitCount == bestTrashHits && Math.Abs(safetyPenalty - bestSafetyPenalty) <= 0.01f && Math.Abs(straightPenalty - bestStraightPenalty) <= 0.01f && cursorDelta < bestCursorDelta);

                if (better)
                {
                    bestLeaderHits = leaderHitCount;
                    bestEliteHits = eliteHitCount;
                    bestMinionHits = minionHitCount;
                    bestHighTrashHits = highTrashHitCount;
                    bestTrashHits = trashHitCount;
                    bestSafetyPenalty = safetyPenalty;
                    bestCursorDelta = cursorDelta;
                    bestStraightPenalty = straightPenalty;
                    bestX = p.x;
                    bestY = p.y;
                    bestLeader = hitLeaderId;
                }
            }

            if (bestLeaderHits < 0)
                return false;

            if (bestLeader != 0 && bestLeaderHits <= 1 && bestEliteHits <= 1)
            {
                for (int i = 0; i < leaderCenters.Count; i++)
                {
                    if (leaderCenters[i].m.AcdId == bestLeader)
                    {
                        aimX = leaderCenters[i].x;
                        aimY = leaderCenters[i].y;
                        primaryLeaderId = bestLeader;
                        if (TryFitSpearAimToWindow(mePos, ref aimX, ref aimY,
                            leaderCenters[i].m.FloorCoordinate)) return true;
                        break;
                    }
                }
            }

            if (requireLeaderHit)
            {
                var finalWorld = GetScreenWorld(bestX, bestY);
                int finalLeaderHits;
                int finalMinionHits;
                CountEliteAimRayHits(mePos, finalWorld, leaders, minions, out finalLeaderHits, out finalMinionHits);
                if (finalLeaderHits <= 0)
                    return false;

                bestLeader = FindPrimaryLeaderOnAimRay(mePos, finalWorld, leaders);
                if (bestLeader == 0)
                    return false;
            }

            aimX = bestX;
            aimY = bestY;
            primaryLeaderId = bestLeader;
            return true;
        }

        private List<(IMonster m, float x, float y)> BuildScreenCenters(List<IMonster> monsters)
        {
            var result = new List<(IMonster m, float x, float y)>(monsters.Count);
            for (int i = 0; i < monsters.Count; i++)
            {
                float x;
                float y;
                if (TryGetScreen(monsters[i], out x, out y))
                    result.Add((monsters[i], x, y));
            }
            return result;
        }

        private bool TryLinearTrashDensityAim(
            IWorldCoordinate mePos,
            IWorldCoordinate cursorWorld,
            bool useCone,
            float vx,
            float vy,
            float cosTh,
            List<IMonster> localHighTrash,
            List<IMonster> localTrash,
            float curX,
            float curY,
            out float aimX,
            out float aimY,
            out IWorldCoordinate markerWorld)
        {
            aimX = curX;
            aimY = curY;
            markerWorld = cursorWorld;

            try
            {
                if (mePos == null || cursorWorld == null || Hud?.Game?.AliveMonsters == null)
                    return false;

                float maxReach = LinearTrashMaxYards;
                if (maxReach <= 0f) maxReach = ForwardEliteScanMaxYards;
                if (MaxPlayerDistanceYards > 0) maxReach = Math.Min(maxReach, MaxPlayerDistanceYards);

                float laneWidth = LinearTrashLaneHalfWidthYards;
                if (laneWidth < 2.5f) laneWidth = 2.5f;
                if (laneWidth > 12f) laneWidth = 12f;

                float maxAngle = LinearTrashMaxAngleDegrees;
                if (maxAngle < 8f) maxAngle = 8f;
                if (maxAngle > MaxSnapAngleDegrees) maxAngle = MaxSnapAngleDegrees;

                int bestCircularBodies = EstimateBestCircularTrashBodies(localHighTrash, localTrash);
                int minBodies = LinearTrashMinBodies < 2 ? 2 : LinearTrashMinBodies;
                int preferWithin = LinearTrashPreferWithinBodies < 0 ? 0 : LinearTrashPreferWithinBodies;

                IMonster best = null;
                int bestBodies = 0;
                float bestProgression = 0f;
                float bestScore = float.MinValue;
                float bestSafety = float.MaxValue;
                float bestProj = 0f;

                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (!IsPullableTrashAllowed(m)) continue;
                    if (m.FloorCoordinate == null) continue;

                    float relX = m.FloorCoordinate.X - mePos.X;
                    float relY = m.FloorCoordinate.Y - mePos.Y;
                    float distToMe = (float)Math.Sqrt(relX * relX + relY * relY);
                    if (distToMe <= 0.1f) continue;
                    if (MinPlayerDistanceYards > 0 && distToMe < MinPlayerDistanceYards) continue;
                    if (maxReach > 0f && distToMe > maxReach) continue;

                    float proj = relX * vx + relY * vy;
                    if (proj <= 2.0f) continue;

                    if (useCone)
                    {
                        float dot = proj / Math.Max(0.001f, distToMe);
                        if (dot < cosTh) continue;
                    }

                    float lateral = Math.Max(0f, Math.Abs(relX * vy - relY * vx) - GetMonsterRadiusBottom(m));
                    if (lateral > laneWidth * 1.85f) continue;

                    if (!IsWithinMaxSnapAngle(mePos, cursorWorld, m.FloorCoordinate, maxAngle))
                        continue;

                    int bodies;
                    float progression;
                    CountLinearTrashDensity(mePos, m.FloorCoordinate, laneWidth, out bodies, out progression);
                    if (bodies < minBodies) continue;

                    // If a circular clump is much larger, let the existing circular solver handle it.
                    // If the linear lane is close in body count, prefer the straight safer spear line.
                    if (bestCircularBodies > 0 && bodies + preferWithin < bestCircularBodies)
                        continue;

                    float safety = Math.Max(0f, ComputeLineSafetyPenalty(mePos, m.FloorCoordinate));
                    if (safety >= SimplePathRejectThreshold)
                        continue;

                    float cursorWorldDist = m.FloorCoordinate.XYDistanceTo(cursorWorld);
                    float score = (bodies * 100.0f)
                                  + (progression * 18.0f)
                                  + (proj * 0.75f)
                                  - (lateral * 7.0f)
                                  - (cursorWorldDist * 1.15f)
                                  - (safety * 18.0f);

                    bool better =
                        (score > bestScore + 0.01f) ||
                        (Math.Abs(score - bestScore) <= 0.01f && bodies > bestBodies) ||
                        (Math.Abs(score - bestScore) <= 0.01f && bodies == bestBodies && safety < bestSafety - 0.01f) ||
                        (Math.Abs(score - bestScore) <= 0.01f && bodies == bestBodies && Math.Abs(safety - bestSafety) <= 0.01f && proj > bestProj);

                    if (better)
                    {
                        best = m;
                        bestBodies = bodies;
                        bestProgression = progression;
                        bestScore = score;
                        bestSafety = safety;
                        bestProj = proj;
                    }
                }

                if (best == null)
                    return false;

                float sx;
                float sy;
                if (!TryGetScreen(best, out sx, out sy))
                    return false;

                aimX = sx;
                aimY = sy;
                markerWorld = best.FloorCoordinate;
                return TryFitSpearAimToWindow(mePos, ref aimX, ref aimY, markerWorld);
            }
            catch
            {
                return false;
            }
        }

        private int EstimateBestCircularTrashBodies(List<IMonster> localHighTrash, List<IMonster> localTrash)
        {
            int best = 0;
            try
            {
                if (localHighTrash != null)
                    foreach (var m in localHighTrash)
                        if (m != null) best = Math.Max(best, GetTrashDensityScore(m));

                if (localTrash != null)
                    foreach (var m in localTrash)
                        if (m != null) best = Math.Max(best, GetTrashDensityScore(m));
            }
            catch { }
            return best;
        }

        private void CountLinearTrashDensity(IWorldCoordinate mePos, IWorldCoordinate anchor, float laneWidth, out int bodies, out float progression)
        {
            bodies = 0;
            progression = 0f;

            try
            {
                if (mePos == null || anchor == null || Hud?.Game?.AliveMonsters == null)
                    return;

                float ax = anchor.X - mePos.X;
                float ay = anchor.Y - mePos.Y;
                float alen = (float)Math.Sqrt(ax * ax + ay * ay);
                if (alen <= 0.001f) return;

                float nx = ax / alen;
                float ny = ay / alen;

                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (!IsPullableTrashAllowed(m)) continue;
                    if (m.FloorCoordinate == null) continue;

                    float rx = m.FloorCoordinate.X - mePos.X;
                    float ry = m.FloorCoordinate.Y - mePos.Y;
                    float proj = rx * nx + ry * ny;
                    if (proj < 1.5f || proj > alen + 4f) continue;

                    float lateral = Math.Max(0f, Math.Abs(rx * ny - ry * nx) - GetMonsterRadiusBottom(m));
                    if (lateral > laneWidth + HitboxLineExtraYards) continue;

                    bodies++;

                    try
                    {
                        var sm = m.SnoMonster;
                        if (sm != null && sm.RiftProgression > 0f)
                            progression += sm.RiftProgression;
                    }
                    catch { }
                }
            }
            catch { }
        }

        private List<(float x, float y)> BuildLocalCandidatePoints(
            List<(IMonster m, float x, float y)> leaders,
            List<(IMonster m, float x, float y)> minions,
            List<(IMonster m, float x, float y)> highTrash,
            List<(IMonster m, float x, float y)> trash,
            float curX,
            float curY)
        {
            var pts = new List<(float x, float y)>(112) { (curX, curY) };

            foreach (var c in leaders) pts.Add((c.x, c.y));
            foreach (var c in minions) if (pts.Count < 36) pts.Add((c.x, c.y));
            foreach (var c in highTrash) if (pts.Count < 54) pts.Add((c.x, c.y));
            foreach (var c in trash) if (pts.Count < 72) pts.Add((c.x, c.y));

            float sx = 0f;
            float sy = 0f;
            int n = 0;

            foreach (var c in leaders) { sx += c.x; sy += c.y; n++; }
            foreach (var c in minions) { sx += c.x; sy += c.y; n++; }
            foreach (var c in highTrash) { sx += c.x; sy += c.y; n++; }
            foreach (var c in trash) { sx += c.x; sy += c.y; n++; }

            if (n > 0)
                pts.Add((sx / n, sy / n));

            AddElitePackCandidatePoints(pts, leaders, minions);

            for (int i = 0; i < leaders.Count; i++)
                for (int j = i + 1; j < leaders.Count; j++)
                    pts.Add(((leaders[i].x + leaders[j].x) * 0.5f, (leaders[i].y + leaders[j].y) * 0.5f));

            for (int i = 0; i < leaders.Count; i++)
                for (int j = i + 1; j < leaders.Count; j++)
                    for (int k = j + 1; k < leaders.Count; k++)
                        pts.Add(((leaders[i].x + leaders[j].x + leaders[k].x) / 3f,
                                 (leaders[i].y + leaders[j].y + leaders[k].y) / 3f));

            return pts;
        }

        private void AddElitePackCandidatePoints(List<(float x, float y)> pts, List<(IMonster m, float x, float y)> leaders, List<(IMonster m, float x, float y)> minions)
        {
            if (pts == null || leaders == null || leaders.Count == 0) return;

            var eliteBodies = new List<(IMonster m, float x, float y)>(leaders.Count + (minions != null ? minions.Count : 0));
            eliteBodies.AddRange(leaders);
            if (minions != null) eliteBodies.AddRange(minions);

            AddAveragePoint(pts, leaders, 0, leaders.Count);
            if (minions != null && minions.Count > 0)
                AddAveragePoint(pts, eliteBodies, 0, eliteBodies.Count);

            int cap = Math.Min(eliteBodies.Count, 6);
            for (int size = 3; size <= Math.Min(5, cap); size++)
            {
                for (int start = 0; start + size <= cap && pts.Count < 112; start++)
                    AddAveragePoint(pts, eliteBodies, start, size);
            }
        }

        private void AddAveragePoint(List<(float x, float y)> pts, List<(IMonster m, float x, float y)> bodies, int start, int count)
        {
            if (pts == null || bodies == null || count <= 0 || start < 0 || start >= bodies.Count) return;
            int end = Math.Min(bodies.Count, start + count);
            float sx = 0f;
            float sy = 0f;
            int n = 0;

            for (int i = start; i < end; i++)
            {
                sx += bodies[i].x;
                sy += bodies[i].y;
                n++;
            }

            if (n > 0)
                pts.Add((sx / n, sy / n));
        }

        private void CountHitsAtPoint(
            float x,
            float y,
            List<(IMonster m, float x, float y)> leaders,
            List<(IMonster m, float x, float y)> minions,
            List<(IMonster m, float x, float y)> highTrash,
            List<(IMonster m, float x, float y)> trash,
            out int leaderHitCount,
            out int minionHitCount,
            out int highTrashHitCount,
            out int trashHitCount,
            out uint leaderId)
        {
            leaderHitCount = 0;
            minionHitCount = 0;
            highTrashHitCount = 0;
            trashHitCount = 0;
            leaderId = 0;

            float bestLeaderDist = float.MaxValue;

            foreach (var c in leaders)
            {
                float d = Dist(x, y, c.x, c.y);
                if (d <= HitboxRadiusPx)
                {
                    leaderHitCount++;
                    if (d < bestLeaderDist)
                    {
                        bestLeaderDist = d;
                        leaderId = c.m.AcdId;
                    }
                }
            }

            foreach (var c in minions)
                if (Dist(x, y, c.x, c.y) <= HitboxRadiusPx) minionHitCount++;

            foreach (var c in highTrash)
                if (Dist(x, y, c.x, c.y) <= HitboxRadiusPx) highTrashHitCount++;

            foreach (var c in trash)
                if (Dist(x, y, c.x, c.y) <= HitboxRadiusPx) trashHitCount++;
        }

        private float ComputeStraightPathPenalty(IWorldCoordinate mePos, float curX, float curY, float aimX, float aimY)
        {
            try
            {
                if (mePos == null) return 0f;
                var meScreen = mePos.ToScreenCoordinate();

                float axisX = curX - meScreen.X;
                float axisY = curY - meScreen.Y;
                float axisLen = (float)Math.Sqrt(axisX * axisX + axisY * axisY);
                if (axisLen <= 0.001f) return 0f;

                axisX /= axisLen;
                axisY /= axisLen;

                float offX = aimX - meScreen.X;
                float offY = aimY - meScreen.Y;
                float proj = offX * axisX + offY * axisY;
                float rejX = offX - proj * axisX;
                float rejY = offY - proj * axisY;
                float lateralOffset = (float)Math.Sqrt(rejX * rejX + rejY * rejY);
                return lateralOffset * StraightPathPenaltyScale;
            }
            catch
            {
                return 0f;
            }
        }

        // =========================
        // VALIDITY + PRIORITY
        // =========================

        private static bool IsStackedLeaderElite(IMonster m, IWorldCoordinate mePos)
        {
            return IsLeaderElite(m) && IsStackedElitePullTarget(m, mePos);
        }

        private static bool IsStackedElitePullTarget(IMonster m, IWorldCoordinate mePos)
        {
            if (m == null || mePos == null || !m.IsElite || m.FloorCoordinate == null) return false;
            try { return m.FloorCoordinate.XYDistanceTo(mePos) <= StackedLeaderSuppressYards; }
            catch { return false; }
        }

        private static float GetMonsterRadiusBottom(IMonster m)
        {
            try
            {
                if (m == null) return 0f;
                float r = m.RadiusBottom;
                if (r > 0f) return r;
                r = m.RadiusScaled;
                return r > 0f ? r * 0.85f : 0f;
            }
            catch
            {
                return 0f;
            }
        }

        private static bool IsLeaderElite(IMonster m)
        {
            if (m == null) return false;
            return m.Rarity == ActorRarity.Champion || m.Rarity == ActorRarity.Rare;
        }

        private static bool IsEliteMinion(IMonster m)
        {
            if (m == null) return false;
            return m.Rarity == ActorRarity.RareMinion;
        }

        private bool IsEliteBlocked(IMonster m)
        {
            if (m == null) return false;
            if (IgnoreJuggernaut && HasAffix(m, MonsterAffix.Juggernaut)) return true;
            if (IgnoreShieldingWhenActive && HasAffix(m, MonsterAffix.Shielding) && IsShieldingActive(m)) return true;
            return false;
        }

        private bool IsEliteHardInvalidForPull(IMonster m)
        {
            if (m == null || !m.IsElite) return true;
            if (IsEliteBlocked(m)) return true;
            return !IsEliteAllowed(m);
        }

        private bool IsEliteAllowed(IMonster m, bool checkTargetCorridor = true)
        {
            if (m == null) return false;
            if (!IsLeaderElite(m) && !(IncludeEliteMinions && IsEliteMinion(m))) return false;
            if (!m.IsAlive || m.Hidden || m.Invisible || m.Stealthed || m.Invulnerable || m.Untargetable) return false;
            if (IgnoreIllusions && m.Illusion) return false;
            if (IgnoreKnockbackImmune && IsNativeKnockbackImmune(m)) return false;
            if (IgnoreKnownUnpullables && IsKnownUnpullableFamily(m)) return false;
            return !checkTargetCorridor || !MapPullTargetBlocked(m);
        }

        private bool IsPullableTrashAllowed(IMonster m, bool checkTargetCorridor = true)
        {
            if (m == null || !m.IsAlive) return false;
            if (m.IsElite && !IsEliteMinion(m)) return false;
            if (m.Hidden || m.Invisible || m.Stealthed || m.Invulnerable || m.Untargetable) return false;
            if (IgnoreIllusions && m.Illusion) return false;
            if (IgnoreKnockbackImmune && IsNativeKnockbackImmune(m)) return false;
            if (IgnoreKnownUnpullables && IsKnownUnpullableFamily(m)) return false;
            return !checkTargetCorridor || !MapPullTargetBlocked(m);
        }

        private bool IsHighValueTrash(IMonster m)
        {
            if (!PreferHighValueTrash || m == null || m.IsElite) return false;

            try
            {
                var sm = m.SnoMonster;
                if (sm == null) return false;

                if (sm.RiftProgression >= HighValueTrashMinRiftProgression)
                    return true;

                if (!PreferNamedBigTrash) return false;

                var name = sm.NameEnglish ?? sm.Code ?? sm.ToString();
                return ContainsAny(name,
                    "Unburied",
                    "Grotesque",
                    "Oppressor",
                    "Anarch",
                    "Savage Beast",
                    "Bloated",
                    "Exorcist",
                    "Bogan",
                    "Spider");
            }
            catch
            {
                return false;
            }
        }

        private float GetHighValueTrashScore(IMonster m)
        {
            if (m == null) return 0f;

            float score = 0f;

            try
            {
                score += GetNearbyTrashRiftProgressionScore(m) * 10f;
            }
            catch { }

            try
            {
                var sm = m.SnoMonster;
                if (sm != null && sm.RiftProgression > 0f)
                    score += sm.RiftProgression * 100f;
            }
            catch { }

            if (PreferNamedBigTrash)
            {
                try
                {
                    var sm = m.SnoMonster;
                    var name = sm?.NameEnglish ?? sm?.Code ?? sm?.ToString();
                    if (!string.IsNullOrEmpty(name) && ContainsAny(name,
                        "Unburied",
                        "Grotesque",
                        "Oppressor",
                        "Anarch",
                        "Savage Beast",
                        "Bloated",
                        "Exorcist",
                        "Bogan",
                        "Spider"))
                    {
                        score += 25f;
                    }
                }
                catch { }
            }

            score += GetTrashDensityScore(m) * 2f;
            return score;
        }

        private float GetNearbyTrashRiftProgressionScore(IMonster center)
        {
            if (center == null || center.FloorCoordinate == null)
                return 0f;

            float score = 0f;

            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.AliveMonsters == null)
                    return 0f;

                foreach (var x in Hud.Game.AliveMonsters)
                {
                    if (!IsPullableTrashAllowed(x))
                        continue;

                    if (x.FloorCoordinate == null)
                        continue;

                    if (x.FloorCoordinate.XYDistanceTo(center.FloorCoordinate) > TrashClusterRadiusYards)
                        continue;

                    try
                    {
                        var sm = x.SnoMonster;
                        if (sm != null && sm.RiftProgression > 0f)
                            score += sm.RiftProgression;
                    }
                    catch { }
                }
            }
            catch { }

            return score;
        }

        private int GetTrashDensityScore(IMonster m)
        {
            if (m == null || m.FloorCoordinate == null)
                return 0;

            int density = 0;

            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.AliveMonsters == null)
                    return 0;

                foreach (var x in Hud.Game.AliveMonsters)
                {
                    if (!IsPullableTrashAllowed(x))
                        continue;

                    if (x.FloorCoordinate == null)
                        continue;

                    if (x.FloorCoordinate.XYDistanceTo(m.FloorCoordinate) <= TrashClusterRadiusYards)
                        density++;
                }
            }
            catch { }

            return density;
        }

        private bool HasNearbyValidEliteAlternative(IMonster nearestElite, List<IMonster> leaders, List<IMonster> minions, float maxScreenDistancePx)
        {
            if (nearestElite == null || maxScreenDistancePx <= 0f) return false;

            float ex;
            float ey;
            if (!TryGetScreen(nearestElite, out ex, out ey)) return false;

            if (HasNearbyEliteAlternativeInList(nearestElite, leaders, ex, ey, maxScreenDistancePx)) return true;
            if (HasNearbyEliteAlternativeInList(nearestElite, minions, ex, ey, maxScreenDistancePx)) return true;

            return false;
        }

        private bool HasNearbyEliteAlternativeInList(IMonster nearestElite, List<IMonster> monsters, float ex, float ey, float maxScreenDistancePx)
        {
            if (monsters == null) return false;

            foreach (var m in monsters)
            {
                if (m == null || ReferenceEquals(m, nearestElite)) continue;
                float sx;
                float sy;
                if (!TryGetScreen(m, out sx, out sy)) continue;
                if (Dist(ex, ey, sx, sy) <= maxScreenDistancePx) return true;
            }

            return false;
        }

        // =========================
        // GEOMETRY TIEBREAKS
        // =========================

        private bool IsWithinMaxSnapAngle(IWorldCoordinate mePos, IWorldCoordinate cursorWorld, IWorldCoordinate aimWorld, float maxAngleDegrees)
        {
            try
            {
                if (mePos == null || cursorWorld == null || aimWorld == null) return true;

                float manualX = cursorWorld.X - mePos.X;
                float manualY = cursorWorld.Y - mePos.Y;
                float aimX = aimWorld.X - mePos.X;
                float aimY = aimWorld.Y - mePos.Y;

                float manualLen = (float)Math.Sqrt(manualX * manualX + manualY * manualY);
                float aimLen = (float)Math.Sqrt(aimX * aimX + aimY * aimY);
                if (manualLen <= 0.001f || aimLen <= 0.001f) return true;

                float dot = (manualX / manualLen) * (aimX / aimLen) + (manualY / manualLen) * (aimY / aimLen);
                if (dot > 1f) dot = 1f;
                if (dot < -1f) dot = -1f;
                return dot >= (float)Math.Cos(maxAngleDegrees * Math.PI / 180.0);
            }
            catch
            {
                return true;
            }
        }

        // Optional service discovery uses only BCL delegates. Removing MapViewer preserves
        // existing actor-based safety/targeting; no spear bends or automatic player movement.
        private Dictionary<string,object> MapPullStatus()
        {
            if(!UseGeometrySafety||Hud==null||Hud.Game==null)return null;
            if(_mapGet==null||_mapPlugin==null||!_mapPlugin.Enabled) {
                _mapGet=null;_mapPlugin=null;int tick=Hud.Game.CurrentGameTick;
                if(_mapLookupTick!=int.MinValue&&tick>=_mapLookupTick&&tick-_mapLookupTick<60)return null;
                _mapLookupTick=tick;
                foreach(var plugin in Hud.AllPlugins) {
                    if(plugin==null||!plugin.Enabled)continue;
                    var bridge=plugin as IEnumerable<KeyValuePair<string,Func<string,object[],object>>>;
                    if(bridge==null)continue;
                    foreach(var entry in bridge)if(entry.Key=="s7o.MapViewer.v1") {_mapPlugin=plugin;_mapGet=entry.Value;break;}
                    if(_mapGet!=null)break;
                }
            }
            if(_mapGet==null)return null;
            try {
                var status=_mapGet("player",new object[0]) as Dictionary<string,object>;
                return status!=null&&status.ContainsKey("ok")&&status["ok"] is bool&&(bool)status["ok"]
                    &&status.ContainsKey("epoch")&&status.ContainsKey("worldId")
                    &&Convert.ToUInt32(status["worldId"])==Hud.Game.Me.WorldId?status:null;
            }catch {_mapGet=null;_mapPlugin=null;return null;}
        }
        private string MapPullCorridorState(IWorldCoordinate from,IWorldCoordinate to,float radius)
        {
            if(from==null||to==null)return null;
            var status=MapPullStatus();if(status==null)return null;
            try {
                var result=_mapGet("corridor",new object[]{status["epoch"],from.X,from.Y,from.Z,to.X,to.Y,to.Z,
                    Math.Max(0f,Math.Min(3f,radius))}) as Dictionary<string,object>;
                return result!=null&&result.ContainsKey("state")?result["state"] as string:null;
            }catch {_mapGet=null;_mapPlugin=null;return null;}
        }
        private bool MapPullBlocked(IWorldCoordinate from,IWorldCoordinate to,float radius)
        { return MapPullCorridorState(from,to,radius)=="BlockedCandidate"; }
        private bool SandWallSpearRayBlocked(IWorldCoordinate from, IWorldCoordinate to)
        {
            if (!IncludeProjectileBlockingActors || from == null || to == null) return false;
            EnsureGeometryBlockerSnapshot();
            return AccumulateBlockerPenalty(_cachedSandWallBlockers, from, to, 1f) > 0f;
        }

        private bool SpearPullRayBlocked(IWorldCoordinate from, IWorldCoordinate to)
        {
            return MapPullBlocked(from, to, MapPullClearance)
                || SandWallSpearRayBlocked(from, to);
        }

        private bool MapPullTargetBlocked(IMonster target)
        {
            if(!_mapPullSelecting||target==null||target.FloorCoordinate==null||Hud.Game.Me==null)return false;
            bool blocked;
            if(_mapPullBlockedTargets.TryGetValue(target.AcdId,out blocked))return blocked;
            var from=Hud.Game.Me.FloorCoordinate;var to=target.FloorCoordinate;
            float reach=Math.Max(ForwardEliteScanMaxYards,Math.Max(LinearTrashMaxYards,ForwardEliteCommittedMaxYards));
            if(MaxPlayerDistanceYards>0f)reach=Math.Min(reach,MaxPlayerDistanceYards);
            if(from.XYDistanceTo(to)>Math.Min(PullPlanMaximumReachYards,reach))return false;
            blocked=MapPullBlocked(from,to,MapPullClearance);
            if(blocked) {
                // Exposed body edges remain eligible when the centre is behind a corner.
                float dx=to.X-from.X,dy=to.Y-from.Y,len=(float)Math.Sqrt(dx*dx+dy*dy);
                if(len>0.1f) {
                    float r=Math.Min(3f,Math.Max(0.35f,GetMonsterRadiusBottom(target)))*0.8f;
                    for(int side=-1;side<=1&&blocked;side+=2) {
                        var edge=Hud.Window.CreateWorldCoordinate(to.X-dy/len*r*side,to.Y+dx/len*r*side,to.Z);
                        blocked=MapPullBlocked(from,edge,MapPullClearance);
                    }
                    if(blocked && SpearRayHits(dx,dy,Math.Max(0.35f,GetMonsterRadiusBottom(target)),
                        dx/len,dy/len,Math.Min(PullPlanMaximumReachYards,reach),out _,out float contact))
                    {
                        var front=Hud.Window.CreateWorldCoordinate(from.X+dx/len*contact,from.Y+dy/len*contact,from.Z);
                        // Keep a doorway target eligible if its leading hitbox is exposed.
                        if(front!=null)blocked=MapPullBlocked(from,front,MapPullClearance);
                    }
                }
            }
            // Unknown/missing coverage is not a veto. Cache is scoped to this cast.
            if(_mapPullBlockedTargets.Count<512)_mapPullBlockedTargets[target.AcdId]=blocked;
            return blocked;
        }

        private bool TryMapReachablePullFallback(IWorldCoordinate from,float cursorX,float cursorY,
            out float aimX,out float aimY,out IWorldCoordinate marker,out uint targetAcd)
        {
            aimX=cursorX;aimY=cursorY;marker=null;targetAcd=0;
            var intent=GetScreenWorld(cursorX,cursorY);
            if(from==null||intent==null||MapPullStatus()==null)return false;
            var candidates=new List<IMonster>();
            float maxReach=Math.Max(ForwardEliteScanMaxYards,LinearTrashMaxYards);
            maxReach=Math.Min(PullPlanMaximumReachYards,Math.Max(maxReach,ForwardEliteCommittedMaxYards));
            if(MaxPlayerDistanceYards>0f)maxReach=Math.Min(maxReach,MaxPlayerDistanceYards);
            foreach(var m in Hud.Game.AliveMonsters) {
                if(m==null||m.FloorCoordinate==null||!m.IsAlive)continue;
                float distance=from.XYDistanceTo(m.FloorCoordinate);
                if(distance<=1.5f||distance>maxReach||(MinPlayerDistanceYards>0f&&distance<MinPlayerDistanceYards))continue;
                if(!IsWithinMaxSnapAngle(from,intent,m.FloorCoordinate,MaxSnapAngleDegrees))continue;
                if(IsLeaderElite(m)) {
                    if(IsEliteBlocked(m)||!IsEliteAllowed(m))continue;
                    if(intent.XYDistanceTo(from)>StackedLeaderSuppressYards+3f&&IsStackedLeaderElite(m,from))continue;
                } else if(!m.IsOnScreen||!IsPullableTrashAllowed(m))continue;
                candidates.Add(m);
            }
            // Keep original tier priority and intent cone. Never retry a blind blocked ray.
            var ranked=candidates.OrderByDescending(m=>IsLeaderElite(m)?3:IsEliteMinion(m)?2:IsHighValueTrash(m)?1:0)
                .ThenBy(m=>m.FloorCoordinate.XYDistanceTo(intent)).Take(64);
            foreach(var m in ranked) {
                var to=m.FloorCoordinate;
                float dx=to.X-from.X,dy=to.Y-from.Y,len=(float)Math.Sqrt(dx*dx+dy*dy);
                float r=Math.Min(3f,Math.Max(0.35f,GetMonsterRadiusBottom(m)))*0.8f;
                for(int probe=0;probe<3;probe++) {
                    int side=probe==0?0:probe==1?-1:1;
                    var edge=Hud.Window.CreateWorldCoordinate(to.X-dy/len*r*side,to.Y+dx/len*r*side,to.Z);
                    if(!IsWithinMaxSnapAngle(from,intent,edge,MaxSnapAngleDegrees))continue;
                    float candidateX, candidateY;
                    float direction=(float)Math.Atan2(edge.Y-from.Y,edge.X-from.X);
                    if(!TryProjectSpearRayOnScreen(from,direction,Math.Min(PullPlanMaximumAimYards,len),out candidateX,out candidateY))continue;
                    var ray=MapPullRayEnd(from,candidateX,candidateY,edge);
                    if(SpearPullRayBlocked(from,ray)
                        ||ComputeLineSafetyPenalty(from,ray)>=SimplePathRejectThreshold)continue;
                    aimX=candidateX;aimY=candidateY;marker=edge;targetAcd=m.AcdId;
                    return true;
                }
            }
            return false;
        }

        private float MapPullSafetyPenalty(IWorldCoordinate from,IWorldCoordinate to)
        {
            string state=MapPullCorridorState(from,to,MapPullClearance);
            if(state=="BlockedCandidate")return SimplePathRejectThreshold*2f;
            // Among otherwise equal eligible pulls, prefer the roomier straight angle.
            if(state=="ClearCandidate"&&MapPullBlocked(from,to,Math.Min(3f,MapPullClearance+0.5f)))return 1f;
            return 0f;
        }
        private IWorldCoordinate MapPullRayEnd(IWorldCoordinate from,float screenX,float screenY,IWorldCoordinate marker,
            float plannedContact = 0f)
        {
            var aim=GetScreenWorld(screenX,screenY);
            if(from==null||aim==null)return marker;
            float dx=aim.X-from.X,dy=aim.Y-from.Y,length=(float)Math.Sqrt(dx*dx+dy*dy);
            if(length<0.1f)return marker;
            float reach=plannedContact>0f?plannedContact:
                marker==null?length:Math.Max(1.5f,((marker.X-from.X)*dx+(marker.Y-from.Y)*dy)/length);
            reach=Math.Min(PullPlanMaximumReachYards,reach);
            return Hud.Window.CreateWorldCoordinate(from.X+dx/length*reach,from.Y+dy/length*reach,
                plannedContact>0f||marker==null?from.Z:marker.Z);
        }
        [System.Diagnostics.Conditional("S7O_ZB_PULL_DIAGNOSTICS")]
        private void TracePull(string kind, string details)
        {
#if S7O_ZB_PULL_DIAGNOSTICS
            try
            {
                Hud.TextLog.Log("s7o_ZB_AutoSnap_DoorwayDensity", kind
                    + " tick=" + Hud.Game.CurrentGameTick + ";world=" + Hud.Game.Me.WorldId
                    + ";" + details, false, true);
            }
            catch { }
#endif
        }

        [System.Diagnostics.Conditional("S7O_ZB_PULL_DIAGNOSTICS")]
        private void TraceDoorwayContact(IWorldCoordinate origin, IWorldCoordinate center, float contact, uint target)
        {
#if S7O_ZB_PULL_DIAGNOSTICS
            if (MapPullBlocked(origin, center, MapPullClearance))
                TracePull("DOORWAY_CONTACT", "target=" + target + ";center=blocked;rayContact=" + contact.ToString("0.00"));
#endif
        }

#if S7O_ZB_PULL_DIAGNOSTICS
        private void TracePullPlan(string result, PullPlan chosen, PullPlan ranked, PullPlan manual,
            int angles, int underMinimum, int safetyRejected, int minimumTrashBodies, bool repeat, bool mapAvailable)
        {
            TracePull("PLAN", "result=" + result + ";repeat=" + repeat + ";map=" + mapAvailable
                + ";angles=" + angles + ";underMinimum=" + underMinimum + ";safetyRejected=" + safetyRejected
                + ";trashMinimum=" + minimumTrashBodies
                + ";chosen=" + DescribePullPlan(chosen) + ";ranked=" + DescribePullPlan(ranked)
                + ";manual=" + DescribePullPlan(manual));
        }

        private static string DescribePullPlan(PullPlan plan)
        {
            return "valid:" + plan.Valid + ",target:" + (plan.Marker?.AcdId ?? 0)
                + ",packs:" + plan.PackHits + ",leaders:" + plan.LeaderHits + ",fresh:" + plan.FreshLeaderHits
                + ",minions:" + plan.MinionHits + ",highTrash:" + plan.HighTrashHits + ",trash:" + plan.TrashHits
                + ",completePack:" + plan.CompletePack + ",moveDensity:" + plan.PullDensity
                + ",clear:" + plan.ClearHits + ",peel:" + plan.PeelHits + ",blocked:" + plan.BlockedHits
                + ",anchorTravel:" + plan.LeaderTravel
                + ",leaderDist:" + plan.LeaderDistance.ToString("0.00") + ",ahead:" + plan.BodiesAheadOfLeader
                + ",coreOffset:" + plan.LeaderCoreOffset.ToString("0.00") + ",anchorFresh:" + plan.LeaderFresh + ",onScreen:" + plan.LeaderOnScreen
                + ",contact:" + plan.SafetyDistance.ToString("0.00") + ",safety:" + plan.Safety.ToString("0.00")
                + ",aimDegrees:" + (plan.ManualDeviation * 180 / Math.PI).ToString("0.00");
        }
#endif

        private void MapPullFeedback(string action,uint target,IWorldCoordinate point)
        {
            var status=MapPullStatus();if(status==null||point==null)return;
            try {_mapGet("feedback",new object[]{status["epoch"],"ZB_AutoSnap",action,target,point.X,point.Y,point.Z});}
            catch {_mapGet=null;_mapPlugin=null;}
        }
        private float ComputeLineSafetyPenalty(IWorldCoordinate fromWorld, IWorldCoordinate toWorld)
        {
            if (!UseGeometrySafety || fromWorld == null || toWorld == null || Hud?.Game == null) return 0f;

            EnsureGeometryBlockerSnapshot();

            float penalty = MapPullSafetyPenalty(fromWorld,toWorld);
            penalty += AccumulateBlockerPenalty(_cachedWallerBlockers, fromWorld, toWorld, EliteWallPenaltyWeight * 1.20f);
            penalty += AccumulateBlockerPenalty(_cachedPylonBlockers, fromWorld, toWorld, EliteWallPenaltyWeight * 0.95f);
            penalty += AccumulateBlockerPenalty(_cachedProjectileBlockers, fromWorld, toWorld, ObstaclePenaltyWeight * 1.10f);
            penalty += AccumulateUnsafeImpactPenalty(fromWorld, toWorld, SpearImpactUnsafePenaltyWeight);

            return penalty < 0f ? 0f : penalty;
        }

        private float ComputeHardBlockerPenalty(IWorldCoordinate fromWorld, IWorldCoordinate toWorld)
        {
            if (!UseGeometrySafety || fromWorld == null || toWorld == null || Hud?.Game == null) return 0f;

            EnsureGeometryBlockerSnapshot();

            float penalty = MapPullSafetyPenalty(fromWorld,toWorld);
            penalty += AccumulateBlockerPenalty(_cachedPylonBlockers, fromWorld, toWorld, EliteWallPenaltyWeight * 1.15f);
            penalty += AccumulateBlockerPenalty(_cachedWallerBlockers, fromWorld, toWorld, EliteWallPenaltyWeight * 1.35f);
            penalty += AccumulateBlockerPenalty(_cachedProjectileBlockers, fromWorld, toWorld, ObstaclePenaltyWeight * 1.25f);
            penalty += AccumulateUnsafeImpactPenalty(fromWorld, toWorld, SpearImpactUnsafePenaltyWeight * 1.15f);
            return penalty < 0f ? 0f : penalty;
        }

        private float AccumulateBlockerPenalty(List<BlockerCircle> collection, IWorldCoordinate fromWorld, IWorldCoordinate toWorld, float weight)
        {
            if (collection == null || collection.Count == 0 || fromWorld == null || toWorld == null) return 0f;

            float penalty = 0f;
            float ax = fromWorld.X;
            float ay = fromWorld.Y;
            float bx = toWorld.X;
            float by = toWorld.Y;
            float dx = bx - ax;
            float dy = by - ay;
            float len2 = dx * dx + dy * dy;
            if (len2 <= 0.001f) return 0f;

            for (int i = 0; i < collection.Count; i++)
            {
                BlockerCircle blocker = collection[i];
                float ox = blocker.X;
                float oy = blocker.Y;
                float radius = blocker.Radius;

                float tproj = ((ox - ax) * dx + (oy - ay) * dy) / len2;
                if (tproj < 0f) tproj = 0f;
                if (tproj > 1f) tproj = 1f;

                float px = ax + tproj * dx;
                float py = ay + tproj * dy;
                float ddx = ox - px;
                float ddy = oy - py;
                float dist = (float)Math.Sqrt(ddx * ddx + ddy * ddy);

                float safe = radius + BlockerSafetyMarginYards;
                if (dist >= safe) continue;

                float overlap = safe - dist;
                float alongFactor = 0.75f + (0.65f * tproj);
                float hardFactor = 1.0f;
                if (dist < Math.Max(0.60f, radius * 0.70f)) hardFactor = 2.20f;
                else if (dist < Math.Max(1.00f, radius * 0.95f)) hardFactor = 1.35f;

                penalty += weight * overlap * alongFactor * hardFactor;
                if (dist < Math.Max(0.35f, radius * 0.45f))
                    penalty += weight * 4.0f;
            }

            return penalty;
        }

        private void EnsureGeometryBlockerSnapshot()
        {
            int tick;
            try { tick = Hud.Game.CurrentGameTick; }
            catch { tick = int.MinValue; }

            if (_geometryBlockerSnapshotTick != int.MinValue && _geometryBlockerSnapshotTick == tick)
                return;

            _geometryBlockerSnapshotTick = tick;
            _cachedPylonBlockers.Clear();
            _cachedWallerBlockers.Clear();
            _cachedProjectileBlockers.Clear();
            _cachedSandWallBlockers.Clear();

            try
            {
                if (IncludePylonsAsPullBlockers && Hud?.Game?.Shrines != null)
                {
                    foreach (var shrine in Hud.Game.Shrines)
                    {
                        if (shrine == null || !shrine.IsPylon || shrine.FloorCoordinate == null) continue;
                        _cachedPylonBlockers.Add(new BlockerCircle
                        {
                            X = shrine.FloorCoordinate.X,
                            Y = shrine.FloorCoordinate.Y,
                            Radius = 2.35f,
                        });
                    }
                }

                bool needWaller = IncludeWallerAsPullBlockers;
                bool needProjectile = IncludeProjectileBlockingActors;
                if ((!needWaller && !needProjectile) || Hud?.Game?.Actors == null)
                    return;

                foreach (var actor in Hud.Game.Actors)
                {
                    if (actor == null || actor.FloorCoordinate == null) continue;
                    if (actor.CentralXyDistanceToMe > 145.0) continue;

                    if (needProjectile && actor.SnoActor != null
                        && (uint)actor.SnoActor.Sno == 3048u && !actor.IsDisabled)
                    {
                        float radius = actor.RadiusBottom;
                        if (!(radius > 0f && radius <= 30f)) radius = 2.5f;
                        _cachedSandWallBlockers.Add(MakeBlockerCircle(actor, radius));
                    }

                    if (needWaller && actor.SnoActor != null)
                    {
                        uint sno = (uint)actor.SnoActor.Sno;
                        bool waller = sno == 226296u || sno == 226808u || sno == 445916u;
                        if (!waller)
                        {
                            string code = actor.SnoActor.Code ?? actor.SnoActor.NameEnglish ?? actor.SnoActor.NameLocalized;
                            waller = !string.IsNullOrEmpty(code)
                                && code.IndexOf("waller", StringComparison.OrdinalIgnoreCase) >= 0;
                        }

                        if (waller)
                        {
                            var coordinate = actor.CollisionCoordinate ?? actor.FloorCoordinate;
                            if (coordinate != null)
                            {
                                float radius = Math.Max(2.0f, actor.RadiusScaled * 1.35f);
                                if (sno == 226808u || sno == 226296u)
                                    radius = Math.Max(radius, 3.25f);
                                _cachedWallerBlockers.Add(new BlockerCircle
                                {
                                    X = coordinate.X,
                                    Y = coordinate.Y,
                                    Radius = radius,
                                });
                            }
                        }
                    }

                    if (needProjectile && Hud?.Sno?.Attributes?.Blocks_Projectiles != null)
                    {
                        int blocks = actor.GetAttributeValueAsInt(Hud.Sno.Attributes.Blocks_Projectiles, 0, 0);
                        if (blocks > 0 && !actor.IsDisabled && !actor.IsOperated)
                            _cachedProjectileBlockers.Add(MakeBlockerCircle(actor, Math.Max(1.6f, actor.RadiusScaled * 1.20f)));
                    }
                }
            }
            catch
            {
                // Fail open for aim scoring if one host actor read is transiently invalid.
            }
        }

        private void ClearGeometryBlockerSnapshot()
        {
            _geometryBlockerSnapshotTick = int.MinValue;
            _cachedPylonBlockers.Clear();
            _cachedWallerBlockers.Clear();
            _cachedProjectileBlockers.Clear();
            _cachedSandWallBlockers.Clear();
        }

        private BlockerCircle MakeBlockerCircle(IActor actor, float radius)
        {
            var cc = actor.CollisionCoordinate ?? actor.FloorCoordinate;
            return new BlockerCircle
            {
                X = cc.X,
                Y = cc.Y,
                Radius = Math.Max(0.9f, radius),
            };
        }

        // =========================
        // MINIMAL SPEAR IMPACT MEMORY
        // =========================

        private void BeginSpearImpactProbe(int tick, IWorldCoordinate fromWorld, IWorldCoordinate targetWorld, uint targetAcdId)
        {
            try
            {
                _spearImpactProbe.Active = false;
                if (!EnableSpearImpactMemory || fromWorld == null || targetWorld == null) return;

                float dx = targetWorld.X - fromWorld.X;
                float dy = targetWorld.Y - fromWorld.Y;
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                if (dist < 18f) return;

                int windowTicks = MsToTicks(SpearImpactProbeWindowMs);
                _spearImpactProbe = new SpearImpactProbe
                {
                    Active = true,
                    CastTick = tick,
                    ExpireTick = tick + windowTicks,
                    FromX = fromWorld.X,
                    FromY = fromWorld.Y,
                    ToX = targetWorld.X,
                    ToY = targetWorld.Y,
                    DirX = dx / dist,
                    DirY = dy / dist,
                    Distance = dist,
                    TargetAcdId = targetAcdId,
                };
            }
            catch
            {
                _spearImpactProbe.Active = false;
            }
        }

        private void UpdateSpearImpactProbe(int tick)
        {
            try
            {
                if (!EnableSpearImpactMemory || !_spearImpactProbe.Active) return;
                if (tick > _spearImpactProbe.ExpireTick)
                {
                    _spearImpactProbe.Active = false;
                    return;
                }

                if (Hud?.Game?.Actors == null) return;

                foreach (var actor in Hud.Game.Actors)
                {
                    if (actor == null || actor.FloorCoordinate == null || actor.SnoActor == null) continue;
                    if (actor.CreatedAtInGameTick < _spearImpactProbe.CastTick - 2) continue;
                    if (!IsStrongAncientSpearImpactActor(actor)) continue;

                    float ix = actor.FloorCoordinate.X;
                    float iy = actor.FloorCoordinate.Y;
                    float rx = ix - _spearImpactProbe.FromX;
                    float ry = iy - _spearImpactProbe.FromY;
                    float proj = rx * _spearImpactProbe.DirX + ry * _spearImpactProbe.DirY;
                    if (proj < 6f) continue;
                    if (proj > _spearImpactProbe.Distance - SpearImpactMinShortfallYards) continue;

                    float lateral = Math.Abs(rx * _spearImpactProbe.DirY - ry * _spearImpactProbe.DirX);
                    if (lateral > 7.5f) continue;

                    if (HasPullableMonsterNear(ix, iy, SpearImpactUnsafeRadiusYards + 2.0f))
                        continue;

                    AddUnsafeImpactSample(ix, iy, tick);
                    _spearImpactProbe.Active = false;
                    return;
                }
            }
            catch
            {
                _spearImpactProbe.Active = false;
            }
        }

        private bool IsStrongAncientSpearImpactActor(IActor actor)
        {
            try
            {
                uint sno = (uint)actor.SnoActor.Sno;
                // Confirmed wall/collision visual from F11 debug: x1_Barbarian_AncientSpear_End_Explode = 365342.
                return sno == 365342u || sno == 365789u || sno == 365534u;
            }
            catch
            {
                return false;
            }
        }

        private bool HasPullableMonsterNear(float x, float y, float yards)
        {
            try
            {
                if (Hud?.Game?.AliveMonsters == null) return false;
                float r2 = yards * yards;
                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || m.FloorCoordinate == null) continue;
                    if (m.IsElite ? !IsEliteAllowed(m) : !IsPullableTrashAllowed(m)) continue;
                    float dx = m.FloorCoordinate.X - x;
                    float dy = m.FloorCoordinate.Y - y;
                    if ((dx * dx + dy * dy) <= r2) return true;
                }
            }
            catch { }
            return false;
        }

        private void AddUnsafeImpactSample(float x, float y, int tick)
        {
            try
            {
                int expire = tick + MsToTicks(SpearImpactMemoryMs);
                for (int i = _unsafeImpactSamples.Count - 1; i >= 0; --i)
                {
                    var s = _unsafeImpactSamples[i];
                    float dx = s.X - x;
                    float dy = s.Y - y;
                    if ((dx * dx + dy * dy) <= 9.0f)
                    {
                        _unsafeImpactSamples[i] = new UnsafeImpactSample { X = x, Y = y, ExpireTick = expire };
                        return;
                    }
                }

                if (_unsafeImpactSamples.Count >= 12)
                    _unsafeImpactSamples.RemoveAt(0);

                _unsafeImpactSamples.Add(new UnsafeImpactSample { X = x, Y = y, ExpireTick = expire });
            }
            catch { }
        }

        private void PruneUnsafeImpactSamples(int tick)
        {
            try
            {
                for (int i = _unsafeImpactSamples.Count - 1; i >= 0; --i)
                {
                    if (_unsafeImpactSamples[i].ExpireTick < tick)
                        _unsafeImpactSamples.RemoveAt(i);
                }
            }
            catch { }
        }

        private float AccumulateUnsafeImpactPenalty(IWorldCoordinate fromWorld, IWorldCoordinate toWorld, float weight)
        {
            if (!EnableSpearImpactMemory || fromWorld == null || toWorld == null || _unsafeImpactSamples.Count == 0) return 0f;

            float ax = fromWorld.X;
            float ay = fromWorld.Y;
            float bx = toWorld.X;
            float by = toWorld.Y;
            float dx = bx - ax;
            float dy = by - ay;
            float len2 = dx * dx + dy * dy;
            if (len2 <= 0.001f) return 0f;

            float penalty = 0f;
            float safe = Math.Max(2.0f, SpearImpactUnsafeRadiusYards);
            foreach (var sample in _unsafeImpactSamples)
            {
                float tproj = ((sample.X - ax) * dx + (sample.Y - ay) * dy) / len2;
                if (tproj < 0.03f || tproj > 0.96f) continue;

                float px = ax + tproj * dx;
                float py = ay + tproj * dy;
                float ddx = sample.X - px;
                float ddy = sample.Y - py;
                float dist = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                if (dist >= safe) continue;

                penalty += weight * (safe - dist) * (0.85f + tproj * 0.45f);
            }
            return penalty;
        }

        private int MsToTicks(int ms)
        {
            if (ms <= 0) return 1;
            int ticks = (int)Math.Ceiling(ms / 16.0);
            return ClampInt(ticks, 1, 600);
        }

        // =========================
        // INPUT + MARKERS
        // =========================

        private uint ResolveSpearTarget(bool unsafeSource, bool repeat, uint courseCorrectTarget,
            IWorldCoordinate markerWorld, float aimX, float aimY, bool failed)
        {
            if (unsafeSource) return 0;
            if (_nativePullPlanUsed) return _nativePlanTargetAcdId;
            if (repeat) return 0;
            return courseCorrectTarget != 0 ? courseCorrectTarget : FindMarkerTargetAcdId(markerWorld, aimX, aimY, failed);
        }

        private uint FindMarkerTargetAcdId(IWorldCoordinate markerWorld, float aimX, float aimY, bool failed)
        {
            try
            {
                if (Hud?.Game?.AliveMonsters == null) return 0;

                IMonster best = null;
                float bestScore = float.MaxValue;
                float worldSlack = Math.Max(MarkerCircleRadiusYards, CursorWorldRadiusYards) + 8f;

                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || m.FloorCoordinate == null) continue;

                    bool candidate = failed
                        ? m.IsElite
                        : (m.IsElite ? IsEliteAllowed(m) : IsPullableTrashAllowed(m));
                    if (!candidate) continue;

                    float sx;
                    float sy;
                    if (!TryGetScreen(m, out sx, out sy)) continue;

                    float screenDist = Dist(sx, sy, aimX, aimY);
                    float worldDist = markerWorld != null ? m.FloorCoordinate.XYDistanceTo(markerWorld) : float.MaxValue;

                    if (markerWorld != null && worldDist > worldSlack && screenDist > HitboxRadiusPx * 1.5f)
                        continue;

                    float score = (worldDist * 20f) + screenDist;
                    if (m.IsElite && IsLeaderElite(m)) score -= 5f;

                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = m;
                    }
                }

                return best != null ? (uint)best.AcdId : 0;
            }
            catch
            {
                return 0;
            }
        }

        private void TryUpdateTrackedMarkerWorld(uint acdId)
        {
            try
            {
                if (acdId == 0 || Hud?.Game?.AliveMonsters == null) return;

                foreach (var m in Hud.Game.AliveMonsters)
                {
                    if (m == null || !m.IsAlive || m.FloorCoordinate == null) continue;
                    if ((uint)m.AcdId != acdId) continue;
                    _markerWorld = m.FloorCoordinate;
                    return;
                }
            }
            catch { }
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        public void PaintWorld(WorldLayer layer)
        {
            if (!Enabled || Hud == null) return;
            if (!DrawCastMarker) return;
            if (layer != WorldLayer.Ground) return;
            if (!Hud.Game.IsInGame) return;

            int tick = Hud.Game.CurrentGameTick;
            if (_markerTargetAcdId != 0)
                TryUpdateTrackedMarkerWorld(_markerTargetAcdId);

            if (_markerWorld == null || tick > _markerUntilTick) return;

            float radius = MarkerCircleRadiusYards > 0 ? MarkerCircleRadiusYards : CursorWorldRadiusYards;
            _circleGreen.Radius = radius;
            _circleRed.Radius = radius;

            float phase = (tick - _markerStartTick) / 12f;
            float pulse = (float)(0.5 + 0.5 * Math.Sin(phase * 2.0 * Math.PI));
            float dotRadius = 0.9f + pulse * 1.9f;
            _dotGreen.Radius = dotRadius;
            _dotRed.Radius = dotRadius;

            if (_markerFailed)
            {
                _circleRed.Paint(null, _markerWorld, null);
                _dotRed.Paint(null, _markerWorld, null);
            }
            else
            {
                _circleGreen.Paint(null, _markerWorld, null);
                _dotGreen.Paint(null, _markerWorld, null);
            }
        }

        // =========================
        // RUNTIME HELPERS
        // =========================





        private bool IsVirtualKeyDown(int virtualKey)
        {
            try { return Hud?.Input != null && Hud.Input.IsKeyDown((Keys)virtualKey); }
            catch { return false; }
        }

        private IPlayerSkill FindSpearSkill()
        {
            var skills = Hud.Game.Me?.Powers?.CurrentSkills;
            if (skills == null) return null;

            uint spearSno = Hud.Sno.SnoPowers.Barbarian_AncientSpear.Sno;
            foreach (var skill in skills)
                if (skill?.SnoPower?.Sno == spearSno) return skill;
            return null;
        }

        private bool WaitForWhirlwindStartupExit(long nowMs, AnimSnoEnum nativeAnimation)
        {
            if (_pausedWhirlwind == null || nowMs - _castStartedMs >= WhirlwindStartupHandoffMs)
                return false;

            string animation = nativeAnimation.ToString();
            if (animation.IndexOf("whirlwind_start", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _waitingOnWhirlwindStart = true;
            }
            return _waitingOnWhirlwindStart && animation.IndexOf("whirlwind", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasSpearFury(float available, float required)
        {
            return float.IsNaN(required) || float.IsInfinity(required)
                || required <= 0f || available + 0.01f >= required;
        }

        private static bool IsFuriousChargeMoving(AnimSnoEnum animation)
        {
            switch (animation)
            {
                case AnimSnoEnum._barbarian_male_1hs_furious_charge_loop:
                case AnimSnoEnum._barbarian_male_stf_furious_charge_loop:
                case AnimSnoEnum._barbarian_male_2ht_furious_charge_loop:
                case AnimSnoEnum._barbarian_male_1ht_furious_charge_loop:
                case AnimSnoEnum._barbarian_female_1hs_furious_charge_loop:
                case AnimSnoEnum._barbarian_female_1ht_furious_charge_loop:
                case AnimSnoEnum._barbarian_female_2ht_furious_charge_loop:
                case AnimSnoEnum._barbarian_female_1hs_furious_charge_loop_cannibal:
                    return true;
                default:
                    return false;
            }
        }

        private bool CheckSpearReadiness(IPlayerSkill skill, long nowMs)
        {
            var me = Hud.Game.Me;
            float fury = me.Stats.ResourceCurFury;
            float required = GetSpearFuryCost(skill);
            string reason = IsFuriousChargeMoving(me.Animation) ? "charge"
                : skill.IsOnCooldown ? "cooldown"
                : HasSpearFury(fury, required) ? null : "fury";
            if (reason == null) return true;
            TracePull("CAST_WAIT", "reason=" + reason);

            // No input was sent. Recheck shortly while the same physical hold continues.
            if (_spearHeldSinceMs >= 0)
                _nextSpearRepeatMs = Math.Min(_nextSpearRepeatMs, nowMs + SpearRepeatRecheckMs);
            return false;
        }

        private static float GetSpearFuryCost(IPlayerSkill skill)
        {
            try { return skill.GetResourceRequirement(); }
            catch { return skill.ResourceCost; }
        }

        private static bool IsUiVisible(IUiElement element)
        {
            try
            {
                if (element == null) return false;
                element.Refresh();
                return element.Visible;
            }
            catch { return false; }
        }

        private void RegisterTextInputBlocker(string path)
        {
            try
            {
                IUiElement element = Hud.Render.RegisterUiElement(path, null, null);
                if (element != null) _textInputBlockers.Add(element);
            }
            catch { }
        }

        private bool IsTextInputContextOpen()
        {
            if (IsUiVisible(_chatEdit)) return true;
            for (int i = 0; i < _textInputBlockers.Count; i++)
                if (IsUiVisible(_textInputBlockers[i])) return true;
            return false;
        }

        private bool CanRun() => GetSpearRunBlock() == null;

        private string GetSpearRunBlock()
        {
            if (!Hud.Window.IsForeground) return "foreground";
            if (!Hud.Game.IsInGame || Hud.Game.IsLoading) return "loading-or-out-of-game";
            if (Hud.Game.Me == null || Hud.Game.Me.IsDead) return "no-player-or-dead";
            if (IsTextInputContextOpen()) return "text-input";
            if (IsUiVisible(_urshiConversationMain) || IsUiVisible(_urshiGemPane)) return "urshi";
            if (Hud.Inventory?.InventoryMainUiElement?.Visible == true) return "inventory";
            if (IsUiVisible(Hud.Render.WorldMapUiElement) || IsUiVisible(Hud.Render.ActMapUiElement)) return "map";
            return null;
        }

        private void HardCleanup()
        {
            ResetTransientState(false, "exception");
        }

        private void ClearPendingCastOnly(bool resume = true, bool deferWhirlwind = false)
        {
            ReleaseSyntheticInput();
            RestoreOwnedCursor();
            if (!deferWhirlwind) FinishWhirlwindPause(resume);
            ClearPendingCastState();
        }

        private void ClearPendingCastState()
        {
            _castPhase = CastPhase.Idle;
            _spearRetryAimTick = -1;
            _pendingSpearRepeat = false;
            _waitingOnWhirlwindStart = false;
            _nativePlanTargetAcdId = 0;
            _nativePlanSafetyDistance = 0f;
            _castPhaseDeadlineMs = 0;
            _castStartedMs = 0;
            _pendingMarkerWorld = null;
            _pendingMapRayEnd = null;
            _pendingManualAim = false;
            _pendingMarkerTargetAcdId = 0;
            _pendingMarkerFailed = false;
            _nativePullPlanUsed = false;
            _savedCursorX = 0f;
            _savedCursorY = 0f;
            _cursorRestorePending = false;
            _castingNow = false;
        }

        private void ResetTransientState(bool resetHotkeyState, string reason, bool deferWhirlwind = false)
        {
            if (resetHotkeyState)
                _hotkeyDownLatched = IsHotkeyPhysicallyDownNative();
            System.Threading.Interlocked.Exchange(ref _hotkeyPressedEvent, 0);
            System.Threading.Interlocked.Exchange(ref _hotkeyReleasedEvent, 0);

            _lastObservedGameTick = -1;
            ClearGeometryBlockerSnapshot();

            StopSpearHold(reason);
            _lastSpearInputTick = -1;
            _checkAreaWhirlwindResume = deferWhirlwind;
            ClearPendingCastOnly(false, deferWhirlwind);

            _markerWorld = null;
            _markerTargetAcdId = 0;
            _markerStartTick = 0;
            _markerUntilTick = 0;
            _markerFailed = false;
            ClearEliteCourseCorrectionCache();
            _spearImpactProbe.Active = false;
            if (resetHotkeyState)
                _unsafeImpactSamples.Clear();

            if (resetHotkeyState)
                _spearKey = ActionKey.Unknown;

        }


        private IWorldCoordinate GetScreenWorld(float x, float y)
        {
            try { return Hud.Window.CreateScreenCoordinate(x, y).ToWorldCoordinate(); }
            catch { return null; }
        }

        private bool SafeMouseMove(float x, float y)
        {
            float w = 1920f;
            float h = 1080f;
            try { w = Hud.Window.Size.Width; h = Hud.Window.Size.Height; } catch { }
            if (w <= 0) w = 1920f;
            if (h <= 0) h = 1080f;

            if (x < 0) x = 0;
            if (y < 0) y = 0;
            if (x > w - 1) x = w - 1;
            if (y > h - 1) y = h - 1;

            try
            {
                long screenX = (long)Math.Round(x) + Hud.Window.Offset.X;
                long screenY = (long)Math.Round(y) + Hud.Window.Offset.Y;
                if (screenX < int.MinValue || screenX > int.MaxValue
                    || screenY < int.MinValue || screenY > int.MaxValue)
                    return false;
                return SetCursorPos((int)screenX, (int)screenY);
            }
            catch
            {
                return false;
            }
        }

        private bool IsWithinWindow(float x, float y)
        {
            try
            {
                var w = Hud.Window.Size.Width;
                var h = Hud.Window.Size.Height;
                return x >= 0 && y >= 0 && x < w && y < h;
            }
            catch
            {
                return true;
            }
        }

        private bool TryGetScreen(IMonster m, out float x, out float y)
        {
            x = 0f;
            y = 0f;
            try
            {
                var sc = m.ScreenCoordinate;
                if (sc != null)
                {
                    x = sc.X;
                    y = sc.Y;
                    return true;
                }

                var tsc = m.FloorCoordinate.ToScreenCoordinate();
                x = tsc.X;
                y = tsc.Y;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static float Dist(float ax, float ay, float bx, float by)
        {
            float dx = ax - bx;
            float dy = ay - by;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        private static Keys KeyToWinKeys(Key k)
        {
            if (string.Equals(k.ToString(), "Space", StringComparison.Ordinal))
                return Keys.Space;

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
                case Key.LeftBracket: return Keys.OemOpenBrackets;
                case Key.RightBracket: return Keys.OemCloseBrackets;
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

        private bool IsHotkeyPhysicallyDownNative()
        {
            try
            {
                Keys k = KeyToWinKeys(Hotkey);
                if (k == Keys.None)
                    return false;

                return Hud?.Input != null && Hud.Input.IsKeyDown(k);
            }
            catch
            {
                return false;
            }
        }

        // =========================
        // NATIVE ATTRIBUTE HELPERS
        // =========================

        private bool IsNativeKnockbackImmune(IMonster m)
        {
            if (m == null || Hud?.Sno?.Attributes == null) return false;

            try
            {
                var immune = m.GetAttributeValueAsInt(Hud.Sno.Attributes.Immune_To_Knockback, 0, 0);
                if (immune > 0) return true;
            }
            catch { }

            try
            {
                var weight = m.GetAttributeValue(Hud.Sno.Attributes.Knockback_Weight, 0, -1.0f);
                if (weight >= 0.0 && weight <= 0.001) return true;
            }
            catch { }

            return false;
        }

        private static bool HasAffix(IMonster m, MonsterAffix affix)
        {
            try
            {
                var list = m.AffixSnoList;
                if (list == null) return false;
                foreach (var a in list)
                {
                    if (a != null && a.Affix == affix)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsShieldingActive(IMonster m)
        {
            try { return m != null && m.Invulnerable; }
            catch { return false; }
        }

        private static bool IsKnownUnpullableFamily(IMonster m)
        {
            var sm = m?.SnoMonster;
            if (sm == null) return false;

            var code = sm.Code ?? string.Empty;
            var english = sm.NameEnglish ?? string.Empty;
            var localized = sm.NameLocalized ?? string.Empty;

            return ContainsAny(code,
                    "armaddon", "armadon", "gorgor", "gogor", "mallet", "malletlord",
                    "hellhide", "tremor", "hellhidetremor")
                || ContainsAny(english,
                    "Armaddon", "Armadon", "Gorgor", "Gogor", "Mallet", "Mallet Lord",
                    "Hellhide", "Tremor", "Hellhide Tremor")
                || ContainsAny(localized,
                    "Armaddon", "Armadon", "Gorgor", "Gogor", "Mallet", "Mallet Lord",
                    "Hellhide", "Tremor", "Hellhide Tremor");
        }

        private static bool ContainsAny(string s, params string[] tokens)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (var t in tokens)
                if (s.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

    }
}
