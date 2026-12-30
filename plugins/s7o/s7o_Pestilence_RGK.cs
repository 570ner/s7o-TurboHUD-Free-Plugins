using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    // Pestilence RGK targeting, Siphon support, and circle mobility assistance.
    public class s7o_Pestilence_RGK : BasePlugin, IAfterCollectHandler, INewAreaHandler, IInGameWorldPainter
    {
        private const uint PestilenceSetSno = 740282;
        private const int RequiredSetPieces = 6;

        #region Settings

        public int NormalStackTarget { get; private set; }
        public int PowerStackTarget { get; private set; }

        public bool AutoSnapEnabled = true;
        public bool AutoSiphonEnabled = true;
        public bool FuneraryPickWeaving = true;
        public bool SaveLandOfTheDeadAfter90Percent = true; // Save Land of the Dead after 90% Rift Progression
        public bool LateRefreshAssist = true;
        public bool PrioritizeDebuffedElites = true;
        public bool RemoteNecromancerTargetAssist = true;
        public bool ShowRemoteSiphonPrimaryTargetRing = false;
        // Legacy configuration compatibility; targeting now has one unified mode.
        public bool AggressiveScanMode { get { return false; } set { } }
        public bool IncludeTrashTargets = true;
        public bool RestoreCursorOnReleaseOrMove = true;
        public int PestilenceRangeYards = 70;
        public bool DirectionalEliteSwitch = true; // Physical Lance only. Set false for ordinary cursor override.
        public bool ShowCurrentTargetCircle = true;
        public bool JuggerHotkeyEnabled = true;
        public ushort JuggerHotkeyVirtualKey = 0x11; // Ctrl
        public bool RgAutoSnapSiphonAssist = false;
        public bool ShowTargetLineReticle = true;
        public bool ZeiCircleEnabled = false;
        public int ZeiCircleColorIndex = 5;
        public int ZeiCircleTone = 2;
        public float ZeiCircleThickness = 2.4f;
        public bool OculusTeleportAssistEnabled = true;
        public bool TriuneDamageTeleportFallbackEnabled = true;
        public bool TriuneCooldownTeleportFallbackEnabled = true;
        public ushort OculusTeleportVirtualKey = 0x20; // Space
        // Legacy customization fields retained for source compatibility. Circle combat
        // distance now uses one 60-yard limit, independent of direction/scan range.
        public float MobilityEliteSideLimitYards = 60.0f;
        public float MobilityEliteVerticalLimitYards = 50.0f;
        public float MobilityEliteDiagonalLimitYards = 70.0f;

        private s7o_AutoSkill _movementSettings;
        private ushort? _standOverride;
        public ushort ForceStandstillVirtualKey {
            get { return _standOverride ?? (_movementSettings==null?(ushort)0:_movementSettings.GetForceStandstillVirtualKey()); }
            set { _standOverride=value; }
        }
        public ushort Skill1VirtualKey = 0x31;          // 1
        public ushort Skill2VirtualKey = 0x32;          // 2
        public ushort Skill3VirtualKey = 0x33;          // 3
        public ushort Skill4VirtualKey = 0x34;          // 4

        private const int BuildPulseMs = 100;
        private const int LotdBuildPulseMs = 70;
        private const int MaintainPulseMs = 400;
        // Start-to-start only. Releasing an owned input never waits for this interval.
        private const int FailedSendRetryMs = 500;
        private const int StalledChannelMinHoldMs = 500;
        private const int ChannelPriorityTicks = 9;
        private const int BuildChannelNoProgressTimeoutMs = 900;
        private const int BuildChannelRetryWallTimeMs = 250;
        private const int OpeningPulseMinDownWallTimeMs = 60;
        private const int RefreshPulseMinDownWallTimeMs = 90;
        private const int OneShotAckTimeoutMs = 350;
        private const int LateRefreshWindowMsDefault = 1000;
        private const int BossLateRefreshPulseMs = 800;
        private const int ProactiveRefreshWindowMs = 1200;
        private const int RicochetLateRefreshWindowMs = 1100;
        private const int RicochetProactiveRefreshWindowMs = 1500;
        private const int RicochetLateRefreshDownTicks = 6;
        private const int RicochetFirstEngageSiphonDelayTicks = 0;
        private const int PowerShiftBuffIconIndex = 10;
        private const int FirstEngageSiphonDelayTicks = 2;
        private const int LateRefreshIntentExpireTicks = 30;
        private const int LateRefreshIntentRetryTicks = 4;
        private const int LateRefreshIntentMaxAttempts = 4;
        private const float LateRefreshIntentRefreshGainSeconds = 0.35f;
        private const int LateRefreshDownTicks = 4;
        private const int LotdPulseDownTicks = 6;
        private const int BossPulseDownTicks = 6;
        private const int CorpseScanIntervalTicks = 10;
        private const int SiphonAssistPauseTicks = 10;
        private const int OpeningSiphonPulseMs = 70;
        private const int OpeningSiphonDownTicks = 1;
        private const int OpeningSiphonRetryWindowTicks = 8;
        private const int OpeningSiphonTapIntentFenceTicks = 12;
        private const int VerifiedHoverHoldTicks = 12;
        private const int VerifiedHoverRetryIntervalTicks = 2;
        private const int VerifiedHoverMaxRetries = 3;
        private const int RecentLeaderPriorityLatchTicks = 6;
        private const int LeaderReacquireWindowTicks = 30;
        private const int CursorRestoreShortEngageTicks = 120; // HUD_MENU AutoSnap restore window (~2s at 60 tps)
        private const float CursorRestoreMinMovePxSq = 16f;
        private const float PestilenceTargetRangeLeewayYards = 2.0f;
        private const float CorpseScanRangeYards = 120f;
        private const float JuggerLockCircleYards = 10f;
        private const float EliteLockCircleYards = 7f;
        private const int JuggerLockDashCount = 28;
        private const int EliteLockDashCount = 24;
        private const float JuggerLockDashFill = 0.46f;
        private const float EliteLockDashFill = 0.42f;
        private const double JuggerLockRotationSeconds = 6.5d;
        private const double EliteLockRotationSeconds = 4.75d;
        private const int NoTargetAnchorPulseMs = 100;
        private const int NoTargetAnchorDownTicks = 2;
        private const int NoTargetAnchorPulsesPerBurst = 3;
        private const int NoTargetAnchorMaxPulses = 6;
        private const int NoTargetAnchorBurstPauseMs = 500;
        private const float PestilenceEdgePenaltyStart = 15.8f;
        private const float PestilenceEdgePenaltyMax = 0.85f;
        private const float TrashPenaltyStart = 15.0f;
        private const float TrashEdgePenaltyMax = 2.35f;
        private const float EliteHealthPriorityWeight = 12.0f;
        private const float EliteDebuffPriorityBonus = 5.5f;
        private const float EliteMultiTargetMaxSiphonPriorityBonus = 11.0f;
        private const float EliteDebuffedFinishPriorityBonusMax = 5.0f;
        private const float ElitePackDensityRangeYards = 22.0f;
        private const float ElitePackDensityPriorityEach = 1.0f;
        private const float ElitePackDensityPriorityMax = 5.0f;
        private const float EliteNearDistanceWeight = 0.28f;
        private const float EliteFarDistanceWeight = 0.14f;
        private const float LockedEliteStickinessBonus = 6.0f;
        private const float EngagementFocusBaseBonus = 8.0f;
        private const float EngagementFocusDurationBonusMax = 5.0f;
        private const int EngagementFocusDurationRampTicks = 360;
        private const int EngagementFocusLingerTicks = 120;
        private const int RemoteSiphonTargetConfirmSamples = 2;
        private const int RemoteSiphonTargetLingerTicks = 18;
        private const int DeadTargetHandoffTicks = 1;
        private const float SiphonAnchorTrashPenalty = 8.0f;
        private const float EliteLastBluePackFinishBonus = 7.0f;
        private const float EliteLowHpYellowFinishBonus = 4.0f;
        private const float EliteSwitchForceMargin = 6.0f;
        private const int ForcedRetargetTicks = 10;
        private const float BaselineRadiusBottom = 3.15f;
        private const float BaselineHitboxYards = 0.9f;
        private const float HitboxBonusCap = 2.0f;
        private const float BaseHeadPx = 65f;
        private const float BaseChestPx = 35f;
        private const float BaseAbdomenPx = 18f;
        private const float BaseShoulderXPx = 25f;
        private const double PriorityTrashMinRiftProgression = 0.70d;
        private const double PriorityTrashMinProgressionGap = 0.30d;
        private const float PriorityTrashMaxDistanceYards = 50.0f;
        private const int TrashAcquireFailTicks = 30;
        private const int TrashAcquireSkipTicks = 60;
        private const double BigTrashMinRiftProgression = PriorityTrashMinRiftProgression; // compatibility for existing occlusion/probe code

        private const int AdaptiveBinCount = 8;
        private const int AdaptiveCandidateCapacity = 128;
        private const float UpperProbeBodyRatio = -0.32f;
        private const float UpperProbeSideRatio = 0.85f;
        private static readonly float[] BodyProbeLevels = { 0.16f, -0.56f, 0.64f, -0.08f, 0.88f, -0.80f, 0.40f, -0.32f };
        private const int MinTicksBetweenMouseMoves = 1;
        private int _hoverGraceAim = -1;
        private static readonly int[] SweepHeightOrder = { 5,1,7,3,0,6,2,4 };
        private const int PendingPulseHoverTicks = 36;
        private const float CursorNoOpTolerancePxSq = 2.25f;
        private const float AdjacentEliteHoverMaxScreenPxSq = 36100f;
        private const float AdjacentEliteHoverMaxWorldYards = 22.0f;
        private const int StableLockTicks = 36;
        private const int SoftLockTicks = 12;
        private const int ReacquireWindowTicks = 16;
        private const int AlternateScanWindowTicks = 18;
        private const float TeleportThresholdSq = 100f;
        private const int PostTeleportForceSnapTicks = 15;
        private const int PostTeleportSelectionSettleTicks = 2;
        private const int PostTeleportSelectionInvalidateTicks = 90;
        private const float SiphonEdgeFallbackMarginPx = 48.0f;
        private const float MobilityCircleRadiusYards = 10.0f;
        private const float MobilityCircleInsideToleranceYards = 2.0f;
        private const float MobilityCircleSameRecastOffsetYards = 4.0f;
        private const float MobilityCircleLifetimeSeconds = 7.0f;
        private const float MobilityCircleDurationEpsilonSeconds = 0.25f;
        private const float MobilityCircleExpiringSeconds = 1.25f;
        private const float MobilityZeiOptimalDistanceYards = 50.0f;
        private const float MobilityTargetHardLimitYards = 60.0f;
        private const float CircleTeleportArrivalDistanceSq = 9.0f;
        private const int CircleTeleportAimSettleTicks = 2;
        private const int CircleTeleportCastHoldTicks = 3;
        private const int CircleTeleportPostCastMinTicks = 2;
        private const int CircleTeleportMaxCastRetries = 1;
        private const int CircleTeleportPostCastTimeoutTicks = 12;
        private const int CircleTeleportReacquireTicks = 36;
        private const int CircleReengageSnapshotTicks = 120;
        private const float CircleReengageManualOverrideThresholdSq = 900f;
        private const uint TriuneProxySno = 488071u;
        private const float MorluRecoveryHealthThreshold = 0.12f;
        private const float MorluRecoveryPriorityBonus = 10.0f;
        private const int ManualTargetLingerTicks = 180;
        private const int MovementDisengageTicks = 8;
        private const int MovementDisengageAfterCursorOverrideTicks = 4;
        private const int ManualCursorOverridePauseTicks = 18;
        private const int LockedHoverManualOverridePauseTicks = 6;
        private const int UiClickGuardRetryTicks = 6;
        private const float HudMenuButtonReferenceWidth = 1920f;
        private const float HudMenuButtonReferenceHeight = 1080f;
        private const float HudMenuButtonDefaultX = 1452f;
        private const float HudMenuButtonDefaultY = 1018f;
        private const float HudMenuButtonDefaultSize = 60f;
        private const float HudMenuButtonGuardPadPx = 8f;
        private const float AutoLootButtonDefaultX = 450f;
        private const float AutoLootButtonDefaultY = 1027f;
        private const float AutoLootButtonDefaultSize = 17f;
        private const float AutoLootButtonGuardPadPx = 14f;
        private const float SiphonUiGuardReferenceWidth = 1920f;
        private const float SiphonUiGuardReferenceHeight = 1080f;

        // Conservative click guard for the bottom skillbar / skill tooltip region.
        // Autosnap hover and cursor restoration may cross this area because they do not
        // send a new click; Siphon pulse placement remains blocked here.
        private const float SkillbarClickGuardLeft = 610f;
        private const float SkillbarClickGuardRight = 1325f;
        private const float SkillbarClickGuardTop = 875f;
        private const float SkillbarClickGuardBottom = 1080f;
        private const float SiphonBottomRightGuardLeft = 1768f;
        private const float SiphonBottomRightGuardRight = 1918f;
        private const float SiphonBottomRightGuardTop = 950f;
        private const float SiphonBottomRightGuardBottom = 1080f;


        private const float SiphonBottomLeftGuardRight = 92f;
        private const float SiphonBottomLeftGuardTop = 980f;

        private const float SiphonChatWatchRight = 620f;
        private const float SiphonChatWatchTop = 690f;

        private const float SiphonTopRightPanelGuardLeft = 1840f;
        private const float SiphonTopRightPanelGuardRight = 1912f;
        private const float SiphonTopRightPanelGuardTop = 338f;
        private const float SiphonTopRightPanelGuardBottom = 410f;

        private const float SiphonTopRightIconGuardLeft = 1628f;
        private const float SiphonTopRightIconGuardRight = 1712f;
        private const float SiphonTopRightIconGuardTop = 10f;
        private const float SiphonTopRightIconGuardBottom = 64f;

        private const float SiphonParagonPlusGuardLeft = 895f;
        private const float SiphonParagonPlusGuardRight = 1005f;
        private const float SiphonParagonPlusGuardTop = 850f;
        private const float SiphonParagonPlusGuardBottom = 970f;

        private const float SiphonSocialFlyoutGuardLeft = 1768f;
        private const float SiphonSocialFlyoutGuardRight = 1918f;
        private const float SiphonSocialFlyoutGuardTop = 950f;
        private const float SiphonSocialFlyoutGuardBottom = 1080f;

        private const float SiphonTopLeftPortraitGuardWidth = 245f;
        private const float SiphonTopLeftPortraitGuardHeight = 155f;
        private const int OwnedUiClickCloseWindowTicks = 30;
        private const int OwnedUiClickCloseRetryTicks = 8;
        private const ushort EscapeVirtualKey = 0x1B;
        private const int PostEliteClearPauseMs = 100;
        private const float PlayerMoveIntentThresholdSq = 0.030f;
        private const float UserCursorOverrideThresholdSq = 900f;
        private const int UserCursorOverrideMinTicks = 1;
        private const int UserCursorOverrideMaxTicks = 45;
        private const int BadHoverInvalidateTicks = 2;
        private const int LeaderBadHoverInvalidateTicks = 6;
        private const int HoverTruthRecentTicks = 90;
        private const int LearnedHoverProfileCapacity = 96;
        private const int RecentProbePointCapacity = 48;
        private const int RecentProbePointAvoidTicks = 18;
        private const float RecentProbePointAvoidPxSq = 16f;
        private const int SolverProfileRefreshTicks = 3;
        private const uint PowerPylonBuffSno = 262935u; // Generic_PagesBuffDamage

        // Reflection fallback for pack and affix data not consistently exposed by FreeHUD.
        private static readonly string[] PackPropNames = { "MonsterPack", "Pack", "RiftMonsterPack", "ElitePack", "MonsterPackInfo" };
        private static readonly string[] PackIdPropNames = { "Id", "PackId", "MonsterPackId", "RiftMonsterPackId", "ElitePackId" };
        private static readonly string[] AffixPropNames = { "AffixSnoList", "Affixes", "AffixList" };
        private static readonly Dictionary<Type, PropertyInfo> PackPropCache = new Dictionary<Type, PropertyInfo>(8);
        private static readonly Dictionary<Type, PropertyInfo> PackIdPropCache = new Dictionary<Type, PropertyInfo>(8);
        private static readonly Dictionary<Type, PropertyInfo> AffixListPropCache = new Dictionary<Type, PropertyInfo>(16);
        private static readonly uint[] IdentityAttributeModifiers = { 0u, 0xFFFFFu, 0xFFFFFFFFu, 2147483647u };

        #endregion

        #region Runtime State

        private uint _snoCorpseLance;
        private uint _snoSiphonBlood;
        private uint _snoLandOfTheDead;
        private uint _snoBloodRush;

        private ActionKey _lanceKey = ActionKey.Unknown;
        private ActionKey _siphonKey = ActionKey.Unknown;
        private ActionKey _bloodRushKey = ActionKey.Unknown;
        private bool _lanceKeyKnown;
        private bool _siphonKeyKnown;
        private bool _bloodRushKeyKnown;
        private bool _corpseLanceRuneKnown;
        private byte _corpseLanceRune;
        private bool _corpseLanceRicochet;
        private string _corpseLanceRuneNameEnglish;

        private bool _pulseActive;
        private bool _rushInFlight;
        private int _landingUntil;
        private bool _siphonPulseOwned;
        private bool _standstillOwned;
        private ushort _ownedSiphonVk, _ownedStandstillVk;
        private ActionKey _ownedSiphonAction;
        private uint _channelTarget;
        private bool _coreChannel;
        private int _coreProbeStep;
        private uint _rescueFocus, _rescueManualAtStart, _pulseAnchor;

        private uint _probeBody;
        private int _probeSince, _probeYieldUntil;
        private long _weaveLanceStart;
        private bool _weaving;
        private int _channelPriorityTick, _channelReleaseTick;
        private float _channelCursorX, _channelCursorY;
        private long _channelLastGain, _failedSendRetryAt;
        private float _channelSeconds;
        private int _pulseDownUntilTick;
        private int _nextPulseTick;
        private long _pulseStartedWallTimestamp;
        private long _buildRetryNotBeforeWallTimestamp;
        private int _pulseMinimumDownWallTimeMs;
        private long _pulseAckDeadlineWallTimestamp;
        private int _pulseAckStartStacks;
        private float _pulseAckStartTimeLeft;
        private int _buildChannelBestStacks;
        private bool _lateRefreshPulseConsumed;
        private int _siphonAssistUntilTick;

        private uint _lockedTargetAcdId;
        private int _lockedTargetKeepUntilTick;
        private const int LockedTargetKeepTicks = 600; // ~10s at 60 tps; mirrors LM leader lock persistence.
        private uint _returnToRareAcdId;
        private uint _skipAcdId;
        private int _skipUntilTick;
        private uint _trashAcquireAcdId;
        private int _trashAcquireStartTick;
        private uint _snapPhaseAcdId;
        private int _snapPhase;
        private int _probeSweepPass;
        private float _probeSweepSide = -1f;
        private float _probeSweepVertical = -1f;
        private bool _probeSweepExpanded;
        private bool _probeSweepUpperFirst;
        private uint _probeHistoryAcdId;
        private float _probeOriginX, _probeOriginY, _probeBodyDx, _probeBodyDy, _probeRadiusX;
        private float _solverCoreRisk, _solverUpperLeftRisk, _solverUpperRightRisk;
        private int _lastTrackedHoverTick;
        private int _lastMouseMoveTick;
        private bool _cursorOwned;
        private bool _cursorWasMovedByPlugin;
        private bool _haveSavedCursor;
        private bool _cursorRestoreSuppressedForEngagement;
        private float _savedCursorX;
        private float _savedCursorY;
        private int _engageStartTick;
        private uint _cursorRestoreSegmentTargetAcdId;
        private bool _cursorRestoreSegmentLongHoldEligible;
        private bool _forceCursorRestoreOnRelease;
        private uint _lastHoverAcdId;
        private int _lastHoverTick;
        private float _lastHoverDx;
        private float _lastHoverDy;

        private readonly float[] _rankedProbeDx = new float[AdaptiveCandidateCapacity];
        private readonly float[] _rankedProbeDy = new float[AdaptiveCandidateCapacity];
        private readonly int[] _rankedProbeBin = new int[AdaptiveCandidateCapacity];
        private readonly int[] _rankedProbeZone = new int[AdaptiveCandidateCapacity];
        private readonly Dictionary<uint, LearnedHoverProfile> _learnedHoverProfiles = new Dictionary<uint, LearnedHoverProfile>(LearnedHoverProfileCapacity);
        private readonly float[] _recentProbeBodyRatio = new float[RecentProbePointCapacity];
        private readonly float[] _recentProbeSideRatio = new float[RecentProbePointCapacity];
        private readonly int[] _recentProbePointTick = new int[RecentProbePointCapacity];
        private int _recentProbePointNext;
        private int _rankedProbeCount;
        private uint _lastSnapAttemptAcd;
        private int _lastSnapAttemptBin = -1;
        private int _lastSnapAttemptZone = -1;
        private int _lastSnapAttemptTick;
        private uint _stableLockAcdId;
        private float _stableLockDx;
        private float _stableLockDy;
        private int _stableLockUntilTick;
        private uint _softLockAcdId;
        private float _softLockDx;
        private float _softLockDy;
        private int _softLockUntilTick;
        private uint _cachedHoverAcdId;
        private float _cachedHoverDx;
        private float _cachedHoverDy;
        private float _cachedHoverBodyRatio;
        private float _cachedHoverSideRatio;
        private bool _cachedHoverHasBodyPoint;
        private int _cachedHoverUntilTick;
        private int _cachedHoverTryUntilTick;
        private uint _reacquireAcdId;
        private int _reacquireUntilTick;
        private uint _alternateScanAcdId;
        private int _alternateScanUntilTick;
        private uint _pendingPulseHoverAcdId;
        private float _pendingPulseHoverDx;
        private float _pendingPulseHoverDy;
        private int _pendingPulseHoverUntilTick;
        private uint _verifiedHoverAcdId;
        private float _verifiedHoverScreenX;
        private float _verifiedHoverScreenY;
        private float _verifiedHoverTargetScreenX;
        private float _verifiedHoverTargetScreenY;
        private bool _verifiedHoverHasTargetAnchor;
        private float _verifiedHoverBodyRatio;
        private float _verifiedHoverSideRatio;
        private bool _verifiedHoverHasBodyPoint;
        private int _verifiedHoverUntilTick;
        private int _verifiedHoverLastTryTick;
        private int _verifiedHoverRetryCount;
        private int _lastPassiveHoverCaptureTick;
        private uint _lastPassiveHoverCaptureAcdId;
        private uint _recentPriorityLeaderAcdId;
        private int _recentPriorityLeaderUntilTick;
        private uint _engagementFocusAcdId;
        private int _engagementFocusStartTick;
        private int _engagementFocusUntilTick;
        private uint _remoteSiphonCandidateAcdId;
        private int _remoteSiphonCandidateSamples;
        private uint _remoteSiphonTargetAcdId;
        private int _remoteSiphonTargetUntilTick;
        private int _siphonAffectedTargetCount;
        private int _deadTargetHandoffUntilTick;

        private uint _solverProfileAcd;
        private int _solverProfileTick;
        private float _solverOccLeft, _solverOccRight, _solverOccUp, _solverOccDown;
        private float _solverBigLeft, _solverBigRight, _solverBigUp, _solverBigDown;
        private float _solverBlockerCx, _solverBlockerCy;
        private float _solverBlockerWeightTotal;
        private int _solverBlockerCount;

        private float _lastMeX;
        private float _lastMeY;
        private bool _haveLastMePos;
        private int _teleportDetectedTick;
        private uint _postTeleportReacquireAcdId;
        private int _postTeleportReacquireUntilTick;
        private int _postTeleportReacquireMoveTick;
        private bool _oculusTeleportHotkeyWasDown;
        private bool _postBossRewardSpaceHandoffActive;
        private CircleTeleportStage _circleTeleportStage;
        private int _circleTeleportRequestUntilTick;
        private IWorldCoordinate _circleTeleportDestination;
        private int _circleTeleportStartCharges, _circleTeleportStartCooldownTick;
        private bool _circleTeleportCastAccepted, _circleTeleportStartWasTransform;
        private bool _circleTeleportLastAccepted;
        private int _circleTeleportAimReadyTick;
        private int _circleTeleportCastTick;
        private int _circleTeleportKeyUpTick;
        private int _circleTeleportTimeoutTick;
        private bool _circleTeleportBloodRushKeyOwned;
        private bool _circleTeleportTransformObserved;
        private int _circleTeleportRetryCount;
        private uint _circleTeleportTargetAcdId;
        private float _circleTeleportCursorX;
        private float _circleTeleportCursorY;
        private float _circleTeleportStartX;
        private float _circleTeleportStartY;
        private bool _circleTeleportSameCircleRecast;
        private uint _sacrificeGuardian;
        private uint _circleReengageAcdId;
        private float _circleReengageDx;
        private float _circleReengageDy;
        private float _circleReengageBodyRatio;
        private float _circleReengageSideRatio;
        private bool _circleReengageHasBodyPoint;
        private int _circleReengageUntilTick;
        private int _circleReengageReleaseTick;
        private float _circleReengageReleaseCursorX;
        private float _circleReengageReleaseCursorY;
        private bool _circleReengageReleaseCursorCaptured;
        private bool _movementEscapeLatched;
        private bool _openingSiphonPending;
        private int _openingSiphonExpireTick;
        private bool _openingSiphonHandoffPending;
        private int _openingSiphonHandoffUntilTick;
        private bool _openingSiphonStartedWhileMoving;
        private int _lastMovementStopSiphonTick;
        private bool _siphonKeyWasDown;
        private bool _lanceWasDown;
        private bool _engageRefreshConsumed;
        private uint _lastSiphonTargetAcdId;
        private uint _manualJuggerLockAcdId;
        private uint _selectedJuggerId, _selectedJuggerWorld;
        private int _juggerSeenTick;
        private int _manualTargetUntilTick;
        private uint _badHoverAcdId;
        private int _badHoverCount;
        private int _badHoverLastTick;
        private uint _forcedSnapAcdId;
        private int _forcedSnapUntilTick;
        private int _movementDisengageUntilTick;
        private int _manualCursorOverrideUntilTick;
        private float _lastPluginCursorX;
        private float _lastPluginCursorY;
        private int _lastPluginCursorMoveTick;
        private int _lastLiveLeaderCount;
        private int _postEliteClearPauseUntilTick;
        private bool _juggerHotkeyWasDown, _returnWhenNear;
        private IBrush _juggerCircleBrush;
        private IBrush _juggerCircleOutlineBrush;
        private IBrush _eliteCircleBrush;
        private IBrush _eliteCircleOutlineBrush;
        private IBrush _targetLineOutlineBrush;
        private IBrush _targetLineBrush;
        private IBrush _targetReticleDotBrush;
        private IBrush _targetReticleOutlineBrush;
        private IBrush _zeiCircleBrush;
        private IBrush _zeiCircleOutlineBrush;
        private IBrush _remoteSiphonPrimaryBrush;
        private IBrush _remoteSiphonPrimaryOutlineBrush;
        private int _zeiCircleCachedColor = int.MinValue;
        private int _zeiCircleCachedTone = int.MinValue;
        private float _zeiCircleCachedThickness = -1f;
        private uint _targetSwitchRefreshAcdId;
        private bool _lateRefreshIntentActive;
        private bool _lateRefreshIntentFromEngage;
        private int _lateRefreshIntentReadyTick;
        private int _lateRefreshIntentExpireTick;
        private int _lateRefreshIntentAttempts;
        private int _lateRefreshIntentNextAttemptTick;
        private float _lateRefreshIntentStartTimeLeft;
        private int _noTargetAnchorPulses;
        private int _noTargetAnchorLastTick;
        private bool _lastPulseWasNoTargetAnchor;

        private int _lastCorpseScanTick;
        private bool _cachedCorpsesAvailable;
        private int _lastSeenGameTick;

        private IUiElement _chatEditLine;
        private IUiElement _conversationDialogMain;
        private int _lastOwnedMouseSiphonPulseTick;
        private int _lastOwnedChatRiskPulseTick;
        private int _lastOwnedUiCloseTick;
        private readonly List<IUiElement> _clickDangerUiElements = new List<IUiElement>();

        #endregion

        public s7o_Pestilence_RGK()
        {
            Enabled = false;
            Order = 65000;
            NormalStackTarget = 8;
            PowerStackTarget = 6;
        }

        public override void Load(IController hud)
        {
            base.Load(hud);

            try { _snoCorpseLance = hud.Sno.SnoPowers.Necromancer_CorpseLance.Sno; } catch { _snoCorpseLance = 461650u; }
            try { _snoSiphonBlood = hud.Sno.SnoPowers.Necromancer_SiphonBlood.Sno; } catch { _snoSiphonBlood = 453563u; }
            try { _snoLandOfTheDead = hud.Sno.SnoPowers.Necromancer_LandOfTheDead.Sno; } catch { _snoLandOfTheDead = 465839u; }
            try { _snoBloodRush = hud.Sno.SnoPowers.Necromancer_BloodRush.Sno; } catch { _snoBloodRush = 454090u; }

            try { _chatEditLine = Hud.Render.GetUiElement("Root.NormalLayer.chatentry_dialog_backgroundScreen.chatentry_content.chat_editline"); } catch { }
            try { _conversationDialogMain = Hud.Render.RegisterUiElement("Root.NormalLayer.conversation_dialog_main", null, null); } catch { }
            RegisterClickDangerUiElements();
            try
            {
                _juggerCircleOutlineBrush = Hud.Render.CreateBrush(250, 0, 0, 0, 4.0f);
                _juggerCircleBrush = Hud.Render.CreateBrush(255, 255, 141, 0, 2.2f);
                _eliteCircleOutlineBrush = Hud.Render.CreateBrush(230, 0, 0, 0, 3.2f);
                _eliteCircleBrush = Hud.Render.CreateBrush(245, 0, 255, 90, 1.6f);
                _targetLineOutlineBrush = Hud.Render.CreateBrush(205, 0, 0, 0, 5.0f);
                _targetLineBrush = Hud.Render.CreateBrush(245, 40, 255, 80, 2.4f);
                _targetReticleDotBrush = Hud.Render.CreateBrush(248, 255, 45, 35, 5.0f);
                _targetReticleOutlineBrush = Hud.Render.CreateBrush(235, 40, 255, 80, 1.45f);
                _remoteSiphonPrimaryOutlineBrush = Hud.Render.CreateBrush(245, 0, 0, 0, 4.8f);
                _remoteSiphonPrimaryBrush = Hud.Render.CreateBrush(250, 255, 35, 35, 3.5f);
                RebuildZeiCircleBrushes();
            }
            catch { }
        }

        public void ConfigureZeiCircle(bool enabled, int colorIndex, int tone, float thickness)
        {
            ZeiCircleEnabled = enabled;
            ZeiCircleColorIndex = ClampInt(colorIndex, 0, 7);
            ZeiCircleTone = ClampInt(tone, 0, 10);
            ZeiCircleThickness = ClampFloat(thickness, 0.5f, 8.0f);
            RebuildZeiCircleBrushes();
        }

        private void RebuildZeiCircleBrushes()
        {
            if (Hud == null || Hud.Render == null)
                return;

            if (_zeiCircleBrush != null
                && _zeiCircleCachedColor == ZeiCircleColorIndex
                && _zeiCircleCachedTone == ZeiCircleTone
                && Math.Abs(_zeiCircleCachedThickness - ZeiCircleThickness) < 0.01f)
                return;

            Color c = GetTonedPaletteColor(ZeiCircleColorIndex, ZeiCircleTone);
            float line = ClampFloat(ZeiCircleThickness, 0.5f, 8.0f);
            _zeiCircleOutlineBrush = Hud.Render.CreateBrush(190, 0, 0, 0, line + 2.0f);
            _zeiCircleBrush = Hud.Render.CreateBrush(220, c.R, c.G, c.B, line);
            _zeiCircleCachedColor = ZeiCircleColorIndex;
            _zeiCircleCachedTone = ZeiCircleTone;
            _zeiCircleCachedThickness = ZeiCircleThickness;
        }

        private Color GetTonedPaletteColor(int colorIndex, int tone)
        {
            int[,] palette = new int[,]
            {
                { 220,  48,  42 },
                { 255, 142,  36 },
                { 255, 214,  42 },
                {  60, 220,  70 },
                {  50, 160, 255 },
                { 150,  85, 255 },
                { 235, 235, 235 },
                {  15,  18,  20 }
            };

            int idx = ClampInt(colorIndex, 0, 7);
            int t = ClampInt(tone, 0, 10);
            float factor = 0.45f + t * 0.11f;
            return Color.FromArgb(255,
                ClampByte((int)(palette[idx, 0] * factor)),
                ClampByte((int)(palette[idx, 1] * factor)),
                ClampByte((int)(palette[idx, 2] * factor)));
        }

        private byte ClampByte(int value)
        {
            if (value < 0) return 0;
            if (value > 255) return 255;
            return (byte)value;
        }

        private int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }


        public void Configure(int normalStacks, int powerStacks, bool autoSiphon, bool lateRefreshAssist, bool prioritizeDebuffedElites, bool aggressiveScanMode, bool includeTrashTargets, bool restoreCursorOnReleaseOrMove, int pestilenceRangeYards)
        {
            Configure(normalStacks, powerStacks, AutoSnapEnabled, autoSiphon, lateRefreshAssist, prioritizeDebuffedElites, aggressiveScanMode, includeTrashTargets, restoreCursorOnReleaseOrMove, pestilenceRangeYards, JuggerHotkeyEnabled, JuggerHotkeyVirtualKey, RgAutoSnapSiphonAssist);
        }

        public void Configure(int normalStacks, int powerStacks, bool autoSiphon, bool lateRefreshAssist, bool prioritizeDebuffedElites, bool aggressiveScanMode, bool includeTrashTargets, bool restoreCursorOnReleaseOrMove, int pestilenceRangeYards, bool juggerHotkeyEnabled, ushort juggerHotkeyVirtualKey, bool rgAutoSnapSiphonAssist)
        {
            Configure(normalStacks, powerStacks, AutoSnapEnabled, autoSiphon, lateRefreshAssist, prioritizeDebuffedElites, aggressiveScanMode, includeTrashTargets, restoreCursorOnReleaseOrMove, pestilenceRangeYards, juggerHotkeyEnabled, juggerHotkeyVirtualKey, rgAutoSnapSiphonAssist);
        }

        public void Configure(int normalStacks, int powerStacks, bool autoSnap, bool autoSiphon, bool lateRefreshAssist, bool prioritizeDebuffedElites, bool aggressiveScanMode, bool includeTrashTargets, bool restoreCursorOnReleaseOrMove, int pestilenceRangeYards, bool juggerHotkeyEnabled, ushort juggerHotkeyVirtualKey, bool rgAutoSnapSiphonAssist, bool ignoredLegacyOption)
        {
            Configure(normalStacks, powerStacks, autoSnap, autoSiphon, lateRefreshAssist, prioritizeDebuffedElites, aggressiveScanMode, includeTrashTargets, restoreCursorOnReleaseOrMove, pestilenceRangeYards, juggerHotkeyEnabled, juggerHotkeyVirtualKey, rgAutoSnapSiphonAssist);
        }

        public void Configure(int normalStacks, int powerStacks, bool autoSnap, bool autoSiphon, bool lateRefreshAssist, bool prioritizeDebuffedElites, bool aggressiveScanMode, bool includeTrashTargets, bool restoreCursorOnReleaseOrMove, int pestilenceRangeYards, bool juggerHotkeyEnabled, ushort juggerHotkeyVirtualKey, bool rgAutoSnapSiphonAssist, bool ignoredLegacyOption, int ignoredLegacyIntervalMs)
        {
            Configure(normalStacks, powerStacks, autoSnap, autoSiphon, lateRefreshAssist, prioritizeDebuffedElites, aggressiveScanMode, includeTrashTargets, restoreCursorOnReleaseOrMove, pestilenceRangeYards, juggerHotkeyEnabled, juggerHotkeyVirtualKey, rgAutoSnapSiphonAssist);
        }

        public void Configure(int normalStacks, int powerStacks, bool autoSnap, bool autoSiphon, bool lateRefreshAssist, bool prioritizeDebuffedElites, bool aggressiveScanMode, bool includeTrashTargets, bool restoreCursorOnReleaseOrMove, int pestilenceRangeYards, bool juggerHotkeyEnabled, ushort juggerHotkeyVirtualKey, bool rgAutoSnapSiphonAssist)
        {
            NormalStackTarget = ClampStackTarget(normalStacks);
            PowerStackTarget = ClampStackTarget(powerStacks);
            AutoSnapEnabled = autoSnap;
            AutoSiphonEnabled = autoSiphon;
            LateRefreshAssist = lateRefreshAssist;
            PrioritizeDebuffedElites = prioritizeDebuffedElites;
            IncludeTrashTargets = includeTrashTargets;
            RestoreCursorOnReleaseOrMove = restoreCursorOnReleaseOrMove;
            PestilenceRangeYards = ClampRange(pestilenceRangeYards);
            JuggerHotkeyEnabled = juggerHotkeyEnabled;
            ConfigureHotkeys(juggerHotkeyVirtualKey, OculusTeleportVirtualKey);
            RgAutoSnapSiphonAssist = rgAutoSnapSiphonAssist;
            if (!AutoSnapEnabled)
                ClearAutosnapLockState();
            if (!JuggerHotkeyEnabled || JuggerHotkeyVirtualKey == 0)
                ClearManualJuggerLock();
        }

        public void SetStackTargets(int normal, int power)
        {
            Configure(normal, power, AutoSnapEnabled, AutoSiphonEnabled, LateRefreshAssist, PrioritizeDebuffedElites, false, IncludeTrashTargets, RestoreCursorOnReleaseOrMove, PestilenceRangeYards, JuggerHotkeyEnabled, JuggerHotkeyVirtualKey, RgAutoSnapSiphonAssist);
        }

        public void ConfigureHotkeys(ushort juggerHotkeyVirtualKey, ushort oculusTeleportVirtualKey)
        {
            if (juggerHotkeyVirtualKey != 0 && juggerHotkeyVirtualKey == oculusTeleportVirtualKey)
            {
                if (oculusTeleportVirtualKey == 0x20)
                    juggerHotkeyVirtualKey = 0x11;
                else
                    oculusTeleportVirtualKey = 0x20;
            }

            bool juggerChanged = JuggerHotkeyVirtualKey != juggerHotkeyVirtualKey;
            bool oculusChanged = OculusTeleportVirtualKey != oculusTeleportVirtualKey;

            JuggerHotkeyVirtualKey = juggerHotkeyVirtualKey;
            OculusTeleportVirtualKey = oculusTeleportVirtualKey;

            if (juggerChanged || !JuggerHotkeyEnabled || JuggerHotkeyVirtualKey == 0)
            { SetTrashMode(false); ClearManualJuggerLock(); }

            if (oculusChanged || !OculusTeleportAssistEnabled || OculusTeleportVirtualKey == 0)
            {
                ClearCircleTeleportState();
                _oculusTeleportHotkeyWasDown = false;
                _postBossRewardSpaceHandoffActive = false;
            }
        }

        public void ForceStopForDisable()
        {
            try { RestoreLotdReservation(); }
            finally { _lotdReservationReleased=false; ResetRuntime(true); ClearPortalObservation(); }
        }

        public void OnNewArea(bool newGame, ISnoArea area)
        {
            if (!newGame) { try { ObservePortalArrival(area); } catch { } }
            if (newGame)
            {
                try { RestoreLotdReservation(); } catch { }
                _lotdReservationReleased=false;
                _lastPortalOrigin=_lastPortalOriginArea=0;
                ClearPortalObservation();
            }
            ResetRuntime(true);
            ClearManualJuggerLock();
        }

        public void AfterCollect()
        {
            if(_movementSettings==null)_movementSettings=Hud.GetPlugin<s7o_AutoSkill>();
            int tick = 0;
            bool spaceAttackTurn = false;
            IMonster lanceTarget = null;
            try
            {
                try { UpdateLotdReservation(); } catch { try { RestoreLotdReservation(); } catch { } }
                if (_portalClickActor!=0) { try { ObservePortalArrival(Hud.Game.Me?.SnoArea); } catch { } }
                if (!_pulseActive && (_siphonPulseOwned || _standstillOwned))
                {
                    ReleasePulseInput();
                    if (_siphonPulseOwned || _standstillOwned) return;
                }
                try { tick = Hud.Game.CurrentGameTick; } catch { }
                if (tick > 0)
                    TryCloseChatOpenedByOwnedPulse(tick);

                if (!CanRun())
                {
                    ResetRuntime(true);
                    return;
                }

                tick = Hud.Game.CurrentGameTick;
                if (DetectStaleSessionReset(tick))
                    return;

                if (!ResolveSkillKeys())
                {
                    ReleaseCursorOwnershipWithoutRestore();
                    ResetRuntime(true);
                    return;
                }

                if (_pulseActive && (!AutoSiphonEnabled && (_channelTarget != 0 || !LateRefreshAssist)
                    || _ownedSiphonAction != _siphonKey || VirtualKeyForAction(_siphonKey) != _ownedSiphonVk))
                {
                    StopPulseNow("settings");
                    return;
                }
                if (_anchorWorld!=Hud.Game.Me.WorldId)
            {
                _anchorWorld=Hud.Game.Me.WorldId;
                Array.Clear(_misses,0,_misses.Length);
                _manualGeometryTick=-1;
                ClearRemoteSiphonTarget();
                ClearManualJuggerLock();
            }
            ProcessJuggerHotkey(tick);
                CheckNightmare(tick);
                bool lanceHeld;
                _rushRefreshTurn = false;
                if (_selectedJuggerId != 0) UpdateJuggerRange(tick);
                if (DriveAssist(tick, out lanceHeld)) return;
                if (!lanceHeld) { _landingUntil = 0; _rushInFlight = false; }
                if (!SpaceCombatEnabled && ProcessCircleTeleportHotkey(tick, lanceHeld))
                {
                    if (!lanceHeld) { _landingUntil = 0; _rushInFlight = false; }
                    _lanceWasDown = lanceHeld;
                    return;
                }

                // Never press Siphon during Blood Rush. A position delta alone
                // (knockback, fear, walking) cannot arm the landing refresh.
                bool transforming = Hud.Game.Me.AnimationState == AcdAnimationState.Transform;
                if (transforming && IsRushAnimation(Hud.Game.Me.Animation))
                {
                    _lanceAimAcd = 0;
                    _rushInFlight = lanceHeld && AutoSiphonEnabled;
                    if (lanceHeld && AutoSiphonEnabled)
                    {
                        if (_castingLance && !ReleaseAssistInput()) return;
                        if (_pulseActive) StopPulseNow("blood_rush");
                        return;
                    }
                }
                else if (_rushInFlight && !transforming)
                {
                    _rushInFlight = false;
                    if (lanceHeld && AutoSiphonEnabled && !IsPlayerRunning())
                    {
                        _haveLastMePos = false;
                        if (_landingUntil == 0) ArmPostTeleportReacquire(tick);
                        _landingUntil = tick + 18;
                    }
                }

                spaceAttackTurn = _spaceActive && lanceHeld;


                // Keep the passive red remote-primary ring current even while the local
                // player is not engaging or has AutoSnap disabled. Active AutoSnap
                // refreshes the same state inside PickTarget without a duplicate scan.
                if (ShowRemoteSiphonPrimaryTargetRing && (!lanceHeld || !AutoSnapEnabled))
                    RefreshTargetCoordinationState(tick, CaptureAliveMonsters());

                // Release is the highest-priority edge. Do not run movement intent,
                // hover learning, target cleanup, or another autosnap pass before
                // returning the cursor and releasing owned input.
                if (!lanceHeld)
                {
                    if (!_openingOwned && _pulseActive && _pulseAckDeadlineWallTimestamp > 0)
                    {
                        TickPulseReleaseIfNeeded(tick);
                        if (_pulseActive)
                            return;
                    }

                    bool engagementActive = _lanceWasDown || _cursorOwned
                        || _pulseActive || _standstillOwned
                        || _openingSiphonPending || _openingSiphonHandoffPending;
                    if (engagementActive)
                        DisengageOnLanceRelease(tick);
                    else
                    {
                        UpdatePassiveEliteHoverCache(tick);
                        ClearDeadTargetState(tick);
                    }
                    return;
                }

                UpdatePlayerMotionState(tick);
                // Space owns aiming until release. A forced displacement, or movement
                // left over from the last walk, is not a manual Lance disengagement.
                if (_spaceActive)
                {
                    _movementEscapeLatched=false;
                    _movementDisengageUntilTick=_manualCursorOverrideUntilTick=0;
                }
                TickPulseReleaseIfNeeded(tick);
                // The sample on button-up may still describe the previous channel.
                if (_pulseActive || _siphonPulseOwned || _standstillOwned || _channelReleaseTick == tick)
                    return;

                UpdatePassiveEliteHoverCache(tick);
                ClearDeadTargetState(tick);
                RefreshManualEliteLock(tick);

                bool freshManualEngagement = !_lanceWasDown;
                bool openingMovementIntentAtPress = IsMovementDisengageActive() || IsPlayerRunning();
                if (freshManualEngagement)
                {
                    _weaveLanceStart = 0;
                    _cursorRestoreSuppressedForEngagement = false;
                    _movementEscapeLatched = false;
                    _probeBody = 0;
                    _probeYieldUntil = 0;
                    _movementDisengageUntilTick = 0;
                    _manualCursorOverrideUntilTick = 0;
                    CaptureFreshManualEngagementFocus(tick);
                    TryResumeCircleReengageSnapshot(tick);
                    // A stationary engagement goes directly to the Lance solver. Only
                    // use the movement-stop opener while actually running.
                    _openingSiphonPending = !_spaceActive && AutoSiphonEnabled && IsPlayerRunning();
                    _openingSiphonExpireTick = tick + OpeningSiphonRetryWindowTicks;
                    _openingSiphonHandoffPending = false;
                    _openingSiphonStartedWhileMoving = openingMovementIntentAtPress;
                    RefreshCursorRestoreWindowForFreshEngagement(tick);
                }

                bool newLanceEngagement = freshManualEngagement;
                _lanceWasDown = true;

                // On a new press, service expiring stacks before the ordinary
                // movement opener. A cursor probe alone never counts as a cast.
                if (_landingUntil != 0)
                {
                    if (transforming && tick <= _landingUntil) return;
                    if (TryLandingRefresh(tick))
                    {
                        if (_pulseActive) _openingSiphonPending = false;
                        return;
                    }
                }
                bool triedEmergency = _rushRefreshTurn || freshManualEngagement || (_openingSiphonPending && _probeBody != 0);
                if (triedEmergency && TryEmergencyRefresh(tick))
                {
                    if (_pulseActive)
                    {
                        _openingSiphonHandoffPending = _openingSiphonPending;
                        _openingSiphonPending = false;
                        _openingSiphonHandoffUntilTick = tick;
                    }
                    return;
                }

                if (tick < _deadTargetHandoffUntilTick)
                {
                    CancelForcedAutosnap();
                    return;
                }

                if (_openingSiphonPending)
                {
                    if (TryOpeningSiphonPulse(tick))
                    {
                        _openingSiphonHandoffPending = _channelTarget==0;
                        _openingSiphonHandoffUntilTick = tick + OpeningSiphonTapIntentFenceTicks;
                        return;
                    }

                    if (_openingSiphonPending)
                        return;
                }

                if (_openingSiphonHandoffPending)
                {
                    if (_pulseActive || (tick < _openingSiphonHandoffUntilTick && !OpeningSiphonHandoffConfirmed()))
                    {
                        UpdatePassiveEliteHoverCache(tick);
                        return;
                    }

                    if (_openingSiphonStartedWhileMoving && IsPlayerRunning())
                    {
                        DisengageAutosnapForUserMovement(tick);
                        _movementEscapeLatched = true;
                        return;
                    }

                    _openingSiphonHandoffPending = false;
                    _openingSiphonHandoffUntilTick = 0;
                    _openingSiphonStartedWhileMoving = false;
                    _movementDisengageUntilTick = 0;
                    _manualCursorOverrideUntilTick = 0;
                    newLanceEngagement = true;
                }

                // Input priority: an opening movement-stop pulse gets a deliberate tap-intent fence;
                // after handoff, running still escapes autosnap and manual steering still wins.
                bool movementDisengageActive = IsMovementDisengageActive();
                bool manualCursorLease = IsManualCursorOverrideActive(tick);
                bool userMovementEscape = movementDisengageActive && IsPlayerRunning();

                if (userMovementEscape)
                {
                    if (_spaceActive) ReleaseAssistInput();
                    DisengageAutosnapForUserMovement(tick);
                    _movementEscapeLatched = true;
                    return;
                }

                if (_movementEscapeLatched)
                {
                    if (movementDisengageActive || manualCursorLease || IsPlayerRunning())
                    {
                        StopPulseNow();
                        return;
                    }
                    _movementEscapeLatched = false;
                    _weaveLanceStart = 0;
                }

                if (manualCursorLease)
                {
                    if (_spaceActive) ReleaseAssistInput();
                    PauseAutosnapForManualCursor();
                    return;
                }

                if (movementDisengageActive)
                {
                    if (_spaceActive) ReleaseAssistInput();
                    StopPulseNow();
                    return;
                }

                if (newLanceEngagement)
                    ResumeAutosnapControlOnEngagement(tick);

                if (!_spaceActive && !_trashMode && ApplyPostEliteClearPause(tick, newLanceEngagement))
                    return;

                bool manualSiphonDown = _siphonKeyKnown && _siphonKey != _lanceKey && !_siphonPulseOwned && IsActionPhysicallyDown(_siphonKey);
                if (manualSiphonDown)
                {
                    _siphonAssistUntilTick = Math.Max(_siphonAssistUntilTick, tick + SiphonAssistPauseTicks);
                    _siphonKeyWasDown = true;
                }
                else if (_siphonKeyWasDown)
                {
                    _siphonAssistUntilTick = Math.Max(_siphonAssistUntilTick, tick + SiphonAssistPauseTicks);
                    _siphonKeyWasDown = false;
                }

                if (manualSiphonDown) { _weaveLanceStart = 0; return; }
                if (!triedEmergency && TryEmergencyRefresh(tick)) return;
                if (TryRunLateRefreshIntent(tick))
                    return;

                bool queueInitialLateRefresh = ShouldQueueInitialLateRefresh(newLanceEngagement, manualSiphonDown);
                if (queueInitialLateRefresh)
                {
                    // Preserve the Power Shift refresh intent, but a fresh Lance engagement
                    // must acquire/snap its combat target immediately instead of waiting here.
                    QueueLateRefreshIntent(tick, true);
                }

                if (_spaceActive && GuardianStaging(_guardian) && !IsAliveTarget(_guardian) &&
                    !_pulseActive && !_siphonPulseOwned && !_standstillOwned && !HealthAtOrBelow(0.50) &&
                    !_coldRisk && !_arcaneRecovery && tick>=_damageUntil && SafeLanding(Hud.Game.Me.FloorCoordinate,true) &&
                    _manualJuggerLockAcdId==0 && _lastPluginCursorMoveTick<tick)
                {
                    var screen=_guardian.FloorCoordinate.ToScreenCoordinate(true,true);
                    if (screen!=null && IsAutoSnapHoverPoint(screen.X,screen.Y) &&
                        !IsInsideSiphonClickDangerUi((int)Math.Round(screen.X),(int)Math.Round(screen.Y)) &&
                        ReleaseAssistInput() && SafeMouseMove(screen.X,screen.Y,tick,_guardian.AcdId))
                    { spaceAttackTurn=false; return; }
                }
                IMonster target = null;
                IMonster siphonTarget = null;
                IMonster manualTarget = GetManualJuggerLockTarget();
                IMonster bossTarget = RgAutoSnapSiphonAssist ? FindRiftGuardianTarget() : null;
                IMonster forcedTarget = IsAliveTarget(manualTarget) ? manualTarget : bossTarget;
                if (_trashMode)
                {
                    if (!DensityMob(_densityTarget)) { spaceAttackTurn=false; if (_castingLance) ReleaseAssistInput(); return; }
                    forcedTarget=_densityTarget;
                }

                if (forcedTarget==null && _enWell!=null && !BossAlive()) forcedTarget=_enWell;
                if (forcedTarget==null && _remoteSiphonTargetAcdId!=0 && !BossAlive()) forcedTarget=SharedSiphonLeader(tick);
            if (forcedTarget==null && ReadyLeader(tick))
            {
                CommitPackHover(tick);
                forcedTarget=_spaceLeader;
            }
                if (NeedRecoverySiphon(tick) && (RgAutoSnapSiphonAssist || !BossAlive())
                    && TryNearbyChannel(forcedTarget,tick,true)) return;
                if (IsAliveTarget(forcedTarget))
                {
                    target = forcedTarget;
                    siphonTarget = target;
                    if (AutoSnapEnabled)
                    {
                        if (TryNearbyChannel(target, tick)) return;
                        TrySnap(target, tick);
                    }
                }
                else if (!BossAlive())
                {
                    if (AutoSnapEnabled)
                    {
                        target = AcquireTarget(tick);
                        if (_spaceActive && !IsWithinPestilenceTargetRange(target))
                            target = SpaceFallback(tick);
                        if (IsAliveTarget(target))
                        {
                            siphonTarget = target;
                            if (TryNearbyChannel(target, tick)) return;
                            TrySnap(target, tick);
                        }
                        else
                        {
                            TryAcquireHoverForAutoSiphon(tick, out siphonTarget);
                        }
                    }
                    else
                    {
                        ClearAutosnapLockState();
                        siphonTarget = GetManualSiphonTargetFallback();
                    }
                }
                else
                {
                    ClearAutosnapLockState();
                    siphonTarget = IsAliveTarget(bossTarget) ? bossTarget : GetManualSiphonTargetFallback();
                }

                if (!IsAliveTarget(siphonTarget))
                    siphonTarget = GetManualSiphonTargetFallback();

                if (!IsAliveTarget(target) && !IsAliveTarget(siphonTarget) && AnyEliteOrMinionCandidateExists())
                    CancelForcedAutosnap();

                lanceTarget = target ?? siphonTarget;
                RunAutoSiphon(tick, siphonTarget, newLanceEngagement);

                // Capture hover truth created by cursor movement later in this collection.
                if (!_pulseActive) UpdatePassiveEliteHoverCache(tick);
            }
            catch
            {
                spaceAttackTurn = false;
                ResetRuntime(true);
            }
            finally
            {
                if (spaceAttackTurn && _spaceActive)
                {
                    try { DriveLance(tick, lanceTarget); }
                    catch { ResetRuntime(true); }
                }
            }
        }


        private void DisengageAutosnapForUserMovement(int tick)
        {
            StopPulseNow();
            CancelForcedAutosnap();

            // Running can be caused by the cursor position autosnap currently owns.
            // Keep the per-target restore anchor intact so a brief release immediately
            // returns control to the direction the player expects. Explicit manual
            // cursor steering still cancels restoration in PauseAutosnapForManualCursor().
            _lastPluginCursorX = 0f;
            _lastPluginCursorY = 0f;
            _lastPluginCursorMoveTick = 0;
        }

        private void PauseAutosnapForManualCursor()
        {
            StopPulseNow();
            CancelForcedAutosnap();
            ClearCircleReengageSnapshot();
            SuppressCursorRestoreForEngagement();
            _lastPluginCursorX = 0f;
            _lastPluginCursorY = 0f;
            _lastPluginCursorMoveTick = 0;
        }

        private void CancelForcedAutosnap()
        {
            _forcedSnapAcdId = 0;
            _forcedSnapUntilTick = 0;
            _lastMouseMoveTick = 0;
        }

        private void ResumeAutosnapControlOnEngagement(int tick)
        {
            // A fresh press explicitly rearms autosnap after movement or manual steering.
            _manualCursorOverrideUntilTick = 0;
            _movementDisengageUntilTick = 0;
            _lastMouseMoveTick = 0;

            IMonster target = PickImmediateReengageTarget();
            if (!IsAliveTarget(target))
                return;

            uint acd = GetMonsterAcdId(target);
            if (acd == 0)
                return;

            PrepareImmediateRetarget(target, tick);
            LockTarget(target, tick);
            _reacquireAcdId = acd;
            _reacquireUntilTick = Math.Max(_reacquireUntilTick, tick + ReacquireWindowTicks);
            TrySnap(target, tick);
        }

        private IMonster PickImmediateReengageTarget()
        {
            IMonster target = GetManualJuggerLockTarget();
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            target = GetCircleReengageSnapshotTarget(SafeGameTick());
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            target = GetEngagementFocusTarget(SafeGameTick());
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_lockedTargetAcdId);
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_reacquireAcdId);
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_stableLockAcdId);
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_cachedHoverAcdId);
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            try { target = Hud.Game.SelectedMonster2; } catch { target = null; }
            if (IsPestilenceImmediateReengageTarget(target))
                return target;

            return null;
        }

        private bool IsPestilenceImmediateReengageTarget(IMonster monster)
        {
            if (!IsAliveTarget(monster) || !IsWithinPestilenceTargetRange(monster))
                return false;

            if (IsBossLike(monster))
                return RgAutoSnapSiphonAssist;

            return IsLeader(monster) || IsEliteMinionLike(monster);
        }

        private void DisengageOnLanceRelease(int tick)
        {
            StopPulseNow("lance_up");

            // No post-release intent window: brief presses restore immediately,
            // long elite-target holds stay parked, and all plugin input ownership
            // is cleared before this collection returns.
            TryRestoreCursorImmediately(tick);
            MarkCircleReengageRelease(tick);
            ResetRuntime(false);
        }

        private bool ApplyPostEliteClearPause(int tick, bool newLanceEngagement)
        {
            int liveLeaders = CountLiveLeaderCandidates();

            if (newLanceEngagement)
            {
                _lastLiveLeaderCount = liveLeaders;
                _postEliteClearPauseUntilTick = 0;
                return false;
            }

            if (_lastLiveLeaderCount > 0 && liveLeaders == 0)
            {
                _postEliteClearPauseUntilTick = Math.Max(_postEliteClearPauseUntilTick, tick + MsToTicks(PostEliteClearPauseMs));
                ClearAutosnapLockState();
                StopPulseNow();
                CancelForcedAutosnap();
            }

            _lastLiveLeaderCount = liveLeaders;

            if (tick > _postEliteClearPauseUntilTick)
                return false;
            if (liveLeaders>0 || (AutoSiphonEnabled && !IsBuffActive(_snoLandOfTheDead) && !CorpsesAvailable(tick) &&
                ConfirmedHit(Hud.Game.SelectedMonster2,tick)))
            {
                _postEliteClearPauseUntilTick=0;
                return false;
            }

            ClearAutosnapLockState();
            ReleaseStandstillIfOwned();
            CancelForcedAutosnap();
            return true;
        }

        private void TryCloseChatOpenedByOwnedPulse(int tick)
        {
            try
            {
                if (_lastOwnedChatRiskPulseTick <= 0)
                    return;

                if (tick - _lastOwnedChatRiskPulseTick > OwnedUiClickCloseWindowTicks)
                    return;

                if (tick - _lastOwnedUiCloseTick < OwnedUiClickCloseRetryTicks)
                    return;

                if (!IsUiVisible(_chatEditLine))
                    return;

                if (Hud == null || Hud.Window == null || !Hud.Window.IsForeground)
                    return;

                StopPulseNow();
                SendKeyDown(EscapeVirtualKey);
                SendKeyUp(EscapeVirtualKey);
                _lastOwnedUiCloseTick = tick;
            }
            catch { }
        }

        private const string LotdProfileCode = "Necro_LandOfTheDead_EliteOrDensity";
        private s7o_AutoSkill _lotdReservationOwner;
        private int _lotdReservedBit, _lotdOriginalBit;
        private bool _lotdOriginalProfile, _lotdReservationReleased;
        private uint _lotdReservationHero;
        private long _lotdInvalidSince;

        private static int LotdSlotBit(ActionKey key)
        {
            switch (key)
            {
                case ActionKey.LeftSkill: return 1;
                case ActionKey.RightSkill: return 2;
                case ActionKey.Skill1: return 4;
                case ActionKey.Skill2: return 8;
                case ActionKey.Skill3: return 16;
                case ActionKey.Skill4: return 32;
                default: return 0;
            }
        }

        private void RestoreLotdReservation()
        {
            var auto=_lotdReservationOwner;
            if (auto==null) return;
            int mask=auto.GetManualSlotAutoCastMask();
            int restored=(mask & ~_lotdReservedBit) | _lotdOriginalBit;
            if (mask!=restored) auto.SetManualSlotAutoCastMask(restored);
            if (auto.GetConditionalProfileEnabled(LotdProfileCode)!=_lotdOriginalProfile)
                auto.SetConditionalProfileEnabled(LotdProfileCode,_lotdOriginalProfile);
            _lotdReservationOwner=null;
            _lotdReservedBit=_lotdOriginalBit=0; _lotdInvalidSince=0;
            _lotdOriginalProfile=false;
        }

        private static bool GuardianCombatReady(IMonster boss)
        {
            return boss!=null && boss.IsAlive && boss.Attackable && !boss.Invulnerable &&
                !boss.Untargetable && !boss.Hidden && !boss.Invisible && !boss.Stealthed &&
                boss.AnimationState!=AcdAnimationState.Dead && boss.AnimationState!=AcdAnimationState.Spawn &&
                boss.AnimationState!=AcdAnimationState.Transform && boss.AnimationState!=AcdAnimationState.Cutscene;
        }

        // Reservation belongs to the rift, not to Space input or the combat reset lifecycle.
        private void UpdateLotdReservation()
        {
            if (!SaveLandOfTheDeadAfter90Percent || !Enabled)
            { RestoreLotdReservation(); _lotdReservationReleased=false; return; }
            if (Hud.Game.IsLoading) return;
            // A transient empty collection can also report IsInGame=false. Bound the grace on real exits.
            if (_lotdReservationOwner!=null && Hud.Game.NumberOfPlayersInGame==0)
            {
                long now=Stopwatch.GetTimestamp();
                if (_lotdInvalidSince==0) _lotdInvalidSince=now;
                if (WallClockElapsedMilliseconds(_lotdInvalidSince,now)<250) return;
            }
            else _lotdInvalidSince=0;
            if (!Hud.Game.IsInGame)
            { RestoreLotdReservation(); _lotdReservationReleased=false; return; }
            var me=Hud.Game.Me;
            if (me==null || me.Powers==null || me.HeroClassDefinition==null) return;
            if (me.HeroId!=_lotdReservationHero)
            { RestoreLotdReservation(); _lotdReservationReleased=false; _lotdReservationHero=me.HeroId; }
            if (me.Powers.BuffIsActive(Hud.Sno.SnoPowers.Generic_PagesBuffInfiniteCasting.Sno))
            { RestoreLotdReservation(); return; }
            if (Hud.Game.NumberOfPlayersInGame <= 1 || !me.InGreaterRift || Hud.Game.IsInTown || Hud.Game.RiftPercentage<90 ||
                me.HeroClassDefinition.HeroClass!=HeroClass.Necromancer || !HasRequiredSet(me))
            { RestoreLotdReservation(); _lotdReservationReleased=false; return; }
            if (_lotdReservationReleased) return;
            if (Hud.Game.RiftPercentage>=100)
            {
                bool ready=IsCompletedGreaterRiftRewardDialogVisible();
                if (!ready)
                    foreach (var boss in Hud.Game.AliveMonsters)
                        if (boss!=null && boss.WorldId==me.WorldId && boss.Rarity==ActorRarity.Boss &&
                            !boss.Illusion && boss.SnoActor!=null &&
                            boss.SnoActor.Sno!=ActorSnoEnum._x1_lr_boss_terrordemon_a_breathminion && GuardianCombatReady(boss))
                        { ready=true; break; }
                if (!ready)
                    foreach (var actor in Hud.Game.Actors)
                        if (actor!=null && actor.SnoActor!=null && actor.WorldId==me.WorldId &&
                            actor.SnoActor.Sno==ActorSnoEnum._p1_lr_tieredrift_nephalem)
                        { ready=true; break; }
                if (ready)
                { RestoreLotdReservation(); _lotdReservationReleased=true; return; }
            }
            var auto=Hud.GetPlugin<s7o_AutoSkill>();
            var skill=me.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_LandOfTheDead);
            int bit=skill==null?0:LotdSlotBit(skill.Key);
            if (_lotdReservationOwner!=null && (auto==null || _lotdReservationOwner!=auto || bit!=_lotdReservedBit || !auto.Enabled))
                RestoreLotdReservation();
            if (auto==null || !auto.Enabled || bit==0) return;
            int mask=auto.GetManualSlotAutoCastMask();
            bool profile=auto.GetConditionalProfileEnabled(LotdProfileCode);
            if (_lotdReservationOwner==null)
            {
                if (!(auto.EnableManualSlotAutoCast && (mask & bit)!=0) &&
                    !(auto.EnableConditionalAutoCastProfiles && profile)) return;
                _lotdReservationOwner=auto;
                _lotdReservedBit=bit;
                _lotdOriginalBit=mask & bit;
                _lotdOriginalProfile=profile;
            }
            if ((mask & bit)==0 && !profile) return;
            // Use the public setters without saving a temporary reservation to disk.
            bool persist=auto.PersistUserSettings;
            auto.PersistUserSettings=false;
            try
            {
                if ((mask & bit)!=0) auto.SetManualSlotAutoCastMask(mask & ~bit);
                if (profile) auto.SetConditionalProfileEnabled(LotdProfileCode,false);
            }
            finally { auto.PersistUserSettings=persist; }
        }

        private bool CanRun()
        {
            if (!Enabled || Hud == null || Hud.Game == null || Hud.Window == null)
                return false;

            if (!Hud.Window.IsForeground || !Hud.Game.IsInGame || Hud.Game.IsLoading || Hud.Game.IsPaused || Hud.Game.IsInTown)
                return false;

            if (Hud.Game.MapMode != MapMode.Minimap && Hud.Game.MapMode != MapMode.PermaMap)
                return false;

            if (IsUiVisible(_chatEditLine))
                return false;

            try
            {
                if (Hud.Inventory != null && IsUiVisible(Hud.Inventory.InventoryMainUiElement))
                    return false;
            }
            catch { }

            var me = Hud.Game.Me;
            if (me == null || me.IsDead || me.Powers == null || me.HeroClassDefinition == null)
                return false;

            if (me.HeroClassDefinition.HeroClass != HeroClass.Necromancer)
                return false;

            return HasRequiredSet(me);
        }

        private bool HasRequiredSet(IPlayer me)
        {
            try { return me != null && me.GetSetItemCount(PestilenceSetSno) >= RequiredSetPieces; }
            catch { return false; }
        }

        private bool IsUiVisible(IUiElement element)
        {
            try { return element != null && element.Visible; }
            catch { return false; }
        }


        public void PaintWorld(WorldLayer layer)
        {
            if (layer != WorldLayer.Ground || Hud == null || Hud.Game == null || !Hud.Game.IsInGame)
                return;

            // Rendering passively captures hover truth created after AfterCollect.
            try
            {
                if (CanRun())
                    UpdatePassiveEliteHoverCache(Hud.Game.CurrentGameTick);
            }
            catch { }

            try { DrawZeiCircle(); } catch { }
            try { DrawTargetLineReticle(); } catch { }
            try { DrawRemoteSiphonPrimaryTargetRing(); } catch { }

            // A single stationary confirmation. Combat still follows the live density.
            if (_trashMode && _trashPulsePoint!=null && Hud.Game.Me!=null && Hud.Game.Me.WorldId==_densityWorld)
            {
                float radius=20f;
                DrawDashedWorldCircle(_trashPulsePoint,radius,40,0.75f,0,_eliteCircleOutlineBrush);
                DrawDashedWorldCircle(_trashPulsePoint,radius,40,0.75f,0,_eliteCircleBrush);
                return;
            }
            IMonster locked = GetManualJuggerLockTarget();
            if (ShowCurrentTargetCircle && Enabled && AutoSnapEnabled)
            {
                try
                {
                    int tick=Hud.Game.CurrentGameTick;
                    int age=tick-_flashTick;
                    bool flash=locked!=null && locked.AcdId==_flashId && age>=0 && age<21;
                    bool engaged=(_spaceActive || _lanceWasDown) && CombatRequested();
                    if (flash || engaged)
                    {
                        var body=Hud.Game.SelectedMonster2;
                        bool orange=(IsAliveTarget(locked) && IsJuggernautPack(locked)) || (flash && (age<7 || age>=11));
                        var mark=orange?locked:body;
                        if (IsAliveTarget(mark) && mark.WorldId==Hud.Game.Me.WorldId && mark.FloorCoordinate!=null &&
                            !Hud.Game.Me.IsDead && !Hud.Game.IsLoading && !Hud.Game.IsInTown &&
                            Hud.Window.IsForeground && !IsCursorOverClickDangerUi() &&
                            (orange || (_circleTeleportStage==CircleTeleportStage.Idle && !_rushInFlight &&
                            _walkPoint==null && !_travelActive && !_movementEscapeLatched &&
                            !IsManualCursorOverrideActive(tick) && _wellInput==0 &&
                            (_pulseActive || (_castingLance && _inputTarget==mark.AcdId) ||
                             mark.AcdId==_lanceAimAcd || mark.AcdId==_lockedTargetAcdId ||
                             mark.AcdId==_manualJuggerLockAcdId || mark.AcdId==_verifiedHoverAcdId))))
                        {
                            DrawManualLockCircle(mark,orange);
                        }
                        return;
                    }
                }
                catch { return; }
            }
            if (!IsAliveTarget(locked) || locked.FloorCoordinate == null)
                return;

            try
            {
                DrawManualLockCircle(locked);
            }
            catch { }
        }

        private void DrawTargetLineReticle()
        {
            if (!ShowTargetLineReticle || Hud == null || Hud.Game == null || Hud.Game.Me == null || Hud.Game.Me.FloorCoordinate == null)
                return;

            if (!IsTargetLineReticleEngaged())
                return;

            IMonster target = GetTargetLineReticleTarget();
            if (!IsAliveTarget(target) || target.FloorCoordinate == null)
                return;

            IWorldCoordinate me = Hud.Game.Me.FloorCoordinate;
            if (_targetLineOutlineBrush != null)
                _targetLineOutlineBrush.DrawLineWorld(me, target.FloorCoordinate);
            if (_targetLineBrush != null)
                _targetLineBrush.DrawLineWorld(me, target.FloorCoordinate);

            DrawTargetReticleDot(target);
        }

        private bool IsTargetLineReticleEngaged()
        {
            if (!Enabled)
                return false;

            try
            {
                int tick = Hud.Game != null ? Hud.Game.CurrentGameTick : 0;
                if (_lanceWasDown || _pulseActive || _lateRefreshIntentActive || tick < _siphonAssistUntilTick)
                    return true;

                return _lanceKeyKnown && IsActionPhysicallyDown(_lanceKey);
            }
            catch { return false; }
        }

        private IMonster GetTargetLineReticleTarget()
        {
            IMonster manual = GetManualJuggerLockTarget();
            if (IsAliveTarget(manual))
                return manual;

            IMonster selected = null;
            try { selected = Hud.Game.SelectedMonster2; } catch { }
            if (IsAliveTarget(selected))
                return selected;

            IMonster target = FindAliveMonsterByAcdId(_lastSiphonTargetAcdId);
            if (IsAliveTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_lockedTargetAcdId);
            if (IsAliveTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_stableLockAcdId);
            if (IsAliveTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_cachedHoverAcdId);
            if (IsAliveTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_lastHoverAcdId);
            if (IsAliveTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_reacquireAcdId);
            if (IsAliveTarget(target))
                return target;

            target = FindAliveMonsterByAcdId(_snapPhaseAcdId);
            if (IsAliveTarget(target))
                return target;

            return null;
        }

        private void DrawTargetReticleDot(IMonster target)
        {
            if (!IsAliveTarget(target) || target.FloorCoordinate == null)
                return;

            try
            {
                var screen = target.FloorCoordinate.ToScreenCoordinate();
                float cx = screen.X;
                float cy = screen.Y - 4f;
                float pulse = (float)Math.Sin(Hud.Game.CurrentGameTick * 0.34f) * 1.2f;
                float radius = 5.0f + pulse;
                if (radius < 2.5f) radius = 2.5f;

                if (_targetReticleDotBrush != null)
                {
                    _targetReticleDotBrush.DrawEllipse(cx, cy, radius, radius);
                    _targetReticleDotBrush.DrawEllipse(cx, cy, radius * 0.72f, radius * 0.72f);
                    _targetReticleDotBrush.DrawEllipse(cx, cy, radius * 0.46f, radius * 0.46f);
                }

                if (_targetReticleOutlineBrush != null)
                    _targetReticleOutlineBrush.DrawEllipse(cx, cy, radius + 4.2f, radius + 4.2f);
            }
            catch { }
        }

        private void DrawRemoteSiphonPrimaryTargetRing()
        {
            if (!ShowRemoteSiphonPrimaryTargetRing || Hud == null || Hud.Game == null)
                return;

            int tick = SafeGameTick();
            IMonster target = GetConfirmedRemoteSiphonPrimaryTarget(tick);
            if (!IsAliveTarget(target) || target.FloorCoordinate == null)
                return;

            float pulse = (float)Math.Sin(tick * 0.22f) * 2.2f;
            DrawDottedScreenEllipse(target.FloorCoordinate, 58f + pulse, 18, tick * 0.50f, 3.9f);
            DrawDottedScreenEllipse(target.FloorCoordinate, 70f - pulse * 0.35f, 22, -tick * 0.38f, 3.5f);
        }

        private void DrawDottedScreenEllipse(IWorldCoordinate center, float radius, int dots, float rotation, float dotRadius, IBrush color=null)
        {
            color=color??_remoteSiphonPrimaryBrush;
            if (center == null || dots <= 0 || color == null)
                return;

            IScreenCoordinate screen = center.ToScreenCoordinate();
            for (int i = 0; i < dots; i++)
            {
                float angle = rotation + (float)(Math.PI * 2.0d * i / dots);
                float x = screen.X + (float)Math.Cos(angle) * radius;
                float y = screen.Y + (float)Math.Sin(angle) * radius * 0.74f;

                if (_remoteSiphonPrimaryOutlineBrush != null)
                    _remoteSiphonPrimaryOutlineBrush.DrawEllipse(x, y, dotRadius + 2.0f, dotRadius + 2.0f);

                color.DrawEllipse(x, y, dotRadius, dotRadius);
            }
        }

        private void DrawZeiCircle()
        {
            if (!ZeiCircleEnabled || Hud == null || Hud.Game == null || Hud.Game.Me == null || Hud.Game.Me.FloorCoordinate == null)
                return;

            RebuildZeiCircleBrushes();
            DrawWorldCircle(Hud.Game.Me.FloorCoordinate, 50.0f, _zeiCircleOutlineBrush);
            DrawWorldCircle(Hud.Game.Me.FloorCoordinate, 50.0f, _zeiCircleBrush);
        }

        private void DrawWorldCircle(IWorldCoordinate center, float radius, IBrush brush)
        {
            if (center == null || brush == null || radius <= 0f)
                return;

            const int segments = 96;
            double full = Math.PI * 2.0d;
            double step = full / segments;
            IWorldCoordinate prev = center.Offset(radius, 0, 0);

            for (int i = 1; i <= segments; i++)
            {
                double a = i * step;
                IWorldCoordinate next = center.Offset(radius * (float)Math.Cos(a), radius * (float)Math.Sin(a), 0);
                brush.DrawLineWorld(prev, next);
                prev = next;
            }
        }

        private void DrawManualLockCircle(IMonster monster,bool flashOrange=false)
        {
            if (monster == null || monster.FloorCoordinate == null)
                return;

            bool jugger = flashOrange || IsJuggernautPack(monster);
            float radius = jugger ? JuggerLockCircleYards : EliteLockCircleYards;
            int dashCount = jugger ? JuggerLockDashCount : EliteLockDashCount;
            float dashFill = jugger ? JuggerLockDashFill : EliteLockDashFill;
            double secondsPerTurn = Math.Max(1.0d, jugger ? JuggerLockRotationSeconds : EliteLockRotationSeconds);
            double tick = Hud.Game != null ? Hud.Game.CurrentGameTick : 0.0d;
            if (jugger) radius *= 1.0f + 0.055f * (float)Math.Sin(tick * Math.PI / 36.0d);
            double phase = (tick / (secondsPerTurn * 60.0d)) * Math.PI * 2.0d;

            DrawDashedWorldCircle(monster.FloorCoordinate, radius, dashCount, dashFill, phase, jugger ? _juggerCircleOutlineBrush : _eliteCircleOutlineBrush);
            DrawDashedWorldCircle(monster.FloorCoordinate, radius, dashCount, dashFill, phase, jugger ? _juggerCircleBrush : _eliteCircleBrush);
        }

        private void DrawDashedWorldCircle(IWorldCoordinate center, float radius, int dashCount, float dashFill, double phase, IBrush brush)
        {
            if (center == null || brush == null || radius <= 0f || dashCount <= 0)
                return;

            double full = Math.PI * 2.0d;
            double step = full / dashCount;
            double dashAngle = step * Math.Max(0.10d, Math.Min(0.90d, dashFill));

            for (int i = 0; i < dashCount; i++)
            {
                double a0 = phase + i * step;
                double a1 = a0 + dashAngle;

                var p0 = center.Offset(radius * (float)Math.Cos(a0), radius * (float)Math.Sin(a0), 0);
                var p1 = center.Offset(radius * (float)Math.Cos(a1), radius * (float)Math.Sin(a1), 0);

                brush.DrawLineWorld(p0, p1);
            }
        }

        private bool DetectStaleSessionReset(int tick)
        {
            if (tick <= 0)
            {
                ResetRuntime(true);
                _lastSeenGameTick = 0;
                return true;
            }

            if (_lastSeenGameTick > 0 && tick + 60 < _lastSeenGameTick)
            {
                ResetRuntime(true);
                _lastSeenGameTick = tick;
                return true;
            }

            _lastSeenGameTick = tick;
            return false;
        }

        #region Skill / AutoSiphon

        private bool ResolveSkillKeys()
        {
            if (_lanceKeyKnown && _siphonKeyKnown && _corpseLanceRuneKnown)
            {
                bool lance = false, siphon = false;
                var current = Hud.Game.Me.Powers.SkillSlots;
                if (current != null)
                    foreach (var slot in current)
                    {
                        if (slot == null || slot.SnoPower == null) continue;
                        if (slot.Key == _lanceKey && slot.SnoPower.Sno == _snoCorpseLance && slot.Rune == _corpseLanceRune) lance = true;
                        if (slot.Key == _siphonKey && slot.SnoPower.Sno == _snoSiphonBlood) siphon = true;
                    }
                if (lance && siphon) return true;
                StopPulseNow("bindings");
                _lanceKeyKnown = _siphonKeyKnown = false;
                return false;
            }

            _lanceKeyKnown = false;
            _siphonKeyKnown = false;
            _corpseLanceRuneKnown = false;
            _corpseLanceRune = 0;
            _corpseLanceRicochet = false;
            _corpseLanceRuneNameEnglish = null;
            _lanceKey = ActionKey.Unknown;
            _siphonKey = ActionKey.Unknown;

            try
            {
                var slots = Hud.Game.Me.Powers.SkillSlots;
                if (slots == null)
                    return false;

                for (int i = 0; i < slots.Length; i++)
                {
                    var skill = slots[i];
                    if (skill == null || skill.SnoPower == null)
                        continue;

                    uint sno = skill.SnoPower.Sno;
                    if (sno == _snoCorpseLance)
                    {
                        _lanceKey = skill.Key;
                        _lanceKeyKnown = true;
                        _corpseLanceRuneKnown = true;

                        try { _corpseLanceRune = skill.Rune; } catch { _corpseLanceRune = 0; }
                        try { _corpseLanceRuneNameEnglish = skill.RuneNameEnglish; } catch { _corpseLanceRuneNameEnglish = null; }

                        string runeNameLocalized = null;
                        try { runeNameLocalized = skill.RuneNameLocalized; } catch { runeNameLocalized = null; }

                        _corpseLanceRicochet =
                            (!string.IsNullOrEmpty(_corpseLanceRuneNameEnglish) && _corpseLanceRuneNameEnglish.IndexOf("Ricochet", StringComparison.OrdinalIgnoreCase) >= 0)
                            || (!string.IsNullOrEmpty(runeNameLocalized) && runeNameLocalized.IndexOf("Ricochet", StringComparison.OrdinalIgnoreCase) >= 0);
                    }
                    else if (sno == _snoSiphonBlood)
                    {
                        _siphonKey = skill.Key;
                        _siphonKeyKnown = true;
                    }
                }
            }
            catch { }

            return _lanceKeyKnown && _siphonKeyKnown && _lanceKey != ActionKey.Unknown && _siphonKey != ActionKey.Unknown;
        }

        private bool TryOpeningSiphonPulse(int tick)
        {
            if (!_openingSiphonPending)
                return false;

            if (tick > _openingSiphonExpireTick)
            {
                _openingSiphonPending = false;
                _openingSiphonExpireTick = 0;
                return false;
            }

            if (!_siphonKeyKnown || _siphonKey == ActionKey.Unknown || (!AutoSiphonEnabled && !LateRefreshAssist))
            {
                _openingSiphonPending = false;
                _openingSiphonExpireTick = 0;
                return false;
            }

            if (_pulseActive)
            {
                if (!_siphonPulseOwned)
                    return false;

                _openingSiphonPending = false;
                _openingSiphonExpireTick = 0;
                return true;
            }

            if (_siphonKey != _lanceKey && IsActionPhysicallyDown(_siphonKey))
            {
                _openingSiphonPending = false;
                _openingSiphonExpireTick = 0;
                return true;
            }

            if (!CanStartSiphonPulse(tick, SiphonPulseRate.OpeningOneShot, Stopwatch.GetTimestamp()))
            {
                _openingSiphonPending = false;
                _openingSiphonExpireTick = 0;
                return false;
            }
            _nextPulseTick = 0;
            if (!IsPlayerRunning() && !IsMovementDisengageActive() && !IsManualCursorOverrideActive(tick) &&
                !_movementEscapeLatched && !IsBuffActive(_snoLandOfTheDead) && !CorpsesAvailable(tick) &&
                (RgAutoSnapSiphonAssist || !BossAlive()))
            {
                var hit=Hud.Game.SelectedMonster2;
                if (ConfirmedHit(hit,tick) && (_manualJuggerLockAcdId==0 || hit.AcdId==_manualJuggerLockAcdId) &&
                    PulseSiphon(tick,0,0,SiphonPulseRate.Channel,hit.AcdId))
                { _openingSiphonPending=false; return true; }
            }
            int previousSiphonAssistUntilTick = _siphonAssistUntilTick;

            if (!TryPrepareOpeningSiphonAnchor(tick))
                return false;

            if (!PulseSiphon(tick, MsToTicks(OpeningSiphonPulseMs), OpeningSiphonDownTicks, SiphonPulseRate.OpeningOneShot))
                return false;

            // The one-tick opener stops movement or refreshes Power Shift without extending input ownership.
            _siphonAssistUntilTick = Math.Max(previousSiphonAssistUntilTick, tick + OpeningSiphonDownTicks + 1);
            _lastMovementStopSiphonTick = tick;
            _openingSiphonPending = false;
            _openingSiphonExpireTick = 0;
            return true;
        }

        private bool TryPrepareOpeningSiphonAnchor(int tick)
        {
            if (!IsMouseSiphonAction())
                return true;

            IMonster selected = null;
            try { selected = Hud.Game.SelectedMonster2; } catch { }

            IMonster circleReengage = GetCircleReengageSnapshotTarget(tick);
            if (IsAliveTarget(circleReengage))
            {
                uint circleAcd = GetMonsterAcdId(circleReengage);
                if (SameMonster(selected, circleReengage) || TryMoveCircleReengageSnapshot(circleReengage, tick))
                {
                    RememberEngagementFocus(circleReengage, tick);
                    _lastSiphonTargetAcdId = circleAcd;
                    return !IsCursorOverClickDangerUi();
                }
            }

            if (!IsCursorOverClickDangerUi() && IsPreferredSiphonAnchorUsable(selected))
            {
                RememberEngagementFocus(selected, tick);
                _lastSiphonTargetAcdId = GetMonsterAcdId(selected);
                return true;
            }

            IMonster preferred = null;
            try { preferred = PickTarget(tick); } catch { }
            IMonster anchor = PickSiphonAnchorTarget(
                IsValidSiphonAnchorTarget(preferred, true) ? preferred : GetSafeSiphonPulseTarget());

            if (IsAliveTarget(anchor))
            {
                if (!IsCursorOverClickDangerUi() && SameMonster(selected, anchor))
                {
                    _lastSiphonTargetAcdId = GetMonsterAcdId(anchor);
                    return true;
                }

                if (TryMoveToSafeSiphonPulseTarget(anchor, tick))
                {
                    _lastSiphonTargetAcdId = GetMonsterAcdId(anchor);
                    return true;
                }

                if (TryMoveToAlternateSafeSiphonPulseTarget(anchor, tick))
                    return true;
            }

            return !IsCursorOverClickDangerUi();
        }

        private bool OpeningSiphonHandoffConfirmed()
        {
            if (_pulseActive)
                return false;

            if (!IsMouseSiphonAction())
                return true;

            try
            {
                IMonster selected = Hud.Game.SelectedMonster2;
                return IsAliveTarget(selected)
                    && _lastSiphonTargetAcdId != 0
                    && GetMonsterAcdId(selected) == _lastSiphonTargetAcdId;
            }
            catch { return false; }
        }

        private static float WeavePeerRange(IPlayer me, IPlayer peer)
        {
            try
            {
                if (peer.CoordinateKnown && peer.FloorCoordinate != null && peer.FloorCoordinate.IsValid &&
                    me.FloorCoordinate != null && me.FloorCoordinate.IsValid)
                    return me.FloorCoordinate.XYDistanceTo(peer.FloorCoordinate);
            }
            catch { }
            return -1f;
        }

        private bool NeedsPickWeave(IMonster target)
        {
            if (!FuneraryPickWeaving) return false;
            try
            {
                var me = Hud.Game.Me;
                var pick = Hud.Sno.SnoPowers.FuneraryPick;
                if (pick == null || !me.Powers.BuffIsActive(pick.Sno)) return false;
                if (Hud.Game.NumberOfPlayersInGame <= 1) return true;

                // Suppress optional weaving until every other active Necromancer is known to be distant.
                foreach (var peer in Hud.Game.Players)
                {
                    if (peer == null || peer.IsMe || !peer.IsInGame || peer.HeroClassDefinition == null ||
                        peer.HeroClassDefinition.HeroClass != HeroClass.Necromancer ||
                        peer.IsDead || peer.IsInTown || peer.WorldId != me.WorldId) continue;
                    float yards = WeavePeerRange(me, peer);
                    if (yards >= 100f) continue;
                    if (!(yards >= 0f)) return false;
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        private void RunAutoSiphon(int tick, IMonster currentTarget, bool newLanceEngagement)
        {
            TickPulseReleaseIfNeeded(tick);

            if (_pulseActive)
                return;

            long lanceStart = _weaveLanceStart;
            bool spaceTiming = _spaceActive && (_castingLance || !IsActionPhysicallyDown(_lanceKey));
            if (!spaceTiming || !_castingLance) _weaveLanceStart = 0;
            bool fullAuto = AutoSiphonEnabled;
            bool refreshOnly = !fullAuto && LateRefreshAssist;

            if (!fullAuto && !refreshOnly)
            {
                StopPulseNow();
                return;
            }

            if (!_siphonKeyKnown)
            {
                StopPulseNow();
                return;
            }

            if (!IsAliveTarget(currentTarget))
            {
                if (fullAuto && (RgAutoSnapSiphonAssist || !BossAlive()) && TryNearbyChannel(null, tick))
                    return;
                if (TryAnchorSiphonWithoutTarget(tick))
                    return;

                StopPulseNow();
                return;
            }

            ClearNoTargetAnchorLimiter(true);

            if (_siphonKey != _lanceKey && !_siphonPulseOwned && IsActionPhysicallyDown(_siphonKey))
            {
                StopPulseNow();
                return;
            }

            bool lotdActive = IsBuffActive(_snoLandOfTheDead);
            bool powerActive = IsBuffActive(PowerPylonBuffSno);
            bool corpsesAvailable = lotdActive || CorpsesAvailable(tick);

            int stacks;
            float timeLeft;
            bool havePowerShift = TryGetPowerShift(out stacks, out timeLeft);
            ResetLateRefreshSinglePulseGate(havePowerShift, stacks, timeLeft);

            uint currentTargetAcdId = GetMonsterAcdId(currentTarget);
            bool targetChanged = currentTargetAcdId != 0 && currentTargetAcdId != _lastSiphonTargetAcdId;
            if (currentTargetAcdId != 0)
                _lastSiphonTargetAcdId = currentTargetAcdId;

            // Preserve the v1.3.5 target-switch/new-engagement refresh arbiter.
            if (fullAuto && corpsesAvailable && ShouldDoProactiveRefresh(tick, currentTargetAcdId, targetChanged, newLanceEngagement, havePowerShift, stacks, timeLeft, lotdActive))
                return;

            if (BossAlive() && !RgAutoSnapSiphonAssist)
            {
                if (!LateRefreshAssist) return;
                if (!havePowerShift || stacks <= 0 || timeLeft <= 0f)
                    return;

                if ((timeLeft * 1000f) <= GetActiveLateRefreshWindowMs())
                {
                    if (!CanStartSiphonPulse(tick, SiphonPulseRate.RefreshOneShot, Stopwatch.GetTimestamp())) return;
                    if (!TryPrepareUrgentLateRefreshAnchor(currentTarget, tick))
                        return;

                    if (PulseSiphon(tick, MsToTicks(BossLateRefreshPulseMs), BossPulseDownTicks, SiphonPulseRate.RefreshOneShot))
                        _lateRefreshPulseConsumed = true;
                }
                return;
            }

            if (refreshOnly)
            {
                if (!havePowerShift || stacks <= 0 || timeLeft <= 0f)
                    return;

                if ((timeLeft * 1000f) <= GetActiveLateRefreshWindowMs())
                {
                    if (!CanStartSiphonPulse(tick, SiphonPulseRate.RefreshOneShot, Stopwatch.GetTimestamp())) return;
                    if (!TryPrepareUrgentLateRefreshAnchor(currentTarget, tick))
                        return;

                    if (PulseSiphon(tick, MsToTicks(BossLateRefreshPulseMs), BossPulseDownTicks, SiphonPulseRate.RefreshOneShot))
                        _lateRefreshPulseConsumed = true;
                }
                return;
            }

            int activeTarget = ClampStackTarget(powerActive ? PowerStackTarget : NormalStackTarget);
            bool reachedConfiguredTarget = havePowerShift && stacks >= activeTarget;

            bool needBuild = !reachedConfiguredTarget;
            bool urgent = LateRefreshAssist && havePowerShift && stacks > 0 && timeLeft > 0f
                && timeLeft * 1000f <= GetActiveLateRefreshWindowMs();

            // A held channel requires the actual target. A temporary alternative is
            // acceptable only for a short stack-saving refresh. Never probe mid-channel.
            bool weaveDue = false;
            if (FuneraryPickWeaving && !needBuild && corpsesAvailable && !urgent)
            {
                long now = Stopwatch.GetTimestamp();
                if (!spaceTiming) _weaveLanceStart = lanceStart == 0 || newLanceEngagement ? now : lanceStart;
                weaveDue = _weaveLanceStart != 0 && WallClockElapsedMilliseconds(_weaveLanceStart, now) >= 1000
                    && (IsLeader(currentTarget) || IsBossLike(currentTarget)) && NeedsPickWeave(currentTarget);
            }
            if (needBuild || !corpsesAvailable || weaveDue)
            {
                if (!AutoSnapEnabled && IsValidSiphonAnchorTarget(Hud.Game.SelectedMonster2, true))
                {
                    currentTarget = Hud.Game.SelectedMonster2;
                    currentTargetAcdId = GetMonsterAcdId(currentTarget);
                }
                bool locked = currentTargetAcdId != 0 && IsActuallySelectedTarget(currentTargetAcdId)
                    && !AvoidSiphonAnchor(currentTarget,tick)
                    && !IsPostTeleportSelectionStale(currentTargetAcdId, tick)
                    && !(_lastSnapAttemptAcd == currentTargetAcdId && _lastSnapAttemptTick == tick)
                    && IsValidSiphonAnchorTarget(currentTarget, true) && !IsShieldingActive(currentTarget)
                    && (!IsMouseSiphonAction() || !IsCursorOverClickDangerUi());
                if (locked && !_spaceActive && AutoSnapEnabled && !SiphonPath(currentTarget)) locked=false;
            if (locked && _spaceActive && AutoSnapEnabled)
                {
                    var priority=SiphonLeader(tick,currentTarget);
                    if (priority!=null && !SameMonster(priority,currentTarget) && !urgent)
                    { TrySnap(priority,tick); return; }
                    locked=priority!=null ? SameMonster(priority,currentTarget) :
                        !IsLeader(currentTarget) && !IsBossLike(currentTarget) && SiphonPath(currentTarget);
                }
                if (locked && CanStartSiphonPulse(tick, SiphonPulseRate.Channel, Stopwatch.GetTimestamp()))
                {
                    if (PulseSiphon(tick, 0, 0, SiphonPulseRate.Channel, currentTargetAcdId))
                        _weaving = weaveDue;
                    return;
                }
            }

            // Preserve the timed Lance interruption, including a legal fallback anchor
            // when the desired elite is temporarily hidden by another monster.
            if (!urgent || !CanStartSiphonPulse(tick, SiphonPulseRate.RefreshOneShot, Stopwatch.GetTimestamp()))
                return;
            int interval = MsToTicks(_lateRefreshPulseConsumed ? MaintainPulseMs
                : (lotdActive ? LotdBuildPulseMs : BuildPulseMs));
            if (TryPrepareUrgentLateRefreshAnchor(currentTarget, tick)
                && PulseSiphon(tick, interval, GetLateRefreshDownTicks(lotdActive), SiphonPulseRate.RefreshOneShot))
                _lateRefreshPulseConsumed = true;
        }




        private bool TryAnchorSiphonWithoutTarget(int tick)
        {
            if (!LateRefreshAssist || !_siphonKeyKnown || _pulseActive)
                return false;

            int stacks;
            float timeLeft;
            bool havePowerShift = TryGetPowerShift(out stacks, out timeLeft);
            if (!havePowerShift || stacks <= 0 || timeLeft <= 0f || timeLeft * 1000f > GetActiveLateRefreshWindowMs())
                return false;

            if (!CanStartSiphonPulse(tick, SiphonPulseRate.SafeNonBuild, Stopwatch.GetTimestamp()))
                return false;
            // Never click empty space to probe. Only rescue expiring stacks
            // on a live, confirmed secondary target.
            if (!IsCursorOnPreferredSiphonAnchor() || IsCursorOverClickDangerUi()) return false;
            return PulseNoTargetAnchor(tick);
        }

        private bool PulseNoTargetAnchor(int tick)
        {
            if (NoTargetAnchorExhausted())
                return false;

            int gapTicks = MsToTicks(NoTargetAnchorPulseMs);
            if (_noTargetAnchorPulses > 0 && (_noTargetAnchorPulses % NoTargetAnchorPulsesPerBurst) == 0)
                gapTicks = MsToTicks(NoTargetAnchorBurstPauseMs);

            if (_noTargetAnchorLastTick > 0 && tick - _noTargetAnchorLastTick < gapTicks)
                return false;


            if (!PulseSiphon(tick, MsToTicks(NoTargetAnchorPulseMs), NoTargetAnchorDownTicks, SiphonPulseRate.SafeNonBuild))
                return false;

            _noTargetAnchorPulses++;
            _noTargetAnchorLastTick = tick;
            _lastPulseWasNoTargetAnchor = true;
            return true;
        }

        private bool NoTargetAnchorExhausted()
        {
            return _noTargetAnchorPulses >= NoTargetAnchorMaxPulses;
        }

        private void ClearNoTargetAnchorLimiter(bool clearNoTargetPulseThrottle)
        {
            _noTargetAnchorPulses = 0;
            _noTargetAnchorLastTick = 0;

            if (clearNoTargetPulseThrottle && _lastPulseWasNoTargetAnchor)
            {
                _nextPulseTick = 0;
                _lastPulseWasNoTargetAnchor = false;
            }
        }

        private struct AnchorMiss { public uint Id; public int Until; public bool Probe; }
        private readonly AnchorMiss[] _misses=new AnchorMiss[4];
        private uint _anchorWorld;
        private int _manualGeometryTick=-1;

        private void NoteMiss(uint id,int tick,bool probe,bool allowRehover=false)
        {
            if (id==0) return;
            int slot=0;
            for (int i=0;i<_misses.Length;i++)
            {
                if (_misses[i].Id==id)
                {
                    if ((probe || allowRehover) && !_misses[i].Probe && _misses[i].Until>tick) return;
                    slot=i; break;
                }
                if (_misses[i].Until<_misses[slot].Until) slot=i;
            }
            _misses[slot]=new AnchorMiss { Id=id, Until=tick+(probe?30:60), Probe=probe || allowRehover };
        }

        private bool AvoidSiphonAnchor(IMonster target,int tick)
        {
            if (target==null || SafeDistance(target)>50f) return true;
            for (int i=0;i<_misses.Length;i++)
            {
                if (_misses[i].Id!=target.AcdId || tick>=_misses[i].Until) continue;
                if (!_misses[i].Probe || !IsActuallySelectedTarget(target.AcdId) ||
                    tick<=_lastPluginCursorMoveTick || !PointerMatchesSample() ||
                    IsPostTeleportSelectionStale(target.AcdId,tick)) return true;
                _misses[i]=default(AnchorMiss);
            }
            return false;
        }

        private bool ConfirmedHit(IMonster hit,int tick,bool confirmedOpening=false)
        {
            return hit!=null && hit.WorldId==Hud.Game.Me.WorldId && IsActuallySelectedTarget(hit.AcdId) &&
                tick>_lastPluginCursorMoveTick && PointerMatchesSample() && !IsCursorOverClickDangerUi() &&
                IsValidSiphonAnchorTarget(hit,true) && !IsShieldingActive(hit) &&
                !AvoidSiphonAnchor(hit,tick) && !IsPostTeleportSelectionStale(hit.AcdId,tick) && SiphonPath(hit,confirmedOpening);
        }

        // Read-only manual aiming. Never enter DriveAssist's movement or interaction states.
        private bool ManualAim(int tick)
        {
            return !_spaceActive && !_travelActive && _lanceWasDown && AutoSnapEnabled &&
                !_movementEscapeLatched && !IsMovementDisengageActive() && !IsManualCursorOverrideActive(tick) &&
                !IsPlayerRunning() && _circleTeleportStage==CircleTeleportStage.Idle && CombatRequested();
        }

        private bool SiphonPath(IMonster e,bool confirmedOpening=false)
        {
            if (!_spaceActive && !_travelActive && _manualGeometryTick!=Hud.Game.CurrentGameTick)
            {
                _manualGeometryTick=Hud.Game.CurrentGameTick;
                BeginGeometry(_manualGeometryTick);
                _doors.Clear();
                var doors=Hud.Game.Doors;
                if (doors!=null)
                    foreach (var door in doors)
                        if (IsAssistClosedDoor(door)) _doors.Add(door);
            }
            var from=Hud.Game.Me.FloorCoordinate;
            var to=e.FloorCoordinate;
            return to!=null && BlockingDoor(from,to,true)==null && ShotPath(from,to,false,true,e,confirmedOpening);
        }

        // Eligibility is separate from cursor readiness. A landing can invalidate the
        // hover without invalidating the leader. Only the input path consumes a hover.
        private enum AnchorStatus { Eligible, Invalid, Range, Failed, Blocked }
        private AnchorStatus LeaderAccess(IMonster e,int tick)
        {
            if (e==null || (!IsLeader(e) && !IsBossLike(e)) || e.WorldId!=Hud.Game.Me.WorldId ||
                !IsValidSiphonAnchorTarget(e,false) || IsShieldingActive(e) ||
                (!IsBossLike(e) && e.AcdId!=_manualJuggerLockAcdId && IsSkipped(e,tick))) return AnchorStatus.Invalid;
            if (SafeDistance(e)>50f || !IsWithinPestilenceTargetRange(e)) return AnchorStatus.Range;
            if (AvoidSiphonAnchor(e,tick)) return AnchorStatus.Failed;
            return SiphonPath(e) ? AnchorStatus.Eligible : AnchorStatus.Blocked;
        }

        private IMonster SharedSiphonLeader(int tick)
        {
            if (_trashMode || !AutoSnapEnabled || _manualJuggerLockAcdId!=0 || _guardian!=null ||
                _remoteSiphonTargetAcdId==0 || Hud.Game.NumberOfPlayersInGame<=1) return null;
            var e=GetConfirmedRemoteSiphonPrimaryTarget(tick);
            return LeaderAccess(e,tick)==AnchorStatus.Eligible ? e : null;
        }

        private IMonster SiphonLeader(int tick, IMonster focus=null)
        {
            if (_trashMode || !AutoSnapEnabled) return null;
            var forced=GetManualJuggerLockTarget() ?? _guardian;
            var preferred=forced ?? (IsBossLike(focus)?focus:null) ?? _enWell ?? SharedSiphonLeader(tick) ?? _spaceLeader ?? focus;
            var status=LeaderAccess(preferred,tick);
            if (status==AnchorStatus.Eligible) return preferred;
            if (forced!=null || !_spaceActive) return null;
            if (!SameMonster(focus,preferred) && LeaderAccess(focus,tick)==AnchorStatus.Eligible) return focus;
            IMonster best=null;
            foreach (var e in _elites)
            {
                if (SameMonster(e,preferred) || SameMonster(e,focus) || !IsLeader(e) ||
                    LeaderAccess(e,tick)!=AnchorStatus.Eligible) continue;
                if (IsActuallySelectedTarget(e.AcdId)) return e;
                if (best==null || SafeDistance(e)<SafeDistance(best)) best=e;
            }
            return best;
        }

        private bool ReachableAnchor(IMonster mob,int tick)
        {
            return IsPreferredSiphonAnchorUsable(mob) &&
                !AvoidSiphonAnchor(mob,tick) && !IsShieldingActive(mob) &&
                !IsPostTeleportSelectionStale(mob.AcdId,tick);
        }

        private IMonster NearbySiphonAnchor(IMonster focus, int tick)
        {
            IMonster best=null;
            float bestRank=float.MaxValue;
            foreach (var mob in Hud.Game.AliveMonsters)
            {
                float range=SafeDistance(mob);
                if (range>50 || SameMonster(mob,focus) || !ReachableAnchor(mob,tick)) continue;
                bool leader=IsLeader(mob) || IsBossLike(mob);
                // Space has already checked its leaders using the live geometry snapshot.
                if (_spaceActive && (leader || !SiphonPath(mob))) continue;
                bool selected=IsActuallySelectedTarget(mob.AcdId);
                if (selected && (_spaceActive || leader) && SiphonPath(mob)) return mob;
                float rank=(leader ? 0f : 60f)+(selected ? -1f : range);
                if (rank<bestRank && (_spaceActive || SiphonPath(mob))) { best=mob; bestRank=rank; }
            }
            return best;
        }

        // Called before Lance snap so the next native hover sample can confirm the rescue.
        private static bool IsRushAnimation(AnimSnoEnum animation)
        {
            switch (animation)
            {
                case AnimSnoEnum._p6_necro_male_hth_cast_bloodrush:
                case AnimSnoEnum._p6_necro_male_hth_cast_bloodrush_b:
                case AnimSnoEnum._p6_necro_male_hth_cast_bloodrush_c:
                case AnimSnoEnum._p6_necro_male_hth_cast_bloodrush_d:
                case AnimSnoEnum._p6_necro_male_hth_cast_bloodrush_e:
                case AnimSnoEnum._p6_necro_male_hth_cast_bloodrush_f:
                case AnimSnoEnum._p6_necro_female_hth_cast_bloodrush:
                case AnimSnoEnum._p6_necro_female_hth_cast_bloodrush_b:
                case AnimSnoEnum._p6_necro_female_hth_cast_bloodrush_c:
                case AnimSnoEnum._p6_necro_female_hth_cast_bloodrush_d:
                case AnimSnoEnum._p6_necro_female_hth_cast_bloodrush_e:
                case AnimSnoEnum._p6_necro_female_hth_cast_bloodrush_f:
                case AnimSnoEnum._p6_necro_male_hth_cast_bloodrush_f_wipeout:
                    return true;
                default: return false;
            }
        }

        private bool TryLandingRefresh(int tick)
        {
            if (_landingUntil == 0) return false;
            if (tick > _landingUntil || !AutoSnapEnabled || !AutoSiphonEnabled || !LateRefreshAssist
                || !_siphonKeyKnown || _siphonKey == _lanceKey || _movementEscapeLatched
                || IsPlayerRunning() || IsMovementDisengageActive() || IsManualCursorOverrideActive(tick)
                || IsActionPhysicallyDown(_siphonKey) || (!RgAutoSnapSiphonAssist && BossAlive()))
            {
                _landingUntil = 0;
                return false;
            }
            int stacks;
            float seconds;
            if (_spaceActive && IsBuffActive(_snoLandOfTheDead) && !NeedRecoverySiphon(tick)
                && TryGetPowerShift(out stacks, out seconds) && stacks >= GetActivePowerShiftTarget()
                && seconds * 1000f > GetActiveLateRefreshWindowMs())
            {
                _landingUntil = 0;
                return false;
            }
            IMonster focus = GetManualJuggerLockTarget();
            if (!IsAliveTarget(focus)) focus = GetManualSiphonTargetFallback();
            if (!_trashMode && _spaceActive && tick<=_returnUntil)
            {
                var priority=_guardian ?? FindAliveMonsterByAcdId(_returnElite);
                if (IsAliveTarget(priority) && !IsShieldingActive(priority) && SafeDistance(priority)<=50)
                {
                    focus=priority;
                    if (IsPostTeleportSelectionStale(priority.AcdId,tick) ||
                        (!IsActuallySelectedTarget(priority.AcdId) && !BlockerAtAim(priority,Hud.Game.SelectedMonster2,tick)))
                    {
                        TrySnap(priority,tick);
                        return true;
                    }
                }
            }
            // A move is only a probe. Consume this request on an actual press.
            return TryNearbyChannel(focus, tick, true, true);
        }

        private bool TryEmergencyRefresh(int tick)
        {
            if (!AutoSnapEnabled || !AutoSiphonEnabled || !LateRefreshAssist || !_siphonKeyKnown
                || _movementEscapeLatched || _siphonKey == _lanceKey) return false;
            int stacks;
            float left;
            if (!TryGetPowerShift(out stacks, out left) || stacks <= 0 || left <= 0
                || left * 1000 > GetActiveLateRefreshWindowMs()
                || (!RgAutoSnapSiphonAssist && BossAlive())) return false;
            IMonster focus = GetManualJuggerLockTarget();
            if (!IsAliveTarget(focus)) focus = GetManualSiphonTargetFallback();
            return TryNearbyChannel(focus, tick, true);
        }

        // A covered elite can be a secondary beam. Keep the input down while checking
        // small offsets inside the projected base; never re-click to run a probe.
        private bool CorePoint(IMonster leader,int step,out float x,out float y)
        {
            x=y=0;
            var p=leader.FloorCoordinate.ToScreenCoordinate(true,true);
            if (p==null) return false;
            float rx,ry;
            ProjectGroundRadius(leader,p.X,p.Y,out rx,out ry);
            x=p.X+Math.Min(14f,rx*0.35f)*(step==1 ? -1 : step==3 ? 1 : 0);
            y=p.Y-Math.Min(16f,ry*(step==2 ? 0.70f : 0.28f));
            return IsAutoSnapHoverPoint(x,y) && !IsInsideSiphonClickDangerUi((int)Math.Round(x),(int)Math.Round(y));
        }

        private bool TryCoreChannel(IMonster leader,int tick)
        {
            float x,y;
            if (!CorePoint(leader,0,out x,out y) || (IsMouseSiphonAction() && ForceStandstillVirtualKey==0)) return false;
            if (!IsCursorAtPoint(x,y,16f))
                return SafeMouseMove(x,y,tick,leader.AcdId);
            if (tick<=_lastPluginCursorMoveTick || !PointerMatchesSample()) return true;
            var hit=Hud.Game.SelectedMonster2;
            if (IsCursorOverClickDangerUi() || (hit!=null &&
                (!IsValidSiphonAnchorTarget(hit,true) || IsShieldingActive(hit) || SafeDistance(hit)>50))) return false;
            return PulseSiphon(tick,0,0,SiphonPulseRate.Channel,leader.AcdId,true);
        }

        private void TrackCoreChannel(IMonster leader,int tick)
        {
            if (IsActuallySelectedTarget(leader.AcdId) && PointerMatchesSample()) return;
            // Follow moving feet every channel review. Only change offset every third review.
            int step=(++_coreProbeStep/3)%4;
            float x,y;
            if (CorePoint(leader,step,out x,out y) && !IsCursorAtPoint(x,y,16f) &&
                SafeMouseMove(x,y,tick,leader.AcdId))
            {
                _channelCursorX=x; _channelCursorY=y;
            }
        }

        private bool CanBorrowHover(int tick)
        {
            int count; float left;
            if (!LateRefreshAssist || !TryGetPowerShift(out count,out left) || count<=0 ||
                left<=0 || left*1000f>GetActiveLateRefreshWindowMs()) return false;
            var hit=Hud.Game.SelectedMonster2;
            return !IsCursorOverClickDangerUi() && IsPreferredSiphonAnchorUsable(hit) &&
                !IsShieldingActive(hit) && !AvoidSiphonAnchor(hit,tick) &&
                !IsPostTeleportSelectionStale(hit.AcdId,tick) && SiphonPath(hit);
        }

        // Only borrow a body actually covering our last elite probe. Never promote it to focus.
        private bool BlockerAtAim(IMonster leader,IMonster hit,int tick)
        {
            if ((!_spaceActive && !ManualAim(tick)) || !AutoSnapEnabled || leader==null || !IsLeader(leader) ||
                hit==null || IsLeader(hit) || IsBossLike(hit) || hit.WorldId!=leader.WorldId ||
                _lanceAimAcd!=leader.AcdId || _lanceAimTick<=0 || tick<=_lanceAimTick ||
                tick-_lanceAimTick>8 || tick<=_lastPluginCursorMoveTick ||
                IsPostTeleportSelectionStale(leader.AcdId,tick) ||
                !IsCursorAtPoint(_lanceAimX,_lanceAimY,CursorNoOpTolerancePxSq) ||
                !PointerMatchesSample() || IsCursorOverClickDangerUi() ||
                !IsValidSiphonAnchorTarget(hit,true) || IsShieldingActive(hit) ||
                SafeDistance(hit)>50f || AvoidSiphonAnchor(hit,tick)) return false;
            return SiphonPath(hit);
        }

        private bool ProbeAnchor(IMonster near,int tick,bool probeLeader,bool allowChannel)
        {
            uint id=near.AcdId;
            // A stale selection cannot start a rescue channel. Let the normal snap settle.
            if (IsPostTeleportSelectionStale(id,tick))
            {
                _probeBody=0;
                TrySnap(near,tick);
                return true;
            }
            if (probeLeader && allowChannel && (!IsMouseSiphonAction() || ForceStandstillVirtualKey!=0)
                && BlockerAtAim(near,Hud.Game.SelectedMonster2,tick)
                && PulseSiphon(tick,0,0,SiphonPulseRate.Channel,id,true))
            {
                _probeBody=0;
                
                return true;
            }
            if (tick < _probeYieldUntil) return false;
            if (_probeBody != id || tick<_probeSince || tick-_probeSince>18)
            {
                _probeBody = id;
                _probeSince = tick;
            }
            else if (tick - _probeSince >= 6)
            {
                if (probeLeader && allowChannel && tick-_probeSince<15)
                {
                    var hit=Hud.Game.SelectedMonster2;
                    if ((_spaceActive || ManualAim(tick)) && hit!=null && !SameMonster(hit,near) && _manualJuggerLockAcdId==0 &&
                        !IsBossLike(near) && near.AcdId!=_remoteSiphonTargetAcdId &&
                        LeaderAccess(hit,tick)==AnchorStatus.Eligible)
                        return PulseSiphon(tick,0,0,SiphonPulseRate.Channel,hit.AcdId);
                    if ((_spaceActive || ManualAim(tick)) && TryCoreChannel(near,tick)) return true;
                }
                if (probeLeader && tick-_probeSince<12) { TrySnap(near,tick); return true; }
                // Bound attempts on an occluded body. Give normal targeting a turn.
                NoteMiss(id,tick,true);
                _probeBody = 0;
                _probeYieldUntil = tick + 2;
                return false;
            }
            if (!probeLeader) return TryMoveToSafeSiphonPulseTarget(near,tick);
            TrySnap(near,tick);
            return true;
        }

        private bool TryNearbyChannel(IMonster focus, int tick, bool urgent = false, bool landing = false)
        {
            if (!AutoSiphonEnabled || !AutoSnapEnabled || !_siphonKeyKnown
                || IsManualCursorOverrideActive(tick) || IsMovementDisengageActive()) return false;
            long startTime=Stopwatch.GetTimestamp();
            bool rescueOnly=startTime<_siphonNextDown && !ManualResumeWindow(startTime);
            if (!CanStartSiphonPulse(tick,rescueOnly ? SiphonPulseRate.RefreshOneShot : SiphonPulseRate.Channel,startTime)) return false;
            int stacks;
            float seconds = 0;
            bool lanceReady = !NeedRecoverySiphon(tick) && (IsBuffActive(_snoLandOfTheDead) || CorpsesAvailable(tick))
                && TryGetPowerShift(out stacks, out seconds) && stacks >= GetActivePowerShiftTarget();
            if (lanceReady && (!LateRefreshAssist || seconds <= 0 || (!landing && seconds * 1000 > GetActiveLateRefreshWindowMs()))) return false;
            // A fresh timer cannot gain enough to acknowledge another one-shot.
            if (landing && lanceReady && seconds >= 2.6f)
            {
                _landingUntil = 0;
                return false;
            }
            if (rescueOnly)
            {
                int count; float left;
                if (!LateRefreshAssist || !TryGetPowerShift(out count,out left) || count<=0 ||
                    !(left>0 && left*1000<=GetActiveLateRefreshWindowMs())) return false;
            }
            if (_trashMode) focus=_densityTarget;
            var leader=SiphonLeader(tick,focus);

            bool probeLeader=leader!=null;
            if (probeLeader) focus=leader;
            if (!_trashMode && !_spaceActive && !urgent && !rescueOnly && _manualJuggerLockAcdId==0 && !IsBossLike(focus) &&
                (leader==null || leader.AcdId!=_remoteSiphonTargetAcdId))
            {
                var hit=Hud.Game.SelectedMonster2;
                if (IsAliveTarget(hit) && IsLeader(hit) && !IsJuggernautPack(hit) && IsPreferredSiphonAnchorUsable(hit) &&
                    !AvoidSiphonAnchor(hit,tick) && !IsShieldingActive(hit) &&
                    IsWithinPestilenceTargetRange(hit) && !IsPostTeleportSelectionStale(hit.AcdId,tick) &&
                    (focus==null || !IsLeader(focus) || AvoidSiphonAnchor(focus,tick) || IsAdjacentEligibleHover(focus,hit,tick)) && SiphonPath(hit))
                {
                    focus=leader=hit; probeLeader=true;
                    urgent=true;
                }
            }
            bool preferred = IsAliveTarget(focus) && !AvoidSiphonAnchor(focus, tick)
                && IsActuallySelectedTarget(GetMonsterAcdId(focus)) && IsPreferredSiphonAnchorUsable(focus)
                && !IsShieldingActive(focus) && !IsPostTeleportSelectionStale(GetMonsterAcdId(focus), tick);
            bool manualFallback=!_spaceActive && !_trashMode && IsAliveTarget(focus) &&
                (IsShieldingActive(focus) || AvoidSiphonAnchor(focus,tick));
            bool manualRecovery=!_spaceActive && !_trashMode && !probeLeader && !lanceReady && !rescueOnly && ManualAim(tick);
            if (manualRecovery && !manualFallback && IsAliveTarget(focus) &&
                (SafeDistance(focus)>50 || !SiphonPath(focus))) manualFallback=true;
            if (manualFallback) preferred=false;
            if (!_spaceActive && !_trashMode && !probeLeader && !lanceReady && !rescueOnly &&
                ManualAim(tick) && ConfirmedHit(Hud.Game.SelectedMonster2,tick))
            {
                var hit=Hud.Game.SelectedMonster2;
                if (PulseSiphon(tick,0,0,SiphonPulseRate.Channel,hit.AcdId))
                {
                    _rescueManualAtStart=_manualJuggerLockAcdId;
                    _rescueFocus=GetMonsterAcdId(focus);
                    _returnWhenNear=manualFallback;
                    ClearLateRefreshIntent();
                    return true;
                }
            }
            if (preferred && !urgent && !_spaceActive && !probeLeader) return false;
            if (!_spaceActive && !probeLeader && !manualFallback && !preferred && !urgent && IsAliveTarget(focus) && !AvoidSiphonAnchor(focus, tick)
                && _probeBody == 0 && _lastSnapAttemptAcd != GetMonsterAcdId(focus)) return false;
            // The fallback never competes with a usable leader, even during the
            // post-Rush refresh. Minions may sustain recovery only without a leader.
            if (_spaceActive && !probeLeader && preferred &&
                (IsLeader(focus) || IsBossLike(focus) || !SiphonPath(focus))) preferred=false;
            IMonster near=_trashMode ? (DensityMob(focus) ? focus : null) :
                leader ?? (preferred ? focus : NearbySiphonAnchor(focus,tick));
                if (near==null && manualRecovery && !manualFallback && IsAliveTarget(focus) &&
                    SafeDistance(focus)<=50 && ReachableAnchor(focus,tick) && SiphonPath(focus)) near=focus;
            if (near==null) return false;
            uint id = GetMonsterAcdId(near);
            if (!IsActuallySelectedTarget(id) || IsCursorOverClickDangerUi() || IsPostTeleportSelectionStale(id,tick))
            {
                if (!probeLeader || !CanBorrowHover(tick))
                    return ProbeAnchor(near,tick,probeLeader,!lanceReady && !rescueOnly);
                rescueOnly=true;
            }
            _probeBody = 0;
            if (lanceReady || rescueOnly)
            {
                bool lotd = IsBuffActive(_snoLandOfTheDead);
                if (!PulseSiphon(tick, MsToTicks(MaintainPulseMs), GetLateRefreshDownTicks(lotd), SiphonPulseRate.RefreshOneShot)) return false;
                _lateRefreshPulseConsumed = true;
                ClearLateRefreshIntent();
                return true;
            }
            if (!PulseSiphon(tick, 0, 0, SiphonPulseRate.Channel, id)) return false;
            ClearLateRefreshIntent();
            // A pre-existing manual lock is the Lance destination, not a request
            // to interrupt this temporary healing channel on every collection.
            _rescueManualAtStart = _manualJuggerLockAcdId;
            _rescueFocus = preferred ? 0 : GetMonsterAcdId(focus);
            _returnWhenNear=manualFallback;
            if (_rescueFocus != 0) _lastSiphonTargetAcdId = _rescueFocus;
            return true;
        }

        private bool TryPrepareUrgentLateRefreshAnchor(IMonster preferredTarget, int tick)
        {
            if (AutoSnapEnabled && IsAliveTarget(preferredTarget) && (AvoidSiphonAnchor(preferredTarget, tick) || IsShieldingActive(preferredTarget))
                && !_movementEscapeLatched && !IsManualCursorOverrideActive(tick) && tick > _movementDisengageUntilTick)
            {
                IMonster near = NearbySiphonAnchor(preferredTarget, tick);
                if (near != null)
                {
                    if (!IsActuallySelectedTarget(GetMonsterAcdId(near)) || IsCursorOverClickDangerUi())
                        TryMoveToSafeSiphonPulseTarget(near, tick);
                    return IsActuallySelectedTarget(GetMonsterAcdId(near)) && !IsCursorOverClickDangerUi();
                }
                else if (!_spaceActive)
                {
                    return false;
                }
            }
            if (!IsMouseSiphonAction())
                return true;

            if (_movementEscapeLatched || IsManualCursorOverrideActive(tick) || tick <= _movementDisengageUntilTick)
                return IsCursorOnValidSiphonAnchor() && !IsCursorOverClickDangerUi();

            IMonster selected = null;
            try { selected = Hud.Game.SelectedMonster2; } catch { }

            if (!IsCursorOverClickDangerUi() && IsPreferredSiphonAnchorUsable(selected))
            {
                RememberEngagementFocus(selected, tick);
                _lastSiphonTargetAcdId = GetMonsterAcdId(selected);
                return true;
            }

            IMonster anchor = PickSiphonAnchorTarget(
                IsValidSiphonAnchorTarget(preferredTarget, true)
                    ? preferredTarget
                    : GetSafeSiphonPulseTarget());
            if (!IsValidSiphonAnchorTarget(anchor, true))
                return false;

            if (!IsCursorOverClickDangerUi() && SameMonster(selected, anchor))
            {
                _lastSiphonTargetAcdId = GetMonsterAcdId(anchor);
                return true;
            }

            if (TryMoveToSafeSiphonPulseTarget(anchor, tick))
            {
                _lastSiphonTargetAcdId = GetMonsterAcdId(anchor);
                return !IsCursorOverClickDangerUi();
            }

            return TryMoveToAlternateSafeSiphonPulseTarget(anchor, tick)
                && !IsCursorOverClickDangerUi();
        }

        private IMonster GetManualSiphonTargetFallback()
        {
            if (_trashMode) return _densityTarget;
            IMonster focus = GetEngagementFocusTarget(SafeGameTick());
            if (IsAliveTarget(focus))
                return focus;

            try
            {
                if (_lockedTargetAcdId != 0)
                {
                    var locked = FindAliveMonsterByAcdId(_lockedTargetAcdId);
                    if (IsAliveTarget(locked) && !IsJuggernautPack(locked) && !IsInvulnerable(locked) && !IsIllusionOrClone(locked))
                        return locked;
                }
            }
            catch { }

            try
            {
                var selected = Hud.Game.SelectedMonster2;
                if (IsAliveTarget(selected))
                {
                    if (IsBossLike(selected))
                        return selected;

                    if (!IsInvulnerable(selected) && !IsIllusionOrClone(selected))
                    {
                        if (IsLeader(selected))
                            return selected;

                        if (!AnyValidLeaderCandidateExists())
                        {
                            if (IsEliteMinionLike(selected))
                                return selected;

                            if (IncludeTrashTargets && SafeDistance(selected) <= PestiPick() + HitboxRangeBonus(selected))
                                return selected;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private bool IsCorpseLanceRicochetRune()
        {
            return _corpseLanceRicochet;
        }

        private int GetActiveLateRefreshWindowMs()
        {
            int normal = IsCorpseLanceRicochetRune() ? RicochetLateRefreshWindowMs : LateRefreshWindowMsDefault;
            // Give a delayed acknowledgement more room without adding another press.
            return Math.Max(normal, Math.Min(1350, 850 + (int)Hud.Game.CurrentLatency));
        }

        private int GetActiveProactiveRefreshWindowMs()
        {
            return Math.Max(GetActiveLateRefreshWindowMs(),
                IsCorpseLanceRicochetRune() ? RicochetProactiveRefreshWindowMs : ProactiveRefreshWindowMs);
        }

        private int GetFirstEngageSiphonDelayTicks()
        {
            return IsCorpseLanceRicochetRune() ? RicochetFirstEngageSiphonDelayTicks : FirstEngageSiphonDelayTicks;
        }

        private bool ShouldQueueInitialLateRefresh(bool newLanceEngagement, bool manualSiphonDown)
        {
            if (!newLanceEngagement || manualSiphonDown || _engageRefreshConsumed || _pulseActive)
                return false;

            if (!AutoSiphonEnabled || !LateRefreshAssist || !_siphonKeyKnown)
                return false;

            int stacks;
            float timeLeft;
            if (!TryGetPowerShift(out stacks, out timeLeft) || stacks <= 0 || timeLeft <= 0f)
                return false;

            float timeLeftMs = timeLeft * 1000f;
            if (IsCorpseLanceRicochetRune() && timeLeftMs <= GetActiveLateRefreshWindowMs())
                return false;

            return timeLeftMs <= GetActiveProactiveRefreshWindowMs();
        }

        private void QueueLateRefreshIntent(int tick, bool fromEngage)
        {
            if (_lateRefreshIntentActive)
                return;

            int stacks;
            float timeLeft;
            if (!TryGetPowerShift(out stacks, out timeLeft) || stacks <= 0 || timeLeft <= 0f || (timeLeft * 1000f) > GetActiveProactiveRefreshWindowMs())
                return;

            _lateRefreshIntentActive = true;
            _lateRefreshIntentFromEngage = fromEngage;
            _lateRefreshIntentReadyTick = tick + (fromEngage ? GetFirstEngageSiphonDelayTicks() : 0);
            _lateRefreshIntentExpireTick = tick + LateRefreshIntentExpireTicks;
            _lateRefreshIntentAttempts = 0;
            _lateRefreshIntentNextAttemptTick = _lateRefreshIntentReadyTick;
            _lateRefreshIntentStartTimeLeft = timeLeft;
        }

        private bool TryRunLateRefreshIntent(int tick)
        {
            if (!_lateRefreshIntentActive)
                return false;

            int stacks;
            float timeLeft;
            bool havePowerShift = TryGetPowerShift(out stacks, out timeLeft);

            if (!havePowerShift || stacks <= 0 || timeLeft <= 0f
                || (timeLeft * 1000f) > GetActiveProactiveRefreshWindowMs()
                || timeLeft > _lateRefreshIntentStartTimeLeft + LateRefreshIntentRefreshGainSeconds)
            {
                if (_lateRefreshIntentFromEngage)
                    _engageRefreshConsumed = true;

                ClearLateRefreshIntent();
                return false;
            }

            if (!AutoSiphonEnabled || !LateRefreshAssist || (!IsBuffActive(_snoLandOfTheDead) && !CorpsesAvailable(tick)))
            {
                ClearLateRefreshIntent();
                return false;
            }

            IMonster target = FindLateRefreshIntentTarget(tick);
            bool hasTarget = IsAliveTarget(target);
            bool lotdActive = IsBuffActive(_snoLandOfTheDead);

            if (tick > _lateRefreshIntentExpireTick || (!hasTarget && _lateRefreshIntentAttempts >= LateRefreshIntentMaxAttempts))
            {
                if (_lateRefreshIntentFromEngage)
                    _engageRefreshConsumed = true;

                ClearLateRefreshIntent();
                return false;
            }

            // A cooling-down refresh must not monopolize Lance hover acquisition.
            if (!CanStartSiphonPulse(tick, SiphonPulseRate.RefreshOneShot, Stopwatch.GetTimestamp()))
                return false;
            if (tick < _lateRefreshIntentReadyTick || _pulseActive)
                return false;

            if (!hasTarget)
            {
                if (tick >= _lateRefreshIntentNextAttemptTick)
                {
                    IMonster reacquired;
                    TryAcquireHoverForAutoSiphon(tick, out reacquired);
                    if (IsAliveTarget(reacquired))
                    {
                        target = reacquired;
                        hasTarget = true;
                    }
                    _lateRefreshIntentNextAttemptTick = tick + LateRefreshIntentRetryTicks;
                }

                if (!hasTarget)
                    return false;
            }

            ClearNoTargetAnchorLimiter(true);
            _lateRefreshIntentNextAttemptTick = 0;

            bool urgent = (timeLeft * 1000f) <= GetActiveLateRefreshWindowMs();
            bool anchorReady;
            if (urgent || (AutoSnapEnabled && AvoidSiphonAnchor(target, tick)))
            {
                // In the danger window, accept any legal current/fallback target and
                // move directly to it. Do not spend the remaining timer on probe scans.
                anchorReady = TryPrepareUrgentLateRefreshAnchor(target, tick);
            }
            else
            {
                if (AutoSnapEnabled)
                    TrySnap(target, tick);
                anchorReady = EnsureSiphonPulseAnchor(target, tick);
            }

            if (!anchorReady)
                return false;

            int refreshIntervalTicks = _lateRefreshIntentAttempts <= 0
                ? MsToTicks(lotdActive ? LotdBuildPulseMs : BuildPulseMs)
                : MsToTicks(MaintainPulseMs);

            if (PulseSiphon(tick, refreshIntervalTicks, GetLateRefreshDownTicks(lotdActive), SiphonPulseRate.RefreshOneShot))
            {
                _lateRefreshIntentAttempts++;
                _lateRefreshIntentNextAttemptTick = tick + Math.Max(LateRefreshIntentRetryTicks, refreshIntervalTicks);

                uint acd = GetMonsterAcdId(target);
                if (acd != 0)
                    _lastSiphonTargetAcdId = acd;
            }

            return true;
        }

        private IMonster FindLateRefreshIntentTarget(int tick)
        {
            IMonster target = GetManualJuggerLockTarget();
            if (IsAliveTarget(target)) return target;

            if (RgAutoSnapSiphonAssist)
            {
                target = FindRiftGuardianTarget();
                if (IsAliveTarget(target)) return target;
            }

            target = GetManualSiphonTargetFallback();
            if (IsAliveTarget(target))
                return target;

            if (AutoSnapEnabled && (!BossAlive() || RgAutoSnapSiphonAssist))
            {
                target = AcquireTarget(tick);
                if (IsAliveTarget(target))
                    return target;

                try
                {
                    target = FindNearestOnScreenPreferred(Hud.Game.AliveMonsters);
                    if (IsAliveTarget(target))
                        return target;
                }
                catch { }
            }

            return null;
        }

        private void ClearLateRefreshIntent()
        {
            _lateRefreshIntentActive = false;
            _lateRefreshIntentFromEngage = false;
            _lateRefreshIntentReadyTick = 0;
            _lateRefreshIntentExpireTick = 0;
            _lateRefreshIntentAttempts = 0;
            _lateRefreshIntentNextAttemptTick = 0;
            _lateRefreshIntentStartTimeLeft = 0f;
        }

        private int GetLateRefreshDownTicks(bool lotdActive)
        {
            if (lotdActive)
                return LotdPulseDownTicks;

            return IsCorpseLanceRicochetRune() ? RicochetLateRefreshDownTicks : LateRefreshDownTicks;
        }

        private bool TryGetPowerShift(out int stacksOut, out float timeLeftOut)
        {
            stacksOut = 0;
            timeLeftOut = 0f;

            try
            {
                var buff = Hud.Game.Me.Powers.GetBuff(_snoSiphonBlood);
                if (buff == null || !buff.Active)
                    return false;

                var counts = buff.IconCounts;
                var times = buff.TimeLeftSeconds;

                if (counts != null && counts.Length > PowerShiftBuffIconIndex && counts[PowerShiftBuffIconIndex] > 0)
                {
                    stacksOut = counts[PowerShiftBuffIconIndex];
                    if (times != null && times.Length > PowerShiftBuffIconIndex && times[PowerShiftBuffIconIndex] > 0d)
                        timeLeftOut = (float)times[PowerShiftBuffIconIndex];

                    return true;
                }

                return false;
            }
            catch { return false; }
        }

        private bool ShouldDoProactiveRefresh(int tick, uint currentTargetAcdId, bool targetChanged, bool newLanceEngagement, bool havePowerShift, int stacks, float timeLeft, bool lotdActive)
        {
            if (!LateRefreshAssist || !havePowerShift || stacks <= 0 || timeLeft <= 0f)
                return false;

            float timeLeftMs = timeLeft * 1000f;
            if (timeLeftMs > GetActiveProactiveRefreshWindowMs())
                return false;

            if (IsCorpseLanceRicochetRune() && timeLeftMs <= GetActiveLateRefreshWindowMs())
                return false;

            if (newLanceEngagement)
            {
                if (_engageRefreshConsumed)
                    return false;

                QueueLateRefreshIntent(tick, true);
                return _lateRefreshIntentActive;
            }

            if (!_lateRefreshIntentActive && (timeLeft * 1000f) <= GetActiveLateRefreshWindowMs())
            {
                QueueLateRefreshIntent(tick, false);
                return _lateRefreshIntentActive;
            }

            if (targetChanged && currentTargetAcdId != 0 && _targetSwitchRefreshAcdId != currentTargetAcdId)
            {
                _targetSwitchRefreshAcdId = currentTargetAcdId;
                QueueLateRefreshIntent(tick, false);
                return _lateRefreshIntentActive;
            }

            return false;
        }

        private uint GetMonsterAcdId(IMonster monster)
        {
            try { return monster != null ? monster.AcdId : 0u; }
            catch { return 0u; }
        }

        private bool IsBuffActive(uint sno)
        {
            try { return Hud.Game.Me.Powers.BuffIsActive(sno); }
            catch { return false; }
        }

        private void ResetLateRefreshSinglePulseGate(bool havePowerShift, int stacks, float timeLeft)
        {
            if (!havePowerShift || stacks <= 0 || timeLeft <= 0f || (timeLeft * 1000f) > GetActiveLateRefreshWindowMs())
                _lateRefreshPulseConsumed = false;
        }

        private bool CorpsesAvailable(int tick,bool fresh=false)
        {
            if (!fresh && _lastCorpseScanTick > 0 && tick>=_lastCorpseScanTick &&
                tick - _lastCorpseScanTick < (!_spaceActive && _cachedCorpsesAvailable ? 3 : CorpseScanIntervalTicks))
                return _cachedCorpsesAvailable;

            _lastCorpseScanTick = tick;
            _cachedCorpsesAvailable = false;

            try
            {
                foreach (var actor in Hud.Game.Actors)
                {
                    if (actor == null || actor.SnoActor == null)
                        continue;

                    if (actor.WorldId!=Hud.Game.Me.WorldId || actor.IsDisabled ||
                        actor.SnoActor.Sno != ActorSnoEnum._p6_necro_corpse_flesh)
                        continue;

                    if (actor.CentralXyDistanceToMe <= CorpseScanRangeYards && actor.IsOnScreen)
                    {
                        _cachedCorpsesAvailable = true;
                        break;
                    }
                }
            }
            catch { if (fresh) _cachedCorpsesAvailable = true; }

            return _cachedCorpsesAvailable;
        }

        #endregion

        #region Targeting

        private IMonster AcquireTarget(int tick)
        {
            IMonster forced = GetManualJuggerLockTarget();
            if (IsAliveTarget(forced))
                return forced;

            if (!_spaceActive && !_trashMode && _remoteSiphonTargetAcdId!=0 && !BossAlive())
            {
                var peer=SharedSiphonLeader(tick);
                if (peer!=null) return peer;
            }
            IMonster pendingHover = GetPendingPulseHoverTarget(tick);
            if (IsAliveTarget(pendingHover))
            {
                PrepareImmediateRetarget(pendingHover, tick);
                return pendingHover;
            }

            if (BossAlive())
            {
                IMonster boss = RgAutoSnapSiphonAssist ? FindRiftGuardianTarget() : null;
                if (IsAliveTarget(boss))
                    return boss;

                _lockedTargetAcdId = 0;
                _lockedTargetKeepUntilTick = 0;
                _returnToRareAcdId = 0;
                _snapPhaseAcdId = 0;
                _snapPhase = 0;
                return null;
            }

            // Resolve leaders and elite-pack members before trash.
            IMonster picked = PickTarget(tick);
            if (IsAliveTarget(picked))
            {
                IMonster selectedBeforePick = null;
                try { selectedBeforePick = Hud.Game.SelectedMonster2; } catch { }
                if (ShouldForceTargetTurnover(selectedBeforePick, picked, tick))
                    PrepareImmediateRetarget(picked, tick);
                LockTarget(picked, tick);
                return picked;
            }

            if (AnyElitePackCandidateExists())
            {
                // Recover to a visible elite-like target instead of falling through to trash.
                IMonster preferred = null;
                try { preferred = FindNearestOnScreenPreferred(Hud.Game.AliveMonsters); } catch { }
                if (IsAliveTarget(preferred) && (IsLeader(preferred) || IsEliteMinionLike(preferred)))
                {
                    IMonster selectedBeforePreferred = null;
                    try { selectedBeforePreferred = Hud.Game.SelectedMonster2; } catch { }
                    if (ShouldForceTargetTurnover(selectedBeforePreferred, preferred, tick))
                        PrepareImmediateRetarget(preferred, tick);
                    LockTarget(preferred, tick);
                    return preferred;
                }
            }

            IMonster selected = null;
            try { selected = Hud.Game.SelectedMonster2; } catch { }

            if (IsBossLike(selected))
            {
                LockTarget(selected, tick);
                return selected;
            }

            if (tick >= _lockedTargetKeepUntilTick)
            {
                _lockedTargetAcdId = 0;
                _lockedTargetKeepUntilTick = 0;
            }
            return null;
        }



        private enum CircleTeleportStage
        {
            Idle,
            Aiming,
            Casting,
            WaitingForTeleport,
        }

        private enum MobilityCircleKind
        {
            Oculus = 0,
            TriuneDamage = 1,
            TriuneCooldown = 2,
            None = 99,
        }

        private struct MobilityCircleCandidate
        {
            public IActor Actor;
            public IWorldCoordinate Center;
            public IMonster CombatTarget;
            public MobilityCircleKind Kind;
            public float PlayerDistance;
            public float TargetDistance;
            public float RemainingSeconds;
            public bool PlayerInside;
        }

        private static bool HasAssistAffix(IMonster monster, MonsterAffix affix)
        {
            if (monster == null) return false;
            var direct = monster.AffixSnoList;
            if (direct != null)
                foreach (var entry in direct)
                    if (entry != null && entry.Affix == affix) return true;
            var pack = monster.Pack;
            if (pack != null && pack.AffixSnoList != null)
                foreach (var entry in pack.AffixSnoList)
                    if (entry != null && entry.Affix == affix) return true;
            return false;
        }
        private static bool IsAssistBridgeSwitch(ActorSnoEnum sno)
        {
            return sno==ActorSnoEnum._a3dun_keep_bridge_switch || sno==ActorSnoEnum._a3dun_keep_bridge_switch_b;
        }

        private static bool IsAssistBridgeSpan(ActorSnoEnum sno)
        {
            return sno==ActorSnoEnum._a3dun_keep_bridge || sno==ActorSnoEnum._x1_westm_bridge
                || sno==ActorSnoEnum._x1_westm_bridge_scoundrel || sno==ActorSnoEnum._a3dun_keep_bridge_icy;
        }

        private static bool IsAssistBridge(ActorSnoEnum sno)
        {
            return IsAssistBridgeSpan(sno) || IsAssistBridgeSwitch(sno) || sno==ActorSnoEnum._a3dun_keep_siegetowerdoor_a;
        }

        private IActor FindAssistBridgeControl(IActor barrier)
        {
            IActor control=null;
            var span=barrier.FloorCoordinate;
            foreach(var actor in Hud.Game.Actors)
            {
                if(actor?.SnoActor==null || !IsAssistBridgeSwitch(actor.SnoActor.Sno)
                    || actor.WorldId!=barrier.WorldId || !actor.IsClickable || !IsAssistClosedDoor(actor)
                    || span.XYDistanceTo(actor.FloorCoordinate)>10 || Math.Abs(span.Z-actor.FloorCoordinate.Z)>3)continue;
                if(control!=null)return null;
                control=actor;
            }
            return control;
        }
        private static readonly HashSet<ActorSnoEnum> AssistDoorBlacklist = new HashSet<ActorSnoEnum>
        {
            // Projectile-only sand screen; walking and Dash pass through it.
            ActorSnoEnum._a2dun_zolt_sand_wall, // 3048
            ActorSnoEnum._cald_merchant_cart,
            ActorSnoEnum._a2dun_cald_exit_gate,
            ActorSnoEnum._a2dunswr_gates_causeway_gates_non_op,
            ActorSnoEnum._a2dun_cald_belial_acid_attack,
            ActorSnoEnum._a2dun_cald_belial_room_gate_a,
            ActorSnoEnum._trout_cultists_summoning_portal_b,
            ActorSnoEnum._caout_target_dummy,
            ActorSnoEnum._start_location_team_0,
            ActorSnoEnum._a3dun_crater_st_demon_chainpylon_fire_azmodan,
            ActorSnoEnum._a3dun_keep_bridge,
            ActorSnoEnum._a3dun_rmpt_frozendoor_a,
            ActorSnoEnum._catapult_a3dunkeep_warmachines_snow_firing,
            ActorSnoEnum._x1_crusader_trebuchet_pending_tar,
            ActorSnoEnum._event_1000monster_portal,
            ActorSnoEnum._a2dun_zolt_sandbridgebase_bossfight,
            ActorSnoEnum._px_highlands_camp_resurgentcult_portal,
            ActorSnoEnum._x1_bog_catacombsportal_beaconloc,
            ActorSnoEnum._x1_malthael_boss_orb_collapse,
            ActorSnoEnum._caout_oasis_mine_entrance_a,
            ActorSnoEnum._trout_leor_painting,
            ActorSnoEnum._a4dun_sigil_room_platform_a,
            ActorSnoEnum._a3dun_rmpt_catapult_follower_event_gate,
            ActorSnoEnum._a1dun_leor_jail_door_superlocked_a_fake,
            ActorSnoEnum._cos_pet_mimic_01,
            ActorSnoEnum._shoulderpads_norm_base_flippy,
            ActorSnoEnum._x1_abattoir_barricade_solid,
            ActorSnoEnum._x1_fortress_floatrubble_a,
            ActorSnoEnum._a3dun_keep_barrel_snow_no_skirt,
            ActorSnoEnum._x1_fortress_crystal_prison_shield,
            ActorSnoEnum._x1_westm_railing_a_01_piece1,
            ActorSnoEnum._x1_pand_hexmaze_corpse,
            ActorSnoEnum._dh_companion_runec,
            ActorSnoEnum._loottype2_tristramvillager_male_c_corpse_01,
            ActorSnoEnum._uber_bossworld3_st_demon_chainpylon_fire_azmodan,
            ActorSnoEnum._trdun_crypt_skeleton_king_throne_parts,
            ActorSnoEnum._double_crane_a_caout_miningevent_chest_minievent,
            ActorSnoEnum._p6_church_bloodchannel_a,
            ActorSnoEnum._a4dun_sigil_tile_invis_wall,
            ActorSnoEnum._p1_tgoblin_gate,
            ActorSnoEnum._p1_tgoblin_vault_door,
            ActorSnoEnum._x1_urzael_soundspawner,
            ActorSnoEnum._x1_urzael_soundspawner_02,
            ActorSnoEnum._x1_urzael_soundspawner_03,
            ActorSnoEnum._x1_urzael_soundspawner_04,
            ActorSnoEnum._x1_westm_ex,
            ActorSnoEnum._trout_cath_entrance_door,
            // Vision scenery is not an openable door.
            ActorSnoEnum._p76_trout_oldtristram_exit_gate,
            ActorSnoEnum._x1_westm_shacklebar,
            ActorSnoEnum._x1_westm_shacklebar_b,
            ActorSnoEnum._x1_westm_stock,
        };

        private static bool IsAssistBreakableDoor(IActor actor)
        {
            if (actor == null || actor.SnoActor == null || actor.SnoActor.Type != ActorType.Gizmo) return false;
            var sno = actor.SnoActor.Sno;
            return actor.GizmoType == GizmoType.BreakableDoor
                || sno == ActorSnoEnum._a3dun_keep_door_destructable
                || sno == ActorSnoEnum._p4_ruins_frost_breakable_door
                || sno == ActorSnoEnum._trdun_cath_wooddoor_a_barricaded
                || sno == ActorSnoEnum._trdun_cath_barricade_a
                || sno == ActorSnoEnum._a1dun_leor_jail_door_breakable_a
                || sno == ActorSnoEnum._p1_cesspools_door_breakable
                || sno == ActorSnoEnum._cemetary_gate_trout_wilderness_no_lock;
        }

        private bool IsAssistVisionWorld()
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

        private bool IsAssistClosedDoor(IActor actor)
        {
            if (actor == null || actor.SnoActor == null || actor.SnoActor.Type != ActorType.Gizmo
                || actor.IsDisabled || actor.IsOperated
                || actor.WorldId != Hud.Game.Me.WorldId || !ValidTravelPoint(actor.FloorCoordinate)
                || actor.SnoActor.Kind == ActorKind.Shrine
                || actor.SnoActor.Kind == ActorKind.Portal) return false;
            if(AssistDoorBlacklist.Contains(actor.SnoActor.Sno)
                && !(actor.SnoActor.Sno==ActorSnoEnum._a3dun_keep_bridge
                    && (actor.IsClickable || FindAssistBridgeControl(actor)!=null)))return false;
            // Vision layouts contain scenery doors; never dispatch door trips there.
            // Use the same native world/area identity rule as AutoLoot.
            if (IsAssistVisionWorld()) return false;
            if (IsAssistBreakableDoor(actor)) return actor.Hitpoints > 0;
            bool namedDoor = actor.GizmoType == GizmoType.Door || actor.GizmoType == GizmoType.Gate;
            return (namedDoor || IsAssistBridge(actor.SnoActor.Sno))
                && actor.GetAttributeValueAsInt(Hud.Sno.Attributes.Door_Locked, 0u, 0) == 0;
        }
        private static bool IsAssistGrotesqueSno(ActorSnoEnum sno)
        {
            switch (sno)
            {
                case ActorSnoEnum._corpulent_a:
                case ActorSnoEnum._corpulent_b:
                case ActorSnoEnum._corpulent_c:
                case ActorSnoEnum._corpulent_d:
                case ActorSnoEnum._corpulent_a_unique_01:
                case ActorSnoEnum._corpulent_a_unique_02:
                case ActorSnoEnum._corpulent_a_unique_03:
                case ActorSnoEnum._corpulent_b_unique_01:
                case ActorSnoEnum._corpulent_c_oasisambush_unique:
                case ActorSnoEnum._corpulent_d_cultistsurvivor_unique:
                case ActorSnoEnum._corpulent_d_unique_spec_01:
                case ActorSnoEnum._corpulent_frost_a: return true;
                default: return false;
            }
        }
        private static bool IsAssistMalletMonster(IMonster monster)
        {
            if(monster==null || monster.SnoActor==null)return false;
            switch(monster.SnoActor.Sno) {
                case ActorSnoEnum._x1_lr_boss_malletdemon:
                case ActorSnoEnum._p73_lr_boss_malletdemon:
                case ActorSnoEnum._p76_lr_boss_malletdemon:
                case ActorSnoEnum._malletdemon_a:
                case ActorSnoEnum._malletdemon_a_unique_01:
                case ActorSnoEnum._malletdemon_a_unique_02:
                case ActorSnoEnum._p2_malletdemon_a_unique_01:
                case ActorSnoEnum._p4_setdung_malletdemon_a_unique:
                case ActorSnoEnum._x1_malletdemon_event_ancientjail: return true;
                default: return false;
            }
        }

        private bool IsAssistMalletSmashing(IMonster monster)
        {
            // The SDK does not refresh ordinary low-priority monster animations.
            return IsAssistMalletMonster(monster) && monster.IsAlive && !monster.IsDisabled
                && monster.WorldId==Hud.Game.Me.WorldId && monster.SnoMonster!=null
                && (monster.IsElite || monster.SnoMonster.Priority>=MonsterPriority.keywarden)
                && monster.Animation==AnimSnoEnum._malletdemon_attack_01
                && (monster.AnimationState==AcdAnimationState.Attacking
                    || monster.AnimationState==AcdAnimationState.Transform
                    || monster.AnimationState==AcdAnimationState.Casting
                    || monster.AnimationState==AcdAnimationState.Channeling);
        }
        private static bool IsAssistArcaneActor(IActor actor)
        {
            if (actor == null || actor.SnoActor == null) return false;
            var sno = actor.SnoActor.Sno;
            return sno == ActorSnoEnum._monsteraffix_arcaneenchanted_petsweep
                || sno == ActorSnoEnum._monsteraffix_arcaneenchanted_petsweep_reverse
                || sno == ActorSnoEnum._arcaneenchanteddummy_spawn
                || sno == ActorSnoEnum._monsteraffix_avenger_arcaneenchanted_petsweep
                || sno == ActorSnoEnum._monsteraffix_avenger_arcaneenchanted_petsweep_reverse
                || sno == ActorSnoEnum._x1_monsteraffix_avenger_arcaneenchanted_dummyspawn;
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
            // The selected native portal can precede both actor collections.
            var hovered=Hud.Game.SelectedActor as IPortal;
            if (hovered!=null) yield return hovered;
            foreach (var portal in Hud.Game.Portals ?? Array.Empty<IPortal>())
                if (portal != null) yield return portal;
            foreach (var portal in TravelActorPortals()) yield return portal;
        }

        private IEnumerable<IPortal> TravelActorPortals()
        {
            foreach (var actor in Hud.Game.Actors ?? Array.Empty<IActor>())
                if (actor is IPortal portal) yield return portal;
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

        // Space delegates targeting, stack upkeep, weaving and Rush recovery to the normal solver.
        public bool SpaceCombatEnabled = true;
        // Optional, expiring preference. The provider owns its thresholds; only Space owns movement.
        public int OrdinaryAvoidanceHp=35,HazardAvoidanceHp=100;
        public Func<IActor,bool> SeasonalGeyser;
        public Func<int,bool,int> SeasonalPhase;
        public Func<int,List<IMonster>,IMonster> SeasonalTrashFocus;
        private IMonster _trashFocus;
        private int _trashReturnTick;
        private bool LeavesTrashFocus(IWorldCoordinate from,IWorldCoordinate to)
        {
            if(!_spaceActive || !_trashMode || _trashFocus==null || to==null) return false;
            var point=_trashFocus.FloorCoordinate;
            if(point==null) return false;
            float next=to.XYDistanceTo(point);
            return next>50 && next>=from.XYDistanceTo(point)-2;
        }
        // Seasonal movement may include Juggernauts without changing attack or CTRL selection.
        private readonly List<IMonster> _seasonElites=new List<IMonster>(12);
        private IWorldCoordinate EliteCenter(IMonster selected)
        {
            var origin=selected.FloorCoordinate;
            if (selected==_guardian || _manualJuggerLockAcdId!=0) return origin;
            float x=0,y=0; int n=1;
            foreach(var m in _seasonElites)
            {
                if(m==null || m.AcdId==selected.AcdId || !CloseRangeElite(m,Hud.Game.Me.FloorCoordinate)) continue;
                var q=m.FloorCoordinate;
                if(q.XYDistanceTo(origin)>12 || Math.Abs(q.Z-origin.Z)>5) continue;
                x+=q.X-origin.X; y+=q.Y-origin.Y; n++;
            }
            return origin.Offset(x/n,y/n,0);
        }
        private int _nextClosePlan;
        private IWorldCoordinate _lastCloseGoal;
        private uint _lastCloseEnemy;
        private IWorldCoordinate _seasonPreview;
        private bool AwayFromSeason(IWorldCoordinate from,IWorldCoordinate pt,int tick)
        {
            if (!_spaceActive || _seasonPreview==null || tick!=_lastAssist || _arcaneRecovery) return false;
            float gap=from.XYDistanceTo(_seasonPreview);
            // A preview reserves mobility. Only a circle already at the goal can help.
            bool veto=pt.XYDistanceTo(_seasonPreview)>Math.Min(5f,gap);
            
            return veto;
        }
        private int _closeDensityNext;
        private uint _closeDensityWorld;
        private IMonster _closeDensityTarget;
        private IWorldCoordinate _closeDensityCenter;
        private int _closeDensityCount;
        private readonly List<IMonster> _closeDensityPool=new List<IMonster>(128);

        private IMonster SeasonalFocus(IWorldCoordinate from,out int cluster)
        {
            cluster=1;
            var forced=GetManualJuggerLockTarget() ?? _guardian;
            if (forced!=null || BossAlive()) return CloseRangeElite(forced,from)?forced:null;
            IMonster best=null;
            float score=float.MinValue;
            foreach(var m in _seasonElites)
            {
                if(!CloseRangeElite(m,from)) continue;
                var c=m.FloorCoordinate;
                int count=1;
                float value=-from.XYDistanceTo(c)+(m==_spaceLeader?6:0);
                foreach(var other in _seasonElites)
                    if(other!=m && CloseRangeElite(other,from) && Math.Abs(other.FloorCoordinate.Z-c.Z)<=5 &&
                        other.FloorCoordinate.XYDistanceTo(c)<=12) count++;
                value+=count*150+(IsJuggernautPack(m)?30:0);
                if(value>score) { best=m;score=value;cluster=count; }
            }
            return best;
        }

        private bool CloseRangeElite(IMonster m,IWorldCoordinate from)
        {
            return IsAliveTarget(m,false) && m.WorldId==Hud.Game.Me.WorldId && m.FloorCoordinate!=null &&
                (IsLeader(m) || IsBossLike(m)) && !IsShieldingActive(m) && !IsInvulnerable(m) &&
                m.AcdId!=_blockedLeader && from.XYDistanceTo(m.FloorCoordinate)<=75;
        }

        private bool CloseRangeTrash(IMonster m,IWorldCoordinate from,int tick)
        {
            return IsAliveTarget(m) && m.WorldId==Hud.Game.Me.WorldId && m.FloorCoordinate!=null &&
                !m.IsElite && !IsLeader(m) && !IsBossLike(m) && !IsEliteMinionLike(m) &&
                m.Rarity!=ActorRarity.RareMinion && !IsShieldingActive(m) && !IsInvulnerable(m) &&
                m.AcdId!=_blockedLeader && !IsSkipped(m,tick) &&
                from.XYDistanceTo(m.FloorCoordinate)<=Math.Min(50f,PestiPick());
        }

        // Separate from CTRL trash mode: a proximity preference must not change combat mode,
        // selection pulses, pack memory, or the existing density-target cache.
        private IWorldCoordinate DensityCentroid(List<IMonster> pool,out int count)
        {
            IWorldCoordinate center=null;
            count=0; int stride=Math.Max(1,(pool.Count+31)/32);
            for(int i=0;i<pool.Count;i+=stride)
            {
                var c=pool[i].FloorCoordinate;
                int n=0; float dx=0,dy=0;
                foreach(var m in pool)
                {
                    var p=m.FloorCoordinate;
                    if(Math.Abs(p.Z-c.Z)>8 || p.XYDistanceTo(c)>20) continue;
                    dx+=p.X-c.X; dy+=p.Y-c.Y; n++;
                }
                if(n<=count) continue;
                count=n; center=c.Offset(dx/n,dy/n,0);
            }
            return center;
        }

        private IMonster CloseRangeDensity(int tick,IWorldCoordinate from)
        {
            uint world=Hud.Game.Me.WorldId;
            if (_closeDensityWorld==world && tick<_closeDensityNext && tick>=_closeDensityNext-9 &&
                (_closeDensityTarget==null ? tick<_closeDensityNext-6 : CloseRangeTrash(_closeDensityTarget,from,tick))) return _closeDensityTarget;
            var old=_closeDensityWorld==world?_closeDensityTarget:null;
            _closeDensityWorld=world; _closeDensityNext=tick+9;
            _closeDensityTarget=null;
            _closeDensityPool.Clear();
            foreach(var m in Hud.Game.AliveMonsters)
            {
                if (CloseRangeTrash(m,from,tick)) _closeDensityPool.Add(m);
                if (_closeDensityPool.Count>=128) break;
            }
            var center=DensityCentroid(_closeDensityPool,out _closeDensityCount);
            _closeDensityCenter=center;
            if(center!=null)
            {
                float best=float.MaxValue;
                foreach(var m in _closeDensityPool)
                {
                    float d=m.FloorCoordinate.XYDistanceTo(center);
                    if(d>20 || Math.Abs(m.FloorCoordinate.Z-center.Z)>8) continue;
                    if(SameMonster(m,old)) d-=5;
                    if(d>=best) continue;
                    best=d; _closeDensityTarget=m;
                }
            }
            _closeDensityPool.Clear();
            return _closeDensityTarget;
        }
        private bool TryCloseRange(int tick,IWorldCoordinate from,IMonster enemy,IPlayerSkill rush,IWorldCoordinate center,bool wideFallback,bool ranged)
        {
            bool shifted=_lastCloseGoal!=null && (_lastCloseEnemy!=enemy.AcdId || _lastCloseGoal.XYDistanceTo(center)>=3);
            if (tick<_nextClosePlan && _nextClosePlan-tick<=6 && !shifted) return false;
            if (tick<_nextStep || _rushInFlight || _walkPoint!=null) return false;
            _lastCloseGoal=center.Offset(0,0,0); _lastCloseEnemy=enemy.AcdId;
            _nextClosePlan=tick+(from.XYDistanceTo(center)<=16?3:6);
            if (!BeginGeometry(tick)) {  return false; }
            bool ready=CanCastBloodRush(rush) && tick>=_nextRush;
            float gap=from.XYDistanceTo(center);
            double angle=Math.Atan2(from.Y-center.Y,from.X-center.X);
            // Prefer a final landing. The dash query verifies a two-yard footprint even on corner cuts.
            IWorldCoordinate preferred=null;
            if(ranged)
            {
                bool blue=PreferBlue();
                double best=0;
                foreach(var ring in _rings)
                {
                    int kind=RingType(ring);
                    if(kind<1 || kind>3 || !PositionRingUsable(ring,kind)) continue;
                    var c=ring.FloorCoordinate;
                    float dist=center.XYDistanceTo(c);
                    if(dist>27 || Math.Abs(center.Z-c.Z)>6) continue;
                    // Use the edge nearest the desired distance while staying inside the circle.
                    float shift=Math.Max(-8f,Math.Min(8f,18f-dist));
                    var q=dist<1?c.Offset(8*(float)Math.Cos(angle),8*(float)Math.Sin(angle),0):
                        c.Offset((c.X-center.X)*shift/dist,(c.Y-center.Y)*shift/dist,0);
                    if(from.XYDistanceTo(q)>49.5f || q.XYDistanceTo(center)>20 || !AllowedPoint(q) ||
                        !SafeLanding(q) || BlockingDoor(from,q)!=null || (!_shield && ArcaneClearance(q)<=8f)) continue;
                    double value=CircleScore(q,false,blue)-from.XYDistanceTo(q)*0.25;
                    if(value>best) {best=value;preferred=q;}
                }
            }
            if(gap<=(ranged?69:wideFallback?59:54))
            for(int i=preferred!=null?-1:0;i<(ranged?16:wideFallback?33:17);i++)
            {
                // Keep the original center/inner points first. Try the safe near edge before giving up.
                int index=ranged?Math.Max(i,0)%8:i<9?i:(i-9)%8;
                double a=angle+((index%2==0)?-1:1)*((index+1)/2)*Math.PI/4;
                float radius=ranged?(i<0?center.XYDistanceTo(preferred):i<8?18f:14f):i==8?0:i<9?2:i<17?4.5f:i<25?7f:9.5f;
                if(i>=17 && radius>=gap-1) break;
                var p=i<0?preferred:center.Offset(radius*(float)Math.Cos(a),radius*(float)Math.Sin(a),0);
                float step=from.XYDistanceTo(p);
                if(step<(i>=9?2:3) || step>49.5f || !SafeLanding(p) || !AllowedPoint(p) ||
                    BlockingDoor(from,p)!=null || BlockingDoor(p,center,true)!=null ||
                    (!_shield && ArcaneClearance(p)<=8f)) continue;
                bool dash=ready && (step>9 || !ClearLine(from,p,1.6f)) && RushLanding(from,ref p);
                if(!AllowedPoint(p) || (!_shield && ArcaneClearance(p)<=8f) ||
                    !TargetVisibleFrom(from,p,enemy.FloorCoordinate) || !RingShot(p,enemy.FloorCoordinate)) continue;
                if(i>=17 && (p.XYDistanceTo(center)>=gap-1 || p.XYDistanceTo(enemy.FloorCoordinate)>15)) continue;
                if(dash && RushTo(p,enemy,tick,"close_range")) {  return true; }
                if(step<=24 && ClearLine(from,p,1.6f) && WalkTo(from,p,tick)) return true;
            }
            if(gap<=7) return false;
            // A clear landing can be reached across a blocked walking corridor. Never walk that shortcut.
            if(ranged && gap<=49) return false;
            if(ready && gap>49 && (!ranged || gap>64) && SeasonStep(tick,from,center,center,enemy,true,false)) return true;
            var route=Terrain("path",from,center,1.6f);
            object data;
            if(route!=null && route.TryGetValue("waypoint",out data))
            {
                var xyz=data as float[];
                if(xyz!=null && xyz.Length>=3)
                {
                    var corner=from.Offset(xyz[0]-from.X,xyz[1]-from.Y,xyz[2]-from.Z);
                    if((!ranged || corner.XYDistanceTo(center)>=14) && SeasonStep(tick,from,corner,center,enemy,ready,true)) return true;
                }
            }
            else {  }
            // If the mesh has no usable waypoint, require progress and a clear next leg.
            float length=Math.Min(ready?41f:14f,gap-3);
            for(int i=0;i<6;i++)
            {
                double a=angle+Math.PI+(i%2==0?1:-1)*(1+i/2)*0.38;
                var side=from.Offset(length*(float)Math.Cos(a),length*(float)Math.Sin(a),
                    (center.Z-from.Z)*length/gap);
                if((ranged && side.XYDistanceTo(center)<14) || side.XYDistanceTo(center)>gap-3 || !ClearLine(side,center,1.6f)) continue;
                if(SeasonStep(tick,from,side,center,enemy,ready,false)) return true;
            }
            
            return false;
        }

        private bool SeasonStep(int tick,IWorldCoordinate from,IWorldCoordinate goal,IWorldCoordinate center,
            IMonster enemy,bool ready,bool waypoint)
        {
            var pt=goal;
            float span=from.XYDistanceTo(goal);
            if(span<2) return false;
            bool dash=ready && span>8;
            if(dash)
            {
                var hit=Terrain("dash",from,goal,2f);
                object value;
                var xyz=hit!=null && hit.TryGetValue("waypoint",out value)?value as float[]:null;
                if(xyz==null || xyz.Length<3 || !(bool)hit["ok"] || (string)hit["state"]!="Ready")
                {  if(!waypoint) return false; dash=false; }
                else pt=from.Offset(xyz[0]-from.X,xyz[1]-from.Y,xyz[2]-from.Z);
            }
            if(!dash && span>15) pt=from.Offset((goal.X-from.X)*15/span,(goal.Y-from.Y)*15/span,(goal.Z-from.Z)*15/span);
            float step=from.XYDistanceTo(pt);
            float left=pt.XYDistanceTo(center);
            if(step<2 || step>49.6f || left>from.XYDistanceTo(center)+(waypoint?4:-2)) {  return false; }
            if(BlockingDoor(from,pt)!=null) {  return false; }
            if(!SafeLanding(pt) || (!_shield && ArcaneClearance(pt)<=8f)) {  return false; }
            if(!AllowedPoint(pt) || RecentRushMiss(pt,tick)) {  return false; }
            if(!dash && !ClearLine(from,pt,1.6f)) {  return false; }
            bool moved=dash?RushTo(pt,enemy,tick,"season_first"):WalkTo(from,pt,tick);
            
            return moved;
        }
        public bool BloodRushPortalAssist = true;
        public ushort AssistForceMoveVirtualKey = 0; // Optional keyboard override. Zero uses AutoSkill, then confirmed empty ground.
        private bool _spaceActive, _travelActive, _spaceAttackStarted;
        private int _spaceStart;
        private int _nextPlan, _nextRush, _nextStep, _lastScan, _lastAssist, _inputUntil;
        private uint _assistWorld, _aimId, _inputTarget;
        private int _probeIndex, _aimTick, _aimX, _aimY, _nextClick, _travelStart;
        private IWorldCoordinate _walkPoint, _failedRush, _priorFailedRush;
        private int _failedUntil, _priorFailedUntil;

        private bool RecentRushMiss(IWorldCoordinate point, int tick)
        {
            return (_failedRush!=null && tick<_failedUntil && _failedRush.XYDistanceTo(point)<6) ||
                (_priorFailedRush!=null && tick<_priorFailedUntil && _priorFailedRush.XYDistanceTo(point)<6);
        }

        private void RememberRushMiss(int tick, int duration)
        {
            _priorFailedRush=_failedRush; _priorFailedUntil=_failedUntil;
            _failedRush=_circleTeleportDestination; _failedUntil=tick+duration;
        }
        private int _walkUntil;
        private ActionKey _assistKey;
        private ushort _assistVk;
        private bool _castingLance;
        private uint _lanceAimAcd;
        private int _lanceAimTick, _lanceAimX, _lanceAimY;
        private readonly List<IActor> _waller=new List<IActor>();
        private bool WallerInWalk(IWorldCoordinate from,IWorldCoordinate to)
        {
            if (_waller.Count==0) return false;
            // Use a live passability power, never a seasonal flag alone.
            var me=Hud.Game.Me;
            int power=me.GetAttributeValueAsInt(Hud.Sno.Attributes.Walk_Passability_Power_SNO,uint.MaxValue,0);
            if (power>0 && IsBuffActive((uint)power)) return false;
            foreach (var wall in _waller)
            {
                var c=wall.FloorCoordinate;
                if (Math.Abs(c.Z-from.Z)>7) continue;
                var axis=wall.CollisionCoordinate;
                float dx=axis==null?0:c.X-axis.X,dy=axis==null?0:c.Y-axis.Y;
                float length=(float)Math.Sqrt(dx*dx+dy*dy);
                if (length<0.01f)
                {
                    if (SegmentDistance(from,to,c)<2) return true;
                    continue;
                }
                // Match the 18-yard Waller overlay. Only veto a walk crossing the span.
                float ux=(dx+dy)*0.70710678f/length,uy=(dy-dx)*0.70710678f/length;
                float a=(from.X-c.X)*uy-(from.Y-c.Y)*ux;
                float b=(to.X-c.X)*uy-(to.Y-c.Y)*ux;
                if (a*b>0 && Math.Abs(b)>1.5f) continue;
                float k=a*b<=0 && Math.Abs(a-b)>0.001f?a/(a-b):1f;
                if (Math.Abs((from.X-c.X+(to.X-from.X)*k)*ux+(from.Y-c.Y+(to.Y-from.Y)*k)*uy)<10) return true;
            }
            return false;
        }

        private readonly List<IWorldCoordinate> _globes=new List<IWorldCoordinate>();
        private readonly List<IWorldCoordinate> _pressure = new List<IWorldCoordinate>();
        private int _squirtStacks;
        private bool _protectSquirt { get { return _squirtStacks>=7; } }
        private readonly List<IWorldCoordinate> _sentries = new List<IWorldCoordinate>();
        private readonly List<IActor> _rings = new List<IActor>();
        private readonly List<IActor> _doors = new List<IActor>();
        private readonly List<IMonster> _elites = new List<IMonster>();
        private struct Danger { public IWorldCoordinate Point, Other; public bool Persistent, Soft, Arcane, Pulse, Orb; public float Radius; public int End; }
        private readonly List<Danger> _fields = new List<Danger>();
        private readonly Dictionary<uint,int> _seenCorpses = new Dictionary<uint,int>();
        private readonly List<uint> _expired = new List<uint>();
        private s7o_HUD_MENU _assistMenu;
        private IPlugin _provider;
        private Func<string,object[],object> _query;
        private object _epoch;
        private int _discoverAt;
        private static readonly object[] NoArgs = new object[0];

        private void AssistLog(string detail)
        {

        }

        private bool CombatRequested()
        {
            return _spaceActive ? IsKeyPhysicallyDown(OculusTeleportVirtualKey) : IsActionPhysicallyDown(_lanceKey);
        }

        private bool ReleaseAssistInput()
        {
            if (_assistVk == 0) return true;
            if (!TrySendSiphon(_assistKey, _assistVk, true)) return false;
            if (_portalDownAt!=0)
            {
                AssistLog("portal_up="+_portalDownActor+" heldMs="+WallClockElapsedMilliseconds(_portalDownAt,Stopwatch.GetTimestamp()));
                _portalDownAt=0; _portalDownActor=0;
            }
            _wellInput=0;
            bool lance = _castingLance;
            uint target = _inputTarget;
            _assistVk = 0;
            _castingLance = false;
            _inputTarget = 0;
            if (lance)
            {
                _weaveLanceStart = 0;
                _shotTrialTick=0; _shotTrialAt=0;
                AssistLog("lance_up=" + target);
            }
            return true;
        }

        private void ResetAssist()
        {
            EndPortalHold();
            _lanceAimAcd = 0;
            ReleaseAssistInput();
            ResetShotTrial(); ClearPortalClick();
            ClearNightmareRoute(); _generator=null; _runners.Clear(); _wellInput=_trailUsed=0;
            _wellRetry=_routeCheck=_trailSide=_wellSince=0; _observedGenerator=0;
            _spaceActive = _travelActive = _spaceAttackStarted = false;
            _spaceStart=0;
            _pulseHere=false; _hasBeam=false; _beamRetry=0; _beamFailedFrom=null; _lastPackKill=0; _packMemory.Clear(); _ringTrash.Clear(); _routeLeaders.Clear(); _choices.Clear(); _probeBody=0; _probeYieldUntil=0; _returnElite=0; _returnUntil=_nextSacrifice=_sacrificeObserveUntil=_sacrificeChargeBefore=0;
            _trashFocus=null; _trashReturnTick=0; _seasonPreview=null; _nextClosePlan=0; _lastCloseGoal=null;
            _hopGoal=null; _hopElite=0; _hopUntil=_nextZeiRange=0;
            ClearEngagedElite();
            _arcaneRecovery=false; _netSince=0; _losingHealth=false;
            _hoverGraceAim=-1; _juggerCheckTick=-1; _spaceLeader=null; _blockedLeader=0; _shield=_coldRisk=false; _pulses.Clear();
            _guardian=null; _guardianId=_guardianReadyAcd=0; _recentHitPoint=null;
            _lossTick=_damageUntil=_damageRearm=_avoidCloseUntil=0;
            _localPressure=_crowdSince=_nextCrowdMove=_pressureHoldUntil=0;
            _lossPeak=0;
            _assistWorld = _aimId = _doorSkip = _retryPortal = 0; _doorRetry=_portalPass=0; _ringPending=_returning=_conduit=false; _positionPhase=PositionPhase.Damage; _lotdReadyTicks=-1; _globeAfter=0; _relayAfter=_returnRingUntil=_ringWalkAfter=_blockedUntil=_walkStarted=0; _walkGap=0;
            _walkPoint = null;
            _aimTick = _nextClick = _lastScan = _nextStep = _nextRush = _nextPlan = _discoverAt = 0;
            _priorFailedRush=_failedRush=null; _priorFailedUntil=_failedUntil=0;
            _walkUntil = _lastAssist = _probeIndex = _travelStart = _clickCount = 0;
            _waller.Clear(); _globes.Clear(); _rings.Clear(); _sentries.Clear(); _pressure.Clear(); _squirtStacks=0; _doors.Clear(); _elites.Clear(); _seasonElites.Clear(); _fields.Clear(); _seenCorpses.Clear();
            _epoch = null;
        }

        private bool PressAssist(ActionKey key, ushort vk, int until, bool confirmedInteraction=false)
        {
            // Left-click ground moves can share Siphon's binding. Confirmed NPC/portal clicks are interactions.
            bool siphonInput=!confirmedInteraction && _siphonKeyKnown && key==_siphonKey;
            if (siphonInput && !StartAllowed(Stopwatch.GetTimestamp(),false)) return false;
            if (vk == 0 || vk == OculusTeleportVirtualKey || vk == ForceStandstillVirtualKey ||
                _assistVk != 0 || _pulseActive || _standstillOwned || _siphonPulseOwned ||
                !Hud.Window.IsForeground || (vk<=2 && !PointerMatchesSample()) || IsKeyPhysicallyDown(vk) || IsCursorOverClickDangerUi() ||
                !TrySendSiphon(key, vk, false)) return false;
            if (siphonInput) RecordSiphonStart(Stopwatch.GetTimestamp(),false);
            _assistKey = key; _assistVk = vk; _inputUntil = until;
            return true;
        }

        // Keep manual locks and bosses in the original solver. A distant pack
        // cannot reserve an empty combat turn when another target is available.
        private IMonster SpaceFallback(int tick)
        {
            // Prefer a valid existing hover over an equivalent trash target. Never postpone a higher priority.
            uint selected=!IsBuffActive(_snoLandOfTheDead) && !CorpsesAvailable(tick)
                ? GetMonsterAcdId(Hud.Game.SelectedMonster2) : 0;
            IMonster best=null;
            float score=float.MaxValue;
            foreach (var mob in Hud.Game.AliveMonsters)
            {
                if (!IsWithinPestilenceTargetRange(mob) || !IsValidSiphonAnchorTarget(mob,IncludeTrashTargets)
                    || IsShieldingActive(mob) || IsSkipped(mob,tick)) continue;
                float rank=(IsLeader(mob)?0:IsEliteMinionLike(mob)?200:400)+SafeDistance(mob);
                if(selected!=0 && mob.AcdId==selected && rank>=400 && !IsBossLike(mob) &&
                    SafeDistance(mob)<=50 && SiphonPath(mob)) rank-=12;
                if (rank<score) { best=mob; score=rank; }
            }
            return best;
        }

        private bool LanceAimUsable(IMonster target)
        {
            return (!_trashMode || DensityMob(target)) && IsWithinPestilenceTargetRange(target) && target.AcdId != _blockedLeader
                && target.WorldId == _assistWorld;
        }

        private void DriveLance(int tick, IMonster target)
        {
            if (!_spaceActive || !CombatRequested() || !Hud.Window.IsForeground
                || Hud.Game.Me.WorldId != _assistWorld
                || _circleTeleportStage != CircleTeleportStage.Idle || _rushInFlight || _walkPoint != null
                || Hud.Game.Me.AnimationState == AcdAnimationState.Transform
                || _pulseActive || _siphonPulseOwned || _standstillOwned || IsActionPhysicallyDown(_siphonKey)
                || IsManualCursorOverrideActive(tick) || IsMovementDisengageActive() || _movementEscapeLatched
                || tick < _deadTargetHandoffUntilTick || IsCursorOverClickDangerUi()
                || !(IsBuffActive(_snoLandOfTheDead) || CorpsesAvailable(tick)))
            {
                if (_castingLance) ReleaseAssistInput();
                return;
            }
            if (_assistVk != 0 && !_castingLance) return;
            if (!_castingLance && IsActionPhysicallyDown(_lanceKey)) return;

            var selected = Hud.Game.SelectedMonster2;
            IMonster aimTarget = null;
            if (!_castingLance && _lanceKey != ActionKey.LeftSkill && _lanceAimAcd != 0
                && _lanceAimTick > 0 && tick >= _lanceAimTick && tick - _lanceAimTick < 9
                && (_cursorOwned || _lanceAimTick == tick)
                && IsCursorAtPoint(_lanceAimX, _lanceAimY, CursorNoOpTolerancePxSq)
                && PointerMatchesSample() && !IsInsideSiphonClickDangerUi(_lanceAimX, _lanceAimY))
                aimTarget = FindAliveMonsterByAcdId(_lanceAimAcd);
            if (!LanceAimUsable(target))
            {
                target = GetManualJuggerLockTarget();
                if (!LanceAimUsable(target)) target = _guardian ?? _spaceLeader;
                if (!LanceAimUsable(target) && _snapPhaseAcdId != 0)
                    target = FindAliveMonsterByAcdId(_snapPhaseAcdId);
                if (!LanceAimUsable(target) && _castingLance && _inputTarget != 0)
                    target = FindAliveMonsterByAcdId(_inputTarget);
                if (!LanceAimUsable(target) && IsValidSiphonAnchorTarget(selected, IncludeTrashTargets)) target = selected;
                if (!LanceAimUsable(target)) target = aimTarget;
                if (!LanceAimUsable(target))
                {
                    if (_castingLance) ReleaseAssistInput();
                    return;
                }
            }

            // A held non-locking Lance can follow the probe, including temporary empty hover.
            // An unmodified left-button binding must not become a ground-move hold.
            if (_castingLance)
            {
                if (_lanceKey == ActionKey.LeftSkill && !IsKeyPhysicallyDown(ForceStandstillVirtualKey)
                    && !IsAliveTarget(selected)) { ReleaseAssistInput(); return; }
                _inputTarget = target.AcdId;
                _inputUntil = tick + 9;
                if (_weaveLanceStart == 0) _weaveLanceStart = Stopwatch.GetTimestamp();
                return;
            }
            if (_channelReleaseTick == tick) return;

            if (_postTeleportReacquireAcdId!=0 && tick>_postTeleportReacquireUntilTick)
                ClearPostTeleportReacquire();
            bool selectedAim = LanceAimUsable(selected)
                && !IsPostTeleportSelectionStale(selected.AcdId, tick)
                && !(_postTeleportReacquireAcdId != 0 && _postTeleportReacquireMoveTick == 0);
            bool probeAim = LanceAimUsable(aimTarget);
            if (PendingShotTrial(target))
            {
                if (!selectedAim || !SameMonster(selected,target) || !PointerMatchesSample())
                {
                    if (_shotTrialAimTick==0 || tick<_shotTrialAimLastTick || tick-_shotTrialAimLastTick>6) _shotTrialAimTick=tick;
                    _shotTrialAimLastTick=tick;
                    // This is an aim failure, not evidence that the attack cannot cross the terrain.
                    if (tick-_shotTrialAimTick>=60)
                    {
                        _shotTrialState=ShotTrialState.Rejected; _blockedLeader=_shotTrialAcd; _nextPlan=tick;
                        AssistLog("shot_trial=no_aim target="+_shotTrialAcd);
                    }
                    return;
                }
                _shotTrialAimTick=0;
            }
            // Avoid starting a mouse-bound attack on a selected interaction actor.
            if (!selectedAim && VirtualKeyForAction(_lanceKey) <= 2
                && (Hud.Inventory.HoveredItem != null || (Hud.Game.SelectedActor != null
                    && !(Hud.Game.SelectedActor is IMonster)))) return;
            if (!selectedAim && !probeAim) return;
            // Mouse input must use the same point the native hover sample describes.
            if (VirtualKeyForAction(_lanceKey)<=2 && !PointerMatchesSample())
            {
                
                return;
            }
            if (PressAssist(_lanceKey, VirtualKeyForAction(_lanceKey), tick + 9))
            {
                _castingLance = true;
                _inputTarget = target.AcdId;
                if (SameMonster(target,_spaceLeader) && MovementLeader(target) &&
                    (_engagedEliteAcd==0 || _engagedEliteAcd==target.AcdId || target.AcdId==_remoteSiphonTargetAcdId))
                    RememberEngagedElite(target,tick);
                _weaveLanceStart = Stopwatch.GetTimestamp();
                AssistLog("lance=" + _inputTarget);
                if (PendingShotTrial(target)) ObserveShotTrial(tick);
            }
            else AssistLog("lance_rejected=" + target.AcdId);
        }

        private bool _arcaneRecovery;
        // One extra overlapping beam zone outweighs any gain in nearest-core distance.
        private bool _hasBeam;
        private int _beamRetry;
        private int _beamFailedAt;
        private IWorldCoordinate _beamFailedFrom;
        private float _beamFailedExposure;
        private bool RepeatBeamPlan(int tick,IWorldCoordinate from)
        {
            // Back off only an unchanged, precautionary outer-beam plan.
            return _beamFailedFrom!=null && tick>=_beamFailedAt && tick-_beamFailedAt<60 &&
                !HealthAtOrBelow(0.75) && !_losingHealth && from.XYDistanceTo(_beamFailedFrom)<2 &&
                ArcaneClearance(from)>15 && Math.Abs(ArcaneExposure(from)-_beamFailedExposure)<0.5f;
        }
        private float ArcaneExposure(IWorldCoordinate point)
        {
            int count;
            float nearest;
            return ArcaneExposure(point,out count,out nearest);
        }

        private float ArcaneExposure(IWorldCoordinate point,out int count,out float nearest)
        {
            count=0;
            nearest=25f;
            if (_shield || !_hasBeam) return 0;
            foreach (var zone in _fields)
            {
                if (!zone.Arcane || Math.Abs(zone.Point.Z-point.Z)>=10) continue;
                float d=zone.Point.XYDistanceTo(point);
                if (d>=25f) continue;
                count++;
                nearest=Math.Min(nearest,d);
            }
            return count*30f+25f-nearest;
        }

        private float ArcaneClearance(IWorldCoordinate point)
        {
            float gap=25f;
            foreach (var zone in _fields)
                if (zone.Arcane && Math.Abs(zone.Point.Z-point.Z)<10)
                    gap=Math.Min(gap,zone.Point.XYDistanceTo(point));
            return gap;
        }

        // A single outer beam radius is only potential exposure. Use the same
        // decision for entering and holding a circle, including the second hop.
        private bool ArcaneMoveNeeded(IWorldCoordinate point,bool circle)
        {
            if (_shield || !_hasBeam) return false;
            int count;
            float nearest;
            ArcaneExposure(point,out count,out nearest);
            return count>0 && (!circle || count>1 || nearest<=15f ||
                _arcaneRecovery || HealthAtOrBelow(0.50) || _lastAssist<_damageUntil);
        }

        private void UpdateArcaneRecovery(IWorldCoordinate from)
        {
            bool was=_arcaneRecovery;
            var hp=Hud.Game.Me.Defense;
            if (!_spaceActive || _shield || hp==null ||
                !(hp.HealthMax>0) || !(hp.HealthCur>0) || hp.HealthCur>=hp.HealthMax*0.75)
                _arcaneRecovery=false;
            else if (!_arcaneRecovery && hp.HealthCur<=hp.HealthMax*0.50 && ArcaneClearance(from)<25f)
            { _arcaneRecovery=true; _nextStep=_nextPlan=_lastAssist; }
            if (was!=_arcaneRecovery) AssistLog("arcane_recovery="+_arcaneRecovery);
        }

        private bool Controlled()
        {
            var me = Hud.Game.Me; var a = Hud.Sno.Attributes;
            return me.GetAttributeValueAsInt(a.Stunned,uint.MaxValue,0)>0
                || me.GetAttributeValueAsInt(a.Frozen,uint.MaxValue,0)>0
                || me.GetAttributeValueAsInt(a.Feared,uint.MaxValue,0)>0
                || me.GetAttributeValueAsInt(a.In_Knockback,uint.MaxValue,0)>0;
        }

        // One bounded opportunity per low timer. Never block the attack solver.
        private int _rushRefreshUntil, _resumeSiphonUntil;
        private bool _rushRefreshTurn;

        private bool ProtectRushRefresh(int tick,bool secondHop=false)
        {
            if (!AutoSnapEnabled || !AutoSiphonEnabled || !LateRefreshAssist || !_siphonKeyKnown
                || _siphonKey == _lanceKey || _movementEscapeLatched || _rushInFlight
                || IsPlayerRunning() || IsMovementDisengageActive() || IsManualCursorOverrideActive(tick))
                return false;

            int stacks;
            float left;
            if (!TryGetPowerShift(out stacks, out left) || stacks <= 0 || left <= 0 ||
                left * 1000 > GetActiveLateRefreshWindowMs())
            {
                _rushRefreshUntil = 0;
                return false;
            }
            // Only an imminent expiration can preempt a validated second hop.
            if (secondHop && (!_pulseActive || _channelTarget!=0) && left*1000f>Math.Min(1100,650+Math.Max(0,(int)Hud.Game.CurrentLatency))) return false;
            // A refresh started late in the guard still needs its own acknowledgement time.
            if (_pulseActive && _channelTarget==0 && _pulseStartedWallTimestamp!=0 &&
                WallClockElapsedMilliseconds(_pulseStartedWallTimestamp,Stopwatch.GetTimestamp()) <
                Math.Min(450,150+Math.Max(0,(int)Hud.Game.CurrentLatency))) return true;
            if ((_rushRefreshUntil != 0 && tick >= _rushRefreshUntil) ||
                (!RgAutoSnapSiphonAssist && BossAlive())) return false;

            // Give an existing cast time to register. Never wait on a distant or blocked target.
            if (!_pulseActive)
            {
                var anchor = Hud.Game.SelectedMonster2;
                if (IsCursorOverClickDangerUi()) return false;
                if (!IsPreferredSiphonAnchorUsable(anchor) || SafeDistance(anchor)>50 ||
                    IsShieldingActive(anchor) || IsPostTeleportSelectionStale(anchor.AcdId,tick) ||
                    !SiphonPath(anchor))
                {
                    // The emergency solver can acquire a nearby anchor even when the leader is distant.
                    if (_manualJuggerLockAcdId!=0 || IsActionPhysicallyDown(_siphonKey) ||
                        (SiphonLeader(tick)==null && NearbySiphonAnchor(GetManualSiphonTargetFallback(),tick)==null)) return false;
                }
                if (_landingUntil == 0 && !StartAllowed(Stopwatch.GetTimestamp(), true)) return false;
            }
            if (_rushRefreshUntil == 0)
            {
                _rushRefreshUntil = tick + Math.Min(27,18+Math.Max(0,(int)Hud.Game.CurrentLatency)/20);
                if (secondHop) AssistLog("hop=refresh leftMs="+(int)(left*1000));
            }
            _rushRefreshTurn = !_pulseActive;
            return true;
        }

        private bool DriveAssist(int tick, out bool held)
        {
            held = false;
            var me = Hud.Game.Me;
            if (_portalDownAt!=0 && _assistVk!=0 &&
                (WallClockElapsedMilliseconds(_portalDownAt,Stopwatch.GetTimestamp())>=45 || tick<_lastAssist || !PortalPointerStillAtAim()))
                if (!ReleaseAssistInput()) return true;
            if (_portalDownAt==0 && _assistVk != 0 && (tick >= _inputUntil || !_castingLance && tick < _lastAssist ||
                _castingLance && ((tick > _inputUntil - 9 && !IsKeyPhysicallyDown(_assistVk))
                    || IsCursorOverClickDangerUi() || _assistKey != _lanceKey
                    || _assistVk != VirtualKeyForAction(_lanceKey)
                    || (_lanceKey == ActionKey.LeftSkill && !IsKeyPhysicallyDown(ForceStandstillVirtualKey)
                        && !IsAliveTarget(Hud.Game.SelectedMonster2)))))
                if (!ReleaseAssistInput()) return true;
            bool manual = !_castingLance && _assistVk == 0 && IsActionPhysicallyDown(_lanceKey);
            bool space = SpaceCombatEnabled && OculusTeleportAssistEnabled && AutoSnapEnabled
                && OculusTeleportVirtualKey != 0 && IsKeyPhysicallyDown(OculusTeleportVirtualKey)
                && OculusTeleportVirtualKey != VirtualKeyForAction(_lanceKey)
                && OculusTeleportVirtualKey != VirtualKeyForAction(_siphonKey)
                && OculusTeleportVirtualKey != ForceStandstillVirtualKey;
            if (!space) { _packMemory.Clear(); _lastPackKill=0; }
            if (_manualSacrifice)
            {
                if (!manual || space || Controlled() || IsPlayerRunning() || _anchorWorld!=me.WorldId ||
                    (_circleTeleportStage==CircleTeleportStage.Aiming && tick>_circleTeleportAimReadyTick+9))
                { ClearCircleTeleportState(); return true; }
                held=true;
                return ContinueCircleTeleport(tick,true);
            }
            if (!space || (_engagedEliteAcd!=0 && (_engagedEliteWorld!=me.WorldId ||
                tick>_engagedEliteUntil || tick<_engagedEliteUntil-300))) ClearEngagedElite();
            if (!_spaceActive && !_travelActive && !space && (manual || !BloodRushPortalAssist))
            {
                held=manual;
                if (!manual || !_lanceWasDown || !_siphonPulseOwned || _channelTarget==0 ||
                    _circleTeleportStage!=CircleTeleportStage.Idle || tick<_nextSacrifice ||
                    !ManualAim(tick) || IsBuffActive(_snoLandOfTheDead) || FirstSiphonHitPending() ||
                    IsCursorOverClickDangerUi() || _rushInFlight || CorpsesAvailable(tick)) return false;
                var skill=ResolveBloodRushSkill();
                if (!CanCastBloodRush(skill) || IsActionPhysicallyDown(_bloodRushKey) || Controlled() ||
                    (_assistMenu!=null && _assistMenu.IsAutomationLeftClickBlocked(-1,-1))) return false;
                var anchor=FindAliveMonsterByAcdId(_channelTarget);
                if (!IsAliveTarget(anchor) || SafeDistance(anchor)>50) return false;
                if (_lastScan==0 || tick-_lastScan>=4 || tick<_lastScan) ScanArena(tick);
                if (!SacrificeReady(tick,skill)) { _nextSacrifice=tick+6; return false; }
                return TrySacrifice(tick,me.FloorCoordinate,skill,anchor);
            }
            // Preserve the actual binding of an in-flight key until it has been released.
            var rush = _circleTeleportStage==CircleTeleportStage.Idle ? ResolveBloodRushSkill() : null;
            ushort rv = _bloodRushKeyKnown ? VirtualKeyForAction(_bloodRushKey) : (ushort)0;
            bool travel = BloodRushPortalAssist && !space && !manual && rv != 0 && rv != OculusTeleportVirtualKey
                && (rv != _assistVk || (_portalHold!=null && rv==1 && _assistKey==ActionKey.LeftSkill)) && rv != VirtualKeyForAction(_siphonKey) && rv != VirtualKeyForAction(_lanceKey)
                && _circleTeleportStage == CircleTeleportStage.Idle
                && (_portalHold!=null ? _portalHold.Held(rv) : IsKeyPhysicallyDown(rv));
            bool combat = space && rv != OculusTeleportVirtualKey;
            if ((_spaceActive && !combat) || (_travelActive && !travel) ||
                (_assistWorld != 0 && (_assistWorld != me.WorldId || tick < _lastAssist)))
            {
                if (!ReleaseAssistInput()) return true;
                StopPulseNow("assist_release"); ClearCircleTeleportState();
                TryRestoreCursorImmediately(tick);
                // Release every owned input immediately. Keep the user's mode on ordinary release.
                ResetRuntime(true,_assistWorld==me.WorldId && tick>=_lastAssist);
                return true;
            }
            if (!combat && !travel) { held = manual; return false; }
            if (_assistWorld==0)
            {
                foreach (var plugin in Hud.AllPlugins)
                    if (plugin is s7o_HUD_MENU) { _assistMenu=(s7o_HUD_MENU)plugin; break; }
            }
            string block=IsCompletedGreaterRiftRewardDialogVisible() ? "reward" :
                Controlled() ? "cc" :
                (_assistMenu!=null && _assistMenu.IsAutomationLeftClickBlocked(-1,-1)) ? "menu" :
                (!_siphonPulseOwned && (_assistVk == 0 || _castingLance) && IsActionPhysicallyDown(_siphonKey)) ? "manual_siphon" : null;
            // CanRun has checked MapMode, foreground, chat, inventory, death and town.
            if (block!=null)
            {
                if (block!="cc" || !combat) ClearEngagedElite();
                if (_spaceActive || _travelActive || _pulseActive || _lanceWasDown)
                {
                    bool retain=block=="cc" && combat && _engagedEliteWorld==me.WorldId && tick<=_engagedEliteUntil;
                    uint acd=_engagedEliteAcd, world=_engagedEliteWorld;
                    int until=_engagedEliteUntil;
                    ResetRuntime(true,block=="cc");
                    if (retain) { _engagedEliteAcd=acd; _engagedEliteWorld=world; _engagedEliteUntil=until; }
                }
                return true;
            }
            if (_circleTeleportStage != CircleTeleportStage.Idle && !_spaceActive)
                { ClearCircleTeleportState(); return true; }
            if (travel && !_travelActive && (_pulseActive || _lanceWasDown))
            {
                ResetRuntime(true,true); return true;
            }
            if (combat && !_spaceActive)
            {
                _lanceAimAcd=0; ResetGesture();
                _openingSiphonPending=_openingSiphonHandoffPending=false;
                _movementEscapeLatched=false;
                _manualCursorOverrideUntilTick=_movementDisengageUntilTick=_postEliteClearPauseUntilTick=0;
                _spaceAttackStarted=false;
                _lossTick=_damageUntil=_damageRearm=_blockedUntil=0;
                _spaceStart=tick;
            }
            _spaceActive = combat; _travelActive = travel; _assistWorld = me.WorldId;
            _lastAssist = tick; held = combat;
            if (combat) UpdatePositionPhase(tick);
            if (combat && (_castingLance || _siphonPulseOwned || manual))
                _spaceAttackStarted=true;
            if (_wellInput!=0)
            {
                if (tick-_lastScan>=4) ScanArena(tick);
                if (combat && !_trashMode && _manualJuggerLockAcdId==0 && _generator!=null &&
                    _generator.Hitpoints>0 && _generator.AcdId==_wellInput && WellHover(_generator) && !IsCursorOverClickDangerUi() &&
                    !IsManualCursorOverrideActive(tick) && SafeLanding(me.FloorCoordinate,true) && (_shield || !HealthAtOrBelow(0.35))) return true;
                if (!ReleaseAssistInput()) return true;
                ClearProbe();
            }
            if (_assistVk != 0 && !_castingLance)
            {
                // A native interaction can move the camera before the click is released.
                if (_portalDownAt==0 && _aimId!=0 && (!AtAim() || (Hud.Game.SelectedActor!=null && Hud.Game.SelectedActor.AcdId!=_aimId))) ReleaseAssistInput();
                return true;
            }
            if (_circleTeleportStage != CircleTeleportStage.Idle)
            {
                if (_circleTeleportStage==CircleTeleportStage.Aiming || tick-_lastScan>=4) ScanArena(tick);
                return ContinueCircleTeleport(tick,true);
            }
            if (me.AnimationState == AcdAnimationState.Transform)
            {
                // Acquire during travel even under Channeling; never probe or click mid-Rush.
                if (travel && IsRushAnimation(me.Animation)) PortalStep(tick,me.FloorCoordinate,true);
                return travel;
            }
            if (_lastScan == 0 || tick - _lastScan >= 4) ScanArena(tick);
            var from = me.FloorCoordinate;
            if (_shield) { _netSince=0; _losingHealth=false; }
            bool ordinary=OrdinaryAvoidanceHp>0 && HealthAtOrBelow(OrdinaryAvoidanceHp/100.0);
            bool hazard=HazardAvoidanceHp>0 && HealthAtOrBelow(HazardAvoidanceHp/100.0);
            bool damage=combat && !_shield && TrackDamage(tick,from) && OrdinaryAvoidanceHp>0;
            bool critical=combat && !_shield && me.Defense!=null && me.Defense.HealthMax>0 &&
                me.Defense.HealthCur<=me.Defense.HealthMax*0.35;
            bool immediate=!_shield && (hazard || ordinary) && !SafeLanding(from,true);
            if(hazard) UpdateArcaneRecovery(from); else _arcaneRecovery=false;
            _seasonPreview=null;
            _trashFocus=null;
            int phase=0, cluster=0;
            IMonster closeTarget=null;
            IWorldCoordinate trashCenter=null;
            if(combat && !_nightmare && !critical && SeasonalPhase!=null && !GuardianStaging(_guardian))
            {
                try { phase=SeasonalPhase(tick,BossAlive()); } catch { }
                if(_trashMode && _guardian==null && SeasonalTrashFocus!=null && phase!=3)
                {
                    try { _trashFocus=SeasonalTrashFocus(tick,_elites); } catch { _trashFocus=null; }
                    if(_trashFocus!=null && (!MovementLeader(_trashFocus) || IsShieldingActive(_trashFocus))) _trashFocus=null;
                }
                if(phase<0)
                {
                    var upcoming=SeasonalFocus(from,out cluster);
                    if(upcoming!=null) _seasonPreview=EliteCenter(upcoming);
                    else if(_trashMode && _densityWorld==_assistWorld && _densityCenter!=null &&
                        CloseRangeTrash(_densityTarget,from,tick)) _seasonPreview=_densityCenter;
                }
                if(phase>0)
                {
                    closeTarget=SeasonalFocus(from,out cluster);
                    // The movement goal is the pack center. Keep the attack selector independent.
                    if(closeTarget==null && _manualJuggerLockAcdId==0 && !BossAlive())
                    {
                        if(_trashMode && _densityWorld==_assistWorld && _densityCenter!=null &&
                            CloseRangeTrash(_densityTarget,from,tick) &&
                            _densityTarget.FloorCoordinate.XYDistanceTo(_densityCenter)<=20)
                        {
                            closeTarget=_densityTarget;
                            trashCenter=_densityCenter;
                            cluster=_densityCount;
                        }
                        else
                        {
                            closeTarget=CloseRangeDensity(tick,from);
                            if(closeTarget!=null) trashCenter=_closeDensityCenter;
                            cluster=closeTarget!=null?_closeDensityCount:0;
                        }
                    }
                }
            }
            bool committed=phase==3 || closeTarget!=null;
            if(committed) _trashFocus=null; // Actual seasonal pursuit can choose a denser pack.
            
            bool blueHere=combat && !_nightmare && !GuardianStaging(_guardian) && PreferBlue() && InRing(from,3);
            bool stable=!damage && !immediate && !_coldRisk && !critical && !ordinary;
            bool reserveSeason=_seasonPreview!=null;
            if(reserveSeason && stable && ArcaneClearance(from)>8f)
            {
                _hopGoal=null;
                if(_walkPoint!=null && _walkPoint.XYDistanceTo(_seasonPreview)>from.XYDistanceTo(_seasonPreview))
                { _walkPoint=null; _aimTick=0; _movementEscapeLatched=false; _movementDisengageUntilTick=0; }
            }
            bool holdGround=stable && (reserveSeason || committed || (blueHere && !HealthAtOrBelow(0.50)));
            if(holdGround && ArcaneClearance(from)>8f) _arcaneRecovery=false;
            bool arcaneRetreat=_arcaneRecovery && ArcaneClearance(from)<25f;
            bool hardDanger=!_shield && (damage || _coldRisk || immediate ||
                (ordinary && _localPressure>=2 && tick>=_blockedUntil));
            bool danger=hardDanger || arcaneRetreat;
            // A projected beam alone should never stall combat if no safer firing point exists.
            bool beamMove=hazard && combat && (!holdGround || ArcaneClearance(from)<=8f) && !danger && !_rushInFlight && _walkPoint==null &&
                tick>=_nextStep && (tick>=_beamRetry || tick<_beamRetry-24) && _hasBeam && ArcaneMoveNeeded(from,InCircle(from)) &&
                !RepeatBeamPlan(tick,from);
            if (!_hasBeam || danger || _shield) _beamFailedFrom=null;
            if (danger || _pulseActive || _walkPoint!=null || _rushInFlight) _shotTrialAimTick=0;
            if (combat && danger) { _returnRingUntil=tick+180; _hopGoal=null; }
            bool recovered=combat && !danger && !_arcaneRecovery && tick<_returnRingUntil && me.Defense!=null &&
                me.Defense.HealthMax>0 && me.Defense.HealthCur>=0.50*me.Defense.HealthMax;
            // A heal restores HP, not the safety of the spot that just forced a retreat.
            if (recovered && !_returning && _rings.Count>0) _nextPlan=tick;
            _returning=recovered && _rings.Count>0 && !OnOculus(from);
            if (recovered && OnOculus(from) && (!MovementLeader(_spaceLeader) ||
                (_spaceLeader.AcdId!=_blockedLeader && IsAliveTarget(_spaceLeader) &&
                SafeDistance(_spaceLeader)<=Math.Min(50f,PestiPick())))) _returnRingUntil=0;
            if (committed && stable && !_arcaneRecovery && !beamMove && _walkPoint!=null &&
                (closeTarget==null || _walkPoint.XYDistanceTo(closeTarget.FloorCoordinate)>from.XYDistanceTo(closeTarget.FloorCoordinate)))
            { _walkPoint=null; _aimTick=0; _movementEscapeLatched=false; _movementDisengageUntilTick=0; }
            if ((danger || _arcaneRecovery) && _walkPoint!=null && ((immediate && committed && CanCastBloodRush(rush) && tick>=_nextStep) || !SafeLanding(_walkPoint) || (_arcaneRecovery && ArcaneClearance(_walkPoint)<25f && ArcaneExposure(_walkPoint)>=ArcaneExposure(from)) || (critical && CanCastBloodRush(rush)))) { _walkPoint=null; _aimTick=0; }
            if (_walkPoint != null)
            {
                float gap=from.XYDistanceTo(_walkPoint);
                if (combat && _walkStarted!=0 && gap>3 && tick-_walkStarted>=9 && _walkGap-gap<1)
                    MovementBlocked(tick);
                if (_walkPoint!=null && SafeLanding(_walkPoint) && ContinueWalk(tick)) return true;
                if (_walkPoint != null && tick < _walkUntil && from.XYDistanceTo(_walkPoint)>3 && SafeLanding(_walkPoint))
                    return true;
                _walkPoint = null;
                _movementEscapeLatched = _haveLastMePos = false;
                _movementDisengageUntilTick = _manualCursorOverrideUntilTick = 0;
            }
            // Give recovery Siphon a turn for health and Essence. Explicit hazards still win.
            if (combat && !danger && tick<_blockedUntil && !(critical && _globes.Count>0) &&
                (NeedRecoverySiphon(tick) || !CanCastBloodRush(rush))) return false;
            if (combat && _nightmare && !critical && immediate && !_meteorHere &&
                (_generator!=null || _trail!=null) && RouteNightmare(tick,from,true)) return true;
            // A preventive beam reposition may wait for a reachable refresh. Actual danger never waits.
            if(beamMove && !danger && !_arcaneRecovery && !HealthAtOrBelow(0.50) &&
                ProtectRushRefresh(tick,true)) return false;
            if ((danger || beamMove) && combat && (tick>=_nextStep || (damage && _lossTick==tick)))
            {
                _nextStep = tick + 5;
                var focus=_guardian ?? _spaceLeader ?? GetCircleTeleportTarget(tick);
                if (!_trashMode && focus==null && _elites.Count!=0) focus=_elites[0];
                if (damage || critical)
                    _avoidCloseUntil=tick+180;
                if (beamMove) { _beamRetry=tick+24; _beamFailedFrom=null; }
                // Escape remains mandatory. Bias safe landings toward the effect, never filter out the last exit.
                var escapeGoal=critical ? null : (closeTarget!=null ? (trashCenter ?? EliteCenter(closeTarget)) : _seasonPreview);
                if(escapeGoal!=null && closeTarget!=null) focus=closeTarget;
                if ((arcaneRetreat || beamMove || (damage && ArcaneExposure(from)>0)) && PickPosition(tick,from,focus,true,CanCastBloodRush(rush),true,seasonGoal:escapeGoal)) return true;
                if (beamMove && !HealthAtOrBelow(0.75) && ArcaneClearance(from)>15)
                {
                    _beamFailedAt=tick; _beamFailedFrom=from.Offset(0,0,0);
                    _beamFailedExposure=ArcaneExposure(from);
                }
                bool seasonalRetreat=damage && !critical && !immediate && !_coldRisk && !arcaneRetreat &&
                    phase>0 && phase!=3 && trashCenter==null && closeTarget!=null && IsLeader(closeTarget) &&
                    !HealthAtOrBelow(0.50) && _localPressure>=2;
                if (hardDanger && PickPosition(tick, from, seasonalRetreat?closeTarget:focus, true,
                    CanCastBloodRush(rush),seasonalRetreat:seasonalRetreat,seasonGoal:escapeGoal)) return true;
                if (damage || critical) MovementBlocked(tick);
            }
            if (travel) { PortalStep(tick, from); return true; }
            if (danger) { _hopGoal=null; return false; }
            if (combat && _nightmare && !_trashMode && _manualJuggerLockAcdId==0 && !critical &&
                !_arcaneRecovery && !beamMove && (_generator!=null || _trail!=null || tick<_centerUntil))
            {
                if (ProtectRushRefresh(tick,true)) return false;
                if (_pulseActive && _pulseStartedWallTimestamp!=0 &&
                    WallClockElapsedMilliseconds(_pulseStartedWallTimestamp,Stopwatch.GetTimestamp())<180) return false;
                if (RouteNightmare(tick,from,false) || TryGenerator(tick,from)) return true;
                // Continue combat while waiting for a safe hop instead of routing away to a ring.
                if (!HealthAtOrBelow(0.60) && ((_generator!=null && tick>=_wellRetry) ||
                    (_trail!=null && _trailLead!=_trailUsed))) return false;
            }
            if (combat) ObserveShotTrial(tick);
            // A committed seasonal position owns normal movement, never attack selection.
            if (committed && !beamMove && !_arcaneRecovery && !(_losingHealth && HealthAtOrBelow(0.50)))
            {
                _hopGoal=null;
                if (phase==3 || tick<_blockedUntil || _rushInFlight) return false;
                var goal=trashCenter ?? EliteCenter(closeTarget);
                float gap=from.XYDistanceTo(goal);
                if(gap<=(phase==5?20:phase==2?4:5)) return TrySacrifice(tick,from,rush,null,true);
                
                if (TryCloseRange(tick,from,closeTarget,rush,goal,phase==4,phase==5)) return true;
                // Keep attacking while waiting for a viable seasonal landing.
                return false;
            }
            // Recover one-cast reach after a manual move or emergency escape. No movement on the skill key.
            if(reserveSeason && stable && !beamMove && !_arcaneRecovery &&
                from.XYDistanceTo(_seasonPreview)<=50) return !_rushInFlight && rush!=null && rush.Charges>1 && TrySacrifice(tick,from,rush,null,true);
            if(_trashFocus!=null && stable && !beamMove && !_arcaneRecovery && !_rushInFlight &&
                tick>=_nextStep && tick>=_blockedUntil && tick>=_trashReturnTick && tick>=_avoidCloseUntil &&
                from.XYDistanceTo(_trashFocus.FloorCoordinate)>50 && !HealthAtOrBelow(0.50))
            {
                _trashReturnTick=tick+12;
                var goal=_trashFocus.FloorCoordinate;
                if(BeginGeometry(tick) && TryProgressToward(tick,from,goal,_trashFocus,
                    tick>=_nextRush && CanCastBloodRush(rush),"trash_range")) return true;
            }
            if (blueHere && !committed && !critical && !beamMove && !_arcaneRecovery && !HealthAtOrBelow(0.50))
            {
                var anchor=GetManualJuggerLockTarget() ?? _guardian ?? (_trashMode?_densityTarget:_spaceLeader);
                if (IsAliveTarget(anchor) && anchor.AcdId!=_blockedLeader && SafeDistance(anchor)<=Math.Min(50f,PestiPick()) &&
                    TargetVisibleFrom(from,from,anchor.FloorCoordinate) && (ShotPath(from,anchor.FloorCoordinate,true) || _channelTarget==anchor.AcdId))
                {
                    _hopGoal=null;
                    return !_rushInFlight && TrySacrifice(tick,from,rush,null,true);
                }
            }
            if (ordinary && combat && !_shield && !critical && _localPressure>=2 && tick>=_nextCrowdMove &&
                tick>=_nextStep && !_rushInFlight && _walkPoint==null)
            {
                var focus=GetManualJuggerLockTarget() ?? _guardian ?? _spaceLeader ?? GetCircleTeleportTarget(tick);
                bool burst=PlanningPhase==PositionPhase.Damage;
                bool wounded=HealthAtOrBelow(!burst && !IsBuffActive(_snoLandOfTheDead) ? 0.80 : 0.70);
                bool shelter=ProtectedBySentry(from) || CircleScore(from,critical,PreferBlue())>0;
                // Explicit danger and critical recovery already run above. Density alone never evicts a circle.
                if ((!InCircle(from) || _losingHealth) &&
                    PressureDue(_localPressure,tick-_crowdSince,burst,shelter,wounded))
                {
                    _nextCrowdMove=tick+12;
                    bool spare=rush!=null && rush.Charges>1 && CanCastBloodRush(rush);
                    if (!wounded && _localPressure<5 && ProtectRushRefresh(tick,true)) return false;
                    if ((spare || (wounded && tick>=_blockedUntil)) &&
                        PickPosition(tick,from,focus,true,spare,crowd:_localPressure))
                    {
                        _hopGoal=null;
                        _pressureHoldUntil=_nextCrowdMove=tick+(burst?150:105);
                        _avoidCloseUntil=Math.Max(_avoidCloseUntil,tick+90);
                        return true;
                    }
                }
            }
            bool urgentHeal=critical || (tick<_avoidCloseUntil && HealthAtOrBelow(0.70));
            bool downtimeHeal=combat && !urgentHeal && !_rushInFlight && _globes.Count>0 && tick>=_globeAfter &&
                !IsBuffActive(_snoLandOfTheDead) && HealthAtOrBelow(0.80) && !CorpsesAvailable(tick) &&
                (HealthAtOrBelow(0.50) || (!InCircle(from) && !GuardianStaging(_guardian) &&
                (HealthAtOrBelow(0.65) || (CanCastBloodRush(rush) && _guardian==null && MovementLeader(_spaceLeader)))));
            if (OrdinaryAvoidanceHp>0 && combat && !_shield && (urgentHeal || downtimeHeal))
            {
                _hopGoal=null;
                if (tick>=_nextPlan && _globes.Count>0 && (critical || tick>=_globeAfter))
                {
                    _nextPlan=tick+6;
                    if (PickPosition(tick,from,_guardian ?? _spaceLeader,true,CanCastBloodRush(rush),healOnly:true)) return true;
                    if (downtimeHeal) { _globeAfter=tick+24; _nextPlan=tick; }
                }
                if (urgentHeal) return false; // Give the normal Siphon/Lance solver the turn.
            }
            if (_hopGoal!=null && !_rushInFlight)
            {
                if (LeavesTrashFocus(from,_hopGoal) || (_guardian!=null && _guardian.AcdId!=_hopElite) || RingValue(_hopKind,HealthAtOrBelow(0.35),PreferBlue())<=0)
                { _hopGoal=null; _nextPlan=tick; }
            }
            if (_hopGoal!=null && !_rushInFlight)
            {
                if (FinishHop(tick,from,rush)) return true;
                if (_hopGoal!=null) return false;
            }
            // Travel, emergency escapes and a committed multi-hop route already had first refusal.
            if (combat && !GuardianStaging(_guardian) && !critical && !_arcaneRecovery
                && _doors.Count == 0 && ProtectRushRefresh(tick)) return false;
            // Downtime BiP is independent of the ordinary positioning cadence.
            if (combat && _spaceActive && !_trashMode && !_nightmare && !critical && !beamMove && !_arcaneRecovery &&
                !_rushInFlight && _walkPoint==null && tick>=_blockedUntil && tick>=_nextStep && !GuardianStaging(_guardian) &&
                TrySiphonStep(tick,from,GetManualJuggerLockTarget() ?? _guardian ?? _spaceLeader,rush)) return true;

            bool closeLeader=combat && !_shield && _guardian==null && MovementLeader(_spaceLeader) &&
                from.XYDistanceTo(_spaceLeader.FloorCoordinate)<25f && !ConduitActive() &&
                CircleScore(from,false,PreferBlue())<=0;
            bool seekBlue=false;
            if (combat && !_rushInFlight && _rings.Count>0 && PreferBlue() && !InRing(from,3))
                foreach (var ring in _rings)
                    if (!ring.IsDisabled && RingType(ring)==3) { seekBlue=true; break; }
            bool circleFirst=combat && !_rushInFlight && (seekBlue || GuardianStaging(_guardian) || (!_shield && (closeLeader || _rings.Count>0)) ||
                (_globes.Count>0 && HealthAtOrBelow(0.75))) &&
                CanCastBloodRush(rush);
            bool staging=GuardianStaging(_guardian);
            bool preparing=PlanningPhase==PositionPhase.Prepare;
            bool recoverShot=recovered && MovementLeader(_spaceLeader) &&
                (_blockedLeader==_spaceLeader.AcdId || !IsAliveTarget(_spaceLeader) ||
                 SafeDistance(_spaceLeader)>Math.Min(50f,PestiPick()));
            bool returnLeader=recoverShot || (MovementLeader(_spaceLeader) &&
                (!IsAliveTarget(_spaceLeader) || SafeDistance(_spaceLeader)>49f));
            bool resume=combat && _resumeSiphonUntil>0 && tick<=_resumeSiphonUntil && !staging &&
                !recoverShot && !returnLeader && !_rushInFlight && !IsBuffActive(_snoLandOfTheDead) &&
                !CorpsesAvailable(tick);
            if (combat && !_rushInFlight && (!circleFirst || (resume && !seekBlue)) && !recoverShot && TrySacrifice(tick,from,rush)) return true;
            if (resume && !seekBlue && !_pulseActive && (_guardian!=null || ReadyLeader(tick)) &&
                SafeDistance(_guardian ?? _spaceLeader)<=50 && StartAllowed(Stopwatch.GetTimestamp(),false))
                return false;
            if ((_landingUntil != 0 && !_returning && !staging && !returnLeader) || _rushInFlight) return false;
            // Give the attack solver the first turn and let each Siphon refresh
            // finish. Escape remains higher priority. A locked gate may need opening
            // even if no valid attack could be started.
            if (!closeLeader && _guardian==null && _rings.Count==0 && (tick==_spaceStart || (!_spaceAttackStarted && tick-_spaceStart<12))) return false;
            if (_pulseActive && (_channelTarget==0 || (!closeLeader && _weaving && _rings.Count==0 && !returnLeader && !staging) ||
                (!closeLeader && !staging && !returnLeader && tick-_spaceStart<15 && _rings.Count==0))) return false;
            bool chargeReady=CanCastBloodRush(rush);
            bool ready=(recoverShot || closeLeader || tick>=_nextRush || ((_returning || circleFirst) && tick>=_nextRush-32)) && chargeReady;
            bool betweenBursts=_guardian!=null && !_pulseActive && tick-_channelReleaseTick<=3 && tick>=_nextZeiRange;
            bool plan=(tick>=_nextPlan || betweenBursts || (closeLeader && tick==_spaceStart)) && (_guardian!=null || preparing || returnLeader || _blockedLeader!=0 || (_returning && tick>=_ringWalkAfter) ||
                (PlanningPhase==PositionPhase.Recovery && !chargeReady && _rings.Count!=0 && _spaceAttackStarted) ||
                (MovementLeader(_spaceLeader) && !chargeReady && (_rings.Count!=0 || tick>=_nextZeiRange)) ||
                (ready && (_rings.Count!=0 || _elites.Count!=0 || _spaceAttackStarted)));
            if (_doors.Count==0 && !plan) { if (_aimId!=0) ClearProbe(); return false; }
            if (plan) _nextPlan=tick+(_rings.Count>0 && (seekBlue || !OnOculus(from) || _pulseHere)?4:12);
            var target = GetManualJuggerLockTarget() ?? _guardian ?? _spaceLeader ?? GetCircleTeleportTarget(tick);
            if (!_trashMode && target == null)
                foreach (var e in _elites)
                    if (e.IsAlive && (target==null || IsBossLike(e) ||
                        (!IsBossLike(target) && SafeDistance(e)<SafeDistance(target)))) target=e;
            if (_guardian==null && _doors.Count != 0 && !BossAlive() && DoorStep(tick, from, target)) return true;
            if (_aimId != 0) ClearProbe();
            // A channel can keep hitting trash even while native hover is empty.
            if (!_trashMode && plan && _guardian==null && !IsAliveTarget(target) && !MovementLeader(target) && IncludeTrashTargets && (_rings.Count>0 || preparing))
            {
                target=_channelTarget!=0 ? FindAliveMonsterByAcdId(_channelTarget) : null;
                if (!IsAliveTarget(target)) target=Hud.Game.SelectedMonster2;
                if (!IsAliveTarget(target)) target=SpaceFallback(tick);
            }
            else if (!_trashMode && target==null && _spaceAttackStarted && IncludeTrashTargets)
                target=Hud.Game.SelectedMonster2;
            if (plan && ready && _spaceActive && (target==null || (!IsLeader(target) && !IsBossLike(target))) &&
                !_trashMode && ReturnToPack(tick,from)) return true;
            if (circleFirst && plan && target==null && TrySacrifice(tick,from,rush)) return true;
            if (plan && target!=null && (_guardian!=null || target.IsAlive))
            {
                bool elite=IsLeader(target) || IsEliteMinionLike(target);
                _ringPending=false;
                if ((_guardian!=null || elite || _spaceAttackStarted || _rings.Count>0) && PickPosition(tick,from,target,false,ready)) return true;
                if (circleFirst && !recoverShot && (!_ringPending || _shield) && TrySacrifice(tick,from,rush)) return true;
                if ((_guardian!=null || elite) && (ready || !chargeReady) &&
                    from.XYDistanceTo(target.FloorCoordinate)>Math.Min(_conduit?ConduitRange:50f,PestiPick())+5f && BeginGeometry(tick) &&
                    TryProgressToward(tick,from,target.FloorCoordinate,target,ready,"approach_first")) return true;
                }
            return false;
        }

        private const float SpaceAwarenessRange=150f;
        private readonly List<IMonster> _ringTrash=new List<IMonster>();
        private struct PackPoint { public uint Id,World; public int Seen; public IWorldCoordinate Point; }
        private readonly List<PackPoint> _packMemory=new List<PackPoint>(8);
        private int _lastPackKill;

        // Last seen points only guide one approach. Never aim attacks at a cached actor.
        private bool ReturnToPack(int tick,IWorldCoordinate from)
        {
            if (_packMemory.Count==0 || _lastPackKill<=0 || tick<_lastPackKill || tick-_lastPackKill>120 ||
                _guardian!=null || _manualJuggerLockAcdId!=0 || _spaceLeader!=null ||
                _elites.Count!=0 || _doors.Count!=0 || _localPressure>=2 || HealthAtOrBelow(0.50) ||
                Hud.Game.RiftPercentage>=100 || !BeginGeometry(tick)) return false;
            int best=-1;
            float nearest=101;
            for (int i=0;i<_packMemory.Count;i++)
            {
                var e=_packMemory[i];
                if ((e.Id==_skipAcdId && tick<_skipUntilTick) || e.World!=_assistWorld || tick<=e.Seen || tick-e.Seen>300) continue;
                float d=from.XYDistanceTo(e.Point);
                if (d>50 && d<=100 && d<nearest && Math.Abs(from.Z-e.Point.Z)<10 &&
                    BlockingDoor(from,e.Point)==null && ClearLine(from,e.Point,1.6f))
                { best=i; nearest=d; }
            }
            if (best<0 || !TryProgressToward(tick,from,_packMemory[best].Point,null,true,"approach_first")) return false;
            AssistLog("pack_return="+_packMemory[best].Id+" distance="+nearest);
            _lastPackKill=0;
            return true;
        }

        private IMonster TrashRingFocus(IWorldCoordinate from,IWorldCoordinate pt,IMonster current,out int coverage)
        {
            coverage=0;
            int home=0;
            float limit=Math.Min(50f,PestiPick());
            IMonster best=null;
            float score=-1;
            foreach (var mob in _ringTrash)
            {
                var pos=mob.FloorCoordinate;
                if (from.XYDistanceTo(pos)<=limit) home++;
                float d=pt.XYDistanceTo(pos);
                if (d>limit) continue;
                coverage++;
                float rank=50-Math.Abs(d-39)+(mob==current?25:0);
                if (rank>score && TargetVisibleFrom(from,pt,pos)) { score=rank; best=mob; }
            }
            return home>=coverage*2+4 ? null : best;
        }
        private uint _engagedEliteAcd, _engagedEliteWorld;
        private int _engagedEliteUntil;
        private void ClearEngagedElite()
        {
            _engagedEliteAcd=_engagedEliteWorld=0;
            _engagedEliteUntil=0;
        }

        private bool MovementLeader(IMonster e)
        {
            return IsLeader(e) && IsAliveTarget(e,false) && e.WorldId==_assistWorld;
        }

        private void RememberEngagedElite(IMonster e,int tick)
        {
            _engagedEliteAcd=e.AcdId; _engagedEliteWorld=_assistWorld; _engagedEliteUntil=tick+300;
        }

        private uint _returnElite,_hopElite;
        private int _returnUntil,_hopUntil,_nextSacrifice,_sacrificeObserveUntil,_sacrificeChargeBefore;
        private IWorldCoordinate _hopGoal;

        // Each intermediate step must be locally reachable; replan from live data after arrival.
        private int _nextSiphonPlan;
        private bool TrySiphonStep(int tick,IWorldCoordinate from,IMonster target,IPlayerSkill rush)
        {
            if (!AutoSiphonEnabled || !_siphonKeyKnown || _pulseActive || target==null ||
                !IsAliveTarget(target,false) || target.FloorCoordinate==null || target.WorldId!=Hud.Game.Me.WorldId ||
                (tick<_nextSiphonPlan && _nextSiphonPlan-tick<=9)) return false;
            var goal=target.FloorCoordinate;
            float span=from.XYDistanceTo(goal);
            if (span<15 || span>95) return false;
            int stacks;float seconds;
            if (TryGetPowerShift(out stacks,out seconds) && stacks>=GetActivePowerShiftTarget() &&
                seconds*1000>GetActiveLateRefreshWindowMs()) return false;
            _nextSiphonPlan=tick+9;
            if (span<=50 && SiphonPath(target)) return false;
            foreach(var m in Hud.Game.AliveMonsters)
                if (m!=null && !SameMonster(m,target) && SafeDistance(m)<=50 && ReachableAnchor(m,tick) && SiphonPath(m)) return false;
            if (!BeginGeometry(tick) || BlockingDoor(from,goal)!=null) return false;
            bool ready=CanCastBloodRush(rush) && tick>=_nextRush;
            double angle=Math.Atan2(from.Y-goal.Y,from.X-goal.X);
            float radius=Math.Min(_conduit?28f:42f,span-5);
            for(int i=0;i<5;i++)
            {
                double a=angle+(i%2==0?-1:1)*((i+1)/2)*0.32;
                var pt=goal.Offset(radius*(float)Math.Cos(a),radius*(float)Math.Sin(a),(from.Z-goal.Z)*radius/span);
                float step=from.XYDistanceTo(pt);
                if(step>48 || !SafeLanding(pt) || RiskyMelee(pt,target) || !AllowedPoint(pt) || BlockingDoor(from,pt)!=null ||
                    !ClearLine(from,pt,1.6f) || !TargetVisibleFrom(from,pt,goal) || !RingShot(pt,goal)) continue;
                if(ready && step>12 && RushTo(pt,target,tick,"siphon_step")) return true;
                if(step<=16 && WalkTo(from,pt,tick)) return true;
            }
            return span>50 && TryProgressToward(tick,from,goal,target,ready,"siphon_first");
        }

        private bool TryProgressToward(int tick,IWorldCoordinate from,IWorldCoordinate goal,IMonster target,bool canRush,string reason)
        {
            float span=from.XYDistanceTo(goal);
            if (span<10 || (!canRush && tick<_nextStep)) return false;
            float stop=reason=="trash_range" ? 46f : reason=="siphon_first" ? (_conduit?28f:42f) : reason=="approach_first" ? Math.Min(_conduit?28f:47f,PestiPick()-1f) : 5f;
            float length=Math.Min(canRush?43f:15f,span-stop);
            if (length<2) return false;
            var step=from.Offset((goal.X-from.X)*length/span,(goal.Y-from.Y)*length/span,(goal.Z-from.Z)*length/span);
            var screen=step.ToScreenCoordinate(true,true);
            if (screen==null || !IsInsideGameWindow(screen.X,screen.Y) ||
                (reason=="siphon_first" ? (!SafeLanding(step) || RiskyMelee(step,target)) : !SafeCombatStep(step,target)) ||
                (_arcaneRecovery && ArcaneClearance(step)<25f) || !AllowedPoint(step) ||
                BlockingDoor(from,step)!=null || !ClearLine(from,step,1.6f)) return false;
            if (reason=="trash_range" && !_shield && ArcaneMoveNeeded(step,false)) return false;
            if (canRush && (reason!="trash_range" || length>12)) return RushTo(step,target,tick,reason);
            if (!WalkTo(from,step,tick)) return false;
            _nextStep=tick+5; _nextPlan=tick+45;
            return true;
        }

        // Project the future target relative to the current player and camera.
        private bool TargetVisibleFrom(IWorldCoordinate from,IWorldCoordinate landing,IWorldCoordinate enemy)
        {
            var p=from.Offset(enemy.X-landing.X,enemy.Y-landing.Y,enemy.Z-landing.Z).ToScreenCoordinate(_spaceActive,_spaceActive);
            if (p==null) return false;
            float w=Hud.Window.Size.Width,h=Hud.Window.Size.Height;
            return p.X>w*0.045f && p.X<w*0.955f && p.Y>h*0.095f && p.Y<h*0.93f
                && !(p.Y>h*0.80f && Math.Abs(p.X-w*0.5f)<w*0.29f)
                && !IsInsideGlobalClickDangerGuard(p.X,p.Y);
        }

        private bool OnOculus(IWorldCoordinate p)
        {
            return InRing(p,1);
        }

        private bool InRing(IWorldCoordinate p,int kind)
        {
            foreach (var ring in _rings)
                if (!ring.IsDisabled && RingType(ring)==kind && Math.Abs(p.Z-ring.FloorCoordinate.Z)<6 &&
                    p.XYDistanceTo(ring.FloorCoordinate)<=9.5f) return true;
            return false;
        }

        // A missing height sample is not proof of a wall. Require independent
        // floor coverage and reject real props even if a Waller overlaps one.
        private bool CemeteryScene()
        {
            string code=Hud.Game.Me.Scene?.SnoScene?.Code;
            return code!=null && code.StartsWith("x1_westm_graveyard_",StringComparison.OrdinalIgnoreCase);
        }

        private bool OutdoorGapAllowed()
        {
            string scene=Hud.Game.Me.Scene?.SnoScene?.Code;
            if (string.IsNullOrEmpty(scene)) return false;
            return CemeteryScene() || scene.StartsWith("px_tristramfields_",StringComparison.OrdinalIgnoreCase)
                || scene.StartsWith("px_festeringwoods",StringComparison.OrdinalIgnoreCase)
                || scene.StartsWith("caout_boneyard_",StringComparison.OrdinalIgnoreCase)
                || scene.StartsWith("p6_moor",StringComparison.OrdinalIgnoreCase)
                || scene.StartsWith("px_desert_120_border",StringComparison.OrdinalIgnoreCase)
                || scene.StartsWith("x1_pand_ext_120_edge",StringComparison.OrdinalIgnoreCase);
        }

        private static bool LowProp(string code)
        {
            if (string.IsNullOrEmpty(code)) return false;
            string s=code.ToLowerInvariant();
            if (s.Contains("wall") || s.Contains("door") || s.Contains("cliff") ||
                s.Contains("pillar") || s.Contains("barricade") || s.Contains("bridge") ||
                s.Contains("archway") || s.Contains("building")) return false;
            return s.Contains("rock") || s.Contains("boulder") || s.Contains("stone") ||
                s.Contains("fence") || s.Contains("gate");
        }

        private static bool AttackPassableGate(uint sno)
        {
            return sno == (uint)ActorSnoEnum._cemetary_gate_trout_wilderness_no_lock;
        }

        private IActor BlockingDoor(IWorldCoordinate from,IWorldCoordinate to,bool attack=false)
        {
            IActor nearest=null;
            float best=float.MaxValue;
            foreach (var door in _doors)
            {
                if (door.IsDisabled || door.IsOperated || (attack && AttackPassableGate((uint)door.SnoActor.Sno))) continue;
                var p=door.FloorCoordinate;
                float dist=from.XYDistanceTo(p);
                if (dist>=best || Math.Abs(p.Z-from.Z)>9 || dist>from.XYDistanceTo(to)+1 ||
                    SegmentDistance(from,to,p)>4) continue;
                nearest=door; best=dist;
            }
            return nearest;
        }

        private bool StairShot(IWorldCoordinate from,IWorldCoordinate to)
        {
            float rise=to.Z-from.Z, distance=from.XYDistanceTo(to);
            if (_epoch==null || _query==null || !(Math.Abs(rise)>=2.5f && Math.Abs(rise)<=10f && distance>=2 && distance<=50)) return false;
            int steps=(int)Math.Ceiling(distance/0.625f);
            float previous=from.Z;
            uint scene=0;
            for (int i=0;i<=steps;i++)
            {
                float k=(float)i/steps;
                var h=MapRead("height",new object[]{_epoch,from.X+(to.X-from.X)*k,
                    from.Y+(to.Y-from.Y)*k,from.Z+rise*k});
                object ok,flags,sceneId,height;
                if (h==null || !h.TryGetValue("ok",out ok) || !(ok is bool) || !(bool)ok ||
                    !h.TryGetValue("flags",out flags) || !(flags is uint) || ((uint)flags&1)==0 ||
                    !h.TryGetValue("sceneId",out sceneId) || !(sceneId is uint) ||
                    !h.TryGetValue("height",out height) || !(height is float)) return false;
                uint id=(uint)sceneId;
                float z=(float)height;
                if (id==0 || (i>0 && id!=scene) || float.IsNaN(z) || float.IsInfinity(z) ||
                    (i==0 && Math.Abs(z-from.Z)>1.5f) || (i==steps && Math.Abs(z-to.Z)>1.5f) ||
                    (i>0 && (Math.Abs(z-previous)>4f || (z-previous)*Math.Sign(rise)<-1f))) return false;
                scene=id; previous=z;
            }
            return true;
        }

        private static bool TrialObstacle(uint sno,object shape,bool native)
        {
            if (native) return sno==(uint)ActorSnoEnum._x1_lr_shrine_electrified_tieredrift
                && Equals(shape,"NativeCylinderBoundingBoxCandidate");
            return Equals(shape,"ReportedCircleCandidate") &&
                (sno==(uint)ActorSnoEnum._p6_church_pews ||
                 sno==(uint)ActorSnoEnum._x1_westm_graveyard_corpse ||
                 sno==(uint)ActorSnoEnum._trdun_crypt_urn_group_a_02 ||
                 sno==(uint)ActorSnoEnum._x1_lr_shrine_electrified_tieredrift);
        }

        private bool AttackSegmentProps(Dictionary<string,object> seg,IWorldCoordinate from,IWorldCoordinate to,
            out bool knownProp,out bool wallerHit,bool trial=false,bool requireTrialProp=false,bool siphon=false,IMonster siphonTarget=null)
        {
            object value;
            bool trialProp=false;
            knownProp=wallerHit=false;
            for (int i=0;i<2;i++)
            {
                if (!seg.TryGetValue(i==0?"nativeCollisionCandidates":"obstacleCandidates",out value) ||
                    !(value is object[])) return false;
                foreach (var o in (object[])value)
                {
                    var shape=o as Dictionary<string,object>;
                    object code,id;
                    if (shape==null) return false;
                    if (shape.TryGetValue("sno",out id) && Convert.ToUInt32(id)==(uint)ActorSnoEnum._monsteraffix_waller_model)
                    { wallerHit=true; continue; }
                    if (shape.TryGetValue("sno",out id) && AttackPassableGate(Convert.ToUInt32(id)))
                    { knownProp=true; continue; }
                    if (siphon && shape.TryGetValue("sno",out id) &&
                        (IsAssistBridgeSpan((ActorSnoEnum)Convert.ToUInt32(id)) ||
                         IsAssistBridgeSwitch((ActorSnoEnum)Convert.ToUInt32(id))))
                    { knownProp=true; continue; }
                    object shapeKind;
                    if (trial && shape.TryGetValue("sno",out id) && shape.TryGetValue("shape",out shapeKind) &&
                        TrialObstacle(Convert.ToUInt32(id),shapeKind,i==0))
                    {
                        // Only a reported pew footprint on continuous floor may enter the attack trial.
                        if (Convert.ToUInt32(id)==(uint)ActorSnoEnum._p6_church_pews)
                        {
                            object coverage;
                            if (!seg.TryGetValue("terrainCoverageState",out coverage) ||
                                !Equals(coverage,"CoveredByWalkCells")) return false;
                            if (siphon)
                            {
                                if (!_spaceActive || !IsLeader(siphonTarget) || from.XYDistanceTo(to)>50f) return false;
                                // A latched beam can outlive the native cursor sample.
                                bool held=_siphonPulseOwned && !_coreChannel && _channelTarget==siphonTarget.AcdId;
                                if (!held && (!IsActuallySelectedTarget(siphonTarget.AcdId) ||
                                    !PointerMatchesSample() || IsCursorOverClickDangerUi())) return false;
                                knownProp=true;
                            }
                            
                        }
                        trialProp=true;
                        continue;
                    }
                    if (!shape.TryGetValue("code",out code) || !LowProp(code as string)) return false;
                    knownProp=true;
                }
            }
            return !requireTrialProp || trialProp;
        }

        private bool PropShot(IWorldCoordinate from,IWorldCoordinate to,bool blocked,string reason)
        {
            bool stair=blocked && (reason=="NativeElevationStep" || reason=="NativeWalkGap");
            if (Math.Abs(from.Z-to.Z)>(stair?10:6) || BlockingDoor(from,to,true)!=null) return false;
            var seg=Terrain("segment",from,to,0f);
            object value;
            if (seg==null || !seg.TryGetValue("terrainCoverageState",out value)) return false;
            bool gap=(string)value!="CoveredByWalkCells";
            bool knownProp,wallerHit;
            if (!AttackSegmentProps(seg,from,to,out knownProp,out wallerHit)) return false;
            if (stair && StairShot(from,to)) return true;
            if (reason=="NativeElevationStep" || Math.Abs(from.Z-to.Z)>6) return false;
            if (!gap) return !blocked || knownProp || wallerHit;
            if (Math.Abs(from.Z-to.Z)>4 || (!knownProp && !OutdoorGapAllowed()) ||
                !seg.TryGetValue("coveredFractionFromStart",out value)) return false;
            double covered=Convert.ToDouble(value);
            if (!(covered>0 && covered<1)) return false;
            var back=Terrain("segment",to,from,0f);
            if (back==null || !back.TryGetValue("coveredFractionFromStart",out value)) return false;
            double tail=Convert.ToDouble(value);
            return tail>0 && tail<=1 && (1-covered-tail)*from.XYDistanceTo(to)<=(knownProp?10:6);
        }

        private bool ShotPath(IWorldCoordinate from,IWorldCoordinate to,bool requireCoverage,bool siphon=false,IMonster siphonTarget=null,bool confirmedOpening=false)
        {
            var ray=Terrain("corridor",from,to,0f);
            object state,reason;
            if (ray==null || !ray.TryGetValue("state",out state)) return !requireCoverage;
            if ((string)state=="ClearCandidate") return true;
            bool blocked=(string)state=="BlockedCandidate";
            if (!blocked && !requireCoverage) return true;
            if (!ray.TryGetValue("reason",out reason)) return false;
            string kind=reason as string;
            // A confirmed hit on this same line can resolve a walk gap for Siphon only.
            if (siphon && blocked && kind=="NativeWalkGap" && _spaceActive && AutoSiphonEnabled &&
                _shotTrialState==ShotTrialState.Confirmed && SameShotTrial(from,siphonTarget) &&
                SameMonster(_spaceLeader,siphonTarget) && from.XYDistanceTo(to)<=50f &&
                Math.Abs(from.Z-to.Z)<=4f && !AvoidSiphonAnchor(siphonTarget,Hud.Game.CurrentGameTick) &&
                TrialSegmentClear(from,to)) return true;
            bool accepted=(kind=="NativeWalkGap" || kind=="NativeCollisionBox" || kind=="ObstacleFootprint" ||
                kind=="MissingHeightOrScene" || kind=="NativeElevationStep") && PropShot(from,to,blocked,kind);
            // A walk gap is not proof of a sealed wall. Never relax landing, door or Lance checks.
            if (!accepted && siphon && blocked && Math.Abs(from.Z-to.Z)<=4 &&
                (kind=="NativeWalkGap" || kind=="ObstacleFootprint" || kind=="NativeCollisionBox"))
            {
                var seg=Terrain("segment",from,to,0f);
                object ok;
                bool prop,waller;
                accepted=seg!=null && seg.TryGetValue("ok",out ok) && Equals(ok,true) &&
                    AttackSegmentProps(seg,from,to,out prop,out waller,true,false,true,siphonTarget) &&
                    // Only an acknowledged, already held manual opener may use a bare floor gap.
                    (prop || waller || (kind=="NativeWalkGap" && (OutdoorGapAllowed() ||
                        (confirmedOpening && !_spaceActive && _openingOwned && _siphonPulseOwned &&
                         ((object[])seg["nativeCollisionCandidates"]).Length==0 &&
                         ((object[])seg["obstacleCandidates"]).Length==0))));
            }
            return accepted;
        }

        // Attack trials apply only to the current live elite, never to hypothetical landings.
        private enum ShotTrialState { Pending, Confirmed, Rejected }
        private ShotTrialState _shotTrialState;
        private uint _shotTrialAcd, _shotTrialAnn, _shotTrialSource, _shotTrialAttacker;
        private IWorldCoordinate _shotTrialFrom, _shotTrialTo;
        private int _shotTrialTick, _shotTrialAimTick, _shotTrialAimLastTick;
        private long _shotTrialAt;
        private double _shotTrialMs, _shotTrialHp;
        private bool _shotTrialHpLoss;

        private void ResetShotTrial()
        {
            _shotTrialAcd=_shotTrialAnn=0;
            _shotTrialFrom=_shotTrialTo=null;
            _shotTrialState=ShotTrialState.Pending;
            _shotTrialTick=_shotTrialAimTick=_shotTrialAimLastTick=0; _shotTrialAt=0; _shotTrialMs=0;
            _shotTrialHpLoss=false;
        }

        private bool SameShotTrial(IWorldCoordinate from, IMonster target)
        {
            return target!=null && _shotTrialAcd!=0 && target.AcdId==_shotTrialAcd && target.AnnId==_shotTrialAnn
                && target.WorldId==_assistWorld && _shotTrialFrom!=null && _shotTrialTo!=null
                && from.XYDistanceTo(_shotTrialFrom)<4f && target.FloorCoordinate.XYDistanceTo(_shotTrialTo)<2f
                && Math.Abs(from.Z-_shotTrialFrom.Z)<2f && Math.Abs(target.FloorCoordinate.Z-_shotTrialTo.Z)<2f;
        }

        private IWorldCoordinate ShotGround(IWorldCoordinate point)
        {
            var h=MapRead("height",new object[]{_epoch,point.X,point.Y,point.Z});
            object ok,state,flags,height;
            if (h!=null && h.TryGetValue("ok",out ok) && Equals(ok,true)
                && h.TryGetValue("state",out state) && Equals(state,"NativeHeightSample")
                && h.TryGetValue("flags",out flags) && flags is uint && ((uint)flags&1u)!=0
                && h.TryGetValue("height",out height) && height is float)
            {
                float delta=(float)height-point.Z;
                if (Math.Abs(delta)>1.5f && Math.Abs(delta)<=8f) return point.Offset(0,0,delta);
            }
            return point;
        }

        private bool TrialSegmentClear(IWorldCoordinate from,IWorldCoordinate to,bool requireTrialProp=false)
        {
            if (BlockingDoor(from,to,true)!=null) return false;
            var seg=Terrain("segment",from,to,0f);
            object ok;
            bool prop,waller;
            return seg!=null && seg.TryGetValue("ok",out ok) && Equals(ok,true)
                && AttackSegmentProps(seg,from,to,out prop,out waller,true,requireTrialProp);
        }

        private bool LeaderShot(IWorldCoordinate from,IMonster target)
        {
            var to=target.FloorCoordinate;
            if (ShotPath(from,to,false))
            {
                if (_shotTrialAcd==target.AcdId) ResetShotTrial();
                return true;
            }
            if (!_spaceActive || !IsWithinPestilenceTargetRange(target)
                || IsShieldingActive(target) || !ValidTravelPoint(from) || !ValidTravelPoint(to)
                || from.XYDistanceTo(to)>50f || Math.Abs(from.Z-to.Z)>10f) return false;
            bool same=SameShotTrial(from,target);
            if (!IsBuffActive(_snoLandOfTheDead) && !(same && _shotTrialState==ShotTrialState.Confirmed
                && CorpsesAvailable(Hud.Game.CurrentGameTick)))
                    return same && _shotTrialState==ShotTrialState.Confirmed && AutoSiphonEnabled &&
                        SiphonPath(target);
            if (same && _shotTrialState==ShotTrialState.Rejected) return false;
            var ray=Terrain("corridor",from,to,0f);
            object state,reason;
            if (ray==null || !ray.TryGetValue("state",out state) || !Equals(state,"BlockedCandidate")
                || !ray.TryGetValue("reason",out reason))
            {
                if (_shotTrialAcd==target.AcdId) ResetShotTrial();
                return false;
            }
            bool footprint=Equals(reason,"ObstacleFootprint") || Equals(reason,"NativeCollisionBox");
            if (!(footprint || Equals(reason,"NativeWalkGap") || Equals(reason,"NativeElevationStep"))
                || !TrialSegmentClear(from,to,footprint))
            {
                if (_shotTrialAcd==target.AcdId) ResetShotTrial();
                return false;
            }
            var a=ShotGround(from); var b=ShotGround(to);
            if (Math.Abs(a.Z-b.Z)>8f) return false;
            float distance=a.XYDistanceTo(b);
            // The actual model is still used for aiming; only the attack ray ends at the near body edge.
            float trim=Math.Min(distance,Math.Max(0f,target.RadiusScaled-0.35f));
            if (distance>0.01f && trim>0f)
                b=b.Offset((a.X-b.X)*trim/distance,(a.Y-b.Y)*trim/distance,(a.Z-b.Z)*trim/distance);
            if (!TrialSegmentClear(a,b)) return false;
            if (!same)
            {
                ResetShotTrial(); _shotTrialAcd=target.AcdId; _shotTrialAnn=target.AnnId;
                _shotTrialFrom=from.Offset(0,0,0); _shotTrialTo=to.Offset(0,0,0);
                AssistLog("shot_trial=eligible target="+target.AcdId+" reason="+reason+" rawZ="+from.Z+","+to.Z
                    +" groundZ="+a.Z+","+b.Z+" xy="+distance+" trim="+trim);
            }
            return true;
        }

        private bool PendingShotTrial(IMonster target)
        {
            return target!=null && target.AcdId==_shotTrialAcd && _shotTrialState==ShotTrialState.Pending
                && SameShotTrial(Hud.Game.Me.FloorCoordinate,target) && IsBuffActive(_snoLandOfTheDead);
        }

        private bool OwnShotIdentity(uint id)
        {
            return id!=0 && id!=uint.MaxValue && (id==Hud.Game.Me.AcdId || id==Hud.Game.Me.AnnId);
        }

        private void ObserveShotTrial(int tick)
        {
            if (_shotTrialAcd==0 || _shotTrialState!=ShotTrialState.Pending) return;
            var target=_spaceLeader;
            if (!PendingShotTrial(target) || _blockedLeader==_shotTrialAcd || !IsAliveTarget(target)
                || IsShieldingActive(target) || !_castingLance || _assistVk==0 || _inputTarget!=_shotTrialAcd
                || _pulseActive || _siphonPulseOwned || _walkPoint!=null || _rushInFlight
                || _circleTeleportStage!=CircleTeleportStage.Idle || !IsActuallySelectedTarget(_shotTrialAcd)
                || IsPostTeleportSelectionStale(_shotTrialAcd,tick)
                || (_postTeleportReacquireAcdId!=0 && _postTeleportReacquireMoveTick==0)
                || !PointerMatchesSample() || IsCursorOverClickDangerUi() || !IsKeyPhysicallyDown(_assistVk))
            { _shotTrialTick=0; _shotTrialAt=0; return; }
            if (tick==_shotTrialTick) return;
            long now=Stopwatch.GetTimestamp();
            double hp=target.CurHealth;
            uint source=ReadIdentityAttribute(target,Hud.Sno.Attributes.Last_Damage_ACD);
            uint attacker=ReadIdentityAttribute(target,Hud.Sno.Attributes.Last_ACD_Attacked_By);
            double elapsed=_shotTrialAt==0?0:WallClockElapsedMilliseconds(_shotTrialAt,now);
            bool fresh=_shotTrialTick>0 && tick>_shotTrialTick && tick-_shotTrialTick<=6 && elapsed>0 && elapsed<=200;
            if (fresh)
            {
                _shotTrialMs+=elapsed;
                if (hp<_shotTrialHp)
                {
                    _shotTrialHpLoss=true;
                    uint ownTarget=ReadIdentityAttribute(Hud.Game.Me,Hud.Sno.Attributes.Last_ACD_Attacked);
                    bool ownContact=ownTarget==target.AcdId || (target.AnnId!=0 && ownTarget==target.AnnId);
                    bool edge=(_shotTrialSource!=0 && !OwnShotIdentity(_shotTrialSource) && OwnShotIdentity(source))
                        || (_shotTrialAttacker!=0 && !OwnShotIdentity(_shotTrialAttacker) && OwnShotIdentity(attacker));
                    bool solo=System.Linq.Enumerable.Count(Hud.Game.Players)==1;
                    if (ownContact && (edge || solo))
                    {
                        _shotTrialState=ShotTrialState.Confirmed;
                        AssistLog("shot_trial="+(edge?"attributed":"probable_solo")+" target="+target.AcdId+" ms="+_shotTrialMs
                            +" hpBefore="+_shotTrialHp+" hpAfter="+hp+" ownTarget="+ownTarget+" source="+source+" attacker="+attacker);
                        return;
                    }
                }
            }
            _shotTrialTick=tick; _shotTrialAt=now; _shotTrialHp=hp; _shotTrialSource=source; _shotTrialAttacker=attacker;
            if (_shotTrialMs<800) return;
            _shotTrialState=ShotTrialState.Rejected; _blockedLeader=_shotTrialAcd; _nextPlan=tick;
            AssistLog("shot_trial="+(_shotTrialHpLoss?"unattributed":"no_contact")+" target="+target.AcdId
                +" ms="+_shotTrialMs+" hp="+hp+" source="+source+" attacker="+attacker);
            ReleaseAssistInput();
        }

        private bool RingShot(IWorldCoordinate end,IWorldCoordinate enemy)
        {
            bool ok=ShotPath(end,enemy,true);
            return ok;
        }

        private bool RushAim(IWorldCoordinate p)
        {
            return VirtualKeyForAction(_bloodRushKey)>2 ? IsValidCircleTeleportWorldPoint(p) : AllowedPoint(p);
        }

        private int _hopKind, _nextZeiRange;
        private int _returnRingUntil, _ringWalkAfter, _blockedUntil, _walkStarted;
        private float _walkGap;

        private bool NeedRecoverySiphon(int tick)
        {
            if (!_spaceActive || tick>=_blockedUntil || _shield || !AutoSiphonEnabled) return false;
            var hp=Hud.Game.Me.Defense;
            return hp!=null && hp.HealthMax>0 && hp.HealthCur<0.5*hp.HealthMax;
        }

        private void MovementBlocked(int tick)
        {
            _blockedUntil=tick+36;
            _damageUntil=0;
            _walkPoint=null;
            _walkStarted=0;
            _aimTick=0;
            _hopGoal=null;
            _landingUntil=0;
            AssistLog("blocked_move=resume");
        }


        private bool _returning, _ringPending;
        private int _relayAfter;
        private bool TryRelay(int tick,IWorldCoordinate from,IWorldCoordinate end,IMonster target)
        {
            float span=from.XYDistanceTo(end);
            double axis=Math.Atan2(end.Y-from.Y,end.X-from.X);
            for (int i=0;i<6;i++)
            {
                double angle=axis+(i%2==0?1:-1)*(0.45+0.18*(i/2));
                var pt=from.Offset(30*(float)Math.Cos(angle),30*(float)Math.Sin(angle),0);
                if (!SafeLanding(pt) || (_arcaneRecovery && ArcaneClearance(pt)<25f) ||
                    (!ClearLine(from,pt,1.6f) && !RushLanding(from,ref pt)) ||
                    !RushAim(pt) || pt.XYDistanceTo(end)>span-12 || pt.XYDistanceTo(target.FloorCoordinate)>50 ||
                    !TargetVisibleFrom(from,pt,target.FloorCoordinate) || !RingShot(pt,target.FloorCoordinate)) continue;
                if (!SafeCombatStep(pt,target)) continue;
                if (!RushTo(pt,target,tick,"circle_relay")) return false;
                _relayAfter=tick+150;
                _nextPlan=tick+10;
                return true;
            }
            return false;
        }

        private bool TryFirstHop(int tick,IWorldCoordinate from,IMonster target,IWorldCoordinate end,int kind)
        {
            if (_hopGoal!=null || !target.IsAlive || !RingShot(end,target.FloorCoordinate)) return false;
            float dx=end.X-from.X,dy=end.Y-from.Y,span=from.XYDistanceTo(end);
            // A pylon or a pack hazard can cover the entire midpoint.
            float slide=Math.Min(14f,(96-span)*0.5f);
            for(int i=0;i<7;i++)
            {
                float side=i==1?7:i==2?-7:i==5?15:i==6?-15:0;
                float k=0.5f+(i==3?slide:i==4?-slide:0)/span;
                var mid=from.Offset(dx*k-side*dy/span,dy*k+side*dx/span,(end.Z-from.Z)*k);
                if (from.XYDistanceTo(mid)>48 || mid.XYDistanceTo(end)>48 || !SafeLanding(mid) ||
                    (_arcaneRecovery && ArcaneClearance(mid)<25f) ||
                    (_conduit && mid.XYDistanceTo(target.FloorCoordinate)>Math.Max(ConduitRange,from.XYDistanceTo(target.FloorCoordinate))) ||
                    !RushAim(mid) || (!ClearLine(from,mid,1.6f) && !RushLanding(from,ref mid))) continue;
                var landing=end;
                if (mid.XYDistanceTo(landing)>48 || (WallBetween(mid,landing) &&
                    (!RushLanding(mid,ref landing) || !InRing(landing,kind) || !RingShot(landing,target.FloorCoordinate)))) continue;
                int preferred;
                CircleScore(landing,HealthAtOrBelow(0.35),PreferBlue(),out preferred);
                if (preferred!=kind || ArcaneMoveNeeded(landing,true) || !SafeCombatStep(mid,target,true,false) || !SafeCombatStep(landing,target,true) ||
                    landing.XYDistanceTo(target.FloorCoordinate)>Math.Min(_conduit?ConduitRange:50f,PestiPick()) ||
                    !TargetVisibleFrom(from,landing,target.FloorCoordinate) || BlockingDoor(mid,landing)!=null) continue;
                if (RecentRushMiss(mid,tick) || RecentRushMiss(landing,tick)) continue;
                if (!RushTo(mid,target,tick,kind==1?"oculus_first":"triune_first")) return false;
                _hopGoal=landing.Offset(0,0,0); _hopKind=kind; _hopElite=target.AcdId; _hopUntil=tick+240;
                return true;
            }
            return false;
        }

        private bool FinishHop(int tick,IWorldCoordinate from,IPlayerSkill rush)
        {
            var end=_hopGoal;
            var elite=FindAliveMonsterByAcdId(_hopElite);
            int preferred;
            bool hurt=HealthAtOrBelow(0.35), blue=PreferBlue();
            CircleScore(end,hurt,blue,out preferred);
            if ((_manualJuggerLockAcdId!=0 && _manualJuggerLockAcdId!=_hopElite) ||
                (elite!=null && !IsBossLike(elite) && IsLeader(elite) && _manualJuggerLockAcdId==0 && !CanRouteToElite(elite,tick)) ||
                preferred!=_hopKind ||
                tick>_hopUntil || elite==null || !elite.IsAlive || !InRing(end,_hopKind) || RiskyMelee(end,elite,CanCommitCircle(end))
                || (_guardian!=null && _guardian.AcdId!=_hopElite) ||
                end.XYDistanceTo(elite.FloorCoordinate)>((_guardian==null || _guardian.AcdId!=elite.AcdId) &&
                    (IsLeader(elite) || IsBossLike(elite) || IsEliteMinionLike(elite)) && ConduitActive()?ConduitRange:50f)
                || !SafeLanding(end) || ArcaneMoveNeeded(end,true) || from.XYDistanceTo(end)>50 ||
                !RushAim(end) || !TargetVisibleFrom(from,end,elite.FloorCoordinate))
            { _hopGoal=null; _nextPlan=tick; AssistLog("hop=retarget"); return false; }
            if (!CanCastBloodRush(rush) || tick<_nextRush-32) return false;
            if (!BeginGeometry(tick) || (!ClearLine(from,end,1.6f) && !RushLanding(from,ref end)) ||
                !InRing(end,_hopKind) || !RingShot(end,elite.FloorCoordinate))
            { _hopGoal=null; _nextPlan=tick; AssistLog("hop=replan"); return false; }
            double landingScore=CircleScore(end,hurt,blue,out preferred);
            if (preferred!=_hopKind || RecentRushMiss(end,tick) || !SafeCombatStep(end,elite,true) ||
                !TargetVisibleFrom(from,end,elite.FloorCoordinate) || BlockingDoor(from,end)!=null ||
                end.XYDistanceTo(elite.FloorCoordinate)>Math.Min(50f,PestiPick())) { _hopGoal=null; _nextPlan=tick; return false; }
            // The first hop may itself have landed in an equally useful circle.
            if (!_pulseHere && !hurt && elite.AcdId!=_blockedLeader && !BuffUpgrade(CircleScore(from,hurt,blue),landingScore) &&
                from.XYDistanceTo(elite.FloorCoordinate)<=Math.Min(_conduit?ConduitRange:50f,PestiPick()) &&
                TargetVisibleFrom(from,from,elite.FloorCoordinate) && RingShot(from,elite.FloorCoordinate))
            { _hopGoal=null; _nextPlan=tick; AssistLog("hop=hold_buff"); return false; }
            // Keep the destination pending while the bounded refresh guard gives combat a turn.
            if (!hurt && !_arcaneRecovery && !GuardianStaging(_guardian) &&
                ProtectRushRefresh(tick,true)) return false;
            if (!RushTo(end,elite,tick,_hopKind==1?"oculus_second":"triune_second")) return false;
            _hopGoal=null;
            return true;
        }

        private bool BloodRushCostsLife(IPlayerSkill rush)
        {
            if (rush==null || IsBuffActive(266258u) || IsBuffActive(472910u) ||
                string.Equals(rush.RuneNameEnglish,"Hemostasis",StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                var free=Hud.Game.Me.Powers.GetBuff(465821u);
                if (free!=null && free.IconCounts!=null)
                    foreach (int count in free.IconCounts) if (count>0) return false;
                return true;
            }
            catch { return false; }
        }

        private bool PreserveCorpseWindow(int tick,bool fresh)
        {
            if (!CorpsesAvailable(tick,fresh)) return false;
            // Only discount incidental corpses for a ready Guardian without a usable Lance target.
            return _castingLance || !GuardianCombatReady(_guardian) || _guardian.WorldId!=_assistWorld ||
                LanceAimUsable(_guardian);
        }

        private bool SacrificeReady(int tick,IPlayerSkill rush,bool freshCorpses=false)
        {
            bool staging=_spaceActive && GuardianStaging(_guardian);
            if (freshCorpses && _sacrificeGuardian!=0 && (!staging || _guardian.AcdId!=_sacrificeGuardian))
                return false;
            if (rush==null || !CanCastBloodRush(rush) || rush.Charges<=0 || !BloodRushCostsLife(rush))
                return false;
            if (staging)
            {
                if (GuardianCombatReady(_guardian)) return false;
                var from=Hud.Game.Me.FloorCoordinate;
                var goal=_guardian.FloorCoordinate;
                if (goal==null || from.XYDistanceTo(goal)>Math.Min(50f,PestiPick()) ||
                    !TargetVisibleFrom(from,from,goal)) return false;
            }
            else if (Hud.Game.Me.Powers.BuffIsActive(_snoLandOfTheDead) || PreserveCorpseWindow(tick,freshCorpses))
                return false;
            if (!_shield && (tick<_damageUntil || _coldRisk)) return false;
            var me=Hud.Game.Me;
            var hp=me.Defense;
            if (hp==null || !(hp.HealthMax>0) || !(hp.HealthCur>0.35*hp.HealthMax)) return false;
            var lotd=me.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_LandOfTheDead);
            if (lotd==null || !lotd.IsOnCooldown || lotd.CooldownStartTick<=0 || lotd.CooldownFinishTick-tick<=48) return false;
            bool passive=false;
            foreach(var p in me.Powers.UsedPassives) if(p!=null && p.Sno==465037u) {passive=true;break;}
            if (!passive) return false;
            var buff=me.Powers.GetBuff(465037u);
            int idx=1+(int)lotd.Key;
            return buff!=null && buff.IconCounts!=null && idx>=0 && idx<buff.IconCounts.Length && buff.IconCounts[idx]==0;
        }

        // Spend an already eligible sacrifice on a useful pickup, never an extra cast.
        private bool SafeSacrificeGlobe(IWorldCoordinate from,IWorldCoordinate pt,IMonster target)
        {
            if (!IsAliveTarget(target) || pt==null || InCircle(from) || from.XYDistanceTo(pt)>49f ||
                Math.Abs(from.Z-pt.Z)>5 || !AllowedPoint(pt) || !SafeLanding(pt) ||
                NearbyPressure(pt)>=2 || RiskyMelee(pt,target) || GlobeCount(pt)==0 ||
                pt.XYDistanceTo(target.FloorCoordinate)<(_conduit?22f:30f)) return false;
            return BlockingDoor(from,pt)==null && ClearLine(from,pt,1.6f) &&
                KeepsAttack(from,pt,target,Math.Min(ConduitActive()?ConduitRange:49f,PestiPick()));
        }

        private IWorldCoordinate SacrificeGlobe(int tick,IWorldCoordinate from,IMonster target)
        {
            if (_globes.Count==0 || tick<_globeAfter || _shield || !HealthAtOrBelow(0.95) ||
                InCircle(from) || !IsAliveTarget(target) || (!IsLeader(target) && !IsBossLike(target))) return null;
            IWorldCoordinate best=null;
            float score=float.MinValue;
            int tested=0;
            foreach (var pt in _globes)
            {
                float step=from.XYDistanceTo(pt);
                if (step<4 || step>49 || Math.Abs(from.Z-pt.Z)>5 || RecentRushMiss(pt,tick)) continue;
                float value=GlobeCount(pt)*60f-step;
                if (value<=score) continue;
                if (++tested>6) break;
                if (!SafeSacrificeGlobe(from,pt,target)) continue;
                best=pt; score=value;
            }
            return best;
        }

        private bool FirstSiphonHitPending()
        {
            if (!_pulseActive || _channelTarget==0 || _channelLastGain!=_pulseStartedWallTimestamp ||
                _pulseStartedWallTimestamp<=0) return false;
            // Only the first hit gets a bounded turn. No charge is reserved.
            double age=WallClockElapsedMilliseconds(_pulseStartedWallTimestamp,Stopwatch.GetTimestamp());
            if (age>=Math.Min(200,Math.Max(100,(int)Hud.Game.CurrentLatency))) return false;
            int stacks; float left;
            return !TryGetPowerShift(out stacks,out left) ||
                (stacks<=_buildChannelBestStacks && left<=_channelSeconds+0.01f);
        }

        private bool TrySacrifice(int tick,IWorldCoordinate from,IPlayerSkill rush,IMonster manualAnchor=null,bool stay=false)
        {
            if (_sacrificeObserveUntil!=0)
            {
                if (rush!=null && rush.Charges>=_sacrificeChargeBefore && tick<_sacrificeObserveUntil) return false;
                _sacrificeObserveUntil=0;
            }
            if (tick<_nextSacrifice || _hopGoal!=null || IsPlayerRunning() ||
                (_pulseActive && _channelTarget==0 && _pulseAckDeadlineWallTimestamp>Stopwatch.GetTimestamp()) ||
                !SacrificeReady(tick,rush) || !SafeLanding(from) || !AllowedPoint(from) || !BeginGeometry(tick)) return false;
            var target=manualAnchor ?? _guardian ?? _spaceLeader ?? GetCircleTeleportTarget(tick);
            if (!_spaceAttackStarted && !IsAliveTarget(target) && _guardian==null) return false;
            bool staging=GuardianStaging(_guardian);
            // An in-place sacrifice needs a safe origin, not a Zei-range destination.
            if (!staging && (PreserveCorpseWindow(tick,true) || FirstSiphonHitPending())) return false;
            _nextSacrifice=tick+6;
            var pickup=stay || manualAnchor!=null || staging ? null : SacrificeGlobe(tick,from,target);
            if (pickup!=null && RushTo(pickup,target,tick,"globe"))
            {
                _globeRush=_globeSacrifice=true;
                
                return true;
            }
            if (!RushTo(from.Offset(0,0,0),IsAliveTarget(target)?target:null,tick,"blood_power"))
            {
                _nextSacrifice=tick+18;
                return false;
            }
            _manualSacrifice=manualAnchor!=null;
            AssistLog("bip=cooldown charges="+rush.Charges);
            return true;
        }

        private IMonster _guardian;
        private uint _guardianId, _guardianReadyAcd;
        private int _lossTick,_damageUntil,_damageRearm,_avoidCloseUntil;
        private double _netBase;
        private int _netSince;
        private bool _losingHealth;

        private bool ObserveNetLoss(int tick,double hp)
        {
            if (_netSince==0 || tick<_netSince || tick-_netSince>90)
            {
                _netSince=tick; _netBase=hp; _losingHealth=false;
                return false;
            }
            double loss=_netBase-hp;
            int age=tick-_netSince;
            // Net loss over the existing half-second sample, after healing and Rush cost adjustment.
            _losingHealth=hp<=0.70 && loss>=(hp<=0.50 ? 0.05 : 0.10)-0.00001;
            if (age<30) return false;
            _netSince=tick; _netBase=hp;
            
            return hp<=0.70 && loss>=0.15;
        }

        private int _localPressure, _crowdSince, _nextCrowdMove, _pressureHoldUntil;
        private double _lossPeak;
        private IWorldCoordinate _recentHitPoint;

        // Only a real boss actor supplies a spawn position. Never use a summon or a stale marker.
        private bool GuardianPresent(IMonster mob,int tick)
        {
            if (!RgAutoSnapSiphonAssist || mob.Rarity!=ActorRarity.Boss ||
                mob.AnimationState==AcdAnimationState.Dead ||
                mob.SnoActor.Sno==ActorSnoEnum._x1_lr_boss_terrordemon_a_breathminion) return false;
            if (mob.IsAlive) return true;
            int age=tick-mob.CreatedAtInGameTick;
            return Hud.Game.Me.InGreaterRift && Hud.Game.RiftPercentage>=100 && age>=0 && age<=600 &&
                (mob.AnimationState==AcdAnimationState.Spawn || mob.Untargetable || mob.Invulnerable);
        }

        private bool GuardianStaging(IMonster boss)
        {
            return boss!=null && boss.AcdId!=_guardianReadyAcd && Hud.Game.Me.InGreaterRift &&
                Hud.Game.RiftPercentage>=100 && boss.WorldId==_assistWorld &&
                boss.AnimationState!=AcdAnimationState.Dead &&
                _lastAssist-boss.CreatedAtInGameTick>=0 && _lastAssist-boss.CreatedAtInGameTick<=600 &&
                (!boss.IsAlive || !boss.Attackable || boss.Invulnerable || boss.Untargetable ||
                 boss.Hidden || boss.Invisible || boss.Stealthed || boss.AnimationState==AcdAnimationState.Spawn ||
                 boss.AnimationState==AcdAnimationState.Transform || boss.AnimationState==AcdAnimationState.Cutscene);
        }

        private static bool HeavyLoss(double peak,double health)
        {
            // Crossing into critical health or a fresh loss warrants one escape.
            // Stable low health, regeneration and tiny fluctuations do not.
            return (health<=0.35 && (peak>0.35 || peak-health>=0.05-0.00001))
                || peak-health>=0.35-0.00001;
        }

        private bool TrackDamage(int tick,IWorldCoordinate from)
        {
            var defense=Hud.Game.Me.Defense;
            if (defense==null || defense.HealthMax<=0) return false;
            double hp=defense.HealthCur/(double)defense.HealthMax;
            bool healed=hp>=0.50 && hp>_lossPeak;
            if (_lossTick==0 || tick-_lossTick>30 || hp>=_lossPeak)
            {
                _lossPeak=hp; _lossTick=tick;
            }
            // A Rush can cost life. Never mistake a further burst or critical HP for just that cost.
            bool critical=hp<=0.35;
            // Catch short bursts before the critical threshold, without reacting to the Rush cost alone.
            bool burst=ObserveNetLoss(tick,hp) || HeavyLoss(_lossPeak,hp) || (hp<=0.75 && _lossPeak-hp>=0.25-0.00001);
            
            if (OrdinaryAvoidanceHp>0 && (burst || (hp<=OrdinaryAvoidanceHp/100.0 && _lossPeak-hp>=0.025)) && tick>=_damageRearm)
            {
                _recentHitPoint=from.Offset(0,0,0);
                _damageUntil=tick+(critical?9:18); _damageRearm=_damageUntil;
                _fields.Add(new Danger{Point=_recentHitPoint,Radius=6,End=tick+120,Persistent=true});
                _lossPeak=hp; _lossTick=tick;
            }
            if (_recentHitPoint==null || tick>=_damageUntil || healed || from.XYDistanceTo(_recentHitPoint)>6)
            {
                _damageUntil=0;
                return false;
            }
            return true;
        }

        private static bool PersistentField(ActorSnoEnum sno)
        {
            switch(sno)
            {
                case ActorSnoEnum._monsteraffix_desecrator_damage_aoe:
                case ActorSnoEnum._monsteraffix_plagued_endcloud:
                case ActorSnoEnum._monsteraffix_molten_trail:
                case ActorSnoEnum._x1_monsteraffix_frozenpulse_monster:
                case ActorSnoEnum._x1_monsteraffix_orbiter_projectile:
                case ActorSnoEnum._x1_monsteraffix_avenger_orbiter_projectile:
                case ActorSnoEnum._x1_monsteraffix_orbiter_focalpoint:
                case ActorSnoEnum._x1_monsteraffix_avenger_orbiter_focalpoint:
                    return true;
                default: return false;
            }
        }

        private IMonster _spaceLeader;
        private readonly List<IMonster> _routeLeaders=new List<IMonster>(8);
        private uint _blockedLeader;
        private bool _shield, _coldRisk;
        private struct PulseSample { public IWorldCoordinate Point; public int Since, Seen; }
        private readonly Dictionary<uint,PulseSample> _pulses=new Dictionary<uint,PulseSample>();

        private bool SettledPulse(IActor actor,int tick)
        {
            PulseSample sample;
            var p=actor.FloorCoordinate;
            if (!_pulses.TryGetValue(actor.AcdId,out sample) || tick-sample.Seen>10 || sample.Point.XYDistanceTo(p)>0.6f)
                sample=new PulseSample { Point=p.Offset(0,0,0), Since=tick };
            sample.Seen=tick;
            _pulses[actor.AcdId]=sample;
            return tick-sample.Since>=12;
        }

        // Remember the intended pack separately from the temporary healing channel.
        // A remembered single target should not pin the attack away from a better group.
        private bool WorkingElite(IMonster e,int tick)
        {
            return e!=null && ((_castingLance && _inputTarget==e.AcdId) ||
                (_siphonPulseOwned && _channelTarget==e.AcdId && !AvoidSiphonAnchor(e,tick))) &&
                IsTargetEligibleForLock(e,tick) && IsWithinPestilenceTargetRange(e) && SafeIsOnScreen(e) &&
                e.AcdId!=_blockedLeader;
        }

        private bool CanRouteToElite(IMonster e,int tick)
        {
            return MovementLeader(e) && !IsBossLike(e) && !IsShieldingActive(e) &&
                !IsInvulnerable(e) && !IsSkipped(e,tick) && JuggerAllowed(e);
        }

        // Candidate range and projection are measured FROM the destination. Do the
        // expensive terrain checks only for shortlisted points, before committing.
        private IMonster RingFocus(IWorldCoordinate from,IWorldCoordinate pt,IMonster primary,
            float limit,bool verify,out int coverage)
        {
            coverage=0;
            if (NightmareWell(primary)) return primary;
            if (primary==null || _guardian!=null || _manualJuggerLockAcdId!=0 ||
                primary.AcdId==_remoteSiphonTargetAcdId || IsBossLike(primary)) return primary;
            IMonster best=null;
            float bestDistance=-1;
            for (int i=-1;i<_routeLeaders.Count;i++)
            {
                var e=i<0 ? primary : _routeLeaders[i];
                if (i>=0 && SameMonster(e,primary)) continue;
                if (e==null || e.FloorCoordinate==null || Math.Abs(pt.Z-e.FloorCoordinate.Z)>10) continue;
                float range=pt.XYDistanceTo(e.FloorCoordinate);
                if (range>limit || (i<0 && !IsLeader(e)) ||
                    !TargetVisibleFrom(from,pt,e.FloorCoordinate)) continue;
                if (verify && !RingShot(pt,e.FloorCoordinate)) continue;
                coverage++;
                if (best==null || (best!=primary && range>bestDistance))
                { best=e; bestDistance=range; }
                if (verify || coverage>=4) break;
            }
            return best ?? (!IsLeader(primary) ? primary : null);
        }

        private void SelectSpaceLeader(int tick,IWorldCoordinate from)
        {
            var previous=_spaceLeader;
            _routeLeaders.Clear();
            if (_guardian!=null || _manualJuggerLockAcdId!=0) { ClearEngagedElite(); _packMemory.Clear(); _lastPackKill=0; }
            _spaceLeader=null;
            _blockedLeader=0;
            if (_trashMode || !_spaceActive || !AutoSnapEnabled || _guardian!=null) return;
            float best=float.MaxValue;
            IMonster remembered=null;
            foreach (var e in _elites)
            {
                if (!CanRouteToElite(e,tick)) continue;
                _routeLeaders.Add(e);
                if (_manualJuggerLockAcdId==0 && e.IsElite && from.XYDistanceTo(e.FloorCoordinate)<=100)
                {
                    for (int j=_packMemory.Count-1;j>=0;j--) if (_packMemory[j].Id==e.AcdId) _packMemory.RemoveAt(j);
                    if (_packMemory.Count>=12) _packMemory.RemoveAt(0);
                    _packMemory.Add(new PackPoint { Id=e.AcdId,World=_assistWorld,Seen=tick,Point=e.FloorCoordinate.Offset(0,0,0) });
                }
                if (_manualJuggerLockAcdId==0 && SameMonster(e,previous) && IsWithinPestilenceTargetRange(e) &&
                    WorkingElite(e,tick))
                    RememberEngagedElite(e,tick);
                if (e.AcdId==_engagedEliteAcd && _engagedEliteWorld==_assistWorld && tick<=_engagedEliteUntil)
                    remembered=e;
                float distance=SafeDistance(e);
                float rank=distance+(distance>50?150:0)+(SafeIsOnScreen(e)?0:35)+(e.Rarity==ActorRarity.Rare?0:12)
                    -(SameMonster(e,previous)?8:0)-(e.AcdId==_remoteSiphonTargetAcdId?25:0);
                if (SameMonster(e,previous) &&
                    distance<=50 && IsActuallySelectedTarget(e.AcdId)) rank-=40;
                if (rank<best) { best=rank; _spaceLeader=e; }
            }
            if (_enWell!=null && CanRouteToElite(_enWell,tick) && SiphonPath(_enWell))
            { _spaceLeader=_enWell; return; }
            if (remembered!=null && _manualJuggerLockAcdId==0 &&
                (_spaceLeader==null || _spaceLeader.AcdId!=_remoteSiphonTargetAcdId)) _spaceLeader=remembered;
            var shared=_manualJuggerLockAcdId==0 ? SharedSiphonLeader(tick) : null;
            if (shared!=null) _spaceLeader=shared;
            // When a pack moves or dies, try a second leader from the held buff
            // before giving up the circle to chase a remembered target.
            if (shared==null && _manualJuggerLockAcdId==0 && _spaceLeader!=null &&
                _rings.Count!=0 && _elites.Count>1 && InCircle(from) &&
                (!IsWithinPestilenceTargetRange(_spaceLeader) || SafeDistance(_spaceLeader)>50 ||
                 !TargetVisibleFrom(from,from,_spaceLeader.FloorCoordinate)) && BeginGeometry(tick))
            {
                int ignored;
                _spaceLeader=RingFocus(from,from,_spaceLeader,Math.Min(50f,PestiPick()),true,out ignored) ?? _spaceLeader;
            }
            if (_spaceLeader!=null && SafeDistance(_spaceLeader)<=50 && BeginGeometry(tick) && !LeaderShot(from,_spaceLeader))
                _blockedLeader=_spaceLeader.AcdId;
        }

        // Adopt an actual fresh hover, not just the estimated probe point.
        private void CommitPackHover(int tick)
        {
            var old=_spaceLeader;
            if (old==null || !IsLeader(old) || IsBossLike(old) || _manualJuggerLockAcdId!=0 ||
                _pulseActive || _lastPluginCursorMoveTick>=tick || _guardian!=null ||
                _remoteSiphonTargetAcdId==old.AcdId || WorkingElite(old,tick) || IsCursorOverClickDangerUi()) return;
            var hit=Hud.Game.SelectedMonster2;
            if (!IsAliveTarget(hit) || hit.AcdId==old.AcdId || !IsLeader(hit) || IsBossLike(hit) || IsJuggernautPack(hit) ||
                IsPostTeleportSelectionStale(hit.AcdId,tick) || IsShieldingActive(hit) || IsInvulnerable(hit) ||
                IsIllusionOrClone(hit) || IsSkipped(hit,tick) || AvoidSiphonAnchor(hit,tick) ||
                !IsPreferredSiphonAnchorUsable(hit) || !IsWithinPestilenceTargetRange(hit) ||
                SafeWorldDistance(old,hit)>AdjacentEliteHoverMaxWorldYards) return;
            if (!IsTargetEligibleForLock(hit,tick) ||
                !ShotPath(Hud.Game.Me.FloorCoordinate,hit.FloorCoordinate,false)) return;
            _spaceLeader=hit;
            RememberEngagedElite(hit,tick);
            _lockedTargetAcdId=hit.AcdId;
            _lockedTargetKeepUntilTick=tick+LockedTargetKeepTicks;
            if (_reacquireAcdId==old.AcdId) _reacquireAcdId=hit.AcdId;
            if (_returnElite==old.AcdId) _returnElite=hit.AcdId;
            _probeBody=0;
            RememberVerifiedHoverPoint(hit.AcdId,Hud.Window.CursorX,Hud.Window.CursorY,tick);
            RememberEngagementFocus(hit,tick);
            AssistLog("elite_swap="+old.AcdId+" to="+hit.AcdId);
        }

        private bool ReadyLeader(int tick)
        {
            var e=_spaceLeader;
            return _spaceActive && _blockedLeader==0 && IsAliveTarget(e) && !AvoidSiphonAnchor(e,tick)
                && IsPreferredSiphonAnchorUsable(e) && !IsShieldingActive(e) && IsWithinPestilenceTargetRange(e);
        }

        private bool WallBetween(IWorldCoordinate a,IWorldCoordinate b)
        {
            var hit=Terrain("corridor",a,b,0.5f);
            object state;
            return hit!=null && hit.TryGetValue("state",out state) && (string)state=="BlockedCandidate";
        }

        private bool ProtectedFromFrozen()
        {
            // Check actual immunity so a new seasonal hero without the Altar unlock still dodges.
            if (_shield || IsBuffActive(79528u)) return true; // Ignore Pain
            try { return Hud.Game.Me.GetAttributeValueAsInt(Hud.Sno.Attributes.Freeze_Immune,uint.MaxValue,0)>0; }
            catch { return false; }
        }

        private static bool FrozenDue(int tick,int created,bool immune)
        {
            // FreeHUD uses a three-second fuse at 60 game ticks per second.
            int age=tick-created;
            // Allow one additional tenth of a second for scan and cast latency without CC immunity.
            return created>0 && age>=(immune?120:114) && age<180;
        }

        // P73 = Echoing Nightmare. The event bomb is also used outside these arenas.
        private const float NightmareRadius=11.5f; // DangerousSkillOverlays 9.5 + 2 yards
        private bool _nightmare, _meteorHere;
        private IMonster _enWell;
        private int _enCheck;
        private static bool NightmareWell(IMonster m)
        {
            return m!=null && m.SnoActor!=null && m.SnoActor.Sno==ActorSnoEnum._p73_swarmrift_spawner;
        }

        private bool UsableWell(IMonster m,int tick)
        {
            return NightmareWell(m) && m.WorldId==Hud.Game.Me.WorldId && IsAliveTarget(m) &&
                m.FloorCoordinate!=null && !IsSkipped(m,tick) && IsWithinPestilenceTargetRange(m) &&
                ReachableAnchor(m,tick);
        }

        private void CheckNightmare(int tick)
        {
            string scene=Hud.Game.Me.Scene?.SnoScene?.Code;
            _nightmare=scene!=null && scene.StartsWith("p73_",StringComparison.OrdinalIgnoreCase);
            if (!_nightmare || _trashMode || !AutoSnapEnabled || _manualJuggerLockAcdId!=0)
            { _enWell=null; _enCheck=0; return; }
            if (_enWell!=null && !UsableWell(_enWell,tick)) { _enWell=null; _enCheck=0; }
            if (tick<_enCheck && tick>=_enCheck-6) return;
            _enCheck=tick+6;
            IMonster best=null;
            float rank=float.MaxValue;
            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (!UsableWell(m,tick)) continue;
                float score=SafeDistance(m)-(SameMonster(m,_enWell)?8:0);
                if (score>=rank || (_spaceActive && !SiphonPath(m))) continue;
                rank=score; best=m;
            }
            _enWell=best;
        }

        // The EN generator may be a destructible IActor absent from AliveMonsters.
        private IActor _generator;
        private IWorldCoordinate _trail, _laneStart, _arenaCenter;
        private int _trailUntil, _centerUntil, _clearTrailUntil;
        private uint _lastSource;
        private void ClearNightmareRoute()
        {
            _laneStart=_arenaCenter=_trail=null;
            _trailUntil=_centerUntil=_clearTrailUntil=0;
            _lastSource=_trailLead=_trailUsed=0;
        }
        private uint _wellInput, _trailUsed;
        private int _wellRetry, _routeCheck, _trailSide;
        private readonly List<IActor> _runners=new List<IActor>(16);

        private void ReadNightmareRoute(IWorldCoordinate from)
        {
            uint previous=_generator==null?0:_generator.AcdId;
            _generator=null; _runners.Clear();
            if (!_nightmare || !_spaceActive || _trashMode || _manualJuggerLockAcdId!=0)
            { ClearNightmareRoute(); return; }
            int tick=_lastScan;
            if (tick>=_trailUntil) _trail=_laneStart=null;
            var scene=Hud.Game.Me.Scene;
            if (scene!=null && scene.MaxX-scene.PosX>=100 && scene.MaxY-scene.PosY>=100 &&
                from.X>=scene.PosX && from.X<=scene.MaxX && from.Y>=scene.PosY && from.Y<=scene.MaxY)
                _arenaCenter=from.Offset((scene.PosX+scene.MaxX)*0.5f-from.X,(scene.PosY+scene.MaxY)*0.5f-from.Y,0);
            bool destroyed=false;
            float nearest=float.MaxValue;
            foreach (var a in Hud.Game.Actors)
            {
                if (a==null || a.WorldId!=_assistWorld || a.SnoActor==null || a.IsDisabled || a.AcdId==0) continue;
                var sno=a.SnoActor.Sno;
                if (sno!=ActorSnoEnum._p73_swarmrift_spawner && sno!=ActorSnoEnum._p73_fallenlunatic_a &&
                    sno!=ActorSnoEnum._p73_fallenlunatic_a_nonspawner) continue;
                var p=a.FloorCoordinate;
                if (!ValidTravelPoint(p) || Math.Abs(p.Z-from.Z)>16 || (a is IMonster && !((IMonster)a).IsAlive)) continue;
                if (sno==ActorSnoEnum._p73_swarmrift_spawner)
                {
                    if (a.Hitpoints<=0)
                    {
                        if (a.AcdId==_lastSource) destroyed=true;
                        continue;
                    }
                    float rank=from.XYDistanceTo(p)-(previous==a.AcdId?10:0);
                    if (rank<nearest) { nearest=rank; _generator=a; }
                    continue;
                }
                if (a.Hitpoints<=0 && !(a is IMonster) && a.Untargetable) continue;
                if (from.XYDistanceTo(p)<65) _fields.Add(new Danger { Point=p, Radius=12 });
                if (sno==ActorSnoEnum._p73_fallenlunatic_a && _runners.Count<32) _runners.Add(a);
            }
            if (_generator!=null)
            {
                _lastSource=_generator.AcdId;
                _centerUntil=_trailUntil=0;
                _trail=_laneStart=null;
                float longest=0;
                foreach (var runner in _runners)
                {
                    var q=runner.FloorCoordinate;
                    float length=q.XYDistanceTo(_generator.FloorCoordinate);
                    if (length>longest && SegmentDistance(from,_generator.FloorCoordinate,q)<22)
                    { longest=length; _laneStart=q; }
                }
                if (_observedGenerator!=_generator.AcdId || _generator.Hitpoints<_wellHp)
                {
                    if (_observedGenerator==_generator.AcdId && _wellSince!=0)
                        AssistLog("en_hp_fell="+_generator.AcdId+" hp="+_generator.Hitpoints);
                    _observedGenerator=_generator.AcdId; _wellHp=_generator.Hitpoints;
                    _wellSince=0; _wellRetry=0;
                }
                return;
            }
            if (_lastSource!=0)
            {
                AssistLog("en_lost="+_lastSource+" zeroHp="+destroyed);
                _lastSource=0;
                _centerUntil=tick+180;
                _clearTrailUntil=tick+(destroyed?42:8);
                _laneStart=_trail=null;
            }
            if (tick<_clearTrailUntil) return;
            // One scout hop per fresh lead. Require two separated runners on a common bearing.
            float far=0;
            foreach (var a in _runners)
            {
                var p=a.FloorCoordinate;
                float d=from.XYDistanceTo(p);
                if (d<18 || d<=far) continue;
                foreach (var b in _runners)
                {
                    var q=b.FloorCoordinate;
                    float near=from.XYDistanceTo(q);
                    if (near<6 || near>d-7 || SegmentDistance(from,p,q)>Math.Min(6f,near*0.32f)) continue;
                    if (a.SummonerAcdDynamicId!=0 && b.SummonerAcdDynamicId!=0 &&
                        a.SummonerAcdDynamicId!=b.SummonerAcdDynamicId) continue;
                    far=d; _laneStart=q;
                    // Use a short extension of the observed stream, even after moving off its axis.
                    float scale=18f/Math.Max(7f,q.XYDistanceTo(p));
                    _trail=p.Offset((p.X-q.X)*scale,(p.Y-q.Y)*scale,0);
                    _trailLead=a.AcdId; _trailUntil=tick+65; break;
                }
            }
        }

        private uint _trailLead, _observedGenerator;
        private int _wellSince;
        private float _wellHp;
        private bool RouteNightmare(int tick,IWorldCoordinate from,bool escape)
        {
            if (!_nightmare || _trashMode || _manualJuggerLockAcdId!=0 || _rushInFlight || IsManualCursorOverrideActive(tick) ||
                tick<_routeCheck || (!escape && (tick<_blockedUntil || tick<_nextRush)) ||
                !CanCastBloodRush(ResolveBloodRushSkill())) return false;
            bool center=_generator==null && _trail==null;
            bool scout=!center && _generator==null;
            var goal=center?_arenaCenter:scout?_trail:_generator.FloorCoordinate;
            if (goal==null || (scout && _trailUsed==_trailLead) ||
                (center && (escape || tick>=_centerUntil || _guardian!=null || _shield && InCircle(from)))) return false;
            float gap=from.XYDistanceTo(goal);
            if (center && gap<=32) { _centerUntil=0; return false; }
            if (!escape && !scout && !center && ((gap<=49 && AllowedPoint(goal)) || tick<_wellRetry)) return false;
            bool flank=!center && _laneStart!=null && _laneStart.XYDistanceTo(goal)>6;
            _routeCheck=tick+5;
            if (!BeginGeometry(tick)) return false;
            double bearing=Math.Atan2(goal.Y-from.Y,goal.X-from.X);
            IWorldCoordinate best=null;
            float score=float.MaxValue;
            for (int i=0;i<10;i++)
            {
                float hop=i<5?Math.Min(46f,center?gap-10:scout?Math.Max(24,gap-12):Math.Max(27,gap-30)):23f;
                int k=i%5;
                if (flank && k==0) continue;
                double angle=bearing+(k==0?0:(k%2==1?1:-1)*(_trailSide==0?1:-1)*(k<3?0.53:1.03));
                var pt=from.Offset(hop*(float)Math.Cos(angle),hop*(float)Math.Sin(angle),0);
                float left=pt.XYDistanceTo(goal);
                float clearance=flank?SegmentDistance(_laneStart,goal,pt):30f;
                if (clearance<15 || (center && left>gap-12) || (scout && left>=gap-3) ||
                    (!center && !scout && (left<16 || (left>46 && left>gap-6))) ||
                    !AllowedPoint(pt) || !SafeLanding(pt) || RecentRushMiss(pt,tick) ||
                    !ClearLine(from,pt,2.5f) || !RushLanding(from,ref pt) || !AllowedPoint(pt)) continue;
                int pressure=NearbyPressure(pt);
                if (!_shield && (pressure>2 || ArcaneExposure(pt)>0 || (escape && pressure>0))) continue;
                float cost=(scout || center?left:Math.Abs(left-33))+pressure*9+
                    Math.Max(0f,21f-clearance)*2f+(k>0 && k%2==0?4:0);
                if (cost<score) { best=pt; score=cost; }
            }
            if (best==null || !RushTo(best,null,tick,center?"en_center":scout?"en_trail":"en_source",escape)) return false;
            if (scout && best.XYDistanceTo(goal)<38) _trailUsed=_trailLead;
            if (!center)
            {
                double cross=(goal.X-from.X)*(best.Y-from.Y)-(goal.Y-from.Y)*(best.X-from.X);
                if (Math.Abs(cross)>1) _trailSide=cross>0?0:1;
            }
            AssistLog("en_route="+(center?"center":scout?"trail":"source")+" fromGap="+gap+
                " toGap="+best.XYDistanceTo(goal)+" flank="+flank+" runners="+_runners.Count);
            _hopGoal=null;
            return true;
        }

        private bool WellHover(IActor a)
        {
            var m=Hud.Game.SelectedMonster2;
            return a!=null && (m!=null ? m.AcdId==a.AcdId && m.WorldId==_assistWorld : ExactHover(a));
        }

        private bool TryGenerator(int tick,IWorldCoordinate from)
        {
            var a=_generator;
            if (a==null || a.Hitpoints<=0 || a.IsDisabled || tick<_wellRetry || _rushInFlight || !AutoSiphonEnabled ||
                !_siphonKeyKnown || !_lanceKeyKnown || _siphonKey==_lanceKey || IsManualCursorOverrideActive(tick) ||
                from.XYDistanceTo(a.FloorCoordinate)>49 || !AllowedPoint(a.FloorCoordinate)) return false;
            bool lance=IsBuffActive(_snoLandOfTheDead) || CorpsesAvailable(tick);
            int stacks; float left;
            if (LateRefreshAssist && TryGetPowerShift(out stacks,out left) && stacks>0 && left<0.65f) lance=false;
            if (!lance && !StartAllowed(Stopwatch.GetTimestamp(),false)) return false;
            if (_aimId!=a.AcdId) { ClearProbe(); _aimId=a.AcdId; }
            if (_aimTick==tick) return true;
            if (_wellSince!=0 && tick-_wellSince>=90)
            {
                AssistLog("en_no_progress="+a.AcdId+" hp="+a.Hitpoints);
                _wellSince=0; _wellRetry=tick+90; ClearProbe(); return false;
            }
            if (_probeIndex>=5 && !(WellHover(a) && AtAim()))
            { AssistLog("en_no_hover="+a.AcdId); ClearProbe(); _wellRetry=tick+45; return false; }
            if (!YieldCombat()) return true;
            if (WellHover(a) && (_aimTick==0?PointerMatchesSample():AtAim()))
            {
                var key=lance?_lanceKey:_siphonKey;
                if (PressAssist(key,VirtualKeyForAction(key),tick+30))
                {
                    if (_wellSince==0) _wellSince=tick;
                    _wellInput=a.AcdId;
                    AssistLog("en_attack="+a.AcdId+" lance="+lance+" hp="+a.Hitpoints);
                    return true;
                }
                _wellRetry=tick+6; return false;
            }
            var pos=a.FloorCoordinate.ToScreenCoordinate();
            int n=_probeIndex++;
            if (pos==null || !AimAt((int)pos.X,(int)(pos.Y-(n==0?12:n==1?0:n*13)*Hud.Window.Size.Height/1080f),tick)) return false;
            _aimTick=tick;
            return true;
        }

        private void ScanArena(int tick)
        {
            _lastScan = tick;
            var me = Hud.Game.Me.FloorCoordinate;
            int previousRings=_rings.Count, previousSentries=_sentries.Count;
            _shield=IsBuffActive(266254u);
            bool meteor=false;
            int frozen=0;
            bool? protectedFromFrozen=null;
            bool pulse=false;
            if (_pulses.Count!=0)
            {
                _expired.Clear();
                foreach (var pair in _pulses) if (tick-pair.Value.Seen>10) _expired.Add(pair.Key);
                foreach (var id in _expired) _pulses.Remove(id);
            }
            _ringTrash.Clear(); _hasBeam=false;
            _guardianId=GetMonsterAcdId(_guardian); _guardian=null; _waller.Clear(); _globes.Clear(); _rings.Clear(); _sentries.Clear(); _pressure.Clear(); _squirtStacks=0; _doors.Clear(); _elites.Clear(); _seasonElites.Clear();
            for (int i=_fields.Count-1;i>=0;i--) if (_fields[i].End==0 || _fields[i].End <= tick) _fields.RemoveAt(i);
            if (_seenCorpses.Count > 0)
            {
                _expired.Clear();
                foreach (var pair in _seenCorpses) if (tick-pair.Value>300) _expired.Add(pair.Key);
                foreach (var id in _expired) _seenCorpses.Remove(id);
            }
            ReadNightmareRoute(me);
            foreach (var actor in Hud.Game.Actors)
            {
                if (actor == null || actor.IsDisabled || actor.WorldId != _assistWorld || actor.SnoActor == null
                    || !ValidTravelPoint(actor.FloorCoordinate) || me.XYDistanceTo(actor.FloorCoordinate)>(_spaceActive?SpaceAwarenessRange:100f)
                    || Math.Abs(actor.FloorCoordinate.Z-me.Z)>16) continue;
                if (actor.SnoActor.Sno==ActorSnoEnum._monsteraffix_waller_model)
                { _waller.Add(actor); continue; }
                if (actor.SnoActor.Sno==ActorSnoEnum._dh_sentry_addsshield)
                { _sentries.Add(actor.FloorCoordinate); continue; }
                if (actor.SnoActor.Kind==ActorKind.HealthGlobe)
                {
                    if (_globes.Count<32 && me.XYDistanceTo(actor.FloorCoordinate)<=51)
                        _globes.Add(actor.FloorCoordinate);
                    continue;
                }
                if (_nightmare && (actor.SnoActor.Sno==ActorSnoEnum._p73_monsteraffix_swarmrift_deathstart_proxy ||
                    actor.SnoActor.Sno==ActorSnoEnum._p73_monsteraffix_swarmrift_deathexplosion_proxy))
                { _fields.Add(new Danger { Point=actor.FloorCoordinate, Radius=12, Persistent=true }); continue; }
                if (_nightmare && actor.SnoActor.Sno==ActorSnoEnum._belial_groundbomb_event_pending)
                {
                    var center=actor.FloorCoordinate;
                    _fields.Add(new Danger { Point=center, Radius=NightmareRadius });
                    if (!_shield && Math.Abs(me.Z-center.Z)<10 && me.XYDistanceTo(center)<=NightmareRadius)
                        meteor=true;
                    continue;
                }
                if(SeasonalGeyser!=null && (actor.SnoActor.Sno==ActorSnoEnum._x1_adria_geyser_pending ||
                    actor.SnoActor.Sno==ActorSnoEnum._x1_adria_geyser))
                {
                    bool friendly=false;
                    try { friendly=SeasonalGeyser(actor); } catch { }
                    if(friendly) continue;
                }
                float radius = (float)FieldRadius(actor);
                if (radius>0)
                {
                    var sno=actor.SnoActor.Sno;
                    bool ice=sno==ActorSnoEnum._monsteraffix_frozen_iceclusters;
                    if (ice)
                    {
                        if (!protectedFromFrozen.HasValue) protectedFromFrozen=ProtectedFromFrozen();
                        if (protectedFromFrozen.Value && (!_spaceActive || !HealthAtOrBelow(0.35))) continue;
                        if (!protectedFromFrozen.Value) radius+=4.5f;
                    }
                    if (sno==ActorSnoEnum._x1_monsteraffix_frozenpulse_monster && !SettledPulse(actor,tick))
                    {
                        // Avoid landing in a travelling pulse without fleeing it before it settles.
                        _fields.Add(new Danger { Point=actor.FloorCoordinate, Radius=radius, Persistent=true, Pulse=true });
                        continue;
                    }
                    if (Math.Abs(me.Z-actor.FloorCoordinate.Z)<10 && me.XYDistanceTo(actor.FloorCoordinate)<=radius)
                    {
                        if (sno==ActorSnoEnum._x1_monsteraffix_frozenpulse_monster) pulse=true;
                        if (ice && FrozenDue(tick,actor.CreatedAtInGameTick,protectedFromFrozen.Value)) frozen++;
                    }
                    bool soft = PersistentField(sno);
                    bool isPulse=sno==ActorSnoEnum._x1_monsteraffix_frozenpulse_monster;
                    bool orb=soft && !isPulse && sno!=ActorSnoEnum._monsteraffix_desecrator_damage_aoe
                        && sno!=ActorSnoEnum._monsteraffix_plagued_endcloud && sno!=ActorSnoEnum._monsteraffix_molten_trail;
                    _fields.Add(new Danger { Point=actor.FloorCoordinate, Radius=radius, Persistent=ice || soft, Soft=soft, Pulse=isPulse, Orb=orb, Arcane=IsAssistArcaneActor(actor), End=0 });
                    if (_fields[_fields.Count-1].Arcane) _hasBeam=true;
                }
                else if (RingType(actor)!=0) _rings.Add(actor);
                else if (IsAssistClosedDoor(actor)) _doors.Add(actor);
            }
            foreach (var monster in Hud.Game.Monsters)
            {
                if (monster==null || monster.WorldId!=_assistWorld || monster.SnoActor==null || monster.Illusion
                    || !ValidTravelPoint(monster.FloorCoordinate) || me.XYDistanceTo(monster.FloorCoordinate)>(_spaceActive?SpaceAwarenessRange:100f)) continue;
                if (monster.IsAlive && !monster.Hidden && !monster.Untargetable && !monster.Invulnerable &&
                    (monster.Attackable || !monster.IsOnScreen)) _pressure.Add(monster.FloorCoordinate);
                if (_spaceActive && AutoSnapEnabled && _rings.Count>0 && IncludeTrashTargets &&
                    !monster.IsElite && !IsLeader(monster) && !IsBossLike(monster) && IsAliveTarget(monster,false))
                    _ringTrash.Add(monster);
                if (_spaceActive && (monster.IsElite || monster.AcdId==_engagedEliteAcd))
                {
                    for (int j=_packMemory.Count-1;j>=0;j--)
                    {
                        if (_packMemory[j].Id!=monster.AcdId) continue;
                        if (_packMemory[j].World==_assistWorld && tick-_packMemory[j].Seen<=300 &&
                            (monster.AnimationState==AcdAnimationState.Dead ||
                            (!monster.IsAlive && monster.CurHealth<=0 && !IsMorluRecoveryState(monster))))
                            _lastPackKill=tick;
                        _packMemory.RemoveAt(j);
                    }
                }
                if (monster.AcdId==_engagedEliteAcd && (monster.AnimationState==AcdAnimationState.Dead ||
                    (!monster.IsAlive && monster.CurHealth<=0 && !IsMorluRecoveryState(monster))))
                    ClearEngagedElite();
                if (GuardianPresent(monster,tick) && (_guardian==null || SafeDistance(monster)<SafeDistance(_guardian)))
                {
                    if (_guardian==null && _guardianId!=monster.AcdId) { _nextPlan=0; _nextZeiRange=0; }
                    _guardian=monster;
                }
                if (!monster.IsAlive && IsAssistGrotesqueSno(monster.SnoActor.Sno))
                {
                    if (!_seenCorpses.ContainsKey(monster.AcdId))
                        _fields.Add(new Danger { Point=monster.FloorCoordinate.Offset(0,0,0), Radius=25, End=tick+100 });
                    _seenCorpses[monster.AcdId]=tick;
                }
                if (monster.IsAlive && monster.SnoMonster!=null && me.XYDistanceTo(monster.FloorCoordinate)<60)
                {
                    string name=monster.SnoMonster.NameEnglish;
                    if (name=="Blazing Guardian" || name=="Smoldering Construct")
                        _fields.Add(new Danger { Point=monster.FloorCoordinate, Radius=10 });
                }
                if (IsAssistMalletSmashing(monster))
                    _fields.Add(new Danger { Point=monster.FloorCoordinate, Radius=monster.RadiusScaled+14, End=0 });
                if (monster.IsAlive && monster.IsElite && monster.Pack!=null && monster.Pack.MonstersAlive!=null
                    && HasAssistAffix(monster,MonsterAffix.FireChains))
                    foreach (var other in monster.Pack.MonstersAlive)
                        if (other!=null && other.IsAlive && other.AcdId>monster.AcdId && other.WorldId==_assistWorld
                            && ValidTravelPoint(other.FloorCoordinate) && Math.Abs(other.FloorCoordinate.Z-monster.FloorCoordinate.Z)<8)
                            _fields.Add(new Danger { Point=monster.FloorCoordinate, Other=other.FloorCoordinate, Radius=4, Soft=true });
                if (_spaceActive && SeasonalPhase!=null && monster.IsAlive && IsLeader(monster))
                    _seasonElites.Add(monster);
                if (monster.IsAlive && (monster.IsElite || IsBossLike(monster) || (_spaceActive && IsLeader(monster))) &&
                    (IsCircleTeleportEliteTarget(monster) || (IsLeader(monster) && !IsJuggernautPack(monster) &&
                    (_spaceActive ? MovementLeader(monster) : monster.Attackable && !monster.Invulnerable &&
                    !monster.Untargetable && !monster.Hidden)))) _elites.Add(monster);
            }
            var squirt=Hud.Game.Me.Powers.GetBuff(Hud.Sno.SnoPowers.SquirtsNecklace.Sno);
            if (squirt!=null && squirt.Active && squirt.IconCounts!=null)
                foreach (var count in squirt.IconCounts) _squirtStacks=Math.Max(_squirtStacks,(int)count);
            var hp=Hud.Game.Me.Defense;
            if (meteor && !_meteorHere) _nextStep=tick;
            _meteorHere=meteor;
            if (frozen>0 && !_coldRisk) _nextStep=tick;
            if (pulse && !_pulseHere) _nextPlan=tick;
            _pulseHere=pulse;
            _coldRisk=(frozen>0 && HazardAvoidanceHp>0 && HealthAtOrBelow(HazardAvoidanceHp/100.0)) ||
                (pulse && OrdinaryAvoidanceHp>0 && HealthAtOrBelow(OrdinaryAvoidanceHp/100.0));
            if (_rings.Count>previousRings || _sentries.Count>previousSentries) _nextPlan=tick;
            if (GuardianCombatReady(_guardian)) _guardianReadyAcd=_guardian.AcdId;
            if (_spaceActive && RemoteNecromancerTargetAssist && Hud.Game.NumberOfPlayersInGame>1)
                RefreshRemotePrimary(tick,_elites);
            _localPressure=_spaceActive && !_shield ? NearbyPressure(me) : 0;
            if (_localPressure<2) _crowdSince=0;
            else if (_crowdSince==0) _crowdSince=tick;
            if (_spaceActive) SelectSpaceLeader(tick,me);
            UpdateArcaneRecovery(me);
        }

        private double FieldRadius(IActor actor)
        {
            var sno=actor.SnoActor.Sno;
            if (sno==ActorSnoEnum._monsteraffix_molten_deathstart_proxy ||
                sno==ActorSnoEnum._monsteraffix_molten_deathexplosion_proxy ||
                sno==ActorSnoEnum._monsteraffix_molten_firering) return 18;
            if (IsAssistArcaneActor(actor)) return 9;
            if (sno==ActorSnoEnum._monsteraffix_molten_trail) return 5;
            if (sno==ActorSnoEnum._x1_monsteraffix_orbiter_focalpoint ||
                sno==ActorSnoEnum._x1_monsteraffix_avenger_orbiter_focalpoint) return 8;
            switch (actor.SnoActor.Sno)
            {
                // Provisional drop-marker clearance; native radius and timing are recorded for calibration.
                case ActorSnoEnum._coreelitedemon_droppod_warning: return Math.Max(10, actor.RadiusScaled) + 2;
                // FreeHUD may report zero; 8 yards is provisional for Perendi only.
                case ActorSnoEnum._x1_lr_boss_malletdemon_fallingrocks: return Math.Max(8, actor.RadiusScaled + 1);
                case ActorSnoEnum._a2dun_zolt_random_fallingrocks_c: return Math.Max(20, actor.RadiusScaled) + 2;
                case ActorSnoEnum._x1_westmarchbrute_leap_telegraph:
                case ActorSnoEnum._x1_westmarchbrute_b_leap_telegraph:
                case ActorSnoEnum._p2_westmarchbrute_leap_telegraph: return Math.Max(15, actor.RadiusScaled) + 2;
                case ActorSnoEnum._x1_adria_geyser_pending:
                case ActorSnoEnum._x1_adria_geyser: return Math.Max(10, actor.RadiusScaled) + 2;
                case ActorSnoEnum._x1_unique_monster_generic_aoe_dot_cold_10foot: return Math.Max(10, actor.RadiusScaled) + 2;
                case ActorSnoEnum._x1_unique_monster_generic_aoe_dot_cold_20foot: return Math.Max(20, actor.RadiusScaled) + 2;
                case ActorSnoEnum._monsteraffix_desecrator_damage_aoe: return 8;
                case ActorSnoEnum._monsteraffix_plagued_endcloud: return 12;
                case ActorSnoEnum._monsteraffix_frozen_iceclusters: return 15.8;
                case ActorSnoEnum._x1_monsteraffix_frozenpulse_monster: return 16;
                case ActorSnoEnum._x1_monsteraffix_corpsebomber_projectile: return 3.5;
                case ActorSnoEnum._x1_monsteraffix_orbiter_projectile:
                case ActorSnoEnum._x1_monsteraffix_avenger_orbiter_projectile: return 4;
                case ActorSnoEnum._morluspellcaster_meteor_pending:
                case ActorSnoEnum._morluspellcast_meteor_castsphere:
                case ActorSnoEnum._morluspellcaster_meteor_model:
                case ActorSnoEnum._morluspellcaster_meteor_impact: return Math.Max(22, actor.RadiusScaled);
                case ActorSnoEnum._gluttony_gascloud_proxy: return 20;
                case ActorSnoEnum._morluspellcaster_meteor_afterburn: return Math.Max(22,actor.RadiusScaled);
                case ActorSnoEnum._skeletonmage_fire_groundpool:
                case ActorSnoEnum._x1_unique_monster_generic_aoe_dot_poison_10foot:
                case ActorSnoEnum._x1_unique_monster_generic_aoe_dot_fire_10foot: return Math.Max(12,actor.RadiusScaled);
                case ActorSnoEnum._x1_unique_monster_generic_aoe_dot_poison_20foot:
                case ActorSnoEnum._x1_unique_monster_generic_aoe_dot_fire_20foot: return Math.Max(22,actor.RadiusScaled);
                case ActorSnoEnum._butcherlair_floorpanel_lowerleft_telegraph:
                case ActorSnoEnum._butcherlair_floorpanel_lowermid_telegraph:
                case ActorSnoEnum._butcherlair_floorpanel_lowerright_telegraph:
                case ActorSnoEnum._butcherlair_floorpanel_midmiddle_telegraph:
                case ActorSnoEnum._butcherlair_floorpanel_upperleft_telegraph:
                case ActorSnoEnum._butcherlair_floorpanel_uppermid_telegraph:
                case ActorSnoEnum._butcherlair_floorpanel_upperright_telegraph:
                case ActorSnoEnum._butcherlair_floorpanel_lowerleft_active:
                case ActorSnoEnum._butcherlair_floorpanel_lowermid_active:
                case ActorSnoEnum._butcherlair_floorpanel_lowerright_active:
                case ActorSnoEnum._butcherlair_floorpanel_midmiddle_active:
                case ActorSnoEnum._butcherlair_floorpanel_upperleft_active:
                case ActorSnoEnum._butcherlair_floorpanel_uppermid_active:
                case ActorSnoEnum._butcherlair_floorpanel_upperright_active: return Math.Max(12,Math.Min(24,actor.RadiusScaled));
                default: return 0; // Unknown pools are diagnosed, never given guessed radii.
            }

        }

        private bool HealthAtOrBelow(double fraction)
        {
            var hp = Hud.Game.Me.Defense;
            return hp == null || !(hp.HealthMax > 0) || !(hp.HealthCur > hp.HealthMax * fraction);
        }

        private bool SafeLanding(IWorldCoordinate point,bool urgentOnly=false)
        {
            if (!ValidTravelPoint(point)) return false;
            if (_shield) return true;
            bool softDanger = AvoidSoftFields();
            foreach (var zone in _fields)
            {
                // A safe destination and a reason to interrupt an attack are different tests.
                if(urgentOnly && _spaceActive && (!zone.Soft || (zone.Orb && zone.Other==null)) && (HazardAvoidanceHp<=0 || !HealthAtOrBelow(HazardAvoidanceHp/100.0))) continue;
                if(urgentOnly && _spaceActive && zone.Soft)
                {
                    if(zone.Orb && zone.Other==null) { if(Math.Abs(zone.Point.Z-point.Z)<10 && zone.Point.XYDistanceTo(point)<=zone.Radius) return false; continue; }
                    if(OrdinaryAvoidanceHp==0 || !HealthAtOrBelow(OrdinaryAvoidanceHp/100.0)) continue;
                }
                if (_spaceActive && zone.Soft && !softDanger && !(zone.Pulse && !urgentOnly)
                    && !((zone.Pulse || zone.Orb) && HealthAtOrBelow(0.50))) continue;
                if (urgentOnly && zone.Persistent && !(_spaceActive && zone.Soft)) continue;
                if (Math.Abs(zone.Point.Z-point.Z)<10 && (zone.Other==null ? zone.Point.XYDistanceTo(point)
                    : SegmentDistance(zone.Point,zone.Other,point))<=zone.Radius) return false;
            }
            return true;
        }


        private Dictionary<string,object> MapRead(string method, object[] args)
        {
            try { return _query(method,args) as Dictionary<string,object>; }
            catch { _query=null; _provider=null; return null; }
        }

        private bool BeginGeometry(int tick)
        {
            _epoch=null;
            if (_provider==null || !_provider.Enabled || _query==null)
            {
                if (tick<_discoverAt) return false;
                _provider=null; _query=null;
                _discoverAt=tick+90;
                foreach (var plugin in Hud.AllPlugins)
                {
                    if (plugin==null || !plugin.Enabled) continue;
                    var exports=plugin as IEnumerable<KeyValuePair<string,Func<string,object[],object>>>;
                    if (exports==null) continue;
                    foreach (var entry in exports)
                        if (entry.Key=="s7o.MapViewer.v1") { _provider=plugin; _query=entry.Value; break; }
                    if (_provider!=null && _provider.Enabled && _query!=null) break;
                }
            }
            if (_query==null || _provider==null || !_provider.Enabled) return false;
            var context=MapRead("player",NoArgs);
            return context!=null && (bool)context["ok"] && Convert.ToUInt32(context["worldId"])==Hud.Game.Me.WorldId
                && context.TryGetValue("epoch",out _epoch);
        }

        private Dictionary<string,object> Terrain(string operation,IWorldCoordinate a,IWorldCoordinate b,float radius)
        {
            if (_epoch==null || _query==null) return null;
            return MapRead(operation,new object[]{_epoch,a.X,a.Y,a.Z,b.X,b.Y,b.Z,radius});
        }

        private bool ClearLine(IWorldCoordinate a,IWorldCoordinate b,float radius)
        {
            var hit=Terrain("corridor",a,b,radius);
            return hit!=null && (bool)hit["ok"] && (string)hit["state"]=="ClearCandidate";
        }

        // A blocked walk can still have a valid teleport landing. Never inherit
        // a shortened hop that misses the chosen circle or crosses a closed gate.
        private bool RushLanding(IWorldCoordinate from,ref IWorldCoordinate pt)
        {
            if (BlockingDoor(from,pt)!=null) return false;
            var data=Terrain("dash",from,pt,2f);
            if (data==null || !(bool)data["ok"] || (string)data["state"]!="Ready") return false;
            var xyz=data["waypoint"] as float[];
            if (xyz==null || xyz.Length<3) return false;
            var floor=from.Offset(xyz[0]-from.X,xyz[1]-from.Y,xyz[2]-from.Z);
            if (!SafeLanding(floor) || floor.XYDistanceTo(pt)>1 || Math.Abs(floor.Z-pt.Z)>4) return false;
            pt=floor;
            return true;
        }

        private int RingType(IActor actor)
        {
            switch(GetMobilityCircleKind(actor))
            {
                case MobilityCircleKind.Oculus: return 1;
                case MobilityCircleKind.TriuneDamage: return 2;
                case MobilityCircleKind.TriuneCooldown: return 3;
            }
            return actor.SnoActor.Sno==ActorSnoEnum._p2_itempassive_unique_ring_017_dome_teal
                || IsTriuneProxy(actor,Hud.Sno.Attributes.Power_Buff_6_Visual_Effect_None) ? 4 : 0;
        }

        private bool PreferBlue()
        {
            return TriuneCooldownTeleportFallbackEnabled &&
                !IsBuffActive(Hud.Sno.SnoPowers.Generic_PagesBuffInfiniteCasting.Sno);
        }

        private double RingValue(int kind,bool hurt,bool blue)
        {
            if (kind==4 && hurt) return 1100;
            if (kind==3 && blue) return 850;
            if (kind==1) return 330;
            if (kind==2 && (PlanningPhase==PositionPhase.Damage || CorpsesAvailable(_lastAssist))) return 160;
            return 0;
        }

        // Overlap depth and Zei range rank new landings, never displace an equivalent buff.
        private static bool BuffUpgrade(double held,double candidate)
        {
            return held<=0 || candidate>held+100;
        }

        private const float ConduitRange=35f;
        private bool ConduitActive()
        {
            return IsBuffActive(403404u) || IsBuffActive(263029u);
        }

        private enum PositionPhase { Damage, Recovery, Prepare }
        private PositionPhase _positionPhase;
        private PositionPhase PlanningPhase { get { return _positionPhase; } }
        private int _lotdReadyTicks=-1;
        private bool _conduit;
        private int _globeAfter;
        private bool _globeRush, _globeSacrifice;
        private bool _manualSacrifice;
        private bool SacrificeCast { get { return _manualSacrifice || _spaceActive && (_circleTeleportSameCircleRecast || _globeSacrifice); } }

        private void UpdatePositionPhase(int tick)
        {
            var skill=Hud.Game.Me.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_LandOfTheDead);
            _lotdReadyTicks=skill==null || (skill.IsOnCooldown && skill.CooldownFinishTick<=0) ? -1 :
                skill.IsOnCooldown ? Math.Max(0,skill.CooldownFinishTick-tick) : 0;
            var previous=PlanningPhase;
            bool lotd=IsBuffActive(_snoLandOfTheDead);
            // Purple is useful outside LOTD only when a corpse is available.
            var downtime=_lotdReadyTicks>=0 && _lotdReadyTicks<=48 &&
                (_lotdReservationOwner==null || GuardianStaging(_guardian))
                ? PositionPhase.Prepare : PositionPhase.Recovery;
            _positionPhase=lotd?PositionPhase.Damage:downtime;
            var phase=PlanningPhase;
            if (phase==previous) return;
            _nextPlan=tick;
            if (phase==PositionPhase.Prepare) _nextZeiRange=tick;
        }

        private bool _pulseHere;
        private bool AvoidSoftFields()
        {
            return _spaceActive && HealthAtOrBelow(0.35);
        }

        private bool PositionRingUsable(IActor actor,int kind)
        {
            if (actor.IsDisabled) return false;
            if (kind!=1 && kind!=2) return true;
            float minimum=kind!=1 && PlanningPhase==PositionPhase.Prepare ? _lotdReadyTicks/60f+0.5f : 0f;
            if (GuardianStaging(_guardian)) minimum=Math.Max(minimum,1.5f);
            return minimum<=0f || GetMobilityCircleRemainingSeconds(actor)>minimum;
        }
        private bool ProtectedBySentry(IWorldCoordinate pt)
        {
            foreach (var c in _sentries)
                if (Math.Abs(pt.Z-c.Z)<6 && pt.XYDistanceTo(c)<=15.5f) return true;
            return false;
        }

        // Keep optional offensive jumps away from crowded melee hazards.
        private static bool PressureDue(int nearby,int age,bool burst,bool shelter,bool wounded)
        {
            if (nearby<2) return false;
            if (nearby>=5) return true;
            if (shelter && !wounded && (burst || nearby<3)) return false;
            return age>=(wounded?8:burst?30:18);
        }

        // A single pass over the arena snapshot. Ignore bodies at the focus itself.
        private bool PackBearing(IWorldCoordinate center,out double angle)
        {
            double x=0,y=0,total=0;
            int n=0;
            foreach (var m in _pressure)
            {
                double dx=center.X-m.X,dy=center.Y-m.Y,d2=dx*dx+dy*dy;
                if (d2<9 || d2>2500 || Math.Abs(m.Z-center.Z)>=6) continue;
                x+=dx; y+=dy; total+=Math.Sqrt(d2); n++;
            }
            angle=Math.Atan2(y,x);
            return n>=2 && x*x+y*y>total*total*0.09;
        }

        private int NearbyPressure(IWorldCoordinate pt)
        {
            int count=0;
            foreach (var pos in _pressure)
            {
                float x=pos.X-pt.X, y=pos.Y-pt.Y;
                if (x*x+y*y<=144 && Math.Abs(pos.Z-pt.Z)<6 && ++count>=12) break;
            }
            return count;
        }

        // Only the final Oculus landing gets a relaxed margin. Keep escape and transit checks strict.
        private bool CanCommitCircle(IWorldCoordinate pt)
        {
            return _spaceActive && !_arcaneRecovery && _lastAssist>=_avoidCloseUntil &&
                (_shield || (!HealthAtOrBelow(0.70) && !_coldRisk && _lastAssist>=_damageUntil)) &&
                    (OnOculus(pt) || (PreferBlue() && InRing(pt,3)) || InRing(pt,2));
        }

        private bool RiskyMelee(IWorldCoordinate pt,IMonster target,bool commit=false)
        {
            if (_shield) return false;
            if (target!=null && pt.XYDistanceTo(target.FloorCoordinate)<(commit?5f:_conduit?12f:_protectSquirt?22f:18f)) return true;
            if (!commit && NearbyPressure(pt)>=(_protectSquirt?2:4)) return true;
            int near=0;
            foreach (var z in _fields)
                if (Math.Abs(z.Point.Z-pt.Z)<10 && (z.Other==null ? z.Point.XYDistanceTo(pt) :
                    SegmentDistance(z.Point,z.Other,pt))<=z.Radius+(commit?1f:4f) && (++near>=2 || _protectSquirt || !z.Soft)) return true;
            return false;
        }

        private bool SafeCombatStep(IWorldCoordinate pt,IMonster target,bool buff=false,bool final=true)
        {
            bool commit=final && buff && CanCommitCircle(pt);
            return SafeLanding(pt) && WithinCombatBand(pt,target,buff,commit) && !RiskyMelee(pt,target,commit);
        }

        private bool WithinCombatBand(IWorldCoordinate pt,IMonster target,bool buff=false,bool commit=false)
        {
            if (target==null) return true;
            // Range is the fallback for plain ground. Keep the retreat floor even on rings.
            bool closeCover=NeedCover() && ProtectedBySentry(pt);
            // Allow a clean buff edge during recovery, without returning to the recent hit site.
            bool recovering=_lastAssist<_avoidCloseUntil;
            bool cleanEdge=recovering && buff && NearbyPressure(pt)==0 &&
                (_recentHitPoint==null || _recentHitPoint.XYDistanceTo(pt)>=16);
            float min=commit ? 5f : _conduit ? 0f : closeCover ? 32f : recovering ? (cleanEdge?30f:40f) :
                buff ? (PlanningPhase==PositionPhase.Damage ? 18f : 30f) :
                target==_guardian ? (ProtectedBySentry(pt)?40f:45f) : PlanningPhase!=PositionPhase.Damage ? 40f : 0f;
            return pt.XYDistanceTo(target.FloorCoordinate)>=Math.Min(min,PestiPick()-1f);
        }

        private bool InCircle(IWorldCoordinate pt)
        {
            foreach (var a in _rings)
                if (!a.IsDisabled && pt.XYDistanceTo(a.FloorCoordinate)<=9.5f && Math.Abs(pt.Z-a.FloorCoordinate.Z)<6)
                    return true;
            return false;
        }

        private double CircleScore(IWorldCoordinate pt,bool hurt,bool blue)
        {
            int kind;
            return CircleScore(pt,hurt,blue,out kind);
        }

        private double CircleScore(IWorldCoordinate pt,bool hurt,bool blue,out int bestKind)
        {
            double score=0;
            float oculus=10, cooldown=10;
            bestKind=0;
            foreach (var a in _rings)
            {
                if (a.IsDisabled || pt.XYDistanceTo(a.FloorCoordinate)>9.5f || Math.Abs(pt.Z-a.FloorCoordinate.Z)>=6) continue;
                int kind=RingType(a);
                double value=RingValue(kind,hurt,blue);
                if (!PositionRingUsable(a,kind)) continue;
                if (kind==1) oculus=Math.Min(oculus,pt.XYDistanceTo(a.FloorCoordinate));
                if (kind==3) cooldown=Math.Min(cooldown,pt.XYDistanceTo(a.FloorCoordinate));
                if (value>score) { score=value; bestKind=kind; }
            }
            // Reward both effects once, favoring the deepest point of the overlap.
            if (blue && oculus<10 && cooldown<10 && bestKind==3)
            {
                score+=180+(10-Math.Max(oculus,cooldown))*5;
            }
            return score;
        }

        private bool NeedCover()
        {
            return !_shield && _sentries.Count!=0 && HealthAtOrBelow(0.60);
        }

        private double PositionValue(IWorldCoordinate pt,IMonster target,bool hurt,bool blue,bool escape)
        {
            double ring=CircleScore(pt,hurt,blue);
            if (target==null) return ring;
            float range=pt.XYDistanceTo(target.FloorCoordinate);
            if (!escape && range>Math.Min(50f,PestiPick())) return -1000;
            double value=_conduit ? -Math.Abs(range-28)*2 : range>50 ? -range : Math.Min(50,range)*1.25;
            int count=0;
            foreach (var e in _elites)
                if (e.IsAlive && pt.XYDistanceTo(e.FloorCoordinate)<=50 && ++count>=4) break;
            if (!escape && !_conduit && ring>0 && OnOculus(pt)) value+=range;
            return value+ring+count*2+(ProtectedBySentry(pt) && !_shield ? (hurt?95:NeedCover()?65:ring>0?30:range>=40?19:0) : 0);
        }

        private bool KeepsAttack(IWorldCoordinate from,IWorldCoordinate pt,IMonster target,float limit)
        {
            if (target==null) return true;
            var enemy=target.FloorCoordinate;
            return enemy!=null && pt.XYDistanceTo(enemy)<=limit &&
                TargetVisibleFrom(from,pt,enemy) && BlockingDoor(pt,enemy,true)==null &&
                ShotPath(pt,enemy,true);
        }

        private int GlobeCount(IWorldCoordinate pt)
        {
            int count=0;
            foreach (var g in _globes)
                if (Math.Abs(g.Z-pt.Z)<3 && g.XYDistanceTo(pt)<=3 && ++count==4) break;
            return count;
        }

        private struct Choice { public IWorldCoordinate Point; public IMonster Focus; public double Value; public bool Ring, Pickup; }
        private readonly List<Choice> _choices=new List<Choice>(56);
        private static readonly Comparison<Choice> ByValue=(x,y)=>y.Value.CompareTo(x.Value);

        private const int CloseRetreatPenalty=800;

        private bool PickPosition(int tick,IWorldCoordinate from,IMonster target,bool escape,bool canRush,bool arcaneRetreat=false,bool healOnly=false,int crowd=0,bool seasonalRetreat=false,IWorldCoordinate seasonGoal=null)
        {
            bool boss=target!=null && target==_guardian;
            bool staging=boss && !escape && GuardianStaging(target);
            bool retreat=escape && tick<_avoidCloseUntil && target!=null;
            bool elite=target!=null && (boss || IsLeader(target) || IsEliteMinionLike(target));
            _conduit=elite && !boss && !escape && ConduitActive() &&
                (tick>=_pressureHoldUntil || from.XYDistanceTo(target.FloorCoordinate)>Math.Min(50f,PestiPick()));
            float limit=Math.Min(_conduit?ConduitRange:50f,PestiPick());
            float distance=target==null?0:from.XYDistanceTo(target.FloorCoordinate);
            bool lotd=IsBuffActive(_snoLandOfTheDead);
            bool holdingBeam=elite && _siphonPulseOwned && _channelTarget==target.AcdId &&
                !lotd && !CorpsesAvailable(tick);
            bool approach=elite && (((!holdingBeam || tick<_returnRingUntil) && target.AcdId==_blockedLeader) || distance>limit ||
                !TargetVisibleFrom(from,from,target.FloorCoordinate) || (!boss && !IsAliveTarget(target)));
            bool preparing=PlanningPhase==PositionPhase.Prepare;
            bool recovering=PlanningPhase==PositionPhase.Recovery;
            var hp=Hud.Game.Me.Defense;
            bool healTrip=!escape && (!InCircle(from) || HealthAtOrBelow(0.50)) && (recovering || preparing && HealthAtOrBelow(0.50)) && canRush && _globes.Count>0 && tick>=_globeAfter &&
                hp!=null && hp.HealthMax>0 && hp.HealthCur<=hp.HealthMax*0.75 &&
                target!=null && !_shield && (hp.HealthCur<=hp.HealthMax*0.50 ||
                (!CorpsesAvailable(tick) && (distance<35 || !_pulseActive || hp.HealthCur<=hp.HealthMax*0.65)));
            bool blue=PreferBlue();
            // Move once for real range loss, never for a turret or a small Guardian step.
            bool rangeDue=staging || tick>=_nextZeiRange;
            
            bool holdingBuff=CircleScore(from,false,blue)>0 &&
                (tick>=_avoidCloseUntil || distance>=40);
            bool covered=ProtectedBySentry(from) && distance>=(NeedCover()?32f:40f);
            bool seekCover=elite && NeedCover() && !covered && !holdingBuff && !escape && !_conduit;
            // Do not pin a fresh engagement in melee just because Siphon has connected.
            bool closePack=!_shield && !boss && distance<25f && !holdingBuff && !covered;
            bool needsSpace=(boss || !_shield) && !holdingBuff && !covered && distance<(boss?45f:39f);
            bool zei=elite && !escape && !_conduit && distance<limit-2f && needsSpace &&
                (closePack || (!approach && rangeDue && (boss ? lotd || !_siphonPulseOwned || _channelTarget==0 || RiskyMelee(from,target) : !_weaving && (!_pulseActive || !lotd))));
            bool eliteZei=zei && elite && !boss;
            bool bossSpace=boss && zei && !escape && !_conduit && distance<39 && !holdingBuff;
            bool canWalk=!CanCastBloodRush(ResolveBloodRushSkill());
            if (!escape && !boss && !approach && !zei && _rings.Count==0 && _sentries.Count==0 && !healTrip) return false;
            if (!BeginGeometry(tick)) return false;
            var defense=Hud.Game.Me.Defense;
            bool hurt=defense!=null && defense.HealthMax>0 && defense.HealthCur/(double)defense.HealthMax<=0.35;
            float ideal=Math.Min(_conduit?28f:elite || preparing?49f:45f,limit-0.5f);
            double current=PositionValue(from,target,hurt,blue,escape);
            // Preserve the attack window unless the target or the current position is lost.
            double heldBuff=escape ? 0 : CircleScore(from,hurt,blue);
            bool lostShot=heldBuff>0 && target!=null && (distance>limit ||
                !TargetVisibleFrom(from,from,target.FloorCoordinate) || (!holdingBeam && target.AcdId==_blockedLeader));
            if (!escape && !staging && blue && !hurt && !lostShot && !approach && target!=null &&
                InRing(from,3) && !HealthAtOrBelow(0.50) && !ArcaneMoveNeeded(from,true) && ShotPath(from,target.FloorCoordinate,true)) return false;
            if (approach || lostShot || (zei && (heldBuff<=0 || _pulseHere || hurt))) current=-1000;
            if (boss && !escape && !seekCover && !approach && !zei && _rings.Count==0 && !healTrip) return false;
            bool compareRings=_rings.Count>1 || (blue && _rings.Count==1 && RingType(_rings[0])==3);
            bool settled=!compareRings && !escape && !elite && OnOculus(from);
            if (settled && !healTrip && !lostShot && !_pulseHere && !hurt && !recovering && CircleScore(from,hurt,blue)>0 && !zei &&
                (!preparing || CircleScore(from,hurt,blue)>=RingValue(1,hurt,blue))) return false;
            if (!boss && !lostShot && !zei && !compareRings && !escape && !_pulseHere && !approach && !hurt &&
                !_conduit && OnOculus(from) && lotd && target!=null && ShotPath(from,target.FloorCoordinate,true)) return false;
            _choices.Clear();
            foreach (var a in _rings)
            {
                if (a.IsDisabled) continue;
                int kind=RingType(a);
                if (RingValue(kind,hurt,blue)<=0 || !PositionRingUsable(a,kind)) continue;
                var c=a.FloorCoordinate;
                if (!escape && from.XYDistanceTo(c)>58f && GetMobilityCircleRemainingSeconds(a)<=1.5f) continue;
                bool sameCircle=escape && from.XYDistanceTo(c)<=9.5f && Math.Abs(from.Z-c.Z)<6;
                if (kind==1 && blue)
                {
                    foreach (var b in _rings)
                    {
                        var other=b.FloorCoordinate;
                        if (b.IsDisabled || RingType(b)!=3 || Math.Abs(c.Z-other.Z)>=6 || c.XYDistanceTo(other)>19) continue;
                        AddChoice(c.Offset((other.X-c.X)*0.5f,(other.Y-c.Y)*0.5f,0),from,target,hurt,blue,escape,current,true,sameCircle:sameCircle);
                    }
                }
                foreach (var turret in _sentries)
                {
                    float gap=c.XYDistanceTo(turret);
                    if (gap<1 || gap>25 || Math.Abs(c.Z-turret.Z)>=6) continue;
                    float k=Math.Max(0,(gap-6f)*0.5f)/gap;
                    if (k>0) AddChoice(c.Offset((turret.X-c.X)*k,(turret.Y-c.Y)*k,0),from,target,hurt,blue,escape,current,true,sameCircle:sameCircle);
                }
                AddChoice(c,from,target,hurt,blue,escape,current,true,sameCircle:sameCircle);
                var t=target!=null ? target.FloorCoordinate : from;
                double axis=Math.Atan2(c.Y-t.Y,c.X-t.X);
                float length=c.XYDistanceTo(t);
                // Sample the nearest edge explicitly for rings at either cast limit.
                float span=c.XYDistanceTo(from);
                if (span>9)
                    AddChoice(c.Offset((from.X-c.X)*8/span,(from.Y-c.Y)*8/span,0),from,target,hurt,blue,escape,current,true,sameCircle:sameCircle);
                // Include both edges and sides, leaving a margin inside the ring.
                for (int j=0;j<12;j++)
                {
                    double angle=axis+j*Math.PI/6;
                    var edge=c.Offset(8*(float)Math.Cos(angle),8*(float)Math.Sin(angle),0);
                    AddChoice(edge,from,target,hurt,blue,escape,current,true,sameCircle:sameCircle);
                    if (sameCircle || j%3==0 || CemeteryScene())
                        AddChoice(c.Offset(4*(float)Math.Cos(angle),4*(float)Math.Sin(angle),0),from,target,hurt,blue,escape,current,true,sameCircle:sameCircle);
                }
                if (Math.Abs(length-ideal)<8)
                    AddChoice(c.Offset((ideal-length)*(float)Math.Cos(axis),(ideal-length)*(float)Math.Sin(axis),0),
                        from,target,hurt,blue,escape,current,true,sameCircle:sameCircle);
            }

            // Range-only repositioning is periodic; circles and survival retain priority.
            if ((zei || approach || seekCover || escape) && !_shield && !_conduit && elite)
            {
                var aim=target.FloorCoordinate;
                foreach (var turret in _sentries)
                {
                    float d=turret.XYDistanceTo(aim);
                    if (d<18 || d>65 || Math.Abs(turret.Z-from.Z)>6) continue;
                    float k=Math.Max(-14f,Math.Min(14f,ideal-d))/d;
                    var edge=turret.Offset((turret.X-aim.X)*k,(turret.Y-aim.Y)*k,0);
                    if (edge.XYDistanceTo(aim)>=(NeedCover()?32:40))
                        AddChoice(edge,from,target,hurt,blue,escape,current,false);
                }
            }
            if (boss || zei || retreat || (!escape && approach))
            {
                var t=target.FloorCoordinate;
                bool close=_conduit;
                float goal=retreat ? Math.Min(45,limit-1) : ideal;
                // Do not chase ordinary Guardian motion or interrupt an active weave for range alone.
                bool rangeOnly=boss && !escape && !approach && distance<=limit;
                if (boss && !escape && !close && distance>limit && tick<_nextZeiRange &&
                    distance<=limit+2 && TargetVisibleFrom(from,from,t)) rangeOnly=true;
                if (zei || !rangeOnly)
                {
                    double axis=Math.Atan2(from.Y-t.Y,from.X-t.X);
                    for (int i=0;i<(bossSpace?10:eliteZei?8:5);i++)
                    {
                        float radius=close ? goal+(i==0?0:i==1?4:i==2?7:i==3?-5:-10) :
                            bossSpace && i>=5 ? 35f-(i-5)*5f :
                        eliteZei && i>=5 ? goal-10f-(i-5)*7f : goal-i*(zei && (boss || eliteZei)?2:5);
                        bool partial=(eliteZei || bossSpace) && i>=5;
                        if (radius<3 || (zei && (radius<=distance+(partial?6f:2f) ||
                            (!partial && radius<Math.Min(40f,limit-1f))))) continue;
                        for (int j=-4;j<=4;j++)
                        {
                            double angle=axis+j*(bossSpace && partial?0.70:0.37);
                            var pt=from.Offset(t.X-from.X+radius*(float)Math.Cos(angle),t.Y-from.Y+radius*(float)Math.Sin(angle),0);
                            int before=_choices.Count;
                            AddChoice(pt,from,target,hurt,blue,escape,current,false,bossFallback:bossSpace && partial);
                            if (partial && _choices.Count>before)
                            {
                                var choice=_choices[before];
                                choice.Value-=40; // Prefer full-range candidates before intermediate gains.
                                _choices[before]=choice;
                            }
                        }
                    }
                }
            }
            // Only seek a flank when repositioning is already justified.
            double bearing=0;
            // Ordinary damage retreats keep a firing lane. Imminent hazards and critical HP retain escape priority.
            bool keepLane=crowd==0 && retreat && elite && !boss && !hurt && !healOnly && !arcaneRetreat &&
                !_shield && !_coldRisk && SafeLanding(from,true);
            bool crossPack=seasonalRetreat && keepLane && canRush;
            double opposite=crossPack?Math.Atan2(target.FloorCoordinate.Y-from.Y,target.FloorCoordinate.X-from.X):0;
            if(crossPack)
            {
                for(int side=-2;side<=2;side++)
                {
                    double a=opposite+side*0.52;
                    for(int radius=10;radius<=16;radius+=6)
                        AddChoice(target.FloorCoordinate.Offset(radius*(float)Math.Cos(a),radius*(float)Math.Sin(a),0),
                            from,target,hurt,blue,true,current,false);
                }
            }
            bool flank=(crowd>0 || keepLane) && elite && !boss && PackBearing(target.FloorCoordinate,out bearing);
            if (flank)
            {
                var center=target.FloorCoordinate;
                for (int j=-1;j<=1;j++)
                {
                    double a=bearing+j*0.50;
                    for (int radius=45;radius>=25;radius-=10)
                        AddChoice(center.Offset(radius*(float)Math.Cos(a),radius*(float)Math.Sin(a),0),
                            from,target,hurt,blue,true,current,false);
                }
            }
            if (escape || healTrip)
            {
                if (defense!=null && defense.HealthCur<defense.HealthMax)
                {
                    for (int i=0;i<_globes.Count;i++)
                    {
                        var globe=_globes[i];
                        AddChoice(globe,from,target,hurt,blue,escape,current,InCircle(globe),true);
                        if (!hurt && defense.HealthCur>defense.HealthMax*0.70) continue;
                        // Sample a shared pickup point for nearby drops, bounded to one per globe.
                        for (int j=i+1;j<_globes.Count;j++)
                        {
                            var other=_globes[j];
                            float separation=globe.XYDistanceTo(other);
                            if (separation<=3 || separation>5.8f || Math.Abs(globe.Z-other.Z)>2) continue;
                            var center=globe.Offset((other.X-globe.X)/2,(other.Y-globe.Y)/2,0);
                            AddChoice(center,from,target,hurt,blue,escape,current,InCircle(center),true);
                            break;
                        }
                    }
                }
                if (_meteorHere && escape && !canRush && !healOnly)
                    for (int i=0;i<12;i++)
                        AddChoice(from.Offset(15f*(float)Math.Cos(i*Math.PI/6),15f*(float)Math.Sin(i*Math.PI/6),0),
                            from,target,hurt,blue,true,current,false);
                if (escape && !healOnly) for (int j=0;j<12;j++)
                {
                    double angle=j*Math.PI/6;
                    for (int dist=hurt && !canRush?5:10;dist<=40;dist+=hurt && !canRush && dist<15?5:10)
                        AddChoice(from.Offset(dist*(float)Math.Cos(angle),dist*(float)Math.Sin(angle),0),from,target,hurt,blue,true,current,false);
                }
            }
            if (crowd>0 || keepLane)
            {
                // Never break a live channel for an equally crowded or unusable destination.
                
                for (int i=_choices.Count-1;i>=0;i--)
                {
                    var c=_choices[i]; var pos=c.Point;
                    float step=from.XYDistanceTo(pos);
                    int count=NearbyPressure(pos);
                    float range=target==null?0:pos.XYDistanceTo(target.FloorCoordinate);
                    bool ring=CircleScore(pos,hurt,blue)>0, cover=ProtectedBySentry(pos);
                    bool across=crossPack && range>=9 && range<=17 && step<=49 && count<=1 &&
                        Math.Cos(Math.Atan2(pos.Y-target.FloorCoordinate.Y,pos.X-target.FloorCoordinate.X)-opposite)>0.40 &&
                        !RiskyMelee(pos,target,true) && ArcaneExposure(pos)==0 && SafeLanding(pos);
                    if ((crowd>0 ? count>Math.Min(1,crowd-2) || step<5 : count>Math.Min(1,_localPressure)) || (!canRush && step>18) ||
                        (target!=null && (range>Math.Min(50f,PestiPick()) ||
                        !TargetVisibleFrom(from,pos,target.FloorCoordinate) ||
                        (!across && range<(ring || cover ? 18f:25f)))) )
                    { _choices.RemoveAt(i); continue; }
                    // Ease the short-range penalty only for an open, uncrowded firing position.
                    if(across)
                    {
                        // Undo the generic range penalties only for a screened, low-pressure flank.
                        c.Value+=CloseRetreatPenalty+900+(RiskyMelee(pos,target)?1200:0)+550;
                    }
                    if (keepLane && range>=25 && range<35 && count==0 && !(cover && range>=32) &&
                        !RiskyMelee(pos,target)) c.Value+=CloseRetreatPenalty-60;
                    if (ring) c.Value+=360 + (blue && InRing(pos,3)?180:0);
                    if (ring && OnOculus(pos)) c.Value+=90;
                    if (cover) c.Value+=150;
                    if (flank) c.Value+=140*Math.Cos(Math.Atan2(pos.Y-target.FloorCoordinate.Y,
                        pos.X-target.FloorCoordinate.X)-bearing);
                    _choices[i]=c;
                }
            }
            if (arcaneRetreat)
            {
                float here=ArcaneExposure(from);
                for (int i=_choices.Count-1;i>=0;i--)
                {
                    var choice=_choices[i];
                    float exposure=ArcaneExposure(choice.Point);
                    if (exposure>0 && exposure>=here-3f) { _choices.RemoveAt(i); continue; }
                    choice.Value-=exposure*(hurt?20f:12f);
                    if (exposure==0)
                    {
                        choice.Value+=2400;
                        if (choice.Ring && !hurt && !RiskyMelee(choice.Point,target) && NearbyPressure(choice.Point)<2)
                            choice.Value+=260;
                    }
                    else if (choice.Ring) choice.Value+=110;
                    _choices[i]=choice;
                }
            }
            if (zei && !staging && (canRush || canWalk)) _nextZeiRange=tick+(boss?15:eliteZei?30:150);
            if(escape && seasonGoal!=null && !hurt)
            {
                float startGap=from.XYDistanceTo(seasonGoal);
                if(canRush && startGap<61 && !arcaneRetreat && !keepLane)
                    for(int k=0;k<12;k++)
                    {
                        double a=k*Math.PI/6;
                        var side=seasonGoal.Offset(9f*(float)Math.Cos(a),9f*(float)Math.Sin(a),0);
                        if(from.XYDistanceTo(side)<=49 && SafeLanding(side) && ArcaneClearance(side)>8f &&
                            (!arcaneRetreat || ArcaneExposure(side)==0))
                            AddChoice(side,from,target,hurt,blue,true,current,false);
                    }
                for(int k=0;k<_choices.Count;k++)
                {
                    var option=_choices[k];
                    float dist=option.Point.XYDistanceTo(seasonGoal);
                    if(dist<startGap && ArcaneClearance(option.Point)>8f && SafeLanding(option.Point))
                        option.Value+=Math.Min(2400.0,(startGap-dist)*65)+(dist<=12?900:0);
                    _choices[k]=option;
                }
            }
            _choices.Sort(ByValue);
            IWorldCoordinate fallback=null;
            bool fallbackClear=false;
            int ground=0,far=0;
            // Reserve checks for intermediate distances; a sorted list otherwise spends the whole budget at 49 yards.
            int[] zeiBands=bossSpace?new int[6]:eliteZei?new int[6]:null;
            IWorldCoordinate relay=null;
            IMonster relayFocus=null, original=target;
            IActor ringDoor=null;
            foreach (var choice in _choices)
            {
                if (healOnly && !choice.Pickup) continue;
                target=choice.Focus;
                if (!choice.Ring)
                {
                    if (bossSpace && !choice.Pickup && !choice.Ring && choice.Point.XYDistanceTo(target.FloorCoordinate)<40 &&
                        (BlockingDoor(from,choice.Point)!=null || !ClearLine(from,choice.Point,1.6f))) continue;
                    if (zeiBands!=null && !choice.Pickup)
                    {
                        float shortfall=ideal-choice.Point.XYDistanceTo(target.FloorCoordinate);
                        int band=shortfall<=2.5f?0:shortfall<=5.5f?1:shortfall<=9f?2:shortfall<=13f?3:shortfall<=20f?4:5;
                        if (bossSpace) band=shortfall<10?0:Math.Max(1,Math.Min(5,(int)Math.Round((35-choice.Point.XYDistanceTo(target.FloorCoordinate))/5)+1));
                        if (zeiBands[band]>=(bossSpace?(band==0?18:4):3)) continue;
                        zeiBands[band]++;
                    }
                    if (!choice.Pickup && ++ground>(bossSpace?38:escape?28:zei && (boss || eliteZei)?18:9)) continue;
                }
                var pt=choice.Point;
                if (!escape && !choice.Pickup && LeavesTrashFocus(from,pt)) continue;
                bool attackRing=choice.Ring && !escape && !choice.Pickup && !boss && _spaceActive && AutoSnapEnabled;
                if (attackRing && target!=null && _routeLeaders.Count>1)
                {
                    int ignored;
                    target=RingFocus(from,pt,target,limit,true,out ignored);
                    if (target==null || (target!=choice.Focus && !SafeCombatStep(pt,target,true))) continue;
                }
                if (choice.Ring && !escape && _doors.Count!=0)
                {
                    var door=BlockingDoor(from,pt);
                    if (door!=null)
                    {
                        if (ringDoor==null && target!=null && IsAssistBreakableDoor(door) &&
                            from.XYDistanceTo(door.FloorCoordinate)<=45 && RingShot(pt,target.FloorCoordinate))
                            ringDoor=door;
                        continue;
                    }
                }
                if (from.XYDistanceTo(pt)>49.5f)
                {
                    if (escape || !choice.Ring || target==null || ++far>18) continue;
                    int kind;
                    if (CircleScore(pt,hurt,blue,out kind)<=0) continue;
                    float span=from.XYDistanceTo(pt);
                    if (canRush && span<=96f && TryFirstHop(tick,from,target,pt,kind)) return true;
                    if (!boss && (canRush || canWalk) && RingShot(pt,target.FloorCoordinate) &&
                        TryProgressToward(tick,from,pt,target,canRush,"circle_approach")) return true;
                    if (!boss && canRush && relay==null && RingShot(pt,target.FloorCoordinate)) { relay=pt; relayFocus=target; }
                    continue;
                }
                bool returnRing=_returning && choice.Ring && !escape;
                bool rushReady=canRush && ((!escape && approach && tick<_returnRingUntil) || (eliteZei && closePack) || tick>=_nextRush || returnRing || escape || (choice.Ring && tick>=_nextRush-32 && OnOculus(pt)));
                bool clear=ClearLine(from,pt,1.6f);
                if (!clear && (crowd>0 || keepLane || !rushReady || (escape && !hurt && !retreat && !choice.Pickup && !choice.Ring && !arcaneRetreat && !_coldRisk) || !RushLanding(from,ref pt))) continue;
                if (escape && !clear && !SafeLanding(pt)) continue;
                if (bossSpace && !choice.Ring && !choice.Pickup && !clear && pt.XYDistanceTo(target.FloorCoordinate)<40) continue;
                if (choice.Pickup && (GlobeCount(pt)==0 || (healOnly && (NearbyPressure(pt)>=2 ||
                    (target!=null && pt.XYDistanceTo(target.FloorCoordinate)<20))))) continue;
                // A blocked hover alone must not pull a ranged player back into melee.
                if (!escape && !boss && elite && !_conduit && !choice.Ring && !choice.Pickup &&
                    pt.XYDistanceTo(target.FloorCoordinate)<Math.Min(distance,Math.Min(40f,limit-1f))) continue;
                if (eliteZei && !choice.Ring && !choice.Pickup)
                {
                    float newRange=pt.XYDistanceTo(target.FloorCoordinate);
                    if (newRange<=distance+(newRange<Math.Min(40f,limit-1f)?6f:2f)) continue;
                }
                if (arcaneRetreat && ArcaneExposure(pt)>0 && ArcaneExposure(pt)>=ArcaneExposure(from)-3f) continue;
                if (!escape && (choice.Ring && !choice.Pickup ? ArcaneMoveNeeded(pt,true) : _arcaneRecovery && ArcaneClearance(pt)<25f)) continue;
                if (!escape && !clear && !SafeCombatStep(pt,target,choice.Ring || choice.Pickup)) continue;
                if (attackRing && !clear && (!TargetVisibleFrom(from,pt,target.FloorCoordinate) ||
                    BlockingDoor(from,pt)!=null || (target!=original && RiskyMelee(pt,original,CanCommitCircle(pt))))) continue;
                if (choice.Ring && !escape && (!InCircle(pt) || (!choice.Pickup && CircleScore(pt,hurt,blue)<=0))) continue;
                if (!clear && !escape && choice.Ring && !choice.Pickup && !_pulseHere && !hurt && current>-999 &&
                    !BuffUpgrade(heldBuff,CircleScore(pt,hurt,blue))) continue;
                if ((crowd>0 || keepLane) && BlockingDoor(from,pt)!=null) continue;
                bool rescue=escape && hurt && !healOnly && crowd==0;
                int pressureAfter=rescue?NearbyPressure(pt):0;
                if (rescue && !canRush && BlockingDoor(from,pt)!=null) continue;
                if (rescue && pressureAfter>_localPressure && pressureAfter>=2 && SafeLanding(from,true)) continue;
                bool safer=rescue && clear && (pressureAfter<_localPressure || (pressureAfter==0 && GlobeCount(pt)>0)) && !RiskyMelee(pt,target) &&
                    ArcaneExposure(pt)<=ArcaneExposure(from) && BlockingDoor(from,pt)==null;
                if (target!=null && (escape ? !safer && !KeepsAttack(from,pt,target,limit) :
                    (pt.XYDistanceTo(target.FloorCoordinate)>limit ||
                    !(choice.Ring ? RingShot(pt,target.FloorCoordinate) : ShotPath(pt,target.FloorCoordinate,true)))))
                {
                    if (!escape) continue;
                    // A voluntary globe run may never strand us. Preserve a last resort for real danger.
                    if (!keepLane && crowd==0 && fallback==null && (!healOnly || hurt) &&
                        (clear || (canRush && RushAim(pt)))) { fallback=pt; fallbackClear=clear; }
                    continue;
                }

                if (choice.Ring && !escape) _ringPending=true;
                // For a small correction keep the charge, unless it can pay for BiP.
                if (!escape && choice.Ring && !choice.Pickup && clear && from.XYDistanceTo(pt)<=8f &&
                    tick>=_nextStep && tick>=_ringWalkAfter && !_weaving && !_pulseActive &&
                    !InCircle(from) && InCircle(pt) && NearbyPressure(pt)<2 &&
                    (!rushReady || !SacrificeReady(tick,ResolveBloodRushSkill(),true)) && WalkTo(from,pt,tick))
                {
                    _nextStep=tick+5; _ringWalkAfter=tick+30;
                    if (attackRing && target!=original && MovementLeader(target)) RememberEngagedElite(target,tick);
                    AssistLog("circle_walk="+from.XYDistanceTo(pt));
                    return true;
                }
                string why=crowd>0 ? "pressure" : healOnly ? "heal" : escape ? (_meteorHere?"en_meteor":arcaneRetreat?"arcane_recovery":retreat?"close_damage":tick<_damageUntil?"damage":"hazard") :
                    choice.Pickup?"globe":choice.Ring?"circle":_conduit?"conduit":boss?"boss":"approach";
                if (rushReady && RushAim(pt) && RushTo(pt,!IsAliveTarget(target,!attackRing)?null:target,tick,why,escape))
                {
                    _globeRush=choice.Pickup;
                    if (elite && !escape && !choice.Ring) _nextZeiRange=tick+150;
                    
                    return true;
                }
                // GenMonk-style short return when both charges are gone. WalkTo
                // checks the route for hazards and rechecks the hover before pressing.
                bool walkBack=(returnRing || (choice.Ring && !OnOculus(from))) && !canRush && tick>=_ringWalkAfter && from.XYDistanceTo(pt)<=18 &&
                    !_weaving && !_pulseActive && OnOculus(pt);
                if ((!healOnly || (!canRush && tick>=_nextStep && from.XYDistanceTo(pt)<=15 && BlockingDoor(from,pt)==null && RecoveryWalkAllowed(from,pt,tick))) && clear && (escape || walkBack || (canWalk && tick>=_nextStep && (boss || approach || zei || _blockedLeader!=0 || (choice.Ring && from.XYDistanceTo(pt)<=18)))) && AllowedPoint(pt) && WalkTo(from,pt,tick))
                {
                    _nextStep=tick+5;
                    if (attackRing && target!=original && MovementLeader(target)) RememberEngagedElite(target,tick);
                    if (healOnly) _globeAfter=tick+45;
                    if (walkBack) _ringWalkAfter=tick+30;
                    else if (!escape) _nextPlan=tick+45;
                    if (elite && !escape && !choice.Ring) _nextZeiRange=tick+150;
                    
                    return true;
                }
            }
            if (ringDoor!=null && !_ringPending && !boss && !_weaving && !_travelActive &&
                _siphonKeyKnown && _siphonKey!=_bloodRushKey && _siphonKey!=_lanceKey &&
                (ringDoor.AcdId!=_doorSkip || tick>=_doorRetry) && IsValidCircleTeleportWorldPoint(ringDoor.FloorCoordinate))
            {
                if (_aimId==ringDoor.AcdId && (_clickCount>=2 || _probeIndex>=ProbeX.Length))
                { _doorSkip=_aimId; _doorRetry=tick+60; ClearProbe(); }
                else if (StartAllowed(Stopwatch.GetTimestamp(),false) && ProbeStep(ringDoor,tick,true)) return true;
            }
            if (relay!=null && !_conduit && !_returning && tick>=_relayAfter &&
                tick>=_nextRush && TryRelay(tick,from,relay,relayFocus)) return true;
            if (fallback!=null && (!arcaneRetreat || hurt || !SafeLanding(from,true)))
            {
                if ((canRush && RushAim(fallback) && RushTo(fallback,null,tick,"panic",true)) ||
                    (fallbackClear && WalkTo(from,fallback,tick)))
                {
                    if (MovementLeader(original) && _guardian==null && _manualJuggerLockAcdId==0)
                        RememberEngagedElite(original,tick);
                    _returnRingUntil=tick+180;
                    _nextPlan=tick;
                    
                    return true;
                }
            }
            return false;
        }

        private void AddChoice(IWorldCoordinate pt,IWorldCoordinate from,IMonster target,bool hurt,bool blue,bool escape,double current,bool ring,bool pickup=false,bool sameCircle=false,bool bossFallback=false)
        {
            float step=pt.XYDistanceTo(from);
            if (!escape && !pickup && LeavesTrashFocus(from,pt)) return;
            if (!escape && ring && !pickup && AwayFromSeason(from,pt,_lastAssist)) return;
            if (!escape && (ring && !pickup ? ArcaneMoveNeeded(pt,true) : _arcaneRecovery && ArcaneClearance(pt)<25f)) return;
            if (!escape && RecentRushMiss(pt,_lastAssist)) return;
            bool far=step>49.5f;
            if ((far && (!ring || escape || step>SpaceAwarenessRange)) || step<2 || Math.Abs(pt.Z-from.Z)>(far?16:10)
                || !SafeLanding(pt) || (!far && !IsValidCircleTeleportWorldPoint(pt))) return;
            int coverage=0;
            if (ring && !escape && !pickup && _spaceActive && AutoSnapEnabled && IncludeTrashTargets &&
                _guardian==null && _manualJuggerLockAcdId==0 && _elites.Count==0 && _routeLeaders.Count==0 &&
                target!=null && !target.IsElite && !IsLeader(target) && _ringTrash.Count>0)
            {
                target=TrashRingFocus(from,pt,target,out coverage);
                if (target==null) return;
            }
            if (ring && !escape && !pickup && _spaceActive && AutoSnapEnabled && target!=null && _guardian==null && _routeLeaders.Count>0)
            {
                var primary=target;
                target=RingFocus(from,pt,primary,Math.Min(_conduit?ConduitRange:50f,PestiPick()),false,out coverage);
                if (target==null)
                {
                    return;
                }
                // Changing aim cannot make a dangerous landing next to the old target safe.
                if (target!=primary && RiskyMelee(pt,primary,CanCommitCircle(pt))) return;
            }
            float range=target==null?0:pt.XYDistanceTo(target.FloorCoordinate);
            if (!escape && (target==null || range>Math.Min(_conduit?ConduitRange:50f,PestiPick()))) return;
            bool commit=!escape && ring && !pickup && CanCommitCircle(pt);
            if (!escape && (RiskyMelee(pt,bossFallback?null:target,commit) ||
                (!bossFallback && !WithinCombatBand(pt,target,ring || pickup,commit))))
            {
                
                return;
            }
            bool retreat=target!=null && _lastAssist<_avoidCloseUntil;
            if (retreat && !_conduit && range<35 && !escape && !ring && !ProtectedBySentry(pt)) return;
            
            bool visible=target==null || TargetVisibleFrom(from,pt,target.FloorCoordinate);
            if (!escape && !visible) return;
            double score=PositionValue(pt,target,hurt,blue,escape);
            if (!escape && !_shield)
                score-=(ArcaneExposure(pt)-ArcaneExposure(from))*(hurt?6:3);
            if (target!=null && !escape)
            {
                var delta=from.Offset(target.FloorCoordinate.X-pt.X,target.FloorCoordinate.Y-pt.Y,target.FloorCoordinate.Z-pt.Z).ToScreenCoordinate();
                var origin=from.ToScreenCoordinate();
                if (delta!=null && origin!=null) score+=Math.Min(1,Math.Abs(delta.X-origin.X)/(Hud.Window.Size.Width*0.17))*7;
                if (PlanningPhase!=PositionPhase.Prepare && target!=_guardian && !IsLeader(target) && range>45) score-=(range-45)*1.7;
            }
            if (!escape && pickup)
            {
                if (step<3 || far || range>48 || (range<12 && range<from.XYDistanceTo(target.FloorCoordinate))) return;
                // Keep cooldown recovery active if a blue circle is already occupied.
                if (blue && InRing(from,3) && !InRing(pt,3) && !HealthAtOrBelow(0.50)) return;
                score=HealthAtOrBelow(0.50)?920:250;
                if (blue && InRing(pt,3)) score+=400;
                score+=GlobeCount(pt)*65-step*0.5;
            }
            else if (!escape)
            {
                bool coverMove=ring && hurt && !_shield && !ProtectedBySentry(from) && ProtectedBySentry(pt);
                
                if (!ring && target!=_guardian && current>-999 &&
                    !(NeedCover() && ProtectedBySentry(pt) && !ProtectedBySentry(from))) return;
                if (!ring && target==_guardian && current>-999 && step<8) return;
                if (!coverMove && current>-999 && !ring && CircleScore(from,hurt,blue)>0 && from.XYDistanceTo(target.FloorCoordinate)<=(_conduit?ConduitRange:50)) return;
                
                if (ring && current>-999 && !coverMove && !_pulseHere &&
                    !BuffUpgrade(CircleScore(from,hurt,blue),CircleScore(pt,hurt,blue))) return;
                if (ring && _pulseHere && OnOculus(from) && OnOculus(pt)) score+=110;
                
                if (commit)
            {
                // Healthy circle acquisition uses hazard checks, not mob count.
                // Prefer an open edge with Zei range, but allow a close ring over empty ground.
                    if (!_shield) score-=Math.Min(3,NearbyPressure(pt))*4;
                    score-=Math.Max(0,25-range)*3;
                }
                
                
                if (score<=current+(ring?6:2)) return;
                if (far) score-=(commit?10:20); // Prefer one cast for equivalent circles.
                score-=step*(commit?0.16:0.10);
            }
            else
            {
                // Rank escape safety independently of offensive buffs and Sentry placement.
                int pressure=NearbyPressure(pt);
                score=(target==null?0:range>=40 && range<=50?250-Math.Abs(range-47):
                    range>50?50-Math.Min(100,range-50):range*3);
                bool shelter=target!=null && range>=32 && range<=50 && ProtectedBySentry(pt) && pressure<2;
                if (shelter) score+=NeedCover()?220:45;
                if (!shelter && pressure<2 && HealthAtOrBelow(0.50) && ProtectedBySentry(pt))
                    score+=GlobeCount(pt)>0?110:65;
                if (blue && !hurt && sameCircle && visible && range<=50 && InRing(pt,3) &&
                    !RiskyMelee(pt,target) && pressure<=_localPressure) score+=650;
                if (retreat && range<35 && !shelter) score-=CloseRetreatPenalty;
                if (target!=null && range<18) score-=900;
                score-=pressure*(hurt?500:130);
                if (RiskyMelee(pt,target)) score-=1200;
                if (!hurt && pressure==0 && ring && visible && range<=50)
                    score+=sameCircle && !RiskyMelee(pt,target) ? 460 : 150;
                // Prefer globes along an escape route.
                if (_globes.Count>0 && (hurt || (visible && range<=50)))
                {
                    var hp=Hud.Game.Me.Defense;
                    if (hp!=null && hp.HealthCur<hp.HealthMax)
                    {
                        int count=GlobeCount(pt);
                        if (count>0 && pressure<3 && (target==null || range>=25)) score+=hurt ? 450+90*count :
                            hp.HealthCur<=0.70*hp.HealthMax ? 200+80*count : 8*count;
                    }
                }
                score-=step*0.65;
            }
            if (escape && (!visible || range>50)) score-=hurt?100:600;
            _choices.Add(new Choice { Point=pt, Focus=target, Value=score+Math.Min(4,coverage)*5, Ring=ring, Pickup=pickup });
        }


        private bool AllowedPoint(IWorldCoordinate pt)
        {
            if (!IsValidCircleTeleportWorldPoint(pt)) return false;
            var s=pt.ToScreenCoordinate();
            return !IsInsideSiphonClickDangerUi((int)s.X,(int)s.Y);
        }

        private bool YieldCombat()
        {
            _lanceAimAcd = 0;
            if (!ReleaseAssistInput()) return false;
            if (_pulseActive) StopPulseNow("assist_move");
            if (_siphonPulseOwned || _standstillOwned) return false;
            _movementEscapeLatched=false;
            _manualCursorOverrideUntilTick=_movementDisengageUntilTick=0;
            _weaveLanceStart=0;
            return true;
        }

        private bool RushTo(IWorldCoordinate pt, IMonster target,int tick,string reason,bool escape=false)
        {
            if (!escape && RecentRushMiss(pt,tick)) return false;
            if (!escape && reason!="blood_power" && reason!="globe" && reason!="door" &&
                LeavesTrashFocus(Hud.Game.Me.FloorCoordinate,pt))
            { _hopGoal=null;  return false; }
            if (!escape && (reason=="circle" || reason=="oculus_first" || reason=="triune_first" ||
                reason=="circle_relay" || reason=="circle_approach" || reason=="oculus_second" || reason=="triune_second") &&
                AwayFromSeason(Hud.Game.Me.FloorCoordinate,pt,tick))
            { _hopGoal=null; return false; }
            var rush=ResolveBloodRushSkill();
            if (!CanCastBloodRush(rush) || !CombatRequested() || IsActionPhysicallyDown(_bloodRushKey)) return false;
            if (reason=="pressure" && rush.Charges<=1) return false;
            if (!escape && !_shield && reason!="globe" && reason!="door" && reason!="blood_power" && rush.Charges<=1 &&
                !((reason=="close_range" || reason=="season_first") && !HealthAtOrBelow(0.50) && SafeLanding(pt) && AllowedPoint(pt)) &&
                !((reason=="circle" || reason=="oculus_second" || reason=="triune_second") &&
                  InCircle(pt) && SafeLanding(pt) && AllowedPoint(pt)) &&
                ((tick<_avoidCloseUntil && (NearbyPressure(pt)>0 ||
                    (target!=null && pt.XYDistanceTo(target.FloorCoordinate)<35))) ||
                 (PlanningPhase!=PositionPhase.Damage && (NearbyPressure(pt)>=2 ||
                    (target!=null && pt.XYDistanceTo(target.FloorCoordinate)<25 && NearbyPressure(pt)>0))) ||
                 (HealthAtOrBelow(0.60) && (_siphonPulseOwned || NearbyPressure(Hud.Game.Me.FloorCoordinate)>0)) ||
                 (tick<_avoidCloseUntil && HealthAtOrBelow(0.75)) ||
                 (HealthAtOrBelow(0.85) && NearbyPressure(Hud.Game.Me.FloorCoordinate)>=3)))
            {
                if (reason=="oculus_second" || reason=="triune_second") _hopGoal=null;
                return false;
            }
            if (!StartRush(tick,target,pt,reason=="blood_power")) return false;
            _probeBody=0;
            _nextRush=tick+42;
            AssistLog("rush="+reason);
            return true;
        }

        // Recovery only permits a short, critical globe walk. Route and input checks still apply.
        private bool RecoveryWalkAllowed(IWorldCoordinate from,IWorldCoordinate pt,int tick)
        {
            if (!_spaceActive || tick>=_blockedUntil) return true;
            if (!_shield && _meteorHere && from.XYDistanceTo(pt)<=22 && SafeLanding(pt) && AllowedPoint(pt) &&
                BlockingDoor(from,pt)==null && !WallerInWalk(from,pt) && WalkHazardsClear(from,pt) &&
                ClearLine(from,pt,1.6f)) return true;
            if (!_shield && from.XYDistanceTo(pt)<=30 && ArcaneExposure(from)>0 &&
                ArcaneExposure(pt)<ArcaneExposure(from)-3f && SafeLanding(pt) && AllowedPoint(pt) &&
                BlockingDoor(from,pt)==null && !WallerInWalk(from,pt) && WalkHazardsClear(from,pt) &&
                ClearLine(from,pt,1.6f)) return true;
            // A genuine retreat may be necessary with no globe or Rush charge.
            if (!_shield && HealthAtOrBelow(0.35) && from.XYDistanceTo(pt)<=18 &&
                (NearbyPressure(pt)<NearbyPressure(from) || (!SafeLanding(from,true) && NearbyPressure(pt)==0)) &&
                SafeLanding(pt) && AllowedPoint(pt) && BlockingDoor(from,pt)==null &&
                !WallerInWalk(from,pt) && WalkHazardsClear(from,pt) && ClearLine(from,pt,1.6f)) return true;
            bool eligible=HealthAtOrBelow(0.35) && from.XYDistanceTo(pt)<=15 &&
                GlobeCount(pt)>0 && BlockingDoor(from,pt)==null;
            
            return eligible;
        }

        private bool WalkTo(IWorldCoordinate from,IWorldCoordinate pt,int tick)
        {
            if (!RecoveryWalkAllowed(from,pt,tick) || (_travelActive && VirtualKeyForAction(_bloodRushKey)<=2 && _portalHold==null)) return false;
            if (IsKeyPhysicallyDown(ForceStandstillVirtualKey) || !AllowedPoint(pt) || WallerInWalk(from,pt)) return false;
            if (!WalkHazardsClear(from,pt)) return false;
            if (!YieldCombat()) return false;
            ClearProbe();
            var s=pt.ToScreenCoordinate();
            if (!AimAt((int)s.X,(int)s.Y,tick)) return false;
            _walkStarted=0; _walkGap=from.XYDistanceTo(pt); _walkPoint=pt; _walkUntil=tick+9; _aimTick=tick;
            return true;
        }

        private bool WalkHazardsClear(IWorldCoordinate from,IWorldCoordinate pt)
        {
            bool tolerateSoft = _spaceActive && !AvoidSoftFields();
            foreach (var zone in _fields)
            {
                if (zone.Pulse && !zone.Soft) continue;
                if (tolerateSoft && zone.Soft && !zone.Pulse && !(zone.Orb && HealthAtOrBelow(0.50))) continue;
                if (Math.Abs(zone.Point.Z-from.Z)>10) continue;
                if (zone.Other!=null)
                {
                    if (SegmentDistance(zone.Point,zone.Other,from)>zone.Radius)
                        for (int i=1;i<12;i++)
                            if (SegmentDistance(zone.Point,zone.Other,from.Offset((pt.X-from.X)*i/12,(pt.Y-from.Y)*i/12,0))<=zone.Radius)
                                return false;
                    continue;
                }
                if (from.XYDistanceTo(zone.Point)<=zone.Radius)
                {
                    if ((pt.X-from.X)*(from.X-zone.Point.X)+(pt.Y-from.Y)*(from.Y-zone.Point.Y)<0) return false;
                }
                else if (SegmentDistance(from,pt,zone.Point)<=zone.Radius) return false;
            }
            return true;
        }

        private bool ContinueWalk(int tick)
        {
            if (_aimTick==0 || tick>=_walkUntil) return false;
            if (tick==_aimTick) return true;
            _aimTick=0;
            if (!RecoveryWalkAllowed(Hud.Game.Me.FloorCoordinate,_walkPoint,tick))
            { _walkPoint=null; return false; }
            if ((HealthAtOrBelow(0.50) || _pulses.Count!=0) && !WalkHazardsClear(Hud.Game.Me.FloorCoordinate,_walkPoint))
            { _walkPoint=null; return false; }
            ushort move=AssistForceMoveVirtualKey;
            if(move==0&&_movementSettings!=null)move=_movementSettings.GetForceMoveVirtualKey();
            if(move==JuggerHotkeyVirtualKey||move==OculusTeleportVirtualKey||move==ForceStandstillVirtualKey||
                (move>=160&&move<=165)||move==Skill1VirtualKey||move==Skill2VirtualKey||move==Skill3VirtualKey||move==Skill4VirtualKey)move=0;
            bool force=move>6 && move!=VirtualKeyForAction(_lanceKey) && move!=VirtualKeyForAction(_siphonKey)
                && move!=VirtualKeyForAction(_bloodRushKey);
            if (!force && _siphonKey==ActionKey.LeftSkill && !StartAllowed(Stopwatch.GetTimestamp(),false))
            { _walkPoint=null; return false; }
            if (!AtAim() || (!force && (Hud.Game.SelectedActor!=null || Hud.Game.SelectedMonster2!=null ||
                Hud.Inventory.HoveredItem!=null)) || !PressAssist(force?ActionKey.Move:ActionKey.LeftSkill,
                    force?move:(ushort)1,tick+3))
            {
                if (_spaceActive) MovementBlocked(tick);
                else _walkPoint=null;
                return false;
            }
            _walkStarted=tick;
            _walkUntil=tick+16;
            AssistLog(force?"force_move":"ground_move");
            return true;
        }

        private static float SegmentDistance(IWorldCoordinate a,IWorldCoordinate b,IWorldCoordinate c)
        {
            float x=b.X-a.X, y=b.Y-a.Y;
            float u=Math.Max(0f,Math.Min(1f,((c.X-a.X)*x+(c.Y-a.Y)*y)/Math.Max(0.01f,x*x+y*y)));
            float dx=c.X-a.X-u*x,dy=c.Y-a.Y-u*y;
            return (float)Math.Sqrt(dx*dx+dy*dy);
        }

        private static readonly int[] ProbeY={0,-12,-25,-40,-58,-80,8,-24,-24,-48,-48,-75,-75,-100};
        private static readonly int[] ProbeX={0,0,0,0,0,0,0,-17,17,-26,26,-24,24,0};

        private void ClearProbe()
        {
            _aimId=0; _aimTick=_probeIndex=_nextClick=_clickCount=0; _portalRestaged=false;
        }

        private bool AimAt(int x,int y,int tick)
        {
            if (!IsInsideGameWindow(x,y) || IsInsideSiphonClickDangerUi(x,y)) return false;
            BeginCursorOwnershipIfNeeded(tick);
            if (!SetCursorPosClient(x,y)) return false;
            _lastPluginCursorX=_aimX=x; _lastPluginCursorY=_aimY=y;
            _lastPluginCursorMoveTick=_lastMouseMoveTick=tick;
            _cursorWasMovedByPlugin=true;
            return true;
        }

        private bool AtAim()
        {
            return PointerMatchesSample() && IsCursorAtPoint(_aimX,_aimY,16f) && !IsCursorOverClickDangerUi();
        }

        private bool ExactHover(IActor actor)
        {
            var selected=Hud.Game.SelectedActor;
            return Hud.Inventory.HoveredItem==null && Hud.Game.SelectedMonster2==null &&
                (selected!=null ? selected.AcdId==actor.AcdId && selected.WorldId==_assistWorld : actor.IsSelected);
        }

        private const int PortalModelProbes=6, PortalLocalProbes=3, PortalRoundTicks=120, PortalRoundClicks=3;
        private uint _portalClickActor, _portalClickWorld, _portalOriginArea, _portalTargetWorld, _portalTargetArea, _portalDownActor;
        private long _portalObserveUntil, _portalDownAt;
        private int _portalClickTick, _portalProgressUntil, _portalAttempts, _portalNextProbe, _portalRetryAt, _portalMissingSince, _portalWaitLogAt;
        private int _portalOffsetX, _portalOffsetY;
        private float _portalBestGap;
        private bool _portalHasOffset, _portalRestaged, _portalRequireProbe;

        private void ClearPortalClick()
        {
            _portalClickTick=_portalProgressUntil=_portalAttempts=_portalNextProbe=_portalRetryAt=_portalMissingSince=_portalWaitLogAt=0;
            _portalBestGap=0; _portalHasOffset=_portalRequireProbe=false;
        }

        // Arrival evidence survives loading and releasing the travel key, but owns no input.
        private void ClearPortalObservation()
        {
            _portalClickActor=_portalClickWorld=_portalOriginArea=_portalTargetWorld=_portalTargetArea=0;
            _portalObserveUntil=0;
        }

        private bool SafePortalPoint(IScreenCoordinate screen)
        {
            return screen!=null && IsInsideGameWindow(screen.X,screen.Y)
                && !IsInsideSiphonClickDangerUi((int)screen.X,(int)screen.Y);
        }

        private IScreenCoordinate PortalModelPoint(IPortal portal,int index)
        {
            if (index==0) return portal.ScreenCoordinate;
            if (index==1) return ValidTravelPoint(portal.CollisionCoordinate)?portal.CollisionCoordinate.ToScreenCoordinate(true,true):null;
            return portal.FloorCoordinate.Offset(0,0,index==2?1.25f:index==3?3f:index==4?4.5f:0f).ToScreenCoordinate(true,true);
        }

        private IScreenCoordinate PortalAnchor(IPortal portal)
        {
            for (int i=0;i<PortalModelProbes;i++)
            {
                var point=PortalModelPoint(portal,i);
                if (SafePortalPoint(point)) return point;
            }
            return null;
        }

        private bool PortalPointerStillAtAim()
        {
            System.Drawing.Point p;
            return GetCursorPos(out p) && Math.Abs(p.X-Hud.Window.Offset.X-_aimX)<=4
                && Math.Abs(p.Y-Hud.Window.Offset.Y-_aimY)<=4;
        }

        private bool PortalPointWasLastClick(IPortal portal,int x,int y)
        {
            if (!_portalHasOffset) return false;
            var anchor=PortalAnchor(portal);
            return anchor!=null && Math.Abs(x-(int)anchor.X-_portalOffsetX)<=4 && Math.Abs(y-(int)anchor.Y-_portalOffsetY)<=4;
        }

        private bool AimPortalProbe(IPortal portal,int index,int tick)
        {
            var point=index<PortalLocalProbes?(_portalHasOffset?PortalAnchor(portal):null):
                index<PortalLocalProbes+PortalModelProbes?PortalModelPoint(portal,index-PortalLocalProbes):portal.FloorCoordinate.ToScreenCoordinate(true,true);
            if (point==null) return false;
            float scale=Hud.Window.Size.Height/1080f;
            int x=(int)point.X, y=(int)point.Y;
            if (index<PortalLocalProbes)
            { x+=_portalOffsetX+(int)((index==0?-8:index==1?8:0)*scale); y+=_portalOffsetY+(int)((index==2?10:0)*scale); }
            else if (index>=PortalLocalProbes+PortalModelProbes)
            { int i=index-PortalLocalProbes-PortalModelProbes; x+=(int)(ProbeX[i]*scale); y+=(int)(ProbeY[i]*scale); }
            // Do not retry the same failed model point merely because native hover persists.
            return !PortalPointWasLastClick(portal,x,y) && AimAt(x,y,tick);
        }

        private void RememberPortalClick(IPortal portal,int tick)
        {
            var me=Hud.Game.Me;
            float gap=me.FloorCoordinate.XYDistanceTo(portal.FloorCoordinate);
            if (_portalAttempts==0) { _portalClickTick=tick; _portalBestGap=gap; }
            _portalAttempts++;
            _portalProgressUntil=Math.Min(_portalClickTick+PortalRoundTicks,tick+(gap<=6f?18:30));
            _portalClickActor=portal.AcdId; _portalClickWorld=me.WorldId;
            _portalOriginArea=PortalAreaId(me.SnoArea); _portalTargetWorld=portal.TargetWorldId;
            _portalTargetArea=PortalAreaId(portal.TargetArea);
            _portalObserveUntil=WallClockTimestampAfterMilliseconds(Stopwatch.GetTimestamp(),15000);
            _lastPortalOrigin=me.WorldId; _lastPortalOriginArea=_portalOriginArea;
            _reverseUntil=WallClockTimestampAfterMilliseconds(Stopwatch.GetTimestamp(),6000);
            // Test a nearby hover point once, then continue through the independent model probes.
            if (!_portalHasOffset) _portalNextProbe=0;
            else if (_portalNextProbe<PortalLocalProbes) _portalNextProbe=PortalLocalProbes;
            var anchor=PortalAnchor(portal);
            _portalHasOffset=anchor!=null;
            if (_portalHasOffset) { _portalOffsetX=_aimX-(int)anchor.X; _portalOffsetY=_aimY-(int)anchor.Y; }
            _portalRequireProbe=true;
            AssistLog("portal_click="+portal.AcdId+" gap="+gap+" attempt="+_portalAttempts+" probe="+_portalNextProbe
                +" x="+_aimX+" y="+_aimY+" roundUntil="+(_portalClickTick+PortalRoundTicks)
                +" targetWorld="+_portalTargetWorld+" targetArea="+_portalTargetArea);
        }

        private void ObservePortalArrival(ISnoArea area)
        {
            if (_portalClickActor==0) return;
            if (Stopwatch.GetTimestamp()>=_portalObserveUntil) { ClearPortalObservation(); return; }
            if (!Hud.Game.IsInGame || Hud.Game.IsLoading) return;
            var me=Hud.Game.Me;
            if (me==null || !me.HasValidActor || !me.CoordinateKnown || me.WorldId==0) return;
            uint currentArea=PortalAreaId(area);
            bool worldChanged=me.WorldId!=_portalClickWorld;
            bool areaChanged=currentArea!=0 && _portalOriginArea!=0 && currentArea!=_portalOriginArea;
            if (!worldChanged && !areaChanged) return;
            bool areaMatch=areaChanged && _portalTargetArea!=0 && currentArea==_portalTargetArea;
            bool worldMatch=worldChanged && _portalTargetWorld!=0 && (me.WorldId==_portalTargetWorld || me.WorldSno==_portalTargetWorld);
            bool destinationMatch=areaMatch || worldMatch;
            if (destinationMatch || worldChanged)
            {
                AssistLog((destinationMatch?"portal_arrival=":"portal_transition=")+_portalClickActor
                    +" world="+me.WorldId+" worldSno="+me.WorldSno+" area="+currentArea+" areaMatch="+areaMatch+" worldMatch="+worldMatch
                    +" evidence="+(areaMatch?"area":worldMatch?"world":"unverified"));
                ClearPortalObservation();
            }
        }

        private bool WaitingForPortal(IPortal portal,int tick,IWorldCoordinate from)
        {
            if (_portalAttempts==0 || tick<_portalClickTick || tick>=_portalClickTick+PortalRoundTicks) return false;
            float gap=from.XYDistanceTo(portal.FloorCoordinate);
            if (gap+0.75f<_portalBestGap)
            {
                _portalBestGap=gap;
                _portalProgressUntil=Math.Min(_portalClickTick+PortalRoundTicks,tick+(gap<=6f?18:30));
                AssistLog("portal_progress="+portal.AcdId+" gap="+gap);
            }
            return tick<_portalProgressUntil;
        }

        private bool PortalProbeStep(IPortal portal,int tick)
        {
            if (_aimId!=portal.AcdId) { ClearProbe(); _aimId=portal.AcdId; }
            if (_aimTick==tick || tick<_nextClick) return true;
            if (!YieldCombat()) return true;
            _openingSiphonPending=_openingSiphonHandoffPending=false;
            bool sampled=PointerMatchesSample();
            if (_aimTick!=0 && !sampled && tick-_aimTick<6) return true;
            int x=(int)Hud.Window.CursorX, y=(int)Hud.Window.CursorY;
            bool close=Hud.Game.Me.FloorCoordinate.XYDistanceTo(portal.FloorCoordinate)<=20f;
            if (!_portalRequireProbe && sampled && (_aimTick==0 || AtAim() || close) && ExactHover(portal)
                && IsInsideGameWindow(x,y) && !IsCursorOverClickDangerUi() && !PortalPointWasLastClick(portal,x,y))
            {
                _aimX=x; _aimY=y;
                if (_portalHold!=null && _portalHold.Held(VirtualKeyForAction(_bloodRushKey)) &&
                    !IsKeyPhysicallyDown(ForceStandstillVirtualKey) && PressAssist(ActionKey.LeftSkill,1,tick+5,true))
                {
                    _portalDownActor=portal.AcdId; _portalDownAt=Stopwatch.GetTimestamp();
                    _aimTick=tick; _nextClick=tick+16;
                    RememberPortalClick(portal,tick);
                }
                else if (tick>=_portalWaitLogAt)
                {
                    _portalWaitLogAt=tick+12;
                    AssistLog("portal_click_wait="+portal.AcdId+" leftHeld="+IsKeyPhysicallyDown(1)
                        +" standstill="+IsKeyPhysicallyDown(ForceStandstillVirtualKey));
                }
                return true;
            }
            if (!_portalRequireProbe && _aimTick!=0 && !AtAim())
            {
                if (!sampled && tick-_aimTick<6) return true;
                if (!_portalRestaged && AimAt(_aimX,_aimY,tick))
                { _portalRestaged=true; _aimTick=tick; return true; }
            }
            while (_portalNextProbe<PortalLocalProbes+PortalModelProbes+ProbeX.Length)
            {
                int i=_portalNextProbe++;
                if (!AimPortalProbe(portal,i,tick)) continue;
                _portalRequireProbe=_portalRestaged=false; _aimTick=tick;
                AssistLog("portal_probe="+portal.AcdId+" index="+i+" x="+_aimX+" y="+_aimY);
                return true;
            }
            return false;
        }

        private bool ProbeStep(IActor actor,int tick,bool breakable)
        {
            if (_aimId!=actor.AcdId) { ClearProbe(); _aimId=actor.AcdId; }
            if (_aimTick==tick || tick<_nextClick) return true;
            if (breakable && !StartAllowed(Stopwatch.GetTimestamp(),false)) return true;
            if (!YieldCombat()) return true;
            _openingSiphonPending=_openingSiphonHandoffPending=false;
            if (ExactHover(actor) && (_aimTick==0 ? PointerMatchesSample() : AtAim()) && !IsCursorOverClickDangerUi())
            {
                if (_travelActive && _aimTick==0)
                {
                    _aimX=(int)Hud.Window.CursorX; _aimY=(int)Hud.Window.CursorY; _aimTick=tick;
                }
                ActionKey key=breakable?_siphonKey:ActionKey.LeftSkill;
                if (PressAssist(key,VirtualKeyForAction(key),tick+(breakable?10:_travelActive?5:2),!breakable))
                {
                    _nextClick=tick+(breakable?30:_travelActive?16:13);
                    _clickCount++;
                    AssistLog((breakable?"break=":"interact=")+actor.AcdId+" probe="+_probeIndex);
                }
                return true;
            }
            var floor=actor.FloorCoordinate.ToScreenCoordinate();
            if (floor==null) return false;
            float scale=Hud.Window.Size.Height/1080f;
            for (int j=0;j<ProbeX.Length;j++)
            {
                int i=_probeIndex++%ProbeX.Length;
                if (!AimAt((int)(floor.X+ProbeX[i]*scale),(int)(floor.Y+ProbeY[i]*scale),tick)) continue;
                _aimTick=tick;
                return true;
            }
            return false;
        }

        private bool Approach(IWorldCoordinate from,IActor actor,int tick,bool rush)
        {
            if (!BeginGeometry(tick)) return false;
            var to=actor.FloorCoordinate;
            double angle=Math.Atan2(from.Y-to.Y,from.X-to.X);
            for (int i=0;i<4;i++)
            {
                IWorldCoordinate point;
                if (i<3)
                {
                    int side=_travelActive ? (i+_portalPass)%3 : i;
                    double a=angle+(side==0?0:side==1?0.85:-0.85);
                    float radius=_travelActive ? 4.5f : 8f;
                    point=to.Offset(radius*(float)Math.Cos(a),radius*(float)Math.Sin(a),0);
                }
                else
                {
                    var route=Terrain("path",from,to,1.6f);
                    object data;
                    if (route==null || !route.TryGetValue("waypoint",out data)) break;
                    var xyz=data as float[];
                    if (xyz==null || xyz.Length<3) break;
                    point=from.Offset(xyz[0]-from.X,xyz[1]-from.Y,xyz[2]-from.Z);
                }
                float step=from.XYDistanceTo(point);
                if (step<3 || step>48 || !SafeLanding(point) || !AllowedPoint(point)) continue;
                bool clear=ClearLine(from,point,1.6f);
                if (rush && step>12 && tick>=_nextRush && (clear || RushLanding(from,ref point))
                    && AllowedPoint(point) && RushTo(point,null,tick,"door")) return true;
                if (clear && WalkTo(from,point,tick)) return true;
            }
            return false;
        }

        private bool DoorStep(int tick,IWorldCoordinate from,IMonster target)
        {
            IActor best=null;
            float distance=45;
            var screen=from.ToScreenCoordinate();
            if (screen==null) return false;
            foreach (var actor in _doors)
            {
                if (!IsAssistClosedDoor(actor) || actor.AcdId==0) continue;
                var pt=actor.FloorCoordinate;
                float d=from.XYDistanceTo(pt);
                if (d>distance || Math.Abs(pt.Z-from.Z)>10 || !IsValidCircleTeleportWorldPoint(pt)) continue;
                bool direct=ExactHover(actor) || actor.AcdId==_aimId;
                if (!direct && target!=null)
                {
                    if (d>=from.XYDistanceTo(target.FloorCoordinate) || SegmentDistance(from,target.FloorCoordinate,pt)>6) continue;
                }
                if (!direct && target==null)
                {
                    var s=pt.ToScreenCoordinate();
                    if (!ForwardTravel(s.X-screen.X,s.Y-screen.Y,Hud.Window.CursorX-screen.X,Hud.Window.CursorY-screen.Y,1,0.88f)) continue;
                }
                best=actor; distance=d;
                if (direct) break;
            }
            if (best==null) return false;
            if (IsAssistBridgeSpan(best.SnoActor.Sno)) best=FindAssistBridgeControl(best)??best;
            bool breakable=IsAssistBreakableDoor(best);
            if (breakable && (!_siphonKeyKnown || _siphonKey==_bloodRushKey || _siphonKey==_lanceKey)) return false;
            if (!breakable && !best.IsClickable) return false;
            if (_aimId==best.AcdId && tick<_nextClick) return true;
            if (_aimId==best.AcdId && tick>=_nextClick && (_clickCount>=4 || (_probeIndex>=ProbeX.Length*2 && !ExactHover(best))))
            {
                ClearProbe();
                if (Approach(from,best,tick,!_travelActive)) return true;
                _doorSkip=best.AcdId; _doorRetry=tick+30;
                return false;
            }
            if (_doorSkip==best.AcdId && tick<_doorRetry) return false;
            if (!_travelActive && distance>18 && _aimId==0 && !ExactHover(best) && tick>=_nextStep)
            {
                _nextStep=tick+12;
                if (Approach(from,best,tick,!_travelActive)) return true;
            }
            return ProbeStep(best,tick,breakable);
        }

        private uint _doorSkip, _lastPortalOrigin, _lastPortalOriginArea;
        private int _clickCount;
        private long _reverseUntil;
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out System.Drawing.Point point);

        private bool PointerMatchesSample()
        {
            System.Drawing.Point p;
            return GetCursorPos(out p) && Math.Abs(p.X - Hud.Window.Offset.X - Hud.Window.CursorX)<=3
                && Math.Abs(p.Y - Hud.Window.Offset.Y - Hud.Window.CursorY)<=3;
        }
        private int _doorRetry, _portalPass;
        // Observe only the held travel binding, only for this portal. The synthetic
        // release ends native channeling; the real release ends the retry loop.
        private sealed class PortalHold
        {
            internal readonly ushort Key;
            private readonly IntPtr window;
            private volatile bool ready, ended, unavailable;
            private volatile int heartbeat;
            private bool released;
            internal bool Unavailable { get { return unavailable; } }
            internal bool Suppressed { get { return released; } }
            internal PortalHold(ushort key)
            {
                Key=key; window=GetForegroundWindow(); heartbeat=Environment.TickCount;
                var worker=new System.Threading.Thread(Watch) { IsBackground=true, Name="s7o Blood Rush portal" };
                try { worker.Start(); } catch { unavailable=true; }
            }
            internal void Stop() { ended=true; }
            private bool Live()
            {
                return !ended && window!=IntPtr.Zero && window==GetForegroundWindow()
                    && unchecked((uint)(Environment.TickCount-heartbeat))<1000u;
            }
            internal bool Held(ushort key)
            {
                if (key!=Key || !Live()) { Stop(); return false; }
                heartbeat=Environment.TickCount;
                return released || IsKeyPhysicallyDown(key);
            }
            internal bool Pause(ActionKey binding)
            {
                if (unavailable) return Held(Key);
                if (!ready || !Held(Key)) return false;
                if (!released)
                {
                    if (!TrySendSiphon(binding,Key,true)) { unavailable=true; return false; }
                    released=true;
                }
                return Live();
            }
            private delegate IntPtr Filter(int code,IntPtr message,IntPtr data);
            private IntPtr OnInput(int code,IntPtr message,IntPtr data)
            {
                if (code==0 && !ended)
                {
                    int msg=(int)message;
                    if (Key<=2)
                    {
                        if (msg==(Key==1?0x202:0x205) && (Marshal.ReadInt32(data,12)&1)==0) Stop();
                    }
                    else if (Marshal.ReadInt32(data)==Key && (Marshal.ReadInt32(data,8)&0x10)==0)
                    {
                        if (msg==0x101 || msg==0x105 || !Live()) Stop();
                        else if (!unavailable && (msg==0x100 || msg==0x104)) return new IntPtr(1);
                    }
                }
                return CallNextHookEx(IntPtr.Zero,code,message,data);
            }
            private void Watch()
            {
                Filter filter=OnInput;
                IntPtr hook=IntPtr.Zero;
                try
                {
                    if (!Live()) return;
                    hook=SetWindowsHookEx(Key<=2?14:13,filter,GetModuleHandle(null),0);
                    if (hook==IntPtr.Zero) { unavailable=true; return; }
                    if (!IsKeyPhysicallyDown(Key)) return;
                    ready=true;
                    Message msg;
                    while (Live())
                    {
                        // PeekMessage dispatches low-level callbacks on this thread.
                        while (PeekMessage(out msg,IntPtr.Zero,0,0,1))
                            if (msg.id==0x12) return;
                        if (MsgWaitForMultipleObjectsEx(0,IntPtr.Zero,40,0x04ff,4)==uint.MaxValue) return;
                    }
                }
                catch { if (!ready) unavailable=true; }
                finally
                {
                    if (!unavailable) Stop();
                    if (hook!=IntPtr.Zero) UnhookWindowsHookEx(hook);
                    GC.KeepAlive(filter);
                }
            }
            [StructLayout(LayoutKind.Sequential)]
            private struct Message { public IntPtr hwnd; public uint id; public IntPtr w,l; public uint time; public int x,y; public uint extra; }
            [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
            [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
            [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr SetWindowsHookEx(int kind,Filter filter,IntPtr module,uint tid);
            [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
            [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook,int code,IntPtr msg,IntPtr data);
            [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool PeekMessage(out Message msg,IntPtr hwnd,uint min,uint max,uint remove);
            [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count,IntPtr handles,uint timeout,uint mask,uint flags);
        }

        private PortalHold _portalHold;
        private void EndPortalHold()
        {
            if (_portalHold==null) return;
            _portalHold.Stop();
            _portalHold=null;
        }

        private uint _retryPortal;
        private void PortalStep(int tick,IWorldCoordinate from,bool inRush=false)
        {
            if (_travelStart==0) _travelStart=tick;
            if (tick-_travelStart<2 || !ValidTravelPoint(from)) return;
            var me=Hud.Game.Me;
            if (_portalHold!=null && !_portalHold.Suppressed && !_portalHold.Unavailable)
            {
                if (_portalHold.Pause(_bloodRushKey))
                    AssistLog("portal_suppress="+_retryPortal+" inRush="+inRush+" pylon="+IsBuffActive(266258u));
                return;
            }
            var origin=from.ToScreenCoordinate();
            IPortal committed=null, hovered=null, close=null, aimed=null;
            bool closeAmbiguous=false, aimAmbiguous=false;
            float best=65f;
            int floor=RiftFloorNumber(me.SnoArea);
            bool directionalReady=tick-_travelStart>=6;
            float aimRadius=Math.Max(26,Math.Min(56,Hud.Window.Size.Width/48));
            foreach (var p in TravelPortals())
            {
                if (!IsFloorLink(p,me) || p.TargetArea!=null && p.TargetArea.IsTown) continue;
                int next=RiftFloorNumber(p.TargetArea);
                if (floor>0 && next>0 && next!=floor+1) continue;
                if (Stopwatch.GetTimestamp()<_reverseUntil && _lastPortalOrigin!=0 && _lastPortalOrigin!=me.WorldId &&
                    (PortalAreaId(p.TargetArea)!=0?PortalAreaId(p.TargetArea)==_lastPortalOriginArea:p.TargetWorldId==_lastPortalOrigin)) continue;
                var pt=p.FloorCoordinate;
                float distance=pt.XYDistanceTo(from);
                if (distance>65f || Math.Abs(pt.Z-from.Z)>24f) continue;
                if (p.AcdId==_retryPortal) { committed=p; break; }
                if (ExactHover(p) && PointerMatchesSample()) { hovered=p; continue; }
                var screen=PortalAnchor(p);
                if (screen==null) continue;
                // A single nearby visible exit may take over even after the player overshoots it.
                if (distance<=24f)
                {
                    closeAmbiguous|=close!=null && close.AcdId!=p.AcdId;
                    close=p;
                }
                var selected=Hud.Game.SelectedActor;
                if (!directionalReady || origin==null || Hud.Inventory.HoveredItem!=null || (selected!=null && selected.AcdId!=p.AcdId && Hud.Game.SelectedMonster2==null)) continue;
                bool aligned=false;
                for (int i=0;i<=PortalModelProbes && !aligned;i++)
                {
                    var point=i==0?screen:PortalModelPoint(p,i-1);
                    if (!SafePortalPoint(point)) continue;
                    float dx=point.X-Hud.Window.CursorX, dy=point.Y-Hud.Window.CursorY;
                    aligned=dx*dx+dy*dy<=aimRadius*aimRadius ||
                        ((i==0 || i==PortalModelProbes || Math.Abs(pt.Z-from.Z)>=1.5f && distance<=48f) &&
                         ForwardTravel(point.X-origin.X,point.Y-origin.Y,Hud.Window.CursorX-origin.X,Hud.Window.CursorY-origin.Y,1,0.70f));
                }
                if (!aligned) continue;
                if (aimed!=null && aimed.AcdId!=p.AcdId) aimAmbiguous=true;
                if (distance<=best) { aimed=p; best=distance; }
            }
            var found=committed ?? hovered ?? (!closeAmbiguous?close:null) ?? (!aimAmbiguous?aimed:null);
            if (_retryPortal!=0 && committed==null)
            {
                if (_portalMissingSince==0) _portalMissingSince=tick;
                // Actor availability can flicker mid-transition. Keep the physical hold
                // suspended and re-evaluate live forward exits, never click stale positions.
                if (found==null || tick-_portalMissingSince<30 || tick<_portalProgressUntil) return;
                ClearProbe(); ClearPortalClick(); _retryPortal=0; _portalPass=0;
            }
            if (found==null)
            {
                if (inRush || !directionalReady) return;
                if (_doors.Count==0 || BossAlive() || !DoorStep(tick,from,null)) ClearProbe();
                return;
            }
            _portalMissingSince=0;
            if (_retryPortal!=found.AcdId)
            {
                ClearProbe(); ClearPortalClick(); _retryPortal=found.AcdId; _portalPass=0;
                AssistLog("portal_acquire="+found.AcdId+" source="+(found==hovered?"hover":found==close?"proximity":"direction")
                    +" gap="+from.XYDistanceTo(found.FloorCoordinate));
            }
            if (_portalHold==null)
            {
                ushort vk=VirtualKeyForAction(_bloodRushKey);
                if (vk==0 || !Hud.Window.IsForeground || !IsKeyPhysicallyDown(vk)) return;
                _portalHold=new PortalHold(vk);
                return;
            }
            if (inRush || !_portalHold.Held(VirtualKeyForAction(_bloodRushKey)) ||
                tick<_portalRetryAt || WaitingForPortal(found,tick,from)) return;
            bool exhausted=_portalAttempts>=PortalRoundClicks || (_portalAttempts!=0 && tick>=_portalClickTick+PortalRoundTicks);
            if (!exhausted && PortalProbeStep(found,tick)) return;
            float gap=from.XYDistanceTo(found.FloorCoordinate);
            AssistLog("portal_retry="+found.AcdId+" gap="+gap+" attempts="+_portalAttempts+" probes="+_portalNextProbe);
            bool hadOffset=_portalHasOffset;
            int nextProbe=_portalNextProbe;
            ClearProbe(); ClearPortalClick();
            _portalPass=(_portalPass+1)%3; _portalRetryAt=tick+18;
            _portalHasOffset=hadOffset; _portalRequireProbe=true;
            _portalNextProbe=nextProbe<PortalLocalProbes+PortalModelProbes+ProbeX.Length?nextProbe:0;
            // A close failed interaction needs another model point, not a walk away from the entrance.
            if (gap>6f && _portalHold.Held(VirtualKeyForAction(_bloodRushKey))) Approach(from,found,tick,false);
        }



        private bool ProcessCircleTeleportHotkey(int tick, bool lanceHeld)
        {
            if (!OculusTeleportAssistEnabled || OculusTeleportVirtualKey == 0)
            {
                ClearCircleTeleportState();
                _oculusTeleportHotkeyWasDown = false;
                _postBossRewardSpaceHandoffActive = false;
                return false;
            }

            // Use both the live-down bit and the pressed-since-last-query bit so a
            // short physical tap between HUD collections is not silently lost.
            bool down;
            bool pressedSinceLastQuery;
            ReadKeyState(OculusTeleportVirtualKey, out down, out pressedSinceLastQuery);
            bool pressed = (down && !_oculusTeleportHotkeyWasDown) || pressedSinceLastQuery;
            _oculusTeleportHotkeyWasDown = down;

            // Reward-dialog Space may come from Auto Gem. Yield while that dialog is
            // present, but do not require releasing Lance after the dialog has closed.
            if (_postBossRewardSpaceHandoffActive)
            {
                if (lanceHeld && IsCompletedGreaterRiftRewardDialogVisible())
                    return true;

                _postBossRewardSpaceHandoffActive = false;
                // BeginPostBossRewardSpaceHandoff already released owned input. Resume
                // targeting with the resolved skill keys; consume this Space sample.
                if (lanceHeld)
                    return false;

                ResetRuntime(true);
                _oculusTeleportHotkeyWasDown = down;
                return true;
            }

            if (pressed && lanceHeld && IsCompletedGreaterRiftRewardDialogVisible())
            {
                BeginPostBossRewardSpaceHandoff();
                return true;
            }

            // Coalesce rapid taps into one short-lived request, never an unbounded queue.
            // Keep attacking while Blood Rush is unavailable; release cancels the request.
            if (!lanceHeld)
                _circleTeleportRequestUntilTick = 0;
            else if (pressed)
                _circleTeleportRequestUntilTick = tick + CircleTeleportReacquireTicks;

            if (_circleTeleportStage != CircleTeleportStage.Idle)
                return ContinueCircleTeleport(tick, lanceHeld);

            // The physical Lance hotkey is the arbiter. A prior sampled Lance frame is
            // not required, so SPACE can be pressed immediately after Lance is held.
            if (!lanceHeld || _circleTeleportRequestUntilTick == 0)
                return false;

            if (tick > _circleTeleportRequestUntilTick)
            {
                _circleTeleportRequestUntilTick = 0;
                return false;
            }
            if (!CanCastBloodRush(ResolveBloodRushSkill()))
                return false;

            // A transient missing circle/projection must not discard a short tap.
            // Keep the existing expiry and continue combat until a destination is ready.
            if (!TryBeginCircleTeleport(tick))
                return false;
            _circleTeleportRequestUntilTick = 0;
            return true;
        }

        private void BeginPostBossRewardSpaceHandoff()
        {
            _postBossRewardSpaceHandoffActive = true;

            StopPulseNow();
            ClearCircleTeleportState();
            ClearLateRefreshIntent();
            _openingSiphonPending = false;
            _openingSiphonExpireTick = 0;
            _openingSiphonHandoffPending = false;
            _openingSiphonHandoffUntilTick = 0;
            _openingSiphonStartedWhileMoving = false;
            _movementEscapeLatched = false;
            _movementDisengageUntilTick = 0;
            _manualCursorOverrideUntilTick = 0;
            CancelForcedAutosnap();
            ClearAutosnapLockState();
            ClearPostTeleportReacquire();
            ClearEngagementFocus();
            ReleaseStandstillIfOwned();
            ReleaseCursorOwnershipWithoutRestore();
            _lastPluginCursorX = 0f;
            _lastPluginCursorY = 0f;
            _lastPluginCursorMoveTick = 0;
            ClearCircleReengageSnapshot();
        }

        private bool TryBeginCircleTeleport(int tick)
        {
            IPlayerSkill bloodRush = ResolveBloodRushSkill();
            if (!CanCastBloodRush(bloodRush))
                return false;

            IMonster target = GetCircleTeleportTarget(tick);
            IWorldCoordinate destination;
            bool sameCircleRecast;
            if (!TryPickCircleTeleportPoint(ref target, out destination, out sameCircleRecast))
                return false;
            return StartRush(tick, target, destination, sameCircleRecast);
        }

        private bool StartRush(int tick, IMonster target, IWorldCoordinate destination, bool sameCircleRecast)
        {

            IScreenCoordinate screen;
            try { screen = destination.ToScreenCoordinate(); }
            catch { return false; }

            if (!IsValidCircleTeleportScreenPoint(screen))
                return false;
            if ((_spaceActive || _travelActive) && !YieldCombat()) return false;

            // Cancel only plugin-owned combat input and autosnap intent. The physical
            // Lance key remains untouched while the destination cursor settles.
            StopPulseNow("blood_rush");
            if (_siphonPulseOwned || _standstillOwned) return false;
            ClearLateRefreshIntent();
            _openingSiphonPending = false;
            _openingSiphonExpireTick = 0;
            _openingSiphonHandoffPending = false;
            _openingSiphonHandoffUntilTick = 0;
            _openingSiphonStartedWhileMoving = false;
            _movementEscapeLatched = false;
            _movementDisengageUntilTick = 0;
            _manualCursorOverrideUntilTick = 0;
            CancelForcedAutosnap();
            CaptureCircleReengageSnapshot(target, tick);
            ClearSoftHoverLocks();

            uint acd = GetMonsterAcdId(target);
            _circleTeleportTargetAcdId = acd;
            if (acd != 0)
            {
                _lockedTargetAcdId = acd;
                _lockedTargetKeepUntilTick = Math.Max(_lockedTargetKeepUntilTick, tick + LockedTargetKeepTicks);
                _reacquireAcdId = acd;
                _reacquireUntilTick = Math.Max(_reacquireUntilTick, tick + CircleTeleportReacquireTicks);
                RememberEngagementFocus(target, tick);
            }

            _circleTeleportCursorX = screen.X;
            _circleTeleportCursorY = screen.Y;
            _circleTeleportDestination = destination.Offset(0f, 0f, 0f);
            _circleTeleportSameCircleRecast = sameCircleRecast;
            _sacrificeGuardian = sameCircleRecast && _spaceActive && GuardianStaging(_guardian) ? _guardian.AcdId : 0;
            _circleTeleportTransformObserved = false;
            _circleTeleportRetryCount = 0;
            _circleTeleportAimReadyTick = tick + CircleTeleportAimSettleTicks;
            _circleTeleportStage = CircleTeleportStage.Aiming;

            if (!MoveCircleTeleportCursor(tick))
            {
                ClearCircleTeleportState();
                return false;
            }

            return true;
        }

        private void CancelRushAim(int tick,string stage)
        {
            if (_spaceActive)
            {
                _hopGoal=null;
                _nextRush=_nextPlan=tick+6;
                if (SacrificeCast)
                    _nextSacrifice=Math.Max(_nextSacrifice,tick+18);
                else if (_circleTeleportDestination!=null)
                {
                    RememberRushMiss(tick,18);
                }
                AssistLog("rush_abort="+stage);
            }
            ClearCircleTeleportState();
        }

        private bool RushCursorReady()
        {
            if (!_spaceActive || VirtualKeyForAction(_bloodRushKey)<=2)
                return IsCursorAtPoint(_circleTeleportCursorX,_circleTeleportCursorY,9f) && (!_spaceActive || PointerMatchesSample());
            System.Drawing.Point p;
            return GetCursorPos(out p) && Math.Abs(p.X-Hud.Window.Offset.X-_circleTeleportCursorX)<=3
                && Math.Abs(p.Y-Hud.Window.Offset.Y-_circleTeleportCursorY)<=3;
        }

        private bool ContinueCircleTeleport(int tick, bool lanceHeld)
        {
            if (!lanceHeld)
            {
                ClearCircleTeleportState();
                return false;
            }

            ObserveCircleTeleportAcceptance();

            if (_circleTeleportStage == CircleTeleportStage.Aiming)
            {
                // Reproject the world destination while ownership settles; do not cast
                // outside the preserved combat target's range.
                if ((_spaceActive && (!SafeLanding(_circleTeleportDestination) ||
                    (_arcaneRecovery && ArcaneClearance(_circleTeleportDestination)<25f &&
                     ArcaneExposure(_circleTeleportDestination)>=ArcaneExposure(Hud.Game.Me.FloorCoordinate) &&
                     SafeLanding(Hud.Game.Me.FloorCoordinate,true) && !_coldRisk && tick>=_damageUntil) ||
                    tick > _circleTeleportAimReadyTick + 9))
                    || !MoveCircleTeleportCursor(tick))
                {
                    CancelRushAim(tick,"aim");
                    return true;
                }

                if (tick < _circleTeleportAimReadyTick || !RushCursorReady())
                {
                    return true;
                }

                if (!_spaceActive && !_manualSacrifice && !IsCircleDestinationInCombatRange(_circleTeleportDestination,
                    FindAliveMonsterByAcdId(_circleTeleportTargetAcdId)))
                {
                    ResumeCircleTeleportTarget(tick);
                    return true;
                }

                // TryBeginCircleTeleport already verified Blood Rush and its key. Do
                // not abort here on a transient skill-state sample after the cursor is ready.
                if (!BeginCircleTeleportBloodRushPress(tick, false))
                {
                    if (_circleTeleportStage != CircleTeleportStage.Idle) CancelRushAim(tick,"press");
                    return true;
                }

                return true;
            }

            if (_circleTeleportStage == CircleTeleportStage.Casting)
            {
                // Keep the destination owned while the game receives a real-duration
                // Blood Rush press. A same-collection down/up tap was occasionally lost
                // during the Siphon-to-mobility transition.
                MoveCircleTeleportCursor(tick);
                if (tick < _circleTeleportKeyUpTick)
                    return true;

                ReleaseCircleTeleportBloodRushKey();
                _circleTeleportStage = CircleTeleportStage.WaitingForTeleport;
                return true;
            }

            if (_circleTeleportStage == CircleTeleportStage.WaitingForTeleport)
            {
                // A confirmed in-place arrival need not hold the circle through the
                // remaining Transform animation. Keep unconfirmed/travelling casts
                // on the original path; return before another circle cursor move.
                if (!_spaceActive && _circleTeleportSameCircleRecast && _circleTeleportCastAccepted
                    && !_circleTeleportBloodRushKeyOwned
                    && tick >= _circleTeleportCastTick + CircleTeleportPostCastMinTicks
                    && Hud.Game.Me.AnimationState == AcdAnimationState.Transform
                    && HasCircleTeleportMovement())
                {
                    var position = Hud.Game.Me.FloorCoordinate;
                    if (position != null && _circleTeleportDestination != null
                        && position.XYDistanceTo(_circleTeleportDestination) <= 0.5f)
                    {
                        ResumeCircleTeleportTarget(tick);
                        return true;
                    }
                }

                // Keep the destination fixed until movement is observed or the bounded
                // cast window expires. This prevents an early elite autosnap from turning
                // Blood Rush back toward the target.
                MoveCircleTeleportCursor(tick);

                bool minimumGuardDone = tick >= _circleTeleportCastTick + CircleTeleportPostCastMinTicks;
                bool moved = minimumGuardDone && HasCircleTeleportMovement();
                bool accepted = _circleTeleportCastAccepted || (moved && !_circleTeleportSameCircleRecast);
                bool transforming = Hud.Game.Me.AnimationState == AcdAnimationState.Transform;
                // In-place casts require native acceptance too. Never count a timer as
                // success or snap back while a transform is still moving the player.
                // The normal timeout can expire while the server still reports the takeoff point.
                if (_spaceActive && transforming && tick<_circleTeleportTimeoutTick+24)
                    return true;
                if ((!accepted || transforming || !minimumGuardDone) && tick < _circleTeleportTimeoutTick)
                    return true;

                // If neither movement nor the native Blood Rush transform was observed,
                // retry the staged cast once while retaining the same verified destination.
                // A cast that was accepted and then cancelled is never restarted.
                if (!accepted &&
                    _circleTeleportRetryCount < CircleTeleportMaxCastRetries &&
                    TryRetryCircleTeleportBloodRush(tick))
                {
                    return true;
                }

                ResumeCircleTeleportTarget(tick);
                return true;
            }

            ClearCircleTeleportState();
            return false;
        }

        private bool BeginCircleTeleportBloodRushPress(int tick, bool retry)
        {
            IPlayerSkill bloodRush = ResolveBloodRushSkill();
            if (!CanPayBloodRush(bloodRush))
                return false;
            // Recheck native charge, cooldown, proc and damage availability at key-down.
            if (SacrificeCast)
            {
                if (retry) return false;
                if (!SacrificeReady(tick,bloodRush,true) ||
                    !SafeLanding(Hud.Game.Me.FloorCoordinate) ||
                    (_globeSacrifice ? !BeginGeometry(tick) || !SafeSacrificeGlobe(Hud.Game.Me.FloorCoordinate,_circleTeleportDestination,
                    FindAliveMonsterByAcdId(_circleTeleportTargetAcdId)) :
                    Hud.Game.Me.FloorCoordinate.XYDistanceTo(_circleTeleportDestination)>1f))
                {
                    // Do not retry a disappeared globe. In-place BiP remains eligible.
                if (_globeSacrifice) _globeAfter=tick+24;
                _nextRush=_nextPlan=tick;
                    ClearCircleTeleportState();
                    AssistLog("bip=cancel_not_ready");
                    return false;
                }
            }
            _circleTeleportStartCharges = bloodRush.Charges;
            _circleTeleportStartCooldownTick = bloodRush.CooldownStartTick;
            _circleTeleportStartWasTransform = Hud.Game.Me.AnimationState == AcdAnimationState.Transform;
            try
            {
                IWorldCoordinate me = Hud.Game.Me.FloorCoordinate;
                _circleTeleportStartX = me != null ? me.X : 0f;
                _circleTeleportStartY = me != null ? me.Y : 0f;
            }
            catch
            {
                _circleTeleportStartX = 0f;
                _circleTeleportStartY = 0f;
            }

            if (_spaceActive && (IsActionPhysicallyDown(_bloodRushKey) || !CombatRequested()
                || (VirtualKeyForAction(_bloodRushKey)<=2 && (!PointerMatchesSample() || IsCursorOverClickDangerUi())))) return false;
            if (!TrySendCircleTeleportActionDown(_bloodRushKey))
                return false;

            _circleTeleportBloodRushKeyOwned = true;
            _circleTeleportTransformObserved = false;
            _circleTeleportCastAccepted = false;
            if (retry)
                _circleTeleportRetryCount++;

            _circleTeleportCastTick = tick;
            _circleTeleportKeyUpTick = tick + CircleTeleportCastHoldTicks;
            _circleTeleportTimeoutTick = tick + (_spaceActive && _circleTeleportSameCircleRecast
                ? Math.Max(30, Math.Min(42, (int)Math.Ceiling((Math.Max(0.0, Hud.Game.CurrentLatency) + 250.0) * 0.06)))
                : CircleTeleportPostCastTimeoutTicks);
            _circleTeleportStage = CircleTeleportStage.Casting;
            return true;
        }

        private bool TryRetryCircleTeleportBloodRush(int tick)
        {
            IPlayerSkill bloodRush = ResolveBloodRushSkill();
            if (!CanCastBloodRush(bloodRush) || (_spaceActive && !SafeLanding(_circleTeleportDestination)) || !MoveCircleTeleportCursor(tick))
                return false;

            return BeginCircleTeleportBloodRushPress(tick, true);
        }

        private void ObserveCircleTeleportAcceptance()
        {
            if (_circleTeleportStage != CircleTeleportStage.Casting
                && _circleTeleportStage != CircleTeleportStage.WaitingForTeleport)
                return;

            try
            {
                bool transforming = Hud.Game.Me.AnimationState == AcdAnimationState.Transform;
                if (!transforming)
                    _circleTeleportStartWasTransform = false;
                if (transforming && !_circleTeleportStartWasTransform)
                    _circleTeleportTransformObserved = true;
                IPlayerSkill skill = Hud.Game.Me.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_BloodRush);
                _circleTeleportCastAccepted |= _circleTeleportTransformObserved || (skill != null
                    && (skill.Charges < _circleTeleportStartCharges
                        || (skill.CooldownStartTick > 0 && skill.CooldownStartTick != _circleTeleportStartCooldownTick)));
            }
            catch { }
        }

        private bool IsCompletedGreaterRiftRewardDialogVisible()
        {
            try
            {
                if (_conversationDialogMain == null || !_conversationDialogMain.Visible)
                    return false;

                bool inGreaterRift = Hud.Game.Me != null &&
                    (Hud.Game.Me.InGreaterRift || Hud.Game.SpecialArea == SpecialArea.GreaterRift);

                return inGreaterRift && Hud.Game.RiftPercentage >= 100.0d && !BossAlive();
            }
            catch
            {
                return false;
            }
        }

        // Check again at key-down in case health fell while the cursor was settling.
        private bool CanPayBloodRush(IPlayerSkill skill)
        {
            return skill!=null && (!HealthAtOrBelow(0.10) || !BloodRushCostsLife(skill));
        }

        private bool CanCastBloodRush(IPlayerSkill bloodRush)
        {
            return CanPayBloodRush(bloodRush)
                && _bloodRushKeyKnown
                && _bloodRushKey != _lanceKey
                && _bloodRushKey != _siphonKey
                && Hud.Game.Me.AnimationState != AcdAnimationState.Transform
                // Metabolism can report no cooldown while its charges are empty.
                // Do not take cursor ownership for a cast the game cannot accept.
                && (bloodRush.Charges > 0 || (!bloodRush.IsOnCooldown
                    && !string.Equals(bloodRush.RuneNameEnglish, "Metabolism", StringComparison.OrdinalIgnoreCase)));
        }

        private bool MoveCircleTeleportCursor(int tick)
        {
            if (_circleTeleportDestination != null)
            {
                IScreenCoordinate screen;
                try { screen = _circleTeleportDestination.ToScreenCoordinate(); }
                catch { return false; }
                if (!IsValidCircleTeleportScreenPoint(screen))
                    return false;
                _circleTeleportCursorX = screen.X;
                _circleTeleportCursorY = screen.Y;
            }
            // Blood Rush is a keyboard-cast movement skill. Unlike mouse-cast Siphon,
            // aiming over HUD controls cannot click or activate them.
            if (!IsInsideGameWindow(_circleTeleportCursorX, _circleTeleportCursorY))
                return false;

            try
            {
                int x = (int)Math.Round((double)_circleTeleportCursorX);
                int y = (int)Math.Round((double)_circleTeleportCursorY);
                if (IsCursorAtPoint(x, y, 2.25f))
                    return true;

                BeginCursorOwnershipIfNeeded(tick);
                if (!SetCursorPosClient(x, y))
                    return false;

                _lastPluginCursorX = x;
                _lastPluginCursorY = y;
                _lastPluginCursorMoveTick = tick;
                _lastMouseMoveTick = tick;
                _cursorWasMovedByPlugin = true;
                return true;
            }
            catch { return false; }
        }

        private bool HasCircleTeleportMovement()
        {
            try
            {
                IWorldCoordinate me = Hud.Game.Me.FloorCoordinate;
                if (me == null)
                    return false;

                float dx = me.X - _circleTeleportStartX;
                float dy = me.Y - _circleTeleportStartY;
                return dx * dx + dy * dy >= CircleTeleportArrivalDistanceSq;
            }
            catch { return false; }
        }

        private void ResumeCircleTeleportTarget(int tick)
        {
            uint acd = _circleTeleportTargetAcdId;
            _circleTeleportLastAccepted = _circleTeleportCastAccepted
                || (_circleTeleportCastTick > 0 && !_circleTeleportSameCircleRecast && HasCircleTeleportMovement());
            if ((_spaceActive || _manualSacrifice) && _circleTeleportDestination!=null)
            {
                // Do not erase a burst that began before the jump.
                var life=Hud.Game.Me.Defense;
                if (life!=null && life.HealthMax>0)
                {
                    double landed=life.HealthCur/(double)life.HealthMax;
                    if (_circleTeleportLastAccepted && BloodRushCostsLife(ResolveBloodRushSkill()))
                        {
                    _lossPeak=Math.Max(landed,_lossPeak-0.10);
                    _netBase=Math.Max(landed,_netBase-0.10);
                }
                    if (HeavyLoss(_lossPeak,landed)) _lossTick=tick;
                    if (AutoSiphonEnabled && !_shield && landed<=0.35)
                    {
                        _blockedUntil=Math.Max(_blockedUntil,tick+36);
                        if (!HeavyLoss(_lossPeak,landed)) _damageRearm=Math.Max(_damageRearm,_blockedUntil);
                    }
                }
                float miss=Hud.Game.Me.FloorCoordinate.XYDistanceTo(_circleTeleportDestination);
                if (_globeRush && _circleTeleportLastAccepted && miss<=3f)
                {
                    _globeAfter=tick+45;
                    _returnRingUntil=tick+180;
                    _nextPlan=tick;
                }
                // FinishHop validates the remaining distance and safety from the actual landing.
                if (_hopGoal!=null && !_circleTeleportLastAccepted) { _hopGoal=null; _nextPlan=tick; }
                if (!_circleTeleportLastAccepted || miss>9)
                {
                    if (SacrificeCast)
                        _nextSacrifice=Math.Max(_nextSacrifice,tick+18);
                    else
                    {
                        if (!HasCircleTeleportMovement()) MovementBlocked(tick);
                        RememberRushMiss(tick,72);
                    }
                }
                AssistLog("accepted="+_circleTeleportLastAccepted+" missYards="+miss.ToString("0.0"));
            }
            // Motion sampling is suspended during our circle cast. Consume its known
            // displacement so the next collection does not treat it as manual movement.
            // Preserve detection of genuine running and of any subsequent displacement.
            var me = Hud.Game.Me;
            if (_circleTeleportLastAccepted && me != null && me.AnimationState != AcdAnimationState.Running)
            {
                if (AutoSiphonEnabled && _circleTeleportCastTick > 0)
                {
                    bool downtimeRecast=(_spaceActive || _manualSacrifice) && _circleTeleportSameCircleRecast && (_sacrificeGuardian!=0 ||
                        !IsBuffActive(_snoLandOfTheDead) && !CorpsesAvailable(tick));
                    _landingUntil = downtimeRecast ? 0 : tick + 18;
                    _resumeSiphonUntil=downtimeRecast && _sacrificeGuardian==0 ? tick+12 : 0;
                    _rushInFlight = me.AnimationState == AcdAnimationState.Transform;
                }
                var position = me.FloorCoordinate;
                if (position != null)
                {
                    _lastMeX = position.X;
                    _lastMeY = position.Y;
                    _haveLastMePos = true;
                }
            }
            if (SacrificeCast && _circleTeleportLastAccepted)
            {
                _sacrificeChargeBefore=_circleTeleportStartCharges;
                _sacrificeObserveUntil=tick+18;
            }
            int pendingRequest = _circleTeleportRequestUntilTick;
            ClearCircleTeleportState();
            _circleTeleportRequestUntilTick = pendingRequest;

            IMonster target = FindAliveMonsterByAcdId(acd);
            if (_spaceActive && _circleTeleportLastAccepted && IsAliveTarget(target) && (IsBossLike(target) || IsLeader(target)))
            {
                _returnElite=acd; _returnUntil=tick+6;
                if (_manualJuggerLockAcdId==0 && _guardian==null && CanRouteToElite(target,tick) &&
                    SafeDistance(target)<=50 && InCircle(Hud.Game.Me.FloorCoordinate))
                {
                    RememberEngagedElite(target,tick);
                    _spaceLeader=target;
                }
            }
            if (target == null || !target.IsAlive)
                return;

            _movementEscapeLatched = false;
            _movementDisengageUntilTick = 0;
            _manualCursorOverrideUntilTick = 0;
            _lockedTargetAcdId = acd;
            _lockedTargetKeepUntilTick = Math.Max(_lockedTargetKeepUntilTick, tick + LockedTargetKeepTicks);
            _reacquireAcdId = acd;
            _reacquireUntilTick = Math.Max(_reacquireUntilTick, tick + CircleTeleportReacquireTicks);
            RememberEngagementFocus(target, tick);
            PrepareImmediateRetarget(target, tick);
            _forcedSnapAcdId = acd;
            _forcedSnapUntilTick = Math.Max(_forcedSnapUntilTick, tick + CircleTeleportReacquireTicks);
            ArmPostTeleportReacquireTarget(acd, tick);
            _postTeleportReacquireUntilTick = Math.Max(_postTeleportReacquireUntilTick, tick + CircleTeleportReacquireTicks);
            if (_circleReengageAcdId == acd)
                _circleReengageUntilTick = Math.Max(_circleReengageUntilTick, tick + CircleReengageSnapshotTicks);

            if (IsAliveTarget(target))
                TrySnap(target, tick);
        }

        private void ReleaseCircleTeleportBloodRushKey()
        {
            if (!_circleTeleportBloodRushKeyOwned)
                return;

            SendActionUp(_bloodRushKey);
            _circleTeleportBloodRushKeyOwned = false;
        }

        private void ClearCircleTeleportState()
        {
            _globeRush=false;
            ReleaseCircleTeleportBloodRushKey();
            _circleTeleportRequestUntilTick = 0;
            _circleTeleportDestination = null;
            _circleTeleportCastAccepted = false;
            _circleTeleportStartWasTransform = false;
            _circleTeleportStartCharges = _circleTeleportStartCooldownTick = 0;
            _circleTeleportStage = CircleTeleportStage.Idle;
            _circleTeleportAimReadyTick = 0;
            _circleTeleportCastTick = 0;
            _circleTeleportKeyUpTick = 0;
            _circleTeleportTimeoutTick = 0;
            _circleTeleportTransformObserved = false;
            _circleTeleportRetryCount = 0;
            _circleTeleportTargetAcdId = 0;
            _circleTeleportCursorX = 0f;
            _circleTeleportCursorY = 0f;
            _circleTeleportStartX = 0f;
            _circleTeleportStartY = 0f;
            _globeSacrifice = false;
            _manualSacrifice=false; _circleTeleportSameCircleRecast = false;
            _sacrificeGuardian = 0;
        }

        private void CaptureCircleReengageSnapshot(IMonster target, int tick)
        {
            uint acd = GetMonsterAcdId(target);
            if (acd == 0 || !IsPestilenceImmediateReengageTarget(target))
            {
                ClearCircleReengageSnapshot();
                return;
            }

            _circleReengageAcdId = acd;
            _circleReengageDx = 0f;
            _circleReengageDy = 0f;
            _circleReengageBodyRatio = 0.40f;
            _circleReengageSideRatio = 0f;
            _circleReengageHasBodyPoint = true;

            if (_verifiedHoverAcdId == acd)
            {
                if (_verifiedHoverHasBodyPoint)
                {
                    _circleReengageBodyRatio = _verifiedHoverBodyRatio;
                    _circleReengageSideRatio = _verifiedHoverSideRatio;
                }
                else if (_verifiedHoverHasTargetAnchor)
                {
                    _circleReengageDx = _verifiedHoverScreenX - _verifiedHoverTargetScreenX;
                    _circleReengageDy = _verifiedHoverScreenY - _verifiedHoverTargetScreenY;
                    _circleReengageHasBodyPoint = false;
                }
            }
            else if (_cachedHoverAcdId == acd)
            {
                _circleReengageDx = _cachedHoverDx;
                _circleReengageDy = _cachedHoverDy;
                _circleReengageBodyRatio = _cachedHoverBodyRatio;
                _circleReengageSideRatio = _cachedHoverSideRatio;
                _circleReengageHasBodyPoint = _cachedHoverHasBodyPoint;
            }
            else if (_stableLockAcdId == acd)
            {
                _circleReengageDx = _stableLockDx;
                _circleReengageDy = _stableLockDy;
                _circleReengageHasBodyPoint = false;
            }
            else if (_lastHoverAcdId == acd && tick - _lastHoverTick <= HoverTruthRecentTicks)
            {
                _circleReengageDx = _lastHoverDx;
                _circleReengageDy = _lastHoverDy;
                _circleReengageHasBodyPoint = false;
            }

            _circleReengageUntilTick = tick + CircleReengageSnapshotTicks;
            _circleReengageReleaseTick = 0;
            _circleReengageReleaseCursorCaptured = false;
        }

        private IMonster GetCircleReengageSnapshotTarget(int tick)
        {
            if (_circleReengageAcdId == 0 || tick <= 0 || tick > _circleReengageUntilTick)
            {
                ClearCircleReengageSnapshot();
                return null;
            }

            IMonster target = FindAliveMonsterByAcdId(_circleReengageAcdId);
            if (!IsPestilenceImmediateReengageTarget(target) || IsInvulnerable(target) || IsIllusionOrClone(target))
            {
                ClearCircleReengageSnapshot();
                return null;
            }

            return target;
        }

        private bool TryResumeCircleReengageSnapshot(int tick)
        {
            IMonster target = GetCircleReengageSnapshotTarget(tick);
            if (!IsAliveTarget(target))
                return false;

            if (_circleReengageReleaseCursorCaptured && _circleReengageReleaseTick > 0)
            {
                float cursorDx = Hud.Window.CursorX - _circleReengageReleaseCursorX;
                float cursorDy = Hud.Window.CursorY - _circleReengageReleaseCursorY;
                if (cursorDx * cursorDx + cursorDy * cursorDy > CircleReengageManualOverrideThresholdSq)
                {
                    ClearCircleReengageSnapshot();
                    return false;
                }
            }

            uint acd = GetMonsterAcdId(target);
            PrepareImmediateRetarget(target, tick);
            LockTarget(target, tick);
            _reacquireAcdId = acd;
            _reacquireUntilTick = Math.Max(_reacquireUntilTick, tick + CircleTeleportReacquireTicks);
            RememberEngagementFocus(target, tick);
            return TryMoveCircleReengageSnapshot(target, tick);
        }

        private bool TryMoveCircleReengageSnapshot(IMonster target, int tick)
        {
            if (!IsAliveTarget(target) || GetMonsterAcdId(target) != _circleReengageAcdId)
                return false;

            float targetX, targetY;
            if (!TryGetMonsterScreen(target, out targetX, out targetY))
                return false;

            float dx = _circleReengageDx;
            float dy = _circleReengageDy;
            if (_circleReengageHasBodyPoint)
            {
                ProbeGeometry geometry;
                if (TryBuildProbeGeometry(target, targetX, targetY, out geometry))
                    GetBodyProbeOffset(geometry, _circleReengageBodyRatio, _circleReengageSideRatio, out dx, out dy);
            }

            float pointX = targetX + dx;
            float pointY = targetY + dy;
            if (!IsAutoSnapHoverPoint(pointX, pointY) || !SafeMouseMove(pointX, pointY, tick, _circleReengageAcdId))
                return false;

            uint acd = _circleReengageAcdId;
            _lastMouseMoveTick = tick;
            RememberCachedHoverPoint(target, acd, dx, dy, tick, CircleReengageSnapshotTicks, ReacquireWindowTicks);
            _stableLockAcdId = acd;
            _stableLockDx = dx;
            _stableLockDy = dy;
            _stableLockUntilTick = Math.Max(_stableLockUntilTick, tick + StableLockTicks);
            _softLockAcdId = acd;
            _softLockDx = dx;
            _softLockDy = dy;
            _softLockUntilTick = Math.Max(_softLockUntilTick, tick + SoftLockTicks);
            return true;
        }

        private void MarkCircleReengageRelease(int tick)
        {
            if (_circleReengageAcdId == 0 || tick > _circleReengageUntilTick)
                return;

            _circleReengageReleaseTick = tick;
            _circleReengageUntilTick = Math.Max(_circleReengageUntilTick, tick + CircleReengageSnapshotTicks);
            try
            {
                _circleReengageReleaseCursorX = Hud.Window.CursorX;
                _circleReengageReleaseCursorY = Hud.Window.CursorY;
                _circleReengageReleaseCursorCaptured = true;
            }
            catch { _circleReengageReleaseCursorCaptured = false; }
        }

        private void ClearCircleReengageSnapshot()
        {
            _circleReengageAcdId = 0;
            _circleReengageDx = 0f;
            _circleReengageDy = 0f;
            _circleReengageBodyRatio = 0f;
            _circleReengageSideRatio = 0f;
            _circleReengageHasBodyPoint = false;
            _circleReengageUntilTick = 0;
            _circleReengageReleaseTick = 0;
            _circleReengageReleaseCursorX = 0f;
            _circleReengageReleaseCursorY = 0f;
            _circleReengageReleaseCursorCaptured = false;
        }

        private IPlayerSkill ResolveBloodRushSkill()
        {
            try
            {
                IPlayerSkill skill = Hud.Game.Me.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_BloodRush);
                if (skill != null)
                {
                    _bloodRushKey = skill.Key;
                    _bloodRushKeyKnown = _bloodRushKey != ActionKey.Unknown;
                    return _bloodRushKeyKnown ? skill : null;
                }
            }
            catch { }

            try
            {
                IPlayerSkill[] slots = Hud.Game.Me.Powers.SkillSlots;
                if (slots != null)
                {
                    for (int i = 0; i < slots.Length; i++)
                    {
                        IPlayerSkill skill = slots[i];
                        if (skill == null || skill.SnoPower == null || skill.SnoPower.Sno != _snoBloodRush)
                            continue;

                        _bloodRushKey = skill.Key;
                        _bloodRushKeyKnown = _bloodRushKey != ActionKey.Unknown;
                        return _bloodRushKeyKnown ? skill : null;
                    }
                }
            }
            catch { }

            _bloodRushKey = ActionKey.Unknown;
            _bloodRushKeyKnown = false;
            return null;
        }

        private IMonster GetCircleTeleportTarget(int tick)
        {
            if (_trashMode) return _densityTarget;
            IMonster target = GetManualJuggerLockTarget();
            if (IsCircleTeleportEliteTarget(target)) return target;

            // A temporary Siphon/minion hover must not replace the active Lance elite.
            target = FindAliveMonsterByAcdId(_snapPhaseAcdId);
            if (IsCircleTeleportEliteTarget(target) && (IsLeader(target) || IsBossLike(target))) return target;
            target = FindAliveMonsterByAcdId(_lockedTargetAcdId);
            if (IsCircleTeleportEliteTarget(target) && (IsLeader(target) || IsBossLike(target))) return target;

            try { target = Hud.Game.SelectedMonster2; } catch { target = null; }
            if (IsCircleTeleportEliteTarget(target)) return target;

            target = GetEngagementFocusTarget(tick);
            if (IsCircleTeleportEliteTarget(target)) return target;

            target = FindAliveMonsterByAcdId(_lockedTargetAcdId);
            if (IsCircleTeleportEliteTarget(target)) return target;

            target = FindAliveMonsterByAcdId(_lastSiphonTargetAcdId);
            if (IsCircleTeleportEliteTarget(target)) return target;

            target = FindAliveMonsterByAcdId(_verifiedHoverAcdId);
            if (IsCircleTeleportEliteTarget(target)) return target;

            target = FindAliveMonsterByAcdId(_stableLockAcdId);
            if (IsCircleTeleportEliteTarget(target)) return target;

            target = FindAliveMonsterByAcdId(_cachedHoverAcdId);
            if (IsCircleTeleportEliteTarget(target)) return target;

            target = FindAliveMonsterByAcdId(_reacquireAcdId);
            return IsCircleTeleportEliteTarget(target) ? target : null;
        }

        private bool IsCircleTeleportEliteTarget(IMonster target)
        {
            if (!IsAliveTarget(target) || IsIllusionOrClone(target) || IsInvulnerable(target))
                return false;

            if (IsLeader(target))
                return JuggerAllowed(target);

            if (IsBossLike(target))
                return RgAutoSnapSiphonAssist;

            return IsEliteMinionLike(target);
        }

        private bool TryPickCircleTeleportPoint(ref IMonster target, out IWorldCoordinate bestPoint, out bool sameCircleRecast)
        {
            bestPoint = null;
            sameCircleRecast = false;
            if (Hud.Game.Me == null || Hud.Game.Me.FloorCoordinate == null)
                return false;

            IWorldCoordinate me = Hud.Game.Me.FloorCoordinate;
            IWorldCoordinate targetCoordinate = target != null ? target.FloorCoordinate : null;
            List<MobilityCircleCandidate> candidates = new List<MobilityCircleCandidate>(8);

            try
            {
                foreach (IActor actor in Hud.Game.Actors)
                {
                    if (actor == null || actor.FloorCoordinate == null || actor.IsDisabled)
                        continue;

                    MobilityCircleKind kind = GetMobilityCircleKind(actor);
                    if (kind == MobilityCircleKind.None)
                        continue;

                    IWorldCoordinate center = actor.FloorCoordinate;
                    float playerDistance = me.XYDistanceTo(center);
                    bool playerInside = playerDistance <= MobilityCircleRadiusYards + MobilityCircleInsideToleranceYards;
                    IMonster combatTarget = ResolveCircleCombatTarget(center, target);
                    if (targetCoordinate != null && combatTarget == null)
                        continue;
                    IWorldCoordinate combatCoordinate = combatTarget != null ? combatTarget.FloorCoordinate : null;
                    float targetDistance = combatCoordinate != null ? combatCoordinate.XYDistanceTo(center) : -1f;

                    IScreenCoordinate screen;
                    try { screen = center.ToScreenCoordinate(); }
                    catch { continue; }
                    if (!IsValidCircleTeleportScreenPoint(screen))
                        continue;

                    // Native presence/IsDisabled controls eligibility. Estimated age
                    // only ranks freshness; it must not reject a still-active circle.
                    float remaining = GetMobilityCircleRemainingSeconds(actor);
                    candidates.Add(new MobilityCircleCandidate
                    {
                        Actor = actor,
                        Center = center,
                        CombatTarget = combatTarget,
                        Kind = kind,
                        PlayerDistance = playerDistance,
                        TargetDistance = targetDistance,
                        RemainingSeconds = remaining,
                        PlayerInside = playerInside,
                    });
                }
            }
            catch { }

            if (candidates.Count <= 0)
                return false;

            // Prefer retaining the engagement. Alternate nearby elites remain a fallback
            // only when no in-range circle supports the original target.
            bool keepsTarget = false;
            for (int i = 0; i < candidates.Count; i++)
                if (target != null && SameMonster(candidates[i].CombatTarget, target))
                    keepsTarget = true;
            if (keepsTarget)
                for (int i = candidates.Count - 1; i >= 0; i--)
                    if (!SameMonster(candidates[i].CombatTarget, target))
                        candidates.RemoveAt(i);

            MobilityCircleCandidate current;
            bool hasCurrent = TryGetCurrentMobilityCircle(candidates, out current);
            MobilityCircleCandidate chosen;
            if (hasCurrent)
            {
                // A higher-priority circle always wins. Otherwise move only to a
                // fresher sibling of the same type. If the current circle is expiring,
                // allow the next configured priority; otherwise recast inside it for BIP.
                if (!TryGetBestCircleByPriority(candidates, targetCoordinate, (MobilityCircleKind)((int)current.Kind - 1), out chosen)
                    && !TryGetLongerSameKindCircle(candidates, current, targetCoordinate, out chosen))
                {
                    if (current.RemainingSeconds <= MobilityCircleExpiringSeconds
                        && TryGetBestLowerPriorityCircle(candidates, current.Kind, targetCoordinate, out chosen))
                    {
                        // chosen by the lower-priority expiry fallback
                    }
                    else
                    {
                        chosen = current;
                    }
                }
            }
            else
            {
                if (!TryGetBestCircleByPriority(candidates, targetCoordinate, MobilityCircleKind.TriuneCooldown, out chosen))
                    return false;
            }

            sameCircleRecast = chosen.PlayerInside;
            if (chosen.CombatTarget != null)
                target = chosen.CombatTarget;
            IWorldCoordinate chosenTargetCoordinate = target != null ? target.FloorCoordinate : null;
            if (!TryBuildCircleTeleportDestination(chosen, chosenTargetCoordinate, out bestPoint))
                return false;
            // The in-circle BIP offset must pass the same range gate as its center.
            if (!IsCircleDestinationInCombatRange(bestPoint, target))
                bestPoint = chosen.Center;
            return IsCircleDestinationInCombatRange(bestPoint, target);
        }

        private bool IsCircleDestinationInCombatRange(IWorldCoordinate point, IMonster target)
        {
            if (point == null)
                return false;
            if (target == null)
                return true;
            if (target.FloorCoordinate == null)
                return false;
            return point.XYDistanceTo(target.FloorCoordinate) <= MobilityTargetHardLimitYards;
        }

        private IMonster ResolveCircleCombatTarget(IWorldCoordinate circle, IMonster preferred)
        {
            if (circle == null)
                return null;

            if (IsCircleTeleportEliteTarget(preferred) && preferred.FloorCoordinate != null)
            {
                if (IsCircleDestinationInCombatRange(circle, preferred))
                    return preferred;
                if (GetMonsterAcdId(preferred) == _manualJuggerLockAcdId)
                    return null;
            }

            IMonster best = null;
            int bestRank = int.MaxValue;
            float bestScore = float.MinValue;
            try
            {
                foreach (IMonster monster in Hud.Game.AliveMonsters)
                {
                    if (!IsCircleTeleportEliteTarget(monster) || monster.FloorCoordinate == null)
                        continue;

                    float distance = circle.XYDistanceTo(monster.FloorCoordinate);
                    if (!IsCircleDestinationInCombatRange(circle, monster))
                        continue;

                    int rank = IsLeader(monster) ? 0 : 1;
                    float score = GetMobilityZeiDistanceScore(distance);
                    if (best == null || rank < bestRank || (rank == bestRank && score > bestScore + 0.10f))
                    {
                        best = monster;
                        bestRank = rank;
                        bestScore = score;
                    }
                }
            }
            catch { }

            return best;
        }

        private float GetMobilityZeiDistanceScore(float distance)
        {
            if (distance <= MobilityZeiOptimalDistanceYards)
                return distance;
            if (distance <= 60.0f)
                return MobilityZeiOptimalDistanceYards - (distance - MobilityZeiOptimalDistanceYards) * 0.25f;
            return 47.5f - (distance - 60.0f) * 1.5f;
        }

        private bool TryGetCurrentMobilityCircle(List<MobilityCircleCandidate> candidates, out MobilityCircleCandidate current)
        {
            current = default(MobilityCircleCandidate);
            bool found = false;
            for (int i = 0; i < candidates.Count; i++)
            {
                MobilityCircleCandidate candidate = candidates[i];
                if (!candidate.PlayerInside)
                    continue;

                if (!found || (int)candidate.Kind < (int)current.Kind
                    || (candidate.Kind == current.Kind && candidate.PlayerDistance < current.PlayerDistance))
                {
                    current = candidate;
                    found = true;
                }
            }
            return found;
        }

        private bool TryGetBestCircleByPriority(List<MobilityCircleCandidate> candidates, IWorldCoordinate target, MobilityCircleKind maxKind, out MobilityCircleCandidate best)
        {
            best = default(MobilityCircleCandidate);
            bool found = false;
            MobilityCircleKind bestKind = MobilityCircleKind.None;
            for (int i = 0; i < candidates.Count; i++)
            {
                MobilityCircleCandidate candidate = candidates[i];
                if ((int)candidate.Kind > (int)maxKind || (int)candidate.Kind > (int)bestKind)
                    continue;

                if (!found || (int)candidate.Kind < (int)bestKind
                    || (candidate.Kind == bestKind && IsBetterMobilityCircle(candidate, best, target)))
                {
                    best = candidate;
                    bestKind = candidate.Kind;
                    found = true;
                }
            }
            return found;
        }

        private bool TryGetLongerSameKindCircle(List<MobilityCircleCandidate> candidates, MobilityCircleCandidate current, IWorldCoordinate target, out MobilityCircleCandidate best)
        {
            best = default(MobilityCircleCandidate);
            bool found = false;
            for (int i = 0; i < candidates.Count; i++)
            {
                MobilityCircleCandidate candidate = candidates[i];
                if (candidate.Kind != current.Kind || candidate.Actor == current.Actor
                    || candidate.RemainingSeconds <= current.RemainingSeconds + MobilityCircleDurationEpsilonSeconds)
                {
                    continue;
                }

                if (!found || candidate.RemainingSeconds > best.RemainingSeconds + MobilityCircleDurationEpsilonSeconds
                    || (Math.Abs(candidate.RemainingSeconds - best.RemainingSeconds) <= MobilityCircleDurationEpsilonSeconds
                        && IsBetterMobilityCircle(candidate, best, target)))
                {
                    best = candidate;
                    found = true;
                }
            }
            return found;
        }

        private bool TryGetBestLowerPriorityCircle(List<MobilityCircleCandidate> candidates, MobilityCircleKind currentKind, IWorldCoordinate target, out MobilityCircleCandidate best)
        {
            best = default(MobilityCircleCandidate);
            bool found = false;
            MobilityCircleKind bestKind = MobilityCircleKind.None;
            for (int i = 0; i < candidates.Count; i++)
            {
                MobilityCircleCandidate candidate = candidates[i];
                if ((int)candidate.Kind <= (int)currentKind || candidate.Kind == MobilityCircleKind.None)
                    continue;

                if (!found || (int)candidate.Kind < (int)bestKind
                    || (candidate.Kind == bestKind && IsBetterMobilityCircle(candidate, best, target)))
                {
                    best = candidate;
                    bestKind = candidate.Kind;
                    found = true;
                }
            }
            return found;
        }

        private bool IsBetterMobilityCircle(MobilityCircleCandidate candidate, MobilityCircleCandidate current, IWorldCoordinate target)
        {
            bool candidateHasTarget = candidate.TargetDistance >= 0f;
            bool currentHasTarget = current.TargetDistance >= 0f;
            if (candidateHasTarget && currentHasTarget)
            {
                float candidateScore = GetMobilityZeiDistanceScore(candidate.TargetDistance);
                float currentScore = GetMobilityZeiDistanceScore(current.TargetDistance);
                if (candidateScore > currentScore + 0.10f)
                    return true;
                if (currentScore > candidateScore + 0.10f)
                    return false;
            }
            else if (candidateHasTarget != currentHasTarget)
            {
                return candidateHasTarget;
            }
            else
            {
                if (candidate.PlayerDistance > current.PlayerDistance + 0.10f)
                    return true;
                if (current.PlayerDistance > candidate.PlayerDistance + 0.10f)
                    return false;
            }

            if (candidate.RemainingSeconds > current.RemainingSeconds + MobilityCircleDurationEpsilonSeconds)
                return true;
            if (current.RemainingSeconds > candidate.RemainingSeconds + MobilityCircleDurationEpsilonSeconds)
                return false;

            return candidate.PlayerDistance < current.PlayerDistance;
        }

        private bool TryBuildCircleTeleportDestination(MobilityCircleCandidate candidate, IWorldCoordinate target, out IWorldCoordinate destination)
        {
            destination = candidate.Center;
            if (!candidate.PlayerInside || candidate.Center == null)
                return destination != null;

            IWorldCoordinate me = null;
            try { me = Hud.Game.Me.FloorCoordinate; } catch { }
            if (me == null || me.XYDistanceTo(candidate.Center) >= 2.5f)
                return destination != null;

            float dx = 0f;
            float dy = 0f;
            if (target != null)
            {
                // Recast tangentially inside the circle. This spends Blood Rush for BIP
                // without adding meaningful distance from the preserved Lance target.
                float radialX = candidate.Center.X - target.X;
                float radialY = candidate.Center.Y - target.Y;
                dx = -radialY;
                dy = radialX;
            }
            if (Math.Abs(dx) + Math.Abs(dy) < 0.01f)
            {
                dx = me.X - candidate.Center.X;
                dy = me.Y - candidate.Center.Y;
            }
            if (Math.Abs(dx) + Math.Abs(dy) < 0.01f)
                dx = 1f;

            float length = (float)Math.Sqrt(dx * dx + dy * dy);
            IWorldCoordinate offset = candidate.Center.Offset(
                dx / Math.Max(0.01f, length) * MobilityCircleSameRecastOffsetYards,
                dy / Math.Max(0.01f, length) * MobilityCircleSameRecastOffsetYards,
                0f);

            if (IsValidCircleTeleportWorldPoint(offset))
            {
                destination = offset;
                return true;
            }

            return IsValidCircleTeleportWorldPoint(destination);
        }

        private bool IsValidCircleTeleportWorldPoint(IWorldCoordinate point)
        {
            if (point == null || !point.IsValid)
                return false;

            try { return IsValidCircleTeleportScreenPoint(point.ToScreenCoordinate()); }
            catch { return false; }
        }

        private float GetMobilityCircleRemainingSeconds(IActor actor)
        {
            try
            {
                float age = (Hud.Game.CurrentGameTick - actor.CreatedAtInGameTick) / 60.0f;
                float remaining = MobilityCircleLifetimeSeconds - age;
                return remaining > 0f && remaining <= MobilityCircleLifetimeSeconds + 1.0f ? remaining : 0f;
            }
            catch { return 0f; }
        }

        private bool IsValidCircleTeleportScreenPoint(IScreenCoordinate screen)
        {
            return screen != null && IsInsideGameWindow(screen.X, screen.Y);
        }

        private MobilityCircleKind GetMobilityCircleKind(IActor actor)
        {
            if (IsOculusActor(actor))
                return MobilityCircleKind.Oculus;

            if (actor == null || actor.SnoActor == null)
                return MobilityCircleKind.None;

            ActorSnoEnum sno = actor.SnoActor.Sno;
            if (TriuneDamageTeleportFallbackEnabled
                && (sno == ActorSnoEnum._p2_itempassive_unique_ring_017_dome_purple
                    || sno == ActorSnoEnum._p75_itempassive_unique_ring_017_dome_purple_red
                    || IsTriuneProxy(actor, Hud.Sno.Attributes.Power_Buff_1_Visual_Effect_None)))
            {
                return MobilityCircleKind.TriuneDamage;
            }

            if (TriuneCooldownTeleportFallbackEnabled
                && (sno == ActorSnoEnum._p2_itempassive_unique_ring_017_dome_blue
                    || IsTriuneProxy(actor, Hud.Sno.Attributes.Power_Buff_7_Visual_Effect_None)))
            {
                return MobilityCircleKind.TriuneCooldown;
            }

            return MobilityCircleKind.None;
        }

        private bool IsTriuneProxy(IActor actor, IAttribute visualAttribute)
        {
            try
            {
                return actor != null
                    && actor.SnoActor != null
                    && actor.SnoActor.Sno == ActorSnoEnum._generic_proxy
                    && visualAttribute != null
                    && actor.GetAttributeValueAsInt(visualAttribute, TriuneProxySno, 0) == 1;
            }
            catch { return false; }
        }

        private bool IsOculusActor(IActor actor)
        {
            try
            {
                return actor != null
                    && actor.SnoActor != null
                    && actor.SnoActor.Sno == ActorSnoEnum._generic_proxy
                    && actor.GetAttributeValueAsInt(
                        Hud.Sno.Attributes.Power_Buff_1_Visual_Effect_None,
                        Hud.Sno.SnoPowers.OculusRing.Sno) == 1;
            }
            catch { return false; }
        }

        private bool _trashMode;
        private int _densityNext,_densityCount;
        private uint _densityWorld;
        private IWorldCoordinate _trashPulsePoint;
        private IWorldCoordinate _densityCenter;
        private IMonster _densityTarget;
        private readonly List<IMonster> _densityPool=new List<IMonster>(128);

        private IWorldCoordinate _trashOrigin;
        private void SetTrashMode(bool enabled)
        {
            if (_trashMode==enabled) return;
            _trashMode=enabled; _trashFocus=null; _trashReturnTick=0;
            _trashOrigin=enabled?Hud.Game.Me.FloorCoordinate.Offset(0,0,0):null;
            _trashPulsePoint=null;
            _densityWorld=enabled ? Hud.Game.Me.WorldId : 0;
            _densityCenter=null;
            _densityTarget=null;
            _densityNext=_densityCount=0;
            _densityPool.Clear();
            ClearManualJuggerLock();
            ClearAutosnapLockState();
            ClearEngagedElite();
            ClearLateRefreshIntent();
            _hopGoal=null;
            _spaceLeader=null;
            _routeLeaders.Clear();
            _packMemory.Clear();
            _lastPackKill=0; _blockedLeader=0;
            _lastScan=_nextPlan=_probeYieldUntil=0;
            _probeBody=_lanceAimAcd=_returnElite=0;
            _postEliteClearPauseUntilTick=0;
            AssistLog("trash_mode="+enabled);
        }

        private void ProcessJuggerHotkey(int tick)
        {
            if (!JuggerHotkeyEnabled || JuggerHotkeyVirtualKey==0)
            {
                _juggerHotkeyWasDown=false;
                SetTrashMode(false);
                return;
            }
            if (_trashMode && (!AutoSnapEnabled || !IncludeTrashTargets ||
                _densityWorld!=Hud.Game.Me.WorldId || _trashOrigin==null ||
                _trashOrigin.XYDistanceTo(Hud.Game.Me.FloorCoordinate)>=150 || BossAlive())) SetTrashMode(false);
            bool down=IsKeyPhysicallyDown(JuggerHotkeyVirtualKey);
            if (down && !_juggerHotkeyWasDown)
            {
                if (_trashMode) { SetTrashMode(false); CycleManualEliteLock(tick); }
                else if (_manualJuggerLockAcdId==0 && _cycleIds.Count==0 && AutoSnapEnabled && IncludeTrashTargets && !BossAlive())
                {
                    SetTrashMode(true);
                    UpdateDensity(tick);
                    if (!_trashMode) CycleManualEliteLock(tick);
                }
                else CycleManualEliteLock(tick);
            }
            _juggerHotkeyWasDown=down;
            if (_trashMode && (tick>=_densityNext || tick<_densityNext-9)) UpdateDensity(tick);
        }

        private bool DensityMob(IMonster mob)
        {
            return IsAliveTarget(mob) && mob.WorldId==_densityWorld && !mob.IsElite && !IsLeader(mob) &&
                mob.Rarity!=ActorRarity.RareMinion && !IsBossLike(mob) && !IsShieldingActive(mob) &&
                mob.FloorCoordinate!=null && SafeDistance(mob)<=Math.Min(50f,PestiPick());
        }

        // Sample a bounded set of cluster centers. Aim at a living monster, never empty ground.
        private void UpdateDensity(int tick)
        {
            _densityNext=tick+9;
            _densityPool.Clear();
            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (DensityMob(m) && !AvoidSiphonAnchor(m,tick) && !IsSkipped(m,tick) && !IsEliteMinionLike(m)) _densityPool.Add(m);
                if (_densityPool.Count==128) break;
            }
            var old=_densityTarget;
            _densityTarget=null;
            _densityCenter=DensityCentroid(_densityPool,out _densityCount);
            if (_densityCenter==null) { SetTrashMode(false); return; }
            if (_trashPulsePoint==null || _densityCenter.XYDistanceTo(_trashPulsePoint)>20) _trashPulsePoint=_densityCenter;
            else if (_densityCenter.XYDistanceTo(_trashPulsePoint)>2)
                _trashPulsePoint=_trashPulsePoint.Offset(.3f*(_densityCenter.X-_trashPulsePoint.X),.3f*(_densityCenter.Y-_trashPulsePoint.Y),0);
            float best=float.MaxValue;
            bool sustain=!IsBuffActive(_snoLandOfTheDead) && !CorpsesAvailable(tick) &&
                old!=null && IsActuallySelectedTarget(old.AcdId);
            foreach (var m in _densityPool)
            {
                float d=m.FloorCoordinate.XYDistanceTo(_densityCenter);
                if (d>20 || Math.Abs(m.FloorCoordinate.Z-_densityCenter.Z)>8) continue;
                d=.35f*d+30f*(float)SafeHitPoints(m)-(SameMonster(m,old)?(sustain?4f:1.5f):0);
                if (d>=best || (_spaceActive && !SiphonPath(m))) continue;
                best=d; _densityTarget=m;
            }
            if (_densityTarget==null)
            {
                foreach(var other in _densityPool)
                    if (SiphonPath(other)) { _densityTarget=other; return; }
                SetTrashMode(false);
            }
        }

        // Snapshot IDs once so changing health cannot reorder an in-progress CTRL cycle.
        private readonly List<uint> _cycleIds=new List<uint>(12);
        private int _cycleIndex, _flashTick;
        private uint _flashId;

        private void SelectExplicit(IMonster m,int tick)
        {
            uint old=_manualJuggerLockAcdId;
            SetManualEliteLock(m,tick);
            if (_manualJuggerLockAcdId==0 || old==_manualJuggerLockAcdId) return;
            _flashId=_manualJuggerLockAcdId;
            _flashTick=tick;
            _probeBody=_lanceAimAcd=0; _probeYieldUntil=0;
            ClearPendingPulseHover();
        }

        private bool FinishingChampion(IMonster m)
        {
            if (m.Rarity!=ActorRarity.Champion || SafeHitPoints(m)>0.25 ||
                m.Pack==null || m.Pack.MonstersAlive==null) return false;
            bool seen=false;
            foreach (var other in m.Pack.MonstersAlive)
            {
                if (other==null || !other.IsAlive || other.Rarity!=ActorRarity.Champion ||
                    other.WorldId!=m.WorldId || other.Illusion) continue;
                if (other.AcdId!=m.AcdId) return false;
                seen=true;
            }
            return seen;
        }

        private void CycleManualEliteLock(int tick)
        {
            if (_cycleIds.Count==0)
            {
                _cycleIndex=0;
                var candidates=new List<IMonster>(12);
                foreach (var mob in Hud.Game.AliveMonsters)
                    if (IsManualEliteCycleCandidate(mob,tick)) candidates.Add(mob);
                SortByHealthThenDistance(candidates);
                foreach (var m in candidates)
                    if (m.AcdId!=_manualJuggerLockAcdId) _cycleIds.Add(m.AcdId);
                if (_manualJuggerLockAcdId!=0 && _cycleIds.Count>0) _cycleIds.Add(_manualJuggerLockAcdId);
            }
            while (_cycleIndex<_cycleIds.Count)
            {
                var next=FindAliveMonsterByAcdId(_cycleIds[_cycleIndex++]);
                if (!IsManualEliteCycleCandidate(next,tick)) continue;
                SelectExplicit(next,tick);
                return;
            }
            ClearManualJuggerLock();
        }

        private bool IsManualEliteCycleCandidate(IMonster monster, int tick)
        {
            if (monster==null || monster.WorldId!=Hud.Game.Me.WorldId || IsShieldingActive(monster) || !IsAliveForScan(monster) || !IsLeader(monster) || IsIllusionOrClone(monster) || IsInvulnerable(monster))
                return false;

            if (!SafeIsOnScreen(monster))
                return false;

            if (!IsWithinPestilenceTargetRange(monster))
                return false;

            return true;
        }

        private void SortByHealthThenDistance(List<IMonster> monsters)
        {
            monsters.Sort(delegate(IMonster a, IMonster b)
            {
                int jugger=IsJuggernautPack(b).CompareTo(IsJuggernautPack(a));
                if (jugger!=0) return jugger;
                double ah = SafeHitPoints(a);
                double bh = SafeHitPoints(b);
                int cmp = ah.CompareTo(bh);
                if (cmp != 0) return cmp;
                return SafeDistance(a).CompareTo(SafeDistance(b));
            });
        }

        private double SafeHitPoints(IMonster monster)
        {
            try { return monster.CurHealth / Math.Max(1.0d, monster.MaxHealth); } catch { }
            try { return monster.CurHealth; } catch { }
            return 1.0d;
        }

        private void SetManualEliteLock(IMonster monster, int tick)
        {
            uint acd = GetMonsterAcdId(monster);
            if (acd == 0)
            {
                ClearManualJuggerLock();
                return;
            }

            ClearSoftHoverLocks();
            _selectedJuggerId = IsJuggernautPack(monster) ? acd : 0;
            _selectedJuggerWorld = monster.WorldId;
            _juggerSeenTick = tick;
            _manualJuggerLockAcdId = acd;
            _manualTargetUntilTick = tick + ManualTargetLingerTicks;
            _lockedTargetAcdId = acd;
            _lockedTargetKeepUntilTick = tick + ManualTargetLingerTicks;
            _returnToRareAcdId = 0;
            _reacquireAcdId = acd;
            _reacquireUntilTick = Math.Max(_reacquireUntilTick, tick + ReacquireWindowTicks);

            ClearBadHoverState(acd);
        }

        private void RefreshManualEliteLock(int tick)
        {
            if (_manualJuggerLockAcdId == 0)
                return;

            IMonster monster = FindAliveMonsterByAcdId(_manualJuggerLockAcdId);
            if (!IsAliveForScan(monster) || !IsLeader(monster) || IsIllusionOrClone(monster) || IsInvulnerable(monster) || !IsWithinPestilenceTargetRange(monster))
            {
                ClearManualJuggerLock();
                return;
            }

            _manualTargetUntilTick = tick + ManualTargetLingerTicks;
            _lockedTargetAcdId = _manualJuggerLockAcdId;
            _lockedTargetKeepUntilTick = Math.Max(_lockedTargetKeepUntilTick, _manualTargetUntilTick);
        }

        // Keep the CTRL choice separate from active aim so normal fallback stays available.
        private void UpdateJuggerRange(int tick)
        {
            IMonster m = FindAliveMonsterByAcdId(_selectedJuggerId);
            // Keep only the selection across a short collection gap. Never aim at a stale actor.
            if (m == null && Hud.Game.Me.WorldId == _selectedJuggerWorld &&
                tick >= _juggerSeenTick && tick - _juggerSeenTick <= 30)
            {
                if (_manualJuggerLockAcdId != 0) { ArmDeadTargetHandoff(tick); ReleaseManualAim(); }
                return;
            }
            if (m == null || !m.IsAlive || m.WorldId != _selectedJuggerWorld ||
                Hud.Game.Me.WorldId != _selectedJuggerWorld)
            {
                if (_manualJuggerLockAcdId != 0) ArmDeadTargetHandoff(tick);
                ClearManualJuggerLock();
                return;
            }
            _juggerSeenTick = tick;
            if (!IsWithinPestilenceTargetRange(m) || !IsAliveForScan(m) || IsInvulnerable(m))
            {
                if (_manualJuggerLockAcdId != 0) ReleaseManualAim();
            }
            else if (_manualJuggerLockAcdId == 0 && IsLeader(m) && !IsIllusionOrClone(m))
                SetManualEliteLock(m, tick);
        }

        private void ClearManualJuggerLock()
        {
            _cycleIds.Clear(); _cycleIndex=0; _flashId=0;
            _selectedJuggerId = _selectedJuggerWorld = 0;
            if (_manualJuggerLockAcdId != 0) ReleaseManualAim();
        }

        private void ReleaseManualAim()
        {
            uint acd = _manualJuggerLockAcdId;
            if (_lockedTargetAcdId == acd)
            {
                _lockedTargetAcdId = 0;
                _lockedTargetKeepUntilTick = 0;
            }
            if (_stableLockAcdId == acd) { _stableLockAcdId = 0; _stableLockUntilTick = 0; }
            if (_softLockAcdId == acd) { _softLockAcdId = 0; _softLockUntilTick = 0; }
            if (_cachedHoverAcdId == acd) ClearCachedHoverPoint();
            ClearBadHoverState(acd);

            if (_reacquireAcdId == acd) { _reacquireAcdId = 0; _reacquireUntilTick = 0; }
            if (_alternateScanAcdId == acd) { _alternateScanAcdId = 0; _alternateScanUntilTick = 0; }
            ClearBadHoverState(acd);
            _manualJuggerLockAcdId = 0;
            _manualTargetUntilTick = 0;
        }

        private IMonster GetManualJuggerLockTarget()
        {
            if (_manualJuggerLockAcdId == 0)
                return null;

            int tick = 0;
            try { tick = Hud.Game.CurrentGameTick; } catch { }
            IMonster monster = FindAliveMonsterByAcdId(_manualJuggerLockAcdId);
            if (!IsAliveForScan(monster) || !IsLeader(monster) || IsIllusionOrClone(monster) || IsInvulnerable(monster))
                return null;

            if (!IsWithinPestilenceTargetRange(monster))
                return null;

            if (_manualTargetUntilTick > 0 && tick > _manualTargetUntilTick && !IsJuggernautPack(monster))
            {
                ClearManualJuggerLock();
                return null;
            }

            return monster;
        }

        private IMonster FindRiftGuardianTarget()
        {
            try { return FindRiftGuardianTarget(Hud.Game.AliveMonsters); }
            catch { return null; }
        }

        private IMonster FindRiftGuardianTarget(IEnumerable<IMonster> monsters)
        {
            IMonster best = null;
            float bestDist = float.MaxValue;
            try
            {
                foreach (var monster in monsters)
                {
                    if (!IsAliveTarget(monster) || !IsBossLike(monster))
                        continue;

                    float d = SafeDistance(monster);
                    if (d < bestDist)
                    {
                        best = monster;
                        bestDist = d;
                    }
                }
            }
            catch { }
            return best;
        }

        private void ClearSoftHoverLocks()
        {
            _stableLockAcdId = 0;
            _stableLockUntilTick = 0;
            _softLockAcdId = 0;
            _softLockUntilTick = 0;
            ClearCachedHoverPoint();
            _reacquireAcdId = 0;
            _reacquireUntilTick = 0;
            _alternateScanAcdId = 0;
            _alternateScanUntilTick = 0;
        }

        private void ClearAutosnapLockState()
        {
            _lockedTargetAcdId = 0;
            _lockedTargetKeepUntilTick = 0;
            _returnToRareAcdId = 0;
            _snapPhaseAcdId = 0;
            _snapPhase = 0;
            _stableLockAcdId = 0;
            _stableLockUntilTick = 0;
            _softLockAcdId = 0;
            _softLockUntilTick = 0;
            ClearCachedHoverPoint();
            _reacquireAcdId = 0;
            _reacquireUntilTick = 0;
            _alternateScanAcdId = 0;
            _alternateScanUntilTick = 0;
            ClearPendingPulseHover();
            ClearVerifiedHoverPoint();
        }

        private List<IMonster> CaptureAliveMonsters()
        {
            var result = new List<IMonster>();
            try
            {
                foreach (IMonster monster in Hud.Game.AliveMonsters)
                {
                    if (monster != null)
                        result.Add(monster);
                }
            }
            catch { }

            return result;
        }

        private IMonster PickTarget(int tick)
        {
            if (_trashMode) return _densityTarget;
            IEnumerable<IMonster> monsters = null;
            try { monsters = Hud.Game.AliveMonsters; } catch { }
            if (monsters == null)
                return null;

            var scanList = new List<IMonster>();
            try
            {
                foreach (var scanMonster in monsters)
                    if (scanMonster != null) scanList.Add(scanMonster);
            }
            catch { }

            if (scanList.Count <= 0)
                return null;

            RefreshTargetCoordinationState(tick, scanList);

            IMonster forced = GetManualJuggerLockTarget();
            if (IsAliveTarget(forced))
                return forced;

            if (BossAlive())
            {
                IMonster boss = RgAutoSnapSiphonAssist ? FindRiftGuardianTarget(monsters) : null;
                return IsAliveTarget(boss) ? boss : null;
            }

            // A confirmed remote Siphon primary is direct party-target evidence.
            // It outranks normal same-category health/distance/debuff scoring, while
            // retaining all eligibility, range, shielding, illusion, and Juggernaut gates.
            if (_enWell!=null) return _enWell;
            IMonster remotePrimary = GetConfirmedRemoteSiphonPrimaryTarget(tick);
            if (remotePrimary != null && (_spaceActive || SiphonPath(remotePrimary)))
                return remotePrimary;

            IMonster shieldingRare = GetShieldingRare(monsters);
            bool peelMode = IsAliveTarget(shieldingRare) && shieldingRare.CentralXyDistanceToMe <= PestiPick() && IsShieldingActive(shieldingRare);
            object peelPack = peelMode ? GetPackObject(shieldingRare) : null;
            if (peelMode)
                _returnToRareAcdId = shieldingRare.AcdId;

            

            IMonster returnRare = FindAliveMonsterByAcdId(_returnToRareAcdId);
            if (!peelMode && IsValidEligibleLeader(returnRare, tick) && !IsShieldingActive(returnRare))
                return returnRare;

            IMonster bestLeaderClose = null;
            IMonster bestLeaderAny = null;
            IMonster bestDebuffedLeaderClose = null;
            IMonster bestDebuffedLeaderAny = null;
            IMonster bestPeelMinion = null;
            IMonster bestMinionClose = null;
            IMonster bestTrashClose = null;
            IMonster bestNearestAny = null;
            IMonster bestOnScreenAny = null;

            float bestLeaderCloseScore = float.MaxValue;
            float bestLeaderAnyDist = float.MaxValue;
            float bestDebuffedLeaderCloseScore = float.MaxValue;
            float bestDebuffedLeaderAnyDist = float.MaxValue;
            float bestPeelMinionDist = float.MaxValue;
            float bestMinionCloseDist = float.MaxValue;
            float bestTrashCloseScore = float.MaxValue;
            float bestNearestAnyDist = float.MaxValue;
            float bestOnScreenAnyDist = float.MaxValue;
            bool anyLeader = false;
            bool anyElitePackMember = false;

            IMonster selectedLeader = null;
            try { selectedLeader = Hud.Game.SelectedMonster2; } catch { }
            if (IsValidEligibleLeader(selectedLeader, tick) && IsWithinPestilenceTargetRange(selectedLeader))
            {
                float selectedScore = GetElitePriorityScore(selectedLeader, SafeDistance(selectedLeader), SafeIsOnScreen(selectedLeader), scanList);
                bestLeaderClose = selectedLeader;
                bestLeaderCloseScore = selectedScore;
                bestLeaderAny = selectedLeader;
                bestLeaderAnyDist = selectedScore;
                if (PrioritizeDebuffedElites && HasAnySiphonDebuff(selectedLeader))
                {
                    bestDebuffedLeaderClose = selectedLeader;
                    bestDebuffedLeaderCloseScore = selectedScore;
                    bestDebuffedLeaderAny = selectedLeader;
                    bestDebuffedLeaderAnyDist = selectedScore;
                }
                anyLeader = true;
            }

            foreach (var monster in scanList)
            {
                if (!IsAliveForScan(monster))
                    continue;

                if (monster.Rarity == ActorRarity.Boss)
                    continue;

                float distance = SafeDistance(monster);
                bool onScreen = SafeIsOnScreen(monster);
                bool inPestRange = IsWithinPestilenceTargetRange(monster);

                if (!inPestRange && !IsBossLike(monster))
                    continue;

                // A temporarily invalid elite-pack member still blocks trash fallback.
                if (IsElitePackCandidate(monster))
                    anyElitePackMember = true;

                if (IsSkipped(monster, tick))
                {
                    if (IsLeader(monster) && !IsIllusionOrClone(monster))
                        anyLeader = true;
                    continue;
                }

                // Record live leaders before temporary invulnerable, Juggernaut, or shielding filters.
                if (IsLeader(monster))
                {
                    if (IsIllusionOrClone(monster))
                        continue;

                    if (!JuggerAllowed(monster)) continue;

                    anyLeader = true;

                    if (!onScreen || IsShieldingActive(monster) || IsInvulnerable(monster))
                        continue;

                    if (distance < bestNearestAnyDist)
                    {
                        bestNearestAnyDist = distance;
                        bestNearestAny = monster;
                    }

                    if (onScreen && distance < bestOnScreenAnyDist)
                    {
                        bestOnScreenAnyDist = distance;
                        bestOnScreenAny = monster;
                    }

                    float closeScore = GetElitePriorityScore(monster, distance, onScreen, scanList);
                    if (IsPestilenceReachOrOnScreen(distance, onScreen))
                    {
                        if (closeScore < bestLeaderCloseScore)
                        {
                            bestLeaderCloseScore = closeScore;
                            bestLeaderClose = monster;
                        }

                        if (PrioritizeDebuffedElites && HasAnySiphonDebuff(monster) && closeScore < bestDebuffedLeaderCloseScore)
                        {
                            bestDebuffedLeaderCloseScore = closeScore;
                            bestDebuffedLeaderClose = monster;
                        }
                    }

                    if (closeScore < bestLeaderAnyDist)
                    {
                        bestLeaderAnyDist = closeScore;
                        bestLeaderAny = monster;
                    }

                    if (PrioritizeDebuffedElites && HasAnySiphonDebuff(monster) && closeScore < bestDebuffedLeaderAnyDist)
                    {
                        bestDebuffedLeaderAnyDist = closeScore;
                        bestDebuffedLeaderAny = monster;
                    }

                    continue;
                }

                if (IsInvulnerable(monster) || IsIllusionOrClone(monster) || IsJuggernautPack(monster))
                    continue;

                if (onScreen && distance < bestOnScreenAnyDist)
                {
                    bestOnScreenAnyDist = distance;
                    bestOnScreenAny = monster;
                }

                if (IsEliteMinionLike(monster) && distance < bestNearestAnyDist)
                {
                    bestNearestAnyDist = distance;
                    bestNearestAny = monster;
                }

                if (IsEliteMinionLike(monster))
                {
                    if (peelMode && SamePack(monster, peelPack) && distance < bestPeelMinionDist)
                    {
                        bestPeelMinionDist = distance;
                        bestPeelMinion = monster;
                    }

                    if (IsPestilenceReachOrOnScreen(distance, onScreen))
                    {
                        bool recovery = IsMorluRecoveryState(monster);
                        bool currentRecovery = IsMorluRecoveryState(bestMinionClose);
                        if ((recovery && !currentRecovery) || (recovery == currentRecovery && distance < bestMinionCloseDist))
                        {
                            bestMinionCloseDist = distance;
                            bestMinionClose = monster;
                        }
                    }

                    continue;
                }

                if (IncludeTrashTargets && onScreen)
                {
                    float bonus = HitboxRangeBonus(monster);
                    if (distance <= PestiPick() + bonus)
                    {
                        float score = GetTrashPriorityScore(monster, distance);
                        if (score < bestTrashCloseScore)
                        {
                            bestTrashCloseScore = score;
                            bestTrashClose = monster;
                        }
                    }
                }
            }

            if (peelMode)
            {
                if (bestLeaderClose != null && !SameMonster(bestLeaderClose, shieldingRare))
                    return bestLeaderClose;

                if (bestPeelMinion != null) return bestPeelMinion;
                if (bestMinionClose != null) return bestMinionClose;
                if (bestTrashClose != null) return bestTrashClose;
                return null;
            }

            if (bestLeaderClose != null)
            {
                IMonster preferredClose = ChoosePositionFirstLeader(bestLeaderClose, bestLeaderCloseScore, bestDebuffedLeaderClose, bestDebuffedLeaderCloseScore);
                IMonster locked = FindAliveMonsterByAcdId(_lockedTargetAcdId);
                if (IsValidEligibleLeader(locked, tick) && IsWithinPestilenceTargetRange(locked))
                {
                    float lockedScore = GetElitePriorityScore(locked, SafeDistance(locked), SafeIsOnScreen(locked), scanList);
                    float preferredScore = preferredClose == bestDebuffedLeaderClose ? bestDebuffedLeaderCloseScore : bestLeaderCloseScore;
                    return lockedScore - preferredScore > EliteSwitchForceMargin ? preferredClose : locked;
                }

                return preferredClose;
            }

            if (bestLeaderAny != null && IsWithinPestilenceTargetRange(bestLeaderAny))
            {
                IMonster preferredAny = ChoosePositionFirstLeader(bestLeaderAny, bestLeaderAnyDist, bestDebuffedLeaderAny, bestDebuffedLeaderAnyDist);
                IMonster locked = FindAliveMonsterByAcdId(_lockedTargetAcdId);

                if (IsValidEligibleLeader(locked, tick) && IsWithinPestilenceTargetRange(locked))
                {
                    float lockedScore = GetElitePriorityScore(locked, SafeDistance(locked), SafeIsOnScreen(locked), scanList);
                    float preferredScore = preferredAny == bestDebuffedLeaderAny ? bestDebuffedLeaderAnyDist : bestLeaderAnyDist;
                    return lockedScore - preferredScore > EliteSwitchForceMargin ? preferredAny : locked;
                }

                return IsWithinPestilenceTargetRange(preferredAny) ? preferredAny : null;
            }

            if (anyLeader && !_spaceActive)
                return null;

            if (bestMinionClose != null) return bestMinionClose;

            // Elite-pack members outrank all trash until the pack is resolved.
            if (anyElitePackMember && (!_spaceActive || IsWithinPestilenceTargetRange(bestNearestAny)))
                return bestNearestAny;

            IMonster shockTower = PickShockTower(monsters, tick);
            if (shockTower != null) return shockTower;

            if (IncludeTrashTargets)
            {
                // Progression overrides proximity only when the configured gap is meaningful.
                IMonster priorityTrash = PickProgressionGapTrash(monsters, bestTrashClose, tick);
                if (priorityTrash != null)
                    return priorityTrash;

                if (bestTrashClose != null) return bestTrashClose;
                if (bestOnScreenAny != null) return bestOnScreenAny;
            }

            return bestNearestAny;
        }

        private void RefreshTargetCoordinationState(int tick, List<IMonster> monsters)
        {
            _siphonAffectedTargetCount = 0;
            if (monsters != null)
            {
                for (int i = 0; i < monsters.Count; i++)
                {
                    IMonster monster = monsters[i];
                    if (IsAliveTarget(monster) && IsWithinPestilenceTargetRange(monster) && GetSiphonDebuffTier(monster) > 0)
                        _siphonAffectedTargetCount++;
                }
            }

            RefreshRemotePrimary(tick,monsters);
        }

        private int _remoteSampleTick=-1;
        private void RefreshRemotePrimary(int tick,List<IMonster> monsters)
        {
            if (!RemoteNecromancerTargetAssist || monsters == null || Hud.Game.NumberOfPlayersInGame<=1)
            {
                ClearRemoteSiphonTarget();
                return;
            }

            if (_remoteSampleTick==tick) return;
            _remoteSampleTick=tick;
            bool peerPresent=false;
            IMonster best = null;
            float bestScore = float.MaxValue;
            try
            {
                foreach (IPlayer player in Hud.Game.Players)
                {
                    if (player==null || player.IsMe || !player.IsInGame || player.IsDead || player.IsInTown ||
                        player.WorldId!=Hud.Game.Me.WorldId || player.HeroClassDefinition==null ||
                        player.HeroClassDefinition.HeroClass!=HeroClass.Necromancer) continue;
                    peerPresent=true;
                    if (!IsRemoteSiphonNecromancer(player)) continue;

                    uint identity = ReadIdentityAttribute(player, Hud.Sno.Attributes.Last_ACD_Attacked);
                    IMonster candidate = FindMonsterByIdentity(monsters, identity);
                    if (!IsValidEligibleLeader(candidate, tick) || !IsWithinPestilenceTargetRange(candidate) || !HasAnySiphonDebuff(candidate))
                        continue;

                    float score = GetRemoteTargetPreferenceScore(candidate, monsters);
                    var pick=Hud.Sno.SnoPowers.FuneraryPick;
                    try { if (pick!=null && player.Powers.BuffIsActive(pick.Sno)) score-=5f; } catch { }
                    if (score < bestScore)
                    {
                        best = candidate;
                        bestScore = score;
                    }
                }
            }
            catch { }

            if (!peerPresent) { ClearRemoteSiphonTarget(); _remoteSampleTick=tick; return; }
            uint bestAcd = GetMonsterAcdId(best);
            if (bestAcd != 0)
            {
                if (_remoteSiphonCandidateAcdId == bestAcd)
                    _remoteSiphonCandidateSamples = Math.Min(99, _remoteSiphonCandidateSamples + 1);
                else
                {
                    _remoteSiphonCandidateAcdId = bestAcd;
                    _remoteSiphonCandidateSamples = 1;
                }

                if (_remoteSiphonCandidateSamples >= RemoteSiphonTargetConfirmSamples)
                {
                    _remoteSiphonTargetAcdId = bestAcd;
                    _remoteSiphonTargetUntilTick = tick + RemoteSiphonTargetLingerTicks;
                }
            }
            else
            {
                _remoteSiphonCandidateAcdId = 0;
                _remoteSiphonCandidateSamples = 0;
            }

            if (_remoteSiphonTargetAcdId != 0)
            {
                IMonster latched = FindAliveMonsterByAcdId(_remoteSiphonTargetAcdId);
                if (tick > _remoteSiphonTargetUntilTick || !IsValidEligibleLeader(latched, tick) || !IsWithinPestilenceTargetRange(latched))
                {
                    _remoteSiphonTargetAcdId = 0;
                    _remoteSiphonTargetUntilTick = 0;
                }
            }
        }

        private bool IsRemoteSiphonNecromancer(IPlayer player)
        {
            try
            {
                if (player == null || player.IsMe || !player.IsInGame || player.HeroClassDefinition == null
                    || player.HeroClassDefinition.HeroClass != HeroClass.Necromancer || player.Powers == null)
                    return false;

                if (player.Powers.GetUsedSkill(Hud.Sno.SnoPowers.Necromancer_SiphonBlood) == null)
                    return false;

                string animation = player.Animation.ToString();
                return player.AnimationState == AcdAnimationState.Channeling
                    && !string.IsNullOrEmpty(animation)
                    && animation.IndexOf("bloodsiphon", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private uint ReadIdentityAttribute(IActor actor, IAttribute attribute)
        {
            if (actor == null || attribute == null)
                return 0u;

            for (int i = 0; i < IdentityAttributeModifiers.Length; i++)
            {
                try
                {
                    uint value = actor.GetAttributeValueAsUInt(attribute, IdentityAttributeModifiers[i], 0u);
                    if (value != 0u && value != uint.MaxValue)
                        return value;
                }
                catch { }
            }

            return 0u;
        }

        private IMonster FindMonsterByIdentity(List<IMonster> monsters, uint identity)
        {
            if (identity == 0u || monsters == null)
                return null;

            for (int i = 0; i < monsters.Count; i++)
            {
                IMonster monster = monsters[i];
                if (monster == null)
                    continue;

                try
                {
                    if (monster.AcdId == identity || monster.AnnId == identity)
                        return monster;
                }
                catch { }
            }

            return null;
        }

        private float GetRemoteTargetPreferenceScore(IMonster monster, List<IMonster> monsters)
        {
            float score = (float)Math.Max(0.0d, Math.Min(1.0d, SafeHitPoints(monster))) * 20.0f;
            score -= Math.Min(6.0f, CountNearbyElitePriority(monster, monsters) * 1.25f);
            if (GetSiphonDebuffTier(monster) >= 2 && _siphonAffectedTargetCount >= 2)
                score -= 3.0f;
            return score;
        }

        private IMonster GetConfirmedRemoteSiphonPrimaryTarget(int tick)
        {
            if (!RemoteNecromancerTargetAssist || _remoteSiphonTargetAcdId == 0
                || tick <= 0 || tick > _remoteSiphonTargetUntilTick)
            {
                return null;
            }

            IMonster target = FindAliveMonsterByAcdId(_remoteSiphonTargetAcdId);
            if (!IsValidEligibleLeader(target, tick) || !IsWithinPestilenceTargetRange(target)
                || !HasAnySiphonDebuff(target))
            {
                return null;
            }

            return target;
        }

        private void ClearRemoteSiphonTarget()
        {
            _remoteSampleTick=-1;
            _remoteSiphonCandidateAcdId = 0;
            _remoteSiphonCandidateSamples = 0;
            _remoteSiphonTargetAcdId = 0;
            _remoteSiphonTargetUntilTick = 0;
        }

        private bool IsTargetEligibleForLock(IMonster monster, int tick)
        {
            if (!IsAliveTarget(monster) || IsSkipped(monster, tick))
                return false;

            if (IsBossLike(monster))
                return true;

            if (IsJuggernautPack(monster))
                return JuggerAllowed(monster);

            if (IsShieldingActive(monster) || IsInvulnerable(monster) || IsIllusionOrClone(monster))
                return false;

            if (IsLeader(monster) || IsEliteMinionLike(monster))
                return true;

            return IncludeTrashTargets && SafeDistance(monster) <= PestiPick() + HitboxRangeBonus(monster);
        }

        private void LockTarget(IMonster monster, int tick)
        {
            if (monster == null)
                return;

            uint acd = 0;
            try { acd = monster.AcdId; } catch { }

            // Persist only active-engagement leader hovers or explicit manual Juggernaut locks.
            bool verifiedHover = acd != 0 && IsActuallySelectedTarget(acd);
            bool explicitManualLock = acd != 0 && acd == _manualJuggerLockAcdId;
            bool confirmsRequestedFocus = verifiedHover && _lanceWasDown
                && (_engagementFocusAcdId == 0 || acd == _engagementFocusAcdId || acd == _snapPhaseAcdId || acd == _forcedSnapAcdId);
            if (IsLeader(monster) && (!IsJuggernautPack(monster) || explicitManualLock) && (confirmsRequestedFocus || explicitManualLock))
            {
                _lockedTargetAcdId = acd;
                _lockedTargetKeepUntilTick = Math.Max(_lockedTargetKeepUntilTick, tick + LockedTargetKeepTicks);
                RememberEngagementFocus(monster, tick);
            }
            else if (tick >= _lockedTargetKeepUntilTick)
            {
                _lockedTargetAcdId = 0;
                _lockedTargetKeepUntilTick = 0;
            }

            if (_snapPhaseAcdId != acd)
            {
                _snapPhaseAcdId = acd;
                _snapPhase = 0;
            }
        }

        private IMonster FindAliveMonsterByAcdId(uint acdId)
        {
            if (acdId == 0)
                return null;

            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (monster != null && monster.AcdId == acdId && monster.IsAlive)
                        return monster;
                }
            }
            catch { }

            return null;
        }

        private void ClearDeadTargetState(int tick)
        {
            if (_lockedTargetAcdId != 0 && FindAliveMonsterByAcdId(_lockedTargetAcdId) == null)
            {
                ArmDeadTargetHandoff(tick);
                _lockedTargetAcdId = 0;
                _lockedTargetKeepUntilTick = 0;
            }

            if (_manualJuggerLockAcdId != 0 && GetManualJuggerLockTarget() == null)
            {
                ArmDeadTargetHandoff(tick);
                ClearManualJuggerLock();
            }

            if (_engagementFocusAcdId != 0 && FindAliveMonsterByAcdId(_engagementFocusAcdId) == null)
            {
                ArmDeadTargetHandoff(tick);
                ClearEngagementFocus();
            }

            if (_returnToRareAcdId != 0 && FindAliveMonsterByAcdId(_returnToRareAcdId) == null)
                _returnToRareAcdId = 0;

            if (_pendingPulseHoverAcdId != 0 && FindAliveMonsterByAcdId(_pendingPulseHoverAcdId) == null)
                ClearPendingPulseHover();

            if (_verifiedHoverAcdId != 0 && FindAliveMonsterByAcdId(_verifiedHoverAcdId) == null)
                ClearVerifiedHoverPoint();

            if (_snapPhaseAcdId != 0 && FindAliveMonsterByAcdId(_snapPhaseAcdId) == null)
            {
                ArmDeadTargetHandoff(tick);
                _snapPhaseAcdId = 0;
                _snapPhase = 0;
            }

            if (_stableLockAcdId != 0 && FindAliveMonsterByAcdId(_stableLockAcdId) == null)
            {
                _stableLockAcdId = 0;
                _stableLockUntilTick = 0;
            }

            if (_softLockAcdId != 0 && FindAliveMonsterByAcdId(_softLockAcdId) == null)
            {
                _softLockAcdId = 0;
                _softLockUntilTick = 0;
            }

            if (_cachedHoverAcdId != 0 && FindAliveMonsterByAcdId(_cachedHoverAcdId) == null)
            {
                ClearCachedHoverPoint();
            }

            if (_lastHoverAcdId != 0 && FindAliveMonsterByAcdId(_lastHoverAcdId) == null)
            {
                _lastHoverAcdId = 0;
                _lastHoverTick = 0;
            }

            if (_postTeleportReacquireAcdId != 0 && FindAliveMonsterByAcdId(_postTeleportReacquireAcdId) == null)
                ClearPostTeleportReacquire();

            if (_circleReengageAcdId != 0 && FindAliveMonsterByAcdId(_circleReengageAcdId) == null)
                ClearCircleReengageSnapshot();

            if (_reacquireAcdId != 0 && FindAliveMonsterByAcdId(_reacquireAcdId) == null)
            {
                _reacquireAcdId = 0;
                _reacquireUntilTick = 0;
            }

            if (_alternateScanAcdId != 0 && FindAliveMonsterByAcdId(_alternateScanAcdId) == null)
            {
                _alternateScanAcdId = 0;
                _alternateScanUntilTick = 0;
            }
        }

        private void CaptureFreshManualEngagementFocus(int tick)
        {
            try
            {
                IMonster selected = Hud.Game.SelectedMonster2;
                if (IsValidEligibleLeader(selected, tick) && IsWithinPestilenceTargetRange(selected))
                    RememberEngagementFocus(selected, tick);
            }
            catch { }
        }

        private void RememberEngagementFocus(IMonster monster, int tick)
        {
            if (!IsValidEligibleLeader(monster, tick) || !IsWithinPestilenceTargetRange(monster))
                return;

            uint acd = GetMonsterAcdId(monster);
            if (acd == 0)
                return;

            if (_engagementFocusAcdId != acd)
            {
                _engagementFocusAcdId = acd;
                _engagementFocusStartTick = tick;
            }

            _engagementFocusUntilTick = tick + EngagementFocusLingerTicks;
        }

        private IMonster GetEngagementFocusTarget(int tick)
        {
            if (_engagementFocusAcdId == 0 || tick <= 0 || tick > _engagementFocusUntilTick)
            {
                ClearEngagementFocus();
                return null;
            }

            IMonster target = FindAliveMonsterByAcdId(_engagementFocusAcdId);
            if (!IsValidEligibleLeader(target, tick) || !IsWithinPestilenceTargetRange(target))
            {
                ClearEngagementFocus();
                return null;
            }

            return target;
        }

        private float GetEngagementFocusBonus(IMonster monster, int tick)
        {
            if (_engagementFocusAcdId == 0 || tick <= 0 || tick > _engagementFocusUntilTick)
                return 0f;

            if (GetMonsterAcdId(monster) != _engagementFocusAcdId)
                return 0f;

            int age = Math.Max(0, tick - _engagementFocusStartTick);
            float duration = Math.Min(1f, age / (float)Math.Max(1, EngagementFocusDurationRampTicks));
            return EngagementFocusBaseBonus + duration * EngagementFocusDurationBonusMax;
        }

        private void ClearEngagementFocus()
        {
            _engagementFocusAcdId = 0;
            _engagementFocusStartTick = 0;
            _engagementFocusUntilTick = 0;
        }

        private void ArmDeadTargetHandoff(int tick)
        {
            if (!(_lanceWasDown || _cursorOwned))
                return;

            CaptureCursorRestoreAnchorForTargetLoss(tick);
            _deadTargetHandoffUntilTick = Math.Max(_deadTargetHandoffUntilTick, tick + DeadTargetHandoffTicks);
        }

        private void CaptureCursorRestoreAnchorForTargetLoss(int tick)
        {
            if (_forceCursorRestoreOnRelease || !RestoreCursorOnReleaseOrMove
                || !_cursorOwned || !_cursorWasMovedByPlugin)
                return;

            try
            {
                float x = Hud.Window.CursorX;
                float y = Hud.Window.CursorY;
                if (IsCursorRestorePoint(x, y))
                {
                    _savedCursorX = x;
                    _savedCursorY = y;
                    _haveSavedCursor = true;
                }
            }
            catch { }

            _forceCursorRestoreOnRelease = true;
            _cursorRestoreSegmentLongHoldEligible = false;
            _engageStartTick = tick;
        }

        private int SafeGameTick()
        {
            try { return Hud != null && Hud.Game != null ? Hud.Game.CurrentGameTick : 0; }
            catch { return 0; }
        }

        private bool BossAlive()
        {
            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (monster != null && monster.IsAlive && IsBossLike(monster))
                        return true;
                }
            }
            catch { }

            return false;
        }

        private bool AnyEliteOrMinionCandidateExists()
        {
            return AnyElitePackCandidateExists();
        }

        private bool AnyValidLeaderCandidateExists()
        {
            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (!IsAliveForScan(monster) || !IsLeader(monster) || IsIllusionOrClone(monster) || IsInvulnerable(monster))
                        continue;
                    if (IsJuggernautPack(monster) && GetMonsterAcdId(monster) != _manualJuggerLockAcdId)
                        continue;
                    if (IsWithinPestilenceTargetRange(monster))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private int CountLiveLeaderCandidates()
        {
            int count = 0;
            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (!IsAliveForScan(monster) || !IsLeader(monster) || IsIllusionOrClone(monster))
                        continue;
                    if (IsWithinPestilenceTargetRange(monster))
                        count++;
                }
            }
            catch { }
            return count;
        }

        private bool AnyElitePackCandidateExists()
        {
            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (!IsAliveForScan(monster))
                        continue;

                    if (monster.Rarity == ActorRarity.Boss || IsIllusionOrClone(monster))
                        continue;

                    if (!IsElitePackCandidate(monster))
                        continue;

                    if (IsLeader(monster) && IsJuggernautPack(monster))
                        continue;

                    if (IsWithinPestilenceTargetRange(monster))
                        return true;
                }
            }
            catch { }

            return false;
        }

        private IMonster FindNearestOnScreenPreferred(IEnumerable<IMonster> monsters)
        {
            if (monsters == null) return null;

            IMonster bestLeader = null;
            float bestLeaderDist = float.MaxValue;
            IMonster bestMinion = null;
            float bestMinionDist = float.MaxValue;

            try
            {
                foreach (var monster in monsters)
                {
                    if (!IsAliveForScan(monster) || !SafeIsOnScreen(monster)) continue;
                    if (monster.Rarity == ActorRarity.Boss) continue;
                    if (IsInvulnerable(monster) || IsJuggernautPack(monster) || IsIllusionOrClone(monster)) continue;
                    if (!IsWithinPestilenceTargetRange(monster)) continue;

                    float d = SafeDistance(monster);
                    if (IsLeader(monster))
                    {
                        if (d < bestLeaderDist) { bestLeaderDist = d; bestLeader = monster; }
                    }
                    else if (IsEliteMinionLike(monster))
                    {
                        if (d < bestMinionDist) { bestMinionDist = d; bestMinion = monster; }
                    }
                }
            }
            catch { }

            return bestLeader ?? bestMinion;
        }

        private IMonster GetShieldingRare(IEnumerable<IMonster> monsters)
        {
            IMonster best = null;
            float bestDist = float.MaxValue;

            try
            {
                foreach (var monster in monsters)
                {
                    if (!IsAliveForScan(monster) || !IsLeader(monster) || monster.Rarity != ActorRarity.Rare)
                        continue;

                    if (IsIllusionOrClone(monster) || IsJuggernautPack(monster) || IsInvulnerable(monster) || !IsShieldingActive(monster))
                        continue;

                    float d = SafeDistance(monster);
                    if (d <= PestiPick() && d < bestDist)
                    {
                        bestDist = d;
                        best = monster;
                    }
                }
            }
            catch { }

            return best;
        }

        private double GetMonsterRiftProgression(IMonster monster)
        {
            try { return monster != null && monster.SnoMonster != null ? monster.SnoMonster.RiftProgression : 0d; }
            catch { return 0d; }
        }

        private bool IsPriorityTrashRangeCandidate(IMonster monster)
        {
            if (!IsAliveTarget(monster) || IsLeader(monster) || IsEliteMinionLike(monster))
                return false;

            if (IsInvulnerable(monster) || IsIllusionOrClone(monster) || IsJuggernautPack(monster) || IsShockTowerThreat(monster))
                return false;

            return SafeDistance(monster) <= Math.Min(PestiPick(), PriorityTrashMaxDistanceYards)
                && GetMonsterRiftProgression(monster) >= PriorityTrashMinRiftProgression;
        }

        private IMonster PickProgressionGapTrash(IEnumerable<IMonster> monsters, IMonster closeFallback, int tick)
        {
            if (monsters == null)
                return null;

            double fallbackProgression = GetMonsterRiftProgression(closeFallback);
            IMonster best = null;
            double bestProgression = double.NegativeInfinity;
            float bestRadius = -1f;
            float bestDistance = float.MaxValue;

            try
            {
                foreach (var monster in monsters)
                {
                    if (IsSkipped(monster, tick) || !IsPriorityTrashRangeCandidate(monster))
                        continue;

                    float distance = SafeDistance(monster);
                    double progression = GetMonsterRiftProgression(monster);

                    float radius = 0f;
                    try { radius = monster.RadiusBottom; } catch { }

                    bool better =
                        progression > bestProgression + 0.02d
                        || (Math.Abs(progression - bestProgression) <= 0.02d && radius > bestRadius + 0.20f)
                        || (Math.Abs(progression - bestProgression) <= 0.02d && Math.Abs(radius - bestRadius) <= 0.20f && distance < bestDistance);

                    if (better)
                    {
                        best = monster;
                        bestProgression = progression;
                        bestRadius = radius;
                        bestDistance = distance;
                    }
                }
            }
            catch { }

            if (best == null)
                return null;

            return bestProgression - fallbackProgression >= PriorityTrashMinProgressionGap ? best : null;
        }

        private IMonster PickShockTower(IEnumerable<IMonster> monsters, int tick)
        {
            IMonster best = null;
            float bestScore = float.MaxValue;

            try
            {
                foreach (var monster in monsters)
                {
                    if (IsSkipped(monster, tick)
                        || !IsAliveTarget(monster)
                        || IsLeader(monster)
                        || IsEliteMinionLike(monster)
                        || IsInvulnerable(monster))
                    {
                        continue;
                    }

                    if (!IsShockTowerThreat(monster))
                        continue;

                    float distance = SafeDistance(monster);
                    if (distance > PestiPick() + HitboxRangeBonus(monster))
                        continue;

                    float score = GetTrashCloseBucketScore(distance) - 4.0f;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = monster;
                    }
                }
            }
            catch { }

            return best;
        }

        #endregion

        private void UpdatePlayerMotionState(int tick)
        {
            try
            {
                var me = Hud.Game.Me;
                if (me == null || me.FloorCoordinate == null)
                    return;

                float x = me.FloorCoordinate.X;
                float y = me.FloorCoordinate.Y;

                if (_haveLastMePos)
                {
                    float dx = x - _lastMeX;
                    float dy = y - _lastMeY;
                    float movedSq = dx * dx + dy * dy;
                if (movedSq>=PlayerMoveIntentThresholdSq) _lastMotionTick=tick;
                    if (movedSq >= TeleportThresholdSq)
                    {
                        ArmPostTeleportReacquire(tick);
                    }
                    else if (movedSq >= PlayerMoveIntentThresholdSq && (_cursorOwned || _lanceWasDown))
                    {
                        _movementDisengageUntilTick = Math.Max(_movementDisengageUntilTick, tick + MovementDisengageTicks);
                    }
                }

                _lastMeX = x;
                _lastMeY = y;
                _haveLastMePos = true;
            }
            catch { }

            if (!_spaceActive && !DirectionalTurn(tick)) DetectUserCursorOverride(tick);
        }

        private void ArmPostTeleportReacquire(int tick)
        {
            ArmPostTeleportReacquireTarget(GetBestPostTeleportReacquireAcd(), tick);
        }

        private void ArmPostTeleportReacquireTarget(uint acd, int tick)
        {
            _lanceAimAcd = 0;
            _teleportDetectedTick = tick;
            if (acd == 0)
            {
                ClearPostTeleportReacquire();
                return;
            }

            _postTeleportReacquireAcdId = acd;
            _postTeleportReacquireUntilTick = tick + PostTeleportSelectionInvalidateTicks;
            _postTeleportReacquireMoveTick = 0;
            _reacquireAcdId = acd;
            _reacquireUntilTick = Math.Max(_reacquireUntilTick, tick + PostTeleportForceSnapTicks);
            _lastMouseMoveTick = 0;
            _snapPhaseAcdId = acd;
            _snapPhase = 0;
            _alternateScanAcdId = 0;
            _alternateScanUntilTick = 0;
            _badHoverAcdId = 0;
            _badHoverCount = 0;
            _badHoverLastTick = 0;
            ResetRecentProbePoints();
        }

        private uint GetBestPostTeleportReacquireAcd()
        {
            uint acd = FirstAliveTargetAcd(_manualJuggerLockAcdId);
            if (acd != 0) return acd;
            acd = FirstAliveTargetAcd(_lockedTargetAcdId);
            if (acd != 0) return acd;
            acd = FirstAliveTargetAcd(_reacquireAcdId);
            if (acd != 0) return acd;
            acd = FirstAliveTargetAcd(_verifiedHoverAcdId);
            if (acd != 0) return acd;
            acd = FirstAliveTargetAcd(_stableLockAcdId);
            if (acd != 0) return acd;
            acd = FirstAliveTargetAcd(_cachedHoverAcdId);
            if (acd != 0) return acd;
            acd = FirstAliveTargetAcd(_snapPhaseAcdId);
            if (acd != 0) return acd;
            return FirstAliveTargetAcd(_engagementFocusAcdId);
        }

        private uint FirstAliveTargetAcd(uint acd)
        {
            return acd != 0 && FindAliveMonsterByAcdId(acd) != null ? acd : 0;
        }

        private bool IsPostTeleportSelectionStale(uint acd, int tick)
        {
            if (acd == 0 || _postTeleportReacquireAcdId != acd)
                return false;

            if (tick > _postTeleportReacquireUntilTick || FindAliveMonsterByAcdId(acd) == null)
            {
                ClearPostTeleportReacquire();
                return false;
            }

            if (_postTeleportReacquireMoveTick <= 0)
                return true;

            // Space probes must not re-arm the landing delay on every offset.
            int lastAutosnapMoveTick = _spaceActive ? _postTeleportReacquireMoveTick
                : Math.Max(_postTeleportReacquireMoveTick, _lastMouseMoveTick);
            return lastAutosnapMoveTick > 0
                && tick - lastAutosnapMoveTick <= PostTeleportSelectionSettleTicks;
        }

        private bool TryMovePostTeleportReacquire(IMonster target, float x, float y, uint acd, int tick)
        {
            if (!IsPostTeleportSelectionStale(acd, tick) || _postTeleportReacquireMoveTick > 0)
                return false;

            float pointX = x;
            float pointY = y;

            if (_verifiedHoverAcdId == acd
                && TryProjectVerifiedHoverPoint(target, x, y, out pointX, out pointY))
            {
                // Reuse the same normalized body point after world/camera movement.
            }
            else if (_cachedHoverAcdId == acd)
            {
                ProbeGeometry geometry;
                float dx, dy;
                if (TryBuildProbeGeometry(target, x, y, out geometry)
                    && TryGetCachedHoverOffset(acd, geometry, tick, out dx, out dy))
                {
                    pointX = x + dx;
                    pointY = y + dy;
                }
                else
                {
                    pointX = x + _cachedHoverDx;
                    pointY = y + _cachedHoverDy;
                }
            }
            else if (_stableLockAcdId == acd)
            {
                pointX = x + _stableLockDx;
                pointY = y + _stableLockDy;
            }
            else
            {
                if (!TryGetNativeCorePoint(target, out pointX, out pointY))
                {
                    pointX = x;
                    pointY = y;
                }
            }

            if (_spaceActive && (!IsAutoSnapHoverPoint(pointX,pointY) ||
                IsInsideSiphonClickDangerUi((int)Math.Round(pointX),(int)Math.Round(pointY))))
            {
                pointX=x; pointY=y;
            }
            if (!IsAutoSnapHoverPoint(pointX,pointY) || (_spaceActive &&
                IsInsideSiphonClickDangerUi((int)Math.Round(pointX),(int)Math.Round(pointY)))) return false;

            if ((_spaceActive || !IsCursorAtPoint(pointX, pointY, CursorNoOpTolerancePxSq))
                && !SafeMouseMove(pointX, pointY, tick, acd))
                return false;

            _postTeleportReacquireMoveTick = tick;
            _lastMouseMoveTick = tick;
            return true;
        }

        private void CompletePostTeleportReacquire(uint acd)
        {
            if (_postTeleportReacquireAcdId == acd)
                ClearPostTeleportReacquire();
        }

        private void ClearPostTeleportReacquire()
        {
            _postTeleportReacquireAcdId = 0;
            _postTeleportReacquireUntilTick = 0;
            _postTeleportReacquireMoveTick = 0;
        }

        // Sample user displacement only between consecutive cursor reports without a plugin warp.
        private int _gestureTick, _gestureStart, _gestureSteps, _gestureQuiet, _lastMotionTick;
        private float _gestureX, _gestureY, _gestureDx, _gestureDy;
        private uint _gestureOrigin;
        private bool _gestureSpent;

        private void ResetGesture()
        {
            _gestureStart=_gestureTick=_gestureSteps=_gestureQuiet=0;
            _gestureOrigin=0; _gestureSpent=false;
            _gestureDx=_gestureDy=0;
        }

        private static bool AlignedMotion(float dx,float dy,float ex,float ey)
        {
            double dot=dx*ex+dy*ey;
            return dot>0 && dot*dot>=0.67*(dx*dx+dy*dy)*(ex*ex+ey*ey);
        }

        private static double DirectionScore(float dx,float dy,float ex,float ey,float width)
        {
            double a=dx*dx+dy*dy, b=ex*ex+ey*ey, dot=dx*ex+dy*ey;
            if (b<256 || dot<=0 || dot*dot<0.67*a*b) return -1;
            return dot/Math.Sqrt(a*b)-0.12*Math.Sqrt(b)/Math.Max(1f,width);
        }

        private bool DirectionalTurn(int tick)
        {
            if (!DirectionalEliteSwitch || !JuggerHotkeyEnabled || !AutoSnapEnabled || _trashMode ||
                !_lanceWasDown || _juggerHotkeyWasDown || _travelActive || _movementEscapeLatched ||
                IsPlayerRunning() || (tick>=_lastMotionTick && tick-_lastMotionTick<=MovementDisengageTicks) ||
                _rushInFlight || _landingUntil!=0 || _circleTeleportStage!=CircleTeleportStage.Idle ||
                IsCursorOverClickDangerUi() || (_bloodRushKeyKnown && IsActionPhysicallyDown(_bloodRushKey)) || _openingOwned)
            { ResetGesture(); return false; }
            if (tick==_gestureTick) return false;
            float x=Hud.Window.CursorX,y=Hud.Window.CursorY;
            bool reset=_gestureTick==0 || tick<_gestureTick || tick-_gestureTick>6 ||
                _lastPluginCursorMoveTick>=_gestureTick || !PointerMatchesSample();
            float dx=x-_gestureX,dy=y-_gestureY;
            _gestureX=x; _gestureY=y; _gestureTick=tick;
            if (reset || dx*dx+dy*dy<9)
            {
                if (_gestureQuiet==0) _gestureQuiet=tick;
                if (tick-_gestureQuiet>=6) _gestureSpent=false;
                if (reset || tick-_gestureStart>9) _gestureSteps=0;
                return false;
            }
            _gestureQuiet=0;
            if (_gestureSpent) return false;
            if (_gestureSteps==0 || tick-_gestureStart>9 ||
                !AlignedMotion(dx,dy,_gestureDx,_gestureDy))
            {
                _gestureStart=tick; _gestureSteps=1; _gestureDx=dx; _gestureDy=dy;
                _gestureOrigin=_manualJuggerLockAcdId!=0?_manualJuggerLockAcdId:
                    _channelTarget!=0?_channelTarget:_lockedTargetAcdId!=0?_lockedTargetAcdId:_lanceAimAcd;
                return false;
            }
            _gestureDx+=dx; _gestureDy+=dy;
            float trigger=Math.Max(45f,Hud.Window.Size.Height/18f);
            if (_gestureDx*_gestureDx+_gestureDy*_gestureDy<trigger*trigger) return false;
            _gestureSpent=true;
            var origin=FindAliveMonsterByAcdId(_gestureOrigin);
            float ox,oy;
            if (!IsLeader(origin) || IsBossLike(origin) || BossAlive() || !TryGetMonsterScreen(origin,out ox,out oy)) return false;
            IMonster best=null;
            double top=-1, next=-1;
            foreach (var mob in Hud.Game.AliveMonsters)
            {
                float mx,my;
                if (mob==null || mob.AcdId==_gestureOrigin || !IsManualEliteCycleCandidate(mob,tick) ||
                    IsJuggernautPack(mob) || !TryGetMonsterScreen(mob,out mx,out my) ||
                    !IsAutoSnapHoverPoint(mx,my) || IsInsideSiphonClickDangerUi((int)mx,(int)my)) continue;
                double score=DirectionScore(_gestureDx,_gestureDy,mx-ox,my-oy,Hud.Window.Size.Width);
                if (score<0 || !SiphonPath(mob)) continue;
                if (score>top) { next=top; top=score; best=mob; } else next=Math.Max(next,score);
            }
            if (best==null || top-next<0.04) return false;
            _cycleIds.Clear();
            _manualCursorOverrideUntilTick=_movementDisengageUntilTick=0;
            _channelCursorX=x; _channelCursorY=y;
            _lastPluginCursorMoveTick=0;
            SelectExplicit(best,tick);
            SuppressCursorRestoreForEngagement();
            return true;
        }

        private void DetectUserCursorOverride(int tick)
        {
            try
            {
                bool channel = _channelTarget != 0;
                if (!channel)
                {
                    if (_lastPluginCursorMoveTick <= 0) return;
                    int age = tick - _lastPluginCursorMoveTick;
                    if (age < UserCursorOverrideMinTicks || age > UserCursorOverrideMaxTicks) return;
                }
                float dx = Hud.Window.CursorX - (channel ? _channelCursorX : _lastPluginCursorX);
                float dy = Hud.Window.CursorY - (channel ? _channelCursorY : _lastPluginCursorY);
                if (dx * dx + dy * dy < UserCursorOverrideThresholdSq)
                    return;

                int pauseTicks = HasActiveVerifiedLeaderHover(tick)
                    ? LockedHoverManualOverridePauseTicks
                    : ManualCursorOverridePauseTicks;
                // Keep steering priority while moving. Shorten only the idle tail before manual recovery.
                if (_lanceWasDown && !_spaceActive && !_travelActive && AutoSiphonEnabled &&
                    !IsBuffActive(_snoLandOfTheDead) && !CorpsesAvailable(tick))
                    pauseTicks=Math.Min(pauseTicks,LockedHoverManualOverridePauseTicks);
                _manualCursorOverrideUntilTick = Math.Max(_manualCursorOverrideUntilTick, tick + pauseTicks);
                _movementDisengageUntilTick = Math.Max(_movementDisengageUntilTick, tick + MovementDisengageAfterCursorOverrideTicks);
                ClearCircleReengageSnapshot();
                SuppressCursorRestoreForEngagement();
            }
            catch { }
        }

        private bool HasActiveVerifiedLeaderHover(int tick)
        {
            uint acd = 0;
            if (_verifiedHoverAcdId != 0 && tick <= _verifiedHoverUntilTick)
                acd = _verifiedHoverAcdId;
            else if (_stableLockAcdId != 0 && tick <= _stableLockUntilTick)
                acd = _stableLockAcdId;

            IMonster target = FindAliveMonsterByAcdId(acd);
            return IsAliveTarget(target) && (IsLeader(target) || IsBossLike(target));
        }

        private bool IsManualCursorOverrideActive(int tick)
        {
            return _manualCursorOverrideUntilTick > 0 && tick <= _manualCursorOverrideUntilTick;
        }


        private bool IsOpportunisticHoverPriorityAllowed(IMonster monster, int tick)
        {
            if (!IsTargetEligibleForLock(monster, tick))
                return false;

            if (IsBossLike(monster) || IsLeader(monster))
            {
                RememberRecentLeaderPriority(monster, tick);
                return true;
            }

            if (!IsEliteMinionLike(monster))
                return false;

            return !AnyVisibleLeaderPriorityCandidateExists(tick)
                && !HasRecentLeaderPriority(tick)
                && !HasActiveLeaderPriorityTarget(tick);
        }

        private bool HasActiveLeaderPriorityTarget(int tick)
        {
            return IsLeaderPriorityAcd(_manualJuggerLockAcdId, tick)
                || IsLeaderPriorityAcd(_lockedTargetAcdId, tick)
                || IsLeaderPriorityAcd(_reacquireAcdId, tick)
                || IsLeaderPriorityAcd(_snapPhaseAcdId, tick)
                || IsLeaderPriorityAcd(_forcedSnapAcdId, tick);
        }

        private bool IsLeaderPriorityAcd(uint acd, int tick)
        {
            if (acd == 0)
                return false;

            return IsLeaderPriorityCandidate(FindAliveMonsterByAcdId(acd), tick);
        }

        private void RememberRecentLeaderPriority(IMonster monster, int tick)
        {
            if (tick <= 0 || !IsLeaderPriorityCandidate(monster, tick))
                return;

            uint acd = GetMonsterAcdId(monster);
            if (acd == 0)
                return;

            _recentPriorityLeaderAcdId = acd;
            _recentPriorityLeaderUntilTick = Math.Max(
                _recentPriorityLeaderUntilTick,
                tick + RecentLeaderPriorityLatchTicks);
            ClearPendingMinionPulseHover();
        }

        private void ClearPendingMinionPulseHover()
        {
            if (_pendingPulseHoverAcdId == 0)
                return;

            IMonster pending = FindAliveMonsterByAcdId(_pendingPulseHoverAcdId);
            if (IsEliteMinionLike(pending))
                ClearPendingPulseHover();
        }

        private bool HasRecentLeaderPriority(int tick)
        {
            if (_recentPriorityLeaderUntilTick <= 0 || tick > _recentPriorityLeaderUntilTick)
            {
                _recentPriorityLeaderAcdId = 0;
                _recentPriorityLeaderUntilTick = 0;
                return false;
            }

            // Bridge one-frame collection/render gaps so minions cannot replace an active leader.
            return _recentPriorityLeaderAcdId != 0;
        }

        private bool IsLeaderPriorityCandidate(IMonster monster, int tick)
        {
            if (!IsAliveForScan(monster) || !SafeIsOnScreen(monster)
                || !(IsBossLike(monster) || IsLeader(monster))
                || IsIllusionOrClone(monster))
                return false;

            if (!JuggerAllowed(monster))
                return false;

            return IsWithinPestilenceTargetRange(monster);
        }

        private bool AnyVisibleLeaderPriorityCandidateExists(int tick)
        {
            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (!IsLeaderPriorityCandidate(monster, tick))
                        continue;

                    RememberRecentLeaderPriority(monster, tick);
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void UpdatePassiveEliteHoverCache(int tick)
        {
            try
            {
                var hovered = Hud.Game.SelectedMonster2;
                bool eliteLikeHover = IsLeader(hovered) || IsEliteMinionLike(hovered) || IsBossLike(hovered);
                if (!IsAliveTarget(hovered) || !eliteLikeHover)
                    return;

                uint acd = hovered.AcdId;
                if (_lastPassiveHoverCaptureTick == tick && _lastPassiveHoverCaptureAcdId == acd)
                    return;
                if (IsPostTeleportSelectionStale(acd, tick) || _lastPluginCursorMoveTick >= tick)
                    return;
                // Keep the confirmed body anchor while autosnap owns it. Relearning
                // cursor-minus-target every collection absorbs movement into the offset.
                if (_lanceWasDown && AutoSnapEnabled && (_cursorOwned || _snapPhaseAcdId == acd) && !_pulseActive
                    && _verifiedHoverAcdId == acd && tick <= _verifiedHoverUntilTick
                    && !IsManualCursorOverrideActive(tick))
                    return;
                if (!IsOpportunisticHoverPriorityAllowed(hovered, tick))
                    return;

                if (_manualJuggerLockAcdId != 0 && acd != _manualJuggerLockAcdId)
                    return;
                float sx, sy;
                if (!TryGetMonsterScreen(hovered, out sx, out sy))
                    return;

                float dx = Hud.Window.CursorX - sx;
                float dy = Hud.Window.CursorY - sy;
                if (Math.Abs(dx) > 180f || Math.Abs(dy) > 180f)
                {
                    dx = 0f;
                    dy = 0f;
                }

                RememberVerifiedHoverPoint(acd, Hud.Window.CursorX, Hud.Window.CursorY, tick);
                LearnHoverProfile(hovered, dx, dy);
                if (_pulseActive && acd != _lastSiphonTargetAcdId)
                    RememberPendingPulseHover(acd, dx, dy, tick);

                _lastHoverAcdId = acd;
                _lastHoverTick = tick;
                _lastHoverDx = dx;
                _lastHoverDy = dy;
                RememberCachedHoverPoint(hovered, acd, dx, dy, tick, 120, 8);
                _stableLockAcdId = acd;
                _stableLockDx = dx;
                _stableLockDy = dy;
                _stableLockUntilTick = Math.Max(_stableLockUntilTick, tick + 8);
                _softLockAcdId = acd;
                _softLockDx = dx;
                _softLockDy = dy;
                _softLockUntilTick = Math.Max(_softLockUntilTick, tick + 8);
                ClearBadHoverState(acd);
                _lastPassiveHoverCaptureTick = tick;
                _lastPassiveHoverCaptureAcdId = acd;
                LockTarget(hovered, tick);
            }
            catch { }
        }

        private bool IsPlayerRunning()
        {
            try { return Hud.Game.Me != null && Hud.Game.Me.AnimationState == AcdAnimationState.Running; }
            catch { return false; }
        }

        private bool IsMovementDisengageActive()
        {
            int tick = 0;
            try { tick = Hud.Game.CurrentGameTick; } catch { }
            return tick > 0 && tick <= _movementDisengageUntilTick;
        }

        #region Target Helpers

        private bool IsPestilenceReachOrOnScreen(float distance, bool onScreen)
        {
            return distance <= PestiPick() + PestilenceTargetRangeLeewayYards;
        }

        private bool IsWithinPestilenceTargetRange(IMonster monster)
        {
            if (!IsAliveTarget(monster))
                return false;

            if (IsBossLike(monster))
                return true;

            float distance = SafeDistance(monster);
            float range = PestiPick() + PestilenceTargetRangeLeewayYards;

            if (IsLeader(monster) || IsEliteMinionLike(monster))
                return distance <= range;

            return IncludeTrashTargets && distance <= range + HitboxRangeBonus(monster);
        }

        private float PestiPick()
        {
            return ClampRange(PestilenceRangeYards);
        }

        private bool IsAliveForScan(IMonster monster)
        {
            if (monster == null)
                return false;

            try
            {
                if (!monster.IsAlive)
                    return false;

                if (!monster.Attackable && !monster.IsOnScreen)
                    return false;

                return true;
            }
            catch { return false; }
        }

        private bool IsAliveTarget(IMonster monster, bool requireOnScreen=true)
        {
            if (monster == null)
                return false;

            try
            {
                if (!monster.IsAlive || (requireOnScreen && !SafeIsOnScreen(monster)))
                    return false;

                bool morluRecovery = IsMorluRecoveryState(monster);
                if (monster.Illusion || monster.Invulnerable || monster.Untargetable || monster.Hidden || monster.Stealthed)
                    return false;

                // Attackable includes the native IsOnScreen flag. Offscreen awareness
                // is not a hover lock; actual input still needs a safe aim or native selection.
                if (!morluRecovery && (monster.Invisible || (!monster.Attackable && monster.IsOnScreen)))
                    return false;

                return true;
            }
            catch { return false; }
        }

        private bool IsValidEligibleLeader(IMonster monster, int tick)
        {
            if (!IsAliveTarget(monster) || IsSkipped(monster, tick))
                return false;

            return IsLeader(monster) && !IsIllusionOrClone(monster) && !IsJuggernautPack(monster) && !IsShieldingActive(monster) && !IsInvulnerable(monster);
        }

        private bool IsLeader(IMonster monster)
        {
            if (monster == null)
                return false;

            try
            {
                // Unique is a leader safety net; bosses use the separate RG path.
                if (NightmareWell(monster)) return true;
                return monster.Rarity == ActorRarity.Rare || monster.Rarity == ActorRarity.Champion || monster.Rarity == ActorRarity.Unique;
            }
            catch { return false; }
        }

        private bool IsRareMinion(IMonster monster)
        {
            if (monster == null)
                return false;

            try
            {
                if (monster.Rarity == ActorRarity.RareMinion)
                    return true;

                string rarity = monster.Rarity.ToString();
                if (rarity.IndexOf("Minion", StringComparison.OrdinalIgnoreCase) >= 0 && monster.Rarity != ActorRarity.Boss)
                    return true;

                string name = monster.SnoMonster != null ? monster.SnoMonster.NameEnglish : string.Empty;
                return !string.IsNullOrEmpty(name) && name.IndexOf("Minion", StringComparison.OrdinalIgnoreCase) >= 0 && monster.Rarity != ActorRarity.Boss;
            }
            catch { return false; }
        }

        private bool IsEliteMinionLike(IMonster monster)
        {
            if (monster == null || IsLeader(monster))
                return false;

            try { if (IsRareMinion(monster)) return true; } catch { }
            try { if (monster.IsElite) return true; } catch { }

            bool b;
            if (TryGetBool(monster, "IsElite", out b) && b) return true;

            var affixes = GetAffixList(GetPackObject(monster));
            if (affixes == null) return false;

            try
            {
                foreach (var ignored in affixes)
                    return true;
            }
            catch { }

            return false;
        }

        private bool IsElitePackCandidate(IMonster monster)
        {
            if (monster == null) return false;
            try
            {
                if (IsLeader(monster) || IsEliteMinionLike(monster)) return true;
                if (monster.IsElite && monster.Rarity != ActorRarity.Boss) return true;
            }
            catch { }

            bool b;
            if (TryGetBool(monster, "IsElite", out b) && b) return true;
            return false;
        }

        private bool IsBossLike(IMonster monster)
        {
            if (monster == null)
                return false;

            try
            {
                if (!monster.IsAlive)
                    return false;

                if (monster.Rarity == ActorRarity.Boss)
                    return true;
            }
            catch { }

            bool b;
            if (TryGetBool(monster, "IsBoss", out b) && b) return true;
            if (TryGetBool(monster, "Boss", out b) && b) return true;
            if (TryGetBool(monster, "IsRiftGuardian", out b) && b) return true;
            if (TryGetBool(monster, "RiftGuardian", out b) && b) return true;

            try
            {
                var snoMonster = monster.SnoMonster;
                if (snoMonster != null)
                {
                    if (TryGetBool(snoMonster, "IsBoss", out b) && b) return true;
                    if (TryGetBool(snoMonster, "Boss", out b) && b) return true;
                    if (TryGetBool(snoMonster, "IsRiftGuardian", out b) && b) return true;
                    if (TryGetBool(snoMonster, "RiftGuardian", out b) && b) return true;
                }
            }
            catch { }

            return false;
        }

        private bool IsMorluRecoveryState(IMonster monster)
        {
            if (!IsMorlu(monster))
                return false;

            try
            {
                if (!monster.IsAlive || !monster.IsOnScreen || monster.Invulnerable
                    || monster.Untargetable || monster.Hidden || monster.Stealthed)
                {
                    return false;
                }

                double hp = SafeHitPoints(monster);
                return hp > 0.0d && hp <= MorluRecoveryHealthThreshold
                    && (monster.Invisible || !monster.Attackable);
            }
            catch { return false; }
        }

        private bool IsMorlu(IMonster monster)
        {
            if (monster == null)
                return false;

            try
            {
                string name = monster.SnoMonster != null ? monster.SnoMonster.NameEnglish : null;
                return !string.IsNullOrEmpty(name)
                    && name.IndexOf("Morlu", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private bool IsInvulnerable(IMonster monster)
        {
            if (monster == null) return true;
            if (IsMorluRecoveryState(monster)) return HasExplicitShieldState(monster);
            try
            {
                if (!monster.IsAlive) return true;
                if (monster.Invulnerable || monster.Untargetable || monster.Invisible || monster.Hidden || monster.Stealthed) return true;
                if (monster.IsOnScreen && !monster.Attackable) return true;
            }
            catch { }

            bool b;
            if (TryGetBool(monster, "Invulnerable", out b) && b) return true;
            if (TryGetBool(monster, "IsInvulnerable", out b) && b) return true;
            if (TryGetBool(monster, "IsShielded", out b) && b) return true;
            if (TryGetBool(monster, "Shielded", out b) && b) return true;
            if (TryGetBool(monster, "HasShield", out b) && b) return true;
            if (TryGetBool(monster, "Untargetable", out b) && b) return true;
            if (TryGetBool(monster, "IsUntargetable", out b) && b) return true;
            if (TryGetBool(monster, "IsImmune", out b) && b) return true;
            return false;
        }

        private bool IsIllusionOrClone(IMonster monster)
        {
            if (monster == null) return false;

            try { if (monster.Illusion) return true; } catch { }

            bool b;
            if (TryGetBool(monster, "IsIllusion", out b) && b) return true;
            if (TryGetBool(monster, "Illusion", out b) && b) return true;
            if (TryGetBool(monster, "IsClone", out b) && b) return true;
            if (TryGetBool(monster, "Clone", out b) && b) return true;
            return false;
        }

        private bool IsShieldingActive(IMonster monster)
        {
            if (monster == null || !HasAffix(monster, MonsterAffix.Shielding)) return false;
            if (IsMorluRecoveryState(monster)) return HasExplicitShieldState(monster);

            try
            {
                if (monster.Invulnerable || monster.Untargetable) return true;
                if (monster.IsOnScreen && !monster.Attackable) return true;
            }
            catch { }

            bool b;
            if (TryGetBool(monster, "IsShielding", out b) && b) return true;
            if (TryGetBool(monster, "Shielding", out b) && b) return true;
            if (TryGetBool(monster, "ShieldingActive", out b) && b) return true;
            if (TryGetBool(monster, "HasShielding", out b) && b) return true;
            if (TryGetBool(monster, "IsShielded", out b) && b) return true;
            if (TryGetBool(monster, "Shielded", out b) && b) return true;
            if (TryGetBool(monster, "HasShield", out b) && b) return true;
            if (TryGetBool(monster, "Invulnerable", out b) && b) return true;
            if (TryGetBool(monster, "IsInvulnerable", out b) && b) return true;
            return IsInvulnerable(monster);
        }

        private bool HasExplicitShieldState(IMonster monster)
        {
            bool b;
            return (TryGetBool(monster, "IsShielding", out b) && b)
                || (TryGetBool(monster, "ShieldingActive", out b) && b)
                || (TryGetBool(monster, "IsShielded", out b) && b)
                || (TryGetBool(monster, "Shielded", out b) && b)
                || (TryGetBool(monster, "HasShield", out b) && b);
        }

        // No synthetic CTRL lock. Recheck only when a Juggernaut is a candidate.
        private int _juggerCheckTick = -1;
        private uint _juggerCheckWorld;
        private bool _juggerOnly;
        private bool JuggerAllowed(IMonster mob)
        {
            if (!IsJuggernautPack(mob) || mob.AcdId==_manualJuggerLockAcdId) return true;
            if (_manualJuggerLockAcdId!=0 || !AutoSnapEnabled || !IsAliveTarget(mob) ||
                !SafeIsOnScreen(mob) || !IsWithinPestilenceTargetRange(mob) ||
                IsInvulnerable(mob) || IsShieldingActive(mob) || IsIllusionOrClone(mob)) return false;
            int tick=Hud.Game.CurrentGameTick;
            if (IsSkipped(mob,tick)) return false;
            if (_juggerCheckTick!=tick || _juggerCheckWorld!=mob.WorldId)
            {
                bool alone=true;
                foreach (var other in Hud.Game.AliveMonsters)
                {
                    if (other==null || other.WorldId!=mob.WorldId || !IsAliveTarget(other) ||
                        !SafeIsOnScreen(other) || !IsWithinPestilenceTargetRange(other) ||
                        IsJuggernautPack(other) || IsShieldingActive(other) || IsInvulnerable(other) ||
                        IsIllusionOrClone(other) || IsSkipped(other,tick)) continue;
                    if (_spaceActive && !IsBossLike(other) && !SiphonPath(other)) continue;
                    alone=false;
                    break;
                }
                _juggerOnly=alone;
                _juggerCheckWorld=mob.WorldId;
                _juggerCheckTick=tick;
                
            }
            return _juggerOnly;
        }

        private bool IsJuggernautPack(IMonster monster)
        {
            // Apply Juggernaut exclusion only to leaders; inherited pack affixes can mark minions too.
            return IsLeader(monster) && HasAffix(monster, MonsterAffix.Juggernaut);
        }

        private bool HasAffix(IMonster monster, MonsterAffix affix)
        {
            if (monster == null) return false;

            try
            {
                var direct = monster.AffixSnoList;
                if (direct != null)
                {
                    foreach (var a in direct)
                    {
                        if (a == null) continue;
                        try { if (a.Affix == affix) return true; } catch { }
                        try { if ((int)a.Id == (int)affix) return true; } catch { }
                        try
                        {
                            var name = a.NameEnglish;
                            if (!string.IsNullOrEmpty(name) && string.Equals(name, affix.ToString(), StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        catch { }
                    }
                }
            }
            catch { }

            try
            {
                var list = GetAffixList(GetPackObject(monster));
                if (list == null) return false;

                foreach (var a in list)
                {
                    if (a == null) continue;
                    if (a is MonsterAffix && (MonsterAffix)a == affix) return true;
                    if (a is int && (int)a == (int)affix) return true;
                    if (a is uint && (uint)a == (uint)(int)affix) return true;
                    var snoAffix = a as ISnoMonsterAffix;
                    if (snoAffix != null)
                    {
                        try { if (snoAffix.Affix == affix) return true; } catch { }
                        try { if ((int)snoAffix.Id == (int)affix) return true; } catch { }
                    }
                    if (string.Equals(a.ToString(), affix.ToString(), StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }

            return false;
        }

        private bool HasAnySiphonDebuff(IMonster monster)
        {
            return GetSiphonDebuffTier(monster) > 0;
        }

        private int GetSiphonDebuffTier(IMonster monster)
        {
            try
            {
                if (monster == null || !monster.IsAlive)
                    return 0;

                if (monster.GetAttributeValue(Hud.Sno.Attributes.Power_Buff_11_Visual_Effect_D, _snoSiphonBlood, 0) == 1)
                    return 2;

                return monster.GetAttributeValue(Hud.Sno.Attributes.Power_Buff_9_Visual_Effect_D, _snoSiphonBlood, 0) == 1 ? 1 : 0;
            }
            catch { return 0; }
        }

        private bool IsShockTowerThreat(IMonster monster)
        {
            if (monster == null)
                return false;

            try
            {
                if (monster.SnoActor != null && monster.SnoActor.Sno == ActorSnoEnum._x1_pand_ext_ordnance_tower_shock_a)
                    return true;
            }
            catch { }

            try
            {
                string name = monster.SnoActor != null ? monster.SnoActor.NameEnglish : string.Empty;
                if (string.IsNullOrEmpty(name) && monster.SnoMonster != null)
                    name = monster.SnoMonster.NameEnglish;

                return !string.IsNullOrEmpty(name)
                    && name.IndexOf("shock", StringComparison.OrdinalIgnoreCase) >= 0
                    && name.IndexOf("tower", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private bool SameMonster(IMonster a, IMonster b)
        {
            if (a == null || b == null)
                return false;

            try { return a.AcdId != 0 && a.AcdId == b.AcdId; }
            catch { return object.ReferenceEquals(a, b); }
        }

        private object GetPackObject(IMonster monster)
        {
            if (monster == null) return null;

            try
            {
                var nativePack = monster.Pack;
                if (nativePack != null) return nativePack;
            }
            catch { }

            try
            {
                var mt = monster.GetType();
                PropertyInfo pi;
                if (!PackPropCache.TryGetValue(mt, out pi))
                {
                    pi = null;
                    foreach (var name in PackPropNames)
                    {
                        pi = mt.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pi != null) break;
                    }
                    PackPropCache[mt] = pi;
                }
                return pi == null ? null : pi.GetValue(monster, null);
            }
            catch { return null; }
        }

        private int GetPackId(object pack)
        {
            if (pack == null) return 0;
            try
            {
                var pt = pack.GetType();
                PropertyInfo pi;
                if (!PackIdPropCache.TryGetValue(pt, out pi))
                {
                    pi = null;
                    foreach (var name in PackIdPropNames)
                    {
                        pi = pt.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pi != null) break;
                    }
                    PackIdPropCache[pt] = pi;
                }

                var v = pi == null ? null : pi.GetValue(pack, null);
                if (v == null) return 0;
                if (v is int) return (int)v;
                if (v is uint) return unchecked((int)(uint)v);
                if (v is long) return (int)(long)v;
                int parsed;
                return int.TryParse(v.ToString(), out parsed) ? parsed : 0;
            }
            catch { return 0; }
        }

        private bool SamePack(IMonster monster, object pack)
        {
            if (monster == null || pack == null) return false;
            var mp = GetPackObject(monster);
            if (mp == null) return false;
            if (ReferenceEquals(mp, pack)) return true;
            try { if (mp.Equals(pack) || pack.Equals(mp)) return true; } catch { }
            int a = GetPackId(mp);
            int b = GetPackId(pack);
            return a != 0 && a == b;
        }

        private IEnumerable GetAffixList(object pack)
        {
            if (pack == null) return null;

            try
            {
                var nativePack = pack as IMonsterPack;
                if (nativePack != null) return nativePack.AffixSnoList;
            }
            catch { }

            try
            {
                var pt = pack.GetType();
                PropertyInfo pi;
                if (!AffixListPropCache.TryGetValue(pt, out pi))
                {
                    pi = null;
                    foreach (var name in AffixPropNames)
                    {
                        pi = pt.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pi != null) break;
                    }
                    AffixListPropCache[pt] = pi;
                }
                return pi == null ? null : pi.GetValue(pack, null) as IEnumerable;
            }
            catch { return null; }
        }

        private bool TryGetBool(object obj, string name, out bool value)
        {
            value = false;
            if (obj == null || string.IsNullOrEmpty(name)) return false;
            try
            {
                var pi = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (pi == null || pi.PropertyType != typeof(bool)) return false;
                value = (bool)pi.GetValue(obj, null);
                return true;
            }
            catch { return false; }
        }

        private float SafeDistance(IMonster monster)
        {
            try { return monster == null ? float.MaxValue : (float)monster.CentralXyDistanceToMe; }
            catch { return float.MaxValue; }
        }

        private bool SafeIsOnScreen(IMonster monster)
        {
            try
            {
                if (monster==null) return false;
                if (monster.IsOnScreen) return true;
                if (!_spaceActive || monster.WorldId!=_assistWorld ||
                    !(IsLeader(monster) || monster.Rarity==ActorRarity.Boss) || !ValidTravelPoint(monster.FloorCoordinate)) return false;
                var point=monster.FloorCoordinate.ToScreenCoordinate(true,true);
                return point!=null && IsAutoSnapHoverPoint(point.X,point.Y) &&
                    !IsInsideSiphonClickDangerUi((int)Math.Round(point.X),(int)Math.Round(point.Y));
            }
            catch { return false; }
        }

        private bool IsSkipped(IMonster monster, int tick)
        {
            try { return monster != null && _skipAcdId != 0 && monster.AcdId == _skipAcdId && tick < _skipUntilTick; }
            catch { return false; }
        }

        private float HitboxRangeBonus(IMonster monster)
        {
            try
            {
                float radius = monster.RadiusBottom;
                if (radius <= 0f)
                    radius = BaselineRadiusBottom;

                return Math.Min((radius / BaselineRadiusBottom) * BaselineHitboxYards, HitboxBonusCap);
            }
            catch { return BaselineHitboxYards; }
        }

        private float GetElitePriorityScore(IMonster monster, float distance, bool onScreen, IEnumerable<IMonster> monsters = null)
        {
            float score = GetEliteDistanceScore(distance);

            try
            {
                double hp = SafeHitPoints(monster);
                if (hp >= 0.0d && hp <= 1.5d)
                    score += (float)Math.Min(EliteHealthPriorityWeight, hp * EliteHealthPriorityWeight);
            }
            catch { }

            if (IsMorluRecoveryState(monster))
                score -= MorluRecoveryPriorityBonus;

            try
            {
                int density = CountNearbyElitePriority(monster, monsters);
                if (density > 0)
                    score -= Math.Min(ElitePackDensityPriorityMax, density * ElitePackDensityPriorityEach);
            }
            catch { }

            try
            {
                if (IsLastAliveBluePackElite(monster))
                    score -= EliteLastBluePackFinishBonus;
                else if (monster != null && monster.Rarity == ActorRarity.Rare)
                {
                    double hp = SafeHitPoints(monster);
                    if (hp >= 0.0d && hp <= 0.35d)
                        score -= EliteLowHpYellowFinishBonus;
                }
            }
            catch { }

            try
            {
                if (PrioritizeDebuffedElites)
                {
                    int siphonTier = GetSiphonDebuffTier(monster);
                    if (siphonTier > 0)
                    {
                        float siphonBonus = EliteDebuffPriorityBonus;
                        // A 600% visual is normal on a single target. It becomes stronger
                        // coordination evidence only when multiple Siphon targets are active.
                        if (siphonTier >= 2 && _siphonAffectedTargetCount >= 2)
                            siphonBonus = EliteMultiTargetMaxSiphonPriorityBonus;
                        score -= siphonBonus;

                        double hp = SafeHitPoints(monster);
                        if (hp >= 0.0d && hp <= 1.0d)
                            score -= (float)((1.0d - hp) * EliteDebuffedFinishPriorityBonusMax);
                    }
                }
            }
            catch { }

            try
            {
                if (GetMonsterAcdId(monster) == _lockedTargetAcdId)
                    score -= LockedEliteStickinessBonus;
            }
            catch { }

            score -= GetEngagementFocusBonus(monster, SafeGameTick());

            if (!onScreen)
                score += 3.0f;

            return score;
        }

        private float GetEliteDistanceScore(float distance)
        {
            if (distance <= PestilenceEdgePenaltyStart)
                return distance * EliteNearDistanceWeight;

            float denom = Math.Max(0.1f, PestiPick() - PestilenceEdgePenaltyStart);
            float t = (distance - PestilenceEdgePenaltyStart) / denom;
            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;

            return (PestilenceEdgePenaltyStart * EliteNearDistanceWeight)
                + ((distance - PestilenceEdgePenaltyStart) * EliteFarDistanceWeight)
                + (t * PestilenceEdgePenaltyMax);
        }

        private int CountNearbyElitePriority(IMonster monster, IEnumerable<IMonster> monsters)
        {
            if (monster == null || monsters == null)
                return 0;

            int count = 0;
            try
            {
                foreach (var other in monsters)
                {
                    if (other == null || SameMonster(other, monster) || !IsAliveForScan(other))
                        continue;

                    if (!(IsLeader(other) || IsEliteMinionLike(other)))
                        continue;

                    if (IsIllusionOrClone(other) || IsInvulnerable(other) || IsJuggernautPack(other))
                        continue;

                    if (!IsWithinPestilenceTargetRange(other))
                        continue;

                    if (SafeWorldDistance(monster, other) <= ElitePackDensityRangeYards)
                    {
                        count++;
                        if (count >= 5)
                            break;
                    }
                }
            }
            catch { }

            return count;
        }

        private bool IsLastAliveBluePackElite(IMonster monster)
        {
            if (monster == null)
                return false;

            try
            {
                if (monster.Rarity != ActorRarity.Champion)
                    return false;

                object pack = GetPackObject(monster);
                if (pack == null)
                    return false;

                int aliveChampions = 0;
                foreach (var other in Hud.Game.AliveMonsters)
                {
                    if (other == null || !IsAliveForScan(other))
                        continue;

                    if (other.Rarity != ActorRarity.Champion || IsIllusionOrClone(other) || IsInvulnerable(other))
                        continue;

                    if (!SamePack(other, pack))
                        continue;

                    if (!IsWithinPestilenceTargetRange(other))
                        continue;

                    aliveChampions++;
                    if (aliveChampions > 1)
                        return false;
                }

                return aliveChampions == 1;
            }
            catch { return false; }
        }

        private int GetPestilenceSelectionRank(IMonster monster)
        {
            if (!IsAliveTarget(monster) || !IsWithinPestilenceTargetRange(monster))
                return 99;

            if (IsBossLike(monster))
                return RgAutoSnapSiphonAssist ? 0 : 99;

            if (IsLeader(monster))
                return 1;

            if (IsEliteMinionLike(monster))
                return 2;

            return IncludeTrashTargets ? 3 : 99;
        }

        private bool ShouldForceTargetTurnover(IMonster selected, IMonster replacement, int tick)
        {
            if (!IsAliveTarget(replacement) || !IsWithinPestilenceTargetRange(replacement))
                return false;

            uint replacementAcd = GetMonsterAcdId(replacement);
            if (replacementAcd == 0)
                return false;

            if (!IsAliveTarget(selected))
                return true;

            if (IsSameAcd(selected, replacementAcd))
                return false;

            IMonster remotePrimary = GetConfirmedRemoteSiphonPrimaryTarget(tick);
            if (remotePrimary != null && GetMonsterAcdId(remotePrimary) == replacementAcd)
                return true;

            int selectedRank = GetPestilenceSelectionRank(selected);
            int replacementRank = GetPestilenceSelectionRank(replacement);

            // Correct hierarchy violations without forcing same-category churn.
            if (replacementRank < selectedRank)
                return true;

            if (replacementRank > selectedRank)
                return false;

            return false;
        }

        private void PrepareImmediateRetarget(IMonster target, int tick)
        {
            uint acd = GetMonsterAcdId(target);
            if (acd == 0)
                return;

            _forcedSnapAcdId = acd;
            _forcedSnapUntilTick = tick + ForcedRetargetTicks;
            _lastMouseMoveTick = 0;
        }

        private float SafeWorldDistance(IMonster a, IMonster b)
        {
            try
            {
                if (a == null || b == null || a.FloorCoordinate == null || b.FloorCoordinate == null)
                    return float.MaxValue;

                float dx = a.FloorCoordinate.X - b.FloorCoordinate.X;
                float dy = a.FloorCoordinate.Y - b.FloorCoordinate.Y;
                return (float)Math.Sqrt(dx * dx + dy * dy);
            }
            catch { return float.MaxValue; }
        }

        private float GetTrashCloseBucketScore(float distance)
        {
            if (distance <= TrashPenaltyStart)
                return distance;

            float denom = Math.Max(0.1f, PestiPick() - TrashPenaltyStart);
            float t = (distance - TrashPenaltyStart) / denom;
            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;
            return distance + (t * TrashEdgePenaltyMax);
        }

        private IMonster ChoosePositionFirstLeader(IMonster nearest, float nearestScore, IMonster debuffed, float debuffedScore)
        {
            if (!PrioritizeDebuffedElites || debuffed == null)
                return nearest;

            if (nearest == null || debuffedScore <= nearestScore + 2.0f)
                return debuffed;

            return nearest;
        }

        private float GetTrashPriorityScore(IMonster monster, float distance)
        {
            // Normal trash fallback should mostly mean "closest to me".
            // High/medium progression trash is handled by PickHighValueTrash().
            float score = GetTrashCloseBucketScore(distance);

            float radius = 0f;
            try { radius = monster.RadiusBottom; } catch { }
            if (radius > BaselineRadiusBottom)
                score -= Math.Min(0.35f, (radius - BaselineRadiusBottom) * 0.12f);

            return score;
        }

        #endregion

        #region Aiming

        private bool TryAcquireHoverForAutoSiphon(int tick, out IMonster target)
        {
            target = null;

            if (!AutoSnapEnabled)
                return false;

            if (_lockedTargetAcdId != 0)
            {
                var locked = FindAliveMonsterByAcdId(_lockedTargetAcdId);
                if (IsAliveTarget(locked) && IsWithinPestilenceTargetRange(locked) && !IsJuggernautPack(locked) && !IsInvulnerable(locked) && !IsIllusionOrClone(locked))
                {
                    target = locked;
                    TrySnap(locked, tick);
                    return true;
                }
            }

            if (_reacquireAcdId != 0 && tick < _reacquireUntilTick)
            {
                var reacquire = FindAliveMonsterByAcdId(_reacquireAcdId);
                if (IsAliveTarget(reacquire) && IsWithinPestilenceTargetRange(reacquire) && !IsJuggernautPack(reacquire) && !IsInvulnerable(reacquire) && !IsIllusionOrClone(reacquire))
                {
                    target = reacquire;
                    TrySnap(reacquire, tick);
                    return true;
                }
            }

            var preferred = FindNearestOnScreenPreferred(Hud.Game.AliveMonsters);
            if (IsAliveTarget(preferred))
            {
                target = preferred;
                if (IsLeader(preferred) || IsEliteMinionLike(preferred))
                    TrySnap(preferred, tick);
                return true;
            }

            try
            {
                var selected = Hud.Game.SelectedMonster2;
                if (IsAliveTarget(selected) && !IsInvulnerable(selected) && !IsIllusionOrClone(selected))
                {
                    if (IsBossLike(selected) || IsLeader(selected) || (!AnyValidLeaderCandidateExists() && (IsEliteMinionLike(selected) || IncludeTrashTargets)))
                    {
                        target = selected;
                        if (!IsJuggernautPack(selected) && IsLeader(selected))
                            LockTarget(selected, tick);
                        return true;
                    }
                }
            }
            catch { }

            return false;
        }


        private bool IsActuallySelectedTarget(uint acd)
        {
            if (acd == 0)
                return false;

            try
            {
                var selected = Hud.Game.SelectedMonster2;
                return selected != null && selected.IsAlive && selected.AcdId == acd;
            }
            catch { return false; }
        }

        private bool TryMoveCachedHover(uint acd, float x, float y, int tick, bool force)
        {
            if (acd == 0)
                return false;

            if (_cachedHoverAcdId == acd && tick < _cachedHoverUntilTick)
            {
                float dx = _cachedHoverDx;
                float dy = _cachedHoverDy;
                IMonster target = FindAliveMonsterByAcdId(acd);
                ProbeGeometry geometry;
                if (_cachedHoverHasBodyPoint && IsAliveTarget(target)
                    && TryBuildProbeGeometry(target, x, y, out geometry))
                {
                    GetBodyProbeOffset(geometry, _cachedHoverBodyRatio, _cachedHoverSideRatio, out dx, out dy);
                }

                float px = x + dx;
                float py = y + dy;
                if (IsAutoSnapHoverPoint(px, py) && SafeMouseMove(px, py, tick, acd))
                {
                    _lastMouseMoveTick = tick;
                    return true;
                }
            }

            if (force && _stableLockAcdId == acd && tick < _stableLockUntilTick)
            {
                float px = x + _stableLockDx;
                float py = y + _stableLockDy;
                if (IsAutoSnapHoverPoint(px, py) && SafeMouseMove(px, py, tick, acd))
                {
                    _lastMouseMoveTick = tick;
                    return true;
                }
            }

            return false;
        }

        private void RememberCachedHoverPoint(IMonster monster, uint acd, float dx, float dy, int tick, int holdTicks, int retryTicks)
        {
            if (acd == 0)
                return;

            if (_cachedHoverAcdId != acd)
            {
                _cachedHoverUntilTick = 0;
                _cachedHoverTryUntilTick = 0;
            }
            _cachedHoverAcdId = acd;
            _cachedHoverDx = dx;
            _cachedHoverDy = dy;
            _cachedHoverHasBodyPoint = false;
            _cachedHoverBodyRatio = 0f;
            _cachedHoverSideRatio = 0f;

            float x, y;
            ProbeGeometry geometry;
            float bodyRatio, sideRatio;
            if (IsAliveTarget(monster)
                && TryGetMonsterScreen(monster, out x, out y)
                && TryBuildProbeGeometry(monster, x, y, out geometry)
                && TryMeasureBodyProbe(geometry, dx, dy, out bodyRatio, out sideRatio)
                && bodyRatio >= -1.55f && bodyRatio <= 1.65f && Math.Abs(sideRatio) <= 2.10f)
            {
                _cachedHoverBodyRatio = bodyRatio;
                _cachedHoverSideRatio = sideRatio;
                _cachedHoverHasBodyPoint = true;
            }

            _cachedHoverUntilTick = Math.Max(_cachedHoverUntilTick, tick + holdTicks);
            _cachedHoverTryUntilTick = Math.Max(_cachedHoverTryUntilTick, tick + retryTicks);
        }

        private void ClearCachedHoverPoint()
        {
            _cachedHoverAcdId = 0;
            _cachedHoverDx = 0f;
            _cachedHoverDy = 0f;
            _cachedHoverBodyRatio = 0f;
            _cachedHoverSideRatio = 0f;
            _cachedHoverHasBodyPoint = false;
            _cachedHoverUntilTick = 0;
            _cachedHoverTryUntilTick = 0;
        }

        private void ClearTrashAcquireAttempt()
        {
            _trashAcquireAcdId = 0;
            _trashAcquireStartTick = 0;
        }

        private bool ShouldSkipFailedTrashTarget(uint acd, int tick, bool selectedSame)
        {
            if (acd == 0)
                return false;

            if (selectedSame)
            {
                ClearTrashAcquireAttempt();
                return false;
            }

            if (_trashAcquireAcdId != acd)
            {
                _trashAcquireAcdId = acd;
                _trashAcquireStartTick = tick;
                return false;
            }

            if (_trashAcquireStartTick <= 0 || tick - _trashAcquireStartTick < TrashAcquireFailTicks)
                return false;

            _skipAcdId = acd;
            _skipUntilTick = tick + TrashAcquireSkipTicks;
            ClearTrashAcquireAttempt();

            if (_snapPhaseAcdId == acd)
            {
                _snapPhaseAcdId = 0;
                _snapPhase = 0;
            }

            if (_forcedSnapAcdId == acd)
            {
                _forcedSnapAcdId = 0;
                _forcedSnapUntilTick = 0;
            }

            _lastMouseMoveTick = 0;
            return true;
        }

        private void TrySnap(IMonster monster, int tick)
        {
            if (!AutoSnapEnabled || monster == null || !monster.IsAlive)
                return;

            if (!IsWithinPestilenceTargetRange(monster))
                return;

            uint acd = GetMonsterAcdId(monster);
            if (acd == 0)
                return;

            TrackCursorRestoreTargetSegment(monster, tick);

            if (_snapPhaseAcdId != acd)
            {
                _snapPhaseAcdId = acd;
                _snapPhase = 0;
                ResetRecentProbePoints();
            }

            bool reacquireQuick = acd == _reacquireAcdId && tick < _reacquireUntilTick;
            bool alternateScan = acd == _alternateScanAcdId && tick < _alternateScanUntilTick;
            bool leaderLike = IsLeader(monster) || IsBossLike(monster);
            bool eliteLike = leaderLike || IsEliteMinionLike(monster);
            if (leaderLike)
                RememberRecentLeaderPriority(monster, tick);

            IMonster selected = null;
            try { selected = Hud.Game.SelectedMonster2; } catch { }
            if (_spaceActive && _postTeleportReacquireAcdId!=0 &&
                _postTeleportReacquireMoveTick==0 && tick<=_postTeleportReacquireUntilTick &&
                IsAliveTarget(monster) && (eliteLike || !ReadyLeader(tick)))
            {
                if (_lastPluginCursorMoveTick>=tick || (_lastMouseMoveTick>0 &&
                    tick-_lastMouseMoveTick<MinTicksBetweenMouseMoves)) return;
                if (_postTeleportReacquireAcdId!=acd)
                {
                    // Keep the original expiry when changing to the live combat target.
                    int until=_postTeleportReacquireUntilTick;
                    ArmPostTeleportReacquireTarget(acd,tick);
                    _postTeleportReacquireUntilTick=until;
                }
                float rx,ry;
                if (TryGetMonsterScreen(monster,out rx,out ry))
                    TryMovePostTeleportReacquire(monster,rx,ry,acd,tick);
                return;
            }
            bool postTeleportSelectionStale = IsPostTeleportSelectionStale(acd, tick);
            IMonster selectionForHover = postTeleportSelectionStale ? null : selected;
            bool selectedTargetSame = IsSameAcd(selectionForHover, acd);
            bool selectedSame = eliteLike && selectedTargetSame;

            if (eliteLike)
            {
                ClearTrashAcquireAttempt();
            }
            else
            {
                if (!_trashMode && AnyEliteOrMinionCandidateExists())
                {
                    ClearTrashAcquireAttempt();
                    return;
                }

                if (ShouldSkipFailedTrashTarget(acd, tick, selectedTargetSame))
                    return;

                if (selectedTargetSame)
                {
                    _snapPhase = 0;
                    return;
                }
            }

            // One cursor decision per fresh native game tick, including forced snaps.
            // Collection snapshots cannot acknowledge another move made in this tick.
            if (_lastPluginCursorMoveTick >= tick
                || (_lastMouseMoveTick > 0 && tick - _lastMouseMoveTick < MinTicksBetweenMouseMoves))
                return;

            float x, y;
            if (!TryGetMonsterScreen(monster, out x, out y))
                return;

            bool cheapFarTarget = SafeDistance(monster) > PestiPick() + 2f && !SafeIsOnScreen(monster);

            // Hold the issued reacquire point while native selection settles. Another
            // move here would restart IsPostTeleportSelectionStale's settling window.
            if (postTeleportSelectionStale
                && (TryMovePostTeleportReacquire(monster, x, y, acd, tick) || _postTeleportReacquireMoveTick > 0))
                return;

            // Give DriveLance the settled sample before moving again. Resume probing
            // on the held cast, with the original leader still selected as our goal.
            if (_spaceActive && leaderLike && !selectedSame && !_castingLance && !_pulseActive &&
                !PendingShotTrial(monster) && (IsBuffActive(_snoLandOfTheDead) || CorpsesAvailable(tick)) &&
                BlockerAtAim(monster,selected,tick)) return;

            if (!selectedSame && !(_spaceActive && SameMonster(monster,_spaceLeader)) &&
                TryAcceptAdjacentEligibleHover(monster, selectionForHover, tick))
                return;

            if (selectedSame)
            {
                CompletePostTeleportReacquire(acd);
                if (_pendingPulseHoverAcdId == acd)
                    ClearPendingPulseHover();
                if (_verifiedHoverAcdId != acd || tick > _verifiedHoverUntilTick)
                    RememberVerifiedHoverPoint(acd, Hud.Window.CursorX, Hud.Window.CursorY, tick);
                if (TryTrackVerifiedHoverPoint(monster, x, y, acd, tick))
                {
                    _snapPhase = 0;
                    return;
                }

                float cursorX = Hud.Window.CursorX;
                float cursorY = Hud.Window.CursorY;
                float currentDx = cursorX - x;
                float currentDy = cursorY - y;
                if (Math.Abs(currentDx) > 180f || Math.Abs(currentDy) > 180f)
                {
                    currentDx = _lastHoverDx;
                    currentDy = _lastHoverDy;
                }

                // Initial/manual native confirmation when no reusable body anchor exists.
                RegisterHoverSuccess(acd, tick, currentDx, currentDy, _lastSnapAttemptBin);
                RememberVerifiedHoverPoint(acd, cursorX, cursorY, tick);
                CompletePostTeleportReacquire(acd);
                if (_pendingPulseHoverAcdId == acd)
                    ClearPendingPulseHover();
                _snapPhase = 0;
                return;
            }

            if (leaderLike && _lastSnapAttemptAcd==acd && tick>_lastSnapAttemptTick &&
                tick-_lastSnapAttemptTick<2) return;
            // Secondary signals are hints only. Grant at most one extra sample per probe.
            if ((_spaceActive || ManualAim(tick)) && leaderLike && !_pulseActive && !postTeleportSelectionStale &&
                _lanceAimAcd==acd && _lanceAimTick>0 && tick>_lanceAimTick && tick-_lanceAimTick<=4 &&
                _hoverGraceAim!=_lanceAimTick && IsCursorAtPoint(_lanceAimX,_lanceAimY,CursorNoOpTolerancePxSq) &&
                (monster.IsSelected || GetMonsterAcdId(Hud.Game.SelectedMonster1)==acd ||
                    Hud.Game.SelectedActor?.AcdId==acd) && PointerMatchesSample())
            {
                _hoverGraceAim=_lanceAimTick;
                
                return;
            }
            bool badRecentHover = IsBadRecentHover(acd, selectionForHover, tick);
            int badHoverInvalidateTicks = BadHoverInvalidateTicks;
            if (badRecentHover)
            {
                RegisterBadHover(acd, tick);
                if (_badHoverAcdId == acd && _badHoverCount == badHoverInvalidateTicks)
                    InvalidateHoverPoint(acd);
            }
            else
            {
                ClearBadHoverState(acd);
            }

            if (!eliteLike)
            {
                if (SafeMouseMove(x, y, tick, acd))
                {
                    _lastMouseMoveTick = tick;
                    _snapPhase = 0;
                }
                return;
            }

            bool canTrustLastPoint = !badRecentHover || (_badHoverAcdId == acd && _badHoverCount < badHoverInvalidateTicks);
            bool pulseOrAssist = _pulseActive || tick < _siphonAssistUntilTick;

            // A confirmed blocker at the last verified position is fresh evidence.
            // Keep the learned offset for later, but skip replaying it on this sample.
            bool blockedHere = leaderLike && !postTeleportSelectionStale && IsAliveTarget(selectionForHover)
                && !IsLeader(selectionForHover) && !IsBossLike(selectionForHover);
            if (blockedHere && _verifiedHoverAcdId == acd
                && IsCursorAtPoint(_verifiedHoverScreenX, _verifiedHoverScreenY, CursorNoOpTolerancePxSq))
                canTrustLastPoint = false;

            if (canTrustLastPoint && TryMoveVerifiedHoverPoint(acd, tick))
                return;

            if (canTrustLastPoint && (pulseOrAssist || reacquireQuick) && TryMoveCachedHover(acd, x, y, tick, true))
                return;

            if (canTrustLastPoint && _stableLockAcdId == acd && tick < _stableLockUntilTick)
            {
                if (SafeMouseMove(x + _stableLockDx, y + _stableLockDy, tick, acd))
                {
                    _lastMouseMoveTick = tick;
                }
                return;
            }

            bool softWindow = pulseOrAssist || reacquireQuick;
            if (canTrustLastPoint && _softLockAcdId == acd && tick < _softLockUntilTick && softWindow)
            {
                if (SafeMouseMove(x + _softLockDx, y + _softLockDy, tick, acd))
                {
                    _lastMouseMoveTick = tick;
                }
                return;
            }

            // Reuse fresh hover truth before starting a new scan.
            if (canTrustLastPoint && _cachedHoverAcdId == acd && tick < _cachedHoverTryUntilTick
                && TryMoveCachedHover(acd, x, y, tick, false))
                return;

            BuildAdaptiveProbeOrder(monster, x, y, cheapFarTarget, alternateScan, tick);

            int maxProbes = _rankedProbeCount;
            if (maxProbes <= 0)
            {
                // Rebuild unavailable geometry next collection; do not park a leader.
                if (leaderLike)
                    return;

                if (SafeMouseMove(x, y, tick, acd))
                {
                    _lastMouseMoveTick = tick;
                }
                return;
            }

            if (_snapPhaseAcdId != acd)
            {
                _snapPhaseAcdId = acd;
                _snapPhase = 0;
            }

            int probesThisTick = maxProbes;
            int start = Math.Max(0, Math.Min(_snapPhase, maxProbes - 1));
            for (int i = 0; i < probesThisTick; i++)
            {
                int idx = (start + i) % maxProbes;
                float dx = _rankedProbeDx[idx];
                float dy = _rankedProbeDy[idx];
                float px = x + dx;
                float py = y + dy;

                if (!IsAutoSnapHoverPoint(px, py))
                    continue;

                if (WasRecentProbePoint(px, py, tick))
                    continue;

                int repeatAge = _lastSnapAttemptTick > 0 ? tick - _lastSnapAttemptTick : int.MaxValue;
                if ((blockedHere || (_lastSnapAttemptAcd == acd && repeatAge >= 1 && repeatAge <= RecentProbePointAvoidTicks))
                    && IsCursorAtPoint(px, py, CursorNoOpTolerancePxSq))
                    continue;

                int bin = _rankedProbeBin[idx];
                int zone = _rankedProbeZone[idx];
                if (SafeMouseMove(px, py, tick, acd))
                {
                    _lastHoverDx = dx;
                    _lastHoverDy = dy;
                    _lastSnapAttemptAcd = acd;
                    _lastSnapAttemptBin = bin;
                    _lastSnapAttemptZone = zone;
                    _lastSnapAttemptTick = tick;
                    RecordRecentProbePoint(px, py, tick);
                    _lastMouseMoveTick = tick;
                    _snapPhase = idx + 1;
                    if (_snapPhase >= maxProbes)
                    {
                        _snapPhase = 0;
                        _probeSweepPass = (_probeSweepPass + 1) % 4;
                        _alternateScanAcdId = acd;
                        _alternateScanUntilTick = tick + AlternateScanWindowTicks;
                    }
                    return;
                }
            }

            _alternateScanAcdId = acd;
            _alternateScanUntilTick = tick + AlternateScanWindowTicks;
            _snapPhase = 0;
            _probeSweepPass = (_probeSweepPass + 1) % 4;

            // A probe miss changes scan order; it does not invalidate the target.
            if (_lockedTargetAcdId == acd && !IsActuallySelectedTarget(acd) && _manualJuggerLockAcdId != acd)
            {
                _lockedTargetAcdId = 0;
                _lockedTargetKeepUntilTick = 0;
            }
        }

        private float ClampFloat(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private bool IsSameAcd(IMonster monster, uint acd)
        {
            return IsAliveTarget(monster) && GetMonsterAcdId(monster) == acd;
        }

        private bool IsBadRecentHover(uint acd, IMonster selected, int tick)
        {
            if (acd == 0)
                return false;

            if (IsSameAcd(selected, acd))
                return false;

            // A leader lock treats trash, minion, or empty hover as a failed probe immediately.
            if (IsWrongLeaderHover(acd, selected))
                return true;

            if (_lastHoverAcdId != acd || tick - _lastHoverTick > HoverTruthRecentTicks)
                return false;

            if (!IsAliveTarget(selected))
                return true;

            // Different hover truth advances the probe sequence for the active leader.
            return true;
        }

        private bool IsWrongLeaderHover(uint acd, IMonster selected)
        {
            if (acd == 0)
                return false;

            IMonster target = FindAliveMonsterByAcdId(acd);
            if (!IsLeader(target) && !IsBossLike(target))
                return false;

            if (!IsAliveTarget(selected))
                return true;

            if (IsBossLike(selected) || IsLeader(selected))
                return false;

            return true;
        }

        private void RegisterBadHover(uint acd, int tick)
        {
            if (_badHoverAcdId == acd && tick - _badHoverLastTick <= 4)
                _badHoverCount = Math.Min(99, _badHoverCount + 1);
            else
            {
                _badHoverAcdId = acd;
                _badHoverCount = 1;
            }
            _badHoverLastTick = tick;
            _reacquireAcdId = acd;
            IMonster target = FindAliveMonsterByAcdId(acd);
            int window = IsLeader(target) || IsBossLike(target)
                ? LeaderReacquireWindowTicks
                : ReacquireWindowTicks;
            _reacquireUntilTick = Math.Max(_reacquireUntilTick, tick + window);
        }

        private void ClearBadHoverState(uint acd)
        {
            if (acd == 0 || _badHoverAcdId == acd)
            {
                _badHoverAcdId = 0;
                _badHoverCount = 0;
                _badHoverLastTick = 0;
            }
        }

        private void InvalidateHoverPoint(uint acd)
        {
            if (_verifiedHoverAcdId == acd)
                ClearVerifiedHoverPoint();
            if (_stableLockAcdId == acd) { _stableLockAcdId = 0; _stableLockUntilTick = 0; }
            if (_softLockAcdId == acd) { _softLockAcdId = 0; _softLockUntilTick = 0; }
            // Retain the last good normalized point for the ordered fallback sweep,
            // but stop retrying it directly. Only an issued probe advances the sweep.
            if (_cachedHoverAcdId == acd)
                _cachedHoverTryUntilTick = 0;
        }

        private void RegisterHoverSuccess(uint acd, int tick, float dx, float dy, int bin)
        {
            _probeSweepPass = 0;
            LearnHoverProfile(FindAliveMonsterByAcdId(acd), dx, dy);
            _lastHoverAcdId = acd;
            _lastHoverTick = tick;
            RememberCachedHoverPoint(FindAliveMonsterByAcdId(acd), acd, dx, dy, tick, 300, 12);
            _stableLockAcdId = acd;
            _stableLockDx = dx;
            _stableLockDy = dy;
            _stableLockUntilTick = tick + StableLockTicks;
            _softLockAcdId = acd;
            _softLockDx = dx;
            _softLockDy = dy;
            _softLockUntilTick = tick + SoftLockTicks;

            if (_reacquireAcdId == acd) { _reacquireAcdId = 0; _reacquireUntilTick = 0; }
            if (_circleReengageAcdId == acd) ClearCircleReengageSnapshot();
            if (_alternateScanAcdId == acd) { _alternateScanAcdId = 0; _alternateScanUntilTick = 0; }
        }

        private void BuildAdaptiveProbeOrder(IMonster monster, float fx, float fy, bool cheapFarTarget, bool alternateScan, int tick)
        {
            _rankedProbeCount = 0;
            uint acd = GetMonsterAcdId(monster);
            if (_probeHistoryAcdId != acd)
            {
                ResetRecentProbePoints();
                _probeHistoryAcdId = acd;
                _snapPhase = 0;
            }

            ProbeGeometry geometry;
            if (!TryBuildProbeGeometry(monster, fx, fy, out geometry))
            {
                _probeBodyDy = 0f;
                AddRankedProbeCandidate(0f, 0f, 0, monster, fx, fy, cheapFarTarget);
                return;
            }
            _probeOriginX = fx;
            _probeOriginY = fy;
            _probeBodyDx = geometry.BodyDx;
            _probeBodyDy = geometry.BodyDy;
            _probeRadiusX = geometry.RadiusX;

            // Keep order fixed for this sweep; refresh positions from native geometry.
            // Density work runs once per sweep, not on every individual probe.
            if (_snapPhase == 0)
            {
                BuildSolverBlockerProfile(monster, fx, fy, geometry, tick);
                float left = _solverOccLeft + _solverBigLeft * 1.05f;
                float right = _solverOccRight + _solverBigRight * 1.05f;
                _probeSweepSide = _solverUpperLeftRisk == _solverUpperRightRisk
                    ? (left <= right ? -1f : 1f)
                    : (_solverUpperLeftRisk < _solverUpperRightRisk ? -1f : 1f);
                _probeSweepVertical = _solverOccUp <= _solverOccDown ? -1f : 1f;
                _probeSweepUpperFirst = _solverCoreRisk >
                    Math.Min(_solverUpperLeftRisk, _solverUpperRightRisk);
                _probeSweepExpanded = alternateScan;
            }

            float side = _probeSweepSide;
            float coreX, coreY;
            bool haveCore = TryGetNativeCorePoint(monster, out coreX, out coreY);
            float trackedDx, trackedDy;
            bool haveTracked = TryGetCachedHoverOffset(acd, geometry, tick, out trackedDx, out trackedDy)
                || TryGetLearnedHoverOffset(monster, geometry, out trackedDx, out trackedDy);

            // Spread the first probes across distinct regions. A remembered model
            // point gets one early try, not five neighboring tries before coverage.
            if (!_probeSweepUpperFirst)
            {
                if (haveCore)
                    AddRankedProbeCandidate(coreX - fx, coreY - fy, 0, monster, fx, fy, cheapFarTarget);
                AddRankedProbeCandidate(0f, 0f, 0, monster, fx, fy, cheapFarTarget);
            }
            if (haveTracked)
                AddRankedProbeCandidate(trackedDx, trackedDy, 7, monster, fx, fy, cheapFarTarget);
            AddBodyProbeCandidate(geometry, UpperProbeBodyRatio, side * UpperProbeSideRatio, 5, monster, fx, fy, cheapFarTarget);
            AddBodyProbeCandidate(geometry, UpperProbeBodyRatio, -side * UpperProbeSideRatio, 5, monster, fx, fy, cheapFarTarget);
            AddBodyProbeCandidate(geometry, 0.16f, 0f, 1, monster, fx, fy, cheapFarTarget);
            if (_probeSweepUpperFirst)
            {
                AddRankedProbeCandidate(0f, 0f, 0, monster, fx, fy, cheapFarTarget);
                if (haveCore)
                    AddRankedProbeCandidate(coreX - fx, coreY - fy, 0, monster, fx, fy, cheapFarTarget);
            }

            AddBarcodeProbeSweep(geometry, side, monster, fx, fy, cheapFarTarget);
            // Keep the legacy broad fallback once per cycle; later passes fill gaps.
            if (_probeSweepExpanded && _probeSweepPass == 1)
            {
                if (haveTracked)
                    AddPrecisionReacquireBurst(geometry, trackedDx, trackedDy, side, _probeSweepVertical, monster, fx, fy, cheapFarTarget);
                AddBodyProbeCandidate(geometry, 1.05f, 0f, 6, monster, fx, fy, cheapFarTarget);
                AddBodyProbeCandidate(geometry, -1.10f, 0f, 6, monster, fx, fy, cheapFarTarget);
                for (int i = 0; i < 3; i++)
                {
                    float level = 0.55f - i * 0.50f;
                    AddBodyProbeCandidate(geometry, level, side * 1.15f, 6, monster, fx, fy, cheapFarTarget);
                    AddBodyProbeCandidate(geometry, level, -side * 1.15f, 6, monster, fx, fy, cheapFarTarget);
                }
            }
        }

        private bool TryGetCachedHoverOffset(uint acd, ProbeGeometry geometry, int tick, out float dx, out float dy)
        {
            dx = 0f;
            dy = 0f;
            if (_cachedHoverAcdId != acd || tick >= _cachedHoverUntilTick)
                return false;

            if (_cachedHoverHasBodyPoint)
                GetBodyProbeOffset(geometry, _cachedHoverBodyRatio, _cachedHoverSideRatio, out dx, out dy);
            else
            {
                dx = _cachedHoverDx;
                dy = _cachedHoverDy;
            }
            return true;
        }

        private void AddPrecisionReacquireBurst(ProbeGeometry geometry, float dx, float dy, float cleanSide, float cleanVertical, IMonster monster, float fx, float fy, bool cheapFarTarget)
        {
            float microX = Math.Max(5f, geometry.RadiusX * 0.14f);
            float microY = Math.Max(5f, geometry.RadiusY * 0.20f);
            AddRankedProbeCandidate(dx, dy, 7, monster, fx, fy, cheapFarTarget);
            AddRankedProbeCandidate(dx + cleanSide * microX, dy, 7, monster, fx, fy, cheapFarTarget);
            if (IsBossLike(monster))
            {
                AddBodyProbeCandidate(geometry, -0.80f, cleanSide * 0.42f, 5, monster, fx, fy, cheapFarTarget);
                AddRankedProbeCandidate(dx + cleanSide * microX * 0.50f, dy + cleanVertical * microY, 7, monster, fx, fy, cheapFarTarget);
            }
            else
            {
                AddRankedProbeCandidate(dx + cleanSide * microX * 0.50f, dy + cleanVertical * microY, 7, monster, fx, fy, cheapFarTarget);
                AddRankedProbeCandidate(dx + cleanSide * microX * 0.50f, dy - cleanVertical * microY, 7, monster, fx, fy, cheapFarTarget);
            }
            AddRankedProbeCandidate(dx - cleanSide * microX, dy, 7, monster, fx, fy, cheapFarTarget);
        }

        private void AddBarcodeProbeSweep(ProbeGeometry geometry, float cleanSide, IMonster monster, float fx, float fy, bool cheapFarTarget)
        {
            // Visit different heights and columns before returning to nearby points.
            // Four bounded passes interleave half-grid gaps; native confirmation resets them.
            float heightShift = (_probeSweepPass & 1) == 0 ? 0f : 0.12f;
            int columns = _probeSweepPass < 2 ? 3 : 4;
            for (int column = 0; column < columns; column++)
            {
                for (int i = 0; i < BodyProbeLevels.Length; i++)
                {
                    // Keep the opening spread, then follow neighboring points up/down each lane.
                    int lane = _spaceActive ? column : (column + i) % columns;
                    int levelIndex = _spaceActive ? SweepHeightOrder[(column & 1)==0 ? i : BodyProbeLevels.Length-1-i] : i;
                    float level = BodyProbeLevels[levelIndex] + heightShift;
                    float side = columns == 3
                        ? (lane == 0 ? cleanSide * 0.58f : lane == 1 ? 0f : -cleanSide * 0.58f)
                        : cleanSide * ((lane & 1) == 0 ? 1f : -1f) * (0.29f + (lane / 2) * 0.58f);
                    AddBodyProbeCandidate(geometry, level, side, BodyProbeBin(level, Math.Abs(side) > 0.01f), monster, fx, fy, cheapFarTarget);
                }
            }
        }

        private int BodyProbeBin(float bodyRatio, bool side)
        {
            if (side)
                return bodyRatio >= 0f ? 4 : 5;
            if (bodyRatio >= 0.55f) return 0;
            if (bodyRatio >= 0.05f) return 1;
            if (bodyRatio >= -0.45f) return 2;
            return 3;
        }

        private void AddBodyProbeCandidate(ProbeGeometry geometry, float bodyRatio, float sideRatio, int bin, IMonster monster, float fx, float fy, bool cheapFarTarget)
        {
            float dx, dy;
            GetBodyProbeOffset(geometry, bodyRatio, sideRatio, out dx, out dy);
            AddRankedProbeCandidate(dx, dy, bin, monster, fx, fy, cheapFarTarget);
        }

        private void GetBodyProbeOffset(ProbeGeometry geometry, float bodyRatio, float sideRatio, out float dx, out float dy)
        {
            dx = geometry.BodyDx * bodyRatio + geometry.RadiusX * sideRatio;
            dy = geometry.BodyDy * bodyRatio;
        }

        private void AddRankedProbeCandidate(float dx, float dy, int bin, IMonster monster, float fx, float fy, bool cheapFarTarget)
        {
            if (_rankedProbeCount >= AdaptiveCandidateCapacity)
                return;

            if (!IsAutoSnapHoverPoint(fx + dx, fy + dy))
                return;

            int safeBin = Math.Max(0, Math.Min(AdaptiveBinCount - 1, bin));
            int zone = GetProbeZone(monster, dx, dy);

            for (int i = 0; i < _rankedProbeCount; i++)
            {
                float ex = _rankedProbeDx[i] - dx;
                float ey = _rankedProbeDy[i] - dy;
                if ((ex * ex) + (ey * ey) <= 16f)
                    return;
            }

            _rankedProbeDx[_rankedProbeCount] = dx;
            _rankedProbeDy[_rankedProbeCount] = dy;
            _rankedProbeBin[_rankedProbeCount] = safeBin;
            _rankedProbeZone[_rankedProbeCount] = zone;
            _rankedProbeCount++;
        }

        private bool TryAcceptAdjacentEligibleHover(IMonster requested, IMonster hovered, int tick)
        {
            if (!IsAdjacentEligibleHover(requested, hovered, tick))
                return false;

            uint hoveredAcd = GetMonsterAcdId(hovered);
            UpdatePassiveEliteHoverCache(tick);
            return hoveredAcd != 0
                && _lastPassiveHoverCaptureTick == tick
                && _lastPassiveHoverCaptureAcdId == hoveredAcd;
        }

        private bool IsAdjacentEligibleHover(IMonster requested, IMonster hovered, int tick)
        {
            if (NightmareWell(requested)) return false;
            if (requested == null || hovered == null || SameMonster(requested, hovered))
                return false;

            if (!(IsLeader(hovered) || IsEliteMinionLike(hovered) || IsBossLike(hovered)))
                return false;

            if (!IsWithinPestilenceTargetRange(hovered))
                return false;

            if (!IsOpportunisticHoverPriorityAllowed(hovered, tick))
                return false;

            uint hoveredAcd = GetMonsterAcdId(hovered);
            if (hoveredAcd == 0)
                return false;

            if (_manualJuggerLockAcdId != 0 && hoveredAcd != _manualJuggerLockAcdId)
                return false;

            int requestedRank = GetPestilenceSelectionRank(requested);
            int hoveredRank = GetPestilenceSelectionRank(hovered);
            if (hoveredRank > requestedRank)
                return false;

            bool requestedDebuffed = HasAnySiphonDebuff(requested);
            bool hoveredDebuffed = HasAnySiphonDebuff(hovered);
            if (requestedDebuffed && !hoveredDebuffed)
                return false;

            IMonster remotePrimary = GetConfirmedRemoteSiphonPrimaryTarget(tick);
            uint requestedAcd = GetMonsterAcdId(requested);
            if (remotePrimary != null && GetMonsterAcdId(remotePrimary) == requestedAcd && hoveredAcd != requestedAcd)
            {
                if (!hoveredDebuffed
                    || _badHoverAcdId != requestedAcd
                    || _badHoverCount < LeaderBadHoverInvalidateTicks)
                {
                    return false;
                }

                if (SafeHitPoints(hovered) > SafeHitPoints(requested) + 0.15d)
                    return false;
            }

            float requestedX, requestedY, hoveredX, hoveredY;
            if (!TryGetMonsterScreen(requested, out requestedX, out requestedY)
                || !TryGetMonsterScreen(hovered, out hoveredX, out hoveredY))
                return false;

            float screenDx = requestedX - hoveredX;
            float screenDy = requestedY - hoveredY;
            if (screenDx * screenDx + screenDy * screenDy > AdjacentEliteHoverMaxScreenPxSq)
                return false;

            return SafeWorldDistance(requested, hovered) <= AdjacentEliteHoverMaxWorldYards;
        }

        private void BuildSolverBlockerProfile(IMonster target, float fx, float fy, ProbeGeometry targetGeometry, int tick)
        {
            uint targetAcd = GetMonsterAcdId(target);
            if (targetAcd != 0 && _solverProfileAcd == targetAcd && _solverProfileTick > 0
                && tick >= _solverProfileTick && tick - _solverProfileTick < SolverProfileRefreshTicks)
            {
                return;
            }

            _solverProfileAcd = 0;
            _solverProfileTick = 0;
            _solverOccLeft = _solverOccRight = _solverOccUp = _solverOccDown = 0f;
            _solverBigLeft = _solverBigRight = _solverBigUp = _solverBigDown = 0f;
            _solverBlockerCx = _solverBlockerCy = 0f;
            _solverBlockerWeightTotal = 0f;
            _solverBlockerCount = 0;
            _solverCoreRisk = _solverUpperLeftRisk = _solverUpperRightRisk = 0f;

            if (target == null || targetAcd == 0)
                return;

            _solverProfileAcd = targetAcd;
            _solverProfileTick = tick;

            float targetBodyLength = (float)Math.Sqrt(
                targetGeometry.BodyDx * targetGeometry.BodyDx
                + targetGeometry.BodyDy * targetGeometry.BodyDy);
            float targetCx = fx + targetGeometry.BodyDx * 0.42f;
            float targetCy = fy + targetGeometry.BodyDy * 0.42f;
            float targetHalfX = Math.Max(12f, targetGeometry.RadiusX * 1.20f);
            float targetHalfY = Math.Max(20f, targetBodyLength * 0.58f + targetGeometry.RadiusY);

            float coreX, coreY;
            if (!TryGetNativeCorePoint(target, out coreX, out coreY))
            {
                coreX = fx;
                coreY = fy;
            }
            float upperX = fx + targetGeometry.BodyDx * UpperProbeBodyRatio;
            float upperY = fy + targetGeometry.BodyDy * UpperProbeBodyRatio;
            float upperSide = targetGeometry.RadiusX * UpperProbeSideRatio;

            try
            {
                foreach (var other in Hud.Game.AliveMonsters)
                {
                    if (other == null || !other.IsAlive || !other.IsOnScreen || SameMonster(other, target))
                        continue;

                    float ox, oy;
                    if (!TryGetMonsterScreen(other, out ox, out oy))
                        continue;

                    ProbeGeometry otherGeometry;
                    if (!TryBuildProbeGeometry(other, ox, oy, out otherGeometry))
                        continue;

                    float otherBodyLength = (float)Math.Sqrt(
                        otherGeometry.BodyDx * otherGeometry.BodyDx
                        + otherGeometry.BodyDy * otherGeometry.BodyDy);
                    float otherCx = ox + otherGeometry.BodyDx * 0.42f;
                    float otherCy = oy + otherGeometry.BodyDy * 0.42f;
                    float otherHalfX = Math.Max(8f, otherGeometry.RadiusX * 1.10f);
                    float otherHalfY = Math.Max(14f, otherBodyLength * 0.55f + otherGeometry.RadiusY);

                    float relx = otherCx - targetCx;
                    float rely = otherCy - targetCy;
                    float combinedX = targetHalfX + otherHalfX;
                    float combinedY = targetHalfY + otherHalfY;
                    float overlapX = combinedX - Math.Abs(relx);
                    float overlapY = combinedY - Math.Abs(rely);
                    bool bigTrash = IsLargeOccludingTrash(other);
                    float padding = bigTrash ? 0.30f : 0.18f;
                    float horizontalOverlap = ClampFloat(
                        (overlapX + targetHalfX * padding) / Math.Max(1f, combinedX + targetHalfX * padding),
                        0f,
                        1f);
                    float verticalOverlap = ClampFloat(
                        (overlapY + targetHalfY * padding) / Math.Max(1f, combinedY + targetHalfY * padding),
                        0f,
                        1f);
                    float projectedOverlap = horizontalOverlap * verticalOverlap;
                    if (projectedOverlap <= 0f)
                        continue;

                    float weight = GetAdaptiveBlockerWeight(other);
                    _solverCoreRisk += ProjectedProbeOverlap(coreX, coreY, otherCx, otherCy, otherHalfX, otherHalfY) * weight;
                    _solverUpperLeftRisk += ProjectedProbeOverlap(upperX - upperSide, upperY, otherCx, otherCy, otherHalfX, otherHalfY) * weight;
                    _solverUpperRightRisk += ProjectedProbeOverlap(upperX + upperSide, upperY, otherCx, otherCy, otherHalfX, otherHalfY) * weight;
                    float occ = (0.30f + projectedOverlap * 1.70f) * weight;
                    float horizontalBias = ClampFloat(relx / Math.Max(1f, combinedX), -1f, 1f);
                    float verticalBias = ClampFloat(rely / Math.Max(1f, combinedY), -1f, 1f);
                    float leftShare = (1f - horizontalBias) * 0.50f;
                    float rightShare = 1f - leftShare;
                    float upShare = (1f - verticalBias) * 0.50f;
                    float downShare = 1f - upShare;

                    _solverOccLeft += occ * leftShare;
                    _solverOccRight += occ * rightShare;
                    _solverOccUp += occ * upShare;
                    _solverOccDown += occ * downShare;

                    if (bigTrash)
                    {
                        float bigOcc = occ * 1.10f;
                        _solverBigLeft += bigOcc * leftShare;
                        _solverBigRight += bigOcc * rightShare;
                        _solverBigUp += bigOcc * upShare;
                        _solverBigDown += bigOcc * downShare;
                    }

                    _solverBlockerCx += otherCx * occ;
                    _solverBlockerCy += otherCy * occ;
                    _solverBlockerWeightTotal += occ;
                    _solverBlockerCount++;
                }
            }
            catch { }

            if (_solverBlockerWeightTotal > 0.01f)
            {
                _solverBlockerCx /= _solverBlockerWeightTotal;
                _solverBlockerCy /= _solverBlockerWeightTotal;
            }
        }

        private static float ProjectedProbeOverlap(float x, float y, float cx, float cy, float halfX, float halfY)
        {
            // Elliptical projected-body approximation, not a selectable-mesh claim.
            float dx = (x - cx) / Math.Max(1f, halfX);
            float dy = (y - cy) / Math.Max(1f, halfY);
            return Math.Max(0f, 1f - dx * dx - dy * dy);
        }

        private float GetAdaptiveBlockerWeight(IMonster blocker)
        {
            if (blocker == null) return 1f;

            float weight = 1f;
            if (IsLeader(blocker) || IsEliteMinionLike(blocker)) weight += 0.65f;
            if (IsLargeOccludingTrash(blocker)) weight += 0.95f;

            float rb = 0f;
            try { rb = (float)blocker.RadiusBottom; } catch { }
            if (rb > 0f)
            {
                float body = Math.Max(0f, Math.Min(1.25f, (rb / BaselineRadiusBottom) - 0.95f));
                weight += body * 0.55f;
            }

            double prog = 0d;
            try { prog = blocker.SnoMonster != null ? blocker.SnoMonster.RiftProgression : 0d; } catch { }
            if (prog >= 0.80d) weight += 0.18f;

            return weight;
        }

        private bool IsLargeOccludingTrash(IMonster monster)
        {
            if (monster == null || IsLeader(monster) || IsEliteMinionLike(monster))
                return false;

            float rb = 0f;
            try { rb = (float)monster.RadiusBottom; } catch { }
            if (rb >= BaselineRadiusBottom * 1.35f)
                return true;

            double prog = 0d;
            try { prog = monster.SnoMonster != null ? monster.SnoMonster.RiftProgression : 0d; } catch { }
            if (prog >= BigTrashMinRiftProgression)
                return true;

            try
            {
                string name = monster.SnoMonster != null ? monster.SnoMonster.NameEnglish : string.Empty;
                return !string.IsNullOrEmpty(name)
                    && (name.IndexOf("Grotesque", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Mallet", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Executioner", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Punisher", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            catch { return false; }
        }

        private bool TryGetMonsterScreen(IMonster monster, out float x, out float y)
        {
            x = 0f;
            y = 0f;

            try
            {
                bool raw=_spaceActive && !monster.IsOnScreen && (IsLeader(monster) || monster.Rarity==ActorRarity.Boss);
                var sc=raw ? monster.FloorCoordinate.ToScreenCoordinate(true,true) : monster.ScreenCoordinate;
                if (raw && (sc==null || !IsAutoSnapHoverPoint(sc.X,sc.Y))) return false;
                if (sc != null)
                {
                    x = sc.X;
                    y = sc.Y;
                    return true;
                }
            }
            catch { }

            try
            {
                var sc = monster.FloorCoordinate.ToScreenCoordinate();
                if (sc != null)
                {
                    x = sc.X;
                    y = sc.Y;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void LearnHoverProfile(IMonster monster, float dx, float dy)
        {
            if (monster == null || Math.Abs(dx) > 260f || Math.Abs(dy) > 260f)
                return;

            uint sno = GetMonsterSno(monster);
            if (sno == 0u)
                return;

            float x, y;
            if (!TryGetMonsterScreen(monster, out x, out y))
                return;

            ProbeGeometry geometry;
            if (!TryBuildProbeGeometry(monster, x, y, out geometry))
                return;

            float bodyRatio, sideRatio;
            if (!TryMeasureBodyProbe(geometry, dx, dy, out bodyRatio, out sideRatio))
                return;

            // Ignore distant overlap samples that do not describe a repeatable body point.
            if (bodyRatio < -1.55f || bodyRatio > 1.65f || Math.Abs(sideRatio) > 2.10f)
                return;

            LearnedHoverProfile profile;
            if (!_learnedHoverProfiles.TryGetValue(sno, out profile))
                profile = new LearnedHoverProfile();

            if (profile.Samples <= 0)
            {
                profile.BodyRatio = bodyRatio;
                profile.SideRatio = sideRatio;
            }
            else
            {
                float bodyDelta = ClampFloat(bodyRatio - profile.BodyRatio, -0.45f, 0.45f);
                float sideDelta = ClampFloat(sideRatio - profile.SideRatio, -0.45f, 0.45f);
                float weight = profile.Samples < 4 ? 0.32f : 0.18f;
                profile.BodyRatio += bodyDelta * weight;
                profile.SideRatio += sideDelta * weight;
            }

            profile.Samples = Math.Min(1000, profile.Samples + 1);
            _learnedHoverProfiles[sno] = profile;

            if (_learnedHoverProfiles.Count > LearnedHoverProfileCapacity)
            {
                uint remove = 0u;
                int fewest = int.MaxValue;
                foreach (var pair in _learnedHoverProfiles)
                {
                    if (pair.Key == sno) continue;
                    if (pair.Value.Samples < fewest)
                    {
                        fewest = pair.Value.Samples;
                        remove = pair.Key;
                    }
                }
                if (remove != 0u)
                    _learnedHoverProfiles.Remove(remove);
            }
        }

        private bool TryGetLearnedHoverOffset(IMonster monster, ProbeGeometry geometry, out float dx, out float dy)
        {
            dx = 0f;
            dy = 0f;

            uint sno = GetMonsterSno(monster);
            LearnedHoverProfile profile;
            if (sno == 0u || !_learnedHoverProfiles.TryGetValue(sno, out profile) || profile.Samples <= 0)
                return false;

            GetBodyProbeOffset(geometry, profile.BodyRatio, profile.SideRatio, out dx, out dy);
            return Math.Abs(dx) <= 260f && Math.Abs(dy) <= 260f;
        }

        private uint GetMonsterSno(IMonster monster)
        {
            try { return monster != null && monster.SnoMonster != null ? monster.SnoMonster.Sno : 0u; }
            catch { return 0u; }
        }

        private bool TryBuildProbeGeometry(IMonster monster, float nativeX, float nativeY, out ProbeGeometry geometry)
        {
            geometry = new ProbeGeometry();

            float floorX = nativeX;
            float floorY = nativeY;
            bool haveFloor = false;
            try
            {
                IScreenCoordinate floor = monster != null && monster.FloorCoordinate != null
                    ? monster.FloorCoordinate.ToScreenCoordinate(true, true)
                    : null;
                if (floor != null)
                {
                    floorX = floor.X;
                    floorY = floor.Y;
                    haveFloor = true;
                }
            }
            catch { }

            float radiusX = 0f;
            float radiusY = 0f;
            if (haveFloor)
                ProjectGroundRadius(monster, floorX, floorY, out radiusX, out radiusY);

            float bodyDx = floorX - nativeX;
            float bodyDy = floorY - nativeY;
            float bodyLength = (float)Math.Sqrt(bodyDx * bodyDx + bodyDy * bodyDy);
            if (bodyLength < 14f)
            {
                bodyDx = 0f;
                bodyDy = Math.Max(28f, radiusY * 2.4f);
            }

            geometry.BodyDx = bodyDx;
            geometry.BodyDy = bodyDy;
            geometry.RadiusX = Math.Max(8f, radiusX);
            geometry.RadiusY = Math.Max(6f, radiusY);
            return true;
        }

        private void ProjectGroundRadius(IMonster monster, float floorX, float floorY, out float radiusX, out float radiusY)
        {
            radiusX = 0f;
            radiusY = 0f;

            try
            {
                if (monster == null || monster.FloorCoordinate == null)
                    return;

                float radius = monster.RadiusBottom;
                if (radius <= 0f)
                    radius = BaselineRadiusBottom;

                IWorldCoordinate[] points =
                {
                    monster.FloorCoordinate.Offset(radius, 0f, 0f),
                    monster.FloorCoordinate.Offset(-radius, 0f, 0f),
                    monster.FloorCoordinate.Offset(0f, radius, 0f),
                    monster.FloorCoordinate.Offset(0f, -radius, 0f)
                };

                for (int i = 0; i < points.Length; i++)
                {
                    IScreenCoordinate screen = points[i] != null ? points[i].ToScreenCoordinate(true, true) : null;
                    if (screen == null)
                        continue;

                    radiusX = Math.Max(radiusX, Math.Abs(screen.X - floorX));
                    radiusY = Math.Max(radiusY, Math.Abs(screen.Y - floorY));
                }
            }
            catch { }

            if (radiusX <= 0f)
                radiusX = Math.Max(8f, GetSafeRadiusBottom(monster) * 8f);
            if (radiusY <= 0f)
                radiusY = Math.Max(6f, GetSafeRadiusBottom(monster) * 4f);
        }

        private float GetSafeRadiusBottom(IMonster monster)
        {
            try { return monster != null && monster.RadiusBottom > 0f ? monster.RadiusBottom : BaselineRadiusBottom; }
            catch { return BaselineRadiusBottom; }
        }

        private bool TryMeasureBodyProbe(ProbeGeometry geometry, float dx, float dy, out float bodyRatio, out float sideRatio)
        {
            bodyRatio = 0f;
            sideRatio = 0f;
            // Invert GetBodyProbeOffset exactly. A dot-product projection incorrectly
            // folds horizontal side offsets into height when the body axis is tilted.
            if (Math.Abs(geometry.BodyDy) < 1f)
                return false;
            bodyRatio = dy / geometry.BodyDy;
            sideRatio = (dx - geometry.BodyDx * bodyRatio) / Math.Max(8f, geometry.RadiusX);
            return true;
        }

        private void RememberPendingPulseHover(uint acd, float dx, float dy, int tick)
        {
            if (acd == 0)
                return;

            _pendingPulseHoverAcdId = acd;
            _pendingPulseHoverDx = dx;
            _pendingPulseHoverDy = dy;
            _pendingPulseHoverUntilTick = tick + PendingPulseHoverTicks;
        }

        private IMonster GetPendingPulseHoverTarget(int tick)
        {
            if (_pulseActive || _pendingPulseHoverAcdId == 0)
                return null;

            if (tick > _pendingPulseHoverUntilTick)
            {
                ClearPendingPulseHover();
                return null;
            }

            IMonster target = FindAliveMonsterByAcdId(_pendingPulseHoverAcdId);
            if (!IsAliveTarget(target) || !IsWithinPestilenceTargetRange(target)
                || !IsOpportunisticHoverPriorityAllowed(target, tick))
            {
                ClearPendingPulseHover();
                return null;
            }

            RememberCachedHoverPoint(
                target,
                _pendingPulseHoverAcdId,
                _pendingPulseHoverDx,
                _pendingPulseHoverDy,
                tick,
                PendingPulseHoverTicks,
                8);
            return target;
        }

        private void ClearPendingPulseHover()
        {
            _pendingPulseHoverAcdId = 0;
            _pendingPulseHoverDx = 0f;
            _pendingPulseHoverDy = 0f;
            _pendingPulseHoverUntilTick = 0;
        }

        private void RememberVerifiedHoverPoint(uint acd, float screenX, float screenY, int tick)
        {
            if (acd == 0 || !IsAutoSnapHoverPoint(screenX, screenY))
                return;

            _verifiedHoverAcdId = acd;
            _verifiedHoverScreenX = screenX;
            _verifiedHoverScreenY = screenY;
            _verifiedHoverHasTargetAnchor = false;
            _verifiedHoverTargetScreenX = 0f;
            _verifiedHoverTargetScreenY = 0f;
            _verifiedHoverBodyRatio = 0f;
            _verifiedHoverSideRatio = 0f;
            _verifiedHoverHasBodyPoint = false;

            IMonster target = FindAliveMonsterByAcdId(acd);
            float targetX, targetY;
            if (IsAliveTarget(target) && TryGetMonsterScreen(target, out targetX, out targetY))
            {
                _verifiedHoverTargetScreenX = targetX;
                _verifiedHoverTargetScreenY = targetY;
                _verifiedHoverHasTargetAnchor = true;

                ProbeGeometry geometry;
                float bodyRatio, sideRatio;
                if (TryBuildProbeGeometry(target, targetX, targetY, out geometry)
                    && TryMeasureBodyProbe(
                        geometry,
                        screenX - targetX,
                        screenY - targetY,
                        out bodyRatio,
                        out sideRatio)
                    && bodyRatio >= -1.55f && bodyRatio <= 1.65f && Math.Abs(sideRatio) <= 2.10f)
                {
                    _verifiedHoverBodyRatio = bodyRatio;
                    _verifiedHoverSideRatio = sideRatio;
                    _verifiedHoverHasBodyPoint = true;
                }
            }

            _verifiedHoverUntilTick = tick + VerifiedHoverHoldTicks;
            _verifiedHoverLastTryTick = 0;
            _verifiedHoverRetryCount = 0;
        }

        private bool TryMoveVerifiedHoverPoint(uint acd, int tick)
        {
            if (acd == 0 || _verifiedHoverAcdId != acd)
                return false;
            if (tick > _verifiedHoverUntilTick || _verifiedHoverRetryCount >= VerifiedHoverMaxRetries)
            {
                ClearVerifiedHoverPoint();
                return false;
            }
            IMonster target = FindAliveMonsterByAcdId(acd);
            float targetX, targetY, pointX, pointY;
            if (!IsAliveTarget(target) || !IsWithinPestilenceTargetRange(target)
                || !TryGetMonsterScreen(target, out targetX, out targetY)
                || !TryProjectVerifiedHoverPoint(target, targetX, targetY, out pointX, out pointY))
            {
                ClearVerifiedHoverPoint();
                return false;
            }
            if (_verifiedHoverLastTryTick > 0
                && tick - _verifiedHoverLastTryTick < VerifiedHoverRetryIntervalTicks)
                return true;
            _verifiedHoverLastTryTick = tick;
            _verifiedHoverRetryCount++;
            if (!SafeMouseMove(pointX, pointY, tick, acd))
                return false;
            _lastMouseMoveTick = tick;
            return true;
        }

        private bool TryProjectVerifiedHoverPoint(IMonster target, float x, float y, out float pointX, out float pointY)
        {
            pointX = _verifiedHoverScreenX;
            pointY = _verifiedHoverScreenY;
            ProbeGeometry geometry;
            float dx, dy;
            if (_verifiedHoverHasBodyPoint && TryBuildProbeGeometry(target, x, y, out geometry))
            {
                GetBodyProbeOffset(geometry, _verifiedHoverBodyRatio, _verifiedHoverSideRatio, out dx, out dy);
                pointX = x + dx;
                pointY = y + dy;
            }
            else if (_verifiedHoverHasTargetAnchor)
            {
                pointX = x + (_verifiedHoverScreenX - _verifiedHoverTargetScreenX);
                pointY = y + (_verifiedHoverScreenY - _verifiedHoverTargetScreenY);
            }
            return IsAutoSnapHoverPoint(pointX, pointY);
        }

        private bool TryTrackVerifiedHoverPoint(IMonster target, float x, float y, uint acd, int tick)
        {
            float pointX, pointY;
            if (_verifiedHoverAcdId != acd || tick > _verifiedHoverUntilTick
                || !TryProjectVerifiedHoverPoint(target, x, y, out pointX, out pointY))
                return false;
            // SelectedMonster2 confirmed the previous position. Translate the saved
            // body point using the target's current native world-to-screen geometry.
            RegisterHoverSuccess(acd, tick, pointX - x, pointY - y, _lastSnapAttemptBin);
            ClearBadHoverState(acd);
            _verifiedHoverUntilTick = tick + VerifiedHoverHoldTicks;
            _verifiedHoverLastTryTick = 0;
            _verifiedHoverRetryCount = 0;
            // A confirmed hit outranks small projection changes. Follow meaningful movement only.
            if (!IsCursorAtPoint(pointX, pointY, 36f)
                && SafeMouseMove(pointX, pointY, tick, acd))
            {
                _lastTrackedHoverTick = tick;
                _lastMouseMoveTick = tick;
            }
            return true;
        }

        private bool TryGetNativeCorePoint(IMonster target, out float x, out float y)
        {
            x = y = 0f;
            try
            {
                if (target == null || target.FloorCoordinate == null)
                    return false;
                var point = target.FloorCoordinate.ToScreenCoordinate(true, true);
                if (point == null)
                    return false;
                x = point.X;
                y = point.Y;
                return IsAutoSnapHoverPoint(x, y);
            }
            catch { return false; }
        }



        private void ClearVerifiedHoverPoint()
        {
            _verifiedHoverAcdId = 0;
            _verifiedHoverScreenX = 0f;
            _verifiedHoverScreenY = 0f;
            _verifiedHoverTargetScreenX = 0f;
            _verifiedHoverTargetScreenY = 0f;
            _verifiedHoverHasTargetAnchor = false;
            _verifiedHoverBodyRatio = 0f;
            _verifiedHoverSideRatio = 0f;
            _verifiedHoverHasBodyPoint = false;
            _verifiedHoverUntilTick = 0;
            _verifiedHoverLastTryTick = 0;
            _verifiedHoverRetryCount = 0;
        }

        private void ResetRecentProbePoints()
        {
            _probeHistoryAcdId = 0;
            _probeSweepPass = 0;
            _recentProbePointNext = 0;
            Array.Clear(_recentProbeBodyRatio, 0, _recentProbeBodyRatio.Length);
            Array.Clear(_recentProbeSideRatio, 0, _recentProbeSideRatio.Length);
            Array.Clear(_recentProbePointTick, 0, _recentProbePointTick.Length);
        }

        private bool WasRecentProbePoint(float x, float y, int tick)
        {
            float body, side;
            if (!TryMeasureCurrentProbePoint(x, y, out body, out side))
                return false;

            for (int i = 0; i < RecentProbePointCapacity; i++)
            {
                int age = _recentProbePointTick[i] > 0 ? tick - _recentProbePointTick[i] : int.MaxValue;
                if (age < 0 || age > RecentProbePointAvoidTicks)
                    continue;

                // Reproject remembered regions so camera/target motion does not
                // turn the same failed body point into an apparently new probe.
                float bodyDelta = _recentProbeBodyRatio[i] - body;
                float dx = _probeBodyDx * bodyDelta + _probeRadiusX * (_recentProbeSideRatio[i] - side);
                float dy = _probeBodyDy * bodyDelta;
                if (dx * dx + dy * dy <= RecentProbePointAvoidPxSq)
                    return true;
            }
            return false;
        }

        private bool TryMeasureCurrentProbePoint(float x, float y, out float body, out float side)
        {
            body = side = 0f;
            if (Math.Abs(_probeBodyDy) < 1f || _probeRadiusX < 1f)
                return false;
            body = (y - _probeOriginY) / _probeBodyDy;
            side = (x - _probeOriginX - _probeBodyDx * body) / _probeRadiusX;
            return true;
        }

        private void RecordRecentProbePoint(float x, float y, int tick)
        {
            float body, side;
            if (!TryMeasureCurrentProbePoint(x, y, out body, out side))
                return;
            int index = _recentProbePointNext++ % RecentProbePointCapacity;
            _recentProbeBodyRatio[index] = body;
            _recentProbeSideRatio[index] = side;
            _recentProbePointTick[index] = tick;
        }

        private struct ProbeGeometry
        {
            public float BodyDx;
            public float BodyDy;
            public float RadiusX;
            public float RadiusY;
        }

        private sealed class LearnedHoverProfile
        {
            public float BodyRatio;
            public float SideRatio;
            public int Samples;
        }

        private int GetProbeZone(IMonster monster, float dx, float dy)
        {
            float rb = 0f;
            try { rb = monster != null ? (float)monster.RadiusBottom : 0f; } catch { }
            if (rb <= 0f) rb = BaselineRadiusBottom;
            float scale = Math.Max(0.5f, Math.Min(rb / BaselineRadiusBottom, 3.0f));
            float headLowY = -(BaseHeadPx * 0.84f * scale);
            float chestTopY = -(BaseChestPx * scale);
            float abdomenY = -(BaseAbdomenPx * scale);
            float torsoMidY = (chestTopY + abdomenY) * 0.5f;
            return GetProbeZone(dx, dy, scale, torsoMidY, headLowY);
        }

        private int GetProbeZone(float dx, float dy, float scale, float torsoMidY, float headLowY)
        {
            float centerHalfX = Math.Max(8f, BaseShoulderXPx * 0.42f * scale);
            int col = dx < -centerHalfX ? 0 : (dx > centerHalfX ? 2 : 1);

            float topCut = (headLowY + torsoMidY) * 0.5f;
            float bottomCut = torsoMidY + Math.Max(6f, BaseAbdomenPx * 0.42f * scale);
            int row = dy <= topCut ? 0 : (dy >= bottomCut ? 2 : 1);

            return row * 3 + col;
        }

        private bool IsCursorAtPoint(float x, float y, float toleranceSq)
        {
            try
            {
                float dx = Hud.Window.CursorX - x;
                float dy = Hud.Window.CursorY - y;
                return dx * dx + dy * dy <= toleranceSq;
            }
            catch { return false; }
        }

        private bool SafeMouseMove(float x, float y, int tick, uint acd)
        {
            try
            {
                float w = Hud.Window.Size.Width;
                float h = Hud.Window.Size.Height;

                if (w <= 0f) w = 1920f;
                if (h <= 0f) h = 1080f;

                if (x < 0f) x = 0f;
                if (y < 0f) y = 0f;
                if (x > w - 1f) x = w - 1f;
                if (y > h - 1f) y = h - 1f;

                if (!IsAutoSnapHoverPoint(x, y) || _movementEscapeLatched)
                    return false;

                if (IsManualCursorOverrideActive(tick))
                    return false;

                if (tick <= _movementDisengageUntilTick)
                    return false;

                int targetX = (int)Math.Round((double)x);
                int targetY = (int)Math.Round((double)y);
                if (_spaceActive && _castingLance && IsInsideSiphonClickDangerUi(targetX, targetY)) return false;
                if (!IsCursorAtPoint(targetX, targetY, CursorNoOpTolerancePxSq))
                {
                    BeginCursorOwnershipIfNeeded(tick);
                    if (!SetCursorPosClient(targetX, targetY))
                        return false;
                    _lastPluginCursorX = targetX;
                    _lastPluginCursorY = targetY;
                    _lastPluginCursorMoveTick = tick;
                    _cursorWasMovedByPlugin = true;
                }
                // Aim permission is not native hover confirmation for Siphon.
                if (_spaceActive || ManualAim(tick))
                {
                    _lanceAimAcd = acd;
                    _lanceAimTick = tick;
                    _lanceAimX = targetX;
                    _lanceAimY = targetY;
                }
                return true;
            }
            catch { return false; }
        }

        private void BeginCursorOwnershipIfNeeded(int tick)
        {
            if (_cursorOwned)
                return;

            _cursorOwned = true;
            _cursorWasMovedByPlugin = false;
            _engageStartTick = tick;

            if (_cursorRestoreSuppressedForEngagement)
            {
                _haveSavedCursor = false;
                return;
            }

            try
            {
                _savedCursorX = Hud.Window.CursorX;
                _savedCursorY = Hud.Window.CursorY;
                _haveSavedCursor = true;
            }
            catch
            {
                _savedCursorX = 0f;
                _savedCursorY = 0f;
                _haveSavedCursor = false;
            }
        }

        private void TrackCursorRestoreTargetSegment(IMonster target, int tick)
        {
            if (!RestoreCursorOnReleaseOrMove || target == null)
                return;

            uint acd = GetMonsterAcdId(target);
            if (acd == 0)
                return;

            _cursorRestoreSegmentTargetAcdId = acd;

            // Retargeting during one physical press never overwrites the user's
            // original pre-press cursor anchor. A dead locked target separately
            // captures its final cursor point and forces restoration on release.
            if (!_forceCursorRestoreOnRelease)
                _cursorRestoreSegmentLongHoldEligible = IsBossLike(target) || IsLeader(target) || IsEliteMinionLike(target);
        }

        private bool TryRestoreCursorImmediately(int tick)
        {
            if (!RestoreCursorOnReleaseOrMove || !_cursorOwned || !_cursorWasMovedByPlugin || !_haveSavedCursor)
            {
                ReleaseCursorOwnershipWithoutRestore();
                return false;
            }

            int engagedTicks = _engageStartTick > 0
                ? Math.Max(0, tick - _engageStartTick)
                : int.MaxValue;

            // Long-hold parking is valid only while the elite-like engagement that
            // earned it survived. Target death cancels parking and forces restore.
            if (!_forceCursorRestoreOnRelease
                && _cursorRestoreSegmentLongHoldEligible
                && engagedTicks > CursorRestoreShortEngageTicks)
            {
                ReleaseCursorOwnershipWithoutRestore();
                return false;
            }

            float targetX = _savedCursorX;
            float targetY = _savedCursorY;
            bool restored = false;

            try
            {
                float dx = targetX - Hud.Window.CursorX;
                float dy = targetY - Hud.Window.CursorY;
                if (dx * dx + dy * dy >= CursorRestoreMinMovePxSq
                    && Hud.Window.IsForeground
                    && IsCursorRestorePoint(targetX, targetY))
                {
                    restored = SetCursorPosClient(
                        (int)Math.Round((double)targetX),
                        (int)Math.Round((double)targetY));
                }
            }
            catch { }

            ReleaseCursorOwnershipWithoutRestore();
            return restored;
        }

        private void RefreshCursorRestoreWindowForFreshEngagement(int tick)
        {
            if (!RestoreCursorOnReleaseOrMove)
                return;

            // Every physical press is independent. This is normally reset by the
            // preceding release; the assignment also protects rapid edge sampling.
            if (_cursorOwned && _cursorWasMovedByPlugin && _haveSavedCursor)
                _engageStartTick = tick;
        }

        private void SuppressCursorRestoreForEngagement()
        {
            _cursorRestoreSuppressedForEngagement = true;
            ReleaseCursorOwnershipWithoutRestore();
        }

        private void ReleaseCursorOwnershipWithoutRestore()
        {
            _lanceAimAcd = 0;
            _cursorOwned = false;
            _cursorWasMovedByPlugin = false;
            _haveSavedCursor = false;
            _engageStartTick = 0;
            _cursorRestoreSegmentTargetAcdId = 0;
            _cursorRestoreSegmentLongHoldEligible = false;
            _forceCursorRestoreOnRelease = false;
        }

        private bool SetCursorPosClient(int x, int y)
        {
            _lanceAimAcd = 0;
            try
            {
                long screenX = (long)x + Hud.Window.Offset.X;
                long screenY = (long)y + Hud.Window.Offset.Y;
                if (screenX < int.MinValue || screenX > int.MaxValue || screenY < int.MinValue || screenY > int.MaxValue)
                    return false;
                return SetCursorPos((int)screenX, (int)screenY);
            }
            catch { return false; }
        }

        private bool IsInsideGameWindow(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                return x >= 0f && y >= 0f && x < Hud.Window.Size.Width && y < Hud.Window.Size.Height;
            }
            catch { return false; }
        }

        private bool IsAutoSnapHoverPoint(float x, float y)
        {
            // Hover movement is allowed only while Corpse Lance is physically held.
            return IsInsideGameWindow(x, y);
        }

        private bool IsCursorRestorePoint(float x, float y)
        {
            return IsInsideGameWindow(x, y);
        }

        private bool IsInsidePlayerPortraitFace(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Game == null || Hud.Game.Players == null)
                    return false;

                foreach (var player in Hud.Game.Players)
                {
                    try
                    {
                        if (player == null || !player.IsInGame)
                            continue;

                        var ui = player.PortraitUiElement;
                        if (ui == null || !ui.Visible)
                            continue;

                        RectangleF r = ui.Rectangle;
                        if (r.Width <= 0f || r.Height <= 0f)
                            continue;

                        if (x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom)
                            return true;
                    }
                    catch { }
                }

                return false;
            }
            catch { return false; }
        }


        private void RegisterClickDangerUiElements()
        {
            _clickDangerUiElements.Clear();

            RegisterClickDangerUiElement("Root.NormalLayer.Paragon_main.LayoutRoot.ParagonPointSelect");
            RegisterClickDangerUiElement("Root.NormalLayer.game_notify_dialog_backgroundScreen.dialog_new_paragon_button");
            RegisterClickDangerUiElement("Root.NormalLayer.SkillPane_main.LayoutRoot.SkillsList");
            RegisterClickDangerUiElement("Root.TopLayer.follower_swap");
            RegisterClickDangerUiElement("Root.NormalLayer.BattleNetProfile_main.LayoutRoot.OverlayContainer");
            RegisterClickDangerUiElement("Root.NormalLayer.BattleNetLeaderboard_main.LayoutRoot.OverlayContainer");
            RegisterClickDangerUiElement("Root.NormalLayer.BattleNetAchievements_main.LayoutRoot.OverlayContainer");
            RegisterClickDangerUiElement("Root.NormalLayer.BattleNetStore_main.LayoutRoot.OverlayContainer");
            RegisterClickDangerUiElement("Root.NormalLayer.gamemenu_dialog.gamemenu_bkgrnd.button_resumeGame");
            RegisterClickDangerUiElement("Root.NormalLayer.Guild_main.LayoutRoot.OverlayContainer");
            RegisterClickDangerUiElement("Root.TopLayer.BattleNetSocialDialogs_main.LayoutRoot.DialogWriteNote.DialogWriteNoteTitle");
            RegisterClickDangerUiElement("Root.NormalLayer.chatentry_dialog_backgroundScreen.chatentry_content.chat_editline");
        }

        private void RegisterClickDangerUiElement(string path)
        {
            try
            {
                IUiElement element = Hud.Render.RegisterUiElement(path, null, null);
                if (element != null)
                    _clickDangerUiElements.Add(element);
            }
            catch { }
        }

        private bool IsMouseSiphonAction()
        {
            return _siphonKey == ActionKey.LeftSkill || _siphonKey == ActionKey.RightSkill;
        }

        private bool IsCursorOverClickDangerUi()
        {
            try
            {
                if (Hud == null || Hud.Window == null)
                    return true;

                int x = (int)Math.Round((double)Hud.Window.CursorX);
                int y = (int)Math.Round((double)Hud.Window.CursorY);

                return IsInsideSiphonClickDangerUi(x, y);
            }
            catch { return true; }
        }

        private bool IsCursorInsideSiphonChatCloseWatchArea()
        {
            try
            {
                if (Hud == null || Hud.Window == null)
                    return false;

                float x = (float)Hud.Window.CursorX;
                float y = (float)Hud.Window.CursorY;
                return IsInsideSiphonChatCloseWatchArea(x, y);
            }
            catch { return false; }
        }

        private bool IsInsideSiphonClickDangerUi(int x, int y)
        {
            try
            {
                if ((_spaceActive || _travelActive) && _assistMenu!=null && _assistMenu.IsAutomationLeftClickBlocked(x,y)) return true;
                if (IsInsideGlobalClickDangerGuard(x, y)) return true;
                if (IsInsideSiphonBottomCenterMenuGuard(x, y)) return true;

                if (IsInsideNativeActionUiElement(ActionKey.LeftSkill, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.RightSkill, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Skill1, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Skill2, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Skill3, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Skill4, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Heal, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.TownPortal, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Inventory, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.SkillsWindow, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.ParagonWindow, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Map, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.WaypointMap, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Social, x, y)) return true;
                if (IsInsideNativeActionUiElement(ActionKey.Close, x, y)) return true;

                try
                {
                    if (Hud.Inventory != null && IsInsideVisibleUiElement(Hud.Inventory.FollowerMainUiElement, x, y))
                        return true;
                }
                catch { }

                if (IsInsideVisibleUiElement(_chatEditLine, x, y))
                    return true;

                if (IsInsideVisibleUiElement(Hud.Render.ParagonLevelUpSplashTextUiElement, x, y))
                    return true;

                for (int i = 0; i < _clickDangerUiElements.Count; i++)
                {
                    if (IsInsideVisibleUiElement(_clickDangerUiElements[i], x, y))
                        return true;
                }
            }
            catch { return true; }

            return false;
        }

        private bool IsInsideNativeActionUiElement(ActionKey key, int x, int y)
        {
            try { return IsInsideVisibleUiElement(Hud.Render.GetPlayerSkillUiElement(key), x, y); }
            catch { return false; }
        }

        private bool IsInsideVisibleUiElement(IUiElement element, int x, int y)
        {
            try { return element != null && element.Visible && element.CoordinateInsideRectangle(x, y); }
            catch { return false; }
        }

        private bool IsInsideScaledSiphonRect(float x, float y, float left, float top, float right, float bottom)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float sx = Hud.Window.Size.Width / SiphonUiGuardReferenceWidth;
                float sy = Hud.Window.Size.Height / SiphonUiGuardReferenceHeight;
                return x >= (left * sx) && x <= (right * sx) && y >= (top * sy) && y <= (bottom * sy);
            }
            catch { return false; }
        }

        private bool IsInsideSkillbarClickGuard(float x, float y)
        {
            return IsInsideScaledSiphonRect(
                x, y,
                SkillbarClickGuardLeft,
                SkillbarClickGuardTop,
                SkillbarClickGuardRight,
                SkillbarClickGuardBottom);
        }

        private bool IsInsideGlobalClickDangerGuard(float x, float y)
        {
            try
            {
                int ix = (int)Math.Round((double)x);
                int iy = (int)Math.Round((double)y);

                if (IsInsideSkillbarClickGuard(x, y)) return true;

                if (IsInsideHudMenuDefaultButton(ix, iy)) return true;
                if (IsInsideAutoLootIndicatorButton(ix, iy)) return true;

                if (IsInsideSiphonBottomRightMenuGuard(x, y)) return true;
                if (IsInsideSiphonBottomLeftMenuGuard(x, y)) return true;
                if (IsInsideSiphonTopRightPanelGuard(x, y)) return true;
                if (IsInsideSiphonTopRightIconGuard(x, y)) return true;
                if (IsInsideSiphonSocialFlyoutGuard(x, y)) return true;
                if (IsInsideSiphonParagonPlusGuard(x, y)) return true;

                if (IsInsidePlayerPortraitFace(x, y)) return true;
                if (IsInsideSiphonTopLeftPortraitGuard(x, y)) return true;
            }
            catch { return true; }

            return false;
        }

        private bool IsInsideSiphonBottomRightMenuGuard(float x, float y)
        {
            return IsInsideScaledSiphonRect(
                x, y,
                SiphonBottomRightGuardLeft,
                SiphonBottomRightGuardTop,
                SiphonBottomRightGuardRight,
                SiphonBottomRightGuardBottom);
        }

        private bool IsInsideSiphonBottomCenterMenuGuard(float x, float y)
        {
            return false;
        }

        private bool IsInsideSiphonBottomLeftMenuGuard(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float sx = Hud.Window.Size.Width / SiphonUiGuardReferenceWidth;
                float sy = Hud.Window.Size.Height / SiphonUiGuardReferenceHeight;
                return x <= (SiphonBottomLeftGuardRight * sx) && y >= (SiphonBottomLeftGuardTop * sy);
            }
            catch { return false; }
        }

        private bool IsInsideSiphonChatCloseWatchArea(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float sx = Hud.Window.Size.Width / SiphonUiGuardReferenceWidth;
                float sy = Hud.Window.Size.Height / SiphonUiGuardReferenceHeight;
                return x <= (SiphonChatWatchRight * sx) && y >= (SiphonChatWatchTop * sy);
            }
            catch { return false; }
        }

        private bool IsInsideSiphonTopRightPanelGuard(float x, float y)
        {
            return IsInsideScaledSiphonRect(
                x, y,
                SiphonTopRightPanelGuardLeft,
                SiphonTopRightPanelGuardTop,
                SiphonTopRightPanelGuardRight,
                SiphonTopRightPanelGuardBottom);
        }

        private bool IsInsideSiphonTopRightIconGuard(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float sx = Hud.Window.Size.Width / SiphonUiGuardReferenceWidth;
                float sy = Hud.Window.Size.Height / SiphonUiGuardReferenceHeight;
                return x >= (SiphonTopRightIconGuardLeft * sx)
                    && x <= (SiphonTopRightIconGuardRight * sx)
                    && y >= (SiphonTopRightIconGuardTop * sy)
                    && y <= (SiphonTopRightIconGuardBottom * sy);
            }
            catch { return false; }
        }

        private bool IsInsideSiphonParagonPlusGuard(float x, float y)
        {
            try
            {
                bool paragonReady = false;
                try { paragonReady = Hud.Game != null && Hud.Game.Me != null && Hud.Game.Me.ParagonPointsAvailableTotal > 0; } catch { }
                try { paragonReady = paragonReady || IsUiVisible(Hud.Render.ParagonLevelUpSplashTextUiElement); } catch { }

                return paragonReady && IsInsideScaledSiphonRect(
                    x, y,
                    SiphonParagonPlusGuardLeft,
                    SiphonParagonPlusGuardTop,
                    SiphonParagonPlusGuardRight,
                    SiphonParagonPlusGuardBottom);
            }
            catch { return false; }
        }

        private bool IsInsideSiphonSocialFlyoutGuard(float x, float y)
        {
            return IsInsideScaledSiphonRect(
                x, y,
                SiphonSocialFlyoutGuardLeft,
                SiphonSocialFlyoutGuardTop,
                SiphonSocialFlyoutGuardRight,
                SiphonSocialFlyoutGuardBottom);
        }

        private bool IsInsideSiphonTopLeftPortraitGuard(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float sx = Hud.Window.Size.Width / SiphonUiGuardReferenceWidth;
                float sy = Hud.Window.Size.Height / SiphonUiGuardReferenceHeight;
                return x <= (SiphonTopLeftPortraitGuardWidth * sx) && y <= (SiphonTopLeftPortraitGuardHeight * sy);
            }
            catch { return false; }
        }

        private bool IsInsideAutoLootIndicatorButton(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float sx = Hud.Window.Size.Width / SiphonUiGuardReferenceWidth;
                float sy = Hud.Window.Size.Height / SiphonUiGuardReferenceHeight;
                float scale = Math.Min(sx, sy);
                float size = AutoLootButtonDefaultSize * scale;
                float cx = Hud.Window.Size.Width * (AutoLootButtonDefaultX / SiphonUiGuardReferenceWidth);
                float cy = Hud.Window.Size.Height * (AutoLootButtonDefaultY / SiphonUiGuardReferenceHeight);
                float half = size * 0.5f + AutoLootButtonGuardPadPx;

                return x >= cx - half && x <= cx + half && y >= cy - half && y <= cy + half;
            }
            catch { return false; }
        }

        private bool IsInsideHudMenuDefaultButton(float x, float y)
        {
            try
            {
                if (Hud == null || Hud.Window == null || Hud.Window.Size.Width <= 0 || Hud.Window.Size.Height <= 0)
                    return false;

                float sx = Hud.Window.Size.Width / HudMenuButtonReferenceWidth;
                float sy = Hud.Window.Size.Height / HudMenuButtonReferenceHeight;
                float pad = HudMenuButtonGuardPadPx;

                float left = (HudMenuButtonDefaultX * sx) - pad;
                float top = (HudMenuButtonDefaultY * sy) - pad;
                float right = ((HudMenuButtonDefaultX + HudMenuButtonDefaultSize) * sx) + pad;
                float bottom = ((HudMenuButtonDefaultY + HudMenuButtonDefaultSize) * sy) + pad;

                return x >= left && x <= right && y >= top && y <= bottom;
            }
            catch { return false; }
        }

        #endregion

        #region Input

        private bool EnsureSiphonPulseAnchor(IMonster preferredTarget, int tick)
        {
            if (!IsMouseSiphonAction())
                return true;

            if (IsManualCursorOverrideActive(tick))
                return IsCursorOnValidSiphonAnchor() && !IsCursorOverClickDangerUi();

            if (!IsCursorOverClickDangerUi() && IsCursorOnPreferredSiphonAnchor())
                return true;

            IMonster anchor = PickSiphonAnchorTarget(preferredTarget);
            if (IsAliveTarget(anchor) && TryMoveToSafeSiphonPulseTarget(anchor, tick))
                return true;

            return TryMoveToAlternateSafeSiphonPulseTarget(anchor, tick);
        }

        private bool IsCursorOnValidSiphonAnchor()
        {
            try
            {
                var selected = Hud.Game.SelectedMonster2;
                return IsValidSiphonAnchorTarget(selected, true);
            }
            catch { return false; }
        }

        private bool IsCursorOnPreferredSiphonAnchor()
        {
            try { return IsPreferredSiphonAnchorUsable(Hud.Game.SelectedMonster2); }
            catch { return false; }
        }

        private bool IsPreferredSiphonAnchorUsable(IMonster monster)
        {
            return IsValidSiphonAnchorTarget(monster, true)
                && !IsSiphonAnchorNearScreenEdge(monster);
        }

        private bool IsValidSiphonAnchorTarget(IMonster monster, bool allowTrash)
        {
            if (!IsAliveTarget(monster) || IsInvulnerable(monster) || IsIllusionOrClone(monster))
                return false;

            if (_trashMode && !DensityMob(monster)) return false;
            if (!SafeIsOnScreen(monster))
                return false;

            if (!JuggerAllowed(monster))
                return false;

            if (IsBossLike(monster) || IsLeader(monster) || IsEliteMinionLike(monster))
                return true;

            // Trash exclusion applies to Lance targeting, not to a temporary safe
            // Siphon anchor used only to build or refresh Power Shift.
            return allowTrash;
        }

        private bool IsSiphonAnchorNearScreenEdge(IMonster monster)
        {
            try
            {
                float x, y;
                if (!TryGetMonsterScreen(monster, out x, out y)
                    || Hud == null || Hud.Window == null)
                    return true;

                float width = Hud.Window.Size.Width;
                float height = Hud.Window.Size.Height;
                float scale = Math.Min(
                    width / SiphonUiGuardReferenceWidth,
                    height / SiphonUiGuardReferenceHeight);
                float margin = Math.Max(24.0f, SiphonEdgeFallbackMarginPx * scale);

                return x < margin || x > width - margin
                    || y < margin || y > height - margin;
            }
            catch { return true; }
        }

        private float GetSiphonAnchorScore(IMonster monster, IMonster preferredTarget)
        {
            float playerDistance = SafeDistance(monster);
            float score = playerDistance;

            if (IsAliveTarget(preferredTarget) && !SameMonster(monster, preferredTarget))
            {
                float preferredDistance = SafeDistance(preferredTarget);
                float focusDistance = SafeWorldDistance(monster, preferredTarget);
                score = focusDistance * 1.35f + playerDistance * 0.25f;

                // Prefer an anchor near the preserved Lance focus but slightly closer
                // to the player. Never reject the only safe on-screen target.
                if (playerDistance >= preferredDistance - 1.0f)
                    score += 18.0f + Math.Max(0.0f, playerDistance - preferredDistance);
            }

            if (IsBossLike(monster) || IsLeader(monster))
                return score - 4.0f;

            if (IsEliteMinionLike(monster))
                return score - 1.5f;

            return score + SiphonAnchorTrashPenalty;
        }

        private IMonster PickSiphonAnchorTarget(IMonster preferredTarget)
        {
            bool preferredValid = IsValidSiphonAnchorTarget(preferredTarget, true);
            if (preferredValid && !IsSiphonAnchorNearScreenEdge(preferredTarget))
                return preferredTarget;

            IMonster selected = null;
            try { selected = Hud.Game.SelectedMonster2; } catch { }
            if (IsPreferredSiphonAnchorUsable(selected))
                return selected;

            IMonster best = null;
            float bestScore = float.MaxValue;

            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (!IsValidSiphonAnchorTarget(monster, true)
                        || IsSiphonAnchorNearScreenEdge(monster))
                    {
                        continue;
                    }

                    float score = GetSiphonAnchorScore(monster, preferredTarget);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = monster;
                    }
                }
            }
            catch { }

            if (best != null)
                return best;

            // Do not skip a required build or late refresh when the far target is
            // the only legal on-screen anchor; its body-point UI guard still applies.
            if (preferredValid)
                return preferredTarget;
            return IsValidSiphonAnchorTarget(selected, true) ? selected : null;
        }

        private bool TryMoveToSafeSiphonPulseTarget(int tick)
        {
            return TryMoveToSafeSiphonPulseTarget(PickSiphonAnchorTarget(GetSafeSiphonPulseTarget()), tick);
        }

        private bool TryMoveToSafeSiphonPulseTarget(IMonster target, int tick)
        {
            float px, py;
            if (!TryGetSafeSiphonPulsePoint(target, out px, out py))
                return false;

            TrackCursorRestoreTargetSegment(target, tick);

            if (!SafeMouseMove(px, py, tick, GetMonsterAcdId(target)))
                return false;

            _lastMouseMoveTick = tick;
            return true;
        }

        private bool TryGetSafeSiphonPulsePoint(IMonster target, out float safeX, out float safeY)
        {
            safeX = 0f;
            safeY = 0f;

            try
            {
                if (!IsValidSiphonAnchorTarget(target, true))
                    return false;

                float x, y;
                if (!TryGetMonsterScreen(target, out x, out y))
                    return false;

                // Probe the confirmed target body first, then progressively higher/side points.
                // This lets a target partly covered by the skillbar remain a Siphon anchor when
                // some of its model is still outside the click-danger region.
                float[] dx = { 0f, -12f, 12f, 0f, 0f, -24f, 24f, -36f, 36f, 0f, -18f, 18f, 0f, -30f, 30f };
                float[] dy = { 0f, -8f, -8f, -18f, 12f, -12f, -12f, -24f, -24f, -36f, -44f, -44f, -60f, -68f, -68f };

                for (int i = 0; i < dx.Length; i++)
                {
                    float px = x + dx[i];
                    float py = y + dy[i];
                    if (!IsAutoSnapHoverPoint(px, py))
                        continue;

                    int ix = (int)Math.Round((double)px);
                    int iy = (int)Math.Round((double)py);
                    if (IsInsideSiphonClickDangerUi(ix, iy))
                        continue;

                    safeX = px;
                    safeY = py;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private bool TryMoveToAlternateSafeSiphonPulseTarget(IMonster excludedTarget, int tick)
        {
            IMonster best = null;
            float bestX = 0f;
            float bestY = 0f;
            float bestScore = float.MaxValue;

            try
            {
                foreach (var monster in Hud.Game.AliveMonsters)
                {
                    if (!IsValidSiphonAnchorTarget(monster, true) || SameMonster(monster, excludedTarget))
                        continue;

                    float px, py;
                    if (!TryGetSafeSiphonPulsePoint(monster, out px, out py))
                        continue;

                    float score = GetSiphonAnchorScore(monster, excludedTarget);

                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = monster;
                        bestX = px;
                        bestY = py;
                    }
                }
            }
            catch { }

            if (!IsAliveTarget(best) || !SafeMouseMove(bestX, bestY, tick, GetMonsterAcdId(best)))
                return false;

            _lastSiphonTargetAcdId = GetMonsterAcdId(best);
            _lastMouseMoveTick = tick;
            return true;
        }

        private IMonster GetSafeSiphonPulseTarget()
        {
            IMonster target = null;

            if (_lastSiphonTargetAcdId != 0)
                target = FindAliveMonsterByAcdId(_lastSiphonTargetAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            if (_lockedTargetAcdId != 0)
                target = FindAliveMonsterByAcdId(_lockedTargetAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            if (_manualJuggerLockAcdId != 0)
                target = FindAliveMonsterByAcdId(_manualJuggerLockAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            if (_stableLockAcdId != 0)
                target = FindAliveMonsterByAcdId(_stableLockAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            if (_cachedHoverAcdId != 0)
                target = FindAliveMonsterByAcdId(_cachedHoverAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            if (_lastHoverAcdId != 0)
                target = FindAliveMonsterByAcdId(_lastHoverAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            if (_reacquireAcdId != 0)
                target = FindAliveMonsterByAcdId(_reacquireAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            if (_snapPhaseAcdId != 0)
                target = FindAliveMonsterByAcdId(_snapPhaseAcdId);
            if (IsValidSiphonAnchorTarget(target, true)) return target;

            return GetManualSiphonTargetFallback();
        }

        private int GetActivePowerShiftTarget()
        {
            return ClampStackTarget(IsBuffActive(PowerPylonBuffSno) ? PowerStackTarget : NormalStackTarget);
        }

        private enum SiphonPulseRate
        {
            Channel,
            OpeningOneShot,
            RefreshOneShot,
            SafeNonBuild,
        }

        private static double WallClockElapsedMilliseconds(long startTimestamp, long endTimestamp)
        {
            if (startTimestamp <= 0 || endTimestamp <= startTimestamp)
                return 0d;

            return (endTimestamp - startTimestamp) * 1000d / Stopwatch.Frequency;
        }

        private static long WallClockTimestampAfterMilliseconds(long timestamp, int milliseconds)
        {
            if (milliseconds <= 0)
                return timestamp;

            return timestamp + (long)Math.Ceiling(Stopwatch.Frequency * (milliseconds / 1000d));
        }

        // Plugin-owned starts only. Deadlines survive retargeting, resets and key re-presses.
        private long _siphonNextDown, _earlyRefreshAfter;
        private const int SiphonSpacingMs = 400;
        private bool _manualResume;
        private bool ManualResumeWindow(long now)
        {
            // Share the early-start budget with rescue pulses. Never accelerate automatic retargets.
            return _manualResume && now<_siphonNextDown && now>=_earlyRefreshAfter &&
                WallClockElapsedMilliseconds(now,_siphonNextDown)<=SiphonSpacingMs-200 &&
                !_travelActive && (_spaceActive || _lanceWasDown) && AutoSiphonEnabled && AutoSnapEnabled;
        }
        private bool StartAllowed(long now, bool urgentRefresh)
        {
            return now >= _siphonNextDown || (urgentRefresh && now >= _earlyRefreshAfter);
        }

        private void RecordSiphonStart(long now, bool early)
        {
            _manualResume=false;
            _siphonNextDown = WallClockTimestampAfterMilliseconds(now, SiphonSpacingMs);
            _earlyRefreshAfter = Math.Max(_earlyRefreshAfter,
                WallClockTimestampAfterMilliseconds(now, early ? 2000 : 120));
        }

        private bool CanStartSiphonPulse(int tick, SiphonPulseRate pulseRate, long wallNow)
        {
            if (_pulseActive || _siphonPulseOwned || _standstillOwned || !_siphonKeyKnown || wallNow < _failedSendRetryAt
                || _siphonKey == _lanceKey || _channelReleaseTick == tick)
                return false;
            if (!StartAllowed(wallNow, pulseRate == SiphonPulseRate.RefreshOneShot) &&
                !(pulseRate==SiphonPulseRate.Channel && ManualResumeWindow(wallNow))) return false;
            if (pulseRate == SiphonPulseRate.SafeNonBuild && tick < _nextPulseTick)
                return false;
            if (pulseRate == SiphonPulseRate.Channel && wallNow < _buildRetryNotBeforeWallTimestamp)
                return false;

            return !IsActionPhysicallyDown(_siphonKey);
        }

        private bool PulseSiphon(int tick, int intervalTicks, int downTicks, SiphonPulseRate pulseRate, uint channelTarget = 0, bool core=false)
        {
            long wallNow = Stopwatch.GetTimestamp();
            // Match the channel stop rule before sending any key-down.
            if (channelTarget != 0 && IsPostTeleportSelectionStale(channelTarget,tick)) return false;
            if (!CanStartSiphonPulse(tick, pulseRate, wallNow))
                return false;

            if (IsMouseSiphonAction() && IsManualCursorOverrideActive(tick) && !IsCursorOnValidSiphonAnchor())
            {
                _nextPulseTick = tick + UiClickGuardRetryTicks;
                return false;
            }

            if (IsMouseSiphonAction() && IsCursorOverClickDangerUi())
            {
                if (channelTarget != 0 || pulseRate == SiphonPulseRate.SafeNonBuild) return false;
                if (!TryMoveToSafeSiphonPulseTarget(tick) || IsCursorOverClickDangerUi())
                {
                    _nextPulseTick = tick + UiClickGuardRetryTicks;
                    return false;
                }
            }

            bool early = wallNow < _siphonNextDown;
            bool completionProtected = pulseRate == SiphonPulseRate.OpeningOneShot
                || pulseRate == SiphonPulseRate.RefreshOneShot;
            int ackStartStacks = -1;
            float ackStartTimeLeft = 0f;
            if (completionProtected || channelTarget != 0)
            {
                int stacks;
                float timeLeft;
                if (TryGetPowerShift(out stacks, out timeLeft))
                {
                    ackStartStacks = stacks;
                    ackStartTimeLeft = timeLeft;
                }
            }

            // Only a verified direct manual channel may use the early restart after movement.
            if (early && pulseRate==SiphonPulseRate.Channel)
            {
                var hit=Hud.Game.SelectedMonster2;
                if (!ManualResumeWindow(wallNow) || core || channelTarget==0 || (_spaceActive ? (_rushInFlight || !CombatRequested() || IsPlayerRunning()) : !ManualAim(tick)) ||
                    IsBuffActive(_snoLandOfTheDead) || CorpsesAvailable(tick) ||
                    hit==null || hit.AcdId!=channelTarget || SafeDistance(hit)>50 || !ConfirmedHit(hit,tick)) return false;
            }
            else
            if (early && (pulseRate != SiphonPulseRate.RefreshOneShot || !LateRefreshAssist ||
                ackStartStacks <= 0 || !(ackStartTimeLeft > 0 && ackStartTimeLeft * 1000 <= GetActiveLateRefreshWindowMs()))) return false;

            try
            {
                ushort vk = VirtualKeyForAction(_siphonKey);
                if (vk == 0 || vk == VirtualKeyForAction(_lanceKey) || vk == ForceStandstillVirtualKey
                    || !CombatRequested() || !Hud.Window.IsForeground
                    || (core ? ((!_spaceActive && !ManualAim(tick)) || channelTarget==0 || !PointerMatchesSample() || IsCursorOverClickDangerUi()) :
                        (channelTarget!=0 && !IsActuallySelectedTarget(channelTarget))))
                    return false;
                if (!ReleaseAssistInput() || IsKeyPhysicallyDown(vk) || !BeginStandstillIfNeeded() || IsKeyPhysicallyDown(vk)
                    || !TrySendSiphon(_siphonKey, vk, false))
                {
                    ReleaseStandstillIfOwned();
                    _failedSendRetryAt = WallClockTimestampAfterMilliseconds(wallNow, FailedSendRetryMs);
                    return false;
                }
                _ownedSiphonAction = _siphonKey;
                _ownedSiphonVk = vk;
                _siphonPulseOwned = true;
                bool mobilityRefresh = _spaceActive && pulseRate==SiphonPulseRate.RefreshOneShot &&
                    (_landingUntil!=0 || _rushRefreshTurn || tick<_rushRefreshUntil);
                _resumeSiphonUntil = _landingUntil = 0;
                _pulseActive = true;
                wallNow = Stopwatch.GetTimestamp();
                RecordSiphonStart(wallNow,early);
                _pulseStartedWallTimestamp = wallNow;
                _openingOwned = pulseRate == SiphonPulseRate.OpeningOneShot;
            InitChannelState(channelTarget,core,tick,wallNow,ackStartStacks,ackStartTimeLeft);
            if (pulseRate==SiphonPulseRate.RefreshOneShot)
                _pulseAnchor=GetMonsterAcdId(Hud.Game.SelectedMonster2);
            _nextPulseTick = channelTarget != 0 ? 0 : tick + Math.Max(1, intervalTicks);
                _siphonAssistUntilTick = Math.Max(_siphonAssistUntilTick, tick + SiphonAssistPauseTicks);
                if (IsMouseSiphonAction())
                {
                    _lastOwnedMouseSiphonPulseTick = tick;
                    if (IsCursorInsideSiphonChatCloseWatchArea())
                        _lastOwnedChatRiskPulseTick = tick;
                }

                _pulseDownUntilTick = tick + Math.Max(1, downTicks);
                _pulseMinimumDownWallTimeMs = pulseRate == SiphonPulseRate.OpeningOneShot
                    ? OpeningPulseMinDownWallTimeMs
                    : pulseRate == SiphonPulseRate.RefreshOneShot || pulseRate == SiphonPulseRate.SafeNonBuild
                        ? RefreshPulseMinDownWallTimeMs
                        : 0;
                _pulseAckDeadlineWallTimestamp = completionProtected
                    ? WallClockTimestampAfterMilliseconds(wallNow, !early ? OneShotAckTimeoutMs :
                        mobilityRefresh ? Math.Min(300,150+Math.Max(0,(int)Hud.Game.CurrentLatency)/2) : 150)
                    : 0;
                _pulseAckStartStacks = ackStartStacks;
                _pulseAckStartTimeLeft = ackStartTimeLeft;

                return true;
            }
            catch
            {
                StopPulseNow();
                return false;
            }
        }

        private bool _openingOwned;

        private void InitChannelState(uint channelTarget,bool core,int tick,long wallNow,int ackStartStacks,float ackStartTimeLeft)
        {
            _channelTarget = channelTarget;
                _coreChannel=core;
                _coreProbeStep=0;
                _probeBody=0;
                if (_spaceActive && channelTarget!=0 && MovementLeader(_spaceLeader) &&
                    _spaceLeader.AcdId==channelTarget && (_engagedEliteAcd==0 || _engagedEliteAcd==channelTarget ||
                    channelTarget==_remoteSiphonTargetAcdId)) RememberEngagedElite(_spaceLeader,tick);
                _pulseAnchor = channelTarget;
                if (channelTarget != 0)
                {
                    _lastSiphonTargetAcdId = channelTarget;
                    _channelPriorityTick = tick + ChannelPriorityTicks;
                    _channelCursorX = Hud.Window.CursorX;
                    _channelCursorY = Hud.Window.CursorY;
                    _channelLastGain = wallNow;
                    _channelSeconds = ackStartTimeLeft;
                    _buildChannelBestStacks = Math.Max(0, ackStartStacks);
                }
            }

        // Keep the already acknowledged key down. Never synthesize a second press here.
        private bool PromoteOpening(int tick,long now,bool acknowledged)
        {
            if (!_openingOwned || _spaceActive || !_lanceWasDown || !AutoSiphonEnabled ||
                !_siphonPulseOwned || !IsKeyPhysicallyDown(_ownedSiphonVk) || !CombatRequested() ||
                !Hud.Window.IsForeground || IsPlayerRunning() || _movementEscapeLatched ||
                IsManualCursorOverrideActive(tick) || IsCursorOverClickDangerUi() || !PointerMatchesSample() ||
                IsBuffActive(_snoLandOfTheDead) || CorpsesAvailable(tick) ||
                (!RgAutoSnapSiphonAssist && BossAlive())) return false;
            var hit=Hud.Game.SelectedMonster2;
            int stacks;
            float seconds;
            if ((!acknowledged && Hud.Game.Me.AnimationState!=AcdAnimationState.Channeling) ||
                !ConfirmedHit(hit,tick,true) || !TryGetPowerShift(out stacks,out seconds)) return false;
            var chosen=GetManualJuggerLockTarget();
            if (chosen!=null && !SameMonster(chosen,hit) && IsLeader(hit)) return false;
            _openingOwned=_openingSiphonPending=_openingSiphonHandoffPending=false;
            _openingSiphonStartedWhileMoving=false;
            _pulseAckDeadlineWallTimestamp=0;
            _pulseMinimumDownWallTimeMs=0;
            // The initial movement stop has completed. New movement still disengages.
            _movementDisengageUntilTick=0;
            _nextPulseTick=0;
            InitChannelState(hit.AcdId,false,tick,now,stacks,seconds);
            return true;
        }

        private void TickPulseReleaseIfNeeded(int tick)
        {
            if (!_pulseActive)
                return;

            long wallNow = Stopwatch.GetTimestamp();

            if (_channelTarget != 0)
            {
                string reason = ChannelStopReason(tick, wallNow);
                if (reason != null)
                {
                    if (reason == "stalled")
                        _buildRetryNotBeforeWallTimestamp = WallClockTimestampAfterMilliseconds(wallNow, BuildChannelRetryWallTimeMs);
                    ReleasePulseInput(reason);
                }
                return;
            }

            if (WallClockElapsedMilliseconds(_pulseStartedWallTimestamp, wallNow) >= OneShotAckTimeoutMs)
            {
                bool acknowledged=OneShotPulseAcknowledged();
                if (_openingOwned && PromoteOpening(tick,wallNow,acknowledged)) return;
                ReleasePulseInput(acknowledged ? "ack" : "timeout");
                return;
            }
            if (tick < _pulseDownUntilTick && (_pulseAckDeadlineWallTimestamp==0 || wallNow<_pulseAckDeadlineWallTimestamp))
                return;

            if (_pulseMinimumDownWallTimeMs > 0
                && WallClockElapsedMilliseconds(_pulseStartedWallTimestamp, wallNow) < _pulseMinimumDownWallTimeMs)
                return;

            if (_pulseAckDeadlineWallTimestamp > 0)
            {
                if (!OneShotPulseAcknowledged())
                {
                    if (wallNow < _pulseAckDeadlineWallTimestamp) return;
                    // A short rescue can finish before the server acknowledges the buff.
                    ReleasePulseInput("early_limit");
                    return;
                }
            }

            if (_openingOwned && PromoteOpening(tick,wallNow,true)) return;
            ReleasePulseInput(_pulseAckDeadlineWallTimestamp == 0 ? "tap" : "ack");
        }

        private bool OneShotPulseAcknowledged()
        {
            int stacks;
            float timeLeft;
            if (!TryGetPowerShift(out stacks, out timeLeft))
                return false;

            if (_pulseAckStartStacks < 0)
                return stacks > 0;

            return stacks > _pulseAckStartStacks
                || timeLeft > _pulseAckStartTimeLeft + LateRefreshIntentRefreshGainSeconds;
        }

        // Do not use changes in SelectedMonster2 as a release signal. While Siphon
        // is latched it may keep reporting the original monster or briefly report none.
        private string ChannelStopReason(int tick, long now)
        {
            if (!_siphonPulseOwned || !IsKeyPhysicallyDown(_ownedSiphonVk)) return "input_up";
            if (IsManualCursorOverrideActive(tick) || IsMovementDisengageActive()) return "movement";
            if (IsMouseSiphonAction() && IsCursorOverClickDangerUi()) return "ui";
            IMonster target = FindAliveMonsterByAcdId(_channelTarget);
            if (!IsValidSiphonAnchorTarget(target, true) || IsShieldingActive(target)
                || (AutoSnapEnabled && !IsWithinPestilenceTargetRange(target) && (IsLeader(target) || IsEliteMinionLike(target))))
                return "target_lost";
            if (IsPostTeleportSelectionStale(_channelTarget, tick)) return "teleport";
            if (_manualJuggerLockAcdId != 0) RefreshManualEliteLock(tick);
            if (now>=_siphonNextDown && _manualJuggerLockAcdId != 0 && _manualJuggerLockAcdId != _rescueManualAtStart && _manualJuggerLockAcdId != _channelTarget
                && IsAliveTarget(GetManualJuggerLockTarget())) return "manual_target";

            int stacks;
            float seconds;
            bool haveBuff = TryGetPowerShift(out stacks, out seconds);
            bool atGoal = haveBuff && stacks >= GetActivePowerShiftTarget();
            if (atGoal && !NeedRecoverySiphon(tick) && (IsBuffActive(_snoLandOfTheDead) || CorpsesAvailable(tick)))
            {
                if (!_weaving || !FuneraryPickWeaving) return "lance_ready";
                if (tick>=_channelPriorityTick && !NeedsPickWeave(target)) return "weave_covered";
                if (WallClockElapsedMilliseconds(_pulseStartedWallTimestamp, now) >= 500) return "weave_done";
            }

            // Re-score live actors without moving the pointer. Do not churn between
            // equivalent elites just because their distance or health scores fluctuate.
            if (tick >= _channelPriorityTick)
            {
                _channelPriorityTick = tick + ChannelPriorityTicks;
                if ((_coreChannel || (_spaceActive && _channelTarget==_blockedLeader)) && !SiphonPath(target)) return "wall";
                if (AutoSnapEnabled && now>=_siphonNextDown && SafeDistance(target)>50 &&
                    WallClockElapsedMilliseconds(_channelLastGain,now)>=350 && NearbySiphonAnchor(target,tick)!=null)
                    return "range_fallback";
                if (_coreChannel)
                {
                    if (SafeDistance(target)>50f) return "range";
                    TrackCoreChannel(target,tick);
                }
                if (!RgAutoSnapSiphonAssist && BossAlive()) return "guardian_manual";
                if (_manualJuggerLockAcdId==0 && _enWell!=null && !IsBossLike(target) && !_weaving && now>=_siphonNextDown &&
                    !SameMonster(target,_enWell) && !BossAlive()) return "en_spawner";
                if (_trashMode && _densityCenter!=null && now>=_siphonNextDown && DensityMob(_densityTarget) &&
                    target.FloorCoordinate.XYDistanceTo(_densityCenter)>22) return "density_shift";
                if (_spaceActive && AutoSnapEnabled && now>=_siphonNextDown && !IsBossLike(target))
                {
                    // Retain productive elite channels. Only a higher priority or a
                    // real leader replacing a fallback warrants another key cycle.
                    var next=IsLeader(target) ? (_weaving || NightmareWell(target) ? null : SharedSiphonLeader(tick)) : SiphonLeader(tick);
                    if (next!=null && next.AcdId!=_channelTarget)
                        return next.AcdId==_remoteSiphonTargetAcdId ? "shared_elite" : "elite_ready";
                }
                if (!_spaceActive && AutoSnapEnabled && _manualJuggerLockAcdId == 0 && now >= _siphonNextDown)
                {
                    IMonster next = PickTarget(tick);
                if (next!=null && next.AcdId==_remoteSiphonTargetAcdId && !SiphonPath(next)) next=null;
                    if (IsAliveTarget(next) && !SameMonster(next, target)
                        && ReachableAnchor(next,tick)
                        && IsWithinPestilenceTargetRange(next)
                        && (_rescueFocus==0 || next.AcdId!=_rescueFocus || IsActuallySelectedTarget(_rescueFocus) || _returnWhenNear)
                        && (IsBossLike(next) || GetMonsterAcdId(next) == _remoteSiphonTargetAcdId
                            || (IsLeader(next) && !IsLeader(target) && !IsBossLike(target))))
                        return "priority_target";
                }
            }

            // Stacks cannot increase at cap. A refreshed duration or a productive
            // channel above the late window is sufficient evidence there.
            if (haveBuff && (stacks > _buildChannelBestStacks || seconds > _channelSeconds + 0.01f))
                _channelLastGain = now;
            if (haveBuff)
            {
                _channelSeconds = seconds;
                _buildChannelBestStacks = stacks;
            }
            double idleMs = WallClockElapsedMilliseconds(_channelLastGain, now);
            if (LateRefreshAssist && haveBuff && seconds > 0f && seconds * 1000f <= GetActiveLateRefreshWindowMs()
                && idleMs >= 350 && WallClockElapsedMilliseconds(_pulseStartedWallTimestamp, now) >= StalledChannelMinHoldMs)
                return "refresh_due";
            if (atGoal && seconds * 1000f > GetActiveLateRefreshWindowMs()
                && Hud.Game.Me.AnimationState == AcdAnimationState.Channeling) return null;
            return idleMs >= BuildChannelNoProgressTimeoutMs ? "stalled" : null;
        }

        private void ReleasePulseInput(string reason = "reset")
        {
            if (_pulseActive || _siphonPulseOwned)
            {
                _channelReleaseTick = SafeGameTick();
                _manualResume = _spaceActive ? (_channelTarget!=0 && (reason=="assist_move" || reason=="blood_rush" || reason=="movement")) : !_travelActive &&
                    ((_openingOwned && (reason=="ack" || reason=="timeout")) ||
                     (_channelTarget!=0 && (reason=="movement" || reason=="lance_ready" || reason=="lance_up")));
            }
            if (_pulseAnchor != 0 && (reason == "stalled" || reason == "refresh_due" ||
                (reason=="timeout" && (!_spaceActive || _spaceLeader==null || _pulseAnchor!=_spaceLeader.AcdId))))
            {
                // A missed refresh acknowledgement does not invalidate a fresh direct hover.
                NoteMiss(_pulseAnchor,_channelReleaseTick,false,reason=="timeout" && !_spaceActive && _lanceWasDown);
            }
            _returnWhenNear=false;
            _pulseAnchor = _rescueFocus = _rescueManualAtStart = 0;
            if (_siphonPulseOwned)
            {
                try
                {
                    if (TrySendSiphon(_ownedSiphonAction, _ownedSiphonVk, true))
                    {
                        _siphonPulseOwned = false;
                        _ownedSiphonVk = 0;
                        _ownedSiphonAction = ActionKey.Unknown;
                    }
                }
                catch { } // Keep ownership for the next collection if sending failed.
            }
            ReleaseStandstillIfOwned();
            _openingOwned=false;
            _pulseActive = false;
            _pulseDownUntilTick = 0;
            _channelTarget = 0;
            _coreChannel=false;
            _coreProbeStep=0;
            _weaving = false;
            if (!_spaceActive || !_castingLance) _weaveLanceStart = 0;
            _channelLastGain = 0;
            _channelPriorityTick = 0;
            _channelSeconds = 0;
            _pulseStartedWallTimestamp = 0;
            _pulseMinimumDownWallTimeMs = 0;
            _pulseAckDeadlineWallTimestamp = 0;
            _pulseAckStartStacks = -1;
            _pulseAckStartTimeLeft = 0f;
            _buildChannelBestStacks = 0;
        }

        private void StopPulseNow(string reason = "reset")
        {
            ReleasePulseInput(reason);
            _nextPulseTick = 0;
        }

        private void ResetRuntime(bool releaseInput,bool keepTrash=false)
        {
            _enWell=null; _nightmare=_meteorHere=false; _enCheck=0;
            _manualResume=false;
            _resumeSiphonUntil = _rushRefreshUntil = 0;
            _rushRefreshTurn = false;
            ResetAssist();
            ResetGesture(); _lastMotionTick=0; _flashId=0;
            Array.Clear(_misses,0,_misses.Length);
            _manualGeometryTick=-1;
            _landingUntil = 0;
            _rushInFlight = false;
            _probeBody = 0;
            _probeYieldUntil = 0;
            if (releaseInput)
            {
                if (!keepTrash) SetTrashMode(false);
                StopPulseNow();
                ReleaseCircleTeleportBloodRushKey();
                ClearCircleReengageSnapshot();
            }

            _channelReleaseTick = 0;
            _lockedTargetAcdId = 0;
            _lockedTargetKeepUntilTick = 0;
            _returnToRareAcdId = 0;
            _skipAcdId = 0;
            _skipUntilTick = 0;
            _trashAcquireAcdId = 0;
            _trashAcquireStartTick = 0;
            _snapPhaseAcdId = 0;
            _snapPhase = 0;
            _lastTrackedHoverTick = 0;
            _lastMouseMoveTick = 0;
            _cursorOwned = false;
            _cursorWasMovedByPlugin = false;
            _haveSavedCursor = false;
            _savedCursorX = 0f;
            _savedCursorY = 0f;
            _engageStartTick = 0;
            _cursorRestoreSegmentTargetAcdId = 0;
            _cursorRestoreSegmentLongHoldEligible = false;
            _forceCursorRestoreOnRelease = false;
            _cursorRestoreSuppressedForEngagement = false;
            _lastHoverAcdId = 0;
            _lastHoverTick = 0;
            _lastHoverDx = 0f;
            _lastHoverDy = 0f;
            _rankedProbeCount = 0;
            _lastSnapAttemptAcd = 0;
            _lastSnapAttemptBin = -1;
            _lastSnapAttemptZone = -1;
            _lastSnapAttemptTick = 0;
            _stableLockAcdId = 0;
            _stableLockDx = 0f;
            _stableLockDy = 0f;
            _stableLockUntilTick = 0;
            _softLockAcdId = 0;
            _softLockDx = 0f;
            _softLockDy = 0f;
            _softLockUntilTick = 0;
            ClearCachedHoverPoint();
            _reacquireAcdId = 0;
            _reacquireUntilTick = 0;
            _teleportDetectedTick = 0;
            ClearPostTeleportReacquire();
            _alternateScanAcdId = 0;
            _alternateScanUntilTick = 0;
            ClearPendingPulseHover();
            ClearVerifiedHoverPoint();
            _lastPassiveHoverCaptureTick = 0;
            _lastPassiveHoverCaptureAcdId = 0;
            _recentPriorityLeaderAcdId = 0;
            _recentPriorityLeaderUntilTick = 0;
            ResetRecentProbePoints();
            _probeBodyDy = 0f;
            _badHoverAcdId = 0;
            _badHoverCount = 0;
            _badHoverLastTick = 0;
            _forcedSnapAcdId = 0;
            _forcedSnapUntilTick = 0;
            _movementDisengageUntilTick = 0;
            _manualCursorOverrideUntilTick = 0;
            _lastPluginCursorX = 0f;
            _lastPluginCursorY = 0f;
            _lastPluginCursorMoveTick = 0;
            _lastLiveLeaderCount = 0;
            _postEliteClearPauseUntilTick = 0;
            _solverProfileAcd = 0;
            _solverProfileTick = 0;
            _solverOccLeft = _solverOccRight = _solverOccUp = _solverOccDown = 0f;
            _solverBigLeft = _solverBigRight = _solverBigUp = _solverBigDown = 0f;
            _solverBlockerCx = _solverBlockerCy = 0f;
            _solverBlockerWeightTotal = 0f;
            _solverBlockerCount = 0;
            _movementEscapeLatched = false;
            _openingSiphonPending = false;
            _openingSiphonExpireTick = 0;
            _openingSiphonHandoffPending = false;
            _openingSiphonHandoffUntilTick = 0;
            _openingSiphonStartedWhileMoving = false;
            _lastMovementStopSiphonTick = 0;
            _siphonKeyWasDown = false;
            _lanceWasDown = false;
            _engageRefreshConsumed = false;
            _lastSiphonTargetAcdId = 0;
            _targetSwitchRefreshAcdId = 0;
            ClearLateRefreshIntent();
            ClearNoTargetAnchorLimiter(false);
            _lastPulseWasNoTargetAnchor = false;
            _lastOwnedMouseSiphonPulseTick = 0;
            _lastOwnedChatRiskPulseTick = 0;
            _lastOwnedUiCloseTick = 0;
            _lastCorpseScanTick = 0;
            _cachedCorpsesAvailable = false;
            _lateRefreshPulseConsumed = false;
            _buildRetryNotBeforeWallTimestamp = 0;
            _siphonAssistUntilTick = 0;
            _lanceKeyKnown = false;
            _siphonKeyKnown = false;
            _bloodRushKeyKnown = false;
            _corpseLanceRuneKnown = false;
            _corpseLanceRune = 0;
            _corpseLanceRicochet = false;
            _corpseLanceRuneNameEnglish = null;
            _lanceKey = ActionKey.Unknown;
            _siphonKey = ActionKey.Unknown;
            _bloodRushKey = ActionKey.Unknown;
            _oculusTeleportHotkeyWasDown = false;
            _postBossRewardSpaceHandoffActive = false;
            _circleTeleportStage = CircleTeleportStage.Idle;
            _circleTeleportRequestUntilTick = 0;
            _circleTeleportDestination = null;
            _circleTeleportCastAccepted = _circleTeleportStartWasTransform = false;
            _circleTeleportLastAccepted = false;
            _circleTeleportStartCharges = _circleTeleportStartCooldownTick = 0;
            _circleTeleportAimReadyTick = 0;
            _circleTeleportCastTick = 0;
            _circleTeleportKeyUpTick = 0;
            _circleTeleportTimeoutTick = 0;
            _circleTeleportBloodRushKeyOwned = false;
            _circleTeleportTransformObserved = false;
            _circleTeleportRetryCount = 0;
            _circleTeleportTargetAcdId = 0;
            _circleTeleportCursorX = 0f;
            _circleTeleportCursorY = 0f;
            _circleTeleportStartX = 0f;
            _circleTeleportStartY = 0f;
            _globeSacrifice = false;
            _manualSacrifice=false; _circleTeleportSameCircleRecast = false;
            _sacrificeGuardian = 0;
            _deadTargetHandoffUntilTick = 0;
            ClearRemoteSiphonTarget();
            _siphonAffectedTargetCount = 0;

            if (releaseInput)
                ClearEngagementFocus();
        }

        private bool IsActionPhysicallyDown(ActionKey key)
        {
            ushort vk = VirtualKeyForAction(key);
            return vk != 0 && IsKeyPhysicallyDown(vk);
        }

        private ushort VirtualKeyForAction(ActionKey key)
        {
            switch (key)
            {
                case ActionKey.LeftSkill: return 0x01;
                case ActionKey.RightSkill: return 0x02;
                case ActionKey.Skill1: return Skill1VirtualKey;
                case ActionKey.Skill2: return Skill2VirtualKey;
                case ActionKey.Skill3: return Skill3VirtualKey;
                case ActionKey.Skill4: return Skill4VirtualKey;
                default: return 0;
            }
        }

        private bool BeginStandstillIfNeeded()
        {
            ushort key = ForceStandstillVirtualKey;
            if (key == 0 || IsKeyPhysicallyDown(key)) return true;
            if (!TrySendKey(key, false)) return false;
            _ownedStandstillVk = key;
            _standstillOwned = true;
            return true;
        }

        private void ReleaseStandstillIfOwned()
        {
            if (!_standstillOwned) return;
            try
            {
                if (!TrySendKey(_ownedStandstillVk, true)) return;
                _ownedStandstillVk = 0;
                _standstillOwned = false;
            }
            catch { }
        }

        private bool TrySendCircleTeleportActionDown(ActionKey key)
        {
            switch (key)
            {
                case ActionKey.LeftSkill:
                    return TrySendMouse(LeftDown);
                case ActionKey.RightSkill:
                    return TrySendMouse(RightDown);
                case ActionKey.Skill1:
                case ActionKey.Skill2:
                case ActionKey.Skill3:
                case ActionKey.Skill4:
                    return TrySendKey(VirtualKeyForAction(key), false);
                default:
                    return false;
            }
        }

        private static bool TrySendKey(ushort virtualKey, bool keyUp)
        {
            if (virtualKey == 0)
                return false;

            var input = new Input[1];
            input[0].Type = InputKeyboard;
            input[0].U.Keyboard.VirtualKey = virtualKey;
            input[0].U.Keyboard.Flags = keyUp ? KeyUp : 0;
            return SendInput(1, input, Marshal.SizeOf(typeof(Input))) == 1;
        }

        private static bool TrySendMouse(uint flags)
        {
            var input = new Input[1];
            input[0].Type = InputMouse;
            input[0].U.Mouse.Flags = flags;
            return SendInput(1, input, Marshal.SizeOf(typeof(Input))) == 1;
        }

        private static bool TrySendSiphon(ActionKey key, ushort vk, bool up)
        {
            if (key == ActionKey.LeftSkill) return TrySendMouse(up ? LeftUp : LeftDown);
            if (key == ActionKey.RightSkill) return TrySendMouse(up ? RightUp : RightDown);
            return TrySendKey(vk, up);
        }
        private void SendActionUp(ActionKey key)
        {
            switch (key)
            {
                case ActionKey.LeftSkill:
                    SendMouse(LeftUp);
                    break;
                case ActionKey.RightSkill:
                    SendMouse(RightUp);
                    break;
                case ActionKey.Skill1:
                case ActionKey.Skill2:
                case ActionKey.Skill3:
                case ActionKey.Skill4:
                    SendKeyUp(VirtualKeyForAction(key));
                    break;
            }
        }

        private static void SendKeyDown(ushort virtualKey)
        {
            SendKey(virtualKey, false);
        }

        private static void SendKeyUp(ushort virtualKey)
        {
            SendKey(virtualKey, true);
        }

        private static void SendKey(ushort virtualKey, bool keyUp)
        {
            if (virtualKey == 0)
                return;

            var input = new Input[1];
            input[0].Type = InputKeyboard;
            input[0].U.Keyboard.VirtualKey = virtualKey;
            input[0].U.Keyboard.Flags = keyUp ? KeyUp : 0;
            SendInput(1, input, Marshal.SizeOf(typeof(Input)));
        }

        private static void SendMouse(uint flags)
        {
            var input = new Input[1];
            input[0].Type = InputMouse;
            input[0].U.Mouse.Flags = flags;
            SendInput(1, input, Marshal.SizeOf(typeof(Input)));
        }

        #endregion

        #region Small Utilities / Win32

        private int MsToTicks(int ms)
        {
            if (ms <= 0)
                return 1;

            return Math.Max(1, (int)Math.Round(ms / 1000.0 * 60.0));
        }

        private int ClampStackTarget(int value)
        {
            if (value < 1) return 1;
            if (value > 10) return 10;
            return value;
        }

        private int ClampRange(int value)
        {
            if (value < 15) return 15;
            if (value > 90) return 90;
            return ((value + 2) / 5) * 5;
        }

        private const uint InputMouse = 0;
        private const uint InputKeyboard = 1;
        private const uint LeftDown = 0x0002;
        private const uint LeftUp = 0x0004;
        private const uint RightDown = 0x0008;
        private const uint RightUp = 0x0010;
        private const uint KeyUp = 0x0002;

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeyboardInput Keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort VirtualKey;
            public ushort ScanCode;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        private static void ReadKeyState(ushort virtualKey, out bool down, out bool pressedSinceLastQuery)
        {
            short state = GetAsyncKeyState(virtualKey);
            down = (state & unchecked((short)0x8000)) != 0;
            pressedSinceLastQuery = (state & 0x0001) != 0;
        }

        private static bool IsKeyPhysicallyDown(ushort virtualKey)
        {
            return (GetAsyncKeyState(virtualKey) & unchecked((short)0x8000)) != 0;
        }

        #endregion
    }
}
