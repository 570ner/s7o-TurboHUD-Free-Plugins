using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    // Optional input owners yield before a wanted pickup takes the cursor.
    // AutoLoot has no dependency on any module implementing this contract.
    public interface IS7oAutoLootInputHandoff
    {
        void PauseForAutoLootPickup();
        void StopForAutoLootUrshiHandoff();
    }

    // Optional owners can protect an in-flight cast or immediate safety escape from pickup takeover.
    // Separate from the existing handoff so older modules require no changes.
    public interface IS7oAutoLootPickupGuard
    {
        bool CanYieldForAutoLootPickup { get; }
    }

    // GR reward handoff: native count/shard cues win first, with the proven 4s fallback retained for missed observations.
    public class s7o_AutoLoot : BasePlugin, IAfterCollectHandler, IItemPickedHandler, IItemLocationChangedHandler, INewAreaHandler, IMonsterKilledHandler
    {
        public const int DefaultNormalPickupRangeYards = 10;
        public const int DefaultEventPickupRangeYards = 40;
        public const int MinNormalPickupRangeYards = 3;
        public const int MaxNormalPickupRangeYards = 30;
        public const int MinEventPickupRangeYards = 10;
        public const int MaxEventPickupRangeYards = 120;

        private const int MovingPickupRangeCapYards = 5;
        // GR rewards can remain visible while Zei-range positioning leaves the hero
        // well outside the normal event radius. A direct item click lets Diablo's
        // pathfinder approach the reward; this envelope is post-Rift-only.
        private const int PostRiftApproachRangeYards = 80;
        private const int LootBurstMonsterBlockYards = 45;
        private const int LootBurstThreshold = 8;
        private const int LootBurstLatchMs = 5000;
        // Confirm that the guardian reward set stays empty across delayed native
        // drop frames before returning to ordinary pickup range.
        private const int NephalemRiftRewardEmptyConfirmMs = 250;
        private const int NormalDelayMs = 80;
        private const int CursorRestoreDelayMs = 15;
        private const int CursorRestoreExpireMs = 250;
        // Native pickup/location confirmation arrived within 183 ms in the
        // validation logs. This is only a same-seed fallback watchdog; other
        // candidates remain immediately available to the normal selector.
        private const int PickupAcknowledgeMs = 200;
        private const int HazardHoverMaxCollections = 8;
        private const int CleanupDelayMs = 25;
        private const int CleanupFarMoveDelayMs = 220;
        private const int SpecialCleanupDelayMs = 55;
        private const int SpecialCleanupFarMoveDelayMs = 180;
        private const int StackedLootDelayMs = 22;
        private const int StackedLootSkipMs = 75;
        private const int StackedLootRotationMemoryMs = 650;
        private const int StackedHoverMaxProbes = 8;
        private const int StackedHoverExpireMs = 250;
        private const float StackedLootScreenRadiusPx = 22f;
        private const float StackedLootWorldRadiusYards = 1.8f;

        // Same proven 1920x1080 no-click regions used by HUD Menu AutoSnap and ZDH.
        // Uniform scaling preserves UI size; left/center/right anchoring preserves placement on ultrawide windows.
        private const float ClickGuardReferenceWidth = 1920f;
        private const float ClickGuardReferenceHeight = 1080f;
        private static readonly RectangleF[] ClickGuardRects1920x1080 =
        {
            new RectangleF(116f, 11f, 76f, 71f),
            new RectangleF(34f, 57f, 58f, 61f),
            new RectangleF(871f, 2f, 179f, 21f),
            new RectangleF(1644f, 23f, 60f, 26f),
            new RectangleF(1816f, 120f, 25f, 15f),
            new RectangleF(1863f, 363f, 31f, 29f),
            new RectangleF(8f, 973f, 85f, 80f),
            new RectangleF(315f, 893f, 1289f, 187f),
            new RectangleF(1754f, 961f, 157f, 83f),
        };
        private const int MovementSampleMs = 90;
        private const float MovementThresholdYards = 0.22f;
        private const int MaxAttempts = 8;
        private const int MaterialFastClicksBeforeRecovery = 2;
        private const int ItemRecoveryMaxWatches = 256;
        private const int ItemRecoveryMaxProbes = 3;
        private const int ItemRecoveryMaxConfirmedClicks = 2;
        private const int ItemRecoveryWatchdogMs = 250;
        private const int StuckRetryCooldownMs = 6000;
        private const int StuckResyncMoveMinMs = 180;
        private const int StuckResyncMoveMaxMs = 650;
        private const int StuckResyncPickupHoldMs = 200;
        private const int StuckResyncVerifyMs = 260;
        private const int MaterialSelectionMissesBeforeResync = 2;
        private const int UiSafeClickMissesBeforeResync = 2;
        private const float UiSafeClickResyncStepYards = 6.0f;
        private const float StuckResyncApproachStepYards = 3.25f;
        private const float StuckResyncOvershootYards = 1.75f;
        private const float StuckResyncSideYards = 0.9f;
        private const float StuckResyncHazardYards = 8f;
        private const int NoSpacePickupRetryCooldownMs = 1800;
        private const int ProtectedChestBlockYards = 45;
        private const int ProtectedChestRiskYards = 16;
        private const int VisionFightBlockYards = 70;
        private const int GoblinPackMinCount = 2;
        private const int GoblinPackBlockYards = 120;
        private const int GoblinPackClearMs = 2000;
        private const int UrshiRiskYards = 16;
        private const int CleanupMonsterBlockYards = 45;
        private const double PostRiftDamagePauseHealthPct = 75.0;
        private const double PostRiftDamageResumeHealthPct = 80.0;
        private const int PostRiftDamageQuietMs = 750;
        private const int UrshiPanelRecoveryWindowMs = 2200;
        private const int UrshiPanelConfirmDelayMs = 60;
        private const int UrshiRiskClickDelayMs = 70;
        private const int UrshiRiskHoverRetryMs = 22;
        private const int UrshiRiskMaxCycleAttempts = 12;
        private const int UrshiRiskRetryCooldownMs = 450;
        private const int UrshiRiskRotateItemMs = 120;
        private const int UrshiSpaceRetryMs = 70;
        // Accidental Urshi clicks can advance through conversation before the gem pane appears.
        // Keep recovery bounded, but leave enough Space attempts to close the full UI chain.
        private const int UrshiSpaceMaxAttempts = 6;
        private const int UrshiProblemItemMisclickLimit = 5;
        private const int UrshiPortalCancelRetryMs = 120;
        private const int UrshiPortalCancelMaxAttempts = 3;
        private const int UrshiPortalArbitrationMs = 180;
        private const int UrshiPortalFollowupMs = 700;
        private const int UrshiProblemItemSuppressMs = 1800;
        private const int UrshiFallbackRetryDelayMs = 70;
        private const int UrshiFallbackWindowMs = 2200;
        private const int UrshiFallbackMaxTries = 8;
        private const int AutoUrshiHandoffFallbackMs = 4000;
        private const int AutoUrshiLegendaryRewardMinObserved = 10;
        private const int AutoUrshiTalkClickDelayMs = 700;
        private const int AutoUrshiTalkMaxAttempts = 16;
        private const int AutoUrshiTalkRetryCooldownMs = 8000;
        private const int AutoUrshiTalkHoverSettleMs = 70;
        private const int AutoUrshiTalkProbeRetryMs = 20;
        private const float AutoUrshiClickClearancePx = 32f;
        private const int AutoUrshiRecentTalkLootCancelWindowMs = 1800;
        private const int AutoUrshiTalkLootCancelRetryMs = 70;
        private const int AutoUrshiTalkLootCancelMaxAttempts = 3;
        private const float AutoUrshiFarLootRiskYards = 55f;

        private const float AutoUrshiReturnMinClickYards = 2f;
        private const double AutoUrshiMobilityMinYards = 14, AutoUrshiMobilityStopYards = 6;
        private const int AutoUrshiFastCastTimeoutMs = 350;

        private const float AutoUrshiUnknownApproachMaxYards = 120f;
        private const int AutoUrshiReturnClickDelayMs = 120;
        private const int AutoUrshiReturnMaxClicks = 10;
        private const int AutoUrshiApproachStallMs = AutoUrshiTalkClickDelayMs * 2;
        private const float AutoUrshiApproachProgressYards = 1.0f;
        private const int DroppedItemIgnoreMs = 20000;
        private const int DroppedItemVisibilityGraceMs = 500;
        private const int CleanupStuckIgnoreMs = 8000;
        private const int BlockedCleanupLootRouteMs = 1000;
        private const uint RamaladniGiftSno = 1844495708;
        private const uint PetrifiedScreamSno = 1051857800;
        private const uint AngelicCrucibleSno = 2410396267u;
        private const uint WhisperLowSno = 685356142;
        private const uint WhisperHighSno = 1141915165;

        private static readonly ActorSnoEnum[] NoSpaceActors =
        {
            ActorSnoEnum._crafting_assortedparts_05,
            ActorSnoEnum._crafting_magic_05,
            ActorSnoEnum._crafting_rare_05,
            ActorSnoEnum._crafting_legendary_05,
            ActorSnoEnum._crafting_looted_reagent_05,
            ActorSnoEnum._craftingreagent_legendary_set_borns_x1,
            ActorSnoEnum._craftingreagent_legendary_set_cains_x1,
            ActorSnoEnum._craftingreagent_legendary_set_demon_x1,
            ActorSnoEnum._craftingreagent_legendary_set_hallowed_x1,
            ActorSnoEnum._craftingreagent_legendary_set_captaincrimsons_x1,
            ActorSnoEnum._demonorgan_skeletonking_x1,
            ActorSnoEnum._demonorgan_ghom_x1,
            ActorSnoEnum._demonorgan_siegebreaker_x1,
            ActorSnoEnum._demonorgan_diablo_x1,
        };

        private static readonly ActorSnoEnum[] PlanActors =
        {
            ActorSnoEnum._craftingplan_smith_drop,
            ActorSnoEnum._craftingplan_jeweler_drop,
            ActorSnoEnum._craftingplan_smith_drop_soulbound,
            ActorSnoEnum._craftingplan_mystic_transmog_drop,
            ActorSnoEnum._craftingplan_mystic_transmog_drop_bound,
        };

        private readonly Dictionary<int, int> _attempts = new Dictionary<int, int>();
        private readonly Dictionary<int, long> _retryAfterMs = new Dictionary<int, long>();
        private readonly Dictionary<int, long> _pickupAcknowledgeUntilMs = new Dictionary<int, long>();
        private readonly Dictionary<int, DropSuppress> _droppedSuppress = new Dictionary<int, DropSuppress>();
        private readonly Dictionary<int, long> _cleanupStuckIgnoreUntilMs = new Dictionary<int, long>();
        private readonly Dictionary<int, long> _stackedLootSkipUntilMs = new Dictionary<int, long>();
        private enum StuckResyncPhase : byte { None, WaitForIdle, HoldPickup, Verify }

        private readonly HashSet<int> _stuckResyncUsedSeeds = new HashSet<int>();
        private int _pendingStuckResyncSeed;
        private bool _pendingStuckResyncSelectionRetry;
        private bool _pendingStuckResyncUiBlocked;
        private int _stuckResyncActiveSeed;
        private bool _stuckResyncSelectionRetry;
        private StuckResyncPhase _stuckResyncPhase;
        private int _stuckResyncMoveGameTick;
        private uint _stuckResyncWorld;
        private float _stuckResyncOriginX, _stuckResyncOriginY;
        private int _stuckResyncOffsetX, _stuckResyncOffsetY, _stuckResyncWidth, _stuckResyncHeight;
        private long _stuckResyncReadyMs;
        private long _stuckResyncDeadlineMs;
        private bool _stuckResyncHasRestorePoint;
        private NativePoint _stuckResyncRestorePoint;
        private long _lastStackedLootClickMs;
        private int _lastStackedLootClickX;
        private int _lastStackedLootClickY;
        private readonly Dictionary<int, int> _urshiMisclicksBySeed = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _urshiFallbackTriesBySeed = new Dictionary<int, int>();
        private IUiElement _urshiGemPane;
        private IUiElement _urshiConversationMain;
        private IUiElement _chatEditLine;
        private IUiElement _skillPaneSkillsList;
        private IUiElement _vendorMainPage;
        private IUiElement _shopMainPanel;
        private IUiElement _scriptedSequenceDialog;
        private long _lastClickMs;
        private long _urshiArmedUntilMs;
        private long _nextUrshiRiskClickMs;
        private long _urshiRiskHoverDeadlineMs;
        private int _urshiRiskHoverSeed;
        private int _urshiRiskHoverX;
        private int _urshiRiskHoverY;
        // Urshi probes observe a fresh native tick; only confirmed eligible items authorize clicks.
        private int _urshiRiskHoverTick;
        private uint _urshiRiskHoverWorld;
        private int _urshiRiskHoverOffsetX, _urshiRiskHoverOffsetY;
        private int _urshiRiskHoverWidth, _urshiRiskHoverHeight;
        private NativePoint _urshiRiskHoverRestorePoint;
        private bool _urshiRiskHoverRestore;
        private long _nextUrshiSpaceMs;
        private int _lastClickSeed;
        private int _lootProgressSerial;
        private long _lastLootProgressMs;
        private int _lastRetryRefreshSerial;
        private int _materialSelectionMisses;
        private int _materialSelectionMissProgressSerial = -1;
        private int _materialResyncProgressSerial = -1;
        private long _lastMaterialSelectionMissMs;
        private int _uiBlockedSeed;
        private int _uiBlockedMisses;
        private long _lastUiBlockedMissMs;
        private int _lastVisibleEligibleLootCount;
        private int _urshiArmedSeed;
        private int _urshiSpaceAttempts;
        private int _urshiFallbackSeed;
        private long _urshiFallbackUntilMs;
        private int _genericUrshiRecoverySeed;
        private long _genericUrshiRecoveryUntilMs;
        private int _urshiPortalCancelAttempts;
        private int _accidentalUrshiRecoverySeed;
        private long _accidentalUrshiRecoveryUntilMs;
        private long _accidentalUrshiPortalWatchUntilMs;
        private bool _accidentalUrshiRecoveryArmed;
        private bool _autoUrshiUnsafeHandoffRecoveryActive;
        private bool _accidentalUrshiHasClickPoint;
        private int _accidentalUrshiClickX;
        private int _accidentalUrshiClickY;
        private long _nextAutoUrshiTalkMs;
        private long _autoUrshiTalkCooldownUntilMs;
        private long _autoUrshiHoverClickAtMs;
        private int _autoUrshiHoverTick;
        private int _autoUrshiTalkAttempts;
        private int _autoUrshiHoverX;
        private int _autoUrshiHoverY;
        private bool _autoUrshiTalkDone;
        private bool _autoUrshiHandoffCommitted;
        private bool _autoUrshiMobilityHandoffLocked;
        private bool _autoUrshiGemHandoffActive;
        private bool _autoUrshiHandoffPortalObserved;
        private bool _autoUrshiHandoffTransformObserved;
        private long _autoUrshiRecentTalkOpenedUntilMs;
        private int _autoUrshiTalkLootCancelAttempts;
        private long _nextAutoUrshiTalkLootCancelMs;
        private bool _autoUrshiHasRestorePoint;
        private NativePoint _autoUrshiRestorePoint;
        private long _postRiftCleanupStartedMs;
        private long _autoUrshiRewardGateStartedMs;
        private readonly HashSet<int> _autoUrshiObservedLegendarySeeds = new HashSet<int>();
        private int _autoUrshiObservedLegendaryRewardCount;
        private bool _autoUrshiBloodShardRewardObserved;
        public bool WaitForBloodShards { get; set; }
        
        private int _pouchTick = -1;
        private bool _pouchFull;
        private bool PouchFull()
        {
            int tick=Hud.Game.CurrentGameTick;
            if(tick!=_pouchTick || tick<0)
            {
                long balance,cap;
                _pouchFull=ReadShardPouch(out balance,out cap) && balance>=cap;
                _pouchTick=tick;
                
            }
            return _pouchFull;
        }
        private bool CompleteRewardMode
        {
            get { return WaitForBloodShards && _talkToUrshiAfterLoot && !_autoUrshiTalkDone && _postRiftCleanupStartedMs != 0 && !PouchFull(); }
        }

        private uint _autoUrshiNavigationWorldId;
        private int _autoUrshiReturnProbeTick;
        private int _autoUrshiReturnProbeX;
        private int _autoUrshiReturnProbeY;
        private long _autoUrshiReturnProbeMs;
        private bool _autoUrshiHasLastSeenWorld;
        private float _autoUrshiLastSeenX;
        private float _autoUrshiLastSeenY;
        private float _autoUrshiLastSeenZ;
        private long _autoUrshiLastSeenMs;
        private long _nextAutoUrshiReturnMs;
        private int _autoUrshiReturnClicks;
        private int _autoUrshiRejectedReturnProbes;
        private bool _autoUrshiReturning;
        private bool _autoUrshiActorPathActive;
        private long _urshiRetryUntil, _urshiRetryAt;
        private bool _urshiWalkingCast;
        private bool _urshiAimReplanned, _urshiRetryUsed, _urshiRetryPending;
        private int _urshiRushCharges = -1;
        private IWorldCoordinate _urshiProbeOrigin;
        private bool _autoUrshiMapHoverBlocked;
        private bool _autoUrshiApproachAborted;
        private long _autoUrshiApproachSampleMs;
        private bool _autoUrshiStallFallbackUsed;
        private float _autoUrshiApproachSampleX;
        private float _autoUrshiApproachSampleY;
        private float _autoUrshiApproachBestGoalDistance;
        private bool _autoUrshiApproachHasGoalDistance;
        private bool _cleanupLatched;
        private uint _confirmedPostRiftWorld;
        private double _postRiftPreviousHealthPct = double.NaN;
        private long _postRiftDamagePauseUntilMs;
        private bool _nephalemRiftRewardPending;
        private bool _nephalemRiftRewardObserved;
        private bool _nephalemRiftRewardLootSeen;
        private long _nephalemRiftRewardEmptySinceMs;
        private long _nephalemRiftRewardLastNewFloorItemMs;
        private readonly HashSet<int> _nephalemRiftRewardSeenFloorSeeds = new HashSet<int>();
        private bool _lastCleanupClickFar;
        private int _wideCleanupCommittedSeed;
        private bool _enabled;
        private bool _paused;
        private bool _talkToUrshiAfterLoot;
        private int _normalPickupRangeYards = DefaultNormalPickupRangeYards;
        private int _eventPickupRangeYards = DefaultEventPickupRangeYards;
        private bool _primals = true, _ancients = true, _legendaries = true, _gems = true, _gifts = true, _screams = true, _trash, _materials = true, _deathsBreath;
        private uint _lastAreaSno;
        private bool _areaIsTown;
        private bool _goblinPackPaused;
        private long _goblinFreeSinceMs;
        private readonly HashSet<uint> _unopenedProtectedRewardChestAnnIds = new HashSet<uint>();
        private long _lootBurstCleanupUntilMs;
        private long _lastMovementSampleMs;
        private float _lastPlayerX;
        private float _lastPlayerY;
        private bool _playerMoving;
        private bool _deathSuspended;
        private bool _townSuspended;
        private bool _pendingCursorRestore;
        private NativePoint _pendingCursorPoint;
        private NativePoint _lastIssuedPickupCursorPoint;
        private bool _hasIssuedPickupCursorPoint;
        private NativePoint _pendingCursorOwnedPoint;
        private bool _pendingCursorHasOwnedPoint;
        private bool _pendingCursorRestoreNeedsOwnership;
        private uint _pendingCursorRecoveryWorld, _pendingCursorRecoveryArea;
        private int _pendingCursorRecoveryOffsetX, _pendingCursorRecoveryOffsetY, _pendingCursorRecoveryWidth, _pendingCursorRecoveryHeight;
        private long _pendingCursorRestoreAtMs;
        private long _pendingCursorRestoreExpireMs;
        private int _hazardHoverSeed;
        private long _hazardHoverInputExpireMs; // Ownership watchdog only; pickup probes keep their original cadence.
        private int _hazardHoverProbe;
        private bool _hazardHoverHasRestorePoint;
        private NativePoint _hazardHoverRestorePoint;
        private int _materialHoverSeed;
        private int _materialHoverX;
        private int _materialHoverY;
        private long _materialHoverExpireMs;
        private bool _materialHoverHasRestorePoint;
        private NativePoint _materialHoverRestorePoint;
        private int _materialLiftFallbackSeed;
        private int _materialProbeSeed, _materialProbeIndex, _materialProbeTick;
        private int _materialOverlapSeed;
        private int _materialOverlapChecks;
        private int _ultrawideStackedHoverSeed;
        private int _ultrawideStackedHoverX;
        private int _ultrawideStackedHoverY;
        private int _ultrawideStackedHoverProbe;
        private int _ultrawideStackedHoverTick;
        private long _ultrawideStackedHoverExpireMs;
        // Native item recovery handles gear after one failed fast click, materials after
        // two. Urshi-only hover stays separate. Watches survive range/offscreen exits
        // and attempt resets, so a persistent floor item never regains blind retries.
        private sealed class ItemRecoveryWatch
        {
            public uint Ann, Acd;
            public int LastClickTick, FastClicks, ConfirmedClicks, AbsentTicks;
            public bool Required;
            public long UrshiWindowAt, UrshiLastRequestAt;
            public int UrshiProgressSerial, UrshiRequests;
            public float UrshiRequestX, UrshiRequestY;
            public bool UrshiMovementOffered;
            public int UrshiHoverMisses,UrshiHoverTick;public long UrshiHoverAt;
        }
        private int _urshiMovementTargetSeed;
        private uint _urshiMovementTargetAnn, _urshiMovementTargetAcd;
        private long _urshiMovementTargetUntilMs;
        private readonly Dictionary<int, ItemRecoveryWatch> _itemRecoveryWatches = new Dictionary<int, ItemRecoveryWatch>();
        private readonly List<int> _itemRecoveryRetire = new List<int>();
        private int _itemRecoveryWatchTick = int.MinValue;
        private int _itemRecoverySeed, _itemRecoveryProbe, _itemRecoveryTick;
        private uint _itemRecoveryAnn, _itemRecoveryAcd, _itemRecoveryWorld;
        private long _itemRecoveryDeadlineMs;
        private NativePoint _itemRecoveryPoint, _itemRecoveryRestorePoint, _itemRecoverySteeringSample;
        private bool _itemRecoveryHasRestorePoint;
        private int _itemRecoveryOffsetX, _itemRecoveryOffsetY, _itemRecoveryWidth, _itemRecoveryHeight;
        private bool _inventoryFullAlertActive;
        private int _inventoryFullAlertUsed;
        private int _inventoryFullAlertTotal;
        private int _inventoryFullAlertWidth;
        private int _inventoryFullAlertHeight;

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);
        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, IntPtr dwExtraInfo);
        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);


        public s7o_AutoLoot()
        {
            Enabled = true;
        }

        public override void Load(IController hud)
        {
            base.Load(hud);
            _urshiGemPane = Hud.Render.RegisterUiElement("Root.NormalLayer.vendor_dialog_mainPage.riftReward_dialog.LayoutRoot.gemUpgradePane", null, null);
            _urshiConversationMain = Hud.Render.RegisterUiElement("Root.NormalLayer.conversation_dialog_main", null, null);
            _chatEditLine = Hud.Render.RegisterUiElement("Root.NormalLayer.chatentry_dialog_backgroundScreen.chatentry_content.chat_editline", null, null);
            _skillPaneSkillsList = Hud.Render.RegisterUiElement("Root.NormalLayer.SkillPane_main.LayoutRoot.SkillsList", null, null);
            _vendorMainPage = Hud.Render.RegisterUiElement("Root.NormalLayer.vendor_dialog_mainPage", null, null);
            _shopMainPanel = Hud.Render.RegisterUiElement("Root.NormalLayer.shop_dialog_mainPage.panel", null, null);
            _scriptedSequenceDialog = Hud.Render.RegisterUiElement("Root.TopLayer.scripted_sequence", null, null);
            if (Hud.Game.IsInGame && Hud.Game.Me != null && Hud.Game.Me.SnoArea != null)
            {
                _lastAreaSno = Hud.Game.Me.SnoArea.Sno;
                _areaIsTown = Hud.Game.Me.SnoArea.IsTown;
            }
        }

        public void ConfigureAutoLoot(bool enabled, bool primals, bool ancients, bool legendaries, bool gems, bool gifts, bool screams, bool trash, bool materials, bool deathsBreath)
        {
            ConfigureAutoLoot(enabled, primals, ancients, legendaries, gems, gifts, screams, trash, materials, deathsBreath, false, DefaultNormalPickupRangeYards, DefaultEventPickupRangeYards);
        }

        public void ConfigureAutoLoot(bool enabled, bool primals, bool ancients, bool legendaries, bool gems, bool gifts, bool screams, bool trash, bool materials, bool deathsBreath, bool talkToUrshiAfterLoot)
        {
            ConfigureAutoLoot(enabled, primals, ancients, legendaries, gems, gifts, screams, trash, materials, deathsBreath, talkToUrshiAfterLoot, DefaultNormalPickupRangeYards, DefaultEventPickupRangeYards);
        }

        public void ConfigureAutoLoot(bool enabled, bool primals, bool ancients, bool legendaries, bool gems, bool gifts, bool screams, bool trash, bool materials, bool deathsBreath, bool talkToUrshiAfterLoot, int normalPickupRangeYards, int eventPickupRangeYards)
        {
            _enabled = enabled;
            _primals = primals;
            _ancients = ancients;
            _legendaries = legendaries;
            _gems = gems;
            _gifts = gifts;
            _screams = screams;
            _trash = trash;
            _materials = materials;
            _deathsBreath = deathsBreath;
            _talkToUrshiAfterLoot = talkToUrshiAfterLoot;
            _normalPickupRangeYards = Clamp(normalPickupRangeYards, MinNormalPickupRangeYards, MaxNormalPickupRangeYards);
            _eventPickupRangeYards = Clamp(eventPickupRangeYards, MinEventPickupRangeYards, MaxEventPickupRangeYards);
            if (!_talkToUrshiAfterLoot)
            {
                _autoUrshiHandoffCommitted = false;
                ResetAutoUrshiRewardBatch();
            }
            if (!_enabled)
            {
                _paused = false;
                ResetRuntimeState();
            }
        }

        public bool IsPaused { get { return _paused; } }
        public int NormalPickupRangeYards { get { return _normalPickupRangeYards; } }
        public int EventPickupRangeYards { get { return _eventPickupRangeYards; } }

        // Optional input owners resume when the real pickup cursor/input transaction ends.
        // Read-only: this does not select items, arm timers, or change pickup cadence.
        public bool HasPendingPickupInput
        {
            get
            {
                if (Hud == null || Hud.Game == null) return false;
                long now = Hud.Game.CurrentRealTimeMilliseconds;
                return (_lootNavKind!=null && Hud.Game.Me!=null && _lootNavWorld==Hud.Game.Me.WorldId && now-_lootNavProgressAt<3000 && !IsBlockingLootUiOpen())
                    || (_pendingCursorRestore && now <= _pendingCursorRestoreExpireMs)
                    || (_itemRecoverySeed != 0 && now <= _itemRecoveryDeadlineMs)
                    || (_materialHoverSeed != 0 && _materialHoverExpireMs != 0 && now <= _materialHoverExpireMs)
                    || (_ultrawideStackedHoverSeed != 0 && now <= _ultrawideStackedHoverExpireMs)
                    || (_hazardHoverSeed != 0 && _hazardHoverProbe < HazardHoverMaxCollections && now <= _hazardHoverInputExpireMs)
                    || (_stuckResyncPhase != StuckResyncPhase.None && now <= _stuckResyncDeadlineMs)
                    || (_urshiRiskHoverSeed != 0 && _urshiRiskHoverDeadlineMs != 0 &&
                        now <= _urshiRiskHoverDeadlineMs + CursorRestoreExpireMs)
                    || (_autoUrshiHasRestorePoint && now <= _lastClickMs + CursorRestoreExpireMs)
                    || (_autoUrshiReturnProbeTick != 0 && now <= _autoUrshiReturnProbeMs + CursorRestoreExpireMs);
            }
        }

        // Urgent input owners cancel a real pickup lease before escaping; normal pickup never calls this.
        // Release only our held pickup button, restore only our cursor, and keep loot/retry policy intact.
        public void CancelPendingPickupInput()
        {
            ClearLootNavigation();
            long now = Hud != null && Hud.Game != null ? Hud.Game.CurrentRealTimeMilliseconds : 0;
            NativePoint cursor;
            bool ownsCursor = _hasIssuedPickupCursorPoint && Hud != null && Hud.Window != null &&
                Hud.Window.IsForeground && GetCursorPos(out cursor) &&
                IsCursorAtOwnedPoint(cursor, _lastIssuedPickupCursorPoint);
            // Existing resync cleanup always releases a held LMB. Do not rewind a cursor taken by the user.
            if (!ownsCursor) _stuckResyncHasRestorePoint = false;
            ClearActiveStuckPickupResync(true);
            ClearMaterialHoverState(ownsCursor); // Also clears the separate active material recovery lease.
            ClearHazardHoverState(ownsCursor, now);
            ClearUltrawideStackedHoverState();
            ClearUrshiRiskLootHover();
            ClearAutoUrshiTalkHover();
            _autoUrshiReturnProbeTick = 0;
            if (ownsCursor) RestoreAutoUrshiTalkCursor(now);
            else
            {
                _autoUrshiHasRestorePoint = false;
                _autoUrshiRestorePoint = new NativePoint();
            }
            if (_pendingCursorRestore && ownsCursor)
            {
                // Finish a valid owned restore now, before the caller aims its emergency action.
                if (!_pendingCursorRestoreNeedsOwnership)
                {
                    _pendingCursorRecoveryWorld = Hud.Game != null && Hud.Game.Me != null ? Hud.Game.Me.WorldId : 0;
                    _pendingCursorRecoveryArea = Hud.Game != null && Hud.Game.Me != null && Hud.Game.Me.SnoArea != null
                        ? Hud.Game.Me.SnoArea.Sno : 0;
                    _pendingCursorRecoveryOffsetX = Hud.Window.Offset.X;
                    _pendingCursorRecoveryOffsetY = Hud.Window.Offset.Y;
                    _pendingCursorRecoveryWidth = Hud.Window.Size.Width;
                    _pendingCursorRecoveryHeight = Hud.Window.Size.Height;
                    _pendingCursorRestoreNeedsOwnership = true;
                }
                _pendingCursorRestoreAtMs = now;
                ProcessPendingCursorRestore(now);
            }
            _pendingCursorRestore = false;
            _pendingCursorRestoreAtMs = _pendingCursorRestoreExpireMs = 0;
            _pendingCursorHasOwnedPoint = false;
            _pendingCursorRestoreNeedsOwnership = false;
            _pendingStuckResyncSeed = 0;
            _pendingStuckResyncSelectionRetry = _pendingStuckResyncUiBlocked = false;
            _hasIssuedPickupCursorPoint = false;
        }

        public void SetPaused(bool paused)
        {
            if (_paused == paused) return;
            _paused = paused;
            ResetRuntimeState(true);
        }

        private void ResetRuntimeState(bool keepDroppedSuppress = false)
        {
            ResetGuardianRewardTimer();
            ClearActiveStuckPickupResync(true);
            ClearItemRecoveryState(true);
            _itemRecoveryWatches.Clear();
            _urshiMovementTargetSeed=0;_urshiMovementTargetAnn=_urshiMovementTargetAcd=0;
            _urshiMovementTargetUntilMs=0;
            _itemRecoveryWatchTick = int.MinValue;
            _attempts.Clear();
            _retryAfterMs.Clear();
            _pickupAcknowledgeUntilMs.Clear();
            _stackedLootSkipUntilMs.Clear();
            _stuckResyncUsedSeeds.Clear();
            _pendingStuckResyncSeed = 0;
            _pendingStuckResyncSelectionRetry = false;
            _pendingStuckResyncUiBlocked = false;
            _lastStackedLootClickMs = 0; _pileAttempts=0;
            _lastStackedLootClickX = 0;
            _lastStackedLootClickY = 0;
            if (!keepDroppedSuppress)
                _droppedSuppress.Clear();
            _cleanupStuckIgnoreUntilMs.Clear();
            _lastClickSeed = 0;
            _lootProgressSerial = 0;
            _lastLootProgressMs = 0;
            _lastRetryRefreshSerial = 0;
            _materialSelectionMisses = 0;
            _materialSelectionMissProgressSerial = -1;
            _materialResyncProgressSerial = -1;
            _lastMaterialSelectionMissMs = 0;
            ClearUiBlockedMisses();
            _lastVisibleEligibleLootCount = -1;
            _lastCleanupClickFar = false;
            _wideCleanupCommittedSeed = 0;
            _cleanupLatched = false;
            ResetConfirmedPostRift();
            _nephalemRiftRewardPending = false;
            _nephalemRiftRewardObserved = false;
            _nephalemRiftRewardLootSeen = false;
            _nephalemRiftRewardEmptySinceMs = 0;
            _nephalemRiftRewardLastNewFloorItemMs = 0;
            _nephalemRiftRewardSeenFloorSeeds.Clear();
            _goblinPackPaused = false;
            _goblinFreeSinceMs = 0;
            _unopenedProtectedRewardChestAnnIds.Clear();
            _lootBurstCleanupUntilMs = 0;
            _lastMovementSampleMs = 0;
            _playerMoving = false;
            _pendingCursorRestore = false;
            _hasIssuedPickupCursorPoint = false;
            ClearHazardHoverState(false, 0);
            ClearMaterialHoverState(true);
            ClearUltrawideStackedHoverState();
            _materialLiftFallbackSeed = 0;
            _materialProbeSeed = _materialProbeIndex = _materialProbeTick = 0;
            _materialOverlapSeed = 0;
            _materialOverlapChecks = 0;
            _inventoryFullAlertActive = false;
            _inventoryFullAlertUsed = 0;
            _inventoryFullAlertTotal = 0;
            _inventoryFullAlertWidth = 0;
            _inventoryFullAlertHeight = 0;
            _urshiArmedUntilMs = 0;
            _nextUrshiRiskClickMs = 0;
            ClearUrshiRiskLootHover();
            _nextUrshiSpaceMs = 0;
            _urshiArmedSeed = 0;
            _urshiSpaceAttempts = 0;
            _urshiMisclicksBySeed.Clear();
            _urshiFallbackTriesBySeed.Clear();
            _urshiFallbackSeed = 0;
            _urshiFallbackUntilMs = 0;
            ClearGenericUrshiRecoveryState();
            ClearAccidentalUrshiRecoveryState();
            _nextAutoUrshiTalkMs = 0;
            _autoUrshiTalkCooldownUntilMs = 0;
            _autoUrshiTalkAttempts = 0;
            _autoUrshiHoverClickAtMs = 0;
            _autoUrshiHoverX = 0;
            _autoUrshiHoverY = 0;
            _autoUrshiTalkDone = false;
            _autoUrshiHandoffCommitted = false;
            _autoUrshiGemHandoffActive = false;
            ResetAutoUrshiGemHandoffWatch();
            _autoUrshiRecentTalkOpenedUntilMs = 0;
            _autoUrshiTalkLootCancelAttempts = 0;
            _nextAutoUrshiTalkLootCancelMs = 0;
            _autoUrshiHasRestorePoint = false;
            _autoUrshiRestorePoint = new NativePoint();
            _postRiftCleanupStartedMs = 0;
            ResetAutoUrshiRewardBatch();
            ResetAutoUrshiReturnState();
        }

        private long _rewardPickedAt;
        public void OnItemPicked(IItem item)
        {
            if (item == null) return;
            if (CompleteRewardMode && _autoUrshiRewardGateStartedMs!=0 && !IsBloodShard(item))
                _rewardPickedAt=Hud.Game.CurrentRealTimeMilliseconds;
            if (CompleteRewardMode && IsBloodShard(item))
            {
                _autoUrshiBloodShardRewardObserved = true;
                
                TraceAutoUrshiHandoff("shards-picked");
            }
            // Evaluate before the ordinary pickup callback clears player-dropped
            // exclusions. A real reward pickup proves release even if its actor
            // was spawned/preloaded before the kill notification.
            if(_guardianRewardPending && IsGuardianRewardRelease(item,Hud.Game.CurrentRealTimeMilliseconds,false))
                CompleteGuardianRewardTimer(Hud.Game.CurrentRealTimeMilliseconds,"native-reward-picked");
            if (_itemRecoverySeed == item.Seed) ClearItemRecoveryState(true);
            if(_urshiMovementTargetSeed==item.Seed&&_urshiMovementTargetAnn==item.AnnId
                &&_urshiMovementTargetAcd==item.AcdId) {
                _urshiMovementTargetSeed=0;_urshiMovementTargetUntilMs=0;
            }
            _itemRecoveryWatches.Remove(item.Seed);
            if (!IsBloodShard(item))
                MarkLootPickupProgress();
            _attempts.Remove(item.Seed);
            _retryAfterMs.Remove(item.Seed);
            _pickupAcknowledgeUntilMs.Remove(item.Seed);
            if (_lastClickSeed == item.Seed) _lastClickSeed = 0;
            if (_wideCleanupCommittedSeed == item.Seed) _wideCleanupCommittedSeed = 0;
            _droppedSuppress.Remove(item.Seed);
            _stackedLootSkipUntilMs.Remove(item.Seed);
            _stuckResyncUsedSeeds.Remove(item.Seed);
            if (_pendingStuckResyncSeed == item.Seed)
            {
                _pendingStuckResyncSeed = 0;
                _pendingStuckResyncSelectionRetry = false;
                _pendingStuckResyncUiBlocked = false;
            }
            ClearUiBlockedMisses(item.Seed);
            if (_stuckResyncActiveSeed == item.Seed) ClearActiveStuckPickupResync(true);
            if (_hazardHoverSeed == item.Seed)
                ClearHazardHoverState(false, 0);
            if (_materialHoverSeed == item.Seed)
                ClearMaterialHoverState(false);
            if (_ultrawideStackedHoverSeed == item.Seed)
                ClearUltrawideStackedHoverState();
            ClearMaterialFallback(item.Seed);
            _urshiMisclicksBySeed.Remove(item.Seed);
            _urshiFallbackTriesBySeed.Remove(item.Seed);
            if (_urshiFallbackSeed == item.Seed)
            {
                _urshiFallbackSeed = 0;
                _urshiFallbackUntilMs = 0;
            }
            if (_urshiArmedSeed == item.Seed)
                ClearUrshiArmedRecoveryState(true);
            if (_genericUrshiRecoverySeed == item.Seed)
                ClearGenericUrshiRecoveryState();
            if (_accidentalUrshiRecoverySeed == item.Seed)
                ClearAccidentalUrshiRecoveryState();
        }

        public void OnItemLocationChanged(IItem item, ItemLocation from, ItemLocation to)
        {
            if (item == null) return;
            if (from == ItemLocation.Floor && to != ItemLocation.Floor)
            {
                if (!IsBloodShard(item))
                    MarkLootPickupProgress();

                if (item.Seed == _genericUrshiRecoverySeed)
                    ClearGenericUrshiRecoveryState();
                if (item.Seed == _accidentalUrshiRecoverySeed)
                    ClearAccidentalUrshiRecoveryState();
            }
            if (to != ItemLocation.Floor)
            {
                if (_itemRecoverySeed == item.Seed) ClearItemRecoveryState(true);
                _itemRecoveryWatches.Remove(item.Seed);
                _pickupAcknowledgeUntilMs.Remove(item.Seed);
                _cleanupStuckIgnoreUntilMs.Remove(item.Seed);
                if (_pendingStuckResyncSeed == item.Seed)
                {
                    _pendingStuckResyncSeed = 0;
                    _pendingStuckResyncSelectionRetry = false;
                    _pendingStuckResyncUiBlocked = false;
                }
                ClearUiBlockedMisses(item.Seed);
                if (_stuckResyncActiveSeed == item.Seed)
                    ClearActiveStuckPickupResync(true);
                if (_wideCleanupCommittedSeed == item.Seed) _wideCleanupCommittedSeed = 0;
                if (_hazardHoverSeed == item.Seed)
                    ClearHazardHoverState(false, 0);
                if (_materialHoverSeed == item.Seed)
                    ClearMaterialHoverState(false);
                if (_ultrawideStackedHoverSeed == item.Seed)
                    ClearUltrawideStackedHoverState();
                ClearMaterialFallback(item.Seed);
            }
            if (from == ItemLocation.Inventory && to == ItemLocation.Floor)
            {
                long now = Hud.Game.CurrentRealTimeMilliseconds;
                _droppedSuppress[item.Seed] = new DropSuppress(now + DroppedItemIgnoreMs, now + DroppedItemVisibilityGraceMs);
            }
        }

        public void OnNewArea(bool newGame, ISnoArea area)
        {
            ClearLootNavigation();
            uint sno = area != null ? area.Sno : 0;
            if (newGame || sno != _lastAreaSno)
            {
                _lastAreaSno = sno;
                ResetRuntimeState();
            }

            _areaIsTown = area != null && area.IsTown;
        }

        public void OnMonsterKilled(IMonster monster)
        {
            if (monster == null || monster.Rarity != ActorRarity.Boss)
                return;

            try
            {
                if (Hud.Game.RiftPercentage < 100.0d)
                    return;

                if (Hud.Game.SpecialArea == SpecialArea.GreaterRift)
                {
                    // A native kill notification may precede the final death
                    // animation. Arm confirmation; do not consume the reward window.
                    ArmGuardianRewardTimer(monster,Math.Max(1L,Hud.Game.CurrentRealTimeMilliseconds));
                    return;
                }

                if (Hud.Game.SpecialArea != SpecialArea.Rift)
                    return;

                _nephalemRiftRewardPending = true;
                _nephalemRiftRewardObserved = false;
                _nephalemRiftRewardLootSeen = false;
                _nephalemRiftRewardEmptySinceMs = 0;
                _nephalemRiftRewardLastNewFloorItemMs = 0;
                _nephalemRiftRewardSeenFloorSeeds.Clear();
            }
            catch { }
        }

        public void AfterCollect()
        {
            // Cache only this collection: camera/window/world updates must reproject next time.
            _floorItemProjectionCache.Clear();
            if(Hud!=null&&Hud.Game!=null&&Hud.Game.IsInGame&&IsBlockingLootUiOpen())ClearLootNavigation();
            if (Hud == null || Hud.Game == null || !Hud.Game.IsInGame)
            {
                ClearItemRecoveryState(false);
                return;
            }

            IPlayer me = Hud.Game.Me;
            if (me == null)
            {
                ClearItemRecoveryState(false);
                return;
            }

            bool deathOrGhostSuspended = me.IsDead || me.IsDeadSafeCheck || IsLocalGhosted();
            if (deathOrGhostSuspended)
            {
                if (!_deathSuspended)
                {
                    ResetRuntimeState(true);
                    _deathSuspended = true;
                }
                return;
            }

            if (_deathSuspended)
            {
                // Start the revived hero with a clean pickup/recovery budget.
                ResetRuntimeState(true);
                _deathSuspended = false;
            }

            ISnoArea area = me.SnoArea;
            uint areaSno = area != null ? area.Sno : 0;
            if (areaSno != 0 && areaSno != _lastAreaSno)
            {
                _lastAreaSno = areaSno;
                ResetRuntimeState();
                _areaIsTown = area != null && area.IsTown;
            }

            ISnoArea sceneArea = me.Scene != null ? me.Scene.SnoArea : null;
            bool townContext = _areaIsTown || Hud.Game.IsInTown || me.IsInTown ||
                (area != null && area.IsTown) || (sceneArea != null && sceneArea.IsTown);
            if (townContext)
            {
                if (!_townSuspended)
                {
                    ResetRuntimeState(true);
                    _townSuspended = true;
                }
                return;
            }

            _townSuspended = false;
            // Observe actual reward release even while another owner retains input.
            if (_enabled && !_paused && _guardianRewardPending)
                UpdateGuardianRewardTimer(Hud.Game.CurrentRealTimeMilliseconds);
            // Ask before any restore/recovery/new pickup can seize an owner's in-flight cursor.
            if (!CanOptionalInputOwnersYieldForPickup())
            {
                CancelPendingPickupInput();
                return;
            }
            ProcessPendingCursorRestore(Hud.Game.CurrentRealTimeMilliseconds);

            if (!_enabled || _paused || Hud.Game.IsPaused || !Hud.Window.IsForeground)
            {
                ClearActiveStuckPickupResync(true);
                ClearMaterialHoverState(true);
                return;
            }

            long now = Hud.Game.CurrentRealTimeMilliseconds;
            if (Hud.Game.IsLoading)
            {
                ClearActiveStuckPickupResync(true);
                ClearMaterialHoverState(true);
                return;
            }

            IActor urshi;
            bool searchedForUrshi;
            bool confirmedPostRift = IsConfirmedPostRift(me, out urshi, out searchedForUrshi);
            if (confirmedPostRift && PausePostRiftForDamage(me, now))
                return;

            if (HandleActiveStuckPickupResync(now))
            {
                return;
            }

            // Invalidate navigation on a world change, without recording a second route history.
            TrackAutoUrshiNavigationWorld();

            if (HandlePendingAccidentalUrshiRecovery(now, me))
            {
                ClearMaterialHoverState(true);
                return;
            }

            if (me.Powers == null || me.Powers.CantMove)
            {
                ClearMaterialHoverState(true);
                return;
            }

            if (area != null && sceneArea != null && area.IsTown != sceneArea.IsTown)
            {
                _lootBurstCleanupUntilMs = 0;
                ClearMaterialHoverState(true);
                return;
            }

            if (!confirmedPostRift && ShouldPauseForGoblinPack(now))
            {
                _lootBurstCleanupUntilMs = 0;
                ClearMaterialHoverState(true);
                return;
            }

            PurgeDroppedSuppressions(now);
            PurgeStackedLootSkips(now);
            PurgeRetryState(now);
            PurgeCleanupStuckIgnores(now);

            // Drop stale risky-click recovery state before interpreting a user-opened Urshi pane.
            // A successfully picked/vanished item must not make the next manual pane look accidental.
            PurgeResolvedUrshiArmedState(now);

            // Urshi recovery must run before inventory/vendor UI early returns because Urshi opens UI layers.
            if (HandleAutoLootUrshiRecovery(now))
            {
                ClearMaterialHoverState(true);
                return;
            }

            // Recovery above intentionally owns Urshi conversation/gem UI. Outside that
            // lifecycle, never synthesize world clicks while a normal blocking UI is open.
            if (IsBlockingLootUiOpen())
            {
                ClearMaterialHoverState(true);
                return;
            }

            var state = me.AnimationState;
            bool combatAction = state == AcdAnimationState.Attacking || state == AcdAnimationState.Casting || state == AcdAnimationState.Channeling;
            bool playerMoving = UpdatePlayerMovement(now);

            if (state == AcdAnimationState.CastingPortal)
            {
                ClearMaterialHoverState(true);
                return;
            }
            // Transform frames did not produce a single confirmed pickup in telemetry.
            // Resume from the native state transition instead of burning retry attempts.
            if (state == AcdAnimationState.Transform)
            {
                ClearMaterialHoverState(true);
                return;
            }
            // Wide reward cleanup must not override a stationary attack/channel.
            // Movement-compatible channels (for example Strafe/Whirlwind) continue
            // through the existing native movement-state path.
            if (combatAction && !playerMoving)
            {
                ClearMaterialHoverState(true);
                return;
            }

            // Reward timers begin only when user-controlled stationary combat ends,
            // so waiting for a channel does not consume the cleanup window.
            TrackProtectedRewardChestOpen(now);
            TrackNephalemRiftRewardWindow(now);

            IActor protectedChest = GetUnopenedProtectedChest();
            bool protectedChestBlocked = protectedChest != null;
            if (!searchedForUrshi)
                urshi = GetUrshiActor();
            bool postRiftCleanup = !protectedChestBlocked && IsPostRiftCleanup(confirmedPostRift, urshi);
            TrackPostRiftCleanupWindow(postRiftCleanup, now);
            bool lootBurstCleanup = !protectedChestBlocked && IsLootBurstCleanup(now);
            bool nephalemRiftRewardCleanup = !protectedChestBlocked && _nephalemRiftRewardObserved &&
                (lootBurstCleanup || !HasNearbyAttackableMonster(LootBurstMonsterBlockYards));
            bool wideCleanup = postRiftCleanup || lootBurstCleanup || nephalemRiftRewardCleanup;
            if (!wideCleanup)
                _wideCleanupCommittedSeed = 0;
            int normalRange = (state == AcdAnimationState.Running || (combatAction && playerMoving))
                ? Math.Min(MovingPickupRangeCapYards, _normalPickupRangeYards)
                : _normalPickupRangeYards;
            int range = postRiftCleanup || nephalemRiftRewardCleanup
                ? PostRiftLootRangeYards()
                : (lootBurstCleanup ? _eventPickupRangeYards : normalRange);
            int freeSlots = SafeFreeSlots();
            TrackAutoUrshiReturnState(postRiftCleanup, now, urshi);
            BeginAutoUrshiRewardBatch(postRiftCleanup, now, urshi != null);
            if (postRiftCleanup)
                ResumeRewardPickupBeforeUrshiTalk(now);

            var visibleCandidates = Hud.Game.Items
                .Where(i => i != null && i.Location == ItemLocation.Floor && IsProjectedFloorItemVisible(i) && !IsExcludedPickup(i) && !IsSuppressedDroppedItem(i, now) && !IsCleanupStuckIgnored(i, now) && !IsProtectedChestRisk(i, protectedChest) && i.CentralXyDistanceToMe <= range)
                .Select(i => new LootCandidate(i, WantedPriority(i), IsUrshiRisk(i, urshi)))
                .Where(c => c.Priority >= 0 && IsAutoUrshiHandoffLoot(c.Item))
                .ToList();
            if (nephalemRiftRewardCleanup)
            {
                TrackNephalemRiftRewardFloorActivity(now);
                UpdateNephalemRiftRewardCompletion(visibleCandidates.Count, now);
            }
            UpdateInventoryFullAlert(visibleCandidates, freeSlots);
            var candidates = visibleCandidates
                .Where(c => CanFit(c.Item, freeSlots))
                .ToList();
            if (_hazardHoverSeed != 0 && !candidates.Any(c => c.Item != null && c.Item.Seed == _hazardHoverSeed))
                ClearHazardHoverState(true, now);
            if (_materialHoverSeed != 0 && !candidates.Any(c => c.Item != null && c.Item.Seed == _materialHoverSeed))
                ClearMaterialHoverState(true);
            if (_ultrawideStackedHoverSeed != 0 && !candidates.Any(c => c.Item != null && c.Item.Seed == _ultrawideStackedHoverSeed))
                ClearUltrawideStackedHoverState();
            if (_materialLiftFallbackSeed != 0 && !candidates.Any(c => c.Item != null && c.Item.Seed == _materialLiftFallbackSeed))
                ClearMaterialFallback(_materialLiftFallbackSeed);

            // Currency uses native proximity collection. Never feed shards to item click recovery.
            var shard=candidates.FirstOrDefault(c=>IsBloodShard(c.Item));
            if(shard==null && !_shardBypass) _shardOnlyAt=-1;
            if(shard!=null)
            {
                candidates.RemoveAll(c=>IsBloodShard(c.Item));
                // Close stacks get first use of the cursor. Finish any already-started ground probe.
                bool pileFirst=postRiftCleanup && CompleteRewardMode && candidates.Count>=2 &&
                    _currencyPoint==null && !PileStalled(now) &&
                    candidates.Any(c=>c.Item.CentralXyDistanceToMe<=_normalPickupRangeYards && IsStackedWithAnother(c,candidates));
                if(postRiftCleanup && CompleteRewardMode && !_autoUrshiHandoffCommitted)
                    CheckShardProgress(now,candidates.Count==0);
                if(!SkipShardPickup() && (!postRiftCleanup || (CompleteRewardMode && !_autoUrshiHandoffCommitted)) &&
                    (!pileFirst || EarlyPileStep(shard.Item,now)) &&
                    TryCurrencyStep(shard.Item,now,candidates.Count>0)) return;
            }
            else if(_currencyAcd!=0 && _shardPile==null && postRiftCleanup &&
                candidates.Any(c=>c.Item.AcdId==_currencyAcd))
            {
                // Let the same ground probe finish before rotating the item underneath it.
                if(_currencyPoint!=null && candidates.Count==1)
                {
                    // Cancel only the optional pile probe. The remaining item still needs pickup.
                    _currencyPoint=null; _lootNavProbeTick=0; _pileOpposite=false;
                    
                }
                else if(_currencyPoint!=null && now>=_currencyStart && now-_currencyStart<=3200)
                {
                    var pendingPile=candidates.First(c=>c.Item.AcdId==_currencyAcd);
                    if(TryCurrencyStep(pendingPile.Item,now,true)) return;
                    _currencyPoint=null; _lootNavProbeTick=0;
                }
            }
            else if(_currencyAcd!=0)
            {
                _currencyAcd=0;
                if(postRiftCleanup && WaitForBloodShards && _lootNavKind==null)
                {
                    _currencyPoint=null; _lootNavProbeTick=0; _lootNavNextClick=0;
                    if (_autoUrshiBloodShardRewardObserved && candidates.Count==0) TraceAutoUrshiHandoff("currency-cleared");
                }
            }
            
            if (postRiftCleanup && (!CompleteRewardMode || _autoUrshiHandoffCommitted) && TryCommitAutoUrshiHandoff(now) && candidates.Count > 0)
                candidates = candidates.Where(c => IsAutoUrshiHandoffLoot(c.Item)).ToList();

            if (_itemRecoverySeed != 0 && !candidates.Any(c => c.Item.Seed == _itemRecoverySeed &&
                c.Item.AnnId == _itemRecoveryAnn && c.Item.AcdId == _itemRecoveryAcd &&
                c.Item.CentralXyDistanceToMe <= _normalPickupRangeYards))
            {
                ClearItemRecoveryState(true);
            }
            TrackVisibleEligibleLootProgress(candidates.Count);
            LootCandidate routeAlternate=null;
            if(_lootNavKind=="loot") {
                var routed=candidates.FirstOrDefault(c=>c.Item.AcdId==_lootNavAcd);
                if(routed==null||!CanTry(routed.Item,routed.UrshiRisk,now))ClearLootNavigation();
                else if(TryMapNavigateLootGoal(routed.Item.FloorCoordinate,routed.Item.AcdId,"loot",postRiftCleanup,now,
                    candidates,out routeAlternate))return;
            }
            if (postRiftCleanup && candidates.Count > 0)
            {
                _autoUrshiReturning = false;
            }

            if (candidates.Count == 0)
            {
                if (postRiftCleanup)
                {
                    if (_autoUrshiTalkDone || _autoUrshiApproachAborted)
                        return;

                    if (!TryCommitAutoUrshiHandoff(now))
                        return;

                    if ((_autoUrshiHoverClickAtMs != 0 || ShouldProbeNearbyUrshi(urshi, now, playerMoving)) &&
                        TryTalkToUrshiAfterLoot(now, urshi, preferMapFallback: _autoUrshiMapHoverBlocked))
                    {
                        if (_autoUrshiActorPathActive) ClearLootNavigation();
                        return;
                    }

                    if (!_autoUrshiActorPathActive && TryMapNavigateUrshi(now)) return;

                    if ((_autoUrshiActorPathActive || _autoUrshiReturning) &&
                        !UpdateAutoUrshiApproachProgress(now))
                        return;

                    // An actor click hands movement to Diablo's pathfinder. Never replace
                    // that command with a map waypoint if on-screen state flickers.
                    if (_autoUrshiActorPathActive)
                    {
                        if (TryResumeUrshiMobility(now,urshi)) return;
                        if (!playerMoving && IsAutoUrshiTalkActorClickable(urshi))
                            TryTalkToUrshiAfterLoot(now, urshi);
                        return;
                    }

                    if (_autoUrshiReturning)
                    {
                        // Never pause the known return route merely because Urshi projects
                        // on-screen. Issue the next map/native command normally, then
                        // use the idle interval before the next ground click for a hover probe.
                        TryReturnTowardAutoUrshi(now);
                        bool hoverPending = _autoUrshiHoverClickAtMs != 0;
                        if (!_autoUrshiApproachAborted &&
                            (hoverPending || (_autoUrshiReturnProbeTick == 0 &&
                            now + AutoUrshiTalkHoverSettleMs < _nextAutoUrshiReturnMs &&
                            IsAutoUrshiTalkActorClickable(urshi))))
                            TryTalkToUrshiAfterLoot(now, urshi);
                    }
                    else if (IsAutoUrshiTalkActorClickable(urshi))
                        TryTalkToUrshiAfterLoot(now, urshi);
                    else
                        TryReturnTowardAutoUrshi(now);
                }
                else
                {
                    ResetAutoUrshiTalkReadyState();
                }

                return;
            }

            AbortAutoUrshiTalkForVisibleLoot(now);

            bool stackedLoot = HasStackedLootCluster(candidates);
            // An acknowledgement wait is not a failed approach. Keep the destination
            // in the full eligible list while CanTry temporarily excludes its next click.
            LootCandidate committedApproach = wideCleanup && _lastCleanupClickFar
                ? GetCommittedWideCleanupCandidate(candidates, wideCleanup, stackedLoot)
                : null;
            long acknowledgeUntil;
            if (committedApproach != null &&
                _pickupAcknowledgeUntilMs.TryGetValue(committedApproach.Item.Seed, out acknowledgeUntil) &&
                now < acknowledgeUntil)
            {
                return;
            }

            bool noSpacePickupOnScreen = candidates.Any(c => IsNoSpaceMaterialPickup(c.Item));
            int delay = postRiftCleanup
                ? (_lastCleanupClickFar ? CleanupFarMoveDelayMs : CleanupDelayMs)
                : (lootBurstCleanup || nephalemRiftRewardCleanup
                    ? (_lastCleanupClickFar ? SpecialCleanupFarMoveDelayMs : SpecialCleanupDelayMs)
                    : NormalDelayMs);
            // A nearby label stack must not accelerate clicks during a distant approach.
            if (committedApproach == null &&
                (stackedLoot || (postRiftCleanup && noSpacePickupOnScreen)) && delay > StackedLootDelayMs)
                delay = StackedLootDelayMs;
            if (_itemRecoverySeed == 0 && _urshiRiskHoverSeed==0 && now - _lastClickMs < delay)
            {
                return;
            }

            var tryCandidates = candidates.Where(c => CanTry(c.Item, c.UrshiRisk, now)).ToList();
            if (_pendingStuckResyncSeed != 0)
            {
                ClearItemRecoveryState(true);
                ExecutePendingStuckPickupResync(candidates, now);
                return;
            }
            if (tryCandidates.Count == 0 && RefreshRetryStateAfterLootProgress(candidates, now))
                tryCandidates = candidates.Where(c => CanTry(c.Item, c.UrshiRisk, now)).ToList();

            // Service a bounded cursor lease on native events, outside click cadence.
            // tryCandidates is the one existing wanted/fit/range/ack/retry-ready list.
            if (_itemRecoverySeed != 0 && HandleItemRecovery(tryCandidates, candidates, wideCleanup, stackedLoot, now))
                return;
            if (tryCandidates.Count == 0)
            {
                ResetAutoUrshiTalkReadyState();
                return;
            }

            bool farUrshiLootRisk = postRiftCleanup && HasAutoUrshiFarLootRisk(tryCandidates);
            var target = routeAlternate!=null && tryCandidates.Contains(routeAlternate) ? routeAlternate : null;
            if (target == null && _urshiRiskHoverSeed != 0)
                target = tryCandidates.FirstOrDefault(c => c.Item != null && c.Item.Seed == _urshiRiskHoverSeed);
            if(target==null)target = _ultrawideStackedHoverSeed != 0
                ? tryCandidates.FirstOrDefault(c => c.Item != null && c.Item.Seed == _ultrawideStackedHoverSeed) : null;
            if (target == null)
                target = _materialHoverSeed != 0
                ? tryCandidates.FirstOrDefault(c => c.Item != null && c.Item.Seed == _materialHoverSeed)
                : null;
            if (target == null)
                target = GetHazardHoverCandidate(tryCandidates);
            if (target == null && postRiftCleanup)
                target = SelectUrshiMovementRecovery(tryCandidates, candidates, now);
            if (target == null)
                target = GetCommittedWideCleanupCandidate(tryCandidates, wideCleanup, stackedLoot);
            if (target == null)
                target = SelectBestCandidate(tryCandidates, wideCleanup, now, stackedLoot, farUrshiLootRisk);
            if (target == null && stackedLoot)
                target = SelectBestCandidate(tryCandidates, wideCleanup, now, false, farUrshiLootRisk);

            if (target == null)
            {
                ResetAutoUrshiTalkReadyState();
                return;
            }

            LootCandidate selectedMaterial = target==routeAlternate ? null : GetSelectedStackedMaterialCandidate(target, tryCandidates);
            if (selectedMaterial != null)
            {
                // Keep the confirmed cursor/restore point; only the material identity changes.
                target = selectedMaterial;
                _materialHoverSeed = target.Item.Seed;
            }

            if (postRiftCleanup) TraceAutoUrshiHandoffPickup(target.Item);

            if(TryMapNavigateLootGoal(target.Item.FloorCoordinate,target.Item.AcdId,"loot",postRiftCleanup,now,
                tryCandidates,out routeAlternate))
            { _wideCleanupCommittedSeed=target.Item.Seed;return; }
            if (routeAlternate!=null)
            {
                target=routeAlternate;
                if (postRiftCleanup) TraceAutoUrshiHandoffPickup(target.Item);
            }
            if(IsBloodShard(target.Item)) return;
            if(shard==null && postRiftCleanup && stackedLoot && !target.UrshiRisk && PileStalled(now) &&
                target.Item.CentralXyDistanceToMe<=10 && target.Item.CentralXyDistanceToMe>=3 &&
                IsStackedWithAnother(target,candidates) && TryCurrencyStep(target.Item,now,true)) return;
            // Gold is incidental. Never let it take the cursor from the last reward.
            if(shard==null && (!postRiftCleanup || (stackedLoot && candidates.Count>1 &&
                IsStackedWithAnother(target,candidates))) && target.Item.CentralXyDistanceToMe<=10 && GoldReady(target.Item,now,postRiftCleanup) &&
                (!postRiftCleanup || _currencyPoint!=null || EarlyPileStep(target.Item,now)) &&
                TryCurrencyStep(target.Item,now,postRiftCleanup && stackedLoot)) return;
            bool targetStacked = stackedLoot && IsStackedWithAnother(target, candidates);
            if (wideCleanup && (!targetStacked || target.Item.CentralXyDistanceToMe > _normalPickupRangeYards))
                _wideCleanupCommittedSeed = target.Item.Seed;
            else if (!wideCleanup || _wideCleanupCommittedSeed == target.Item.Seed)
                _wideCleanupCommittedSeed = 0;

            if (!target.UrshiRisk && (NeedsItemRecovery(target.Item)
                || (target.Item.CentralXyDistanceToMe<=_normalPickupRangeYards && FindLootPickupShrine(target.Item.FloorCoordinate)!=null)))
            {
                StartItemRecovery(target, wideCleanup, targetStacked, now);
                return;
            }
            ClickItem(target.Item, target.UrshiRisk && urshi != null, wideCleanup, targetStacked, now);
        }

        private void MarkLootPickupProgress()
        {
            _pileAttempts=0;
            _lootProgressSerial = _lootProgressSerial == int.MaxValue ? 1 : _lootProgressSerial + 1;
            ResetMaterialSelectionMisses();
            try { _lastLootProgressMs = Hud.Game.CurrentRealTimeMilliseconds; }
            catch { _lastLootProgressMs = 0; }
        }

        private void TrackPostRiftCleanupWindow(bool postRiftCleanup, long now)
        {
            if (postRiftCleanup)
            {
                if (_postRiftCleanupStartedMs == 0)
                {
                    _postRiftCleanupStartedMs = now;
                    _autoUrshiHandoffCommitted = false;
                    ResetAutoUrshiRewardBatch();
                    if (_guardianRewardCompletedAt != 0 && _guardianRewardWorld == Hud.Game.Me.WorldId)
                        _autoUrshiRewardGateStartedMs = _guardianRewardCompletedAt;
                }
                return;
            }

            _postRiftCleanupStartedMs = 0;
            _autoUrshiHandoffCommitted = false;
            ResetAutoUrshiRewardBatch();
            if (Hud.Game.SpecialArea != SpecialArea.GreaterRift || Hud.Game.RiftPercentage < 100.0d)
                ResetAutoUrshiReturnState();
        }

        private void ResetAutoUrshiRewardBatch()
        {
            _autoUrshiMobilityHandoffLocked = false;
            _autoUrshiRewardGateStartedMs = 0; _rewardPickedAt=0;
            _autoUrshiObservedLegendarySeeds.Clear();
            _autoUrshiObservedLegendaryRewardCount = 0;
            _autoUrshiBloodShardRewardObserved = false;
            _goldCenter=null; _goldSampleTick=-1; _goldCount=0;
            _earlyPile=null; _pileResumeAt=0; _goldRetryAt=0;
            _pouchTick=-1; _shardBypass=false; _shardOnlyAt=-1; _shardBalance=-1;
            _currencyAcd=0;
        }

        private uint _guardianRewardWorld,_guardianRewardAcd,_guardianRewardAnn;
        private int _guardianRewardKillTick=int.MinValue,_guardianRewardSampleTick=int.MinValue;
        private bool _guardianRewardPending;
        private long _guardianRewardCompletedAt;
        private void TraceGuardianRewardGate(string phase)
        {  }
        private readonly HashSet<long> _guardianRewardExistingItems=new HashSet<long>();
        private bool _guardianRewardSnapshotReady;
        
        private void TraceGuardianRewardWaiting(long now)
        {  }
        private static long GuardianRewardItemKey(IItem item)
        {return item.Seed!=0?(long)(uint)item.Seed:(1L<<32)|(long)item.AnnId;}
        private void CaptureGuardianRewardItems()
        {
            _guardianRewardExistingItems.Clear();_guardianRewardSnapshotReady=false;
            try
            {
                if(Hud.Game.Items==null)return;
                foreach(var item in Hud.Game.Items)
                    if(item!=null && item.Location==ItemLocation.Floor && item.WorldId==_guardianRewardWorld)
                    {
                        if(_guardianRewardExistingItems.Count>=512){_guardianRewardExistingItems.Clear();return;}
                        _guardianRewardExistingItems.Add(GuardianRewardItemKey(item));
                    }
                _guardianRewardSnapshotReady=true;
            }
            catch {_guardianRewardExistingItems.Clear();}
        }
        private bool IsGuardianRewardRelease(IItem item,long now,bool floorObservation)
        {
            if(!_guardianRewardPending || item==null || Hud.Game.Me==null || !Hud.Game.IsInGame
                || Hud.Game.IsLoading || Hud.Game.Me.WorldId!=_guardianRewardWorld)
                return false;
            // Inventory items can cease to have a world actor. The native pickup
            // event remains scoped by the player's unchanged guardian world.
            if(floorObservation?item.WorldId!=_guardianRewardWorld:
                item.WorldId!=0 && item.WorldId!=_guardianRewardWorld)return false;
            if(!IsBloodShard(item) && !IsAutoUrshiPrimaryReward(item))return false;
            if(IsSuppressedDroppedItem(item,now))return false;
            // Native pickup callbacks supply fresh release evidence themselves.
            // Floor polling instead requires an identity absent from the bounded
            // floor snapshot taken at the guardian's kill notification.
            return !floorObservation || (item.Location==ItemLocation.Floor && (IsBloodShard(item)
                || (_guardianRewardSnapshotReady && !_guardianRewardExistingItems.Contains(GuardianRewardItemKey(item)))));
        }

        private void ResetGuardianRewardTimer()
        {
            _guardianRewardExistingItems.Clear();_guardianRewardSnapshotReady=false;
            _guardianRewardWorld=_guardianRewardAcd=_guardianRewardAnn=0;
            _guardianRewardKillTick=_guardianRewardSampleTick=int.MinValue;
            _guardianRewardPending=false;_guardianRewardCompletedAt=0;
        }
        private void ArmGuardianRewardTimer(IMonster guardian,long now)
        {
            if(_guardianRewardKillTick!=int.MinValue && _guardianRewardWorld==guardian.WorldId
                && _guardianRewardAcd==guardian.AcdId && _guardianRewardAnn==guardian.AnnId)return;
            ResetGuardianRewardTimer();
            _guardianRewardWorld=guardian.WorldId;_guardianRewardAcd=guardian.AcdId;_guardianRewardAnn=guardian.AnnId;
            _guardianRewardKillTick=Hud.Game.CurrentGameTick;_guardianRewardPending=true;
            CaptureGuardianRewardItems();
            _postRiftCleanupStartedMs=now;_autoUrshiHandoffCommitted=false;
            ResetAutoUrshiRewardBatch(); // Gate stays zero until completion is confirmed.
            TraceGuardianRewardGate("kill-notification-await-completion");
        }

        private bool UpdateGuardianRewardTimer(long now)
        {
            if(!_guardianRewardPending)return true;
            try
            {
                var game=Hud.Game;var me=game.Me;
                if(me==null || !game.IsInGame || game.IsLoading || game.IsPaused
                    || me.WorldId!=_guardianRewardWorld)return false;
                int tick=game.CurrentGameTick;
                if(tick<_guardianRewardKillTick || tick==_guardianRewardSampleTick)return false;
                _guardianRewardSampleTick=tick;
                // Native rewards establish actual death completion. Neither a
                // persistent corpse nor an unavailable full-monster collection
                // can prevent the existing four-second/fast handoff rules running.
                if(game.Items!=null)foreach(var item in game.Items)
                    if(IsGuardianRewardRelease(item,now,true))
                    {CompleteGuardianRewardTimer(now,"native-reward-release");return true;}
            }
            catch { } // A native pickup callback provides an independent fallback.
            TraceGuardianRewardWaiting(now);return false;
        }
        private void CompleteGuardianRewardTimer(long now,string reason)
        {
            _guardianRewardPending=false;_guardianRewardCompletedAt=Math.Max(1L,now);
            _autoUrshiRewardGateStartedMs=_guardianRewardCompletedAt;
            TraceGuardianRewardGate(reason);
        }

        private void BeginAutoUrshiRewardBatch(bool postRiftCleanup, long now, bool urshiAvailable)
        {
            if (!_talkToUrshiAfterLoot || !postRiftCleanup || _autoUrshiHandoffCommitted ||
                (!urshiAvailable && _autoUrshiRewardGateStartedMs == 0))
                return;

            if(!UpdateGuardianRewardTimer(now))return;
            if (_autoUrshiRewardGateStartedMs == 0)
                _autoUrshiRewardGateStartedMs = now;

            ObserveAutoUrshiLegendaryRewards(now);
            ObserveAutoUrshiBloodShardRewardCue();
        }

        private void ObserveAutoUrshiBloodShardRewardCue()
        {
            if (_autoUrshiBloodShardRewardObserved)
                return;

            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Items == null)
                    return;

                foreach (var item in Hud.Game.Items)
                {
                    if (item == null || item.Location != ItemLocation.Floor || !IsBloodShard(item))
                        continue;

                    // GR Blood Shards are guardian rewards and cannot be player-dropped.
                    // Their first floor appearance is a native reward-sequence cue even when
                    // the pile is off-screen or the player is shard-capped.
                    if (CompleteRewardMode)
                    {
                        if (item.WorldId != Hud.Game.Me.WorldId) continue;
                        
                        TraceAutoUrshiHandoff("shards-seen");
                    }
                    _autoUrshiBloodShardRewardObserved = true;
                    return;
                }
            }
            catch { }
        }

        private void ObserveAutoUrshiLegendaryRewards(long now)
        {
            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Items == null)
                    return;

                IActor protectedChest = GetUnopenedProtectedChest();
                int freeSlots = SafeFreeSlots();
                int range = PostRiftLootRangeYards();

                foreach (var item in Hud.Game.Items)
                {
                    if (item == null || item.Seed == 0 || item.Location != ItemLocation.Floor ||
                        !IsProjectedFloorItemVisible(item) || !IsAutoUrshiCountedLegendaryReward(item))
                        continue;
                    if (IsExcludedPickup(item) || IsSuppressedDroppedItem(item, now) ||
                        IsProtectedChestRisk(item, protectedChest) ||
                        item.CentralXyDistanceToMe > range || WantedPriority(item) < 0 ||
                        !CanFit(item, freeSlots))
                        continue;

                    if (_autoUrshiObservedLegendarySeeds.Add(item.Seed))
                        _autoUrshiObservedLegendaryRewardCount = _autoUrshiObservedLegendarySeeds.Count;
                }
            }
            catch { }
        }

        private void ClearGenericUrshiRecoveryState()
        {
            _genericUrshiRecoverySeed = 0;
            _genericUrshiRecoveryUntilMs = 0;
            _urshiPortalCancelAttempts = 0;
        }

        private void ArmGenericUrshiPickupRecovery(IItem item, bool cleanup, long now)
        {
            if (!_talkToUrshiAfterLoot || !cleanup || item == null)
                return;

            ClearAccidentalUrshiRecoveryState(true);
            _genericUrshiRecoverySeed = item.Seed;
            _genericUrshiRecoveryUntilMs = now + UrshiPanelRecoveryWindowMs;
            _urshiPortalCancelAttempts = 0;
            CacheAccidentalUrshiClickPoint(GetUrshiActor());
        }

        private void ResetAutoUrshiReturnState()
        {
            // Routine Urshi reset must not cancel an EN/ordinary-loot route.
            if(_lootNavKind=="urshi")ClearLootNavigation();

            _autoUrshiNavigationWorldId = 0;
            _urshiRetryUntil=_urshiRetryAt=0;
            _urshiRetryUsed=false;
            _autoUrshiMobilityBlockedUntil = 0;
            _autoUrshiReturnProbeTick = 0;
            _autoUrshiReturnProbeMs = 0;
            _autoUrshiHasLastSeenWorld = false;
            _autoUrshiLastSeenX = 0f;
            _autoUrshiLastSeenY = 0f;
            _autoUrshiLastSeenZ = 0f;
            _autoUrshiLastSeenMs = 0;
            _nextAutoUrshiReturnMs = 0;
            _autoUrshiReturnClicks = 0;
            _autoUrshiReturning = false;
            _autoUrshiActorPathActive = false;
            _autoUrshiApproachAborted = false;
            ResetAutoUrshiApproachSample();
        }

        private void TrackAutoUrshiReturnState(bool postRiftCleanup, long now, IActor urshi)
        {
            if (!_talkToUrshiAfterLoot || !postRiftCleanup)
                return;

            try
            {
                if (urshi != null && urshi.FloorCoordinate != null && urshi.WorldId == Hud.Game.Me.WorldId)
                {
                    _autoUrshiHasLastSeenWorld = true;
                    _autoUrshiLastSeenX = urshi.FloorCoordinate.X;
                    _autoUrshiLastSeenY = urshi.FloorCoordinate.Y;
                    _autoUrshiLastSeenZ = urshi.FloorCoordinate.Z;
                    _autoUrshiLastSeenMs = now;
                    // Projection alone never owns movement. Keep the map/native
                    // approach alive until a UI-safe hover actually selects Urshi and
                    // the actor click is issued.
                }

            }
            catch { }
        }

private void TrackAutoUrshiNavigationWorld()
        {
            if(_lootNavKind!=null&&_lootNavWorld!=Hud.Game.Me.WorldId)ClearLootNavigation();
            if(!_talkToUrshiAfterLoot)return;
            if(_autoUrshiNavigationWorldId!=Hud.Game.Me.WorldId) {
                ResetAutoUrshiReturnState();_autoUrshiNavigationWorldId=Hud.Game.Me.WorldId;
            }
        }

        private bool HasAutoUrshiFarLootRisk(List<LootCandidate> candidates)
        {
            if (!_talkToUrshiAfterLoot || !_autoUrshiHasLastSeenWorld || candidates == null || candidates.Count == 0)
                return false;

            for (int i = 0; i < candidates.Count; i++)
            {
                var item = candidates[i] != null ? candidates[i].Item : null;
                if (DistanceToLastSeenUrshi(item) >= AutoUrshiFarLootRiskYards)
                    return true;
            }

            return false;
        }

        private float DistanceToLastSeenUrshi(IItem item)
        {
            try
            {
                if (!_autoUrshiHasLastSeenWorld || item == null || item.FloorCoordinate == null)
                    return 0f;

                return item.FloorCoordinate.XYDistanceTo(_autoUrshiLastSeenX, _autoUrshiLastSeenY);
            }
            catch { return 0f; }
        }

        private void TrackVisibleEligibleLootProgress(int count)
        {
            if (_lastVisibleEligibleLootCount >= 0 && count < _lastVisibleEligibleLootCount)
                MarkLootPickupProgress();
            _lastVisibleEligibleLootCount = count;
        }

        private bool RefreshRetryStateAfterLootProgress(List<LootCandidate> candidates, long now)
        {
            if (_lootProgressSerial == 0 || _lastRetryRefreshSerial == _lootProgressSerial || candidates == null || candidates.Count == 0)
                return false;

            bool changed = false;
            bool hasUrshiRisk = false;
            // Consume every progress serial, but refresh only a recently collapsed
            // genuine stack near its last click. Unrelated items keep their cooldowns.
            bool recentStackedProgress = _lastLootProgressMs > 0 &&
                _lastStackedLootClickMs > 0 &&
                now >= _lastLootProgressMs &&
                now >= _lastStackedLootClickMs &&
                _lastLootProgressMs >= _lastStackedLootClickMs &&
                now - _lastLootProgressMs <= StackedLootRotationMemoryMs &&
                now - _lastStackedLootClickMs <= StackedLootRotationMemoryMs;
            double refreshRadius = StackedLootScreenRadiusPx * 2.0d;
            double refreshRadiusSquared = refreshRadius * refreshRadius;
            foreach (var candidate in candidates)
            {
                if (candidate == null || candidate.Item == null) continue;
                if (!recentStackedProgress || candidate.Item.ScreenCoordinate == null ||
                    StackedLootScreenDistanceSquared(candidate.Item) > refreshRadiusSquared)
                    continue;

                int seed = candidate.Item.Seed;
                if (_retryAfterMs.Remove(seed)) changed = true;
                if (_attempts.Remove(seed)) changed = true;
                if (_stackedLootSkipUntilMs.Remove(seed)) changed = true;
                if (candidate.UrshiRisk)
                {
                    hasUrshiRisk = true;
                    if (_urshiMisclicksBySeed.Remove(seed)) changed = true;
                    if (_urshiFallbackTriesBySeed.Remove(seed)) changed = true;
                    if (_urshiFallbackSeed == seed)
                    {
                        _urshiFallbackSeed = 0;
                        _urshiFallbackUntilMs = 0;
                        changed = true;
                    }
                }
            }

            if (hasUrshiRisk)
            {
                ClearUrshiRiskLootHover();
                _nextUrshiRiskClickMs = 0;
                changed = true;
            }

            _lastRetryRefreshSerial = _lootProgressSerial;
            return changed;
        }

        private void PurgeDroppedSuppressions(long now)
        {
            if (_droppedSuppress.Count == 0) return;
            foreach (var seed in _droppedSuppress.Keys.ToArray())
            {
                DropSuppress block = _droppedSuppress[seed];
                if (now >= block.Until || (now >= block.VisibleCheckAfter && !IsVisibleFloorSeed(seed)))
                    _droppedSuppress.Remove(seed);
            }
        }

        private void PurgeStackedLootSkips(long now)
        {
            if (_stackedLootSkipUntilMs.Count == 0) return;
            foreach (var pair in _stackedLootSkipUntilMs.ToArray())
            {
                if (now >= pair.Value || !IsVisibleFloorSeed(pair.Key))
                    _stackedLootSkipUntilMs.Remove(pair.Key);
            }
        }

        private void PurgeCleanupStuckIgnores(long now)
        {
            if (_cleanupStuckIgnoreUntilMs.Count == 0) return;
            foreach (var pair in _cleanupStuckIgnoreUntilMs.ToArray())
            {
                if (now >= pair.Value || !IsVisibleFloorSeed(pair.Key))
                    _cleanupStuckIgnoreUntilMs.Remove(pair.Key);
            }
        }

        private void PurgeRetryState(long now)
        {
            PurgeItemRecoveryWatches();
            if (_attempts.Count != 0)
            {
                foreach (var seed in _attempts.Keys.ToArray())
                    if (!IsVisibleFloorSeed(seed)) _attempts.Remove(seed);
            }

            if (_retryAfterMs.Count != 0)
            {
                foreach (var pair in _retryAfterMs.ToArray())
                {
                    if (now >= pair.Value || !IsVisibleFloorSeed(pair.Key))
                        _retryAfterMs.Remove(pair.Key);
                }
            }

            if (_pickupAcknowledgeUntilMs.Count != 0)
            {
                foreach (var pair in _pickupAcknowledgeUntilMs.ToArray())
                {
                    if (now >= pair.Value || !IsVisibleFloorSeed(pair.Key))
                        _pickupAcknowledgeUntilMs.Remove(pair.Key);
                }
            }

            if (_urshiFallbackSeed != 0 && (now > _urshiFallbackUntilMs || !IsVisibleFloorSeed(_urshiFallbackSeed)))
            {
                _urshiFallbackSeed = 0;
                _urshiFallbackUntilMs = 0;
            }

            if (_urshiFallbackTriesBySeed.Count != 0)
            {
                foreach (var seed in _urshiFallbackTriesBySeed.Keys.ToArray())
                    if (!IsVisibleFloorSeed(seed)) _urshiFallbackTriesBySeed.Remove(seed);
            }

            if (_urshiMisclicksBySeed.Count != 0)
            {
                foreach (var seed in _urshiMisclicksBySeed.Keys.ToArray())
                    if (!IsVisibleFloorSeed(seed)) _urshiMisclicksBySeed.Remove(seed);
            }
        }


        private void PurgeResolvedUrshiArmedState(long now)
        {
            if (_urshiArmedSeed == 0)
                return;

            if (now > _urshiArmedUntilMs || FindVisibleFloorItemBySeed(_urshiArmedSeed) == null)
                ClearUrshiArmedRecoveryState(true);
        }

        private bool IsCleanupStuckIgnored(IItem item, long now)
        {
            long until;
            if (item == null || !_cleanupStuckIgnoreUntilMs.TryGetValue(item.Seed, out until)) return false;
            if (now >= until)
            {
                _cleanupStuckIgnoreUntilMs.Remove(item.Seed);
                return false;
            }
            return true;
        }

        private bool IsSuppressedDroppedItem(IItem item, long now)
        {
            DropSuppress block;
            if (item == null || !_droppedSuppress.TryGetValue(item.Seed, out block)) return false;
            if (now >= block.Until)
            {
                _droppedSuppress.Remove(item.Seed);
                return false;
            }
            return true;
        }

        private bool IsVisibleFloorSeed(int seed)
        {
            return Hud.Game.Items.Any(i => i != null && i.Seed == seed && i.Location == ItemLocation.Floor && IsProjectedFloorItemVisible(i));
        }

        private bool CanTry(IItem item, bool riskyUrshi, long now)
        {
            int n;
            long acknowledgeUntil;
            if (_pickupAcknowledgeUntilMs.TryGetValue(item.Seed, out acknowledgeUntil))
            {
                if (now < acknowledgeUntil) return false;
                _pickupAcknowledgeUntilMs.Remove(item.Seed);
            }

            long retryAt;
            _attempts.TryGetValue(item.Seed, out n);
            if (_retryAfterMs.TryGetValue(item.Seed, out retryAt))
            {
                // Exact selection alone is not pickup progress: an automatic skill
                // can leave an item selected while repeatedly canceling its click.
                // A real movement transition still releases the cooldown immediately.
                bool movedToSelectedItem = !riskyUrshi && _playerMoving && IsExactItemSelected(item);
                if (now < retryAt && !movedToSelectedItem) return false;
                _retryAfterMs.Remove(item.Seed);
            }

            if (riskyUrshi)
            {
                bool fallbackMode = item.Seed == _urshiFallbackSeed && now <= _urshiFallbackUntilMs;

                if (now < _nextUrshiRiskClickMs && _urshiRiskHoverSeed!=item.Seed) return false;

                if (fallbackMode)
                {
                    int fallbackTries;
                    _urshiFallbackTriesBySeed.TryGetValue(item.Seed, out fallbackTries);

                    if (fallbackTries >= UrshiFallbackMaxTries)
                    {
                        _retryAfterMs[item.Seed] = now + UrshiRiskRetryCooldownMs;
                        _nextUrshiRiskClickMs = now + UrshiRiskRetryCooldownMs;
                        _urshiFallbackSeed = 0;
                        _urshiFallbackUntilMs = 0;
                        return false;
                    }

                    return true;
                }

                if (n >= UrshiRiskMaxCycleAttempts)
                {
                    _attempts[item.Seed] = 0;
                    _retryAfterMs[item.Seed] = now + UrshiRiskRetryCooldownMs;
                    _nextUrshiRiskClickMs = now + UrshiRiskRetryCooldownMs;
                    if (_urshiArmedSeed == item.Seed)
                        ClearUrshiArmedRecoveryState(false);
                    return false;
                }
                return true;
            }

            if (n < MaxAttempts)
                return true;

            _attempts[item.Seed] = 0;

            // One bounded positional resync before the legacy long cooldown. This is
            // intentionally outside the normal pickup path and only exists for an item
            // that survived all eight attempts plus the final acknowledgement window.
            if (_pendingStuckResyncSeed == 0 && _stuckResyncUsedSeeds.Add(item.Seed))
            {
                _pendingStuckResyncSeed = item.Seed;
                // Resync is movement only; gear/materials return to their guarded pickup paths.
                _pendingStuckResyncSelectionRetry = true;
                _pendingStuckResyncUiBlocked = false;
                return false;
            }

            _retryAfterMs[item.Seed] = now + (IsNoSpaceMaterialPickup(item)
                ? NoSpacePickupRetryCooldownMs : StuckRetryCooldownMs);
            return false;
        }

        private void ExecutePendingStuckPickupResync(List<LootCandidate> candidates, long now)
        {
            int seed = _pendingStuckResyncSeed;
            bool selectionRetry = _pendingStuckResyncSelectionRetry;
            bool uiBlocked = _pendingStuckResyncUiBlocked;
            _pendingStuckResyncSeed = 0;
            _pendingStuckResyncSelectionRetry = false;
            _pendingStuckResyncUiBlocked = false;
            if (seed == 0) return;

            IItem item = candidates
                .Where(c => c != null && c.Item != null && c.Item.Seed == seed && !c.UrshiRisk)
                .Select(c => c.Item)
                .FirstOrDefault();
            if (!CanStartStuckPickupResync(item))
            {
                _retryAfterMs[seed] = now + StuckRetryCooldownMs;
                return;
            }

            var me = Hud.Game.Me.FloorCoordinate;
            float dx = item.FloorCoordinate.X - me.X;
            float dy = item.FloorCoordinate.Y - me.Y;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            if (dist < 0.05f)
            {
                dx = 1f;
                dy = 0f;
                dist = 1f;
            }

            float ux = dx / dist;
            float uy = dy / dist;
            float wx, wy;
            if (dist <= 6.0f)
            {
                // Cross the apparent item position and finish slightly to one side.
                // This makes the client send a materially different world position
                // instead of another tiny correction inside the same desynced spot.
                float side = (seed & 1) == 0 ? StuckResyncSideYards : -StuckResyncSideYards;
                wx = item.FloorCoordinate.X + ux * StuckResyncOvershootYards - uy * side;
                wy = item.FloorCoordinate.Y + uy * StuckResyncOvershootYards + ux * side;
            }
            else
            {
                float step = uiBlocked ? UiSafeClickResyncStepYards : StuckResyncApproachStepYards;
                wx = me.X + ux * Math.Min(step, Math.Max(2.5f, dist - 2.0f));
                wy = me.Y + uy * Math.Min(step, Math.Max(2.5f, dist - 2.0f));
            }

            int x, y;
            if (!TryProjectAutoUrshiGroundPoint(wx, wy, me.Z, out x, out y))
            {
                _retryAfterMs[seed] = now + StuckRetryCooldownMs;
                return;
            }

            PauseDhStrafeForPickup();
            NativePoint old = new NativePoint();
            bool restore = GetCursorPos(out old);
            if (!TryEmitPickupClick(item, new NativePoint { X = x, Y = y }, "ground_resync"))
            {
                _retryAfterMs[seed] = now + StuckRetryCooldownMs;
                if (restore)
                {
                    ScheduleCursorRestore(old, now);
                    GuardPickupCursorRestore(new NativePoint { X = x, Y = y }, item.WorldId);
                }
                return;
            }

            if (restore)
            {
                ScheduleCursorRestore(old, now);
                // The resync restore must yield to steering or a monitor/world change.
                _pendingCursorRestoreNeedsOwnership = true;
                _pendingCursorRecoveryWorld = Hud.Game.Me.WorldId;
                _pendingCursorRecoveryArea = Hud.Game.Me.SnoArea != null ? Hud.Game.Me.SnoArea.Sno : 0;
                _pendingCursorRecoveryOffsetX = Hud.Window.Offset.X;
                _pendingCursorRecoveryOffsetY = Hud.Window.Offset.Y;
                _pendingCursorRecoveryWidth = Hud.Window.Size.Width;
                _pendingCursorRecoveryHeight = Hud.Window.Size.Height;
            }

            _stuckResyncActiveSeed = seed;
            _stuckResyncMoveGameTick = Hud.Game.CurrentGameTick;
            _stuckResyncWorld = Hud.Game.Me.WorldId;
            _stuckResyncOriginX = me.X; _stuckResyncOriginY = me.Y;
            _stuckResyncOffsetX = Hud.Window.Offset.X; _stuckResyncOffsetY = Hud.Window.Offset.Y;
            _stuckResyncWidth = Hud.Window.Size.Width; _stuckResyncHeight = Hud.Window.Size.Height;
            _stuckResyncSelectionRetry = selectionRetry;
            _stuckResyncPhase = StuckResyncPhase.WaitForIdle;
            _stuckResyncReadyMs = now + StuckResyncMoveMinMs;
            _stuckResyncDeadlineMs = now + StuckResyncMoveMaxMs;
            _stuckResyncHasRestorePoint = false;
            _attempts[seed] = 0;
            _pickupAcknowledgeUntilMs.Remove(seed);
            _retryAfterMs.Remove(seed);
            _lastClickMs = now;
        }

        private bool HandleActiveStuckPickupResync(long now)
        {
            int seed = _stuckResyncActiveSeed;
            if (seed == 0 || _stuckResyncPhase == StuckResyncPhase.None)
                return false;

            IItem item = FindFloorItemBySeed(seed);
            if (item == null)
            {
                ClearActiveStuckPickupResync(true);
                return false;
            }

            if (Hud == null || Hud.Game == null || Hud.Game.Me == null || Hud.Window == null ||
                !Hud.Window.IsForeground || Hud.Game.IsPaused || Hud.Game.IsLoading ||
                Hud.Game.Me.Powers == null || Hud.Game.Me.Powers.CantMove ||
                IsBlockingLootUiOpen() || item.Location != ItemLocation.Floor || !IsProjectedFloorItemVisible(item) ||
                item.FloorCoordinate == null || !item.FloorCoordinate.IsValid ||
                Hud.Game.Me.FloorCoordinate == null || !Hud.Game.Me.FloorCoordinate.IsValid ||
                Hud.Game.Me.WorldId != _stuckResyncWorld || Hud.Window.Offset.X != _stuckResyncOffsetX
                || Hud.Window.Offset.Y != _stuckResyncOffsetY || Hud.Window.Size.Width != _stuckResyncWidth
                || Hud.Window.Size.Height != _stuckResyncHeight || WantedPriority(item) < 0 || !CanFit(item, SafeFreeSlots())
                || IsUrshiRisk(item, GetUrshiActor()) || HasStuckResyncHazardNear(item, StuckResyncHazardYards))
            {
                FailActiveStuckPickupResync(seed, now);
                return true;
            }

            PauseDhStrafeForPickup();
            if (_stuckResyncPhase == StuckResyncPhase.WaitForIdle)
            {
                double moveX = Hud.Game.Me.FloorCoordinate.X - _stuckResyncOriginX;
                double moveY = Hud.Game.Me.FloorCoordinate.Y - _stuckResyncOriginY;
                bool freshMoved = Hud.Game.CurrentGameTick > _stuckResyncMoveGameTick
                    && moveX * moveX + moveY * moveY >= 0.25;
                if (now < _stuckResyncReadyMs && !freshMoved) return true;

                if (Hud.Game.Me.AnimationState != AcdAnimationState.Idle)
                {
                    if (now < _stuckResyncDeadlineMs)
                        return true;
                    FailActiveStuckPickupResync(seed, now);
                    return true;
                }

                // Reuse the native-confirmed item pipeline after the ground step.
                // Holding an unconfirmed LMB can walk/attack instead of collecting.
                // Urshi-risk pickup still uses its separate exact-selection guard.
                if (_stuckResyncSelectionRetry)
                {
                    ClearActiveStuckPickupResync(false);
                    ClearMaterialHoverState(true);
                    _retryAfterMs.Remove(seed);
                    return false;
                }

                int x, y;
                if (!TryGetUiSafeItemClickPoint(item, 0, false, false, out x, out y))
                {
                    FailActiveStuckPickupResync(seed, now);
                    return true;
                }

                PauseDhStrafeForPickup();
                NativePoint restorePoint = new NativePoint();
                bool restore = GetCursorPos(out restorePoint);
                if (!TrySetCursorForWorldClick(x, y))
                {
                    FailActiveStuckPickupResync(seed, now);
                    return true;
                }

                _stuckResyncRestorePoint = restorePoint;
                _stuckResyncHasRestorePoint = restore;
                MouseLeftDown();
                _stuckResyncPhase = StuckResyncPhase.HoldPickup;
                _stuckResyncDeadlineMs = now + StuckResyncPickupHoldMs;
                _lastClickSeed = seed;
                _lastClickMs = now;
                return true;
            }

            if (_stuckResyncPhase == StuckResyncPhase.HoldPickup)
            {
                if (now < _stuckResyncDeadlineMs)
                    return true;

                MouseLeftUp();
                if (_stuckResyncHasRestorePoint)
                    ScheduleCursorRestore(_stuckResyncRestorePoint, now);
                _stuckResyncHasRestorePoint = false;
                _stuckResyncPhase = StuckResyncPhase.Verify;
                _stuckResyncDeadlineMs = now + StuckResyncVerifyMs;
                return true;
            }

            if (_stuckResyncPhase == StuckResyncPhase.Verify)
            {
                if (item.Location != ItemLocation.Floor || !IsProjectedFloorItemVisible(item))
                {
                    ClearActiveStuckPickupResync(false);
                    return false;
                }

                if (now < _stuckResyncDeadlineMs)
                    return true;

                FailActiveStuckPickupResync(seed, now);
                return true;
            }

            FailActiveStuckPickupResync(seed, now);
            return true;
        }

        private bool CanStartStuckPickupResync(IItem item)
        {
            return item != null && item.Location == ItemLocation.Floor && IsProjectedFloorItemVisible(item) &&
                item.FloorCoordinate != null && item.FloorCoordinate.IsValid &&
                Hud != null && Hud.Game != null && Hud.Game.Me != null &&
                Hud.Game.Me.FloorCoordinate != null && Hud.Game.Me.FloorCoordinate.IsValid &&
                !IsUrshiRisk(item, GetUrshiActor()) &&
                !HasStuckResyncHazardNear(item, StuckResyncHazardYards);
        }

        private IItem FindFloorItemBySeed(int seed)
        {
            if (seed == 0 || Hud == null || Hud.Game == null || Hud.Game.Items == null)
                return null;
            try
            {
                return Hud.Game.Items.FirstOrDefault(i => i != null && i.Seed == seed && i.Location == ItemLocation.Floor);
            }
            catch { return null; }
        }

        private void FailActiveStuckPickupResync(int seed, long now)
        {
            ClearActiveStuckPickupResync(true);
            if (seed != 0)
            {
                _attempts[seed] = 0;
                _pickupAcknowledgeUntilMs.Remove(seed);
                _retryAfterMs[seed] = now + StuckRetryCooldownMs;
            }
        }

        private void ClearActiveStuckPickupResync(bool releaseMouse)
        {
            if (releaseMouse && _stuckResyncPhase == StuckResyncPhase.HoldPickup)
                MouseLeftUp();
            if (releaseMouse && _stuckResyncHasRestorePoint)
            {
                try
                {
                    if (Hud != null && Hud.Window != null && Hud.Window.IsForeground)
                        SetCursorPos(_stuckResyncRestorePoint.X, _stuckResyncRestorePoint.Y);
                }
                catch { }
            }

            _stuckResyncActiveSeed = 0;
            _stuckResyncMoveGameTick = int.MinValue;
            _stuckResyncWorld = 0;
            _stuckResyncOriginX = _stuckResyncOriginY = 0;
            _stuckResyncOffsetX = _stuckResyncOffsetY = _stuckResyncWidth = _stuckResyncHeight = 0;
            _stuckResyncSelectionRetry = false;
            _stuckResyncPhase = StuckResyncPhase.None;
            _stuckResyncReadyMs = 0;
            _stuckResyncDeadlineMs = 0;
            _stuckResyncHasRestorePoint = false;
            _stuckResyncRestorePoint = new NativePoint();
        }

        private bool HasStuckResyncHazardNear(IItem item, float yards)
        {
            if (item == null || item.FloorCoordinate == null) return true;
            try
            {
                foreach (IActor actor in Hud.Game.Actors)
                {
                    if (actor == null || actor.FloorCoordinate == null || !actor.FloorCoordinate.IsValid ||
                        !IsHazardousSelectedInteractable(actor))
                        continue;
                    if (item.FloorCoordinate.XYDistanceTo(actor.FloorCoordinate.X, actor.FloorCoordinate.Y) <= yards)
                        return true;
                }
            }
            catch { return true; }
            return false;
        }

        private LootCandidate SelectBestCandidate(List<LootCandidate> candidates, bool wideCleanup, long now, bool respectStackedSkip, bool farUrshiLootRisk)
        {
            List<LootCandidate> eligible = candidates
                .Where(c => !respectStackedSkip || !IsStackedLootTemporarilySkipped(c.Item, now))
                .ToList();

            LootCandidate best = eligible
                .OrderBy(c => c.UrshiRisk ? 1 : 0)
                .ThenBy(c => c.Item.Seed == _lastClickSeed ? 1 : 0)
                .ThenByDescending(c => farUrshiLootRisk ? DistanceToLastSeenUrshi(c.Item) : 0f)
                .ThenBy(c => wideCleanup ? 0 : c.Priority)
                .ThenBy(c => c.Item.CentralXyDistanceToMe)
                .ThenBy(c => c.Priority)
                .FirstOrDefault();

            if (best == null) return null;
            bool lowRows=wideCleanup && respectStackedSkip && !farUrshiLootRisk &&
                best.Item.CentralXyDistanceToMe<=_normalPickupRangeYards && best.Item.ScreenCoordinate!=null;
            if (!lowRows && (_lastStackedLootClickMs == 0 || now - _lastStackedLootClickMs > StackedLootRotationMemoryMs))
                return best;

            List<LootCandidate> cluster = eligible
                .Where(c => c != null && c.Item != null
                    && c.UrshiRisk == best.UrshiRisk
                    && c.Item.ScreenCoordinate!=null && best.Item.ScreenCoordinate!=null
                    && (!lowRows || c.Item.CentralXyDistanceToMe<=_normalPickupRangeYards)
                    && IsStackedLootPair(c.Item, best.Item))
                .ToList();

            if (cluster.Count < 2)
                return best;

            // Use the existing click-base projection; never click an unverified screen row.
            if(lowRows)
            {
                LootCandidate lowest=null;
                int bottom=int.MinValue;
                foreach(var row in cluster)
                {
                    if(row.Item.Seed==_lastClickSeed) continue;
                    int x,y;
                    GetItemClickBase(row.Item,IsNoSpaceMaterialPickup(row.Item),out x,out y);
                    if(y>bottom || (y==bottom && lowest!=null && row.Item.Seed==best.Item.Seed))
                    { bottom=y; lowest=row; }
                }
                if(lowest!=null) return lowest;
            }
            // A collapsing floor-label stack is faster and more reliable when the next
            // click jumps away from the previous label position instead of chasing the
            // newly adjacent row. This changes only candidate order; Urshi-risk items
            // still use the normal hover/selection validation before any click.
            return cluster
                .OrderBy(c => c.Item.Seed == _lastClickSeed ? 1 : 0)
                .ThenByDescending(c => StackedLootScreenDistanceSquared(c.Item))
                .ThenBy(c => wideCleanup ? 0 : c.Priority)
                .ThenBy(c => c.Item.CentralXyDistanceToMe)
                .ThenBy(c => c.Priority)
                .FirstOrDefault() ?? best;
        }

        private LootCandidate GetCommittedWideCleanupCandidate(List<LootCandidate> candidates, bool wideCleanup, bool stackedLoot)
        {
            if (!wideCleanup || _wideCleanupCommittedSeed == 0)
            {
                _wideCleanupCommittedSeed = 0;
                return null;
            }

            LootCandidate committed = candidates.FirstOrDefault(c =>
                c != null && c.Item != null && c.Item.Seed == _wideCleanupCommittedSeed);

            // Rotate stacked labels only within normal pickup range. While approaching,
            // keep the native pathfinder destination until floor or retry state releases it.
            if (committed == null || (committed.Item.CentralXyDistanceToMe <= _normalPickupRangeYards &&
                stackedLoot && IsStackedWithAnother(committed, candidates)))
            {
                _wideCleanupCommittedSeed = 0;
                return null;
            }

            return committed;
        }

        private LootCandidate GetSelectedStackedMaterialCandidate(LootCandidate anchor, List<LootCandidate> candidates)
        {
            if (anchor == null || anchor.Item == null || anchor.UrshiRisk
                || _materialHoverSeed != anchor.Item.Seed || !IsNoSpaceMaterialPickup(anchor.Item)
                || Hud.Game.CurrentGameTick <= _materialProbeTick)
                return null;

            NativePoint cursor;
            if (!GetCursorPos(out cursor) || !IsSafeSyntheticWorldClick(cursor.X, cursor.Y))
                return null;
            double dx = cursor.X - _materialHoverX;
            double dy = cursor.Y - _materialHoverY;
            double radius = Math.Max(3.0d, 4.0d * UiScale());
            if (dx * dx + dy * dy > radius * radius)
                return null;

            // All entries already passed wanted/fit/range/retry guards. Clear a
            // selectable material from the same pile instead of chasing its neighbor.
            foreach (LootCandidate candidate in candidates)
            {
                if (candidate.Item == null || candidate.Item.Seed == anchor.Item.Seed
                    || candidate.UrshiRisk || candidate.Priority > anchor.Priority
                    || !IsNoSpaceMaterialPickup(candidate.Item)
                    || !IsStackedLootPair(anchor.Item, candidate.Item))
                    continue;
                if (IsExactItemSelected(candidate.Item) && IsCursorNearMaterialBase(candidate.Item, cursor))
                    return candidate;
            }
            return null;
        }

        private LootCandidate GetHazardHoverCandidate(List<LootCandidate> candidates)
        {
            if (_hazardHoverSeed == 0 || candidates == null)
                return null;

            LootCandidate pending = candidates.FirstOrDefault(c =>
                c != null && c.Item != null && c.Item.Seed == _hazardHoverSeed);
            if (pending != null)
                return pending;

            ClearHazardHoverState(true, Hud.Game.CurrentRealTimeMilliseconds);
            return null;
        }

        private double StackedLootScreenDistanceSquared(IItem item)
        {
            try
            {
                if (item == null || item.ScreenCoordinate == null) return 0d;
                double x = item.ScreenCoordinate.X + Hud.Window.Offset.X - _lastStackedLootClickX;
                double y = item.ScreenCoordinate.Y + Hud.Window.Offset.Y - _lastStackedLootClickY;
                return x * x + y * y;
            }
            catch { return 0d; }
        }

        private void RememberStackedLootClick(IItem item, long now)
        {
            try
            {
                if (item == null || item.ScreenCoordinate == null || Hud == null || Hud.Window == null) return;
                _lastStackedLootClickX = (int)Math.Round(item.ScreenCoordinate.X + Hud.Window.Offset.X);
                _lastStackedLootClickY = (int)Math.Round(item.ScreenCoordinate.Y + Hud.Window.Offset.Y);
                _lastStackedLootClickMs = now;
            }
            catch { }
        }

        private bool IsStackedLootTemporarilySkipped(IItem item, long now)
        {
            long until;
            if (item == null || !_stackedLootSkipUntilMs.TryGetValue(item.Seed, out until))
                return false;
            if (now < until)
                return true;
            _stackedLootSkipUntilMs.Remove(item.Seed);
            return false;
        }

        private bool HasStackedLootCluster(List<LootCandidate> candidates)
        {
            if (candidates == null || candidates.Count < 2) return false;
            for (int i = 0; i < candidates.Count; i++)
                if (IsStackedWithAnother(candidates[i], candidates))
                    return true;
            return false;
        }

        private bool IsStackedWithAnother(LootCandidate candidate, List<LootCandidate> candidates)
        {
            if (candidate == null || candidate.Item == null || candidate.Item.ScreenCoordinate == null || candidates == null)
                return false;

            for (int i = 0; i < candidates.Count; i++)
            {
                LootCandidate other = candidates[i];
                if (other == null || other == candidate || other.Item == null || other.Item.Seed == candidate.Item.Seed || other.Item.ScreenCoordinate == null)
                    continue;
                if (other.UrshiRisk != candidate.UrshiRisk)
                    continue;
                if (IsStackedLootPair(candidate.Item, other.Item))
                    return true;
            }
            return false;
        }

        private bool IsStackedLootPair(IItem a, IItem b)
        {
            float dx = a.ScreenCoordinate.X - b.ScreenCoordinate.X;
            float dy = a.ScreenCoordinate.Y - b.ScreenCoordinate.Y;
            if (dx * dx + dy * dy <= StackedLootScreenRadiusPx * StackedLootScreenRadiusPx)
                return true;
            return a.FloorCoordinate != null && b.FloorCoordinate != null && a.FloorCoordinate.XYDistanceTo(b.FloorCoordinate) <= StackedLootWorldRadiusYards;
        }

        private void PauseDhStrafeForPickup()
        {
            try
            {
                s7o_DHStrafePrimaryPlugin strafe = Hud.GetPlugin<s7o_DHStrafePrimaryPlugin>();
                if (strafe != null && strafe.Enabled)
                    strafe.PauseForAutoLootPickup();
            }
            catch { }
            NotifyOptionalInputOwners(false);
        }

        private void StopDhStrafeForUrshiHandoff()
        {
            try
            {
                s7o_DHStrafePrimaryPlugin strafe = Hud.GetPlugin<s7o_DHStrafePrimaryPlugin>();
                if (strafe != null)
                    strafe.StopForAutoLootUrshiHandoff();
            }
            catch { }
            NotifyOptionalInputOwners(true);
        }

        private bool CanOptionalInputOwnersYieldForPickup()
        {
            foreach (var plugin in Hud.AllPlugins)
            {
                if (plugin == null || !plugin.Enabled) continue;
                var guard = plugin as IS7oAutoLootPickupGuard;
                if (guard == null) continue;
                try { if (!guard.CanYieldForAutoLootPickup) return false; }
                catch { } // An optional module failure must not disable ordinary pickup globally.
            }
            return true;
        }

        private void NotifyOptionalInputOwners(bool stopForUrshi)
        {
            foreach (var plugin in Hud.AllPlugins)
            {
                var handoff = plugin as IS7oAutoLootInputHandoff;
                if (handoff == null) continue;
                try
                {
                    if (stopForUrshi) handoff.StopForAutoLootUrshiHandoff();
                    else if (plugin.Enabled) handoff.PauseForAutoLootPickup();
                }
                catch { } // One optional module must not block other recipients.
            }
        }

        private bool RequiresPostRiftHover(bool cleanup)
        {
            return cleanup && _postRiftCleanupStartedMs!=0 && !_autoUrshiHandoffCommitted
                && !_autoUrshiTalkDone && GetUrshiActor()!=null;
        }
        private void ClickItem(IItem item, bool riskyUrshi, bool cleanup, bool stackedLoot, long now)
        {
            riskyUrshi=riskyUrshi || RequiresPostRiftHover(cleanup);
            PauseDhStrafeForPickup();
            // If an Urshi-risk hover became ordinary loot, finish its owned restore first.
            if (!riskyUrshi && _materialHoverSeed != 0) ClearMaterialHoverState(true);

            NativePoint old = new NativePoint();
            bool restore = !cleanup && GetCursorPos(out old);
            int tries = 0;
            _attempts.TryGetValue(item.Seed, out tries);

            if (riskyUrshi && _ultrawideStackedHoverSeed != 0)
                ClearUltrawideStackedHoverState();

            if (riskyUrshi && HandleUrshiRiskLootHoverClick(item, tries, cleanup, stackedLoot, now, old, restore))
                return;

            // Ordinary materials keep the proven immediate-click path. Waiting for
            // exact hover confirmation here fought movement and delayed the first click.
            if (riskyUrshi && IsNoSpaceMaterialPickup(item) &&
                HandleMaterialConfirmedRetry(item, tries, cleanup, stackedLoot, now, old, restore))
                return;

            if (!riskyUrshi &&
                HandleUltrawideStackedConfirmedClick(item, tries, cleanup, stackedLoot, now, old, restore))
                return;

            IActor selectedBeforeMove = GetSelectedActorSafe();
            bool hazardHoverPending = _hazardHoverSeed == item.Seed;
            int pointAttempt = tries + (hazardHoverPending ? _hazardHoverProbe : 0);
            int x = 0, y = 0;
            bool currentHover = !riskyUrshi && TryGetCurrentItemHoverPoint(item, out x, out y);
            bool hasClickPoint = currentHover || TryGetUiSafeItemClickPoint(item, pointAttempt, cleanup, stackedLoot, out x, out y);

            if (!hasClickPoint)
            {
                if (hazardHoverPending)
                    ClearHazardHoverState(true, now);
                // Rotate away briefly instead of hammering a label that currently overlaps UI.
                _retryAfterMs[item.Seed] = now + Math.Max(75, StackedLootSkipMs);
                RegisterUiBlockedMiss(item, now);
                _lastClickMs = now;
                return;
            }

            bool needsHazardPreview = hazardHoverPending || IsHazardousSelectedInteractable(selectedBeforeMove);
            if (needsHazardPreview && !TrySetCursorForWorldClick(x, y))
            {
                if (hazardHoverPending)
                    ClearHazardHoverState(true, now);
                ClearUiBlockedMisses(item.Seed);
                _retryAfterMs[item.Seed] = now + Math.Max(75, StackedLootSkipMs);
                _lastClickMs = now;
                return;
            }

            if (hazardHoverPending)
            {
                if (IsHazardousSelectedInteractable(selectedBeforeMove))
                {
                    _hazardHoverProbe++;
                    if (_hazardHoverProbe >= HazardHoverMaxCollections)
                    {
                        _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                        ClearHazardHoverState(true, now);
                    }
                    return;
                }

                if (!cleanup && _hazardHoverHasRestorePoint)
                {
                    old = _hazardHoverRestorePoint;
                    restore = true;
                }
                ClearHazardHoverState(false, now);
            }
            else if (IsHazardousSelectedInteractable(selectedBeforeMove))
            {
                _hazardHoverSeed = item.Seed;
                _hazardHoverInputExpireMs = now + CursorRestoreExpireMs;
                _hazardHoverProbe = 1;
                _hazardHoverHasRestorePoint = restore;
                _hazardHoverRestorePoint = old;
                return;
            }

            CommitItemClick(item, tries, cleanup, stackedLoot, now, old, restore,
                false, new NativePoint { X = x, Y = y });
        }

        // Recover only after an actual click leaves this identity on the floor after
        // its acknowledgement window. Cached exactSelected=false is not failure proof.
        private bool NeedsItemRecovery(IItem item)
        {
            ItemRecoveryWatch watch;
            int attempts;
            bool watched = item != null && _itemRecoveryWatches.TryGetValue(item.Seed, out watch)
                && watch.Ann == item.AnnId && watch.Acd == item.AcdId && watch.Required;
            // If the bounded watch cache is full, still never send blind gear retries.
            return item != null && item.CentralXyDistanceToMe <= _normalPickupRangeYards
                && (watched || (!IsNoSpaceMaterialPickup(item) && _itemRecoveryWatches.Count >= ItemRecoveryMaxWatches
                    && _attempts.TryGetValue(item.Seed, out attempts) && attempts > 0));
        }

        private void RecordItemClick(IItem item, bool confirmedRecovery)
        {
            // A far cleanup click is a pathfinder approach, not a failed pickup.
            if (item == null || item.CentralXyDistanceToMe > _normalPickupRangeYards) return;
            ItemRecoveryWatch watch;
            if (!_itemRecoveryWatches.TryGetValue(item.Seed, out watch) || watch.Ann != item.AnnId || watch.Acd != item.AcdId)
            {
                // The source list is native floor state; this bound keeps recovery
                // memory modest even in very large reward piles.
                if (_itemRecoveryWatches.Count >= ItemRecoveryMaxWatches && !_itemRecoveryWatches.ContainsKey(item.Seed)) return;
                watch = new ItemRecoveryWatch { Ann = item.AnnId, Acd = item.AcdId };
                _itemRecoveryWatches[item.Seed] = watch;
            }
            watch.LastClickTick = Hud.Game.CurrentGameTick;
            watch.AbsentTicks = 0;
            if (confirmedRecovery) { watch.ConfirmedClicks++; watch.Required = true; }
            else if (++watch.FastClicks >= (IsNoSpaceMaterialPickup(item) ? MaterialFastClicksBeforeRecovery : 1)) watch.Required = true;
        }

        private bool IsItemRecoveryClickLimitReached(IItem item)
        {
            ItemRecoveryWatch watch;
            return item != null && item.CentralXyDistanceToMe <= _normalPickupRangeYards &&
                _itemRecoveryWatches.TryGetValue(item.Seed, out watch) &&
                watch.ConfirmedClicks >= ItemRecoveryMaxConfirmedClicks;
        }

        private void PurgeItemRecoveryWatches()
        {
            if (_itemRecoveryWatches.Count == 0) return;
            int tick = Hud.Game.CurrentGameTick;
            if (tick == _itemRecoveryWatchTick) return;
            _itemRecoveryWatchTick = tick;
            foreach (var watch in _itemRecoveryWatches.Values) watch.AbsentTicks++;
            // One native cache traversal per fresh tick while item watches exist;
            // offscreen floor objects retain their recovery budget.
            foreach (IItem item in Hud.Game.Items)
            {
                ItemRecoveryWatch watch;
                if (item != null && item.Location == ItemLocation.Floor &&
                    _itemRecoveryWatches.TryGetValue(item.Seed, out watch) && watch.Ann == item.AnnId && watch.Acd == item.AcdId)
                    watch.AbsentTicks = 0;
            }
            _itemRecoveryRetire.Clear();
            foreach (var pair in _itemRecoveryWatches)
                if (pair.Value.AbsentTicks >= 2) _itemRecoveryRetire.Add(pair.Key);
            foreach (int seed in _itemRecoveryRetire)
            {
                if (_itemRecoverySeed == seed) ClearItemRecoveryState(true);
                _itemRecoveryWatches.Remove(seed);
            }
        }

        private void StartItemRecovery(LootCandidate target, bool cleanup, bool stackedLoot, long now)
        {
            IItem item = target.Item;
            ItemRecoveryWatch watch;
            if (!_itemRecoveryWatches.TryGetValue(item.Seed, out watch) || watch.Ann != item.AnnId || watch.Acd != item.AcdId)
            {
                if (_itemRecoveryWatches.Count >= ItemRecoveryMaxWatches && !_itemRecoveryWatches.ContainsKey(item.Seed))
                {
                    _retryAfterMs[item.Seed] = now + StuckRetryCooldownMs;
                    return;
                }
                watch = new ItemRecoveryWatch { Ann = item.AnnId, Acd = item.AcdId, Required = true };
                _itemRecoveryWatches[item.Seed] = watch;
            }
            // Same-tick floor/hover data cannot describe the previous actual click.
            if (Hud.Game.CurrentGameTick <= watch.LastClickTick)
            {
                return;
            }
            if (watch.ConfirmedClicks >= ItemRecoveryMaxConfirmedClicks)
            {
                QueueItemRecoveryResync(item, now, "confirmed_hover_no_pickup_after_ack");
                return;
            }
            ClearMaterialHoverState(true);
            ClearUltrawideStackedHoverState();
            ClearHazardHoverState(true, now);
            ProcessPendingCursorRestore(now);
            _pendingCursorRestore = false;
            // A fresh, already selected item needs no preview/confirmation frame.
            // Its actual click acknowledgement and confirmed-click limit stay intact.
            int hitX, hitY;
            NativePoint userPoint;
            if (TryGetCurrentItemHoverPoint(item, out hitX, out hitY) && GetCursorPos(out userPoint))
            {
                PauseDhStrafeForPickup();
                int tries; _attempts.TryGetValue(item.Seed, out tries);
                CommitItemRecoveryClick(target, tries, cleanup, stackedLoot, now, userPoint, true,
                    new NativePoint { X = hitX, Y = hitY });
                return;
            }
            _itemRecoverySeed = item.Seed;
            _itemRecoveryAnn = item.AnnId;
            _itemRecoveryAcd = item.AcdId;
            _itemRecoveryWorld = item.WorldId;
            _itemRecoveryProbe = 0;
            _itemRecoveryDeadlineMs = now + ItemRecoveryWatchdogMs;
            _itemRecoveryHasRestorePoint = GetCursorPos(out _itemRecoveryRestorePoint);
            if (!_itemRecoveryHasRestorePoint)
            {
                ClearItemRecoveryState(false);
                return;
            }
            _itemRecoveryOffsetX = Hud.Window.Offset.X;
            _itemRecoveryOffsetY = Hud.Window.Offset.Y;
            _itemRecoveryWidth = Hud.Window.Size.Width;
            _itemRecoveryHeight = Hud.Window.Size.Height;
            PositionItemRecoveryProbe(item, now);
        }

        private bool HandleItemRecovery(List<LootCandidate> ready, List<LootCandidate> candidates,
            bool cleanup, bool stackedLoot, long now)
        {
            int intendedSeed = _itemRecoverySeed;
            LootCandidate intended = candidates.FirstOrDefault(c => c.Item.Seed == intendedSeed &&
                c.Item.AnnId == _itemRecoveryAnn && c.Item.AcdId == _itemRecoveryAcd &&
                c.Item.CentralXyDistanceToMe <= _normalPickupRangeYards);
            if (intended == null)
            {
                ClearItemRecoveryState(true);
                return false;
            }
            if (intended.Item.WorldId != _itemRecoveryWorld ||
                Hud.Window.Offset.X != _itemRecoveryOffsetX || Hud.Window.Offset.Y != _itemRecoveryOffsetY ||
                Hud.Window.Size.Width != _itemRecoveryWidth || Hud.Window.Size.Height != _itemRecoveryHeight)
            {
                ClearItemRecoveryState(false);
                return true;
            }
            NativePoint cursor;
            if (!GetCursorPos(out cursor))
            {
                ClearItemRecoveryState(false);
                return true;
            }
            // Steering is expected during drive-by pickup. Retain its current point
            // for restoration, without discarding a valid native item hover.
            if (_itemRecoveryHasRestorePoint)
            {
                // Each OS motion sample is counted once, even if several collections
                // share a game tick. Translate steering back around the user's origin.
                _itemRecoveryRestorePoint.X += cursor.X - _itemRecoverySteeringSample.X;
                _itemRecoveryRestorePoint.Y += cursor.Y - _itemRecoverySteeringSample.Y;
            }
            _itemRecoverySteeringSample = cursor;
            PauseDhStrafeForPickup();
            if (now >= _itemRecoveryDeadlineMs)
            {
                ClearItemRecoveryState(true);
                QueueItemRecoveryResync(intended.Item, now, "native_hover_watchdog");
                return true;
            }
            int tick = Hud.Game.CurrentGameTick;
            if (tick < _itemRecoveryTick)
            {
                ClearItemRecoveryState(true);
                return true;
            }
            if (tick == _itemRecoveryTick) return true;
            // Convert native client cursor to the same desktop space as SetCursorPos.
            NativePoint nativeCursor = new NativePoint {
                X = Hud.Window.CursorX + Hud.Window.Offset.X, Y = Hud.Window.CursorY + Hud.Window.Offset.Y
            };
            _itemRecoveryTick = tick;
            IActor selected = GetSelectedActorSafe();
            LootCandidate actual = GetNativeItemRecoveryCandidate(ready, selected);
            // Free also exposes native item highlight when SelectedActor is absent.
            // An explicit non-item actor never falls through to item highlight.
            if (actual != null && IsSafeSyntheticWorldClick(nativeCursor.X, nativeCursor.Y))
            {
                NativePoint restorePoint = _itemRecoveryRestorePoint;
                bool restore = _itemRecoveryHasRestorePoint;
                uint intendedAnn = _itemRecoveryAnn;
                int probe = _itemRecoveryProbe;
                NativePoint issuedPoint = nativeCursor;
                int tries; _attempts.TryGetValue(actual.Item.Seed, out tries);
                bool actualStacked = stackedLoot && IsStackedWithAnother(actual, candidates);
                // The selected item and native cursor belong to the fresh snapshot.
                // Click that known hit point, not an OS cursor that the user moved.
                // Movement and button input are one indivisible Windows batch.
                // Keep all eligibility/context guards; cursor drift is normal steering.
                NativePoint finalCursor;
                if (!GetCursorPos(out finalCursor) ||
                    Hud.Game.Me == null || Hud.Game.Me.WorldId != _itemRecoveryWorld ||
                    Hud.Window.Offset.X != _itemRecoveryOffsetX || Hud.Window.Offset.Y != _itemRecoveryOffsetY ||
                    Hud.Window.Size.Width != _itemRecoveryWidth || Hud.Window.Size.Height != _itemRecoveryHeight ||
                    IsBlockingLootUiOpen() || !IsSafeSyntheticWorldClick(issuedPoint.X, issuedPoint.Y)
                    || actual.Item.Location != ItemLocation.Floor || WantedPriority(actual.Item) < 0
                    || !CanFit(actual.Item, SafeFreeSlots()))
                {
                    ClearItemRecoveryState(false);
                    return true;
                }
                if (restore)
                {
                    // Add only motion since the earlier OS sample; do not count the
                    // full probe delta a second time after handoff/telemetry reads.
                    restorePoint.X += finalCursor.X - cursor.X;
                    restorePoint.Y += finalCursor.Y - cursor.Y;
                }
                ClearItemRecoveryState(false);
                CommitItemRecoveryClick(actual, tries, cleanup, actualStacked, now, restorePoint, restore, issuedPoint);
                return true;
            }
            if (++_itemRecoveryProbe >= ItemRecoveryMaxProbes)
            {
                ClearItemRecoveryState(true);
                QueueItemRecoveryResync(intended.Item, now, "native_hover_probes_exhausted");
                return true;
            }
            PositionItemRecoveryProbe(intended.Item, now);
            return true;
        }

        private LootCandidate GetNativeItemRecoveryCandidate(List<LootCandidate> ready, IActor selected)
        {
            if (selected != null)
                return IsSelectedActorItem(selected) ? ready.FirstOrDefault(c => c.Item.AnnId == selected.AnnId) : null;
            LootCandidate highlighted = null;
            foreach (LootCandidate candidate in ready)
            {
                if (!candidate.Item.IsSelected) continue;
                if (highlighted != null) return null; // Native highlight must be unambiguous.
                highlighted = candidate;
            }
            return highlighted;
        }

        private void GetItemRecoveryProbePoint(IItem item, int probe, out int x, out int y)
        {
            // These are search points, never click authority. Keep the proven label
            // estimate and two native projections; no arbitrary pixel-offset sweep.
            if (probe == 0 && TryGetCurrentItemHoverPoint(item, out x, out y)) return;
            if (probe == 1 && TryGetFloorClickPoint(item, out x, out y)) return;
            if (probe == 2)
            {
                try
                {
                    var collision = item.CollisionCoordinate;
                    var projected = collision != null && collision.IsValid ? collision.ToScreenCoordinate(true, true) : null;
                    if (projected != null && !float.IsNaN(projected.X) && !float.IsInfinity(projected.X)
                        && !float.IsNaN(projected.Y) && !float.IsInfinity(projected.Y))
                    {
                        x = (int)Math.Round(projected.X + Hud.Window.Offset.X);
                        y = (int)Math.Round(projected.Y + Hud.Window.Offset.Y);
                        return;
                    }
                }
                catch { }
            }
            GetItemClickBase(item, IsNoSpaceMaterialPickup(item), out x, out y);
        }

        private bool TryGetCurrentItemHoverPoint(IItem item, out int x, out int y)
        {
            x = y = 0;
            if (!IsExactItemSelected(item)) return false;
            x = Hud.Window.CursorX + Hud.Window.Offset.X;
            y = Hud.Window.CursorY + Hud.Window.Offset.Y;
            if (!IsSafeSyntheticWorldClick(x, y)) { x = y = 0; return false; }
            return true;
        }

        private void PositionItemRecoveryProbe(IItem item, long now)
        {
            int x = 0, y = 0;
            // Skip guarded UI points within the same finite geometry budget.
            while (_itemRecoveryProbe < ItemRecoveryMaxProbes)
            {
                if (item.ScreenCoordinate == null) break;
                GetItemRecoveryProbePoint(item, _itemRecoveryProbe, out x, out y);
                if (IsSafeSyntheticWorldClick(x, y)) break;
                _itemRecoveryProbe++;
            }
            if (_itemRecoveryProbe >= ItemRecoveryMaxProbes || item.ScreenCoordinate == null)
            {
                ClearItemRecoveryState(true);
                QueueItemRecoveryResync(item, now, "safe_probe_unavailable");
                return;
            }
            PauseDhStrafeForPickup();
            if (!TrySetCursorForWorldClick(x, y))
            {
                ClearItemRecoveryState(true);
                _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                return;
            }
            _itemRecoveryPoint = new NativePoint { X = x, Y = y };
            _itemRecoverySteeringSample = _itemRecoveryPoint;
            _itemRecoveryTick = Hud.Game.CurrentGameTick;
        }


        // These are pickup requests, not server acknowledgements or proof of desync.
        private void NoteUrshiPickupRequest(LootCandidate actual,bool cleanup,long now)
        {
            if(!cleanup||!actual.UrshiRisk||_postRiftCleanupStartedMs==0
                ||actual.Item.CentralXyDistanceToMe>_normalPickupRangeYards)return;
            // Protect the first close-range request too; do not wait for a second click.
            _pickupAcknowledgeUntilMs[actual.Item.Seed]=now+PickupAcknowledgeMs;
            ItemRecoveryWatch watch;
            if(!_itemRecoveryWatches.TryGetValue(actual.Item.Seed,out watch)
                ||watch.Ann!=actual.Item.AnnId||watch.Acd!=actual.Item.AcdId)return;
            var point=Hud.Game.Me.FloorCoordinate;
            if(point==null||!point.IsValid)return;
            double dx=point.X-watch.UrshiRequestX,dy=point.Y-watch.UrshiRequestY;
            if(watch.UrshiWindowAt==0||watch.UrshiProgressSerial!=_lootProgressSerial
                ||dx*dx+dy*dy>=MovementThresholdYards*MovementThresholdYards) {
                watch.UrshiWindowAt=now;watch.UrshiRequests=0;
            }
            watch.UrshiRequests++;
            watch.UrshiLastRequestAt=now;watch.UrshiProgressSerial=_lootProgressSerial;
            watch.UrshiRequestX=point.X;watch.UrshiRequestY=point.Y;
            DiagUrshiRecovery("URSHI_ACK_GUARD",actual.Item,null,now,watch.UrshiRequests);
        }

        private void NoteUrshiHoverMiss(IItem item,long now)
        {
            if(item==null || _postRiftCleanupStartedMs==0)return;
            ItemRecoveryWatch w;
            if(!_itemRecoveryWatches.TryGetValue(item.Seed,out w) || w.Ann!=item.AnnId || w.Acd!=item.AcdId)
            {
                if(_itemRecoveryWatches.Count>=ItemRecoveryMaxWatches)return;
                w=new ItemRecoveryWatch {Ann=item.AnnId,Acd=item.AcdId};_itemRecoveryWatches[item.Seed]=w;
            }
            if(w.UrshiProgressSerial!=_lootProgressSerial){w.UrshiHoverMisses=0;w.UrshiWindowAt=now;}
            w.UrshiProgressSerial=_lootProgressSerial;w.UrshiHoverMisses++;
            w.UrshiHoverAt=now;w.UrshiHoverTick=Hud.Game.CurrentGameTick;
            var point=Hud.Game.Me.FloorCoordinate;w.UrshiRequestX=point.X;w.UrshiRequestY=point.Y;
            if(w.UrshiWindowAt==0)w.UrshiWindowAt=now;
        }

        private LootCandidate SelectUrshiMovementRecovery(List<LootCandidate> ready,
            List<LootCandidate> candidates,long now)
        {
            if(_postRiftCleanupStartedMs==0||_autoUrshiHandoffCommitted||_autoUrshiTalkDone
                ||_itemRecoverySeed!=0||_urshiRiskHoverSeed!=0||_pendingCursorRestore
                ||_playerMoving||Hud.Game.Me.AnimationState!=AcdAnimationState.Idle
                ||Hud.Game.Me.Powers==null||Hud.Game.Me.Powers.CantMove)return null;
            var me=Hud.Game.Me;var point=me.FloorCoordinate;
            if(point==null||!point.IsValid)return null;
            foreach(var failed in candidates) {
                ItemRecoveryWatch watch;
                if(failed==null||failed.Item==null||!failed.UrshiRisk
                    ||failed.Item.Location!=ItemLocation.Floor||failed.Item.WorldId!=me.WorldId
                    ||failed.Item.CentralXyDistanceToMe>_normalPickupRangeYards
                    ||!_itemRecoveryWatches.TryGetValue(failed.Item.Seed,out watch)
                    ||watch.Ann!=failed.Item.AnnId||watch.Acd!=failed.Item.AcdId
                    ||watch.UrshiMovementOffered||(watch.UrshiRequests<2 && watch.UrshiHoverMisses<3)
                    ||watch.UrshiProgressSerial!=_lootProgressSerial
                    ||now<watch.UrshiWindowAt||now-watch.UrshiWindowAt<ItemRecoveryWatchdogMs
                    ||(watch.UrshiRequests>=2 && (now<watch.UrshiLastRequestAt||now-watch.UrshiLastRequestAt<PickupAcknowledgeMs
                        ||Hud.Game.CurrentGameTick<=watch.LastClickTick))
                    ||(watch.UrshiRequests<2 && Hud.Game.CurrentGameTick<=watch.UrshiHoverTick))continue;
                double dx=point.X-watch.UrshiRequestX,dy=point.Y-watch.UrshiRequestY;
                if(dx*dx+dy*dy>=MovementThresholdYards*MovementThresholdYards)continue;
                if(GetUrshiActor()==null)return null;
                // Use the existing ready list and actor/item approach. Never inject an
                // unverified ground click next to Urshi or loosen NPC click guards.
                var alternate=ready.Where(c=>c!=null&&c.Item!=null&&c.Item.AcdId!=failed.Item.AcdId
                    &&c.Item.Location==ItemLocation.Floor&&c.Item.WorldId==me.WorldId
                    &&c.Item.FloorCoordinate!=null&&c.Item.FloorCoordinate.IsValid
                    &&Math.Abs(c.Item.FloorCoordinate.Z-point.Z)<=4
                    &&c.Item.CentralXyDistanceToMe>_normalPickupRangeYards
                    &&c.Item.CentralXyDistanceToMe<=_normalPickupRangeYards+StuckResyncApproachStepYards)
                    .OrderBy(c=>c.UrshiRisk?1:0).ThenBy(c=>c.Priority)
                    .ThenBy(c=>c.Item.CentralXyDistanceToMe).FirstOrDefault();
                if(alternate==null)continue;
                watch.UrshiMovementOffered=true; // At most once per watched item identity.
                _urshiMovementTargetSeed=alternate.Item.Seed;
                _urshiMovementTargetAnn=alternate.Item.AnnId;_urshiMovementTargetAcd=alternate.Item.AcdId;
                _urshiMovementTargetUntilMs=now+StuckResyncMoveMaxMs;
                _wideCleanupCommittedSeed=alternate.Item.Seed;
                DiagUrshiRecovery("URSHI_MOVEMENT_RECOVERY",failed.Item,alternate.Item,now,watch.UrshiRequests);
                return alternate;
            }
            return null;
        }

        private bool RequireUrshiMovementTarget(IItem anchor,long now)
        {
            return anchor!=null&&now<_urshiMovementTargetUntilMs
                &&anchor.Seed==_urshiMovementTargetSeed&&anchor.AnnId==_urshiMovementTargetAnn
                &&anchor.AcdId==_urshiMovementTargetAcd;
        }
        private void DiagUrshiRecovery(string kind,IItem item,IItem alternate,long now,int requests) { }

        private void CommitItemRecoveryClick(LootCandidate actual, int tries, bool cleanup, bool stackedLoot,
            long now, NativePoint restorePoint, bool restore, NativePoint issuedPoint)
        {
            bool fallback = actual.UrshiRisk && actual.Item.Seed == _urshiFallbackSeed && now <= _urshiFallbackUntilMs;
            long fallbackUntil = _urshiFallbackUntilMs;
            if (cleanup && (!stackedLoot || actual.Item.CentralXyDistanceToMe > _normalPickupRangeYards))
                _wideCleanupCommittedSeed = actual.Item.Seed;
            else if (!cleanup || _wideCleanupCommittedSeed == actual.Item.Seed)
                _wideCleanupCommittedSeed = 0;
            if (!CommitItemClick(actual.Item, tries, cleanup, stackedLoot, now, restorePoint, restore, true, issuedPoint)) return;
            // Recovery-origin restoration remains protected by ownership/context.
            // Ordinary schedules retain their proven immediate-path behavior.
            _pendingCursorRestoreNeedsOwnership = restore && _pendingCursorRestore;
            if (_pendingCursorRestoreNeedsOwnership)
            {
                _pendingCursorOwnedPoint = issuedPoint;
                _pendingCursorHasOwnedPoint = true;
                _pendingCursorRecoveryWorld = actual.Item.WorldId;
                _pendingCursorRecoveryArea = Hud.Game.Me.SnoArea != null ? Hud.Game.Me.SnoArea.Sno : 0;
                _pendingCursorRecoveryOffsetX = Hud.Window.Offset.X;
                _pendingCursorRecoveryOffsetY = Hud.Window.Offset.Y;
                _pendingCursorRecoveryWidth = Hud.Window.Size.Width;
                _pendingCursorRecoveryHeight = Hud.Window.Size.Height;
            }
            NoteUrshiPickupRequest(actual,cleanup,now);
            if (!actual.UrshiRisk) return;
            // Fresh native Item identity provides the risk guard; preserve the existing
            // Urshi recovery/fallback bookkeeping without another cursor move.
            if (fallback)
            {
                int fallbackTries; _urshiFallbackTriesBySeed.TryGetValue(actual.Item.Seed, out fallbackTries);
                _urshiFallbackTriesBySeed[actual.Item.Seed] = fallbackTries + 1;
                _urshiFallbackSeed = actual.Item.Seed;
                _urshiFallbackUntilMs = fallbackUntil;
            }
            ClearGenericUrshiRecoveryState();
            ClearAccidentalUrshiRecoveryState();
            _nextUrshiRiskClickMs = now + UrshiRiskClickDelayMs;
            _urshiArmedUntilMs = now + UrshiPanelRecoveryWindowMs;
            _urshiArmedSeed = actual.Item.Seed;
            _nextUrshiSpaceMs = 0;
            _urshiSpaceAttempts = 0;
            _urshiPortalCancelAttempts = 0;
            CacheAccidentalUrshiClickPoint(GetUrshiActor());
        }

        private void QueueItemRecoveryResync(IItem item, long now, string reason)
        {
            if (_pendingStuckResyncSeed != 0 || _stuckResyncActiveSeed != 0) return;
            if (!_stuckResyncUsedSeeds.Add(item.Seed))
            {
                _retryAfterMs[item.Seed] = now + NoSpacePickupRetryCooldownMs;
                ItemRecoveryWatch exhausted;
                if (_itemRecoveryWatches.TryGetValue(item.Seed, out exhausted)) exhausted.ConfirmedClicks = 0;
                return;
            }
            ItemRecoveryWatch watch;
            if (_itemRecoveryWatches.TryGetValue(item.Seed, out watch)) watch.ConfirmedClicks = 0;
            _pendingStuckResyncSeed = item.Seed;
            _pendingStuckResyncSelectionRetry = true;
            _pendingStuckResyncUiBlocked = false;
        }

        private bool IsCursorAtOwnedPoint(NativePoint cursor, NativePoint issued)
        {
            double dx = cursor.X - issued.X, dy = cursor.Y - issued.Y;
            double radius = Math.Max(3.0d, 4.0d * UiScale());
            return dx * dx + dy * dy <= radius * radius;
        }

        private void ClearItemRecoveryState(bool restoreCursor)
        {
            NativePoint cursor;
            if (restoreCursor && _itemRecoveryHasRestorePoint && Hud != null && Hud.Game != null &&
                Hud.Game.Me != null && Hud.Game.Me.WorldId == _itemRecoveryWorld && Hud.Window != null && Hud.Window.IsForeground &&
                Hud.Window.Offset.X == _itemRecoveryOffsetX && Hud.Window.Offset.Y == _itemRecoveryOffsetY &&
                Hud.Window.Size.Width == _itemRecoveryWidth && Hud.Window.Size.Height == _itemRecoveryHeight &&
                GetCursorPos(out cursor) && IsCursorAtOwnedPoint(cursor, _itemRecoveryPoint))
                SetCursorPos(_itemRecoveryRestorePoint.X, _itemRecoveryRestorePoint.Y);
            _itemRecoverySeed = 0;
            _itemRecoveryAnn = _itemRecoveryAcd = _itemRecoveryWorld = 0;
            _itemRecoveryProbe = _itemRecoveryTick = 0;
            _itemRecoveryDeadlineMs = 0;
            _itemRecoveryHasRestorePoint = false;
            _itemRecoveryPoint = _itemRecoveryRestorePoint = _itemRecoverySteeringSample = new NativePoint();
        }

        private bool HandleUltrawideStackedConfirmedClick(IItem item, int tries, bool cleanup, bool stackedLoot,
            long now, NativePoint old, bool restore)
        {
            if (!cleanup || !stackedLoot || !UseUltrawideStackedSelectionConfirmation() ||
                item == null || IsNoSpaceMaterialPickup(item))
            {
                if (_ultrawideStackedHoverSeed != 0)
                    ClearUltrawideStackedHoverState();
                return false;
            }

            int tick = Hud.Game.CurrentGameTick;
            if (_ultrawideStackedHoverSeed != 0 && _ultrawideStackedHoverSeed != item.Seed)
                ClearUltrawideStackedHoverState();

            if (_ultrawideStackedHoverSeed == item.Seed)
            {
                NativePoint cursor;
                bool haveCursor = GetCursorPos(out cursor);
                double ownershipRadius = Math.Max(3.0d, 4.0d * UiScale());
                double dx = haveCursor ? cursor.X - _ultrawideStackedHoverX : double.MaxValue;
                double dy = haveCursor ? cursor.Y - _ultrawideStackedHoverY : double.MaxValue;
                bool cursorOwned = haveCursor && dx * dx + dy * dy <= ownershipRadius * ownershipRadius;

                // A fresh game tick must recognize this exact item before LMB is sent.
                if (cursorOwned && tick > _ultrawideStackedHoverTick && IsExactItemSelected(item) &&
                    IsSafeSyntheticWorldClick(cursor.X, cursor.Y))
                {
                    ClearUltrawideStackedHoverState();
                    CommitItemClick(item, tries, cleanup, stackedLoot, now, old, restore);
                    _pickupAcknowledgeUntilMs[item.Seed] = now + PickupAcknowledgeMs;
                    return true;
                }

                // A manual cursor move immediately yields control without clicking.
                if (!cursorOwned)
                {
                    ClearUltrawideStackedHoverState();
                    _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                    _lastClickMs = now;
                    return true;
                }

                if (tick <= _ultrawideStackedHoverTick)
                    return true;

                if (now >= _ultrawideStackedHoverExpireMs ||
                    _ultrawideStackedHoverProbe + 1 >= StackedHoverMaxProbes)
                {
                    ClearUltrawideStackedHoverState();
                    _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                    _lastClickMs = now;
                    return true;
                }

                _ultrawideStackedHoverProbe++;
            }
            else
            {
                _ultrawideStackedHoverSeed = item.Seed;
                _ultrawideStackedHoverProbe = 0;
                _ultrawideStackedHoverExpireMs = now + StackedHoverExpireMs;
            }

            int x, y;
            int pointAttempt = Math.Max(0, tries) + _ultrawideStackedHoverProbe;
            if (!TryGetUiSafeItemClickPoint(item, pointAttempt, cleanup, true, out x, out y))
            {
                ClearUltrawideStackedHoverState();
                _retryAfterMs[item.Seed] = now + Math.Max(75, StackedLootSkipMs);
                RegisterUiBlockedMiss(item, now);
                _lastClickMs = now;
                return true;
            }

            if (!TrySetCursorForWorldClick(x, y))
            {
                ClearUltrawideStackedHoverState();
                ClearUiBlockedMisses(item.Seed);
                _retryAfterMs[item.Seed] = now + Math.Max(75, StackedLootSkipMs);
                _lastClickMs = now;
                return true;
            }

            _ultrawideStackedHoverX = x;
            _ultrawideStackedHoverY = y;
            _ultrawideStackedHoverTick = tick;
            return true;
        }

        private void ClearUltrawideStackedHoverState()
        {
            _ultrawideStackedHoverSeed = 0;
            _ultrawideStackedHoverX = 0;
            _ultrawideStackedHoverY = 0;
            _ultrawideStackedHoverProbe = 0;
            _ultrawideStackedHoverTick = 0;
            _ultrawideStackedHoverExpireMs = 0;
        }

        private bool HandleMaterialConfirmedRetry(IItem item, int tries, bool cleanup, bool stackedLoot, long now, NativePoint old, bool restore)
        {
            int tick = Hud.Game.CurrentGameTick;
            NativePoint cursor;
            if (_materialHoverSeed == item.Seed)
            {
                bool haveCursor = GetCursorPos(out cursor);
                double ownershipRadius = Math.Max(3.0d, 4.0d * UiScale());
                double dx = haveCursor ? cursor.X - _materialHoverX : double.MaxValue;
                double dy = haveCursor ? cursor.Y - _materialHoverY : double.MaxValue;
                bool cursorOwned = haveCursor && dx * dx + dy * dy <= ownershipRadius * ownershipRadius;

                // Native selection is the click authority. Check it before cursor
                // ownership so harmless projection/movement drift cannot discard a
                // confirmed material target between adjacent collection frames.
                if (haveCursor && IsExactItemSelected(item) && IsCursorNearMaterialBase(item, cursor) &&
                    IsSafeSyntheticWorldClick(cursor.X, cursor.Y))
                {
                    NativePoint restorePoint = _materialHoverRestorePoint;
                    bool restoreAfterClick = _materialHoverHasRestorePoint;
                    ClearMaterialHoverState(false);
                    CommitItemClick(item, tries, cleanup, stackedLoot, now, restorePoint, restoreAfterClick);
                    return true;
                }

                // A material label can share its zero-lift point with another item.
                // Confirm that overlap twice, then use the ordinary proven label lift;
                // the exact selected actor remains mandatory before any click.
                if (cursorOwned && _materialProbeIndex == 0 && tick > _materialProbeTick
                    && _materialLiftFallbackSeed != item.Seed && IsDifferentItemSelected(item))
                {
                    _materialProbeTick = tick;
                    if (_materialOverlapSeed == item.Seed)
                        _materialOverlapChecks++;
                    else
                    {
                        _materialOverlapSeed = item.Seed;
                        _materialOverlapChecks = 1;
                    }

                    if (_materialOverlapChecks >= 2)
                    {
                        _materialLiftFallbackSeed = item.Seed;
                        _materialProbeIndex = 1;
                        _materialProbeTick = tick;
                        _materialHoverExpireMs = now + CursorRestoreExpireMs;
                    }
                }

                // Never fight a manual cursor move or another plugin that has taken control.
                if (!cursorOwned)
                {
                    ClearMaterialHoverState(false);
                    ResetMaterialSelectionMisses();
                    _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                    _lastClickMs = now;
                    return true;
                }

                // Give native selection fresh ticks to acknowledge this point.
                // Exact selection above still commits immediately; only misses advance.
                if (tick < _materialProbeTick || tick - _materialProbeTick >= 2)
                {
                    _materialProbeIndex = (_materialProbeIndex + 1) % 8;
                    _materialProbeTick = tick;
                }

                if (now >= _materialHoverExpireMs)
                {
                    ClearMaterialHoverState(true);
                    _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                    RegisterMaterialSelectionMiss(item, now);
                    _lastClickMs = now;
                    return true;
                }
            }
            else
            {
                ClearMaterialHoverState(true);
                _materialHoverSeed = item.Seed;
                if (_materialProbeSeed != item.Seed)
                {
                    _materialProbeSeed = item.Seed;
                    _materialProbeIndex = _materialLiftFallbackSeed == item.Seed ? 1 : 0;
                }
                _materialProbeTick = tick;
                _materialHoverExpireMs = now + CursorRestoreExpireMs;
                _materialHoverHasRestorePoint = restore;
                _materialHoverRestorePoint = old;
            }

            int x, y;
            GetMaterialHoverPoint(item, _materialProbeIndex, out x, out y);
            if (!IsSafeSyntheticWorldClick(x, y) || !TrySetCursorForWorldClick(x, y))
            {
                ClearMaterialHoverState(true);
                ResetMaterialSelectionMisses();
                _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                _lastClickMs = now;
                return true;
            }

            _materialHoverX = x;
            _materialHoverY = y;
            return true;
        }

        private void GetMaterialHoverPoint(IItem item, int probe, out int x, out int y)
        {
            // Native zero lift and the proven ordinary lift precede gentle, existing
            // fallback geometry. The same points serve ordinary material retries;
            // Urshi-risk pickup still requires exact hover confirmation.
            if (probe < 2)
            {
                GetItemClickBase(item, probe == 0, out x, out y);
                return;
            }
            int phase = probe == 2 ? 2 : probe == 3 ? 1 : probe < 6 ? probe - 1 : probe;
            GetClickPoint(item, phase, true, out x, out y);
            int baseX, baseY;
            GetItemClickBase(item, true, out baseX, out baseY);
            float scale = UiScale();
            x = baseX + (int)Math.Round((x - baseX) * scale);
            y = baseY + (int)Math.Round((y - baseY) * scale);
        }

        private bool IsDifferentItemSelected(IItem item)
        {
            if (item == null) return false;
            try
            {
                IActor selected = GetSelectedActorSafe();
                return selected != null && selected.GizmoType == GizmoType.Item && selected.AnnId != item.AnnId;
            }
            catch { return false; }
        }

        private void ClearMaterialFallback(int seed)
        {
            if (_materialProbeSeed == seed)
                _materialProbeSeed = _materialProbeIndex = _materialProbeTick = 0;
            if (_materialLiftFallbackSeed == seed)
                _materialLiftFallbackSeed = 0;
            if (_materialOverlapSeed == seed)
            {
                _materialOverlapSeed = 0;
                _materialOverlapChecks = 0;
            }
        }

        private void RegisterMaterialSelectionMiss(IItem item, long now)
        {
            if (item == null) return;

            if (_materialSelectionMissProgressSerial != _lootProgressSerial ||
                _lastMaterialSelectionMissMs == 0 || now - _lastMaterialSelectionMissMs > CursorRestoreExpireMs * 4)
            {
                _materialSelectionMissProgressSerial = _lootProgressSerial;
                _materialSelectionMisses = 0;
            }
            _lastMaterialSelectionMissMs = now;

            if (++_materialSelectionMisses < MaterialSelectionMissesBeforeResync)
                return;

            _materialSelectionMisses = 0;
            if (_pendingStuckResyncSeed != 0 || _stuckResyncActiveSeed != 0)
                return;

            // One reposition is allowed until any real pickup progress occurs. If
            // selection still cannot be acquired, rotate this seed out temporarily.
            if (_materialResyncProgressSerial == _lootProgressSerial ||
                !_stuckResyncUsedSeeds.Add(item.Seed))
            {
                _retryAfterMs[item.Seed] = now + StuckRetryCooldownMs;
                return;
            }

            _materialResyncProgressSerial = _lootProgressSerial;
            _pendingStuckResyncSeed = item.Seed;
            _pendingStuckResyncSelectionRetry = true;
            _pendingStuckResyncUiBlocked = false;
        }

        private void ResetMaterialSelectionMisses()
        {
            _materialSelectionMisses = 0;
            _materialSelectionMissProgressSerial = _lootProgressSerial;
            _lastMaterialSelectionMissMs = 0;
        }

        private void RegisterUiBlockedMiss(IItem item, long now)
        {
            if (item == null) return;

            if (_uiBlockedSeed != item.Seed || _lastUiBlockedMissMs == 0 ||
                now - _lastUiBlockedMissMs > CursorRestoreExpireMs * 4)
            {
                _uiBlockedSeed = item.Seed;
                _uiBlockedMisses = 0;
            }
            _lastUiBlockedMissMs = now;

            if (++_uiBlockedMisses < UiSafeClickMissesBeforeResync)
                return;

            ClearUiBlockedMisses();
            if (_pendingStuckResyncSeed != 0 || _stuckResyncActiveSeed != 0)
                return;

            if (!_stuckResyncUsedSeeds.Add(item.Seed))
            {
                _retryAfterMs[item.Seed] = now + StuckRetryCooldownMs;
                return;
            }

            _pendingStuckResyncSeed = item.Seed;
            _pendingStuckResyncSelectionRetry = true;
            _pendingStuckResyncUiBlocked = true;
        }

        private void ClearUiBlockedMisses(int seed = 0)
        {
            if (seed != 0 && _uiBlockedSeed != seed) return;
            _uiBlockedSeed = 0;
            _uiBlockedMisses = 0;
            _lastUiBlockedMissMs = 0;
        }

        private bool CommitItemClick(IItem item, int tries, bool cleanup, bool stackedLoot, long now, NativePoint old, bool restore,
            bool confirmedItemRecovery = false, NativePoint? preciseClickPoint = null)
        {
            ClearUiBlockedMisses(item.Seed);
            if (IsNoSpaceMaterialPickup(item))
                ResetMaterialSelectionMisses();
            ClearUrshiArmedRecoveryState(true);
            ArmGenericUrshiPickupRecovery(item, cleanup, now);
            if (preciseClickPoint.HasValue)
            {
                if (!TryEmitPickupClick(item, preciseClickPoint.Value, confirmedItemRecovery ? "native_recovery" : "pickup"))
                {
                    _retryAfterMs[item.Seed] = now + StackedLootSkipMs;
                    _lastClickMs = now;
                    if (restore)
                    {
                        ScheduleCursorRestore(old, now);
                        GuardPickupCursorRestore(preciseClickPoint.Value, item.WorldId);
                    }
                    return false;
                }
            }
            else MouseLeftClick();
            // Count injected clicks only, not failed batches or cursor probes.
            _attempts[item.Seed] = tries + 1;
            RecordItemClick(item, confirmedItemRecovery);
            // Preserve normal REV4 cadence. Its final attempt retains the existing
            // acknowledgement window; failed item recovery uses that watchdog
            // after two confirmed recovery clicks before an early resync decision.
            if (!stackedLoot || tries + 1 >= MaxAttempts ||
                (confirmedItemRecovery && IsItemRecoveryClickLimitReached(item)))
                _pickupAcknowledgeUntilMs[item.Seed] = now + PickupAcknowledgeMs;
            if (restore)
            {
                ScheduleCursorRestore(old, now);
                // Restore only while our snap still owns the cursor. Fresh user
                // steering or a changed window/world must never be rewound.
                if (preciseClickPoint.HasValue) GuardPickupCursorRestore(preciseClickPoint.Value, item.WorldId);
            }
            _lastClickSeed = item.Seed;
            if (stackedLoot)
            {
                if(_pileAttempts==0 || now-_lastStackedLootClickMs>StackedLootRotationMemoryMs || now<_lastStackedLootClickMs)
                { _pileAttempts=0; _pileFirstClick=now; }
                _pileAttempts++;
                RememberStackedLootClick(item, now);
                _stackedLootSkipUntilMs[item.Seed] = now + StackedLootSkipMs;
            }
            _lastCleanupClickFar = cleanup && item.CentralXyDistanceToMe > _normalPickupRangeYards;
            _lastClickMs = now;
            return true;
        }

        private void ClearMaterialHoverState(bool restoreCursor)
        {
            ClearItemRecoveryState(restoreCursor);
            if (restoreCursor && _materialHoverHasRestorePoint)
            {
                NativePoint cursor;
                double ownershipRadius = Math.Max(3.0d, 4.0d * UiScale());
                if (GetCursorPos(out cursor))
                {
                    double dx = cursor.X - _materialHoverX;
                    double dy = cursor.Y - _materialHoverY;
                    if (dx * dx + dy * dy <= ownershipRadius * ownershipRadius)
                        SetCursorPos(_materialHoverRestorePoint.X, _materialHoverRestorePoint.Y);
                }
            }

            _materialHoverSeed = 0;
            _materialHoverX = 0;
            _materialHoverY = 0;
            _materialHoverExpireMs = 0;
            _materialHoverHasRestorePoint = false;
            _materialHoverRestorePoint = new NativePoint();
        }

        private void ClearHazardHoverState(bool restoreCursor, long now)
        {
            if (restoreCursor && _hazardHoverHasRestorePoint)
                ScheduleCursorRestore(_hazardHoverRestorePoint, now);

            _hazardHoverSeed = 0;
            _hazardHoverInputExpireMs = 0;
            _hazardHoverProbe = 0;
            _hazardHoverHasRestorePoint = false;
            _hazardHoverRestorePoint = new NativePoint();
        }

        private static bool IsHazardousSelectedInteractable(IActor actor)
        {
            if (actor == null)
                return false;

            try
            {
                if (actor is IShrine) return true;
                switch (actor.GizmoType)
                {
                    case GizmoType.Chest:
                    case GizmoType.BreakableChest:
                    case GizmoType.LoreChest:
                    case GizmoType.Portal:
                    case GizmoType.TownPortal:
                    case GizmoType.HearthPortal:
                    case GizmoType.PortalDestination:
                    case GizmoType.PageOfFatePortal:
                    case GizmoType.SecretPortal:
                    case GizmoType.BossPortal:
                    case GizmoType.ReturnPointPortal:
                    case GizmoType.DungeonPortal:
                    case GizmoType.ReturnPortal:
                        return true;
                }
            }
            catch { }

            return false;
        }

        private bool IsAnyEligibleLootSelectedNear(IItem anchor)
        {
            if (anchor == null) return false;
            if (anchor.IsSelected) return true;

            try
            {
                if (anchor.FloorCoordinate == null || Hud == null || Hud.Game == null || Hud.Game.Items == null)
                    return false;

                foreach (var item in Hud.Game.Items)
                {
                    if (item == null || item == anchor || item.Location != ItemLocation.Floor || !IsProjectedFloorItemVisible(item) || !item.IsSelected) continue;
                    if (item.FloorCoordinate == null || item.FloorCoordinate.XYDistanceTo(anchor.FloorCoordinate) > StackedLootWorldRadiusYards + 0.8f) continue;
                    if (IsExcludedPickup(item) || WantedPriority(item) < 0) continue;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private bool HasVisibleEligibleLootBlockingUrshiTalk()
        {
            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Items == null) return false;

                long now = Hud.Game.CurrentRealTimeMilliseconds;
                IActor protectedChest = GetUnopenedProtectedChest();
                int freeSlots = SafeFreeSlots();
                int range = _postRiftCleanupStartedMs != 0
                    ? PostRiftLootRangeYards()
                    : _eventPickupRangeYards;

                foreach (var item in Hud.Game.Items)
                {
                    if (item == null || item.Location != ItemLocation.Floor || !IsProjectedFloorItemVisible(item)) continue;
                    if (IsExcludedPickup(item) || IsSuppressedDroppedItem(item, now) || IsCleanupStuckIgnored(item, now)) continue;
                    if (IsProtectedChestRisk(item, protectedChest) || item.CentralXyDistanceToMe > range) continue;
                    if (WantedPriority(item) < 0 || !CanFit(item, freeSlots) || !IsAutoUrshiHandoffLoot(item)) continue;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private bool HandleUrshiRiskLootHoverClick(IItem item, int tries, bool cleanup, bool stackedLoot,
            long now, NativePoint old, bool restore)
        {
            IActor urshi = GetUrshiActor();
            if (urshi == null) return false;
            bool fallbackMode = item.Seed == _urshiFallbackSeed && now <= _urshiFallbackUntilMs;
            int fallbackTries = 0;
            if (fallbackMode) _urshiFallbackTriesBySeed.TryGetValue(item.Seed, out fallbackTries);
            int probe = fallbackMode ? fallbackTries : tries;

            if (_urshiRiskHoverSeed == item.Seed && _urshiRiskHoverDeadlineMs != 0)
            {
                int tick = Hud.Game.CurrentGameTick;
                if(tick==_urshiRiskHoverTick)return true;
                NativePoint realCursor;
                if(!GetCursorPos(out realCursor) || Math.Abs((long)realCursor.X-_urshiRiskHoverX)>2
                    || Math.Abs((long)realCursor.Y-_urshiRiskHoverY)>2)
                { ClearUrshiRiskLootHover();return true; }
                // The fresh native cursor acknowledgement replaces the fixed settle
                // delay. Keep the existing bounded watchdog if the game has not caught up.
                if(Math.Abs((long)Hud.Window.CursorX+Hud.Window.Offset.X-_urshiRiskHoverX)>2
                    || Math.Abs((long)Hud.Window.CursorY+Hud.Window.Offset.Y-_urshiRiskHoverY)>2)
                { if(now<_urshiRiskHoverDeadlineMs)return true;ClearUrshiRiskLootHover();return true; }
                bool sameContext = tick > _urshiRiskHoverTick && Hud.Game.Me.WorldId == _urshiRiskHoverWorld
                    && Hud.Window.Offset.X == _urshiRiskHoverOffsetX && Hud.Window.Offset.Y == _urshiRiskHoverOffsetY
                    && Hud.Window.Size.Width == _urshiRiskHoverWidth && Hud.Window.Size.Height == _urshiRiskHoverHeight;
                NativePoint userPoint = _urshiRiskHoverRestorePoint;
                bool restoreUser = _urshiRiskHoverRestore;
                ClearUrshiRiskLootHover();
                if (!sameContext) return true;

                bool recoveryUiVisible = IsUrshiRecoveryUiVisible();
                IItem actual = recoveryUiVisible ? null : GetConfirmedUrshiLoot(item, GetSelectedActorSafe(), now);
                NativePoint hit = new NativePoint {
                    X = Hud.Window.CursorX + Hud.Window.Offset.X, Y = Hud.Window.CursorY + Hud.Window.Offset.Y
                };
                if (actual != null && IsSafeSyntheticWorldClick(hit.X, hit.Y))
                {
                    int actualTries; _attempts.TryGetValue(actual.Seed, out actualTries);
                    // Native identity and hit point come from one fresh HUD snapshot.
                    // Reuse the atomic move/down/up emitter and its acknowledgement bookkeeping.
                    // A probe, a stale selection, or a non-item actor never authorizes LMB near Urshi.
                    CommitItemRecoveryClick(new LootCandidate(actual, WantedPriority(actual), IsUrshiRisk(actual, urshi)),
                        actualTries, cleanup, stackedLoot, now, userPoint, restoreUser, hit);
                    return true;
                }
                if (restoreUser) ScheduleCursorRestore(userPoint, now);
                // Count a finite search budget without pretending a probe was an injected click.
                _attempts[item.Seed] = tries + 1;
                NoteUrshiHoverMiss(item,now);
                if (fallbackMode) _urshiFallbackTriesBySeed[item.Seed] = fallbackTries + 1;
                _nextUrshiRiskClickMs = now + (recoveryUiVisible ? UrshiPanelConfirmDelayMs : UrshiRiskHoverRetryMs);
                if (probe >= 3) _retryAfterMs[item.Seed] = now + UrshiRiskRotateItemMs;
                return true;
            }
            int x, y;
            if (!IsUrshiRecoveryUiVisible())
            {
                IItem current=GetConfirmedUrshiLoot(item,GetSelectedActorSafe(),now);
                if(current!=null && TryGetCurrentItemHoverPoint(current,out x,out y))
                {
                    int currentTries;_attempts.TryGetValue(current.Seed,out currentTries);
                    CommitItemRecoveryClick(new LootCandidate(current,WantedPriority(current),IsUrshiRisk(current,urshi)),
                        currentTries,cleanup,stackedLoot,now,old,restore,new NativePoint{X=x,Y=y});
                    return true;
                }
            }
            if (!TryGetUrshiSafeFallbackClickPoint(item, urshi, probe, stackedLoot, out x, out y))
            {
                _retryAfterMs[item.Seed] = now + UrshiRiskRetryCooldownMs;
                _nextUrshiRiskClickMs = now + UrshiRiskRetryCooldownMs;
                return true;
            }
            if (!TrySetCursorForWorldClick(x, y)) return true;
            _urshiRiskHoverSeed = item.Seed;
            _urshiRiskHoverX = x; _urshiRiskHoverY = y;
            _urshiRiskHoverTick = Hud.Game.CurrentGameTick;
            _urshiRiskHoverWorld = Hud.Game.Me.WorldId;
            _urshiRiskHoverOffsetX = Hud.Window.Offset.X; _urshiRiskHoverOffsetY = Hud.Window.Offset.Y;
            _urshiRiskHoverWidth = Hud.Window.Size.Width; _urshiRiskHoverHeight = Hud.Window.Size.Height;
            _urshiRiskHoverRestorePoint = old; _urshiRiskHoverRestore = restore;
            _urshiRiskHoverDeadlineMs = now + ItemRecoveryWatchdogMs;
            _nextUrshiRiskClickMs = now + UrshiRiskHoverRetryMs;
            return true;
        }

        private IItem GetConfirmedUrshiLoot(IItem anchor, IActor selected, long now)
        {
            if (selected != null && !IsSelectedActorItem(selected)) return null;
            IItem match = null;
            int freeSlots = SafeFreeSlots();
            foreach (IItem candidate in Hud.Game.Items)
            {
                if (candidate == null || candidate.Location != ItemLocation.Floor
                    || (RequireUrshiMovementTarget(anchor,now)
                        &&(candidate.AcdId!=anchor.AcdId||candidate.AnnId!=anchor.AnnId))
                    || candidate.WorldId != anchor.WorldId
                    || (selected != null ? candidate.AnnId != selected.AnnId : !candidate.IsSelected)) continue;
                if (candidate.FloorCoordinate == null || anchor.FloorCoordinate == null
                    || candidate.FloorCoordinate.XYDistanceTo(anchor.FloorCoordinate) > StackedLootWorldRadiusYards + 0.8f
                    || !IsProjectedFloorItemVisible(candidate) || IsExcludedPickup(candidate)
                    || WantedPriority(candidate) < 0 || !CanFit(candidate, freeSlots)
                    || !IsAutoUrshiHandoffLoot(candidate) || IsSuppressedDroppedItem(candidate, now)
                    || IsCleanupStuckIgnored(candidate, now)) continue;
                long until;
                if ((_retryAfterMs.TryGetValue(candidate.Seed, out until) && now < until)
                    || (_pickupAcknowledgeUntilMs.TryGetValue(candidate.Seed, out until) && now < until)
                    || IsProtectedChestRisk(candidate, GetUnopenedProtectedChest())) continue;
                // An overlapping, eligible item is useful progress; an ambiguous highlight is not.
                if (match != null) return null;
                match = candidate;
            }
            return match;
        }

        private void ClearUrshiRiskLootHover()
        {
            _urshiRiskHoverSeed = 0;
            _urshiRiskHoverDeadlineMs = 0;
            _urshiRiskHoverRestore = false;
            _urshiRiskHoverX = 0;
            _urshiRiskHoverY = 0;
        }

        private void ScheduleCursorRestore(NativePoint point, long now)
        {
            _pendingCursorPoint = point;
            _pendingCursorRestoreNeedsOwnership = false;
            _pendingCursorRecoveryWorld = _pendingCursorRecoveryArea = 0;
            _pendingCursorRecoveryOffsetX = _pendingCursorRecoveryOffsetY = _pendingCursorRecoveryWidth = _pendingCursorRecoveryHeight = 0;
            _pendingCursorHasOwnedPoint = GetCursorPos(out _pendingCursorOwnedPoint);
            _pendingCursorRestore = true;
            _pendingCursorRestoreAtMs = now + CursorRestoreDelayMs;
            _pendingCursorRestoreExpireMs = now + CursorRestoreExpireMs;
        }

        private void ProcessPendingCursorRestore(long now)
        {
            if (!_pendingCursorRestore) return;
            if (now < _pendingCursorRestoreAtMs) return;

            _pendingCursorRestore = false;
            if (now > _pendingCursorRestoreExpireMs || Hud == null || Hud.Window == null || !Hud.Window.IsForeground)
                return;

            NativePoint cursor;
            if (_pendingCursorRestoreNeedsOwnership &&
                (!_pendingCursorHasOwnedPoint || !GetCursorPos(out cursor) || !IsCursorAtOwnedPoint(cursor, _pendingCursorOwnedPoint) ||
                Hud.Game == null || Hud.Game.Me == null || Hud.Game.Me.WorldId != _pendingCursorRecoveryWorld ||
                (Hud.Game.Me.SnoArea != null ? Hud.Game.Me.SnoArea.Sno : 0) != _pendingCursorRecoveryArea ||
                Hud.Window.Offset.X != _pendingCursorRecoveryOffsetX || Hud.Window.Offset.Y != _pendingCursorRecoveryOffsetY ||
                Hud.Window.Size.Width != _pendingCursorRecoveryWidth || Hud.Window.Size.Height != _pendingCursorRecoveryHeight))
            {
                return;
            }
            SetCursorPos(_pendingCursorPoint.X, _pendingCursorPoint.Y);
        }

        private bool UseUltrawideStackedSelectionConfirmation()
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Height <= 0)
                    return false;

                return Hud.Window.Size.Width / (float)Hud.Window.Size.Height >= 2.0f;
            }
            catch
            {
                return false;
            }
        }

        private void GetStackedLootClickPoint(IItem item, int phase, bool cleanup, out int x, out int y)
        {
            int baseX, baseY;
            GetItemClickBase(item, IsNoSpaceMaterialPickup(item), out baseX, out baseY);
            x = baseX;
            y = baseY;

            switch (phase % 12)
            {
                case 1: y = baseY + 18; return;
                case 2: y = baseY - 18; return;
                case 3: y = baseY + 34; return;
                case 4: y = baseY - 34; return;
                case 5: x = baseX - 18; return;
                case 6: x = baseX + 18; return;
                case 7: x = baseX - 18; y = baseY + 18; return;
                case 8: x = baseX + 18; y = baseY + 18; return;
                case 9: x = baseX - 18; y = baseY - 18; return;
                case 10: x = baseX + 18; y = baseY - 18; return;
                case 11:
                    if (cleanup && TryGetFloorClickPoint(item, out x, out y)) return;
                    break;
            }
            x = baseX;
            y = baseY;
        }

        private void GetClickPoint(IItem item, int attempt, bool allowAlternate, out int x, out int y)
        {
            int baseX, baseY;
            GetItemClickBase(item, IsNoSpaceMaterialPickup(item), out baseX, out baseY);
            x = baseX;
            y = baseY;
            if (!allowAlternate) return;

            switch (attempt % 8)
            {
                case 1: y = baseY + 10; return;
                case 2: y = baseY - 10; return;
                case 3: x = baseX - 16; return;
                case 4: x = baseX + 16; return;
                case 5:
                    if (TryGetFloorClickPoint(item, out x, out y)) return;
                    break;
                case 6: x = baseX - 24; y = baseY + 10; return;
                case 7: x = baseX + 24; y = baseY + 10; return;
            }
            x = baseX;
            y = baseY;
        }

        private void GetMaterialClickPoint(IItem item, int attempt, out int x, out int y)
        {
            // Use a confirmed current hover without moving away from its hitbox.
            NativePoint cursor;
            if (GetCursorPos(out cursor) && IsExactItemSelected(item)
                && IsCursorNearMaterialBase(item, cursor))
            {
                x = cursor.X; y = cursor.Y;
                return;
            }
            // First click keeps zero lift. Only failed clicks use the existing scaled
            // ordinary lift and gentle alternate points; do not repeat one missed point.
            GetMaterialHoverPoint(item, Math.Max(0, attempt) % 8, out x, out y);
        }

        private bool IsCursorNearMaterialBase(IItem item, NativePoint point)
        {
            try
            {
                int baseX, baseY;
                GetItemClickBase(item, true, out baseX, out baseY);
                double dx = point.X - baseX;
                double dy = point.Y - baseY;
                double radius = 36.0d * UiScale();
                return dx * dx + dy * dy <= radius * radius;
            }
            catch { return false; }
        }

        private void GetItemClickBase(IItem item, bool noSpaceMaterial, out int x, out int y)
        {
            x = (int)Math.Round((double)item.ScreenCoordinate.X + (double)Hud.Window.Offset.X);
            float lift = noSpaceMaterial ? 0f : Hud.Window.Size.Height / 55f;
            y = (int)Math.Round(item.ScreenCoordinate.Y - lift + Hud.Window.Offset.Y);
        }

        // Native IsOnScreen can retain stock-camera bounds when ZoomAware changes zoom.
        // Raw native projection is authoritative for viewport visibility, without a zoom-plugin dependency.
        // Cache one collection only so repeated reward/recovery scans remain lightweight.
        private struct FloorItemProjection
        {
            public bool Visible;
            public float X, Y;
        }
        private readonly Dictionary<IItem, FloorItemProjection> _floorItemProjectionCache =
            new Dictionary<IItem, FloorItemProjection>();

        private bool IsProjectedFloorItemVisible(IItem item)
        {
            FloorItemProjection projection;
            return TryGetVisibleFloorItemProjection(item, out projection);
        }

        private bool TryGetVisibleFloorItemProjection(IItem item, out FloorItemProjection projection)
        {
            projection = new FloorItemProjection();
            if (item == null) return false;
            // Pickup callbacks can change this same actor from Floor to Inventory within a collection.
            if (item.Location != ItemLocation.Floor || Hud == null || Hud.Game == null || Hud.Game.Me == null ||
                item.WorldId != Hud.Game.Me.WorldId) return false;
            if (_floorItemProjectionCache.TryGetValue(item, out projection)) return projection.Visible;
            try
            {
                var me = Hud != null && Hud.Game != null ? Hud.Game.Me : null;
                var point = item.FloorCoordinate;
                if (me != null && Hud.Window != null && item.Location == ItemLocation.Floor &&
                    item.WorldId == me.WorldId && point != null && point.IsValid &&
                    !float.IsNaN(point.X) && !float.IsInfinity(point.X) &&
                    !float.IsNaN(point.Y) && !float.IsInfinity(point.Y) &&
                    !float.IsNaN(point.Z) && !float.IsInfinity(point.Z))
                {
                    var size = Hud.Window.Size;
                    var screen = point.ToScreenCoordinate(true, true);
                    if (screen != null)
                    {
                        projection.X = screen.X;
                        projection.Y = screen.Y;
                        projection.Visible = size.Width > 0 && size.Height > 0 &&
                            !float.IsNaN(screen.X) && !float.IsInfinity(screen.X) &&
                            !float.IsNaN(screen.Y) && !float.IsInfinity(screen.Y) &&
                            screen.X >= 0f && screen.Y >= 0f &&
                            screen.X < size.Width && screen.Y < size.Height;
                    }
                }
            }
            catch { projection.Visible = false; } // An invalid projection never authorizes a pickup.
            if (_floorItemProjectionCache.Count < 512) _floorItemProjectionCache[item] = projection;
            return projection.Visible;
        }

        private bool TryGetFloorClickPoint(IItem item, out int x, out int y)
        {
            x = y = 0;
            FloorItemProjection projection;
            if (!TryGetVisibleFloorItemProjection(item, out projection)) return false;
            x = (int)Math.Round(projection.X + Hud.Window.Offset.X);
            y = (int)Math.Round(projection.Y + Hud.Window.Offset.Y);
            return true;
        }

        private int WantedPriority(IItem item)
        {
            if (IsExcludedPickup(item)) return -1;
            ActorSnoEnum actor = item.SnoActor != null ? item.SnoActor.Sno : 0;
            uint itemSno = item.SnoItem != null ? item.SnoItem.Sno : 0;

            // Ignore Reusable Parts only during the automatic Guardian-to-Urshi cleanup.
            if (actor == ActorSnoEnum._crafting_assortedparts_05 && _talkToUrshiAfterLoot && _postRiftCleanupStartedMs!=0) return -1;
            if (actor == ActorSnoEnum._horadricrelic) return SkipShardPickup() ? -1 : 0;
            if (IsGreaterRiftKey(actor)) return 1;
            if (IsAngelicCrucible(item)) return _screams ? 4 : -1;
            if (IsPlan(item) || IsWhisper(item)) return 2;
            if (actor == ActorSnoEnum._crafting_looted_reagent_05) return _deathsBreath ? 40 : -1;
            if (_materials && NoSpaceActors.Contains(actor)) return 3;
            if (_gifts && (itemSno == RamaladniGiftSno || actor == ActorSnoEnum._consumable_add_sockets || actor == ActorSnoEnum._consumable_add_sockets_flippy)) return 4;
            if (_screams && (itemSno == PetrifiedScreamSno || actor == ActorSnoEnum._swarmriftkey)) return 4;
            if (_gems && IsGem(item)) return 5;
            if (IsLegendaryLike(item))
            {
                if (item.AncientRank >= 2) return _primals ? 10 : -1;
                if (item.AncientRank == 1) return _ancients ? 11 : -1;
                return _legendaries ? 12 : -1;
            }
            if (_trash && (item.IsRare || item.IsMagic || item.IsNormal)) return 100;
            return -1;
        }

        private bool CanFit(IItem item, int freeSlots)
        {
            if (item == null) return false;
            if (IsNoSpacePickup(item)) return true;
            if (item.AccountBound && !item.BoundToMyAccount) return false;
            if (HasMatchingStack(item)) return true;
            if (freeSlots <= 0) return false;
            if (item.SnoItem == null) return freeSlots > 0;

            int width = Math.Max(1, item.SnoItem.ItemWidth);
            int height = Math.Max(1, item.SnoItem.ItemHeight);
            return HasFreeInventoryFootprint(width, height);
        }

        private void UpdateInventoryFullAlert(List<LootCandidate> visibleCandidates, int freeSlots)
        {
            bool capacityBlocked = false;
            int blockedWidth = 1;
            int blockedHeight = 1;
            if (visibleCandidates != null)
            {
                for (int i = 0; i < visibleCandidates.Count; i++)
                {
                    LootCandidate candidate = visibleCandidates[i];
                    IItem item = candidate != null ? candidate.Item : null;
                    if (item == null || IsNoSpacePickup(item) || HasMatchingStack(item))
                        continue;
                    if (item.AccountBound && !item.BoundToMyAccount)
                        continue;
                    if (!CanFit(item, freeSlots))
                    {
                        capacityBlocked = true;
                        if (item.SnoItem != null)
                        {
                            blockedWidth = Math.Max(1, item.SnoItem.ItemWidth);
                            blockedHeight = Math.Max(1, item.SnoItem.ItemHeight);
                        }
                        break;
                    }
                }
            }

            int total = 0;
            try { total = Math.Max(0, Hud.Game.Me.InventorySpaceTotal); }
            catch { }
            int used = Math.Max(0, Math.Min(total, total - Math.Max(0, freeSlots)));

            if (_inventoryFullAlertActive)
            {
                bool capacityRecovered = total != _inventoryFullAlertTotal ||
                    HasFreeInventoryFootprint(Math.Max(1, _inventoryFullAlertWidth), Math.Max(1, _inventoryFullAlertHeight));
                if (!capacityRecovered)
                    return;

                _inventoryFullAlertActive = false;
                _inventoryFullAlertUsed = 0;
                _inventoryFullAlertTotal = 0;
                _inventoryFullAlertWidth = 0;
                _inventoryFullAlertHeight = 0;
            }

            if (!capacityBlocked)
                return;

            _inventoryFullAlertActive = true;
            _inventoryFullAlertUsed = used;
            _inventoryFullAlertTotal = total;
            _inventoryFullAlertWidth = blockedWidth;
            _inventoryFullAlertHeight = blockedHeight;

            try
            {
                s7o_TipsHelper tips = Hud.GetPlugin<s7o_TipsHelper>();
                if (tips != null && tips.Enabled)
                    tips.ShowInventoryFullAlert(used, total);
            }
            catch { }
        }

        private static bool IsPlan(IItem item)
        {
            return item != null && item.SnoActor != null && PlanActors.Contains(item.SnoActor.Sno);
        }

        private bool HasFreeInventoryFootprint(int width, int height)
        {
            try
            {
                IPlayer me = Hud != null && Hud.Game != null ? Hud.Game.Me : null;
                if (me == null || Hud.Inventory == null) return false;

                int total = me.InventorySpaceTotal;
                if (total <= 0) return false;

                const int columns = 10;
                int rows = (total + columns - 1) / columns;
                width = Math.Max(1, width);
                height = Math.Max(1, height);
                if (width > columns || height > rows) return false;

                var occupied = new bool[total];
                foreach (IItem inventoryItem in Hud.Inventory.ItemsInInventory)
                {
                    if (inventoryItem == null || inventoryItem.InventoryX < 0 || inventoryItem.InventoryY < 0)
                        continue;

                    int itemWidth = inventoryItem.SnoItem != null ? Math.Max(1, inventoryItem.SnoItem.ItemWidth) : 1;
                    int itemHeight = inventoryItem.SnoItem != null ? Math.Max(1, inventoryItem.SnoItem.ItemHeight) : 1;
                    for (int y = 0; y < itemHeight; y++)
                    {
                        for (int x = 0; x < itemWidth; x++)
                        {
                            int slot = (inventoryItem.InventoryY + y) * columns + inventoryItem.InventoryX + x;
                            if (slot >= 0 && slot < total)
                                occupied[slot] = true;
                        }
                    }
                }

                for (int y = 0; y <= rows - height; y++)
                {
                    for (int x = 0; x <= columns - width; x++)
                    {
                        bool fits = true;
                        for (int iy = 0; iy < height && fits; iy++)
                        {
                            for (int ix = 0; ix < width; ix++)
                            {
                                int slot = (y + iy) * columns + x + ix;
                                if (slot >= total || occupied[slot])
                                {
                                    fits = false;
                                    break;
                                }
                            }
                        }

                        if (fits) return true;
                    }
                }

                return false;
            }
            catch { return false; }
        }

        private bool HasMatchingStack(IItem item)
        {
            // A shared actor SNO is not proof that two plans/consumables can merge.
            // Unidentified drops require a free slot, even if an identified stack exists.
            // Unknown stack limits also require space; no seasonal item list is needed.
            if (item == null || item.SnoItem == null || item.Unidentified || item.SnoItem.StackSize <= 1)
                return false;

            return Hud.Inventory.ItemsInInventory.Any(i => i != null && i.SnoItem != null &&
                !i.Unidentified && i.SnoItem.Sno == item.SnoItem.Sno &&
                i.Quantity > 0 && i.Quantity < i.SnoItem.StackSize);
        }

        private static bool IsStackable(IItem item)
        {
            if (item == null || item.SnoItem == null) return false;
            if (item.SnoItem.StackSize > 1) return true;
            return item.StatList != null && item.StatList.Any(q => q != null && q.Id == "ItemStackQuantityLo#1048575");
        }

        private bool IsNoSpacePickup(IItem item)
        {
            if (item == null || item.SnoActor == null) return false;
            ActorSnoEnum actor = item.SnoActor.Sno;
            return actor == ActorSnoEnum._horadricrelic || IsGreaterRiftKey(actor) || NoSpaceActors.Contains(actor);
        }

        private bool IsNoSpaceMaterialPickup(IItem item)
        {
            if (item == null || item.SnoActor == null) return false;
            return NoSpaceActors.Contains(item.SnoActor.Sno);
        }

        private static bool IsExcludedPickup(IItem item)
        {
            if (item == null || item.SnoActor == null) return true;
            ActorKind kind = item.SnoActor.Kind;
            return kind == ActorKind.HealthGlobe || kind == ActorKind.PowerGlobe || kind == ActorKind.RiftOrb || kind == ActorKind.Gold;
        }

        private static bool IsGreaterRiftKey(ActorSnoEnum actor)
        {
            int sno = (int)actor;
            return actor == ActorSnoEnum._lootrunkey || actor == ActorSnoEnum._tieredlootrunkey_0 || (sno >= 408130 && sno <= 408230);
        }

        private static bool IsGem(IItem item)
        {
            if (item == null || item.SnoItem == null) return false;
            return item.SnoItem.Kind == ItemKind.gem || string.Equals(item.SnoItem.MainGroupCode, "gems_unique", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLegendaryGem(IItem item)
        {
            return item != null && item.SnoItem != null &&
                string.Equals(item.SnoItem.MainGroupCode, "gems_unique", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsUnownedLegendaryGem(IItem item)
        {
            if (!IsLegendaryGem(item))
                return false;

            uint sno = item.SnoItem.Sno;
            try
            {
                return !Hud.Game.Items.Any(owned =>
                    owned != null && owned.Location != ItemLocation.Floor &&
                    ContainsLegendaryGem(owned, sno));
            }
            catch { return true; }
        }

        private static bool ContainsLegendaryGem(IItem item, uint sno)
        {
            return (IsLegendaryGem(item) && item.SnoItem.Sno == sno) ||
                (item.ItemsInSocket != null && item.ItemsInSocket.Any(g => IsLegendaryGem(g) && g.SnoItem.Sno == sno));
        }

        private static bool IsBloodShard(IItem item)
        {
            return item != null && item.SnoActor != null && item.SnoActor.Sno == ActorSnoEnum._horadricrelic;
        }

        private static bool IsLegendaryLike(IItem item)
        {
            if (item == null) return false;
            if (item.IsLegendary || item.Quality == ItemQuality.Legendary) return true;
            if (item.SetSno != 0 && item.SetSno != uint.MaxValue) return true;
            return item.SnoItem != null && (item.SnoItem.LegendaryPower != null || (item.SnoItem.SetItemBonusesSno != 0 && item.SnoItem.SetItemBonusesSno != uint.MaxValue));
        }

        private static bool IsAutoUrshiPrimaryReward(IItem item)
        {
            if (item == null)
                return false;
            if (IsGem(item))
                return true;
            if (item.SnoItem == null || item.SnoItem.Kind != ItemKind.loot)
                return false;

            ActorSnoEnum actor = item.SnoActor != null ? item.SnoActor.Sno : 0;
            if (item.SnoItem.Sno == PetrifiedScreamSno || actor == ActorSnoEnum._swarmriftkey)
                return false;

            return IsLegendaryLike(item);
        }

        private static bool IsAutoUrshiCountedLegendaryReward(IItem item)
        {
            return item != null && !IsGem(item) && IsAutoUrshiPrimaryReward(item);
        }

        private bool IsProtectedAutoUrshiLoot(IItem item)
        {
            return (item != null && item.AncientRank >= 1 && IsLegendaryLike(item))
                || IsUnownedLegendaryGem(item)
                // Enabled Screams share ancient/Primal late-drop protection, not ordinary material pickup.
                || (_screams && item != null
                    && ((item.SnoItem != null && item.SnoItem.Sno == PetrifiedScreamSno)
                        || (item.SnoActor != null && item.SnoActor.Sno == ActorSnoEnum._swarmriftkey)));
        }

        private bool IsAutoUrshiHandoffLoot(IItem item)
        {
            return !_talkToUrshiAfterLoot
                || !_autoUrshiHandoffCommitted
                || CompleteRewardMode
                || (IsGem(item) && !_autoUrshiTalkDone)
                || IsProtectedAutoUrshiLoot(item);
        }

        private static bool IsAngelicCrucible(IItem item)
        {
            // SDK item ID; actor fallbacks cover a drop before its item metadata arrives.
            // This is an inventory consumable, never a no-space crafting material.
            return item != null && ((item.SnoItem != null && item.SnoItem.Sno == AngelicCrucibleSno)
                || (item.SnoActor != null && ((int)item.SnoActor.Sno == 487667
                    || (int)item.SnoActor.Sno == 487847)));
        }

        private static bool IsWhisper(IItem item)
        {
            if (item == null || item.SnoItem == null) return false;
            uint sno = item.SnoItem.Sno;
            if (sno >= WhisperLowSno && sno <= WhisperHighSno) return true;
            string name = item.SnoItem.NameEnglish ?? item.FullNameEnglish;
            return !string.IsNullOrEmpty(name) && name.IndexOf("Whisper of Atonement", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private long _shardOnlyAt=-1, _shardBalance=-1;
        private bool _shardBypass;
        private bool ReadShardPouch(out long balance,out long cap)
        {
            balance=cap=-1;
            try
            {
                var me=Hud.Game.Me;
                balance=me.Materials.BloodShard;
                int level=me.HighestSoloRiftLevel;
                if(level<0 || level>150 || balance<0) return false;
                cap=500L+10L*level;
                return true;
            }
            catch { return false; }
        }
        private bool SkipShardPickup()
        {
            return PouchFull() || (_shardBypass && CompleteRewardMode);
        }
        // One budget across changing shard actors. Only actual gains extend it.
        private void CheckShardProgress(long now,bool onlyShards)
        {
            if(!onlyShards) { _shardOnlyAt=-1; _shardBalance=-1; return; }
            long balance,cap;
            bool known=ReadShardPouch(out balance,out cap);
            if(known && balance>=cap) return;
            if(_shardOnlyAt<0 || now<_shardOnlyAt || (balance>=0 && _shardBalance>=0 && balance>_shardBalance))
            {
                _shardOnlyAt=now;
                
            }
            if(balance>=0) _shardBalance=balance;
            if(now-_shardOnlyAt<2500) return;
            _shardBypass=true;
            if(_shardPile!=null) { _currencyPoint=null; _lootNavProbeTick=0; _currencyAcd=0; }
            
        }
        private bool IsLocalGhosted()
        {
            try
            {
                return Hud != null && Hud.Game != null && Hud.Game.Me != null
                    && Hud.Game.Me.Powers != null
                    && Hud.Game.Me.Powers.BuffIsActive(Hud.Sno.SnoPowers.Generic_ActorGhostedBuff.Sno);
            }
            catch { return false; }
        }

        private int SafeFreeSlots()
        {
            try { return Hud.Game.Me.InventorySpaceTotal - Hud.Game.InventorySpaceUsed; }
            catch { return 0; }
        }

        private bool UpdatePlayerMovement(long now)
        {
            try
            {
                var me = Hud != null && Hud.Game != null ? Hud.Game.Me : null;
                if (me == null || me.FloorCoordinate == null) return false;

                float x = me.FloorCoordinate.X;
                float y = me.FloorCoordinate.Y;
                if (_lastMovementSampleMs == 0)
                {
                    _lastPlayerX = x;
                    _lastPlayerY = y;
                    _lastMovementSampleMs = now;
                    _playerMoving = me.AnimationState == AcdAnimationState.Running;
                    return _playerMoving;
                }

                if (now - _lastMovementSampleMs < MovementSampleMs)
                    return _playerMoving || me.AnimationState == AcdAnimationState.Running;

                float dx = x - _lastPlayerX;
                float dy = y - _lastPlayerY;
                _playerMoving = (dx * dx + dy * dy) >= MovementThresholdYards * MovementThresholdYards || me.AnimationState == AcdAnimationState.Running;
                _lastPlayerX = x;
                _lastPlayerY = y;
                _lastMovementSampleMs = now;
                return _playerMoving;
            }
            catch { return false; }
        }

        private bool IsLootBurstCleanup(long now)
        {
            if (HasUnopenedProtectedChestNearby(ProtectedChestBlockYards) || HasActiveVisionFight())
            {
                _lootBurstCleanupUntilMs = 0;
                return false;
            }

            if (HasNearbyAttackableMonster(LootBurstMonsterBlockYards))
            {
                _lootBurstCleanupUntilMs = 0;
                return false;
            }
            if (_lootBurstCleanupUntilMs > now)
            {
                return true;
            }

            // Ordinary Vision floor drops are not reward events. An observed reward
            // chest opening still enables the existing wide-range latch above.
            if (IsVisionWorld())
            {
                return false;
            }

            try
            {
                int freeSlots = SafeFreeSlots();
                int count = 0;
                foreach (var item in Hud.Game.Items)
                {
                    if (item == null || item.Location != ItemLocation.Floor || !IsProjectedFloorItemVisible(item) || item.CentralXyDistanceToMe > _eventPickupRangeYards) continue;
                    if (IsExcludedPickup(item) || IsSuppressedDroppedItem(item, now) || WantedPriority(item) < 0 || !CanFit(item, freeSlots)) continue;
                    if (++count >= LootBurstThreshold)
                    {
                        _lootBurstCleanupUntilMs = now + LootBurstLatchMs;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private void TrackProtectedRewardChestOpen(long now)
        {
            try
            {
                foreach (var actor in Hud.Game.Actors)
                {
                    if (actor == null || actor.SnoActor == null || actor.AnnId == 0)
                        continue;

                    ActorSnoEnum sno = actor.SnoActor.Sno;
                    if (sno != ActorSnoEnum._p76_chest && sno != ActorSnoEnum._p73_chestreward)
                        continue;

                    if (!actor.IsDisabled && !actor.IsOperated && (actor.IsClickable || actor.DisplayOnOverlay))
                    {
                        _unopenedProtectedRewardChestAnnIds.Add(actor.AnnId);
                        continue;
                    }

                    if ((actor.IsDisabled || actor.IsOperated) && _unopenedProtectedRewardChestAnnIds.Remove(actor.AnnId))
                    {
                        _lootBurstCleanupUntilMs = now + LootBurstLatchMs;
                    }
                }
            }
            catch { }
        }

        private void TrackNephalemRiftRewardWindow(long now)
        {
            try
            {
                bool nephalemRift = Hud.Game.SpecialArea == SpecialArea.Rift && GetUrshiActor() == null;
                if (!nephalemRift || Hud.Game.RiftPercentage < 100.0d)
                {
                    _nephalemRiftRewardPending = false;
                    _nephalemRiftRewardObserved = false;
                    _nephalemRiftRewardLootSeen = false;
                    _nephalemRiftRewardEmptySinceMs = 0;
                    _nephalemRiftRewardLastNewFloorItemMs = 0;
                    _nephalemRiftRewardSeenFloorSeeds.Clear();
                    return;
                }

                if (!_nephalemRiftRewardPending || _nephalemRiftRewardObserved)
                    return;

                // The native boss-killed event identifies the real guardian transition.
                // If the player is still channeling, this remains pending until the
                // ordinary combat gate allows collection again.
                if (HasNearbyAttackableMonster(LootBurstMonsterBlockYards))
                    return;

                _nephalemRiftRewardPending = false;
                _nephalemRiftRewardObserved = true;
                _nephalemRiftRewardLootSeen = false;
                _nephalemRiftRewardEmptySinceMs = 0;
                _nephalemRiftRewardLastNewFloorItemMs = now;
                _nephalemRiftRewardSeenFloorSeeds.Clear();
                _lootBurstCleanupUntilMs = Math.Max(_lootBurstCleanupUntilMs, now + LootBurstLatchMs);
            }
            catch { }
        }

        private void TrackNephalemRiftRewardFloorActivity(long now)
        {
            try
            {
                int range = PostRiftLootRangeYards();
                foreach (var item in Hud.Game.Items)
                {
                    if (item == null || item.Location != ItemLocation.Floor || !IsProjectedFloorItemVisible(item) ||
                        item.CentralXyDistanceToMe > range)
                        continue;

                    if (_nephalemRiftRewardSeenFloorSeeds.Add(item.Seed))
                        _nephalemRiftRewardLastNewFloorItemMs = now;
                }
            }
            catch { }
        }

        private void UpdateNephalemRiftRewardCompletion(int visibleEligibleCount, long now)
        {
            if (!_nephalemRiftRewardObserved || Hud.Game.SpecialArea != SpecialArea.Rift)
            {
                _nephalemRiftRewardEmptySinceMs = 0;
                return;
            }

            if (visibleEligibleCount > 0)
            {
                _nephalemRiftRewardLootSeen = true;
                _nephalemRiftRewardEmptySinceMs = 0;
                return;
            }

            if (!_nephalemRiftRewardLootSeen)
            {
                _nephalemRiftRewardEmptySinceMs = 0;
                return;
            }

            // Guardian items can arrive a few native frames after the first pile
            // clears. Require a short continuous empty state; this delays no pickup
            // and still restores ordinary range immediately after the settled batch.
            if (_nephalemRiftRewardEmptySinceMs == 0)
            {
                _nephalemRiftRewardEmptySinceMs = now;
                return;
            }

            if (now - _nephalemRiftRewardEmptySinceMs >= NephalemRiftRewardEmptyConfirmMs &&
                now - _nephalemRiftRewardLastNewFloorItemMs >= NephalemRiftRewardEmptyConfirmMs)
            {
                _lootBurstCleanupUntilMs = 0;
                _nephalemRiftRewardObserved = false;
                _nephalemRiftRewardLootSeen = false;
                _nephalemRiftRewardEmptySinceMs = 0;
                _nephalemRiftRewardLastNewFloorItemMs = 0;
                _nephalemRiftRewardSeenFloorSeeds.Clear();
            }
        }

        private bool IsAutoUrshiProjectedInViewport(IActor urshi)
        {
            try
            {
                if (urshi == null || urshi.FloorCoordinate == null || !urshi.FloorCoordinate.IsValid ||
                    Hud == null || Hud.Window == null)
                    return false;

                var screen = urshi.FloorCoordinate.ToScreenCoordinate(true, true);
                if (screen == null || float.IsNaN(screen.X) || float.IsInfinity(screen.X) ||
                    float.IsNaN(screen.Y) || float.IsInfinity(screen.Y))
                    return false;

                var size = Hud.Window.Size;
                return size.Width > 0 && size.Height > 0 &&
                    screen.X >= 0f && screen.X <= size.Width &&
                    screen.Y >= 0f && screen.Y <= size.Height;
            }
            catch
            {
                try { return urshi != null && urshi.IsOnScreen; }
                catch { return false; }
            }
        }

        private bool IsAutoUrshiTalkActorClickable(IActor urshi)
        {
            if (_autoUrshiReturning && _autoUrshiStallFallbackUsed) return false;
            try
            {
                if (!_talkToUrshiAfterLoot || urshi == null ||
                    !IsAutoUrshiProjectedInViewport(urshi) || urshi.ScreenCoordinate == null ||
                    Hud == null || Hud.Window == null)
                    return false;

                // Prefer approach when the center is under UI. Once ground approach
                // has rejected a point, let the guarded NPC probes try safe offsets.
                int centerX = (int)Math.Round((double)urshi.ScreenCoordinate.X + Hud.Window.Offset.X);
                int centerY = (int)Math.Round((double)urshi.ScreenCoordinate.Y + Hud.Window.Offset.Y);
                if (!IsAutoUrshiTalkPointClear(centerX, centerY) && _autoUrshiRejectedReturnProbes == 0)
                    return false;

                int x, y;
                return urshi.WorldId == Hud.Game.Me.WorldId &&
                    TryGetAutoUrshiTalkPoint(urshi, _autoUrshiTalkAttempts, out x, out y);
            }
            catch { return false; }
        }

        // One optional map consumer and one movement transaction for loot and Urshi.
        private Func<string,object[],object> _lootMapGet;
        private IPlugin _lootMapPlugin;
        private int _lootMapAttachTick=int.MinValue;
        private uint _lootNavWorld,_lootNavAcd;
        private string _lootNavKind;
        private IWorldCoordinate _lootNavGoal,_lootNavWaypoint,_lootNavProgressPoint;
        private object _lootNavEpoch;
        private long _lootNavProgressAt,_lootNavNextClick,_lootNavCastAt,_lootNavMobilityBlockedUntil;
        private float _lootNavCastX,_lootNavCastY;
        private int _lootNavCastTick,_lootNavProbeTick,_lootNavProbeX,_lootNavProbeY,_lootNavReplans;
        private bool _lootNavCasting;
        private long _lootNavNextAlternateCheck;
        private int _lootNavCastTimeoutMs;
        private IWorldCoordinate _autoUrshiMobilityAim;
        private bool _autoUrshiDashRetargeted;
        private uint _autoUrshiMobilitySkill;
        private long _autoUrshiMobilityAimAt, _autoUrshiMobilityBlockedUntil;
        private enum LootMobilityKind { GroundDash, CorridorDash, SpeedBoost }
        private uint _lootNavDoor;
        [DllImport("user32.dll",EntryPoint="GetAsyncKeyState")]
        private static extern short LootNavigationKeyState(int key);
        // Bounded spatial recovery inside the existing navigation owner. Survives
        // changing items in one pile; never owns keys or suppresses item eligibility.
        private readonly List<IWorldCoordinate> _lootWalkRejected=new List<IWorldCoordinate>(12);
        private IWorldCoordinate _lootWalkOrigin,_lootWalkPoint,_lootWalkSentFrom;
        private uint _lootWalkWorld;
        private object _lootWalkEpoch;
        private int _lootWalkProgressSerial;
        private long _lootWalkChosenAt,_lootWalkSentAt;
        private bool _lootWalkExhausted;
        private void TraceLootWalkRecovery(string reason,IWorldCoordinate point)
        {  }
        private void RefreshLootWalkSite(object epoch,IWorldCoordinate from)
        {
            if(_lootWalkOrigin!=null && _lootWalkWorld==Hud.Game.Me.WorldId && Equals(epoch,_lootWalkEpoch)
                && from.XYDistanceTo(_lootWalkOrigin)<6f && Math.Abs(from.Z-_lootWalkOrigin.Z)<4f
                && _lootWalkProgressSerial==_lootProgressSerial)return;
            _lootWalkRejected.Clear();_lootWalkPoint=null;_lootWalkSentAt=0;_lootWalkExhausted=false;
            _lootWalkOrigin=from.Offset(0,0,0);_lootWalkWorld=Hud.Game.Me.WorldId;
            _lootWalkEpoch=epoch;_lootWalkProgressSerial=_lootProgressSerial;
        }
        private bool IsLootWalkRejected(IWorldCoordinate point)
        {
            foreach(var prior in _lootWalkRejected)
                if(point.XYDistanceTo(prior)<1f && Math.Abs(point.Z-prior.Z)<2f)return true;
            return false;
        }
        private void RejectLootWalkPoint(IWorldCoordinate point,string reason)
        {
            if(_lootNavKind!="loot" || point==null || _lootWalkPoint==null || point.XYDistanceTo(_lootWalkPoint)>0.25f)return;
            if(!IsLootWalkRejected(point) && _lootWalkRejected.Count<12)_lootWalkRejected.Add(point.Offset(0,0,0));
            if(_lootWalkRejected.Count>=12)_lootWalkExhausted=true;
            _lootWalkPoint=null;_lootWalkSentAt=0;_lootNavProbeTick=0;
            TraceLootWalkRecovery(reason,point);
        }
        private bool LootWalkCandidate(IWorldCoordinate from,IWorldCoordinate point,float clearance)
        {
            if(point==null || !point.IsValid || from.XYDistanceTo(point)<1f || IsLootWalkRejected(point))return false;
            int x,y;
            return LootMapState(LootMapQuery("corridor",_lootWalkEpoch,from,point,clearance))=="ClearCandidate"
                && TryProjectAutoUrshiGroundPoint(point.X,point.Y,point.Z,out x,out y);
        }
        private IWorldCoordinate PickLootWalkPoint(IWorldCoordinate waypoint,IWorldCoordinate from)
        {
            if(_lootWalkRejected.Count==0 && LootWalkCandidate(from,waypoint,0.6f))return waypoint.Offset(0,0,0);
            double dx=waypoint.X-from.X,dy=waypoint.Y-from.Y,length=Math.Sqrt(dx*dx+dy*dy);
            if(length<0.01)return null;
            double ux=dx/length,uy=dy/length;
            // Prefer space from walls for recovery; narrow verified corridors are
            // still permitted. These points never replace the final loot position.
            for(int tier=0;tier<2;tier++)for(int i=0;i<8;i++)
            {
                double along=Math.Min(6,length),side=0;
                switch(i)
                {
                    case 1: side=3;break;
                    case 2: side=-3;break;
                    case 3: along=0;side=6;break;
                    case 4: along=0;side=-6;break;
                    case 5: along=-6;break;
                    case 6: along=Math.Min(12,length);side=4;break;
                    case 7: along=Math.Min(12,length);side=-4;break;
                }
                float z=(float)((waypoint.Z-from.Z)*Math.Max(0,Math.Min(1,along/length)));
                var point=from.Offset((float)(ux*along-uy*side),(float)(uy*along+ux*side),z);
                if(LootWalkCandidate(from,point,tier==0?2f:0.6f))return point;
            }
            return null;
        }
        private bool TryWalkLootWaypoint(IWorldCoordinate waypoint,IWorldCoordinate from,long now)
        {
            if(_lootWalkExhausted)return false;
            if(_lootWalkPoint!=null)
            {
                // Only observed native movement completes a walking probe;
                // selecting another item or replanning cannot manufacture progress.
                if(_lootWalkSentAt>0 && _lootWalkSentFrom!=null && from.XYDistanceTo(_lootWalkSentFrom)>0.75f)
                { _lootWalkPoint=null;_lootWalkSentAt=0; }
                else if((_lootWalkSentAt>0 && now-_lootWalkSentAt>=450)
                    || (_lootWalkSentAt==0 && now-_lootWalkChosenAt>=350))
                    RejectLootWalkPoint(_lootWalkPoint,"no-walk-progress");
                else if(_lootWalkSentAt>0)return true;
            }
            if(_lootWalkPoint==null)
            {
                _lootWalkPoint=PickLootWalkPoint(waypoint,from);_lootWalkChosenAt=now;_lootNavProbeTick=0;
                if(_lootWalkPoint==null)
                { _lootWalkExhausted=true;TraceLootWalkRecovery("no-verified-walk-point-yield-native",null);return false; }
                TraceLootWalkRecovery("selected",_lootWalkPoint);
            }
            // Revalidate current geometry before sending movement. Native hover,
            // foreground, UI and physical-button guards remain in the input method.
            if(!LootWalkCandidate(from,_lootWalkPoint,0.6f))
            {RejectLootWalkPoint(_lootWalkPoint,"corridor-changed");return true;}
            return TryLootNavigationInput(_lootWalkPoint,null,null,now);
        }

        private void ClearLootNavigation()
        {
            _lootNavKind=null;_lootNavGoal=_lootNavWaypoint=_lootNavProgressPoint=null;_lootNavEpoch=null;
            _lootNavWorld=_lootNavAcd=_lootNavDoor=0;_lootNavProbeTick=0;_lootNavCasting=false;
            _urshiWalkingCast=false; _urshiProbeOrigin=null;
            _urshiRetryPending=false; _urshiRushCharges=-1; _urshiAimReplanned=false;
            _lootNavProgressAt=_lootNavNextClick=_lootNavNextAlternateCheck=0;_lootNavReplans=0;
            ClearAutoUrshiMobilityAim();
            _autoUrshiMapHoverBlocked = false;
        }
        private Dictionary<string,object> LootMapStatus(bool retryUrshi=false)
        {
            try {
                if(_lootMapPlugin==null||!_lootMapPlugin.Enabled||_lootMapGet==null) {
                    int tick=Hud.Game.CurrentGameTick;
                    if(_lootMapAttachTick!=int.MinValue&&unchecked((uint)(tick-_lootMapAttachTick))<(retryUrshi?6u:60u))return null;
                    _lootMapAttachTick=tick;_lootMapGet=null;_lootMapPlugin=null;
                    foreach(var plugin in Hud.AllPlugins) {
                        if(plugin==null||!plugin.Enabled)continue;
                        var exports=plugin as IEnumerable<KeyValuePair<string,Func<string,object[],object>>>;
                        if(exports==null)continue;
                        foreach(var export in exports)if(export.Key=="s7o.MapViewer.v1") {
                            _lootMapGet=export.Value;_lootMapPlugin=plugin;break;
                        }
                        if(_lootMapGet!=null)break;
                    }
                }
                if(_lootMapGet==null)return null;
                var status=_lootMapGet("player",null) as Dictionary<string,object>;
                if(status==null||!status.ContainsKey("ok")||!(status["ok"] is bool)||!(bool)status["ok"]
                    ||!status.ContainsKey("epoch")||Convert.ToUInt32(status["worldId"])!=Hud.Game.Me.WorldId)return null;
                return status;
            }catch{_lootMapGet=null;_lootMapPlugin=null;return null;}
        }
        private Dictionary<string,object> LootMapQuery(string command,object epoch,IWorldCoordinate from,IWorldCoordinate to,float radius)
        {
            try{return _lootMapGet(command,new object[]{epoch,from.X,from.Y,from.Z,to.X,to.Y,to.Z,radius}) as Dictionary<string,object>;}
            catch{return null;}
        }
        private static string LootMapState(Dictionary<string,object> answer)
        {return answer!=null&&answer.ContainsKey("state")?answer["state"] as string:null;}
        private IWorldCoordinate LootMapWaypoint(Dictionary<string,object> answer)
        {
            if(answer==null||!answer.ContainsKey("waypoint"))return null;
            var xyz=answer["waypoint"] as float[];
            if(xyz==null||xyz.Length!=3||xyz.Any(v=>float.IsNaN(v)||float.IsInfinity(v)))return null;
            return Hud.Window.CreateWorldCoordinate(xyz[0],xyz[1],xyz[2]);
        }
        // A native NPC click keeps walking while the map or skill becomes available.
        // Never replace this walk with a waypoint, or postpone a nearby interaction.
        private bool TryResumeUrshiMobility(long now,IActor urshi)
        {
            if(now>_urshiRetryUntil || urshi==null || urshi.WorldId!=Hud.Game.Me.WorldId ||
                urshi.FloorCoordinate==null || Hud.Game.Me.FloorCoordinate==null ||
                Hud.Game.Me.FloorCoordinate.XYDistanceTo(urshi.FloorCoordinate)<AutoUrshiMobilityMinYards)
            {
                if(_lootNavKind=="urshi" && !_lootNavCasting) ClearLootNavigation();
                return false;
            }
            if(now<_autoUrshiMobilityBlockedUntil || (_autoUrshiMobilityAim==null && now<_urshiRetryAt))
                return false;
            _urshiRetryAt=now+80;
            bool handled=TryMapNavigateLootGoal(urshi.FloorCoordinate,0,"urshi",true,now,null,out _);
            if(_lootNavCasting)
            {
                _urshiWalkingCast=true;
                _autoUrshiActorPathActive=false;
                _autoUrshiReturning=false;
                ResetAutoUrshiApproachSample();
                return true;
            }
            return handled && _autoUrshiMobilityAim!=null;
        }

        private bool TryMapNavigateUrshi(long now)
        {
            if(!_autoUrshiHasLastSeenWorld||_autoUrshiTalkDone||_autoUrshiApproachAborted)return false;
            var goal=Hud.Window.CreateWorldCoordinate(_autoUrshiLastSeenX,_autoUrshiLastSeenY,_autoUrshiLastSeenZ);
            if(Hud.Game.Me.FloorCoordinate.XYDistanceTo(goal)>AutoUrshiUnknownApproachMaxYards)return false;
            bool handled=TryMapNavigateLootGoal(goal,0,"urshi",true,now,null,out _);
            if(handled){_autoUrshiActorPathActive=false;_autoUrshiReturning=false;_autoUrshiReturnProbeTick=0;}
            return handled;
        }
        // Loot can be reachable beside a persistent chest/shrine while its centre is blocked.

        private IActor FindLootPickupShrine(IWorldCoordinate goal)
        {
            if(goal==null||!goal.IsValid)return null;
            IActor nearest=null;double best=StackedLootWorldRadiusYards+0.8f;
            foreach(var actor in Hud.Game.Shrines) {
                if(actor==null||actor.WorldId!=Hud.Game.Me.WorldId
                    ||actor.FloorCoordinate==null||!actor.FloorCoordinate.IsValid
                    ||Math.Abs(actor.FloorCoordinate.Z-goal.Z)>4)continue;
                double gap=actor.FloorCoordinate.XYDistanceTo(goal);
                if(gap<=best){best=gap;nearest=actor;}
            }
            return nearest;
        }


        private Dictionary<string,object> LootMapPickupApproach(object epoch,IWorldCoordinate from,IWorldCoordinate goal,IActor shrine)
        {
            // The service accepts registered obstacle ACDs, not floor-item ACDs.
            float reach=(float)(8-shrine.FloorCoordinate.XYDistanceTo(goal));
            try{return _lootMapGet("approach",new object[]{epoch,from.X,from.Y,from.Z,shrine.AcdId,reach,0.6f}) as Dictionary<string,object>;}
            catch{return null;}
        }
        private void DiagLootRoute(long now,Dictionary<string,object> status,Dictionary<string,object> corridor,Dictionary<string,object> route,IActor obstacle) { }
        // Near chest loot, preserve the proven native item-click/pathfinder owner.
        // This is the existing reward-pile vicinity, not a claimed collision radius.
        private IActor FindNativePickupChest(IWorldCoordinate goal)
        {
            if(goal==null||!goal.IsValid)return null;
            IActor nearest=null;double best=ProtectedChestRiskYards;
            int scanned=0;
            foreach(var actor in Hud.Game.Actors) {
                if(++scanned>2048)break;
                if(actor==null||actor.WorldId!=Hud.Game.Me.WorldId||actor.FloorCoordinate==null
                    ||!actor.FloorCoordinate.IsValid||Math.Abs(actor.FloorCoordinate.Z-goal.Z)>4)continue;
                uint sno=actor.SnoActor==null?0u:(uint)actor.SnoActor.Sno;
                bool chest=actor.GizmoType==GizmoType.Chest||actor.GizmoType==GizmoType.LoreChest
                    ||(actor.GizmoType==GizmoType.BreakableChest&&!actor.IsDisabled)
                    ||sno==(uint)ActorSnoEnum._p73_chestreward||sno==(uint)ActorSnoEnum._p76_chest;
                if(!chest)continue;
                double gap=actor.FloorCoordinate.XYDistanceTo(goal);
                if(gap<=best){best=gap;nearest=actor;}
            }
            return nearest;
        }

        // Only leave map routing when its own blocking geometry matches a nearby loaded pylon.
        // The vicinity is the existing reward-pile limit, never a new collision radius.
        private IActor FindNativePickupPylon(IWorldCoordinate from,IWorldCoordinate goal,
            object epoch,Dictionary<string,object> corridor)
        {
            if(LootMapState(corridor)!="BlockedCandidate"||from==null||goal==null
                ||!from.IsValid||!goal.IsValid)return null;
            Dictionary<string,object> segment=null;
            int scanned=0;
            foreach(var pylon in Hud.Game.Shrines) {
                if(++scanned>128)break;
                if(pylon==null||!pylon.IsPylon||pylon.WorldId!=Hud.Game.Me.WorldId
                    ||pylon.FloorCoordinate==null||!pylon.FloorCoordinate.IsValid
                    ||Math.Abs(pylon.FloorCoordinate.Z-goal.Z)>4
                    ||pylon.FloorCoordinate.XYDistanceTo(goal)>ProtectedChestRiskYards)continue;
                if(segment==null)segment=LootMapQuery("segment",epoch,from,goal,0.6f);
                object value;
                if(segment==null||!segment.TryGetValue("nativeCollisionCandidates",out value))return null;
                var boxes=value as object[];if(boxes==null)return null;
                foreach(var candidate in boxes)
                    if(NativePickupBoxMatchesPylon(candidate as Dictionary<string,object>,pylon))return pylon;
            }
            return null;
        }
        private static bool NativePickupBoxMatchesPylon(Dictionary<string,object> box,IShrine pylon)
        {
            if(box==null||pylon==null)return false;
            try {
                object value;
                uint acd=box.TryGetValue("acdId",out value)?Convert.ToUInt32(value):0u;
                if(acd!=0)return acd==pylon.AcdId;
                // Static boxes have no live ACD: require matching type and native footprint.
                if(pylon.SnoActor==null||!box.TryGetValue("sno",out value)
                    ||Convert.ToUInt32(value)!=(uint)pylon.SnoActor.Sno)return false;
                var position=box.TryGetValue("position",out value)?value as float[]:null;
                var half=box.TryGetValue("halfExtents",out value)?value as float[]:null;
                var rotation=box.TryGetValue("rotationCosSin",out value)?value as float[]:null;
                if(position==null||position.Length!=3||half==null||half.Length!=2
                    ||rotation==null||rotation.Length!=2||pylon.FloorCoordinate==null
                    ||!pylon.FloorCoordinate.IsValid)return false;
                for(int i=0;i<3;i++)if(float.IsNaN(position[i])||float.IsInfinity(position[i]))return false;
                for(int i=0;i<2;i++)if(float.IsNaN(half[i])||float.IsInfinity(half[i])||half[i]<=0
                    ||float.IsNaN(rotation[i])||float.IsInfinity(rotation[i]))return false;
                double norm=rotation[0]*rotation[0]+rotation[1]*rotation[1];
                if(norm<0.99||norm>1.01||Math.Abs(pylon.FloorCoordinate.Z-position[2])>4)return false;
                double dx=pylon.FloorCoordinate.X-position[0],dy=pylon.FloorCoordinate.Y-position[1];
                return Math.Abs(rotation[0]*dx+rotation[1]*dy)<=half[0]
                    &&Math.Abs(-rotation[1]*dx+rotation[0]*dy)<=half[1];
            } catch {return false;}
        }

        private void DiagNativePylon(long now,uint acd,IWorldCoordinate goal,IActor pylon) { }

        private void DiagNativeChest(long now,uint acd,IWorldCoordinate goal,IActor chest) { }
        private void DiagNavigationWait(string reason,IWorldCoordinate point,int x,int y,long now) { }
        private LootCandidate FindReachableCleanupAlternate(List<LootCandidate> candidates,uint blockedAcd,
            IWorldCoordinate from,object epoch,long now)
        {
            if (candidates==null || candidates.Count<2) return null;
            foreach (var candidate in candidates.Where(c=>!c.UrshiRisk && c.Item.AcdId!=blockedAcd)
                .OrderBy(c=>c.Item.CentralXyDistanceToMe).ThenBy(c=>c.Priority).Take(8))
            {
                var item=candidate.Item;var point=item.FloorCoordinate;
                int x,y;
                if(point==null || !point.IsValid || IsStackedLootTemporarilySkipped(item,now)
                    || !TryProjectAutoUrshiGroundPoint(point.X,point.Y,point.Z,out x,out y)
                    || LootMapState(LootMapQuery("corridor",epoch,from,point,0.6f))!="ClearCandidate"
                    || !CanTry(item,false,now))continue;
                return candidate;
            }
            return null;
        }

        [System.Diagnostics.Conditional("S7O_AUTOLOOT_URSHI_DIAGNOSTICS")]
        private void TraceBlockedCleanupRoute(string reason,uint item,uint next,long now)
        {
        }

        private bool TryMapNavigateLootGoal(IWorldCoordinate goal,uint acd,string kind,bool cleanup,long now,
            List<LootCandidate> alternatives,out LootCandidate alternate)
        {
            alternate=null;
            var me=Hud.Game.Me;var from=me.FloorCoordinate;
            if(goal==null||!goal.IsValid||from==null||!from.IsValid)return false;
            double distance=from.XYDistanceTo(goal);
            if(!_enabled||_paused||Hud.Game.IsLoading||Hud.Game.IsPaused||!Hud.Window.IsForeground||IsBlockingLootUiOpen())
            {ClearLootNavigation();return false;}
            if(s7o_InputReleaseArbiter.HasPendingRelease)return true;
            if(kind=="loot") {
                var chest=FindNativePickupChest(goal);
                if(chest!=null) {
                    // Do not suppress the normal ClickItem/recovery branch with a
                    // chest-centred approach disk or a terrain-candidate veto.
                    if(_lootNavKind!=null)ClearLootNavigation();
                    DiagNativeChest(now,acd,goal,chest);
                    return false;
                }
            }
            // A sent cast still has a native movement result while map geometry or its epoch changes.
            if (kind == "urshi" && _lootNavKind == kind && _lootNavWorld == me.WorldId
                && _lootNavCasting && ObserveLootNavigationCast(from, kind, distance, now))
                return true;

            var status=LootMapStatus(kind=="urshi" && _autoUrshiActorPathActive);
            if(status==null){
                if(kind=="urshi")TraceAutoUrshiMobility("map-unavailable",distance,null,now);
                DiagLootRoute(now,null,null,null,null);ClearLootNavigation();return false;
            }
            RefreshLootWalkSite(status["epoch"],from);
            var corridor=LootMapQuery("corridor",status["epoch"],from,goal,0.6f);
            string straight=LootMapState(corridor);
            if(kind=="loot"&&cleanup&&straight=="BlockedCandidate") {
                var pylon=FindNativePickupPylon(from,goal,status["epoch"],corridor);
                if(pylon!=null) {
                    if(_lootNavKind!=null)ClearLootNavigation();
                    DiagNativePylon(now,acd,goal,pylon);
                    return false; // Preserve ClickItem identity checks and the existing recovery owner.
                }
            }
            var pickupShrine=kind=="loot"&&(straight=="BlockedCandidate"||straight=="NoWalkCandidate")
                ?FindLootPickupShrine(goal):null;
            if(distance<=8&&straight!="BlockedCandidate"&&straight!="NoWalkCandidate")
            {if(_lootNavKind==kind)ClearLootNavigation();return false;}
            // A saturated local ground search yields to the established native
            // pickup/resync owner; keep loot eligible and retain spatial failures.
            if(kind=="loot" && _lootWalkExhausted){ClearLootNavigation();return false;}
            if(_lootNavKind!=kind||_lootNavAcd!=acd||_lootNavWorld!=me.WorldId||!Equals(_lootNavEpoch,status["epoch"])
                ||_lootNavGoal==null||_lootNavGoal.XYDistanceTo(goal)>2) {
                ClearLootNavigation();_lootNavKind=kind;_lootNavAcd=acd;_lootNavWorld=me.WorldId;
                _lootNavEpoch=status["epoch"];_lootNavGoal=goal.Offset(0,0,0);_lootNavProgressPoint=from.Offset(0,0,0);_lootNavProgressAt=now;

            }
            // Changing a plan is not movement. Retain the same watchdog across waypoint churn.
            if(_lootNavProgressPoint!=null&&from.XYDistanceTo(_lootNavProgressPoint)>0.75) {
                _lootNavProgressPoint=from.Offset(0,0,0);_lootNavProgressAt=now;
            }
            if (kind != "urshi" && _lootNavCasting && ObserveLootNavigationCast(from, kind, distance, now))
                return true;
            if((LootNavigationKeyState(1)&0x8000)!=0||(LootNavigationKeyState(2)&0x8000)!=0) {
                if(kind=="urshi")ClearAutoUrshiMobilityAim();
                return true;
            }
            bool blockedCleanup=kind=="loot" && cleanup
                && (straight=="BlockedCandidate" || straight=="NoWalkCandidate");
            if(blockedCleanup && now>=_lootNavNextAlternateCheck)
            {
                _lootNavNextAlternateCheck=now+100;
                alternate=FindReachableCleanupAlternate(alternatives,acd,from,status["epoch"],now);
                if(alternate!=null)
                {
                    // Leave the original item eligible, including protected rewards.
                    TraceBlockedCleanupRoute("switch-to-clear-item",acd,alternate.Item.AcdId,now);
                    ClearLootNavigation();
                    return false;
                }
            }
            Dictionary<string,object> urshiRoute=null;
            if(kind=="urshi") {
                if(distance < AutoUrshiMobilityMinYards) {
                    ClearAutoUrshiMobilityAim();
                    TraceAutoUrshiMobility("in-walk-range",distance,null,now);
                } else if(now>=_autoUrshiMobilityBlockedUntil
                    && TryAdvanceAutoUrshiMobility(from,goal,straight,distance,now,out urshiRoute))
                    return true;
                if(_autoUrshiActorPathActive) return false;
            }
            else if(cleanup&&distance>=22&&now>=_lootNavMobilityBlockedUntil) {
                float reach;var skill=LootNavigationSkill(out reach);
                if(skill!=null) {
                    // The service's dash endpoint is capped at fifty yards; each skill may be shorter.
                    for(int probe=0;probe<2;probe++) {
                        double step=Math.Min(distance,probe==0?reach:Math.Min(reach,25f));
                        var aim=from.Offset((float)((goal.X-from.X)*step/distance),(float)((goal.Y-from.Y)*step/distance),
                            (float)((goal.Z-from.Z)*step/distance));
                        var hop=LootMapQuery("dash",status["epoch"],from,aim,0.6f);
                        var landing=LootMapWaypoint(hop);
                        if(landing==null||from.XYDistanceTo(landing)<8||from.XYDistanceTo(landing)>reach+0.1
                            ||landing.XYDistanceTo(goal)>distance-4)continue;
                        int x,y;
                        if(!TryProjectAutoUrshiGroundPoint(landing.X,landing.Y,landing.Z,out x,out y))continue;
                        if(TryLootNavigationInput(landing,skill,null,now))return true;
                    }
                }
            }
            // Keep the original fast actor/item click in a known clear corridor.
            if(straight=="ClearCandidate"&&_lootNavReplans==0) {ClearLootNavigation();return false;}
            var route=urshiRoute??(pickupShrine==null?LootMapQuery("path",status["epoch"],from,goal,0.6f)
                :LootMapPickupApproach(status["epoch"],from,goal,pickupShrine));
            DiagLootRoute(now,status,corridor,route,pickupShrine);
            if(pickupShrine!=null&&LootMapState(route)=="AtApproach"&&distance<=8) {
                // Continue through item-identity recovery; never click the obstacle.
                ClearLootNavigation();return false;
            }
            var waypoint=LootMapWaypoint(route);
            _lootNavDoor=route!=null&&route.ContainsKey("doorAcd")?Convert.ToUInt32(route["doorAcd"]):0;
            IActor door=_lootNavDoor==0?null:Hud.Game.Actors.FirstOrDefault(a=>a!=null&&a.AcdId==_lootNavDoor&&a.WorldId==me.WorldId);
            if (blockedCleanup && (now-_lootNavProgressAt>=BlockedCleanupLootRouteMs
                || (waypoint==null && door==null && LootMapState(route)!="Pending")))
            {
                // No usable map route: give the existing guarded pickup a chance now.
                // Suppress repeated map searches at this site until actual progress.
                _lootWalkExhausted=true;
                TraceBlockedCleanupRoute("yield-to-native",acd,0,now);
                ClearLootNavigation();
                return false;
            }
            if(door!=null&&door.FloorCoordinate!=null&&from.XYDistanceTo(door.FloorCoordinate)<=10
                &&now-_lootNavProgressAt<2500)
                return TryLootNavigationInput(door.FloorCoordinate,null,door,now);
            if(waypoint!=null) {
                if(_lootNavWaypoint==null||_lootNavWaypoint.XYDistanceTo(waypoint)>2) {
                    _lootNavWaypoint=waypoint.Offset(0,0,0);
                    _lootNavProbeTick=0;
                }
                if(now-_lootNavProgressAt<2500)
                {
                    if(kind!="loot")return TryLootNavigationInput(waypoint,null,null,now);
                    if(TryWalkLootWaypoint(waypoint,from,now))return true;
                    ClearLootNavigation();return false;
                }
            } else if(straight!="BlockedCandidate"&&straight!="NoWalkCandidate") {
                // Missing map coverage keeps bounded native recovery; it is not proof of a wall.
                ClearLootNavigation();return false;
            }
            if(now-_lootNavProgressAt<1500)return true;
            if(_lootNavReplans++==0) {
                try{_lootMapGet("resetpath",new object[]{status["epoch"]});}catch{}
                _lootNavProgressAt=now;_lootNavProbeTick=0;

                return true;
            }
            // No map progress must not blacklist a still-wanted item or
            // restart the same failed waypoint for the next item in this pile.
            if(kind=="loot")
            {
                _lootWalkExhausted=true;TraceLootWalkRecovery("watchdog-yield-native",_lootWalkPoint);
                ClearLootNavigation();return false;
            }
            if(kind=="urshi")AbortAutoUrshiApproach(now);


            ClearLootNavigation();return true;
        }
        private IPlayerSkill LootNavigationSkill(out float reach)
        {
            reach=0;
            foreach(var skill in Hud.Game.Me.Powers.UsedSkills) {
                if(skill==null||skill.SnoPower==null||skill.IsOnCooldown)continue;
                uint sno=skill.SnoPower.Sno;float candidate=0;
                if(sno==Hud.Sno.SnoPowers.Monk_DashingStrike.Sno){if(skill.Charges<=0)continue;candidate=49.5f;}
                else if(sno==Hud.Sno.SnoPowers.Wizard_Teleport.Sno)candidate=49.5f;
                else if(sno==Hud.Sno.SnoPowers.Necromancer_BloodRush.Sno){
                    var defense=Hud.Game.Me.Defense;
                    if(defense.HealthMax<=0||defense.HealthCur/defense.HealthMax<0.30f)continue;
                    candidate=49.5f;
                }
                else if(sno==Hud.Sno.SnoPowers.Barbarian_Leap.Sno)candidate=34.5f;
                else if(sno==Hud.Sno.SnoPowers.Crusader_FallingSword.Sno)candidate=34.5f;
                if(candidate==0)continue;
                if(sno!=Hud.Sno.SnoPowers.Monk_DashingStrike.Sno&&sno!=Hud.Sno.SnoPowers.Necromancer_BloodRush.Sno
                    &&skill.GetResourceRequirement()>Hud.Game.Me.Stats.ResourceCurPri)continue;
                reach=candidate;return skill;
            }
            return null; // Spirit Walk/Vault/charges never inherit terrain-teleport permission.
        }
        private static bool UrshiRushReady(IPlayerSkill skill)
        {
            // Single-use runes may report zero charges even when ready.
            return !skill.IsOnCooldown && (skill.Charges>0 ||
                !string.Equals(skill.RuneNameEnglish,"Metabolism",StringComparison.OrdinalIgnoreCase));
        }

        private bool TryGetAutoUrshiMobility(IPlayerSkill skill,out LootMobilityKind kind,out float reach)
        {
            kind=LootMobilityKind.GroundDash; reach=0;
            if(skill==null || skill.SnoPower==null || skill.IsOnCooldown || skill.Key==ActionKey.Unknown)return false;
            var powers=Hud.Sno.SnoPowers;
            var me=Hud.Game.Me;
            uint sno=skill.SnoPower.Sno;
            if(sno==powers.Monk_DashingStrike.Sno) {
                reach=49.5f; return skill.Charges>0;
            }
            if(sno==powers.Necromancer_BloodRush.Sno) {
                reach=49.5f;
                return UrshiRushReady(skill) && me.Defense!=null && me.Defense.HealthMax>0 && me.Defense.HealthCur/me.Defense.HealthMax>=0.30f;
            }
            if(sno==powers.Wizard_Teleport.Sno)reach=49.5f;
            else if(sno==powers.Barbarian_Leap.Sno || sno==powers.Crusader_FallingSword.Sno)reach=34.5f;
            else if(sno==powers.DemonHunter_Vault.Sno || sno==powers.Barbarian_FuriousCharge.Sno) {
                kind=LootMobilityKind.CorridorDash;
                reach=sno==powers.DemonHunter_Vault.Sno?34f:30f;
            }
            else if(sno==powers.WitchDoctor_SpiritWalk.Sno || sno==powers.Crusader_SteedCharge.Sno
                || sno==powers.Barbarian_Sprint.Sno) {
                kind=LootMobilityKind.SpeedBoost;
                if(me.Powers.BuffIsActive(sno))return false;
            }
            else return false;
            double cost=skill.GetResourceRequirement();
            double available=sno==powers.DemonHunter_Vault.Sno?me.Stats.ResourceCurSec:me.Stats.ResourceCurPri;
            return cost<=available;
        }

        private static bool IsAutoUrshiMobilityProgress(double step,double reach,double before,double after)
        { return step>=6 && step<=reach+0.1 && before-after>=2 && after>=4; }

        private IWorldCoordinate CheckAutoUrshiMobilityPoint(IWorldCoordinate from,IWorldCoordinate aim,
            IWorldCoordinate goal,double distance,LootMobilityKind kind,float reach)
        {
            var point=aim;
            if(kind==LootMobilityKind.GroundDash) {
                var hop=LootMapQuery("dash",_lootNavEpoch,from,aim,0.6f);
                point=LootMapState(hop)=="Ready"?LootMapWaypoint(hop):null;
            }
            else if(LootMapState(LootMapQuery("corridor",_lootNavEpoch,from,aim,0.6f))!="ClearCandidate")
                return null;
            if(point==null || !point.IsValid)return null;
            if(kind!=LootMobilityKind.SpeedBoost
                && !IsAutoUrshiMobilityProgress(from.XYDistanceTo(point),reach,distance,point.XYDistanceTo(goal)))return null;
            int x,y;
            return TryProjectAutoUrshiGroundPoint(point.X,point.Y,point.Z,out x,out y)?point:null;
        }

        private void ClearAutoUrshiMobilityAim()
        {
            if(_autoUrshiMobilityAim==null)return;
            _urshiProbeOrigin=null; _autoUrshiMobilityAim=null; _autoUrshiMobilitySkill=0; _lootNavProbeTick=0;
            _autoUrshiDashRetargeted = false;
        }

        private static bool IsMobilityHoverBlocked(bool urshi, bool monkDash, ActionKey key, uint world,
            IActor hoveredActor, bool monsterHovered)
        {
            if (monsterHovered) return true;
            if (hoveredActor == null) return false;
            // Urshi's label can overlap a validated landing. Keep left-click interaction protected.
            if (!urshi || hoveredActor.WorldId != world || !IsUrshiActor(hoveredActor)) return true;
            switch (key)
            {
                case ActionKey.Skill1:
                case ActionKey.Skill2:
                case ActionKey.Skill3:
                case ActionKey.Skill4: return false;
                case ActionKey.RightSkill: return !monkDash;
                default: return true;
            }
        }

        private bool TryRetargetUrshiDash(IPlayerSkill skill, IWorldCoordinate blockedPoint, int blockedX, int blockedY, long now)
        {
            if (_autoUrshiDashRetargeted || _autoUrshiMobilityAim == null || _lootNavGoal == null)
                return false;

            LootMobilityKind kind;
            float reach;
            if (!TryGetAutoUrshiMobility(skill, out kind, out reach)) return false;
            var from = Hud.Game.Me.FloorCoordinate;
            double length = from.XYDistanceTo(blockedPoint);
            if (length < 6) return false;

            double distance = from.XYDistanceTo(_lootNavGoal);
            float shiftX = (float)(-(blockedPoint.Y - from.Y) * 4 / length);
            float shiftY = (float)((blockedPoint.X - from.X) * 4 / length);
            for (int side = -1; side <= 1; side += 2)
            {
                var shifted = blockedPoint.Offset(side * shiftX, side * shiftY, 0);
                var landing = CheckAutoUrshiMobilityPoint(from, shifted, _lootNavGoal, distance, kind, reach);
                int x, y;
                if (landing == null || !TryProjectAutoUrshiGroundPoint(landing.X, landing.Y, landing.Z, out x, out y) ||
                    (Math.Abs(x - blockedX) <= 6 && Math.Abs(y - blockedY) <= 6))
                    continue;

                _autoUrshiDashRetargeted = true;
                _autoUrshiMobilityAim = landing;
                _autoUrshiMobilityAimAt = now;
                _lootNavProbeTick = 0;
                return true;
            }

            return false;
        }

        private bool TryAdvanceAutoUrshiMobility(IWorldCoordinate from,IWorldCoordinate goal,
            string straight,double distance,long now,out Dictionary<string,object> route)
        {
            route=null;
            bool hasSkill=false;
            var skills=Hud.Game.Me.Powers.UsedSkills;
            if(_autoUrshiMobilityAim!=null) {
                var skill=skills.FirstOrDefault(k=>k!=null && k.SnoPower!=null && k.SnoPower.Sno==_autoUrshiMobilitySkill);
                LootMobilityKind kind; float reach;
                bool ready=TryGetAutoUrshiMobility(skill,out kind,out reach);
                bool fresh=now-_autoUrshiMobilityAimAt<250;
                if(fresh && ready) {
                    // Keep a moving camera from restarting the cursor probe every frame.
                    // Revalidate the adjusted world point before using the existing input checks.
                    if(_autoUrshiActorPathActive && _urshiProbeOrigin!=null && _lootNavProbeTick!=0 &&
                        from.XYDistanceTo(_urshiProbeOrigin)<=1.5f)
                    {
                        _autoUrshiMobilityAim=_autoUrshiMobilityAim.Offset(from.X-_urshiProbeOrigin.X,
                            from.Y-_urshiProbeOrigin.Y,from.Z-_urshiProbeOrigin.Z);
                        _urshiProbeOrigin=from.Offset(0,0,0);
                    }
                    var point=CheckAutoUrshiMobilityPoint(from,_autoUrshiMobilityAim,goal,distance,kind,reach);
                    if(point!=null && point.XYDistanceTo(_autoUrshiMobilityAim)<1)
                    {
                        if(TryLootNavigationInput(_autoUrshiMobilityAim,skill,null,now,kind==LootMobilityKind.SpeedBoost))
                            return true;
                        // Keep existing input rejection backoffs and cursor ownership.
                        ClearAutoUrshiMobilityAim();
                        return false;
                    }
                    TraceAutoUrshiMobility(point==null?"aim-geometry-rejected":"aim-landing-changed",distance,skill,now);
                }
                else TraceAutoUrshiMobility(ready?"aim-expired":"aim-skill-unavailable",distance,skill,now);
                bool replan=ready && !_urshiAimReplanned && !_autoUrshiDashRetargeted;
                ClearAutoUrshiMobilityAim();
                if(!replan) {
                    _autoUrshiMobilityBlockedUntil=now+250;
                    return false;
                }
                // Reuse the normal candidate search once, with the current player position.
                _urshiAimReplanned=true;
            }
            else _urshiAimReplanned=false;

            for(int mode=0;mode<=2;mode++) {
                foreach(var skill in skills) {
                    LootMobilityKind kind; float reach;
                    if(!TryGetAutoUrshiMobility(skill,out kind,out reach) || (int)kind!=mode)continue;
                    hasSkill=true;
                    IWorldCoordinate landing=null;
                    double ux=(goal.X-from.X)/distance, uy=(goal.Y-from.Y)/distance;
                    double uz=(goal.Z-from.Z)/distance;
                    if(kind==LootMobilityKind.GroundDash || straight=="ClearCandidate") {
                        double step=Math.Min(kind==LootMobilityKind.SpeedBoost?12:reach,distance-AutoUrshiMobilityStopYards);
                        landing=CheckAutoUrshiMobilityPoint(from,from.Offset((float)(ux*step),(float)(uy*step),(float)(uz*step)),
                            goal,distance,kind,reach);
                        if(landing==null && kind==LootMobilityKind.GroundDash) {
                            double shorter=Math.Min(25,step);
                            for(int side=-1;side<=1 && landing==null;side+=2)
                                landing=CheckAutoUrshiMobilityPoint(from,from.Offset((float)(ux*shorter-uy*side*3),
                                    (float)(uy*shorter+ux*side*3),(float)(uz*shorter)),goal,distance,kind,reach);
                        }
                    }
                    if(landing==null && straight!="ClearCandidate") {
                        if(route==null)route=LootMapQuery("path",_lootNavEpoch,from,goal,0.6f);
                        var waypoint=LootMapWaypoint(route);
                        if(waypoint!=null && from.XYDistanceTo(waypoint)>=6) {
                            double length=from.XYDistanceTo(waypoint);
                            double travel=Math.Min(1,(kind==LootMobilityKind.SpeedBoost?12:reach)/length);
                            var aim=from.Offset((float)((waypoint.X-from.X)*travel),(float)((waypoint.Y-from.Y)*travel),
                                (float)((waypoint.Z-from.Z)*travel));
                            landing=CheckAutoUrshiMobilityPoint(from,aim,goal,distance,kind,reach);
                        }
                    }
                    if(landing==null)continue;
                    _autoUrshiMobilityAim=landing; _autoUrshiMobilitySkill=skill.SnoPower.Sno;
                    _autoUrshiMobilityAimAt=now; _lootNavProbeTick=0;
                    return TryLootNavigationInput(landing,skill,null,now,kind==LootMobilityKind.SpeedBoost);
                }
            }
            TraceAutoUrshiMobility(hasSkill?"no-valid-landing":"no-ready-skill",distance,null,now);
            _autoUrshiMobilityBlockedUntil=now+200;
            return false;
        }

        [System.Diagnostics.Conditional("S7O_AUTOLOOT_URSHI_DIAGNOSTICS")]
        private void TraceAutoUrshiMobility(string reason,double distance,IPlayerSkill skill,long now,
            IActor hoveredActor = null,bool monsterHovered = false)
        {
        }

        private uint _currencyAcd;
        private long _pileProbeStarted, _pileResumeAt, _goldRetryAt;
        private long _goldChangedAt;
        private int _goldSampleTick=-1, _goldCount;
        private IWorldCoordinate _goldCenter;

        // Observe only active nearby stacks. Ordinary pickup continues during the settling window.
        private bool GoldReady(IItem item,long now,bool cleanup)
        {
            var center=item.FloorCoordinate;
            if(center==null) return false;
            int tick=Hud.Game.CurrentGameTick;
            bool same=cleanup && _goldCenter!=null && now>=_goldChangedAt &&
                center.XYDistanceTo(_goldCenter)<3 && Math.Abs(center.Z-_goldCenter.Z)<3;
            if(!same || tick<_goldSampleTick || tick-_goldSampleTick>=3)
            {
                int count=0;
                foreach(var g in Hud.Game.Items)
                {
                    if(g==null || g.Location!=ItemLocation.Floor || g.SnoActor==null ||
                       g.SnoActor.Kind!=ActorKind.Gold || g.FloorCoordinate==null ||
                       g.WorldId!=item.WorldId || g.FloorCoordinate.XYDistanceTo(center)>=3) continue;
                    if(!cleanup) return true;
                    count++;
                }
                if(!cleanup) return false;
                if(!same || count!=_goldCount) _goldChangedAt=now;
                _goldCenter=center.Offset(0,0,0); _goldSampleTick=tick; _goldCount=count;
            }
            return _goldCount>0 && (CompleteRewardMode || now-_goldChangedAt>=90);
        }
        private bool _pileHoverBlocked, _pileOpposite;
        private static IWorldCoordinate ShortPileStep(IWorldCoordinate from,IWorldCoordinate goal,int attempt,bool opposite)
        {
            double side=((attempt&1)==0?1:-1)*(opposite?-1:1);
            double bearing=Math.Atan2(goal.Y-from.Y,goal.X-from.X);
            double angle=bearing+side*(from.XYDistanceTo(goal)<1.5f?Math.PI/2:opposite?0.74:0.44);
            return from.Offset(2.75f*(float)Math.Cos(angle),2.75f*(float)Math.Sin(angle),0);
        }
        private IWorldCoordinate _earlyPile;
        private uint _earlyWorld;
        private long _earlyAt;
        private bool EarlyPileStep(IItem item,long now)
        {
            if(item==null || item.FloorCoordinate==null || item.CentralXyDistanceToMe>10 ||
                _currencyPoint!=null || _lootNavProbeTick!=0 || _itemRecoverySeed!=0 ||
                _urshiRiskHoverSeed!=0 || _materialHoverSeed!=0 || _ultrawideStackedHoverSeed!=0 ||
                now<_pileResumeAt || Hud.Game.Me.AnimationState==AcdAnimationState.Running) return false;
            if(_earlyPile!=null && _earlyWorld==item.WorldId && now>=_earlyAt && now-_earlyAt<1500 &&
                _earlyPile.XYDistanceTo(item.FloorCoordinate)<4) return false;
            _earlyPile=item.FloorCoordinate.Offset(0,0,0); _earlyWorld=item.WorldId; _earlyAt=now;
            return true;
        }
        private int _pileAttempts;
        private long _pileFirstClick;
        private bool PileStalled(long now)
        {
            return _pileAttempts>=2 && now-_pileFirstClick>=200 && now>=_lastStackedLootClickMs &&
                now-_lastStackedLootClickMs<=StackedLootRotationMemoryMs;
        }
        private IWorldCoordinate _shardPile;
        private long _yieldShardUntil;
        private long _currencyNext,_currencyStart;
        private int _currencyAttempt;
        private IWorldCoordinate _currencyPoint;
        // Aim beyond the labels so the path passes through the pickup radius.
        private static IWorldCoordinate ShardCrossing(IWorldCoordinate from,IWorldCoordinate goal,int attempt)
        {
            float distance=from.XYDistanceTo(goal);
            double angle=Math.Atan2(goal.Y-from.Y,goal.X-from.X);
            int variant=(attempt-2)%8;
            double offset=variant<2?0:(variant%2==0?1:-1)*(variant<4?0.12:variant<6?0.24:0.36);
            if(distance<1.5f) offset=variant*Math.PI/4;
            float travel=Math.Min(15f,distance+(variant==0?5f:variant==1?9f:7f));
            return from.Offset(travel*(float)Math.Cos(angle+offset),travel*(float)Math.Sin(angle+offset),0);
        }

        private bool TryCurrencyStep(IItem item,long now,bool otherLoot=false)
        {
            if(item.FloorCoordinate==null || Hud.Game.IsInTown || IsBlockingLootUiOpen() ||
                !Hud.Window.IsForeground || s7o_InputReleaseArbiter.HasPendingRelease) return false;
            var from=Hud.Game.Me.FloorCoordinate;
            if(otherLoot && _currencyPoint==null && now<_pileResumeAt) return false;
            bool shardPile=IsBloodShard(item);
            if(!shardPile && otherLoot && _currencyPoint==null && now<_goldRetryAt) return false;
            // Adjacent stacks share one retry budget even when their actor order changes.
            bool samePile=shardPile && _currencyAcd!=0 && _shardPile!=null &&
                _shardPile.XYDistanceTo(item.FloorCoordinate)<=2f && Math.Abs(_shardPile.Z-item.FloorCoordinate.Z)<2;
            if((_currencyAcd!=item.AcdId && !samePile) || now<_currencyStart)
            {
                _shardPile=shardPile?item.FloorCoordinate.Offset(0,0,0):null;
                _yieldShardUntil=0;
                _currencyAcd=item.AcdId; _currencyStart=now; _currencyNext=0; _currencyAttempt=0;
                _currencyPoint=null; ClearLootNavigation();
            }
            if(otherLoot && now<_yieldShardUntil && _lootNavProbeTick==0)
            {
                
                return false;
            }
            // A visible shard still blocks Urshi. Back off instead of permanently disarming its only movement path.
            bool shardRecovery=shardPile && CompleteRewardMode && !otherLoot &&
                (_currencyAttempt>=8 || now-_currencyStart>3200);
            if(!shardRecovery && (now-_currencyStart>3200 || _currencyAttempt>=8)) return false;
            if(now<_currencyNext || now<_lootNavNextClick) return true;
            if(Hud.Game.Me.AnimationState==AcdAnimationState.Running) return true;
            var status=LootMapStatus();
            if(status==null) return false;
            _lootNavEpoch=status["epoch"];
            if(_currencyPoint==null)
            {
                var goal=item.FloorCoordinate;
                double angle=Math.Atan2(goal.Y-from.Y,goal.X-from.X);
                int k=_currencyAttempt%5;
                // Try a wider clear point before repeating a blocked straight projection.
                if(shardPile && otherLoot && k!=0) k=k==1?3:k==2?4:k-2;
                angle+=(k%2==1?1:-1)*((k+1)/2)*0.47;
                float distance=from.XYDistanceTo(goal);
                // Cross the shard pile rather than stopping at its center.
                float step=Math.Max(3.25f,Math.Min(10f,distance+(CompleteRewardMode && IsBloodShard(item)?2f:0f)));
                _pileProbeStarted=now; _pileOpposite=false;
                if(distance<=10 && (otherLoot || shardPile))
                {
                    // Approach beside the pile rather than clicking through its labels.
                    // When already standing on it, a short lateral step wakes pickup radius.
                    double side=(_currencyAttempt%2==0 ? 1 : -1);
                    double across=2.5*side;
                    double forward=distance+(_currencyAttempt%4>=2 ? 1.5 : 0);
                    if(distance<1) forward=0;
                    angle=Math.Atan2(goal.Y-from.Y,goal.X-from.X)+Math.Atan2(across,forward);
                    step=(float)Math.Sqrt(forward*forward+across*across);
                }
                // A short step avoids aiming into labels, while distant shard-only pickup retains its full approach.
                _currencyPoint=otherLoot && distance<=10 && (_currencyAttempt<2 || !shardPile)
                    ? ShortPileStep(from,goal,_currencyAttempt,false)
                    : from.Offset(step*(float)Math.Cos(angle),step*(float)Math.Sin(angle),0);
                if(shardPile && CompleteRewardMode && distance<=10 && _currencyAttempt>=2)
                {
                    _currencyPoint=ShardCrossing(from,goal,_currencyAttempt);
                    
                }
                _lootNavProbeTick=0;
            }
            bool clear=LootMapState(LootMapQuery("corridor",_lootNavEpoch,from,_currencyPoint,0.6f))=="ClearCandidate";
            // A long crossing may run into a wall beyond the pile. Test a short approach independently.
            if(!clear && shardPile && CompleteRewardMode && _currencyAttempt>=2 && !_pileOpposite &&
                _lootNavProbeTick==0 && from.XYDistanceTo(item.FloorCoordinate)<=10)
            {
                _currencyPoint=ShortPileStep(from,item.FloorCoordinate,_currencyAttempt,false);
                clear=LootMapState(LootMapQuery("corridor",_lootNavEpoch,from,_currencyPoint,0.6f))=="ClearCandidate";
                
            }
            bool sent=false;
            if(clear && now-_pileProbeStarted<=150)
            {
                _pileHoverBlocked=false;
                TryLootNavigationInput(_currencyPoint,null,null,now);
                if(_lootNavProbeTick!=0) return true;
                sent=_lootNavNextClick>now;
                // A blocked hover never sent a click. Allow one fresh, independently validated side probe.
                if(!sent && _pileHoverBlocked && !_pileOpposite && !_playerMoving &&
                    now-_pileProbeStarted<110 && from.XYDistanceTo(item.FloorCoordinate)<=10)
                {
                    _pileOpposite=true;
                    _currencyPoint=ShortPileStep(from,item.FloorCoordinate,_currencyAttempt,true);
                    
                    return true;
                }
            }
            _lootNavProbeTick=0;
            if(otherLoot && PileStalled(now)) _pileAttempts=0;
            _currencyPoint=null; _currencyAttempt++;
            _currencyNext=now+(shardRecovery?400:sent?300:45);
            if(otherLoot)
            {
                // After both sides fail, give item clicks time to collapse the stack.
                _pileResumeAt=now+(sent?300:120);
                _yieldShardUntil=_pileResumeAt;
                if(!shardPile && !sent && _pileOpposite) _goldRetryAt=now+600;
            }
            // Failed probes must not consume the next pickup opportunity.
            return sent || !otherLoot;
        }
        private bool TryLootNavigationInput(IWorldCoordinate point,IPlayerSkill skill,IActor door,long now,bool speedBoost=false)
        {
            if(now<_lootNavNextClick)return true;
            int x,y;
            if(!TryProjectAutoUrshiGroundPoint(point.X,point.Y,point.Z,out x,out y)) {
                var from=Hud.Game.Me.FloorCoordinate;double length=from.XYDistanceTo(point);
                if(skill!=null||door!=null||length<2)return true;
                var close=from.Offset((float)((point.X-from.X)*Math.Min(12,length)/length),
                    (float)((point.Y-from.Y)*Math.Min(12,length)/length),(float)((point.Z-from.Z)*Math.Min(12,length)/length));
                if(LootMapState(LootMapQuery("corridor",_lootNavEpoch,from,close,0.6f))!="ClearCandidate"
                    ||!TryProjectAutoUrshiGroundPoint(close.X,close.Y,close.Z,out x,out y))return true;
            }
            PauseDhStrafeForPickup();
            if(_lootNavProbeTick==0||Math.Abs(x-_lootNavProbeX)>4||Math.Abs(y-_lootNavProbeY)>4) {
                if(!TrySetCursorForWorldClick(x,y)){
                    DiagNavigationWait("cursor-stage-rejected",point,x,y,now);
                    if(_lootNavKind=="urshi" && skill!=null) {
                        ClearAutoUrshiMobilityAim(); _autoUrshiMobilityBlockedUntil=now+250;
                        TraceAutoUrshiMobility("cursor-stage-rejected",Hud.Game.Me.FloorCoordinate.XYDistanceTo(_lootNavGoal),skill,now);
                        return false;
                    }
                    return true;
                }
                // A staged mobility aim now owns the cursor. Discard any
                // earlier NPC probe left over from a map-unavailable frame.
                if (skill != null && _lootNavKind == "urshi") ClearAutoUrshiTalkHover();
                if(skill!=null && _lootNavKind=="urshi" && _autoUrshiActorPathActive)
                    _urshiProbeOrigin=Hud.Game.Me.FloorCoordinate.Offset(0,0,0);
                _lootNavProbeX=x;_lootNavProbeY=y;_lootNavProbeTick=Hud.Game.CurrentGameTick;DiagNavigationWait("cursor-staged",point,x,y,now);return true;
            }
            if(Hud.Game.CurrentGameTick==_lootNavProbeTick)return true;
            _lootNavProbeTick=0;NativePoint cursor;
            if(!Hud.Window.IsForeground||IsBlockingLootUiOpen()||!GetCursorPos(out cursor)
                ||Math.Abs(cursor.X-x)>4||Math.Abs(cursor.Y-y)>4
                ||(LootNavigationKeyState(1)&0x8000)!=0||(LootNavigationKeyState(2)&0x8000)!=0) {
                DiagNavigationWait("cursor-context-or-physical-input",point,x,y,now);
                if(_lootNavKind=="urshi" && skill!=null) {
                    TraceAutoUrshiMobility("cursor-interrupted",Hud.Game.Me.FloorCoordinate.XYDistanceTo(_lootNavGoal),skill,now);
                    ClearAutoUrshiMobilityAim(); _autoUrshiMobilityBlockedUntil=now+250;
                    return false;
                }
                return true;
            }
            if(skill==null) {
                if(door!=null?!door.IsSelected:GetSelectedActorSafe()!=null||Hud.Game.SelectedMonster2!=null){
                    if (door == null && _lootNavKind == "urshi")
                        _autoUrshiMapHoverBlocked = true;
                    if(object.ReferenceEquals(point,_currencyPoint)) _pileHoverBlocked=true;
                    DiagNavigationWait("hover-blocked",point,x,y,now);
                    if(door==null)RejectLootWalkPoint(point,"hover-blocked");
                    return true;
                }
                if (_lootNavKind == "urshi") _autoUrshiMapHoverBlocked = false;
                MouseLeftClick();
                if(_lootNavKind=="loot" && _lootWalkPoint!=null && point.XYDistanceTo(_lootWalkPoint)<0.25f)
                { _lootWalkSentAt=now;_lootWalkSentFrom=Hud.Game.Me.FloorCoordinate.Offset(0,0,0); }
            } else {
                bool urshi = _lootNavKind == "urshi";
                bool urshiDash = urshi && skill.SnoPower.Sno == Hud.Sno.SnoPowers.Monk_DashingStrike.Sno;
                var hoveredActor = GetSelectedActorSafe();
                bool monsterHovered = Hud.Game.SelectedMonster2 != null;
                if (IsMobilityHoverBlocked(urshi, urshiDash, skill.Key, Hud.Game.Me.WorldId, hoveredActor, monsterHovered))
                {
                    if (urshi)
                    {
                        TraceAutoUrshiMobility("landing-hover-blocked", Hud.Game.Me.FloorCoordinate.XYDistanceTo(_lootNavGoal),
                            skill, now, hoveredActor, monsterHovered);
                        if (TryRetargetUrshiDash(skill, point, x, y, now))
                        {
                            TraceAutoUrshiMobility("landing-retargeted", Hud.Game.Me.FloorCoordinate.XYDistanceTo(_lootNavGoal),
                                skill, now, hoveredActor, monsterHovered);
                            return true;
                        }
                        ClearAutoUrshiMobilityAim();
                        _autoUrshiMobilityBlockedUntil = now + 1500;
                    }
                    else _lootNavMobilityBlockedUntil = now + 1500;
                    return false;
                }
                bool rush=urshi && skill.SnoPower.Sno==Hud.Sno.SnoPowers.Necromancer_BloodRush.Sno;
                int beforeRush=rush?skill.Charges:-1;
                if(rush && (!UrshiRushReady(skill) || (_urshiRetryPending &&
                    (beforeRush<_urshiRushCharges || HasLootNavigationCastMovement(Hud.Game.Me.FloorCoordinate)))))
                {
                    TraceAutoUrshiMobility("rush-state-changed",Hud.Game.Me.FloorCoordinate.XYDistanceTo(_lootNavGoal),skill,now);
                    ClearAutoUrshiMobilityAim();
                    _urshiRetryPending=false;
                    _autoUrshiMobilityBlockedUntil=now+250;
                    return false;
                }
                if(!PulseLootNavigationSkill(skill)) {
                    if(urshi) {
                        ClearAutoUrshiMobilityAim(); _autoUrshiMobilityBlockedUntil=now+1500;
                        TraceAutoUrshiMobility("input-unavailable",Hud.Game.Me.FloorCoordinate.XYDistanceTo(_lootNavGoal),skill,now);
                    } else _lootNavMobilityBlockedUntil=now+1500;
                    return false;
                }
                var from=Hud.Game.Me.FloorCoordinate;
                uint sno=skill.SnoPower.Sno;
                if(urshi) {
                    _urshiRushCharges=beforeRush;
                    _urshiRetryPending=false;
                    ClearAutoUrshiMobilityAim();
                }
                _lootNavCasting=!speedBoost;_lootNavCastAt=now;_lootNavCastTick=Hud.Game.CurrentGameTick;
                _lootNavCastTimeoutMs=!urshi || sno==Hud.Sno.SnoPowers.Barbarian_Leap.Sno
                    || sno==Hud.Sno.SnoPowers.Crusader_FallingSword.Sno?900:AutoUrshiFastCastTimeoutMs;
                _lootNavCastX=from.X;_lootNavCastY=from.Y;
                if(speedBoost)_autoUrshiMobilityBlockedUntil=now+1200;
                if(urshi)TraceAutoUrshiMobility(speedBoost?"speed-boost-sent":"cast-sent",
                    from.XYDistanceTo(_lootNavGoal),skill,now,hoveredActor);
            }
            _lootNavNextClick=now+AutoUrshiReturnClickDelayMs;
            _lastClickMs=now;_lastCleanupClickFar=true;

            return true;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct LootNavigationKeyboard { public ushort Key,Scan;public uint Flags,Time;public IntPtr Extra; }
        private bool SendLootNavigationKey(int code,bool mouse,bool up)
        {
            var packet=new PickupInput();packet.Type=mouse?0u:1u;
            if(mouse)packet.Union.Mouse.Flags=code==1?(up?0x0004u:0x0002u):(up?0x0010u:0x0008u);
            else packet.Union.Keyboard=new LootNavigationKeyboard{Key=(ushort)code,Flags=up?2u:0u};
            return SendInput(1,new[]{packet},PickupInputSize)==1;
        }
        private bool PulseLootNavigationSkill(IPlayerSkill skill)
        {
            var bindings=Hud.GetPlugin<s7o_AutoSkill>();
            bool mouse=skill.Key==ActionKey.LeftSkill||skill.Key==ActionKey.RightSkill;
            int code=mouse?(skill.Key==ActionKey.LeftSkill?1:2):bindings!=null?bindings.GetCastVirtualKey(skill.Key):0;
            int modifier=bindings!=null?bindings.ForceStandstillVirtualKey:0;
            if(skill.Key==ActionKey.LeftSkill&&modifier==0)return false;
            if(code==0||(LootNavigationKeyState(code)&0x8000)!=0||s7o_InputReleaseArbiter.HasPendingRelease)return false;
            const string owner="s7o_AutoLoot.Navigation";int identity=mouse?(code==1?0x10001:0x10002):code;
            bool ownModifier=modifier!=0&&modifier!=code&&(LootNavigationKeyState(modifier)&0x8000)==0;
            if(ownModifier&&!s7o_InputReleaseArbiter.Down(owner,modifier,()=>SendLootNavigationKey(modifier,false,false)))return false;
            try {
                if(!s7o_InputReleaseArbiter.Down(owner,identity,()=>SendLootNavigationKey(code,mouse,false)))return false;
                s7o_InputReleaseArbiter.Up(owner,identity,()=>SendLootNavigationKey(code,mouse,true));return true;
            } finally {
                if(ownModifier)s7o_InputReleaseArbiter.Up(owner,modifier,()=>SendLootNavigationKey(modifier,false,true));
            }
        }

        private bool TryReturnTowardAutoUrshi(long now)
        {
            if (_autoUrshiTalkDone || !_talkToUrshiAfterLoot || !_autoUrshiHasLastSeenWorld ||
                _autoUrshiActorPathActive || _autoUrshiApproachAborted)
                return false;

            var me = Hud.Game.Me;
            if (me == null || me.FloorCoordinate == null ||
                me.FloorCoordinate.XYDistanceTo(_autoUrshiLastSeenX, _autoUrshiLastSeenY) > AutoUrshiUnknownApproachMaxYards)
                return false;

            _autoUrshiReturning = true;

            if (_autoUrshiReturnClicks + _autoUrshiRejectedReturnProbes >= AutoUrshiReturnMaxClicks)
            {
                AbortAutoUrshiApproach(now);
                return false;
            }

            if (s7o_InputReleaseArbiter.HasPendingRelease ||
                (LootNavigationKeyState(1) & 0x8000) != 0 || (LootNavigationKeyState(2) & 0x8000) != 0)
            {
                _autoUrshiReturnProbeTick = 0;
                return false;
            }

            if (now < _nextAutoUrshiReturnMs)
                return true;

            int x, y;
            if (_autoUrshiReturnProbeTick == 0)
            {
                if (!TryGetAutoUrshiReturnPoint(out x, out y) || !TrySetCursorForWorldClick(x, y))
                {
                    RejectAutoUrshiReturnProbe(now);
                    return false;
                }
                _autoUrshiReturnProbeX = x;
                _autoUrshiReturnProbeY = y;
                _autoUrshiReturnProbeTick = Hud.Game.CurrentGameTick;
                _autoUrshiReturnProbeMs = now;
                return true;
            }
            if (Hud.Game.CurrentGameTick == _autoUrshiReturnProbeTick)
                return true;

            NativePoint cursor;
            x = _autoUrshiReturnProbeX;
            y = _autoUrshiReturnProbeY;
            _autoUrshiReturnProbeTick = 0;
            // Ground is only an approach fallback. A changed cursor or physical
            // input yields without treating the underlying waypoint as blocked.
            if (now - _autoUrshiReturnProbeMs > CursorRestoreExpireMs || !GetCursorPos(out cursor) ||
                Math.Abs(cursor.X - x) > 4 || Math.Abs(cursor.Y - y) > 4 ||
                (LootNavigationKeyState(1) & 0x8000) != 0 || (LootNavigationKeyState(2) & 0x8000) != 0)
            {
                _nextAutoUrshiReturnMs = now + AutoUrshiReturnClickDelayMs;
                return false;
            }

            if (GetSelectedActorSafe() != null || Hud.Game.SelectedMonster2 != null ||
                !TrySetCursorForWorldClick(x, y))
            {
                RejectAutoUrshiReturnProbe(now);
                return false;
            }

            MouseLeftClick();
            BeginAutoUrshiApproach(now, false);

            _autoUrshiReturnClicks++;
            _nextAutoUrshiReturnMs = now + AutoUrshiReturnClickDelayMs;
            _lastClickMs = now;
            _lastCleanupClickFar = true;
            return true;
        }

        private void RejectAutoUrshiReturnProbe(long now)
        {
            BeginAutoUrshiApproach(now, false);
            _autoUrshiRejectedReturnProbes++;
            _nextAutoUrshiReturnMs = now + AutoUrshiReturnClickDelayMs;
        }

        private void BeginAutoUrshiApproach(long now, bool actorPath)
        {
            if (actorPath && !_autoUrshiActorPathActive)
            {
                _autoUrshiActorPathActive = true;
                _urshiRetryUntil=now+1200;
                _urshiRetryAt=now;
                _autoUrshiReturning = false;
                _autoUrshiReturnProbeTick = 0;
                // A new actor click is not movement: preserve the no-progress budget.
                _nextAutoUrshiReturnMs = 0;
            }

            if (_autoUrshiApproachSampleMs != 0)
                return;

            try
            {
                var me = Hud != null && Hud.Game != null ? Hud.Game.Me : null;
                if (me != null && me.FloorCoordinate != null)
                {
                    SeedAutoUrshiApproachSample(now, me.FloorCoordinate.X, me.FloorCoordinate.Y);
                }
            }
            catch { }
        }

        private bool UpdateAutoUrshiApproachProgress(long now)
        {
            if (_autoUrshiApproachSampleMs == 0)
                return true;

            try
            {
                var me = Hud != null && Hud.Game != null ? Hud.Game.Me : null;
                if (me == null || me.FloorCoordinate == null)
                    return true;

                float x = me.FloorCoordinate.X;
                float y = me.FloorCoordinate.Y;

                if (_autoUrshiActorPathActive && _autoUrshiHasLastSeenWorld)
                {
                    float goalDx = x - _autoUrshiLastSeenX;
                    float goalDy = y - _autoUrshiLastSeenY;
                    float goalDistance = (float)Math.Sqrt(goalDx * goalDx + goalDy * goalDy);

                    if (!_autoUrshiApproachHasGoalDistance)
                    {
                        _autoUrshiApproachBestGoalDistance = goalDistance;
                        _autoUrshiApproachHasGoalDistance = true;
                    }
                    else if (goalDistance <= _autoUrshiApproachBestGoalDistance - AutoUrshiApproachProgressYards)
                    {
                        _autoUrshiApproachBestGoalDistance = goalDistance;
                        SeedAutoUrshiApproachSample(now, x, y);
                        return true;
                    }

                    // A valid navmesh route around a wall/ledge can initially move
                    // sideways or slightly away from Urshi. Count real player movement
                    // as progress too; only genuine immobility is a path stall.
                    float movedX = x - _autoUrshiApproachSampleX;
                    float movedY = y - _autoUrshiApproachSampleY;
                    if (movedX * movedX + movedY * movedY >=
                        AutoUrshiApproachProgressYards * AutoUrshiApproachProgressYards)
                    {
                        SeedAutoUrshiApproachSample(now, x, y);
                        return true;
                    }

                    if (now - _autoUrshiApproachSampleMs < AutoUrshiApproachStallMs)
                        return true;

                    // A hover-confirmed actor click can still be swallowed by a UI mask or
                    // fail to start native pathing. Preserve the known outbound trail and
                    // demote to the existing map/native approach instead of dead-ending.
                    if (_autoUrshiStallFallbackUsed)
                    {
                        AbortAutoUrshiApproach(now);
                        return false;
                    }
                    _autoUrshiStallFallbackUsed = true;
                    _autoUrshiApproachSampleMs = now;
                    _autoUrshiActorPathActive = false;
                    _autoUrshiReturning = false;
                    _autoUrshiReturnProbeTick = 0;
                    _autoUrshiTalkAttempts = 0;
                    _autoUrshiTalkCooldownUntilMs = 0;
                    _nextAutoUrshiTalkMs = 0;
                    return TryReturnTowardAutoUrshi(now);
                }

                float dx = x - _autoUrshiApproachSampleX;
                float dy = y - _autoUrshiApproachSampleY;

                if (dx * dx + dy * dy >=
                    AutoUrshiApproachProgressYards * AutoUrshiApproachProgressYards)
                {
                    _autoUrshiReturnClicks = 0;
                    SeedAutoUrshiApproachSample(now, x, y);
                    return true;
                }

                if (now - _autoUrshiApproachSampleMs < AutoUrshiApproachStallMs)
                    return true;

                AbortAutoUrshiApproach(now);
                return false;
            }
            catch
            {
                return true;
            }
        }

        private void SeedAutoUrshiApproachSample(long now, float x, float y)
        {
            _autoUrshiStallFallbackUsed = false;
            _autoUrshiReturnClicks = 0;
            _autoUrshiRejectedReturnProbes = 0;
            _autoUrshiApproachSampleMs = now;
            _autoUrshiApproachSampleX = x;
            _autoUrshiApproachSampleY = y;

            if (_autoUrshiActorPathActive && _autoUrshiHasLastSeenWorld)
            {
                float dx = x - _autoUrshiLastSeenX;
                float dy = y - _autoUrshiLastSeenY;
                float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                if (!_autoUrshiApproachHasGoalDistance || distance < _autoUrshiApproachBestGoalDistance)
                    _autoUrshiApproachBestGoalDistance = distance;
                _autoUrshiApproachHasGoalDistance = true;
            }
        }

        private void ResetAutoUrshiApproachSample()
        {
            _autoUrshiRejectedReturnProbes = 0;
            _autoUrshiStallFallbackUsed = false;
            _autoUrshiApproachSampleMs = 0;
            _autoUrshiApproachSampleX = 0f;
            _autoUrshiApproachSampleY = 0f;
            _autoUrshiApproachBestGoalDistance = 0f;
            _autoUrshiApproachHasGoalDistance = false;
        }

        private void AbortAutoUrshiApproach(long now)
        {
            _autoUrshiApproachAborted = true;
            _autoUrshiReturnProbeTick = 0;
            _autoUrshiActorPathActive = false;
            _autoUrshiReturning = false;

            _autoUrshiReturnClicks = 0;
            _nextAutoUrshiReturnMs = 0;
            ResetAutoUrshiApproachSample();
            _nextAutoUrshiTalkMs = 0;
            _autoUrshiTalkCooldownUntilMs = 0;
            _autoUrshiTalkAttempts = 0;
            ResetAutoUrshiTalkReadyState();
            RestoreAutoUrshiTalkCursor(now);
        }

private bool TryGetAutoUrshiReturnPoint(out int x,out int y)
        {
            x=y=0;
            try {
                var me=Hud.Game.Me.FloorCoordinate;
                float distance=me.XYDistanceTo(_autoUrshiLastSeenX,_autoUrshiLastSeenY);
                if(distance<AutoUrshiReturnMinClickYards||distance>AutoUrshiUnknownApproachMaxYards)return false;
                // Map navigation owns known obstacles; missing coverage keeps the bounded native fallback.
                float firstStep = Math.Max(AutoUrshiReturnMinClickYards,
                    Math.Min(18f, distance) - 6f * Math.Min(2, _autoUrshiRejectedReturnProbes));
                for(float step=firstStep;step>=AutoUrshiReturnMinClickYards;step-=6f) {
                    float fraction=step/distance;
                    if(TryProjectAutoUrshiGroundPoint(me.X+(_autoUrshiLastSeenX-me.X)*fraction,
                        me.Y+(_autoUrshiLastSeenY-me.Y)*fraction,me.Z,out x,out y))return true;
                }
            }catch{}
            return false;
        }

        private bool TryProjectAutoUrshiGroundPoint(float wx, float wy, float wz, out int x, out int y)
        {
            x = y = 0;
            var world = Hud.Window.CreateWorldCoordinate(wx, wy, wz);
            if (world == null || !world.IsValid) return false;
            var screen = world.ToScreenCoordinate(true, true);
            if (screen == null || float.IsNaN(screen.X) || float.IsNaN(screen.Y) ||
                float.IsInfinity(screen.X) || float.IsInfinity(screen.Y)) return false;
            x = (int)Math.Round(screen.X + Hud.Window.Offset.X);
            y = (int)Math.Round(screen.Y + Hud.Window.Offset.Y);
            return IsSafeSyntheticWorldClick(x, y);
        }

        private void ResetAutoUrshiTalkReadyState()
        {
            _autoUrshiRecentTalkOpenedUntilMs = 0;
            _autoUrshiTalkLootCancelAttempts = 0;
            _nextAutoUrshiTalkLootCancelMs = 0;
            _autoUrshiGemHandoffActive = false;
            ResetAutoUrshiGemHandoffWatch();
            ClearAutoUrshiTalkHover();
        }

        // Only accelerate a missing cue after real pickup activity in this reward batch.
        private static bool MissingCueReady(long now,long start,long picked,long clicked)
        {
            long age=now-start;
            if(age>=5500) return true;
            return age>=4400 && picked>=start && now-Math.Max(picked,clicked)>=250;
        }

        private bool IsAutoUrshiRewardBatchReady(long now)
        {
            if(_guardianRewardPending)return false;
            if (!_talkToUrshiAfterLoot || _postRiftCleanupStartedMs == 0 ||
                _autoUrshiRewardGateStartedMs == 0)
                return false;

            if (CompleteRewardMode)
            {
                // A full pouch skips walking, but is not evidence that rewards have appeared.
                if (!_autoUrshiBloodShardRewardObserved &&
                    !MissingCueReady(now,_autoUrshiRewardGateStartedMs,_rewardPickedAt,Math.Max(_lastLootProgressMs,_lastClickMs)))
                    return false;
                // No quiet period. A later wanted drop can reopen collection during the trip.
                return !HasVisibleEligibleLootBlockingUrshiTalk();
            }

            // Reward cues describe the drop batch. Eligible items still on the floor
            // must finish pickup before the handoff starts filtering ordinary loot.
            if (HasLiveAutoUrshiPrimaryReward())
                return false;

            return _autoUrshiObservedLegendaryRewardCount >= AutoUrshiLegendaryRewardMinObserved ||
                _autoUrshiBloodShardRewardObserved ||
                now - _autoUrshiRewardGateStartedMs >= AutoUrshiHandoffFallbackMs;
        }

        private bool HasLiveAutoUrshiPrimaryReward(bool ignoredByHandoffOnly = false)
        {
            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Items == null)
                    return false;

                long now = Hud.Game.CurrentRealTimeMilliseconds;
                IActor protectedChest = GetUnopenedProtectedChest();
                int freeSlots = SafeFreeSlots();
                int range = PostRiftLootRangeYards();

                foreach (var item in Hud.Game.Items)
                {
                    if (item == null || item.Location != ItemLocation.Floor || !IsProjectedFloorItemVisible(item))
                        continue;
                    if (!IsAutoUrshiPrimaryReward(item) || (ignoredByHandoffOnly && IsAutoUrshiHandoffLoot(item)) ||
                        IsExcludedPickup(item) ||
                        IsSuppressedDroppedItem(item, now))
                        continue;
                    if (IsProtectedChestRisk(item, protectedChest) ||
                        item.CentralXyDistanceToMe > range ||
                        WantedPriority(item) < 0 || !CanFit(item, freeSlots))
                        continue;

                    if (!IsProtectedAutoUrshiLoot(item))
                    {
                        if (IsCleanupStuckIgnored(item, now))
                            continue;

                        // Short hover/stack rotations should get another pickup attempt.
                        // Longer backoffs still let an obstructed pickup yield to Urshi.
                        long retryAt;
                        if (_retryAfterMs.TryGetValue(item.Seed, out retryAt) &&
                            retryAt - now > UrshiRiskRotateItemMs)
                            continue;
                    }

                    return true;
                }
            }
            catch { }

            return false;
        }

        private static bool CanRetryUrshiRush(bool used,double distance,int before,int current,bool freshTick)
        {
            return freshTick && !used && distance>=AutoUrshiMobilityMinYards && before>=0 && current>=before;
        }

        private bool HasLootNavigationCastMovement(IWorldCoordinate from)
        {
            if (from == null || !from.IsValid) return false;
            double dx = from.X - _lootNavCastX;
            double dy = from.Y - _lootNavCastY;
            return dx * dx + dy * dy >= 9;
        }

        private bool ObserveLootNavigationCast(IWorldCoordinate from, string kind, double distance, long now)
        {
            bool freshTick = Hud.Game.CurrentGameTick != _lootNavCastTick;
            if (freshTick && HasLootNavigationCastMovement(from))
            {
                _lootNavCasting = false;
                _lootNavProgressAt = now;
                _lootNavProbeTick = 0;
                if(kind=="urshi") { _urshiRetryUsed=false; _urshiRetryPending=false; }
                if(kind=="urshi" && _urshiWalkingCast)
                {
                    _urshiWalkingCast=false;
                    if(distance<AutoUrshiMobilityMinYards) _nextAutoUrshiTalkMs=0;
                }
                if (kind == "urshi") TraceAutoUrshiMobility("movement-observed", distance, null, now);
                return false;
            }

            if ((!freshTick && kind != "urshi") || now - _lootNavCastAt < _lootNavCastTimeoutMs)
            {
                if (kind == "urshi") TraceAutoUrshiMobility("observation-pending-before-map", distance, null, now);
                return true;
            }

            _lootNavCasting = false;
            _lootNavProbeTick = 0;
            if (kind == "urshi")
            {
                _urshiWalkingCast=false;
                var rush=_urshiRushCharges<0 ? null : Hud.Game.Me.Powers.UsedSkills.FirstOrDefault(
                    k=>k!=null && k.SnoPower!=null && k.SnoPower.Sno==Hud.Sno.SnoPowers.Necromancer_BloodRush.Sno);
                TraceAutoUrshiMobility("cast-unobserved",distance,rush,now);
                LootMobilityKind retryKind; float retryReach;
                _urshiRetryPending=CanRetryUrshiRush(_urshiRetryUsed,distance,_urshiRushCharges,
                    rush==null?-1:rush.Charges,freshTick) &&
                    TryGetAutoUrshiMobility(rush,out retryKind,out retryReach);
                if(_urshiRetryPending)
                {
                    _urshiRetryUsed=true;
                    _autoUrshiMobilityBlockedUntil=now;
                    TraceAutoUrshiMobility("rush-retry-eligible",distance,rush,now);
                }
                else _autoUrshiMobilityBlockedUntil=now+1500;
            }
            else _lootNavMobilityBlockedUntil = now + 1500;

            return false;
        }

        private bool KeepAutoUrshiMobilityHandoff(long now, IWorldCoordinate from, uint worldId, int tick)
        {
            if (_autoUrshiMobilityHandoffLocked) return true;
            if (_lootNavKind != "urshi" || !_lootNavCasting || _lootNavWorld != worldId) return false;
            // The in-flight cast has the existing bounded observation window.
            if (tick == _lootNavCastTick || !HasLootNavigationCastMovement(from))
                return now - _lootNavCastAt < _lootNavCastTimeoutMs;

            _autoUrshiMobilityHandoffLocked = true;
            TraceAutoUrshiMobility("handoff-locked-after-movement", from.XYDistanceTo(_lootNavGoal), null, now);
            return true;
        }

        private void ResumeRewardPickupBeforeUrshiTalk(long now)
        {
            if (!_autoUrshiHandoffCommitted || _autoUrshiTalkDone)
                return;

            var me = Hud.Game.Me;
            if (!CompleteRewardMode && KeepAutoUrshiMobilityHandoff(now, me.FloorCoordinate, me.WorldId, Hud.Game.CurrentGameTick))
            {
                TraceAutoUrshiDeferredLoot(now);
                return;
            }

            // The initial cleanup and a failed cast can still recover ordinary late rewards.
            // Gems and protected loot remain eligible through the committed candidate filter.
            if (CompleteRewardMode ? !HasVisibleEligibleLootBlockingUrshiTalk() : !HasLiveAutoUrshiPrimaryReward(ignoredByHandoffOnly: true))
                return;

            TraceAutoUrshiHandoff("cleanup-reopened-for-late-reward");
            _autoUrshiHandoffCommitted = false;
            if (_lootNavKind == "urshi")
                ClearLootNavigation();
            AbortAutoUrshiTalkForVisibleLoot(now);
        }

        [System.Diagnostics.Conditional("S7O_AUTOLOOT_URSHI_DIAGNOSTICS")]
        private void TraceAutoUrshiDeferredLoot(long now)
        {
        }

        [System.Diagnostics.Conditional("S7O_AUTOLOOT_URSHI_DIAGNOSTICS")]
        private void TraceAutoUrshiHandoff(string reason, string details = null)
        {
        }

        [System.Diagnostics.Conditional("S7O_AUTOLOOT_URSHI_DIAGNOSTICS")]
        private void TraceAutoUrshiHandoffPickup(IItem item)
        {
        }

        private int PostRiftLootRangeYards()
        {
            return Math.Max(_eventPickupRangeYards, PostRiftApproachRangeYards);
        }

        private bool TryCommitAutoUrshiHandoff(long now)
        {
            if (_autoUrshiHandoffCommitted)
                return true;

            if (!IsAutoUrshiRewardBatchReady(now))
                return false;

            _autoUrshiHandoffCommitted = true;
            TraceAutoUrshiHandoff("committed", " complete="+CompleteRewardMode+" shardCue="+_autoUrshiBloodShardRewardObserved+" elapsed="+(now-_autoUrshiRewardGateStartedMs));
            StopDhStrafeForUrshiHandoff();
            return true;
        }

        private void ResetAutoUrshiGemHandoffWatch()
        {
            _autoUrshiHandoffPortalObserved = false;
            _autoUrshiHandoffTransformObserved = false;
        }

        private void ClearAutoUrshiTalkHover()
        {
            _autoUrshiHoverClickAtMs = 0;
            _autoUrshiHoverX = 0;
            _autoUrshiHoverY = 0;
        }

        private void RestoreAutoUrshiTalkCursor(long now)
        {
            if (!_autoUrshiHasRestorePoint) return;
            ScheduleCursorRestore(_autoUrshiRestorePoint, now);
            _autoUrshiHasRestorePoint = false;
            _autoUrshiRestorePoint = new NativePoint();
        }

        private void AbortAutoUrshiTalkForVisibleLoot(long now)
        {
            RestoreAutoUrshiTalkCursor(now);
            _autoUrshiReturnProbeTick = 0;
            _autoUrshiActorPathActive = false;
            _autoUrshiReturning = false;
            ResetAutoUrshiApproachSample();
            _nextAutoUrshiTalkMs = 0;
            _autoUrshiTalkAttempts = 0;
            _autoUrshiHoverClickAtMs = 0;
            _autoUrshiHoverX = 0;
            _autoUrshiHoverY = 0;
            _autoUrshiTalkDone = false;
            _autoUrshiGemHandoffActive = false;
            ResetAutoUrshiGemHandoffWatch();
            _autoUrshiRecentTalkOpenedUntilMs = 0;
            _autoUrshiTalkLootCancelAttempts = 0;
            _nextAutoUrshiTalkLootCancelMs = 0;
        }

        private void MarkUrshiPanelCloseForFastLootResume(long now)
        {
            _lastCleanupClickFar = false;

            long resumeMs = now - CleanupDelayMs;
            _lastClickMs = resumeMs > 0 ? resumeMs : 0;
        }


        private bool ShouldProbeNearbyUrshi(IActor urshi, long now, bool playerMoving)
        {
            // A verified actor click can use the game's pathfinder even when
            // a nearby ground waypoint is masked by a pylon or another actor.
            return _autoUrshiMapHoverBlocked && !_lootNavCasting && !_autoUrshiActorPathActive && !_autoUrshiReturning &&
                (_autoUrshiHoverClickAtMs != 0 ||
                    (!playerMoving && now >= _autoUrshiTalkCooldownUntilMs && now >= _nextAutoUrshiTalkMs &&
                        urshi != null && urshi.CentralXyDistanceToMe < AutoUrshiMobilityMinYards &&
                        IsAutoUrshiTalkActorClickable(urshi)));
        }

        private bool TryTalkToUrshiAfterLoot(long now, IActor urshi, bool preferMapFallback = false)
        {
            if (_autoUrshiReturning && _autoUrshiStallFallbackUsed) return false;
            if (_autoUrshiTalkDone || !_talkToUrshiAfterLoot || _autoUrshiApproachAborted ||
                urshi == null || urshi.WorldId != Hud.Game.Me.WorldId ||
                !IsAutoUrshiProjectedInViewport(urshi) || urshi.ScreenCoordinate == null)
            {
                ResetAutoUrshiTalkReadyState();
                return false;
            }

            if (HasVisibleEligibleLootBlockingUrshiTalk())
            {
                AbortAutoUrshiTalkForVisibleLoot(now);
                return false;
            }

            if (IsUrshiRecoveryUiVisible())
            {
                if (_autoUrshiTalkAttempts > 0)
                    _autoUrshiTalkDone = true;
                RestoreAutoUrshiTalkCursor(now);
                return false;
            }

            if (!TryCommitAutoUrshiHandoff(now))
            {
                ResetAutoUrshiTalkReadyState();
                return false;
            }

            if (_autoUrshiHoverClickAtMs == 0 && (now < _autoUrshiTalkCooldownUntilMs || now < _nextAutoUrshiTalkMs))
                return false;

            if (s7o_InputReleaseArbiter.HasPendingRelease || (LootNavigationKeyState(1) & 0x8000) != 0 ||
                (LootNavigationKeyState(2) & 0x8000) != 0)
            {
                _autoUrshiHasRestorePoint = false;
                ClearAutoUrshiTalkHover();
                return true;
            }

            if (_autoUrshiHoverClickAtMs != 0)
            {
                if (now < _autoUrshiHoverClickAtMs || Hud.Game.CurrentGameTick == _autoUrshiHoverTick)
                    return true;

                NativePoint cursor;
                if (!GetCursorPos(out cursor) || cursor.X != _autoUrshiHoverX || cursor.Y != _autoUrshiHoverY)
                {
                    _autoUrshiHasRestorePoint = false;
                    ClearAutoUrshiTalkHover();
                    _nextAutoUrshiTalkMs = now + AutoUrshiTalkProbeRetryMs;
                    return true;
                }

                if (IsAutoUrshiHoverConfirmed(urshi, GetSelectedActorSafe(), Hud.Game.SelectedMonster2 != null)
                    && IsAutoUrshiTalkPointClear(cursor.X, cursor.Y))
                {
                    ResetAutoUrshiGemHandoffWatch();
                    CacheAccidentalUrshiClickPoint(urshi);
                    MouseLeftClick();
                    BeginAutoUrshiApproach(now, true);

                    _autoUrshiRecentTalkOpenedUntilMs = now + AutoUrshiRecentTalkLootCancelWindowMs;
                    _autoUrshiTalkLootCancelAttempts = 0;
                    _nextAutoUrshiTalkLootCancelMs = 0;

                    if (_autoUrshiHasRestorePoint)
                    {
                        RestoreAutoUrshiTalkCursor(now);
                        GuardPickupCursorRestore(cursor, urshi.WorldId);
                    }
                    ClearAutoUrshiTalkHover();
                    _nextAutoUrshiTalkMs = now + AutoUrshiTalkClickDelayMs;
                    _lastClickMs = now;
                    return true;
                }

                ClearAutoUrshiTalkHover();
                _nextAutoUrshiTalkMs = now + AutoUrshiTalkProbeRetryMs;
            }

            if (_autoUrshiTalkAttempts >= AutoUrshiTalkMaxAttempts)
            {
                RestoreAutoUrshiTalkCursor(now);
                _autoUrshiTalkAttempts = 0;
                _nextAutoUrshiTalkMs = now + AutoUrshiTalkProbeRetryMs;

                if (_autoUrshiReturning)
                {
                    // Geometry keeps changing while breadcrumbs advance. Recycle the
                    // bounded probe budget without interrupting the known return route.
                    return false;
                }

                if (preferMapFallback)
                {
                    _autoUrshiTalkCooldownUntilMs = now + AutoUrshiTalkRetryCooldownMs;
                    return false;
                }

                // Projection plus a UI-safe offset only proves that a probe point exists.
                // If a full hover budget cannot select Urshi (for example because his
                // projected actor is masked by the skill bar/portrait UI), approach until
                // the geometry changes instead of jittering here behind an 8s cooldown.
                _autoUrshiTalkCooldownUntilMs = 0;
                if (TryReturnTowardAutoUrshi(now))
                    return false;

                _autoUrshiTalkCooldownUntilMs = now + AutoUrshiTalkRetryCooldownMs;
                return false;
            }

            return BeginAutoUrshiTalkHoverProbe(now, urshi);
        }

        private static bool IsAutoUrshiHoverConfirmed(IActor urshi, IActor selectedActor, bool monsterSelected)
        {
            if (monsterSelected) return false;
            return selectedActor == null ? urshi.IsSelected :
                selectedActor.WorldId == urshi.WorldId && selectedActor.AcdId == urshi.AcdId && IsUrshiActor(selectedActor);
        }

        private bool BeginAutoUrshiTalkHoverProbe(long now, IActor urshi)
        {
            int x, y;
            if (!TryGetAutoUrshiTalkPoint(urshi, _autoUrshiTalkAttempts, out x, out y))
                return false;

            if (!_autoUrshiHasRestorePoint)
            {
                NativePoint old;
                if (GetCursorPos(out old))
                {
                    _autoUrshiRestorePoint = old;
                    _autoUrshiHasRestorePoint = true;
                }
            }

            if (!TrySetCursorForWorldClick(x, y))
                return false;

            _autoUrshiHoverX = x;
            _autoUrshiHoverY = y;
            _autoUrshiHoverClickAtMs = now + AutoUrshiTalkHoverSettleMs;
            _autoUrshiHoverTick = Hud.Game.CurrentGameTick;
            _autoUrshiTalkAttempts++;
            return true;
        }

        private bool TryGetAutoUrshiTalkPoint(IActor urshi, int attempt, out int x, out int y)
        {
            x = 0;
            y = 0;
            if (urshi == null || urshi.ScreenCoordinate == null)
                return false;

            float scale = UiScale();
            for (int probe = 0; probe < AutoUrshiTalkMaxAttempts; probe++)
            {
                float ox = 0f;
                float oy = 0f;
                int phase = ((attempt < 0 ? 0 : attempt) + probe) % AutoUrshiTalkMaxAttempts;

                switch (phase)
                {
                    case 0: ox = 0f; oy = 0f; break;
                    case 1: ox = 0f; oy = 14f; break;
                    case 2: ox = -14f; oy = 8f; break;
                    case 3: ox = 14f; oy = 8f; break;
                    case 4: ox = 0f; oy = 28f; break;
                    case 5: ox = -22f; oy = 18f; break;
                    case 6: ox = 22f; oy = 18f; break;
                    case 7: ox = -28f; oy = 0f; break;
                    case 8: ox = 28f; oy = 0f; break;
                    case 9: ox = 0f; oy = -8f; break;
                    case 10: ox = -14f; oy = -8f; break;
                    case 11: ox = 14f; oy = -8f; break;
                    case 12: ox = 0f; oy = -20f; break;
                    case 13: ox = -18f; oy = -20f; break;
                    case 14: ox = 18f; oy = -20f; break;
                    default: ox = 0f; oy = -32f; break;
                }

                int candidateX = (int)Math.Round((double)urshi.ScreenCoordinate.X + (double)Hud.Window.Offset.X + (double)(ox * scale));
                int candidateY = (int)Math.Round((double)urshi.ScreenCoordinate.Y + (double)Hud.Window.Offset.Y + (double)(oy * scale));
                if (!IsAutoUrshiTalkPointClear(candidateX, candidateY))
                    continue;

                x = candidateX;
                y = candidateY;
                return true;
            }

            return false;
        }

        private bool IsAutoUrshiTalkPointClear(int screenX, int screenY)
        {
            if (!IsSafeSyntheticWorldClick(screenX, screenY) || Hud == null || Hud.Window == null)
                return false;

            try
            {
                var size = Hud.Window.Size;
                float scale = UiScale();
                float margin = AutoUrshiClickClearancePx * scale;
                float x = screenX - Hud.Window.Offset.X;
                float y = screenY - Hud.Window.Offset.Y;
                if (x < margin || y < margin || x > size.Width - margin || y > size.Height - margin)
                    return false;

                for (int i = 0; i < ClickGuardRects1920x1080.Length; i++)
                {
                    RectangleF r = ScaleClickGuardRect(ClickGuardRects1920x1080[i], size);
                    r.Inflate(margin, margin);
                    if (r.Contains(x, y))
                        return false;
                }

                foreach (IPlayer player in Hud.Game.Players)
                {
                    if (player == null || !player.IsInGame || player.PortraitUiElement == null ||
                        !player.PortraitUiElement.Visible)
                        continue;
                    RectangleF r = player.PortraitUiElement.Rectangle;
                    r.Inflate(margin, margin);
                    if (r.Contains(x, y))
                        return false;
                }
            }
            catch { return false; }

            return true;
        }

        private bool TryGetUiSafeItemClickPoint(IItem item, int startAttempt, bool cleanup, bool stacked, out int x, out int y)
        {
            x = 0;
            y = 0;
            if (item == null || item.ScreenCoordinate == null) return false;

            bool material = IsNoSpaceMaterialPickup(item);
            int variants = material ? 1 : (stacked ? 12 : 8);
            for (int i = 0; i < variants; i++)
            {
                int phase = Math.Max(0, startAttempt) + i;
                int candidateX, candidateY;
                if (material)
                    GetMaterialClickPoint(item, phase, out candidateX, out candidateY);
                else if (stacked)
                    GetStackedLootClickPoint(item, phase, cleanup, out candidateX, out candidateY);
                else
                    GetClickPoint(item, phase, true, out candidateX, out candidateY);

                if (!IsSafeSyntheticWorldClick(candidateX, candidateY))
                    continue;

                x = candidateX;
                y = candidateY;
                return true;
            }

            if (TryGetFloorClickPoint(item, out x, out y) && IsSafeSyntheticWorldClick(x, y))
                return true;

            x = 0;
            y = 0;
            return false;
        }

        private bool TrySetCursorForWorldClick(int x, int y)
        {
            if (!IsSafeSyntheticWorldClick(x, y) || !SetCursorPos(x, y)) return false;
            _lastIssuedPickupCursorPoint = new NativePoint { X = x, Y = y };
            _hasIssuedPickupCursorPoint = true;
            return true;
        }

        private bool IsSafeSyntheticWorldClick(int screenX, int screenY)
        {
            try
            {
                if (Hud == null || Hud.Window == null || !Hud.Window.IsForeground) return false;
                if (!IsInsideGameWindow(screenX, screenY)) return false;

                float clientX = screenX - Hud.Window.Offset.X;
                float clientY = screenY - Hud.Window.Offset.Y;
                return !IsClickDangerUiClient(clientX, clientY);
            }
            catch { return true; } // UI safety is fail-open; never globally disable AutoLoot on API anomalies.
        }

        private bool IsClickDangerUiClient(float x, float y)
        {
            return IsInsideExplicitClickGuard(x, y) || IsInsidePlayerPortraitFace(x, y);
        }

        private bool IsInsideExplicitClickGuard(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null) return false;
                var size = Hud.Window.Size;
                if (size.Width <= 0 || size.Height <= 0) return false;
                for (int i = 0; i < ClickGuardRects1920x1080.Length; i++)
                {
                    RectangleF r = ScaleClickGuardRect(ClickGuardRects1920x1080[i], size);
                    if (x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom)
                        return true;
                }
            }
            catch { return false; }
            return false;
        }

        private static RectangleF ScaleClickGuardRect(RectangleF source, Size size)
        {
            float scale = Math.Min(size.Width / ClickGuardReferenceWidth, size.Height / ClickGuardReferenceHeight);
            if (scale <= 0f) return RectangleF.Empty;

            float extraX = size.Width - ClickGuardReferenceWidth * scale;
            float extraY = size.Height - ClickGuardReferenceHeight * scale;
            float centerX = source.Left + source.Width * 0.5f;
            float centerY = source.Top + source.Height * 0.5f;
            float offsetX = centerX < ClickGuardReferenceWidth / 3f ? 0f
                : centerX > ClickGuardReferenceWidth * 2f / 3f ? extraX : extraX * 0.5f;
            float offsetY = centerY < ClickGuardReferenceHeight / 3f ? 0f
                : centerY > ClickGuardReferenceHeight * 2f / 3f ? extraY : extraY * 0.5f;

            return new RectangleF(source.Left * scale + offsetX, source.Top * scale + offsetY,
                source.Width * scale, source.Height * scale);
        }

        private bool IsInsidePlayerPortraitFace(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Players == null) return false;
                foreach (IPlayer player in Hud.Game.Players)
                {
                    try
                    {
                        if (player == null || !player.IsInGame || player.PortraitUiElement == null
                            || !player.PortraitUiElement.Visible) continue;
                        RectangleF rect = player.PortraitUiElement.Rectangle;
                        if (rect.Width <= 0f || rect.Height <= 0f) continue;
                        if (x >= rect.Left && x <= rect.Right && y >= rect.Top && y <= rect.Bottom)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private bool IsBlockingLootUiOpen()
        {
            if (IsChatEntryOpen()) return true;
            if (IsUiVisible(_skillPaneSkillsList)) return true;
            if (IsUiVisible(_vendorMainPage)) return true;
            if (IsUiVisible(_shopMainPanel)) return true;
            if (IsUiVisible(_scriptedSequenceDialog)) return true;

            try
            {
                if (Hud.Render.WorldMapUiElement != null && Hud.Render.WorldMapUiElement.Visible) return true;
                if (Hud.Inventory != null)
                {
                    if (IsUiVisible(Hud.Inventory.InventoryMainUiElement)) return true;
                    if (IsUiVisible(Hud.Inventory.StashMainUiElement)) return true;
                    if (IsUiVisible(Hud.Inventory.FollowerMainUiElement)) return true;
                }
            }
            catch { }

            return false;
        }

        private bool IsInsideGameWindow(int x, int y)
        {
            try
            {
                int left = (int)Math.Round((double)Hud.Window.Offset.X);
                int top = (int)Math.Round((double)Hud.Window.Offset.Y);
                int right = left + (int)Math.Round((double)Hud.Window.Size.Width);
                int bottom = top + (int)Math.Round((double)Hud.Window.Size.Height);
                return x >= left && x <= right && y >= top && y <= bottom;
            }
            catch { return false; }
        }

        private void ResetConfirmedPostRift()
        {
            _confirmedPostRiftWorld = 0;
            _postRiftPreviousHealthPct = double.NaN;
            _postRiftDamagePauseUntilMs = 0;
        }

        private bool IsConfirmedPostRift(IPlayer me, out IActor urshi, out bool searchedForUrshi)
        {
            urshi = null;
            searchedForUrshi = false;
            uint world = me.WorldId;
            var area = Hud.Game.SpecialArea;
            if (world == 0 || (area != SpecialArea.GreaterRift && area != SpecialArea.None))
            {
                if (_confirmedPostRiftWorld != 0) ResetConfirmedPostRift();
                return false;
            }

            if (_confirmedPostRiftWorld == world && !_guardianRewardPending) return true;
            if (_confirmedPostRiftWorld != 0 && _confirmedPostRiftWorld != world) ResetConfirmedPostRift();

            // FreeHUD can clear GreaterRift during the Guardian's death animation.
            // Keep same-world kill evidence until the usual area or town reset.
            bool sameGuardianWorld = _guardianRewardWorld == world;
            if (_guardianRewardCompletedAt != 0 && sameGuardianWorld)
            {
                _confirmedPostRiftWorld = world;
                return true;
            }

            // If the area flag already cleared, require a recorded Guardian kill
            // here before accepting Urshi as the missing reward confirmation.
            bool awaitingSameWorldReward = sameGuardianWorld && _guardianRewardPending;
            if ((area != SpecialArea.GreaterRift && !awaitingSameWorldReward) || Hud.Game.RiftPercentage < 100.0d)
                return _confirmedPostRiftWorld == world;
            urshi = GetUrshiActor();
            searchedForUrshi = true;
            if (urshi == null || urshi.WorldId != world) return _confirmedPostRiftWorld == world;
            if (awaitingSameWorldReward)
                CompleteGuardianRewardTimer(Hud.Game.CurrentRealTimeMilliseconds, "native-urshi-present");
            _confirmedPostRiftWorld = world;
            return true;
        }

        private bool PausePostRiftForDamage(IPlayer me, long now)
        {
            bool paused = now < _postRiftDamagePauseUntilMs;
            var defense = me.Defense;
            if (defense == null) return paused;
            double healthPct = defense.HealthPct;
            if (double.IsNaN(healthPct) || healthPct < 0.0 || healthPct > 100.0) return paused;

            if (healthPct <= PostRiftDamagePauseHealthPct && healthPct < _postRiftPreviousHealthPct)
            {
                _postRiftDamagePauseUntilMs = now + PostRiftDamageQuietMs;
                if (!paused)
                {
                    // Drop pending input and restart approach sampling after combat.
                    // Keep confirmed rewards, retry budgets and the Urshi handoff.
                    CancelPendingPickupInput();
                    _autoUrshiActorPathActive = false;
                    _autoUrshiReturning = false;
                    ResetAutoUrshiApproachSample();
                }
            }
            else if (healthPct >= PostRiftDamageResumeHealthPct)
                _postRiftDamagePauseUntilMs = 0;

            _postRiftPreviousHealthPct = healthPct;
            return now < _postRiftDamagePauseUntilMs;
        }

        private bool IsPostRiftCleanup(bool confirmedPostRift, IActor urshi)
        {
            if (confirmedPostRift) return true;
            try
            {
                bool greaterRift = Hud.Game.SpecialArea == SpecialArea.GreaterRift;
                if (!greaterRift && urshi == null)
                {
                    _cleanupLatched = false;
                    return false;
                }

                if (HasNearbyAttackableMonster(CleanupMonsterBlockYards)) return false;
                if (_cleanupLatched) return true;

                if (Hud.Game.RiftPercentage < 100.0d && urshi == null) return false;

                _cleanupLatched = true;
                return true;
            }
            catch { return false; }
        }

        private bool HasNearbyAttackableMonster(int yards)
        {
            try
            {
                return Hud.Game.AliveMonsters.Any(m => m != null && m.IsAlive && m.Attackable && !m.Illusion && m.CentralXyDistanceToMe <= yards);
            }
            catch { return true; }
        }

        private IActor GetUnopenedProtectedChest()
        {
            try
            {
                return Hud.Game.Actors.FirstOrDefault(a => IsUnopenedProtectedChest(a) && a.CentralXyDistanceToMe <= ProtectedChestBlockYards);
            }
            catch { return null; }
        }

        private bool HasUnopenedProtectedChestNearby(int yards)
        {
            try
            {
                return Hud.Game.Actors.Any(a => IsUnopenedProtectedChest(a) && a.CentralXyDistanceToMe <= yards);
            }
            catch { return true; }
        }

        private static bool IsUnopenedProtectedChest(IActor actor)
        {
            if (actor == null || actor.SnoActor == null) return false;
            ActorSnoEnum sno = actor.SnoActor.Sno;
            if (sno != ActorSnoEnum._p76_chest && sno != ActorSnoEnum._p73_chestreward) return false;
            if (actor.IsDisabled || actor.IsOperated) return false;
            return actor.IsClickable || actor.DisplayOnOverlay;
        }

        private static bool IsProtectedChestRisk(IItem item, IActor chest)
        {
            try { return item != null && chest != null && item.FloorCoordinate.XYDistanceTo(chest.FloorCoordinate) <= ProtectedChestRiskYards; }
            catch { return true; }
        }

        private bool ShouldPauseForGoblinPack(long now)
        {
            int count = 0;
            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (monster == null || !monster.IsAlive || monster.Illusion ||
                        monster.CentralXyDistanceToMe > GoblinPackBlockYards || !IsTreasureGoblin(monster))
                        continue;
                    if (++count >= GoblinPackMinCount) break;
                }
            }
            catch { return _goblinPackPaused; }

            if (!_goblinPackPaused)
            {
                if (count < GoblinPackMinCount) return false;
                _goblinPackPaused = true;
            }

            if (count > 0)
            {
                _goblinFreeSinceMs = 0;
                return true;
            }

            if (_goblinFreeSinceMs == 0)
                _goblinFreeSinceMs = now;
            if (now - _goblinFreeSinceMs < GoblinPackClearMs)
                return true;

            _goblinPackPaused = false;
            _goblinFreeSinceMs = 0;
            return false;
        }

        private bool HasActiveVisionFight()
        {
            if (!IsVisionWorld()) return false;
            try { if (Hud.Game.IsGoblinOnScreen) return true; } catch { }
            try
            {
                return Hud.Game.AliveMonsters.Any(m => m != null && m.IsAlive && !m.Illusion && m.CentralXyDistanceToMe <= VisionFightBlockYards && (m.Attackable || IsTreasureGoblin(m)));
            }
            catch { return true; }
        }

        private bool IsVisionWorld()
        {
            try
            {
                var me = Hud != null && Hud.Game != null ? Hud.Game.Me : null;
                if (me == null) return false;
                if (IsP76WorldSno(me.WorldSno)) return true;
                var area = me.SnoArea;
                string code = area != null ? area.Code : null;
                return !string.IsNullOrEmpty(code) && code.IndexOf("p76", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static bool IsP76WorldSno(uint sno)
        {
            switch (sno)
            {
                case 488371u: case 488457u: case 488658u: case 488686u: case 488695u:
                case 488725u: case 488760u: case 488769u: case 488786u: case 488792u:
                case 488817u: case 488826u: case 488829u: case 488837u: case 488862u:
                    return true;
                default: return false;
            }
        }

        private static bool IsTreasureGoblin(IActor actor)
        {
            if (actor == null || actor.SnoActor == null) return false;
            int sno = (int)actor.SnoActor.Sno;
            return (sno >= 5984 && sno <= 5987)
                || sno == 391593 || sno == 408354 || sno == 408655 || sno == 408989 || sno == 413289 || sno == 428663 || sno == 429161 || sno == 450993
                || (sno >= 487312 && sno <= 487318)
                || sno == 488564 || sno == 488932 || (sno >= 488935 && sno <= 488939);
        }

        private bool IsUiVisible(IUiElement element)
        {
            try
            {
                if (element == null) return false;
                element.Refresh();
                return element.Visible;
            }
            catch { return false; }
        }

        private bool IsUrshiGemPaneVisible()
        {
            return IsUiVisible(_urshiGemPane);
        }

        private bool IsUrshiConversationVisible()
        {
            return IsUiVisible(_urshiConversationMain);
        }

        private bool IsUrshiRecoveryUiVisible()
        {
            return IsUrshiGemPaneVisible() || IsUrshiConversationVisible();
        }

        private bool IsChatEntryOpen()
        {
            return IsUiVisible(_chatEditLine);
        }

        private bool IsStashUiOpen()
        {
            try
            {
                return Hud != null
                    && Hud.Inventory != null
                    && Hud.Inventory.StashMainUiElement != null
                    && Hud.Inventory.StashMainUiElement.Visible;
            }
            catch { return false; }
        }

        private bool CanSendUrshiRecoverySpace()
        {
            if (IsChatEntryOpen()) return false;
            if (IsStashUiOpen()) return false;
            return true;
        }


        private IItem FindVisibleFloorItemBySeed(int seed)
        {
            if (seed == 0)
                return null;

            try
            {
                return Hud.Game.Items.FirstOrDefault(i =>
                    i != null
                    && i.Seed == seed
                    && i.Location == ItemLocation.Floor
                    && IsProjectedFloorItemVisible(i));
            }
            catch { return null; }
        }

        private void ClearUrshiArmedRecoveryState(bool clearFallback)
        {
            _urshiArmedSeed = 0;
            _urshiArmedUntilMs = 0;
            _nextUrshiSpaceMs = 0;
            _urshiSpaceAttempts = 0;
            ClearUrshiRiskLootHover();
            _urshiPortalCancelAttempts = 0;
            _nextAutoUrshiTalkMs = 0;
            _autoUrshiTalkCooldownUntilMs = 0;
            _autoUrshiTalkAttempts = 0;
            _autoUrshiHoverClickAtMs = 0;
            _autoUrshiHoverX = 0;
            _autoUrshiHoverY = 0;
            _autoUrshiTalkDone = false;
            _autoUrshiGemHandoffActive = false;
            _autoUrshiHasRestorePoint = false;
            _autoUrshiRestorePoint = new NativePoint();
            if (clearFallback)
            {
                _urshiFallbackSeed = 0;
                _urshiFallbackUntilMs = 0;
            }
        }

        private bool HasPendingArmedUrshiLoot(long now)
        {
            if (_urshiArmedSeed == 0 || now > _urshiArmedUntilMs)
                return false;

            IItem item = FindVisibleFloorItemBySeed(_urshiArmedSeed);
            return item == null || WantedPriority(item) >= 0;
        }

        private bool HasRecentIntentionalUrshiTalk(long now)
        {
            return _autoUrshiRecentTalkOpenedUntilMs != 0 && now <= _autoUrshiRecentTalkOpenedUntilMs;
        }

        private bool HandleAutoUrshiTalkInterruptedByNewLoot(long now)
        {
            if (!HasRecentIntentionalUrshiTalk(now))
                return false;

            if (!HasVisibleEligibleLootBlockingUrshiTalk())
                return false;

            if (now < _nextAutoUrshiTalkLootCancelMs)
                return true;

            if (!CanSendUrshiRecoverySpace())
                return true;

            if (_autoUrshiTalkLootCancelAttempts >= AutoUrshiTalkLootCancelMaxAttempts)
                return true;

            SendSpace();

            _autoUrshiTalkLootCancelAttempts++;
            _nextAutoUrshiTalkLootCancelMs = now + AutoUrshiTalkLootCancelRetryMs;
            MarkUrshiPanelCloseForFastLootResume(now);

            // This was not a failed pickup. Do not increment Urshi misclick counters.
            // Reset only talk state so visible loot can be picked up after the panel closes.
            _nextAutoUrshiTalkMs = 0;
            _autoUrshiTalkAttempts = 0;
            ClearAutoUrshiTalkHover();
            _autoUrshiTalkDone = false;

            return true;
        }

        private bool HasPendingGenericUrshiPickupRecovery(long now)
        {
            if (_genericUrshiRecoverySeed == 0 || now > _genericUrshiRecoveryUntilMs)
                return false;

            return HasVisibleEligibleLootBlockingUrshiTalk();
        }

        private bool IsIntentionalAutoUrshiInteraction(long now)
        {
            return _autoUrshiGemHandoffActive || HasRecentIntentionalUrshiTalk(now);
        }

        private void CompleteAutoUrshiGemHandoff()
        {
            TraceAutoUrshiHandoff("gem-pane-open");
            ClearAccidentalUrshiRecoveryState();
            CacheAccidentalUrshiClickPoint(GetUrshiActor());
            _autoUrshiActorPathActive = false;
            _autoUrshiReturning = false;
            ResetAutoUrshiApproachSample();
            ClearAutoUrshiTalkHover();

            // The real gem pane now belongs to Auto Gem Upgrade. Drop every AutoLoot
            // recovery/cursor state that could send Space or move the cursor over it.
            _urshiArmedSeed = 0;
            _urshiArmedUntilMs = 0;
            _nextUrshiSpaceMs = 0;
            _urshiSpaceAttempts = 0;
            _urshiFallbackSeed = 0;
            _urshiFallbackUntilMs = 0;
            ClearUrshiRiskLootHover();
            ClearGenericUrshiRecoveryState();

            _nextAutoUrshiTalkMs = 0;
            _autoUrshiTalkCooldownUntilMs = 0;
            _autoUrshiTalkAttempts = 0;
            _autoUrshiRecentTalkOpenedUntilMs = 0;
            _autoUrshiTalkLootCancelAttempts = 0;
            _nextAutoUrshiTalkLootCancelMs = 0;
            _autoUrshiTalkDone = true;
            _autoUrshiHandoffCommitted = true;
            _autoUrshiGemHandoffActive = true;

            _autoUrshiHasRestorePoint = false;
            _autoUrshiRestorePoint = new NativePoint();
            _pendingCursorRestore = false;
            _pendingCursorRestoreAtMs = 0;
            _pendingCursorRestoreExpireMs = 0;
        }

        private bool ShouldRecoverUnsafeAutoUrshiGemHandoff(long now)
        {
            try
            {
                if (!TryCommitAutoUrshiHandoff(now))
                    return true;

                IPlayer me = Hud != null && Hud.Game != null ? Hud.Game.Me : null;
                if (me == null)
                    return HasVisibleEligibleLootBlockingUrshiTalk();

                AcdAnimationState state = me.AnimationState;
                if (state == AcdAnimationState.Transform)
                {
                    _autoUrshiHandoffTransformObserved = true;
                    return false;
                }

                if (state == AcdAnimationState.CastingPortal)
                    _autoUrshiHandoffPortalObserved = true;

                if (_autoUrshiHandoffTransformObserved && !CompleteRewardMode)
                    return false;

                return HasVisibleEligibleLootBlockingUrshiTalk()
                    || (!_autoUrshiHandoffCommitted
                        && (state == AcdAnimationState.Running
                            || (_autoUrshiHandoffPortalObserved && state != AcdAnimationState.CastingPortal)));
            }
            catch
            {
                return false;
            }
        }

        private bool BeginUnsafeAutoUrshiHandoffRecovery(long now)
        {
            if (CompleteRewardMode && _autoUrshiHandoffCommitted)
            {
                TraceAutoUrshiHandoff("late-loot-recovery");
                _autoUrshiHandoffCommitted=false;
                _autoUrshiMobilityHandoffLocked=false;
                if (_lootNavKind=="urshi") ClearLootNavigation();
            }
            bool hadClickPoint = _accidentalUrshiHasClickPoint;
            int clickX = _accidentalUrshiClickX;
            int clickY = _accidentalUrshiClickY;

            ClearAccidentalUrshiRecoveryState();
            _autoUrshiUnsafeHandoffRecoveryActive = true;
            _accidentalUrshiRecoveryUntilMs = now + UrshiPanelRecoveryWindowMs + UrshiPortalFollowupMs;
            _nextUrshiSpaceMs = now;
            _urshiSpaceAttempts = 0;

            if (hadClickPoint)
            {
                _accidentalUrshiHasClickPoint = true;
                _accidentalUrshiClickX = clickX;
                _accidentalUrshiClickY = clickY;
            }
            CacheAccidentalUrshiClickPoint(GetUrshiActor());

            _autoUrshiTalkDone = false;
            _autoUrshiGemHandoffActive = false;
            _autoUrshiRecentTalkOpenedUntilMs = 0;
            _autoUrshiTalkLootCancelAttempts = 0;
            _nextAutoUrshiTalkLootCancelMs = 0;
            ResetAutoUrshiGemHandoffWatch();

            return HandlePendingAccidentalUrshiRecovery(now, Hud.Game.Me);
        }

        private void ClearAccidentalUrshiRecoveryState(bool preservePortalWatch=false)
        {
            long watch=preservePortalWatch?_accidentalUrshiPortalWatchUntilMs:0;
            long until=preservePortalWatch?_accidentalUrshiRecoveryUntilMs:0;
            bool hasPoint=preservePortalWatch && _accidentalUrshiHasClickPoint;
            int x=_accidentalUrshiClickX,y=_accidentalUrshiClickY;
            _accidentalUrshiRecoverySeed = 0;
            _accidentalUrshiRecoveryUntilMs = 0;
            _accidentalUrshiPortalWatchUntilMs = 0;
            _accidentalUrshiRecoveryArmed = false;
            _autoUrshiUnsafeHandoffRecoveryActive = false;
            _accidentalUrshiHasClickPoint = false;
            _accidentalUrshiClickX = 0;
            _accidentalUrshiClickY = 0;
            _urshiPortalCancelAttempts = 0;
            if(watch>0) {_accidentalUrshiPortalWatchUntilMs=watch;_accidentalUrshiRecoveryUntilMs=Math.Max(until,watch);
                _accidentalUrshiHasClickPoint=hasPoint;_accidentalUrshiClickX=x;_accidentalUrshiClickY=y;}
        }

        private void CacheAccidentalUrshiClickPoint(IActor urshi)
        {
            int x, y;
            if (urshi == null || !IsAutoUrshiProjectedInViewport(urshi) || urshi.ScreenCoordinate == null
                || !TryGetAutoUrshiTalkPoint(urshi, 0, out x, out y))
                return;

            _accidentalUrshiClickX = x;
            _accidentalUrshiClickY = y;
            _accidentalUrshiHasClickPoint = true;
        }

        private bool TryGetAccidentalUrshiClickPoint(int attempt, out int x, out int y)
        {
            IActor urshi = GetUrshiActor();
            if (urshi == null)
            {
                IActor selectedActor = GetSelectedActorSafe();
                if (IsUrshiActor(selectedActor))
                    urshi = selectedActor;
            }

            if (urshi != null && IsAutoUrshiProjectedInViewport(urshi) && urshi.ScreenCoordinate != null
                && TryGetAutoUrshiTalkPoint(urshi, attempt, out x, out y))
            {
                _accidentalUrshiClickX = x;
                _accidentalUrshiClickY = y;
                _accidentalUrshiHasClickPoint = true;
                return true;
            }

            x = _accidentalUrshiClickX;
            y = _accidentalUrshiClickY;
            return _accidentalUrshiHasClickPoint && IsSafeSyntheticWorldClick(x, y);
        }

        private void BeginAccidentalUrshiRecovery(int seed, bool armed, long now)
        {
            if (_accidentalUrshiRecoverySeed == seed)
            {
                CacheAccidentalUrshiClickPoint(GetUrshiActor());
                return;
            }

            bool hasCachedPoint = _accidentalUrshiHasClickPoint;
            int cachedX = _accidentalUrshiClickX;
            int cachedY = _accidentalUrshiClickY;
            ClearAccidentalUrshiRecoveryState();
            _accidentalUrshiRecoverySeed = seed;
            _accidentalUrshiRecoveryUntilMs = now + UrshiPanelRecoveryWindowMs + UrshiPortalFollowupMs;
            _accidentalUrshiRecoveryArmed = armed;
            _nextUrshiSpaceMs = now + UrshiPortalArbitrationMs;
            _urshiSpaceAttempts = 0;
            if (hasCachedPoint)
            {
                _accidentalUrshiHasClickPoint = true;
                _accidentalUrshiClickX = cachedX;
                _accidentalUrshiClickY = cachedY;
            }
            CacheAccidentalUrshiClickPoint(GetUrshiActor());

            if (armed)
            {
                HandleArmedUrshiMisclick(now);
            }
            else
            {
                HandleGenericUrshiPickupMisclick(now);
            }
        }

        private void FinishAccidentalUrshiRecovery(long now)
        {
            int seed = _accidentalUrshiRecoverySeed;
            bool armed = _accidentalUrshiRecoveryArmed;
            ClearAccidentalUrshiRecoveryState();

            if (armed && _urshiArmedSeed == seed)
                ClearUrshiArmedRecoveryState(false);
            if (!armed && _genericUrshiRecoverySeed == seed)
                ClearGenericUrshiRecoveryState();

            MarkUrshiPanelCloseForFastLootResume(now);
        }

        private bool HandlePendingAccidentalUrshiRecovery(long now, IPlayer me)
        {
            if(_autoUrshiHandoffCommitted && !_autoUrshiUnsafeHandoffRecoveryActive && _accidentalUrshiRecoverySeed==0)
            { ClearAccidentalUrshiRecoveryState();return false; }
            if (_accidentalUrshiRecoverySeed == 0 && !_autoUrshiUnsafeHandoffRecoveryActive
                && now>_accidentalUrshiPortalWatchUntilMs)
                return false;

            if (now > _accidentalUrshiRecoveryUntilMs)
            {
                FinishAccidentalUrshiRecovery(now);
                return false;
            }

            IItem item = _accidentalUrshiRecoverySeed != 0
                ? FindVisibleFloorItemBySeed(_accidentalUrshiRecoverySeed)
                : null;
            if (item != null && WantedPriority(item) < 0)
            {
                FinishAccidentalUrshiRecovery(now);
                return false;
            }

            if (me != null && me.AnimationState == AcdAnimationState.CastingPortal)
                return HandleAccidentalUrshiPortalCancel(now);

            bool recoveryUiVisible = IsUrshiRecoveryUiVisible();
            if (recoveryUiVisible)
            {
                CacheAccidentalUrshiClickPoint(GetUrshiActor());

                if (now < _nextUrshiSpaceMs || !CanSendUrshiRecoverySpace())
                    return true;

                if (_urshiSpaceAttempts >= UrshiSpaceMaxAttempts)
                    return true;

                SendSpace();
                _urshiSpaceAttempts++;
                _nextUrshiSpaceMs = now + UrshiSpaceRetryMs;
                _accidentalUrshiPortalWatchUntilMs = now + UrshiPortalFollowupMs;
                MarkUrshiPanelCloseForFastLootResume(now);
                return true;
            }

            if (_urshiPortalCancelAttempts > 0)
            {
                FinishAccidentalUrshiRecovery(now);
                return false;
            }

            if (_accidentalUrshiPortalWatchUntilMs != 0 && now <= _accidentalUrshiPortalWatchUntilMs)
            {
                _accidentalUrshiRecoverySeed=0;_autoUrshiUnsafeHandoffRecoveryActive=false;
                return false; // Keep watching for an actual portal; confirmed closed UI no longer blocks loot.
            }

            FinishAccidentalUrshiRecovery(now);
            return false;
        }

        private bool HandleAccidentalUrshiPortalCancel(long now)
        {
            IPlayer me = Hud.Game.Me;
            if (me == null || me.AnimationState != AcdAnimationState.CastingPortal)
                return false;

            if (_urshiPortalCancelAttempts >= UrshiPortalCancelMaxAttempts
                || IsChatEntryOpen()
                || IsStashUiOpen())
                return true;

            if (now < _nextUrshiSpaceMs)
                return true;

            int x, y;
            if (!TryGetAccidentalUrshiClickPoint(_urshiPortalCancelAttempts, out x, out y)
                || !TrySetCursorForWorldClick(x, y))
            {
                _nextUrshiSpaceMs = now + UrshiPortalCancelRetryMs;
                return true;
            }

            _pendingCursorRestore = false;
            MouseLeftClick();
            _urshiPortalCancelAttempts++;
            _accidentalUrshiPortalWatchUntilMs = 0;
            _nextUrshiSpaceMs = now + UrshiPortalCancelRetryMs;
            _lastClickMs = now;
            return true;
        }

        private bool HandleAutoLootUrshiRecovery(long now)
        {
            bool gemPaneVisible = IsUrshiGemPaneVisible();
            bool conversationVisible = IsUrshiConversationVisible();
            bool recoveryUiVisible = gemPaneVisible || conversationVisible;
            bool intentionalAutoTalk = IsIntentionalAutoUrshiInteraction(now);

            if (recoveryUiVisible)
            {
                _autoUrshiActorPathActive = false;
                _autoUrshiReturning = false;
                ResetAutoUrshiApproachSample();
                BeginAutoUrshiRewardBatch(_postRiftCleanupStartedMs != 0, now, true);

                // Acknowledge the intentional actor click here, before the normal
                // candidate pipeline can schedule another Urshi click during the
                // conversation-to-gem-pane transition.
                if (intentionalAutoTalk)
                    _autoUrshiTalkDone = true;
            }

            if (!recoveryUiVisible)
            {
                if (_autoUrshiGemHandoffActive)
                {
                    _autoUrshiGemHandoffActive = false;
                    ResetAutoUrshiGemHandoffWatch();
                    ClearAccidentalUrshiRecoveryState();
                    return false;
                }

                // Auto Gem advances the conversation before the real pane appears.
                // Keep AutoLoot inert during that short gap unless it intentionally
                // cancelled the conversation because genuinely new loot appeared.
                if (_autoUrshiTalkDone
                    && _autoUrshiTalkLootCancelAttempts == 0
                    && HasRecentIntentionalUrshiTalk(now))
                {
                    return true;
                }

                if (_urshiArmedSeed != 0 && now > _urshiArmedUntilMs)
                    ClearUrshiArmedRecoveryState(false);

                if (_genericUrshiRecoverySeed != 0 && now > _genericUrshiRecoveryUntilMs)
                    ClearGenericUrshiRecoveryState();

                _urshiPortalCancelAttempts = 0;
                return false;
            }

            if (gemPaneVisible && _autoUrshiRewardGateStartedMs != 0 && !intentionalAutoTalk)
            {
                // A real user-opened pane is authoritative when no eligible loot or known
                // synthetic pickup recovery remains. The fixed auto-handoff settle timer alone
                // must never make AutoLoot close Urshi on the player.
                if (!HasPendingArmedUrshiLoot(now)
                    && !HasPendingGenericUrshiPickupRecovery(now)
                    && !HasVisibleEligibleLootBlockingUrshiTalk())
                {
                    CompleteAutoUrshiGemHandoff();
                    return true;
                }

                if (ShouldRecoverUnsafeAutoUrshiGemHandoff(now))
                    return BeginUnsafeAutoUrshiHandoffRecovery(now);

                CompleteAutoUrshiGemHandoff();
                return true;
            }

            if (intentionalAutoTalk)
            {
                // Keep a clean pane under Auto Gem control. If loot remains, movement
                // resumes, or the portal drops before transform, re-enter the existing
                // guarded Urshi recovery instead of consuming the handoff permanently.
                if (gemPaneVisible)
                {
                    if (ShouldRecoverUnsafeAutoUrshiGemHandoff(now))
                        return BeginUnsafeAutoUrshiHandoffRecovery(now);

                    if (!_autoUrshiGemHandoffActive)
                        CompleteAutoUrshiGemHandoff();
                    return true;
                }

                if (HandleAutoUrshiTalkInterruptedByNewLoot(now))
                    return true;

                return true;
            }

            if (HasPendingArmedUrshiLoot(now))
            {
                BeginAccidentalUrshiRecovery(_urshiArmedSeed, true, now);
                return HandlePendingAccidentalUrshiRecovery(now, Hud.Game.Me);
            }

            if (_urshiArmedSeed != 0
                && (now > _urshiArmedUntilMs || FindVisibleFloorItemBySeed(_urshiArmedSeed) == null))
                ClearUrshiArmedRecoveryState(true);

            if (HasPendingGenericUrshiPickupRecovery(now))
            {
                BeginAccidentalUrshiRecovery(_genericUrshiRecoverySeed, false, now);
                return HandlePendingAccidentalUrshiRecovery(now, Hud.Game.Me);
            }

            ClearGenericUrshiRecoveryState();
            return true;
        }

        private void HandleGenericUrshiPickupMisclick(long now)
        {
            if (_genericUrshiRecoverySeed == 0)
                return;

            int seed = _genericUrshiRecoverySeed;

            int closes;
            _urshiMisclicksBySeed.TryGetValue(seed, out closes);
            closes++;
            _urshiMisclicksBySeed[seed] = closes;

            _attempts[seed] = 0;

            if (_lastClickSeed == seed)
                _lastClickSeed = 0;

            if (closes >= UrshiProblemItemMisclickLimit)
            {
                _retryAfterMs[seed] = now + UrshiProblemItemSuppressMs;
                _cleanupStuckIgnoreUntilMs[seed] = now + CleanupStuckIgnoreMs;
                _nextUrshiRiskClickMs = now + UrshiFallbackRetryDelayMs;
            }
            else
            {
                _retryAfterMs[seed] = now + UrshiFallbackRetryDelayMs;
                _nextUrshiRiskClickMs = now + UrshiFallbackRetryDelayMs;
            }
        }

        private void HandleArmedUrshiMisclick(long now)
        {
            if (_urshiArmedSeed == 0)
                return;

            int seed = _urshiArmedSeed;
            int closes;
            _urshiMisclicksBySeed.TryGetValue(seed, out closes);
            closes++;
            _urshiMisclicksBySeed[seed] = closes;

            _attempts[seed] = 0;

            if (_lastClickSeed == seed)
                _lastClickSeed = 0;

            if (closes >= UrshiProblemItemMisclickLimit)
            {
                _retryAfterMs[seed] = now + UrshiProblemItemSuppressMs;
                _cleanupStuckIgnoreUntilMs[seed] = now + CleanupStuckIgnoreMs;
                _nextUrshiRiskClickMs = now + UrshiFallbackRetryDelayMs;
                _urshiFallbackSeed = 0;
                _urshiFallbackUntilMs = 0;
            }
            else
            {
                _urshiFallbackSeed = seed;
                _urshiFallbackUntilMs = now + UrshiFallbackWindowMs;
                _retryAfterMs[seed] = now + UrshiFallbackRetryDelayMs;
                _nextUrshiRiskClickMs = now + UrshiFallbackRetryDelayMs;
            }
        }

        private IActor GetUrshiActor()
        {
            try { return Hud.Game.Actors.FirstOrDefault(a => IsUrshiActor(a)); }
            catch { return null; }
        }

        private static bool IsUrshiActor(IActor actor)
        {
            return actor != null && actor.SnoActor != null && actor.SnoActor.Sno == ActorSnoEnum._p1_lr_tieredrift_nephalem;
        }

        private static bool IsUrshiRisk(IItem item, IActor urshi)
        {
            try { return item != null && urshi != null && item.FloorCoordinate.XYDistanceTo(urshi.FloorCoordinate) <= UrshiRiskYards; }
            catch { return false; }
        }

        private float UiScale()
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return 1f;

                float sx = Hud.Window.Size.Width / 1920f;
                float sy = Hud.Window.Size.Height / 1080f;
                float s = Math.Min(sx, sy);

                if (s < 0.65f) return 0.65f;
                if (s > 2.25f) return 2.25f;
                return s;
            }
            catch { return 1f; }
        }

        private uint _urshiProbeAcd,_urshiProbeAnn,_urshiProbeWorld;
        private int _urshiProbeNextPhase,_urshiProbeBaseX,_urshiProbeBaseY;
        private bool TryGetUrshiSafeFallbackClickPoint(IItem item, IActor urshi, int attempt, bool stackedLoot, out int x, out int y)
        {
            x = 0;
            y = 0;

            if (item == null || item.ScreenCoordinate == null)
                return false;

            int baseX, baseY;
            GetItemClickBase(item, IsNoSpaceMaterialPickup(item), out baseX, out baseY);

            if(_urshiProbeAcd!=item.AcdId || _urshiProbeAnn!=item.AnnId || _urshiProbeWorld!=item.WorldId
                || Math.Abs((long)baseX-_urshiProbeBaseX)>4 || Math.Abs((long)baseY-_urshiProbeBaseY)>4)
            { _urshiProbeNextPhase=0;_urshiProbeAcd=item.AcdId;_urshiProbeAnn=item.AnnId;_urshiProbeWorld=item.WorldId; }
            _urshiProbeBaseX=baseX;_urshiProbeBaseY=baseY;
            int startPhase=_urshiProbeNextPhase;
            float scale = UiScale();
            int stepSmall = Math.Max(4, (int)Math.Round(6f * scale));
            int stepMed = Math.Max(8, (int)Math.Round(12f * scale));
            int stepWide = Math.Max(12, (int)Math.Round(18f * scale));
            bool tallStack = stackedLoot && !IsNoSpaceMaterialPickup(item)
                && item.CentralXyDistanceToMe <= _normalPickupRangeYards;
            int rowStep = Math.Max(8, (int)Math.Round(18f * scale));

            for (int probe = 0; probe < 14; probe++)
            {
                int phase = (startPhase + probe) % 14;
                if(phase<3)
                {
                    GetItemRecoveryProbePoint(item,phase,out x,out y);
                    bool duplicate=false;
                    for(int prior=0;prior<phase;prior++) {int px,py;GetItemRecoveryProbePoint(item,prior,out px,out py);if(px==x && py==y){duplicate=true;break;}}
                    if(!duplicate && IsSafeSyntheticWorldClick(x,y)){_urshiProbeNextPhase=(phase+1)%14;return true;}
                    continue;
                }
                int chosenPhase=phase;
                phase-=2; // Keep the existing finite offset/stack probes after native projections.
                int candidateX = baseX;
                int candidateY = baseY;

                if (tallStack)
                {
                    // Probe displaced rows, then peel the stack using native item confirmation.
                    switch (phase)
                    {
                        case 0: break;
                        case 1: candidateY -= rowStep; break;
                        case 2: candidateY += rowStep; break;
                        case 3: candidateY -= rowStep*2; break;
                        case 4: candidateY += rowStep*2; break;
                        case 5: candidateY -= rowStep*3; break;
                        case 6: candidateY += rowStep*3; break;
                        case 7: candidateX -= stepWide; candidateY -= rowStep; break;
                        case 8: candidateX += stepWide; candidateY -= rowStep; break;
                        case 9: candidateX -= stepWide; candidateY -= rowStep*2; break;
                        case 10: candidateX += stepWide; candidateY -= rowStep*2; break;
                        default: candidateY -= rowStep*4; break;
                    }
                }
                else
                switch (phase)
                {
                    case 0: break;
                    case 1: candidateY = baseY - stepSmall; break;
                    case 2: candidateY = baseY + stepSmall; break;
                    case 3: candidateX = baseX - stepSmall; break;
                    case 4: candidateX = baseX + stepSmall; break;
                    case 5: candidateX = baseX - stepMed; candidateY = baseY - stepSmall; break;
                    case 6: candidateX = baseX + stepMed; candidateY = baseY - stepSmall; break;
                    case 7: candidateX = baseX - stepMed; candidateY = baseY + stepSmall; break;
                    case 8: candidateX = baseX + stepMed; candidateY = baseY + stepSmall; break;
                    case 9: candidateY = baseY - stepMed; break;
                    case 10: candidateX = baseX - stepWide; break;
                    default: candidateX = baseX + stepWide; break;
                }

                if (!IsSafeSyntheticWorldClick(candidateX, candidateY))
                    continue;

                x = candidateX;
                y = candidateY;
                _urshiProbeNextPhase=(chosenPhase+1)%14;
                return true;
            }

            return false;
        }

        private IActor GetSelectedActorSafe()
        {
            try
            {
                return Hud != null && Hud.Game != null ? Hud.Game.SelectedActor : null;
            }
            catch { return null; }
        }

        private bool IsExactItemSelected(IItem item)
        {
            if (item == null) return false;
            try
            {
                IActor selectedActor = GetSelectedActorSafe();
                if (selectedActor != null)
                    return selectedActor.GizmoType == GizmoType.Item &&
                        selectedActor.AnnId == item.AnnId;

                return item.IsSelected;
            }
            catch { return false; }
        }

        private bool IsUrshiSelected(IActor urshi, IActor selectedActor)
        {
            try
            {
                if (urshi != null && urshi.IsSelected)
                    return true;
            }
            catch { }

            try
            {
                return IsUrshiActor(selectedActor);
            }
            catch { return false; }
        }

        private static bool IsSelectedActorItem(IActor selectedActor)
        {
            try
            {
                return selectedActor != null && selectedActor.GizmoType == GizmoType.Item;
            }
            catch { return false; }
        }


        // Windows INPUT is 28 bytes on x86, 40 on x64. MOUSEINPUT is its largest
        // union member; this mouse-only definition preserves both native layouts.
        [StructLayout(LayoutKind.Sequential)]
        private struct PickupMouseInput
        {
            public int X, Y;
            public uint Data, Flags, Time;
            public IntPtr ExtraInfo;
        }
        [StructLayout(LayoutKind.Explicit)]
        private struct PickupInputUnion { [FieldOffset(0)] public PickupMouseInput Mouse; [FieldOffset(0)] public LootNavigationKeyboard Keyboard; }
        [StructLayout(LayoutKind.Sequential)]
        private struct PickupInput { public uint Type; public PickupInputUnion Union; }
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, PickupInput[] inputs, int size);
        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
        private readonly PickupInput[] _pickupInputBatch = new PickupInput[3];
        private static readonly int PickupInputSize = Marshal.SizeOf(typeof(PickupInput));

        private bool TryEmitPickupClick(IItem item, NativePoint point, string purpose = "pickup")
        {
            if(IsBloodShard(item)) return false;
            if (item == null || Hud == null || Hud.Game == null || Hud.Game.Me == null || Hud.Window == null
                || !Hud.Window.IsForeground || Hud.Game.IsLoading || Hud.Game.IsPaused || IsBlockingLootUiOpen()
                || !IsSafeSyntheticWorldClick(point.X, point.Y) || item.Location != ItemLocation.Floor
                || item.WorldId != Hud.Game.Me.WorldId || WantedPriority(item) < 0 || !CanFit(item, SafeFreeSlots()))
            {
                return false;
            }
            int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
            int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
            if (width <= 0 || height <= 0 || point.X < left || point.Y < top
                || (long)point.X >= (long)left + width || (long)point.Y >= (long)top + height)
            {
                return false;
            }
            // Map pixel centers into the absolute [0,65535] virtual desktop.
            int ax = Math.Min(65535, Math.Max(0, (int)(((double)point.X - left + 0.5d) * 65536d / width)));
            int ay = Math.Min(65535, Math.Max(0, (int)(((double)point.Y - top + 0.5d) * 65536d / height)));
            _pickupInputBatch[0] = new PickupInput {
                Type = 0, Union = new PickupInputUnion { Mouse = new PickupMouseInput { X = ax, Y = ay, Flags = 0xC001u } }
            }; // MOVE | ABSOLUTE | VIRTUALDESK
            _pickupInputBatch[1] = new PickupInput {
                Type = 0, Union = new PickupInputUnion { Mouse = new PickupMouseInput { Flags = 0x0002u } }
            };
            _pickupInputBatch[2] = new PickupInput {
                Type = 0, Union = new PickupInputUnion { Mouse = new PickupMouseInput { Flags = 0x0004u } }
            };
            uint sent = SendInput(3u, _pickupInputBatch, PickupInputSize);
            // The first packet owns the cursor even if the remaining click packets fail.
            if (sent > 0u)
            {
                _lastIssuedPickupCursorPoint = point;
                _hasIssuedPickupCursorPoint = true;
            }
            // Never leave synthetic LMB held if movement/down were inserted without up.
            if (sent == 2u) MouseLeftUp();
            return sent == 3u;
        }

        private void GuardPickupCursorRestore(NativePoint issuedPoint, uint world)
        {
            // The click has already been sent. An old restore must not rewind
            // steering resumed after the short snap/click operation.
            _pendingCursorRestoreNeedsOwnership = true;
            _pendingCursorOwnedPoint = issuedPoint;
            _pendingCursorHasOwnedPoint = true;
            _pendingCursorRecoveryWorld = world;
            _pendingCursorRecoveryArea = Hud.Game.Me.SnoArea != null ? Hud.Game.Me.SnoArea.Sno : 0;
            _pendingCursorRecoveryOffsetX = Hud.Window.Offset.X;
            _pendingCursorRecoveryOffsetY = Hud.Window.Offset.Y;
            _pendingCursorRecoveryWidth = Hud.Window.Size.Width;
            _pendingCursorRecoveryHeight = Hud.Window.Size.Height;
        }

        private static void MouseLeftClick()
        {
            mouse_event(6U, 0, 0, 0U, IntPtr.Zero);
        }

        private static void MouseLeftDown()
        {
            mouse_event(2U, 0, 0, 0U, IntPtr.Zero);
        }

        private static void MouseLeftUp()
        {
            mouse_event(4U, 0, 0, 0U, IntPtr.Zero);
        }


        private static void SendSpace()
        {
            keybd_event(0x20, 0, 0, UIntPtr.Zero);
            keybd_event(0x20, 0, 2, UIntPtr.Zero);
        }

        private struct NativePoint { public int X; public int Y; }
        private struct DropSuppress
        {
            public readonly long Until;
            public readonly long VisibleCheckAfter;
            public DropSuppress(long until, long visibleCheckAfter) { Until = until; VisibleCheckAfter = visibleCheckAfter; }
        }
        private sealed class LootCandidate
        {
            public readonly IItem Item;
            public readonly int Priority;
            public readonly bool UrshiRisk;
            public LootCandidate(IItem item, int priority, bool urshiRisk) { Item = item; Priority = priority; UrshiRisk = urshiRisk; }
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
