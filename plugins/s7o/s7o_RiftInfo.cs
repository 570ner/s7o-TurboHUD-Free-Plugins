using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    // s7o_RiftInfo.cs — TurboHUD Free 1.4.3.0
    //
    // Owns rift progression prediction, rift timers, boss timer, and a safe
    // Bane of the Stricken estimator for the active Rift Guardian.
    //
    // Nearby RP uses native monster body RiftProgression values plus estimated
    // elite purple-orb progression. Stricken is an estimator based on proc edges;
    // it is not a native exact per-monster stack read.

    public class s7o_RiftInfo : BasePlugin, IInGameTopPainter, IInGameWorldPainter, IAfterCollectHandler, INewAreaHandler, ICustomizer, IMouseClickHandler, IMouseClickBlocker
    {
        // ── Display ──────────────────────────────────────────────────────
        public bool ShowNearbyRP { get; set; } = true;
        public bool ShowBossTimer { get; set; } = true;
        public bool ShowElapsedRiftTimer { get; set; } = true;
        public bool ShowBuffUptime { get; set; } = true;

        // Mirror FreeHUD's lower-right Blood Shard label with a native Greater Rift Keystone count.
        public bool ShowGreaterRiftKeys { get; set; } = true;

        // Greater Rift-only map identity label. Scene identity is mapped through the existing
        // RiftFishing names, then localized by s7o_Localization.Display().
        public bool ShowGreaterRiftMapName { get; set; } = true;
        public float GreaterRiftMapNameOffsetX { get; set; } = 6.0f;
        public float GreaterRiftMapNameOffsetY { get; set; } = 6.0f;

        // Disable the default FreeHUD GR percent text because the native grey game percent is already shown.
        public bool DisableDefaultGreaterRiftPercentText { get; set; } = true;

        // ── Pylon party floor status ─────────────────────────────────────────
        // Draws READY / MISSING above active Greater Rift pylons only.
        // It checks actual in-game players only; no hardcoded 4-player assumption.
        public bool ShowPylonPartyFloorStatus { get; set; } = true;

        // Keep this feature Greater Rift-only. This avoids shrine/noise behavior in town, NR, bounties, etc.
        public bool PylonPartyFloorStatusGreaterRiftOnly { get; set; } = true;

        // Use active pylon actors and pylon markers. Both are filtered by IsPylon only.
        public bool PylonPartyStatusUsePylonActors { get; set; } = true;
        public bool PylonPartyStatusUsePylonMarkers { get; set; } = true;

        // Secondary bounded guard; projected viewport visibility remains the display gate.
        // This comfortably covers the deepest supported zoom without scanning the world.
        public int PylonPartyStatusMaxDistanceYards { get; set; } = 300;

        // Allows the edge-following label to remain visible while the pylon model is
        // still on screen but its projected floor anchor has crossed the viewport edge.
        public float PylonPartyStatusEdgeFollowRangePx { get; set; } = 80.0f;

        // Duplicate suppression between actor and marker entries for the same pylon.
        public float PylonPartyStatusDuplicateDistanceYards { get; set; } = 3.0f;

        // Vertical lift above the pylon in world coordinates.
        public float PylonPartyStatusWorldOffsetZ { get; set; } = 8.0f;

        // Screen-space adjustment after world-to-screen conversion.
        // Positive moves text downward; negative moves text upward.
        public float PylonPartyStatusScreenOffsetY { get; set; } = 8.0f;

        // Manual outline radius in pixels. Larger = thicker black outline.
        public int PylonPartyStatusOutlineRadiusPx { get; set; } = 2;

        // Vertical gap between MISSING and each missing player name.
        public float PylonPartyStatusLineGapPx { get; set; } = 1.0f;

        // Draw the pylon status in the 2D top layer instead of the Ground world layer.
        // This keeps READY / MISSING above normal world overlays.
        public bool PylonPartyStatusDrawOnTopLayer { get; set; } = true;

        // Use the AfterClip top-paint pass for pylon status text.
        // This is intentionally later than normal BeforeClip HP-bar painters, so
        // elite health bars and other top overlays do not cover READY / MISSING.
        public bool PylonPartyStatusUseAfterClipTopLayer { get; set; } = true;

        // Completed-rift summary should survive town/loading flicker and clear only
        // after Urshi/reward state has disappeared for a short grace period.
        public int CompletedRiftTownClearGraceTicks { get; set; } = 180;

        // Timer row layout.
        // Draw below the GR bar so Boss/Elapsed stays clear of the native progress text.
        public float RiftTimerBelowBarOffsetY { get; set; } = 2.0f;
        public float RiftTimerHorizontalPadding { get; set; } = 4.0f;
        public float RiftTimerMinGap { get; set; } = 12.0f;

        // After the boss dies and the GR progress bar is gone, draw the frozen timer row
        // near the old bar's top instead of below the old bar, reducing the large gap.
        public float RiftSummaryTimerTopOffsetY { get; set; } = 2.0f;

        // Optional tick calibration. Tenths are rounded from the measured duration.
        public int RiftElapsedDisplayOffsetTicks { get; set; } = 0;
        public float NearbyRpOffsetY { get; set; } = 0f;
        public bool ShowStricken { get; set; } = true;

        // ── Nearby RP ────────────────────────────────────────────────────
        public int NearbyRangeYards { get; set; } = 40;

        // Native body progression is always read from monster.SnoMonster.RiftProgression.
        // Purple orb progression is estimated because the orbs do not exist until death.
        public double ProgressOrbPct { get; set; } = 1.0;

        // Base game values.
        public double BlueChampionBaseOrbCount { get; set; } = 3.0;
        public double YellowRareBaseOrbCount { get; set; } = 4.0;

        // Current altar/reaper behavior.
        // Enabled by default because current seasonal/endgame expectation is extra elite orb.
        public bool AssumeReaperSealExtraOrb { get; set; } = true;
        public double ReaperSealExtraOrbCount { get; set; } = 1.0;

        // false = rare minion body progression goes into TrashRP.
        // true = rare minion body progression goes into EliteRP.
        public bool CountRareMinionBodyAsEliteRP { get; set; } = true;

        // ── Alert behavior ───────────────────────────────────────────────
        public bool ShowSpawnAlert { get; set; } = true;
        public double SpawnAlertPulseSpeed { get; set; } = 10.0;

        // ── Stricken estimator ───────────────────────────────────────────
        // Names are intentionally hidden; the stack counter is drawn below the icon instead.
        public bool ShowStrickenPlayerNames { get; set; } = false;

        // Keep the icon visible at 0 stacks so the tracked player/guardian state is explicit.
        public bool ShowStrickenZeroStacks { get; set; } = true;

        // Show remote Stricken players before their first estimated stack.
        public bool ShowRemoteStrickenZeroStacks { get; set; } = true;

        // Larger icon. Counter is drawn below the icon so it does not cover the gem texture.
        public int StrickenIconSize { get; set; } = 34;

        // Horizontal spacing between player icons.
        public int StrickenIconGap { get; set; } = 7;

        // 18 overlapped the top HP bar in live testing. Keep this clearly beside the bar.
        public int StrickenBarOffsetX { get; set; } = 60;

        // Existing local-only mode can still be enabled, but default now allows party display.
        public bool TrackOnlyLocalPlayerStricken { get; set; } = false;

        // Remote party players cannot be safely gated by the local player's animation.
        // Observed native cooldown starts/restarts estimate stacks on the tracked guardian.
        public bool UseProcEdgeEstimatorForRemotePlayers { get; set; } = true;

        // Local proc observation avoids requiring unreliable damage-source attributes.
        // Disable this to use the existing stricter damage-attribution diagnostic path.
        public bool UseProcEdgeEstimatorForLocalPlayer { get; set; } = true;

        // Native proc events already obey the gem cooldown; do not impose a fixed 25-tick cap.
        public int RemoteStrickenMinAcceptedStackIntervalTicks { get; set; } = 1;

        // Exact AcdId does not work for this setup; FreeHUD reports real damage through AnnId.
        public bool StrictDirectPlayerAcdOnly { get; set; } = false;

        // Allow AnnId only when the local player was recently attacking/casting/channeling.
        public bool AllowAnnIdDamageWhenLocalAttackRecent { get; set; } = true;

        // Applies only to the optional strict damage-attribution path.
        public bool RequireLocalAttackAnimationForStricken { get; set; } = true;

        // Stricken proc/damage timing can lag well after animation sampling.
        public int StrickenRecentLocalAttackTicks { get; set; } = 45;

        // AnnId attribution must be close to a verified attack/cast/channel animation.
        public int StrickenAnnIdMaxLocalAttackAgeTicks { get; set; } = 45;

        // One native tick prevents duplicate samples without limiting fast native procs.
        public int StrickenMinAcceptedStackIntervalTicks { get; set; } = 1;

        // Search enough nearby monsters to catch density around the player/target.
        public int StrickenCandidateRangeYards { get; set; } = 80;

        // Do not use pre-proc damage. It can pair old follower damage with a new proc.
        public int StrickenPreProcDamageTicks { get; set; } = 0;

        // Keep short, but slightly more forgiving than the strict direct-only build.
        public int StrickenPostProcDamageTicks { get; set; } = 10;

        // If two player-sourced monsters are damaged on the same first tick,
        // reject the attribution instead of guessing.
        public bool RejectAmbiguousStrickenFirstHits { get; set; } = true;

        // During Rift Guardian phase, keep the last boss target identity through brief
        // selection/unload transitions.
        public int StrickenBossTargetCacheTicks { get; set; } = 7200;


        // Correct native proc pulse discovered from debug logs.
        // Primary 428348 index 2 toggles; primary index 0 is always active/equipped state.
        public int StrickenProcIconIndex { get; set; } = 2;

        // Diagnostic fallback only. Disabled now that the real proc pulse was identified.
        public bool EnableStrickenDamageOnlyTestFallback { get; set; } = false;

        // About 0.33s at 60 ticks/sec, only used if the diagnostic fallback is manually enabled.
        public int StrickenDamageOnlyFallbackCooldownTicks { get; set; } = 20;


        // ── Fonts / textures ─────────────────────────────────────────────
        public IFont RpFont { get; set; }
        public IFont TimeFont { get; set; }
        public IFont BossFont { get; set; }

        private IFont RpYellowFont;
        private IFont RpRedFont;
        private IFont RpOrangeFont;
        private IFont RpPurpleFont;

        private IFont AlertYellowBrightFont;
        private IFont AlertYellowDimFont;
        private IFont AlertRedBrightFont;
        private IFont AlertRedDimFont;
        private IFont AlertOrangeBrightFont;
        private IFont AlertOrangeDimFont;
        private IFont AlertPurpleBrightFont;
        private IFont AlertPurpleDimFont;

        private IFont StrickenFont;
        private IFont StrickenSmallFont;
        private ITexture StrickenTexture;

        private IFont PylonReadyFont;
        private IFont PylonMissingFont;
        private IFont PylonStatusOutlineFont;

        private TopLabelDecorator GreaterRiftKeyDecorator;
        private ISnoItem GreaterRiftKeyItem;
        private IFont GreaterRiftMapNameFont;
        private IFont GreaterRiftMapNameOutlineFont;
        private IUiElement _nativeAreaNameUi;

        // Extend the key label left to align with the town-portal button while keeping its
        // right edge fixed at FreeHUD's inventory-space label (0.645).
        private const float GreaterRiftKeyLabelX = 0.595f;
        private const float GreaterRiftKeyLabelY = 0.88f;
        private const float GreaterRiftKeyLabelWidth = 0.050f;
        private const float GreaterRiftKeyLabelHeight = 0.12f;
        private const uint GreaterRiftKeyItemSno = 2835237830u;

        // Keep these scene identities synchronized with s7o_RiftFishing.BuildMaps().
        // Matching is prefix-based, with an optional suffix for same-family variants.
        private sealed class GreaterRiftMapIdentity
        {
            public readonly string Name;
            public readonly string ScenePrefix;
            public readonly string SceneSuffix;

            public GreaterRiftMapIdentity(string name, string scenePrefix, string sceneSuffix = "")
            {
                Name = name;
                ScenePrefix = scenePrefix;
                SceneSuffix = sceneSuffix ?? string.Empty;
            }

            public bool Match(string sceneCode)
            {
                if (string.IsNullOrEmpty(sceneCode) || string.IsNullOrEmpty(ScenePrefix))
                    return false;

                if (!sceneCode.StartsWith(ScenePrefix, StringComparison.OrdinalIgnoreCase))
                    return false;

                return string.IsNullOrEmpty(SceneSuffix)
                    || sceneCode.EndsWith(SceneSuffix, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static readonly GreaterRiftMapIdentity[] GreaterRiftMapIdentities =
        {
            new GreaterRiftMapIdentity("Halls of Agony",           "a1dun_leor"),
            new GreaterRiftMapIdentity("Desolate Sands",           "caout_boneyard_"),
            new GreaterRiftMapIdentity("Flooded Cave",             "a2dun_cave_flooded"),
            new GreaterRiftMapIdentity("Cave of the Betrayer",     "a2dun_cave"),
            new GreaterRiftMapIdentity("Tidal Cave",               "px_cave_a"),
            new GreaterRiftMapIdentity("Cave",                     "trdun_cave"),
            new GreaterRiftMapIdentity("Winding Cave",             "x1_bogcave"),
            new GreaterRiftMapIdentity("Caverns of Araneae",       "a2dun_spider"),
            new GreaterRiftMapIdentity("Fields of Misery",         "px_tristramfields_"),
            new GreaterRiftMapIdentity("Vault of the Assassin",    "a2dun_zolt_random"),
            new GreaterRiftMapIdentity("Archives of Zultun Kulle", "a2dun_zolt"),
            new GreaterRiftMapIdentity("Hell Rift",                "a4dun_hellportal"),
            new GreaterRiftMapIdentity("Hell Rift",                "a3dun_crater_e_dead_end"),
            new GreaterRiftMapIdentity("Hell Rift",                "a3dun_crater_s_dead_end"),
            new GreaterRiftMapIdentity("Arreat Crater",            "a3dun_crater"),
            new GreaterRiftMapIdentity("Icefall Cave",             "a3dun_icecaves"),
            new GreaterRiftMapIdentity("The Keep Depths",          "a3dun_keep"),
            new GreaterRiftMapIdentity("The Silver Spire",         "a4dun_spire_corrupt"),
            new GreaterRiftMapIdentity("Greyhollow Island",        "p4_forest_coast_border"),
            new GreaterRiftMapIdentity("Eternal Woods",            "p4_forest_snow_border"),
            new GreaterRiftMapIdentity("Temple of the Firstborn",  "p6_church"),
            new GreaterRiftMapIdentity("Shrouded Moors",           "p6_moor"),
            new GreaterRiftMapIdentity("Desert",                   "px_desert_120_border"),
            new GreaterRiftMapIdentity("The Festering Woods",      "px_festeringwoods"),
            new GreaterRiftMapIdentity("Cathedral",                "trdun_cath"),
            new GreaterRiftMapIdentity("Crypt",                    "trdun_crypt"),
            new GreaterRiftMapIdentity("Plague Tunnels",           "x1_abattoir"),
            new GreaterRiftMapIdentity("Ruins of Corvus",          "x1_catacombs"),
            new GreaterRiftMapIdentity("Pandemonium Fortress",     "x1_fortress"),
            new GreaterRiftMapIdentity("Battlefields of Eternity", "x1_pand_ext_120_edge"),
            new GreaterRiftMapIdentity("Realm of the Banished",    "x1_pand_hexmaze"),
            new GreaterRiftMapIdentity("Briarthorn Cemetery",      "x1_westm_graveyard_"),
            new GreaterRiftMapIdentity("Westmarch Heights",        "x1_westm", "fire"),
            new GreaterRiftMapIdentity("Westmarch Commons",        "x1_westm"),
        };

        // ── Private state ────────────────────────────────────────────────
        private bool _bossActive = false;
        private int _bossStartTick = 0;
        private int _lastGuardTick = 0;

        private bool _riftSessionActive = false;
        private bool _riftSummaryActive = false;
        private int _riftStartTick = 0;
        private int _riftCompleteTick = 0;
        private int _riftNativeStartTick, _riftQuestCreated, _previousRiftQuestCreated, _previousRiftNativeStartTick;
        private bool _riftWaitingForFreshQuest;
        private double _riftPeakProgress;

        private const int UptimeOculus = 0, UptimeSquirt = 1, UptimeFlyingDragon = 2;
        private const int UptimeHoverDwellMs = 900;
        private int _uptimeLastTick = -1, _uptimeLastMask, _uptimeLastSquirt, _uptimeGearTick = -1;
        private int _uptimeGearMask = 1, _uptimeUserSelection = -1, _uptimeHoverRow = -1, _uptimeHoverAt;
        private int _uptimeNativeStartTick, _uptimeQuestCreated;
        private bool _uptimeRunComplete;
        private long _uptimeEligibleTicks, _uptimeSquirtStackTicks;
        private readonly long[] _uptimeOnTicks = new long[3];
        private bool _uptimeExpanded, _uptimePinned;
        private enum UptimeControl { None, Pin, Reset }
        private UptimeControl _uptimePressedControl;
        private volatile UptimeButtons _uptimeButtons;
        private RectangleF _uptimeLastLabel, _uptimeLastPanel;
        private IFont _uptimeFont, _uptimeHintFont, _uptimeLabelFont;
        private IBrush _uptimeBackground, _uptimeHighlight, _uptimeHoverOutline, _uptimeGreen, _uptimeRed;
        private RectangleF _uptimeBottomHudBounds;
        private IUiElement _uptimeResourceOrb;
        private IBrush _uptimePinnedBackground, _uptimePinStroke;
        private const float UptimeButtonGap = 2f;

        private sealed class UptimeButtons
        {
            public readonly RectangleF Pin, Reset;

            public UptimeButtons(RectangleF pin, RectangleF reset)
            {
                Pin = pin;
                Reset = reset;
            }
        }

        private bool _bossSeenThisRift = false;
        private int _bossEndTick = 0;

        private RectangleF _lastGreaterRiftBarRect = RectangleF.Empty;
        private RectangleF _summaryGreaterRiftBarRect = RectangleF.Empty;

        private const int ConfirmedRiftProgressResetTicks = 24;
        private int _summaryCloseCandidateTick, _closedRiftTick;
        private uint _summaryProgressArea;
        private uint _townRunArea;
        private int _townRunSeenTick;
        private int _summaryFullProgressSinceTick;
        private bool _summarySawStableFullProgress, _summarySawRewardStep;

        private double _killRate = 0;
        private double _prevPct = 0;
        private int _prevPctTick = 0;

        private int _lastSeenGameTick = 0;
        private uint _lastLocalHeroId = 0;

        private IMonster _lastValidStrickenTarget = null;
        private int _lastValidStrickenTargetKey = 0;
        private int _lastValidStrickenTargetTick = 0;
        private string _lastValidStrickenTargetName = "";

        private int _lastLocalAttackTick = 0;
        private string _lastLocalAttackState = "";
        private string _lastLocalAttackAnimation = "";

        private const uint StrickenSno = 428348u;
        private const uint StrickenSecondarySno = 428349u;
        private static readonly uint[] ActorAttributeReadModifiers =
        {
            0u, 0xFFFFFu, 0xFFFFFFFFu, 2147483647u
        };

        private readonly Dictionary<uint, StrickenProcState> _strickenProcByHero =
            new Dictionary<uint, StrickenProcState>();

        private readonly Dictionary<string, int> _strickenStacksByHeroAndTarget =
            new Dictionary<string, int>();


        private readonly Dictionary<int, StrickenGlobalDamageSample> _strickenGlobalDamageSamples =
            new Dictionary<int, StrickenGlobalDamageSample>();

        private readonly NearbyRpSnapshot _nearbyRpSnapshot = new NearbyRpSnapshot();
        private readonly HashSet<ElitePackKey> _nearbyRpBluePacks = new HashSet<ElitePackKey>();
        private readonly HashSet<ElitePackKey> _nearbyRpYellowPacks = new HashSet<ElitePackKey>();
        private bool _nearbyRpSnapshotValid;

        private struct ElitePackKey : IEquatable<ElitePackKey>
        {
            public int Kind;
            public int A;
            public int B;
            public int C;
            public int D;

            public bool Equals(ElitePackKey other)
            {
                return Kind == other.Kind && A == other.A && B == other.B && C == other.C && D == other.D;
            }

            public override bool Equals(object obj)
            {
                return obj is ElitePackKey && Equals((ElitePackKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = Kind;
                    hash = (hash * 397) ^ A;
                    hash = (hash * 397) ^ B;
                    hash = (hash * 397) ^ C;
                    hash = (hash * 397) ^ D;
                    return hash;
                }
            }
        }

        private class NearbyRpSnapshot
        {
            public double TrashBodyPct;
            public double EliteBodyPct;
            public double EliteOrbPct;

            public int BluePacks;
            public int YellowPacks;
            public int RareMinions;

            public double TrashRP { get { return TrashBodyPct; } }
            public double EliteRP { get { return EliteBodyPct + EliteOrbPct; } }
            public double TotalRP { get { return TrashRP + EliteRP; } }

            public void Reset()
            {
                TrashBodyPct = 0.0d;
                EliteBodyPct = 0.0d;
                EliteOrbPct = 0.0d;
                BluePacks = 0;
                YellowPacks = 0;
                RareMinions = 0;
            }
        }

        private class StrickenProcState
        {
            public bool LastProcActive;
            public int LastProcTick;
            public PendingStrickenProc PendingProc;
            public int LastDamageOnlyFallbackTick;
            public int LastAcceptedStackTick;

            // For remote-party proc-edge estimator.
            public int LastRemoteAcceptedStackTick;

            // Native observation is seeded without counting an already-active cooldown.
            public bool ProcSampleSeeded;
            public int LastProcSampleTick = -1;
            public double LastProcElapsed = -1;
            public double LastProcLeft = -1;
            public int ObservedProcs;
            public int ObservedTimerRestarts;
            public int RejectedProcTargets;
            public string LastObservedEvent = "seed";
        }

        private class PendingStrickenProc
        {
            public bool Active;
            public int ProcTick;
            public int LockedTargetKey;
            public string LockedTargetName;

            public int LocalAttackTick;
            public bool LocalAttackRecentAtProc;
            public string LocalAttackState;
            public string LocalAttackAnimation;
        }

        private class StrickenGlobalDamageSample
        {
            public int TargetKey;
            public IMonster Monster;
            public string Name;
            public string Code;
            public ActorRarity Rarity;
            public double LastHealth;
            public int LastSeenTick;
            public int LastDamageTick;
            public double LastDamageAmount;
            public uint LastDamageAcd;
            public uint LastAcdAttackedBy;
            public uint LastDamageMainActor;
        }

        private class PylonStatusTarget
        {
            public uint WorldId;
            public IWorldCoordinate FloorCoordinate;
            public string Name;
        }

        private class PylonPartyFloorStatus
        {
            public bool Ready;
            public string Text;
            public List<string> Lines;
            public int PartyCount;
        }


        public s7o_RiftInfo()
        {
            Enabled = true;
            // Draw as late as FreeHUD allows. The pylon status itself is drawn
            // in AfterClip by default so it can sit above HP-bar painters that
            // run in the normal BeforeClip pass.
            Order = int.MaxValue;
        }

        public void Customize()
        {
            if (!DisableDefaultGreaterRiftPercentText)
                return;

            try
            {
                var defaultRift = Hud.GetPlugin<RiftPlugin>();
                if (defaultRift != null)
                    defaultRift.GreaterRiftPercentEnabled = false;
            }
            catch { }
        }

        public override void Load(IController hud)
        {
            base.Load(hud);

            GreaterRiftKeyItem = Hud.Inventory.GetSnoItem(GreaterRiftKeyItemSno);
            GreaterRiftKeyDecorator = new TopLabelDecorator(Hud)
            {
                // Match FreeHUD BloodShardPlugin's normal/green label styling.
                TextFont = Hud.Render.CreateFont("tahoma", 7, 255, 100, 130, 100, false, false, false),
                BackgroundTexture1 = Hud.Texture.ButtonTextureGray,
                BackgroundTexture2 = Hud.Texture.BackgroundTextureOrange,
                BackgroundTextureOpacity1 = 1.0f,
                BackgroundTextureOpacity2 = 1.0f,
                TextFunc = () => Hud.Game.Me.Materials.GreaterRiftKeystone.ToString("D", CultureInfo.InvariantCulture),
                HintFunc = () => GreaterRiftKeyItem == null ? string.Empty : GreaterRiftKeyItem.NameLocalized,
            };

            GreaterRiftMapNameFont = Hud.Render.CreateFont(
                "tahoma",
                8.5f,
                255, 255, 220, 50,
                true, false,
                255, 0, 0, 0,
                true);

            GreaterRiftMapNameOutlineFont = Hud.Render.CreateFont(
                "tahoma",
                8.5f,
                255, 0, 0, 0,
                true, false,
                false);

            try
            {
                _nativeAreaNameUi = Hud.Render.RegisterUiElement(
                    "Root.NormalLayer.minimap_dialog_backgroundScreen.minimap_dialog_pve.area_name",
                    null,
                    null);
            }
            catch
            {
                _nativeAreaNameUi = null;
            }

            try
            {
                if (Hud.Game != null && Hud.Game.Me != null)
                    _lastLocalHeroId = Hud.Game.Me.HeroId;
            }
            catch
            {
                _lastLocalHeroId = 0;
            }

            RpFont = Hud.Render.CreateFont("tahoma", 9.0f, 255, 220, 230, 220, true, false, 165, 0, 0, 0, true);
            // Use the same orange theme for both rift timers.
            TimeFont = Hud.Render.CreateFont("tahoma", 7.5f, 255, 255, 160, 60, true, false, 160, 0, 0, 0, true);
            BossFont = Hud.Render.CreateFont("tahoma", 7.5f, 255, 255, 160, 60, true, false, 160, 0, 0, 0, true);
            _uptimeFont = Hud.Render.CreateFont("tahoma", 8.0f, 255, 238, 242, 238, true, false, 175, 0, 0, 0, true);
            _uptimeHintFont = Hud.Render.CreateFont("tahoma", 7.0f, 255, 170, 184, 183, false, false, 165, 0, 0, 0, true);
            _uptimeLabelFont = Hud.Render.CreateFont("tahoma", 7.0f, 255, 238, 242, 238, true, false, 175, 0, 0, 0, true);
            _uptimeBackground = Hud.Render.CreateBrush(215, 0, 0, 0, 0);
            _uptimePinnedBackground = Hud.Render.CreateBrush(155, 0, 0, 0, 0);
            _uptimePinStroke = Hud.Render.CreateBrush(235, 236, 105, 94, 1f);
            _uptimeResourceOrb = Hud.Render.RegisterUiElement(
                "Root.NormalLayer.game_dialog_backgroundScreenPC.game_progressBar_manaBall",null,null);
            _uptimeHighlight = Hud.Render.CreateBrush(110, 48, 75, 66, 0);
            _uptimeHoverOutline = Hud.Render.CreateBrush(185, 118, 185, 154, 1.0f);
            _uptimeGreen = Hud.Render.CreateBrush(255, 67, 225, 115, 0);
            _uptimeRed = Hud.Render.CreateBrush(255, 227, 77, 72, 0);

            RpYellowFont = Hud.Render.CreateFont("tahoma", 9.0f, 255, 255, 220, 50, true, false, 170, 0, 0, 0, true);
            RpRedFont = Hud.Render.CreateFont("tahoma", 9.0f, 255, 255, 70, 50, true, false, 170, 0, 0, 0, true);
            RpOrangeFont = Hud.Render.CreateFont("tahoma", 9.0f, 255, 255, 150, 35, true, false, 170, 0, 0, 0, true);
            RpPurpleFont = Hud.Render.CreateFont("tahoma", 9.0f, 255, 190, 90, 255, true, false, 170, 0, 0, 0, true);

            AlertYellowBrightFont = Hud.Render.CreateFont("tahoma", 8.2f, 255, 255, 230, 40, true, false, 180, 0, 0, 0, true);
            AlertYellowDimFont = Hud.Render.CreateFont("tahoma", 8.2f, 150, 255, 230, 40, true, false, 130, 0, 0, 0, true);

            AlertRedBrightFont = Hud.Render.CreateFont("tahoma", 8.2f, 255, 255, 65, 50, true, false, 180, 0, 0, 0, true);
            AlertRedDimFont = Hud.Render.CreateFont("tahoma", 8.2f, 150, 255, 65, 50, true, false, 130, 0, 0, 0, true);

            AlertOrangeBrightFont = Hud.Render.CreateFont("tahoma", 8.2f, 255, 255, 150, 35, true, false, 180, 0, 0, 0, true);
            AlertOrangeDimFont = Hud.Render.CreateFont("tahoma", 8.2f, 150, 255, 150, 35, true, false, 130, 0, 0, 0, true);
            AlertPurpleBrightFont = Hud.Render.CreateFont("tahoma", 8.2f, 255, 210, 120, 255, true, false, 180, 0, 0, 0, true);
            AlertPurpleDimFont = Hud.Render.CreateFont("tahoma", 8.2f, 150, 210, 120, 255, true, false, 130, 0, 0, 0, true);

            // White counter drawn over the gem icon.
            StrickenFont = Hud.Render.CreateFont("tahoma", 8.8f, 255, 255, 255, 255, true, false, 220, 0, 0, 0, true);

            // Small optional player index/name if ever needed; not used by default.
            StrickenSmallFont = Hud.Render.CreateFont("tahoma", 7.0f, 255, 255, 230, 120, true, false, 180, 0, 0, 0, true);

            StrickenTexture = Hud.Texture.GetItemTexture(Hud.Sno.SnoItems.Unique_Gem_018_x1);

            // Pylon party floor status.
            // READY = green, MISSING = red, both with an extra manual black outline.
            PylonReadyFont = Hud.Render.CreateFont(
                "tahoma",
                12.0f,
                255,
                60,
                255,
                60,
                true,
                false,
                255,
                0,
                0,
                0,
                true);

            PylonMissingFont = Hud.Render.CreateFont(
                "tahoma",
                12.0f,
                255,
                255,
                60,
                50,
                true,
                false,
                255,
                0,
                0,
                0,
                true);

            PylonStatusOutlineFont = Hud.Render.CreateFont(
                "tahoma",
                12.0f,
                255,
                0,
                0,
                0,
                true,
                false,
                255,
                0,
                0,
                0,
                true);
        }

        public void OnNewArea(bool newGame, ISnoArea area)
        {
            if (!newGame)
                return;

            ResetGameSessionState();

            try
            {
                _lastLocalHeroId = Hud.Game != null && Hud.Game.Me != null ? Hud.Game.Me.HeroId : 0u;
            }
            catch
            {
                _lastLocalHeroId = 0u;
            }
        }

        private void ResetGameSessionState()
        {
            // A new game/hero is an authoritative boundary. This prevents an abandoned GR or
            // frozen boss summary from surviving character changes or a leave-game/rejoin cycle.
            ResetVolatileState(true);
            ResetRiftUptime();
            _lastSeenGameTick = 0;
        }

        // ── AfterCollect ─────────────────────────────────────────────────
        public void AfterCollect()
        {
            if (Hud.Game == null || !Hud.Game.IsInGame || Hud.Game.Me == null || Hud.Game.IsLoading)
            {
                _summaryCloseCandidateTick = 0;
                PauseRiftUptime();
                CloseUptimeHover();
                _uptimePressedControl = UptimeControl.None;
                if (!_riftSessionActive && !_riftSummaryActive) ResetVolatileState(false);
                return;
            }

            var me = Hud.Game.Me;
            uint heroId = me.HeroId;
            if (_lastLocalHeroId != 0 && heroId != 0 && heroId != _lastLocalHeroId)
                ResetGameSessionState();
            if (heroId != 0) _lastLocalHeroId = heroId;

            int tick = Hud.Game.CurrentGameTick;
            double progress = Hud.Game.RiftPercentage;
            if (double.IsNaN(progress) || double.IsInfinity(progress)) progress = -1;
            if (tick <= 0)
            {
                _summaryCloseCandidateTick = 0;
                PauseRiftUptime();
                return;
            }
            if (tick < _lastSeenGameTick)
            {
                _summaryCloseCandidateTick = 0;
                if (_closedRiftTick > 0 || _riftSummaryActive)
                {
                    PauseRiftUptime();
                    return;
                }

                if (!_riftSessionActive || (Hud.Game.IsInTown && progress >= 0 && progress < 1
                    && ReadNativeGreaterRiftStartTick() <= 0))
                    ResetGameSessionState();
                else
                {
                    PauseRiftUptime();
                    return;
                }
            }
            _lastSeenGameTick = tick;

            bool inGR = !Hud.Game.IsInTown && (me.InGreaterRift || Hud.Game.SpecialArea == SpecialArea.GreaterRift);
            bool inNR = !inGR && progress > 0 && !Hud.Game.IsInTown;
            int native = ReadNativeGreaterRiftStartTick();
            if (native <= _previousRiftNativeStartTick || native > tick) native = 0;
            var quests = inGR || _riftSessionActive ? Hud.Game.Quests : null;
            var quest = FindGreaterRiftQuest(quests);
            int questCreated = quest != null ? quest.CreatedOn : 0;
            uint step = quest != null ? quest.QuestStepId : 0;
            bool reward = IsGreaterRiftRewardStep(step);

            bool enteringAfterClose = inGR && !_riftSessionActive && _closedRiftTick > 0;
            if (enteringAfterClose)
            {
                // Party closure may leave local GR flags high for a few collections.
                // A new native start or a newer live quest can begin the next run.
                bool newNative = _uptimeNativeStartTick > 0 ? native > _uptimeNativeStartTick : native >= _closedRiftTick;
                bool newQuest = quest != null && quest.State != QuestState.completed
                    && (_uptimeQuestCreated > 0 ? questCreated > _uptimeQuestCreated : questCreated >= _closedRiftTick);
                if (!newNative && !newQuest) return;
                if (!newNative) native = 0;
            }

            if (inGR && (_riftSessionActive
                ? IsNewGreaterRiftRun(_riftNativeStartTick, native, _riftStartTick, _riftQuestCreated, questCreated,
                    _riftSummaryActive, _bossStartTick > 0 || _riftPeakProgress > 0, progress, step)
                : enteringAfterClose || (_uptimeRunComplete && !IsCompletedUptimeRun(native,questCreated))))
            {
                int priorQuest = _riftSessionActive ? _riftQuestCreated : _uptimeQuestCreated;
                int priorNative = _riftSessionActive ? _riftNativeStartTick : _uptimeNativeStartTick;
                if (priorNative == 0 && enteringAfterClose) priorNative = _closedRiftTick - 1;
                ResetVolatileState(true);
                _previousRiftQuestCreated = priorQuest;
                _previousRiftNativeStartTick = priorNative;
                _riftWaitingForFreshQuest = !HasFreshRiftPhase(progress,step,questCreated,priorQuest);
            }
            else if (_riftSessionActive && HasRiftClosed(tick,quest,quests != null,native,progress,inGR))
            {
                CloseTrackedRift(tick);
                return;
            }

            UpdateNearbyRpSnapshot((inGR || inNR) && ShowNearbyRP);

            if (inGR)
            {
                if (_riftWaitingForFreshQuest && HasFreshRiftPhase(progress,step,questCreated,_previousRiftQuestCreated))
                    _riftWaitingForFreshQuest = false;
                bool staleQuest = questCreated > 0 && questCreated <= _previousRiftQuestCreated;
                bool freshPhase = !_riftWaitingForFreshQuest && !staleQuest;
                int currentQuest = freshPhase ? questCreated : 0;
                if (!_riftSessionActive)
                {
                    if (!enteringAfterClose && (IsCompletedUptimeRun(native,currentQuest)
                        || (quest != null && quest.State == QuestState.completed && _previousRiftQuestCreated == 0)))
                        return;
                    BeginRiftUptime();
                }
                EnsureGreaterRiftSession(tick,native,currentQuest);
                if (!_uptimeRunComplete)
                {
                    if (_uptimeNativeStartTick == 0) _uptimeNativeStartTick = native;
                    if (_uptimeQuestCreated == 0) _uptimeQuestCreated = currentQuest;
                }
                if (freshPhase)
                {
                    _riftPeakProgress = Math.Max(_riftPeakProgress,progress);
                    UpdateKillRate(tick);
                }
                if (!_riftSummaryActive)
                {
                    bool guardianReached = freshPhase && (_bossStartTick > 0 || _riftPeakProgress >= 99);
                    // An old reward step can briefly survive into the new run’s initial frames.
                    if (guardianReached && (reward || IsUrshiVisible()))
                    {
                        FreezeCompletedRiftTimers(tick);
                        return;
                    }

                    if (freshPhase && IsGreaterRiftGuardianPhase(step,progress))
                        StartBossTimerIfNeeded(tick, "guardian-phase");
                    UpdateBossState(tick);
                    if (!_uptimeRunComplete) UpdateRiftUptime(tick,me);
                    if (ShowStricken && _bossStartTick > 0)
                        UpdateStrickenEstimator(tick);
                }
                return;
            }

            PauseRiftUptime();
            if (ShowBuffUptime && _uptimeEligibleTicks == 0 && me.HasValidActor)
                RefreshUptimeGear(tick,me);
            // A party can reach or kill the Guardian while we repair in town.
            if (Hud.Game.IsInTown && _riftSessionActive && !_riftSummaryActive)
            {
                if (_riftWaitingForFreshQuest || (questCreated > 0 &&
                    (questCreated <= _previousRiftQuestCreated || (_riftQuestCreated > 0 && questCreated != _riftQuestCreated))))
                    return;

                _riftPeakProgress = Math.Max(_riftPeakProgress, progress);
                if (IsGreaterRiftGuardianPhase(step, progress))
                    StartBossTimerIfNeeded(tick, "guardian-phase");
                if (reward && (_bossStartTick > 0 || _riftPeakProgress >= 99 ||
                    (questCreated > 0 && questCreated == _riftQuestCreated)))
                    FreezeCompletedRiftTimers(tick);
                return;
            }
            if (!_riftSummaryActive && _riftSessionActive
                && (_bossStartTick > 0 || _riftPeakProgress >= 99)
                && (reward || IsUrshiVisible()))
            {
                FreezeCompletedRiftTimers(tick);
                return;
            }

            if (_riftSummaryActive) return;

            if (inNR) UpdateKillRate(tick);
            // A temporary portal before the Guardian must preserve the same run too.
            else if (!_riftSessionActive) ResetVolatileState(false);
        }

        private static bool IsFreshRiftProgress(double progress,uint step)
        {
            return progress >= 0 && progress < 99 && step != 16 && !IsGreaterRiftRewardStep(step);
        }

        private static bool HasFreshRiftPhase(double progress,uint step,int quest,int previousQuest)
        {
            // New quest identity alone does not clear an old progress reading of 100%.
            return IsFreshRiftProgress(progress,step) || (previousQuest > 0 && quest > previousQuest
                && (step == 16 || IsGreaterRiftRewardStep(step)));
        }

        private static bool IsNewGreaterRiftRun(int previousNative,int native,int observedStart,
            int previousQuest,int quest,bool completed,bool hasProgress,double progress,uint step)
        {
            bool freshProgress = IsFreshRiftProgress(progress,step);
            if (previousNative > 0 && native > previousNative) return true;
            if (native > 0 && previousNative == 0 && (completed || hasProgress) && native > observedStart
                && freshProgress) return true;
            return freshProgress && (completed || hasProgress) && previousQuest > 0 && quest > previousQuest
                && (native == 0 || previousNative == 0);
        }

        private int ReadNativeGreaterRiftStartTick()
        {
            try
            {
                if (Hud.Game != null)
                    return Hud.Game.CurrentTimedEventStartTick;
            }
            catch
            {
            }

            return 0;
        }


        private static IQuest FindGreaterRiftQuest(IEnumerable<IQuest> quests)
        {
            if (quests == null) return null;
            IQuest current = null;
            foreach (var quest in quests)
            {
                if (quest == null || quest.SnoQuest == null || quest.SnoQuest.Sno != 382695u) continue;
                if (current == null || quest.CreatedOn > current.CreatedOn) current = quest;
            }
            return current;
        }

        private static bool IsGreaterRiftGuardianPhase(uint step,double progress)
        {
            return !IsGreaterRiftRewardStep(step) && (progress >= 100 || (step == 16 && progress >= 99));
        }

        private static bool IsGreaterRiftRewardStep(uint step)
        {
            return step == 5 || step == 10 || step == 34 || step == 46;
        }

        private bool IsGreaterRiftBarVisible()
        {
            try
            {
                var bar = Hud.Render.GreaterRiftBarUiElement;
                return bar != null && bar.Visible;
            }
            catch
            {
                return false;
            }
        }

        private int _riftRunId;

        // TipsHelper uses the same run boundaries as the timers, including town turn-in.
        public int GetPylonRunState(out bool completed)
        {
            completed = _riftSummaryActive;
            return _riftSessionActive ? _riftRunId : 0;
        }

        private void EnsureGreaterRiftSession(int tick,int nativeStart,int questCreated)
        {
            if (!_riftSessionActive)
            {
                _riftRunId = _riftRunId == int.MaxValue ? 1 : _riftRunId + 1;
                _riftSessionActive = true;
                _riftStartTick = nativeStart > 0 ? nativeStart : tick;
            }
            if (_riftNativeStartTick == 0 && nativeStart > 0)
            {
                _riftNativeStartTick = nativeStart;
                _riftStartTick = nativeStart;
            }
            if (_riftQuestCreated == 0 && questCreated > 0)
                _riftQuestCreated = questCreated;
        }

        private void FreezeCompletedRiftTimers(int tick)
        {
            if (!_riftSessionActive || _riftSummaryActive) return;
            _uptimeRunComplete = true;
            PauseRiftUptime();

            _riftCompleteTick = tick;

            // Boss timer must freeze whenever elapsed freezes.
            // If the boss start was known, lock its end tick unconditionally.
            if (_bossStartTick > 0)
                _bossEndTick = tick;

            // Boss fight is over. Stricken stacks should persist through the fight,
            // but not into the completed-rift / next-rift state.
            ClearStrickenStacks("guardian-dead", tick);
            ClearPendingStrickenAttribution();
            _strickenProcByHero.Clear();

            _bossActive = false;
            _riftSummaryActive = true;

            RectangleF snapshot;
            if (TryReadLiveGreaterRiftBarRect(out snapshot))
                _summaryGreaterRiftBarRect = snapshot;
            else if (!_lastGreaterRiftBarRect.IsEmpty)
                _summaryGreaterRiftBarRect = _lastGreaterRiftBarRect;

            _summaryCloseCandidateTick = 0;

        }

        private bool HasRiftClosed(int tick,IQuest quest,bool questsReadable,int nativeStart,double progress,bool inGR)
        {
            bool matchingQuest = quest != null
                && (_previousRiftQuestCreated <= 0 || quest.CreatedOn > _previousRiftQuestCreated)
                && (_riftQuestCreated <= 0 || quest.CreatedOn == _riftQuestCreated);
            if (matchingQuest && quest.State == QuestState.completed)
                return true;

            // A repair portal can briefly clear every reading. Only trust a reset
            // immediately after observing the open run in this same town.
            bool town = !inGR && Hud.Game.IsInTown;
            uint townArea = town ? (Hud.Game.Me.SnoArea?.Sno ?? 0u) : 0u;
            if (_townRunArea != townArea) _townRunArea = 0;
            if (_townRunArea != 0 && tick - _townRunSeenTick < 15 && progress <= 0 && !IsGreaterRiftBarVisible()) _townRunArea = 0;
            if (townArea != 0 && _townRunArea == 0 && (progress > 0 || IsGreaterRiftBarVisible()))
            {
                _townRunArea = townArea;
                _townRunSeenTick = tick;
            }

            bool confirmedProgressReset = false;
            if (_riftSummaryActive)
            {
                uint area = Hud.Game.Me.SnoArea?.Sno ?? 0u;
                if (area != _summaryProgressArea)
                {
                    _summaryProgressArea = area;
                    _summaryFullProgressSinceTick = 0;
                    _summarySawStableFullProgress = false;
                    _summaryCloseCandidateTick = 0;
                }

                // A town transition can briefly report zero. Establish a full-progress
                // baseline in the same area before treating a sustained reset as turn-in.
                if (area != 0 && progress >= 99)
                {
                    if (_summaryFullProgressSinceTick == 0) _summaryFullProgressSinceTick = tick;
                    if (tick - _summaryFullProgressSinceTick >= 30) _summarySawStableFullProgress = true;
                }
                else _summaryFullProgressSinceTick = 0;

                bool rewardStep = matchingQuest && IsGreaterRiftRewardStep(quest.QuestStepId);
                if (rewardStep) _summarySawRewardStep = true;
                bool rewardEnded = matchingQuest && _summarySawRewardStep && !rewardStep
                    && (quest.QuestStepId != 0 || quest.State == QuestState.none || nativeStart == 0);
                bool progressReset = progress == 0d;
                // The quest can retain its reward step and the event can retain its start
                // after turn-in. A same-area progress reset is independent of those fields.
                confirmedProgressReset = progressReset && (_summarySawStableFullProgress || rewardEnded);
            }

            bool clearedInTown = town && questsReadable && (progress == 0
                || (progress < 0 && Hud.Game.MaxQuestProgress == 0)) && !IsGreaterRiftBarVisible();
            if (town && confirmedProgressReset && !IsGreaterRiftBarVisible()) return true;
            if (clearedInTown && _townRunArea != 0 && tick - _townRunSeenTick >= 15
                && (quest == null || quest.State == QuestState.none))
            {
                if (_riftSummaryActive) return true;
                // A single missing quest sample during repairs must not erase a live run.
                if (_summaryCloseCandidateTick == 0) _summaryCloseCandidateTick = tick;
                return tick - _summaryCloseCandidateTick >= 3;
            }

            bool closeCandidate = confirmedProgressReset;
            bool knownRun = _riftQuestCreated > 0 || _riftNativeStartTick > 0;
            // A cancelled GR can leave its native start tick behind without a Guardian kill.
            // Without an established town sample keep the original transition grace.
            if (!closeCandidate && clearedInTown
                && (quest == null || quest.State == QuestState.none || quest.State == QuestState.completed))
                closeCandidate = true;
            if (!closeCandidate && questsReadable && quest == null && knownRun)
            {
                bool progressCleared = progress >= 0 && progress < 1;
                // Also clear an abandoned run when its quest, event and progress vanish
                // outside the rift. Missing collections and ordinary portals are ambiguous.
                closeCandidate = _riftSummaryActive
                    ? progressCleared || (nativeStart == 0 && !IsGreaterRiftBarVisible())
                    : !inGR && nativeStart == 0 && progressCleared && !IsGreaterRiftBarVisible();
            }

            if (!closeCandidate)
            {
                _summaryCloseCandidateTick = 0;
                return false;
            }
            if (_summaryCloseCandidateTick == 0) _summaryCloseCandidateTick = tick;
            int confirmTicks = confirmedProgressReset
                ? Math.Min(ConfirmedRiftProgressResetTicks,CompletedRiftTownClearGraceTicks)
                : CompletedRiftTownClearGraceTicks;
            return tick - _summaryCloseCandidateTick >= confirmTicks;
        }

        private void CloseTrackedRift(int tick)
        {
            _closedRiftTick = tick;
            _uptimeRunComplete = true;
            if (_riftNativeStartTick > 0) _uptimeNativeStartTick = _riftNativeStartTick;
            if (_riftQuestCreated > 0) _uptimeQuestCreated = _riftQuestCreated;
            ResetVolatileState(true);
            UpdateNearbyRpSnapshot(false);
        }

        private bool IsUrshiVisible()
        {
            try
            {
                return Hud.Game != null &&
                       Hud.Game.Actors != null &&
                       Hud.Game.Actors.Any(actor =>
                           actor != null &&
                           actor.SnoActor != null &&
                           actor.SnoActor.Sno == ActorSnoEnum._p1_lr_tieredrift_nephalem &&
                           !actor.IsDisabled);
            }
            catch
            {
                return false;
            }
        }


        private void ResetVolatileState(bool clearStrickenStacks)
        {
            _riftSessionActive = false;
            _riftSummaryActive = false;
            _riftStartTick = 0;
            _riftCompleteTick = 0;
            _riftNativeStartTick = _riftQuestCreated = _previousRiftQuestCreated = _previousRiftNativeStartTick = 0;
            _riftWaitingForFreshQuest = false;
            _riftPeakProgress = 0;
            PauseRiftUptime();

            _bossSeenThisRift = false;
            _bossEndTick = 0;

            _lastGreaterRiftBarRect = RectangleF.Empty;
            _summaryGreaterRiftBarRect = RectangleF.Empty;
            _summaryCloseCandidateTick = 0;
            _townRunArea = 0;
            _townRunSeenTick = 0;
            _summaryProgressArea = 0;
            _summaryFullProgressSinceTick = 0;
            _summarySawStableFullProgress = _summarySawRewardStep = false;

            _bossActive = false;
            _bossStartTick = 0;
            _lastGuardTick = 0;
            _killRate = 0;
            _prevPct = 0;
            _prevPctTick = 0;
            _strickenProcByHero.Clear();
            _lastValidStrickenTarget = null;
            _lastValidStrickenTargetKey = 0;
            _lastValidStrickenTargetTick = 0;
            _lastValidStrickenTargetName = "";
            _lastLocalAttackTick = 0;
            _lastLocalAttackState = "";
            _lastLocalAttackAnimation = "";
            ClearPendingStrickenAttribution();

            if (clearStrickenStacks)
                ClearStrickenStacks("explicit-reset", _lastSeenGameTick);
        }

        private void ClearStrickenStacks(string reason, int tick)
        {
            _strickenStacksByHeroAndTarget.Clear();

        }

        private void ClearPendingStrickenAttribution()
        {
            _strickenGlobalDamageSamples.Clear();
        }

        private void UpdateKillRate(int tick)
        {
            if (_prevPctTick <= 0)
            {
                _prevPctTick = tick;
                _prevPct = Hud.Game.RiftPercentage;
                return;
            }

            if (tick - _prevPctTick <= 90)
                return;

            double cur = Hud.Game.RiftPercentage;
            int dt = tick - _prevPctTick;

            if (dt > 0 && cur > _prevPct)
            {
                double instant = (cur - _prevPct) / dt * 60.0;
                _killRate = _killRate * 0.7 + instant * 0.3;
            }

            _prevPct = cur;
            _prevPctTick = tick;
        }

        private void StartBossTimerIfNeeded(int tick, string reason)
        {
            if (_bossStartTick > 0 || _riftSummaryActive)
                return;

            _bossStartTick = tick;
            _bossEndTick = 0;
            _bossActive = true;

        }

        private void UpdateBossState(int tick)
        {
            // Before boss phase/timer starts, scan only once per second.
            // After timer starts, scan every collect tick only to mark visibility/alive state.
            // Missing from AliveMonsters is NOT death.
            if (_bossStartTick <= 0 && tick - _lastGuardTick < 60)
                return;

            _lastGuardTick = tick;

            bool alive = false;

            try
            {
                alive = Hud.Game.AliveMonsters != null &&
                        Hud.Game.AliveMonsters.Any(m => IsRiftGuardianLike(m));
            }
            catch
            {
                alive = false;
            }

            if (alive)
            {
                // Do not start the boss timer from broad boss-priority monster scans.
                // The timer is started only by the native GR guardian phase signal above.
                if (_bossStartTick > 0)
                {
                    _bossSeenThisRift = true;
                    _bossActive = true;
                }

                return;
            }

            // Important:
            // Do not freeze here. The boss can disappear from AliveMonsters when out of range,
            // off-screen, teleporting, phased, or not currently collected by FreeHUD.
            // AfterCollect freezes the timer when the quest or Urshi confirms completion.
        }

        // ── PaintWorld: Greater Rift pylon party floor status ─────────────────
        public void PaintWorld(WorldLayer layer)
        {
            if (layer != WorldLayer.Ground)
                return;

            // Default is now top-layer drawing so HP bars and other world overlays
            // cannot cover READY / MISSING. Keep this path as a compatibility
            // fallback if someone explicitly disables top-layer pylon text.
            if (PylonPartyStatusDrawOnTopLayer)
                return;

            PaintPylonPartyFloorStatusLayer();
        }

        private void PaintPylonPartyFloorStatusLayer()
        {
            if (!ShouldDrawPylonPartyFloorStatus())
                return;

            try
            {
                var pylons = GetActivePylonStatusTargets();

                foreach (var pylon in pylons)
                    DrawPylonPartyFloorStatus(pylon);
            }
            catch
            {
            }
        }

        private bool ShouldDrawPylonPartyFloorStatus()
        {
            if (!ShowPylonPartyFloorStatus)
                return false;

            if (Hud.Game == null || !Hud.Game.IsInGame || Hud.Game.Me == null)
                return false;

            if (Hud.Game.IsInTown)
                return false;

            if (PylonPartyFloorStatusGreaterRiftOnly)
            {
                bool inGreaterRift = false;

                try
                {
                    inGreaterRift =
                        Hud.Game.Me.InGreaterRift ||
                        Hud.Game.SpecialArea == SpecialArea.GreaterRift;
                }
                catch
                {
                    inGreaterRift = false;
                }

                if (!inGreaterRift)
                    return false;
            }

            return true;
        }

        private List<PylonStatusTarget> GetActivePylonStatusTargets()
        {
            var result = new List<PylonStatusTarget>();

            if (Hud.Game == null || Hud.Game.Me == null)
                return result;

            if (PylonPartyStatusUsePylonActors)
            {
                try
                {
                    if (Hud.Game.Shrines != null)
                    {
                        foreach (var actor in Hud.Game.Shrines)
                        {
                            if (actor == null)
                                continue;

                            // PYLONS ONLY. Do not include normal shrines.
                            if (!actor.IsPylon)
                                continue;

                            // Do not draw over used/disabled pylons.
                            if (actor.IsDisabled || actor.IsOperated)
                                continue;

                            AddPylonStatusTargetIfValid(
                                result,
                                actor.WorldId,
                                actor.FloorCoordinate,
                                actor.SnoActor != null ? actor.SnoActor.NameLocalized : s7o_Localization.Get("overlay.rift_info.pylon", "Pylon"));
                        }
                    }
                }
                catch
                {
                }
            }

            if (PylonPartyStatusUsePylonMarkers)
            {
                try
                {
                    if (Hud.Game.Markers != null)
                    {
                        foreach (var marker in Hud.Game.Markers)
                        {
                            if (marker == null)
                                continue;

                            // PYLONS ONLY. Do not include shrine/pool/well markers.
                            if (!marker.IsPylon)
                                continue;

                            // Marker IsUsed should hide consumed pylons when available.
                            if (marker.IsUsed)
                                continue;

                            // If there is a disabled/operated pylon actor at this marker,
                            // skip the marker too. This avoids stale marker text after click.
                            if (HasUsedOrDisabledPylonActorAt(marker.WorldId, marker.FloorCoordinate))
                                continue;

                            AddPylonStatusTargetIfValid(
                                result,
                                marker.WorldId,
                                marker.FloorCoordinate,
                                !string.IsNullOrEmpty(marker.Name) ? marker.Name : s7o_Localization.Get("overlay.rift_info.pylon", "Pylon"));
                        }
                    }
                }
                catch
                {
                }
            }

            return result;
        }

        private void AddPylonStatusTargetIfValid(
            List<PylonStatusTarget> result,
            uint worldId,
            IWorldCoordinate coordinate,
            string name)
        {
            if (result == null)
                return;

            if (worldId == 0)
                return;

            if (coordinate == null || !coordinate.IsValid)
                return;

            try
            {
                if (PylonPartyStatusMaxDistanceYards > 0 &&
                    Hud.Game != null &&
                    Hud.Game.Me != null &&
                    Hud.Game.Me.FloorCoordinate != null &&
                    coordinate.XYDistanceTo(Hud.Game.Me.FloorCoordinate) > PylonPartyStatusMaxDistanceYards)
                {
                    return;
                }
            }
            catch
            {
            }

            try
            {
                foreach (var existing in result)
                {
                    if (existing == null || existing.FloorCoordinate == null)
                        continue;

                    if (existing.WorldId != worldId)
                        continue;

                    if (existing.FloorCoordinate.XYDistanceTo(coordinate) <= PylonPartyStatusDuplicateDistanceYards)
                        return;
                }
            }
            catch
            {
            }

            result.Add(new PylonStatusTarget
            {
                WorldId = worldId,
                FloorCoordinate = coordinate,
                Name = name
            });
        }

        private bool HasUsedOrDisabledPylonActorAt(uint worldId, IWorldCoordinate coordinate)
        {
            if (worldId == 0 || coordinate == null)
                return false;

            try
            {
                if (Hud.Game == null || Hud.Game.Shrines == null)
                    return false;

                foreach (var actor in Hud.Game.Shrines)
                {
                    if (actor == null)
                        continue;

                    // PYLONS ONLY.
                    if (!actor.IsPylon)
                        continue;

                    if (actor.WorldId != worldId)
                        continue;

                    if (actor.FloorCoordinate == null || !actor.FloorCoordinate.IsValid)
                        continue;

                    if (actor.FloorCoordinate.XYDistanceTo(coordinate) > PylonPartyStatusDuplicateDistanceYards)
                        continue;

                    if (actor.IsDisabled || actor.IsOperated)
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private PylonPartyFloorStatus GetPylonPartyFloorStatus(uint pylonWorldId)
        {
            var status = new PylonPartyFloorStatus
            {
                Ready = false,
                Text = "",
                Lines = new List<string>(),
                PartyCount = 0
            };

            if (pylonWorldId == 0)
                return status;

            var missingNames = new List<string>();

            try
            {
                if (Hud.Game == null || Hud.Game.Players == null)
                    return status;

                foreach (var player in Hud.Game.Players)
                {
                    if (player == null)
                        continue;

                    if (!player.IsInGame)
                        continue;

                    status.PartyCount++;

                    bool sameFloor = false;

                    try
                    {
                        sameFloor = player.WorldId == pylonWorldId;
                    }
                    catch
                    {
                        sameFloor = false;
                    }

                    if (!sameFloor)
                        missingNames.Add(GetPylonPartyPlayerName(player));
                }
            }
            catch
            {
                return status;
            }

            if (status.PartyCount <= 0)
                return status;

            if (missingNames.Count == 0)
            {
                status.Ready = true;
                status.Text = s7o_Localization.Get("overlay.rift_info.ready", "READY");
                status.Lines.Add(status.Text);
            }
            else
            {
                status.Ready = false;
                status.Text = s7o_Localization.Get("overlay.rift_info.missing", "MISSING:");
                status.Lines.Add(status.Text);

                foreach (var missingName in missingNames)
                    status.Lines.Add(missingName);
            }

            return status;
        }

        private string GetPylonPartyPlayerName(IPlayer player)
        {
            if (player == null)
                return "?";

            try
            {
                if (!string.IsNullOrEmpty(player.BattleTagAbovePortrait))
                    return player.BattleTagAbovePortrait;
            }
            catch
            {
            }

            try
            {
                if (!string.IsNullOrEmpty(player.HeroName))
                    return player.HeroName;
            }
            catch
            {
            }

            try
            {
                return "P" + (player.Index + 1).ToString(CultureInfo.InvariantCulture);
            }
            catch
            {
            }

            return "?";
        }

        private void DrawPylonPartyFloorStatus(PylonStatusTarget pylon)
        {
            if (pylon == null || pylon.FloorCoordinate == null)
                return;

            try
            {
                if (!pylon.FloorCoordinate.IsValid)
                    return;

                var status = GetPylonPartyFloorStatus(pylon.WorldId);

                if (status == null || status.Lines == null || status.Lines.Count == 0)
                    return;

                var coordinate = pylon.FloorCoordinate
                    .Offset(0, 0, PylonPartyStatusWorldOffsetZ)
                    .ToScreenCoordinate(true, true);

                if (coordinate == null)
                    return;

                float x = coordinate.X;
                float y = coordinate.Y + PylonPartyStatusScreenOffsetY;
                if (Hud == null || Hud.Window == null ||
                    float.IsNaN(x) || float.IsInfinity(x) ||
                    float.IsNaN(y) || float.IsInfinity(y))
                    return;

                var size = Hud.Window.Size;
                float margin = PylonPartyStatusEdgeFollowRangePx;
                if (float.IsNaN(margin) || float.IsInfinity(margin))
                    margin = 0.0f;
                else
                    margin = Math.Max(0.0f, margin);
                if (size.Width <= 0 || size.Height <= 0 ||
                    x < -margin || x > size.Width + margin ||
                    y < -margin || y > size.Height + margin)
                    return;

                float inset = Math.Min(80.0f, Math.Min(size.Width, size.Height) * 0.25f);
                x = Math.Max(inset, Math.Min(size.Width - inset, x));
                y = Math.Max(inset, Math.Min(size.Height - inset, y));

                var font = status.Ready ? PylonReadyFont : PylonMissingFont;

                DrawOutlinedCenteredTextLines(
                    status.Lines,
                    font,
                    PylonStatusOutlineFont,
                    x,
                    y,
                    PylonPartyStatusOutlineRadiusPx,
                    PylonPartyStatusLineGapPx);
            }
            catch
            {
            }
        }


        private void DrawOutlinedCenteredTextLines(
            List<string> lines,
            IFont textFont,
            IFont outlineFont,
            float centerX,
            float topY,
            int outlineRadiusPx,
            float lineGapPx)
        {
            if (lines == null || lines.Count == 0 || textFont == null)
                return;

            try
            {
                float y = topY;

                foreach (var rawLine in lines)
                {
                    if (string.IsNullOrEmpty(rawLine))
                        continue;

                    var textLayout = textFont.GetTextLayout(rawLine);
                    float x = centerX - textLayout.Metrics.Width * 0.5f;

                    if (outlineFont != null && outlineRadiusPx > 0)
                    {
                        var outlineLayout = outlineFont.GetTextLayout(rawLine);

                        for (int ox = -outlineRadiusPx; ox <= outlineRadiusPx; ox++)
                        {
                            for (int oy = -outlineRadiusPx; oy <= outlineRadiusPx; oy++)
                            {
                                if (ox == 0 && oy == 0)
                                    continue;

                                // Draw a compact thick outline, not a huge square blob.
                                if ((ox * ox) + (oy * oy) > outlineRadiusPx * outlineRadiusPx + 1)
                                    continue;

                                outlineFont.DrawText(outlineLayout, x + ox, y + oy);
                            }
                        }
                    }

                    textFont.DrawText(textLayout, x, y);
                    y += textLayout.Metrics.Height + lineGapPx;
                }
            }
            catch
            {
            }
        }

        private void DrawOutlinedCenteredText(
            string text,
            IFont textFont,
            IFont outlineFont,
            float centerX,
            float topY,
            int outlineRadiusPx)
        {
            if (string.IsNullOrEmpty(text) || textFont == null)
                return;

            try
            {
                var textLayout = textFont.GetTextLayout(text);

                float x = centerX - textLayout.Metrics.Width * 0.5f;
                float y = topY;

                if (outlineFont != null && outlineRadiusPx > 0)
                {
                    var outlineLayout = outlineFont.GetTextLayout(text);

                    for (int ox = -outlineRadiusPx; ox <= outlineRadiusPx; ox++)
                    {
                        for (int oy = -outlineRadiusPx; oy <= outlineRadiusPx; oy++)
                        {
                            if (ox == 0 && oy == 0)
                                continue;

                            // Draw a compact thick outline, not a huge square blob.
                            if ((ox * ox) + (oy * oy) > outlineRadiusPx * outlineRadiusPx + 1)
                                continue;

                            outlineFont.DrawText(outlineLayout, x + ox, y + oy);
                        }
                    }
                }

                textFont.DrawText(textLayout, x, y);
            }
            catch
            {
            }
        }

        // ── PaintTopInGame ───────────────────────────────────────────────
        public void PaintTopInGame(ClipState clipState)
        {
            // READY / MISSING is deliberately painted in AfterClip by default.
            // Some HP-bar plugins are also top painters; drawing in BeforeClip can
            // still leave the pylon text underneath them. AfterClip is the safer
            // final overlay pass for this screen-space label.
            if (clipState == ClipState.AfterClip)
            {
                if (PylonPartyStatusDrawOnTopLayer && PylonPartyStatusUseAfterClipTopLayer)
                    PaintPylonPartyFloorStatusLayer();

                // The HUD Menu button is painted in AfterClip at a lower Order.
                if (Hud.Game != null && Hud.Game.IsInGame && Hud.Game.Me != null)
                    DrawRiftUptime();
                else CloseUptimeHover();
                return;
            }

            if (clipState != ClipState.BeforeClip) return;
            if (Hud.Game == null || !Hud.Game.IsInGame || Hud.Game.Me == null) return;

            if (ShowGreaterRiftKeys)
                DrawGreaterRiftKeyLabel();

            bool inGR = !Hud.Game.IsInTown && (Hud.Game.Me.InGreaterRift || Hud.Game.SpecialArea == SpecialArea.GreaterRift);
            bool inNR = !inGR && Hud.Game.RiftPercentage > 0 && !Hud.Game.IsInTown;
            bool showTrackedGr = _riftSessionActive && _riftStartTick > 0 && (Hud.Game.IsInTown || _riftSummaryActive);

            if (!inGR && !inNR && !showTrackedGr)
            {
                if (PylonPartyStatusDrawOnTopLayer && !PylonPartyStatusUseAfterClipTopLayer)
                    PaintPylonPartyFloorStatusLayer();

                return;
            }

            try
            {
                if (inGR || showTrackedGr)
                {
                    if (ShowGreaterRiftMapName && ShouldDrawGreaterRiftMapName())
                        DrawGreaterRiftMapName();

                    var bar = Hud.Render.GreaterRiftBarUiElement;

                    if (bar != null && bar.Visible && inGR && !_riftSummaryActive)
                    {
                        _lastGreaterRiftBarRect = bar.Rectangle;

                        if (ShowNearbyRP)
                            DrawRpPanel(bar);
                    }

                    RectangleF barRect;
                    if (TryGetGreaterRiftBarRect(out barRect))
                    {
                        if (ShowElapsedRiftTimer || ShowBossTimer)
                            DrawRiftTimerStack(barRect);
                    }

                    if (inGR && ShowStricken)
                        DrawStrickenOnSelectedMonster();
                }
                else
                {
                    var bar = Hud.Render.NephalemRiftBarUiElement;

                    if (bar != null && bar.Visible && ShowNearbyRP)
                        DrawRpPanel(bar);
                }
            }
            catch
            {
            }

            // Fallback for users who explicitly disable AfterClip drawing.
            if (PylonPartyStatusDrawOnTopLayer && !PylonPartyStatusUseAfterClipTopLayer)
                PaintPylonPartyFloorStatusLayer();
        }

        private bool ShouldDrawGreaterRiftMapName()
        {
            try
            {
                if (Hud.Game == null
                    || !Hud.Game.IsInGame
                    || Hud.Game.Me == null
                    || Hud.Game.IsInTown)
                    return false;

                // Keep the label through the completed-GR reward phase, but only while the
                // player is physically standing on a generated Rift floor.
                if (!_riftSessionActive && !_riftSummaryActive)
                    return false;

                ISnoArea area = Hud.Game.Me.SnoArea;
                for (int depth = 0; area != null && depth < 3; depth++)
                {
                    string code = area.Code;
                    if (!string.IsNullOrEmpty(code)
                        && code.StartsWith("X1_LR_Level_", StringComparison.OrdinalIgnoreCase))
                        return true;

                    area = area.HostSnoArea;
                }
            }
            catch
            {
            }

            return false;
        }

        private string GetCurrentAreaDisplayName()
        {
            string orekDream = GetOrekDreamDisplayName();
            if (!string.IsNullOrEmpty(orekDream))
                return orekDream;

            string sceneCode;
            try
            {
                sceneCode = Hud.Game != null && Hud.Game.Me != null
                    && Hud.Game.Me.Scene != null && Hud.Game.Me.Scene.SnoScene != null
                    ? Hud.Game.Me.Scene.SnoScene.Code
                    : string.Empty;
            }
            catch
            {
                sceneCode = string.Empty;
            }

            if (string.IsNullOrEmpty(sceneCode))
                return string.Empty;

            for (int i = 0; i < GreaterRiftMapIdentities.Length; i++)
            {
                GreaterRiftMapIdentity map = GreaterRiftMapIdentities[i];
                if (map != null && map.Match(sceneCode))
                    return s7o_Localization.Display(map.Name);
            }

            return string.Empty;
        }

        private string GetOrekDreamDisplayName()
        {
            try
            {
                if (_nativeAreaNameUi == null)
                    return string.Empty;

                _nativeAreaNameUi.Refresh();
                if (!_nativeAreaNameUi.Visible)
                    return string.Empty;

                string nativeName = _nativeAreaNameUi.ReadText(Encoding.UTF8, true);
                string localizedOrek = s7o_Localization.Get(
                    "overlay.rift_fishing.orek_dream",
                    "Orek's Dream");

                if (string.IsNullOrWhiteSpace(nativeName) || string.IsNullOrWhiteSpace(localizedOrek))
                    return string.Empty;

                nativeName = nativeName.Trim();
                localizedOrek = localizedOrek.Trim();

                return nativeName.StartsWith(localizedOrek, StringComparison.OrdinalIgnoreCase)
                    ? localizedOrek
                    : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private void DrawGreaterRiftMapName()
        {
            if (!ShowGreaterRiftMapName || !ShouldDrawGreaterRiftMapName()
                || GreaterRiftMapNameFont == null)
                return;

            try
            {
                if (Hud.Render.UiHidden)
                    return;

                var minimap = Hud.Render.MinimapUiElement;
                if (minimap == null || !minimap.Visible)
                    return;

                RectangleF rect = minimap.Rectangle;
                if (rect.Width <= 0.0f || rect.Height <= 0.0f)
                    return;

                string text = GetCurrentAreaDisplayName();
                if (string.IsNullOrWhiteSpace(text))
                    return;

                var layout = GreaterRiftMapNameFont.GetTextLayout(text);
                float x = rect.Left + GreaterRiftMapNameOffsetX;
                float y = rect.Top + GreaterRiftMapNameOffsetY;

                DrawOutlinedCenteredText(
                    text,
                    GreaterRiftMapNameFont,
                    GreaterRiftMapNameOutlineFont,
                    x + layout.Metrics.Width * 0.5f,
                    y,
                    1);
            }
            catch
            {
            }
        }

        private void DrawGreaterRiftKeyLabel()
        {
            if (GreaterRiftKeyDecorator == null || Hud.Render.UiHidden)
                return;

            if (Hud.Game.MapMode == MapMode.WaypointMap ||
                Hud.Game.MapMode == MapMode.ActMap ||
                Hud.Game.MapMode == MapMode.Map)
                return;

            try
            {
                var bottomHud = Hud.Render.InGameBottomHudUiElement;
                if (bottomHud == null)
                    return;

                RectangleF uiRect = bottomHud.Rectangle;
                if (uiRect.Width <= 0.0f || uiRect.Height <= 0.0f)
                    return;

                float x = uiRect.Left + uiRect.Width * GreaterRiftKeyLabelX;
                float y = uiRect.Top + uiRect.Height * GreaterRiftKeyLabelY;
                float w = uiRect.Width * GreaterRiftKeyLabelWidth;
                float h = uiRect.Height * GreaterRiftKeyLabelHeight;

                // Match the Blood Shard label itself: keep the full rectangle available to
                // the numeric count so large (3-4 digit) key totals never compete with an icon.
                GreaterRiftKeyDecorator.Paint(x, y, w, h, HorizontalAlign.Center);
            }
            catch
            {
            }
        }

        private void PauseRiftUptime()
        {
            _uptimeLastTick = -1;
            _uptimeLastMask = _uptimeLastSquirt = 0;
        }

        private bool IsCompletedUptimeRun(int nativeStart,int questCreated)
        {
            if (!_uptimeRunComplete) return false;
            if (nativeStart > 0 && _uptimeNativeStartTick > 0)
                return nativeStart == _uptimeNativeStartTick;

            return questCreated > 0 && questCreated == _uptimeQuestCreated;
        }

        private void BeginRiftUptime()
        {
            PauseRiftUptime();
            _closedRiftTick = 0;
            _uptimeNativeStartTick = _uptimeQuestCreated = 0;
            _uptimeRunComplete = false;
            _uptimeGearTick = -1;
        }

        private void ResetRiftUptime()
        {
            BeginRiftUptime();
            ClearUptimeTotals();
            _uptimeGearMask = 1 << UptimeOculus;
            CloseUptimeHover();
        }

        private void ClearUptimeTotals()
        {
            PauseRiftUptime();
            _uptimeEligibleTicks = _uptimeSquirtStackTicks = 0;
            Array.Clear(_uptimeOnTicks,0,_uptimeOnTicks.Length);
        }

        private static int ValidUptimeDelta(int lastTick,int tick)
        {
            int delta = tick - lastTick;
            return lastTick >= 0 && delta > 0 && delta <= 60 ? delta : 0;
        }

        private void SampleRiftUptime(int tick,int activeMask,int squirt)
        {
            int delta = ValidUptimeDelta(_uptimeLastTick,tick);
            if (delta > 0)
            {
                _uptimeEligibleTicks += delta;
                for (int i = 0;i < _uptimeOnTicks.Length;i++)
                    if ((_uptimeLastMask & (1 << i)) != 0) _uptimeOnTicks[i] += delta;
                _uptimeSquirtStackTicks += (long)delta * _uptimeLastSquirt;
            }
            _uptimeLastTick = tick;
            _uptimeLastMask = activeMask;
            _uptimeLastSquirt = squirt;
        }

        private void UpdateRiftUptime(int tick,IPlayer me)
        {
            if (!ShowBuffUptime || Hud.Game.IsPaused || Hud.Game.IsInTown || me.IsDead
                || me.IsDeadSafeCheck || !me.HasValidActor || me.Powers == null)
            {
                PauseRiftUptime();
                return;
            }
            if (me.Powers.BuffIsActive(Hud.Sno.SnoPowers.Generic_ActorGhostedBuff.Sno))
            {
                PauseRiftUptime();
                return;
            }

            RefreshUptimeGear(tick,me);
            int active = 0, squirt = 0;
            var powers = Hud.Sno.SnoPowers;
            if (me.Powers.BuffIsActive(powers.OculusRing.Sno,2)) active |= 1 << UptimeOculus;
            if ((_uptimeGearMask & (1 << UptimeFlyingDragon)) != 0)
            {
                var buff = me.Powers.GetBuff(powers.FlyingDragon.Sno);
                if (IsFlyingDragonProcActive(buff?.TimeLeftSeconds)) active |= 1 << UptimeFlyingDragon;
            }
            if ((_uptimeGearMask & (1 << UptimeSquirt)) != 0)
            {
                var buff = me.Powers.GetBuff(powers.SquirtsNecklace.Sno);
                if (buff != null && buff.Active) squirt = SquirtUptimeStacks(buff.IconCounts);
            }
            SampleRiftUptime(tick,active,squirt);
        }

        private static bool IsFlyingDragonProcActive(double[] remaining)
        {
            // Slot 0 persists while equipped. Slot 1 times the attack-speed proc.
            return remaining != null && remaining.Length > 1 && remaining[1] > 0
                && !double.IsInfinity(remaining[1]);
        }

        private static int SquirtUptimeStacks(int[] counts)
        {
            int stacks = 0;
            if (counts != null)
                foreach (int count in counts) stacks = Math.Max(stacks,count);
            return Math.Min(10,stacks);
        }

        private void RefreshUptimeGear(int tick,IPlayer me)
        {
            if (_uptimeGearTick >= 0 && tick - _uptimeGearTick < 60) return;
            var powers = Hud.Sno.SnoPowers;
            uint squirt = powers.SquirtsNecklace.Sno, dragon = powers.FlyingDragon.Sno;
            int mask = (1 << UptimeOculus)
                | UptimeItemMask(me.CubeSnoItem1,squirt,dragon) | UptimeItemMask(me.CubeSnoItem2,squirt,dragon)
                | UptimeItemMask(me.CubeSnoItem3,squirt,dragon) | UptimeItemMask(me.CubeSnoItem4,squirt,dragon);
            var items = Hud.Game.Items;
            if (items == null) return;
            foreach (var item in items)
            {
                if (item == null || (item.Location != ItemLocation.Neck
                    && item.Location != ItemLocation.RightHand && item.Location != ItemLocation.LeftHand)) continue;
                mask |= UptimeItemMask(item.SnoItem,squirt,dragon);
            }
            _uptimeGearMask = mask;
            _uptimeGearTick = tick;
        }

        private static int UptimeItemMask(ISnoItem item,uint squirt,uint dragon)
        {
            var power = item?.LegendaryPower;
            if (power == null) return 0;
            if (power.Sno == squirt) return 1 << UptimeSquirt;
            return power.Sno == dragon ? 1 << UptimeFlyingDragon : 0;
        }

        private static int SelectUptimeMetric(int selection,int available,bool monk)
        {
            if (selection >= 0 && selection <= UptimeFlyingDragon && (available & (1 << selection)) != 0)
                return selection;
            return monk && (available & (1 << UptimeFlyingDragon)) != 0 ? UptimeFlyingDragon : UptimeOculus;
        }

        private static double RatioForUptime(int row,long ticks,long onTicks,long stackTicks)
        {
            if (ticks <= 0) return double.NaN;
            return row == UptimeSquirt ? stackTicks / (10.0 * ticks) : onTicks / (double)ticks;
        }

        private string UptimeValue(int row,CultureInfo culture)
        {
            double value = RatioForUptime(row,_uptimeEligibleTicks,_uptimeOnTicks[row],_uptimeSquirtStackTicks);
            return (double.IsNaN(value) ? 0d : value * 100).ToString("0.0",culture) + "%";
        }

        private string UptimeName(int row)
        {
            var powers = Hud.Sno.SnoPowers;
            if (row == UptimeOculus) return powers.OculusRing.NameLocalized ?? "Oculus";
            if (row == UptimeFlyingDragon) return powers.FlyingDragon.NameLocalized ?? "Flying Dragon";
            return s7o_Localization.Format("overlay.rift_info.uptime.weighted", "{0} (weighted)",
                powers.SquirtsNecklace.NameLocalized ?? "Squirt's Necklace");
        }

        private void CloseUptimeHover()
        {
            CollapseUptimePanel();
            _uptimeButtons = null;
        }

        private void CollapseUptimePanel()
        {
            _uptimeExpanded = false;
            _uptimeHoverRow = -1;
        }

        private UptimeControl UptimeControlAt(int x,int y)
        {
            var buttons = _uptimeButtons;
            if (buttons == null || !Enabled || !ShowBuffUptime) return UptimeControl.None;
            if (buttons.Pin.Contains(x,y)) return UptimeControl.Pin;
            return buttons.Reset.Contains(x,y) ? UptimeControl.Reset : UptimeControl.None;
        }

        public bool MouseClickShouldBeBlocked(MouseButtons button,int x,int y)
        {
            return button == MouseButtons.Left && UptimeControlAt(x,y) != UptimeControl.None;
        }

        public bool MouseDown(MouseButtons button)
        {
            if (button != MouseButtons.Left) return false;
            _uptimePressedControl = UptimeControlAt(Hud.Window.CursorX,Hud.Window.CursorY);
            return _uptimePressedControl != UptimeControl.None;
        }

        public bool MouseUp(MouseButtons button)
        {
            if (button != MouseButtons.Left) return false;
            var pressed = _uptimePressedControl;
            _uptimePressedControl = UptimeControl.None;
            if (pressed == UptimeControl.None) return false;
            if (pressed == UptimeControlAt(Hud.Window.CursorX,Hud.Window.CursorY))
            {
                if (pressed == UptimeControl.Pin)
                {
                    _uptimePinned = !_uptimePinned;
                    CollapseUptimePanel();
                }
                else ClearUptimeTotals();
            }
            return true;
        }

        private static bool TryLayoutPinnedUptime(float width,float height,float panelWidth,
            float panelHeight,RectangleF orb,out RectangleF panel)
        {
            panel = RectangleF.Empty;
            float gap = Math.Max(5,height * .006f);
            float left = width - gap - panelWidth;
            if (left < gap || panelHeight <= 0) return false;
            // Leave room for the bottom-right social buttons and their badges.
            float bottom = height * .90f - gap;
            float orbRight = Math.Max(orb.Right,width * .5f + height * .54f);
            if (left < orbRight + gap)
            {
                float orbTop = orb.Height > 0 ? orb.Top : height * .83f;
                bottom = Math.Min(bottom,orbTop - gap);
            }
            if (bottom - panelHeight < gap) return false;
            panel = new RectangleF(left,bottom - panelHeight,panelWidth,panelHeight);
            return true;
        }

        private void DrawUptimeButtons(RectangleF label,int x,int y)
        {
            float size = label.Height;
            var reset = new RectangleF(label.Right - size,label.Top,size,size);
            var pin = new RectangleF(reset.Left - size - UptimeButtonGap,label.Top,size,size);
            var buttons = _uptimeButtons;
            if (buttons == null || !buttons.Reset.Equals(reset) || !buttons.Pin.Equals(pin))
                _uptimeButtons = new UptimeButtons(pin,reset);

            if (reset.Contains(x,y))
            {
                _uptimeHighlight.DrawRectangle(reset);
                _uptimeHoverOutline.DrawRectangle(reset);
            }
            if (_uptimePinned || pin.Contains(x,y)) _uptimeHighlight.DrawRectangle(pin);

            float r = size * .5f, rx = reset.Left + r, px = pin.Left + r, cy = label.Top + r;
            _uptimeHoverOutline.DrawLine(rx - 3,cy - 3,rx + 3,cy + 3);
            _uptimeHoverOutline.DrawLine(rx + 3,cy - 3,rx - 3,cy + 3);

            // Angled pushpin outline with a diagonal needle.
            _uptimePinStroke.DrawLine(px,cy - 5,px + 5,cy);
            _uptimePinStroke.DrawLine(px + 5,cy,px + 4,cy + 1);
            _uptimePinStroke.DrawLine(px + 4,cy + 1,px + 3,cy);
            _uptimePinStroke.DrawLine(px + 3,cy,px + 1,cy + 2);
            _uptimePinStroke.DrawLine(px + 1,cy + 2,px - 2,cy - 1);
            _uptimePinStroke.DrawLine(px - 2,cy - 1,px + 1,cy - 4);
            _uptimePinStroke.DrawLine(px - .5f,cy + .5f,px - 4,cy + 4);
        }

        private static bool TryLayoutUptime(RectangleF bottom,float viewportWidth,float viewportHeight,
            float labelWidth,float labelHeight,float panelWidth,float panelHeight,out RectangleF label,out RectangleF panel)
        {
            label = panel = RectangleF.Empty;
            if (bottom.Width <= 0 || bottom.Height <= 0 || viewportWidth <= 0 || viewportHeight <= 0) return false;
            float gap = Math.Max(4,bottom.Height * .04f), right = viewportWidth - gap;
            if (panelWidth > right - gap || labelWidth > right - gap) return false;
            // The default Blood Shard decorator uses x=.664, width=.038, y=.88.
            float x = Math.Max(gap,bottom.Left + bottom.Width * .702f + gap);
            float y = Math.Min(viewportHeight - 1,bottom.Bottom) - labelHeight;
            if (x + labelWidth > right)
            {
                x = right - labelWidth;
                y = Math.Min(y,bottom.Top + bottom.Height * .88f - labelHeight - gap);
            }
            float panelX = Math.Max(gap,Math.Min(x,right - panelWidth));
            if (panelX < bottom.Left + bottom.Width * .702f)
                y = Math.Min(y,bottom.Top + bottom.Height * .88f);
            if (y < panelHeight + gap) return false;
            label = new RectangleF(x,y,labelWidth,labelHeight);
            panel = new RectangleF(panelX,y - panelHeight,panelWidth,panelHeight);
            return true;
        }

        private int TrackUptimeHover(int row,int now)
        {
            if (row != _uptimeHoverRow)
            {
                _uptimeHoverRow = row;
                _uptimeHoverAt = now;
            }
            return row >= 0 && unchecked(now - _uptimeHoverAt) >= UptimeHoverDwellMs ? row : -1;
        }

        private void DrawRiftUptime()
        {
            if (!ShowBuffUptime || Hud.Render.UiHidden || !Hud.Window.IsForeground || Hud.Game.IsLoading)
            {
                CloseUptimeHover();
                return;
            }

            // A popup can hide the action bar or temporarily clear its bounds.
            var bottom = Hud.Render.InGameBottomHudUiElement?.Rectangle ?? RectangleF.Empty;
            if (bottom.Width > 0 && bottom.Height > 0) _uptimeBottomHudBounds = bottom;
            else bottom = _uptimeBottomHudBounds;
            var culture = RiftNumberCulture();
            var me = Hud.Game.Me;
            bool monk = me.HeroClassDefinition != null && me.HeroClassDefinition.HeroClass == HeroClass.Monk;
            int selected = SelectUptimeMetric(_uptimeUserSelection,_uptimeGearMask,monk);
            const string formatKey = "overlay.rift_info.uptime.label";
            const string format = "{0} Uptime";
            float pad = Math.Max(4,bottom.Height * .045f);
            var exemplar = _uptimeLabelFont.GetTextLayout(s7o_Localization.Format(formatKey,format,"100.0%"));
            float textWidth = exemplar.Metrics.Width + 2 * Math.Max(3,bottom.Height * .022f);
            float labelHeight = Math.Max(14,(float)Math.Ceiling(exemplar.Metrics.Height) + 2);
            float labelWidth = textWidth + 2 * (labelHeight + UptimeButtonGap);
            var valueMetrics = _uptimeFont.GetTextLayout("100.0%").Metrics;
            float rowHeight = Math.Max(17,valueMetrics.Height + 6);
            var mouseX = Hud.Window.CursorX;
            var mouseY = Hud.Window.CursorY;

            var hint = _uptimeHintFont.GetTextLayout(s7o_Localization.Get("overlay.rift_info.uptime.hover","Hover to select"));
            var names = new SharpDX.DirectWrite.TextLayout[3];
            int rows = 0;
            float panelWidth = Math.Max(textWidth,hint.Metrics.Width + pad * 2);
            for (int i = 0;i < names.Length;i++)
            {
                if ((_uptimeGearMask & (1 << i)) == 0) continue;
                names[i] = _uptimeFont.GetTextLayout(UptimeName(i));
                panelWidth = Math.Max(panelWidth,names[i].Metrics.Width + valueMetrics.Width + pad * 5);
                rows++;
            }

            float headerHeight = Math.Max(19,hint.Metrics.Height + pad);
            float panelHeight = headerHeight + rowHeight * rows + pad;
            RectangleF label,panel;
            var viewport = Hud.Window.Size;
            bool hoverLayout = TryLayoutUptime(bottom,viewport.Width,viewport.Height,
                labelWidth,labelHeight,panelWidth,panelHeight,out label,out panel);
            if (!hoverLayout && !TryLayoutUptime(bottom,viewport.Width,viewport.Height,
                    labelWidth,labelHeight,labelWidth,0,out label,out panel))
            {
                CloseUptimeHover();
                return;
            }

            bool showPanel;
            if (_uptimePinned)
            {
                var orb = _uptimeResourceOrb?.Rectangle ?? RectangleF.Empty;
                showPanel = TryLayoutPinnedUptime(viewport.Width,viewport.Height,panelWidth,panelHeight,orb,out panel);
            }
            else
                showPanel = hoverLayout && (label.Contains(mouseX,mouseY)
                    || (_uptimeExpanded && panel.Contains(mouseX,mouseY)));

            if (showPanel)
            {
                if (!_uptimeLastLabel.Equals(label) || !_uptimeLastPanel.Equals(panel)) _uptimeHoverRow = -1;
                _uptimeLastLabel = label;
                _uptimeLastPanel = panel;
                _uptimeExpanded = true;
                (_uptimePinned ? _uptimePinnedBackground : _uptimeBackground)
                    .DrawRectangle(panel.Left,panel.Top,panel.Width,panel.Height);
                _uptimeHintFont.DrawText(hint,panel.Left + pad,panel.Top + pad * .5f);
                float y = panel.Top + headerHeight;
                int hoverRow = -1;
                for (int i = 0;i < names.Length;i++)
                {
                    if (names[i] == null) continue;
                    if (new RectangleF(panel.Left,y,panel.Width,rowHeight).Contains(mouseX,mouseY))
                        hoverRow = i;
                    y += rowHeight;
                }

                int choice = TrackUptimeHover(hoverRow,Environment.TickCount);
                if (choice >= 0) _uptimeUserSelection = selected = choice;
                y = panel.Top + headerHeight;
                for (int i = 0;i < names.Length;i++)
                {
                    if (names[i] == null) continue;
                    if (i == selected)
                        _uptimeHighlight.DrawRectangle(panel.Left + 1,y,panel.Width - 2,rowHeight);
                    else if (i == hoverRow)
                        _uptimeHoverOutline.DrawRectangle(panel.Left + 1,y + 1,panel.Width - 2,rowHeight - 2);
                    (i == selected ? _uptimeGreen : _uptimeRed).DrawEllipse(
                        panel.Left + pad * 1.25f,y + rowHeight * .5f,2.5f,2.5f);
                    var name = names[i];
                    _uptimeFont.DrawText(name,panel.Left + pad * 2.4f,y + (rowHeight - name.Metrics.Height) * .5f);
                    var value = _uptimeFont.GetTextLayout(UptimeValue(i,culture));
                    _uptimeFont.DrawText(value,panel.Right - pad - value.Metrics.Width,y + (rowHeight - value.Metrics.Height) * .5f);
                    y += rowHeight;
                }
            }
            else CollapseUptimePanel();

            var text = _uptimeLabelFont.GetTextLayout(s7o_Localization.Format(formatKey,format,UptimeValue(selected,culture)));
            _uptimeBackground.DrawRectangle(label.Left,label.Top,label.Width,label.Height);
            _uptimeLabelFont.DrawText(text,label.Left + (textWidth - text.Metrics.Width) * .5f,
                label.Top + (label.Height - text.Metrics.Height) * .5f);
            DrawUptimeButtons(label,mouseX,mouseY);
        }

        // ── Nearby RP panel ──────────────────────────────────────────────
        private void DrawRpPanel(IUiElement bar)
        {
            if (Hud.Game.RiftPercentage >= 100.0)
                return;

            if (!_nearbyRpSnapshotValid || _nearbyRpSnapshot.TotalRP < 0.001)
                return;

            NearbyRpSnapshot rp = _nearbyRpSnapshot;

            double remaining = Math.Max(0.0, 100.0 - Hud.Game.RiftPercentage);

            bool eliteSpawns = rp.EliteRP >= remaining;
            bool trashSpawns = rp.TrashRP >= remaining;
            bool totalSpawns = rp.TotalRP >= remaining;

            SpawnAlertKind alert = GetSpawnAlertKind(eliteSpawns, trashSpawns, totalSpawns);

            float x = bar.Rectangle.Left;
            float y = bar.Rectangle.Bottom + bar.Rectangle.Height * 1.5f + NearbyRpOffsetY;
            float lh = 18.0f;

            IFont totalFont = RpFont;
            IFont eliteFont = eliteSpawns ? RpYellowFont : RpFont;
            IFont trashFont = trashSpawns ? RpRedFont : RpFont;

            if (alert == SpawnAlertKind.EitherEliteOrTrash)
                totalFont = RpOrangeFont;
            else if (alert == SpawnAlertKind.EliteAndTrash)
                totalFont = RpPurpleFont;

            DrawRpLine("TotalRP", rp.TotalRP, x, y, totalFont); y += lh;
            DrawRpLine("EliteRP", rp.EliteRP, x, y, eliteFont); y += lh;
            DrawRpLine("TrashRP", rp.TrashRP, x, y, trashFont); y += lh;

            if (ShowSpawnAlert && alert != SpawnAlertKind.None)
                DrawSpawnAlert(GetSpawnAlertText(alert), x, y + 2.0f, alert);

        }

        private enum SpawnAlertKind
        {
            None,
            EliteOnly,
            TrashOnly,
            EitherEliteOrTrash,
            EliteAndTrash
        }

        private enum StrickenDamageSourceMatch
        {
            None,
            ExactAcd,
            AnnIdWithRecentLocalAttack
        }

        private SpawnAlertKind GetSpawnAlertKind(bool eliteSpawns, bool trashSpawns, bool totalSpawns)
        {
            if (eliteSpawns && trashSpawns)
                return SpawnAlertKind.EitherEliteOrTrash;

            if (eliteSpawns)
                return SpawnAlertKind.EliteOnly;

            if (trashSpawns)
                return SpawnAlertKind.TrashOnly;

            if (totalSpawns)
                return SpawnAlertKind.EliteAndTrash;

            return SpawnAlertKind.None;
        }

        private string GetSpawnAlertText(SpawnAlertKind kind)
        {
            switch (kind)
            {
                case SpawnAlertKind.EliteOnly:
                    return s7o_Localization.Get("overlay.rift_info.kill_elite", "KILL ELITE");

                case SpawnAlertKind.TrashOnly:
                    return s7o_Localization.Get("overlay.rift_info.kill_trash", "KILL TRASH");

                case SpawnAlertKind.EitherEliteOrTrash:
                    return s7o_Localization.Get("overlay.rift_info.kill_either", "KILL ELITE OR TRASH");

                case SpawnAlertKind.EliteAndTrash:
                    return s7o_Localization.Get("overlay.rift_info.kill_both", "KILL ELITE AND TRASH");

                default:
                    return "";
            }
        }

        private IFont GetRpFont(SpawnAlertKind kind, bool bright)
        {
            switch (kind)
            {
                case SpawnAlertKind.EliteOnly:
                    return RpYellowFont;

                case SpawnAlertKind.TrashOnly:
                    return RpRedFont;

                case SpawnAlertKind.EitherEliteOrTrash:
                    return RpOrangeFont;

                case SpawnAlertKind.EliteAndTrash:
                    return RpPurpleFont;

                default:
                    return RpFont;
            }
        }

        private void DrawSpawnAlert(string text, float x, float y, SpawnAlertKind kind)
        {
            if (string.IsNullOrEmpty(text))
                return;

            bool bright = ((Hud.Game.CurrentGameTick / (int)Math.Max(1.0, SpawnAlertPulseSpeed)) % 2) == 0;

            IFont font;

            if (kind == SpawnAlertKind.EliteOnly)
                font = bright ? AlertYellowBrightFont : AlertYellowDimFont;
            else if (kind == SpawnAlertKind.TrashOnly)
                font = bright ? AlertRedBrightFont : AlertRedDimFont;
            else if (kind == SpawnAlertKind.EitherEliteOrTrash)
                font = bright ? AlertOrangeBrightFont : AlertOrangeDimFont;
            else if (kind == SpawnAlertKind.EliteAndTrash)
                font = bright ? AlertPurpleBrightFont : AlertPurpleDimFont;
            else
                return;

            font.DrawText(text, x, y);
        }

        private void UpdateNearbyRpSnapshot(bool enabled)
        {
            _nearbyRpSnapshotValid = false;
            _nearbyRpSnapshot.Reset();
            _nearbyRpBluePacks.Clear();
            _nearbyRpYellowPacks.Clear();

            if (!enabled || Hud == null || Hud.Game == null)
                return;

            double maxProg = Hud.Game.MaxQuestProgress;
            if (maxProg <= 0)
                return;

            var monsters = Hud.Game.AliveMonsters;
            if (monsters == null)
                return;

            foreach (var m in monsters)
            {
                if (!ShouldCountMonsterForNearbyRp(m))
                    continue;

                double bodyPct = GetMonsterBodyProgressPct(m, maxProg);
                bool isRareMinion = m.Rarity == ActorRarity.RareMinion;

                if (m.Rarity == ActorRarity.Champion)
                {
                    _nearbyRpSnapshot.EliteBodyPct += bodyPct;

                    ElitePackKey key = GetPackKey(m);
                    if (_nearbyRpBluePacks.Add(key))
                    {
                        _nearbyRpSnapshot.BluePacks++;
                        _nearbyRpSnapshot.EliteOrbPct += GetBluePackOrbPct();
                    }

                    continue;
                }

                if (m.Rarity == ActorRarity.Rare)
                {
                    _nearbyRpSnapshot.EliteBodyPct += bodyPct;

                    ElitePackKey key = GetPackKey(m);
                    if (_nearbyRpYellowPacks.Add(key))
                    {
                        _nearbyRpSnapshot.YellowPacks++;
                        _nearbyRpSnapshot.EliteOrbPct += GetYellowPackOrbPct();
                    }

                    continue;
                }

                if (isRareMinion)
                {
                    _nearbyRpSnapshot.RareMinions++;

                    if (CountRareMinionBodyAsEliteRP)
                        _nearbyRpSnapshot.EliteBodyPct += bodyPct;
                    else
                        _nearbyRpSnapshot.TrashBodyPct += bodyPct;

                    continue;
                }

                if (m.IsElite)
                {
                    _nearbyRpSnapshot.EliteBodyPct += bodyPct;
                    continue;
                }

                _nearbyRpSnapshot.TrashBodyPct += bodyPct;
            }

            _nearbyRpSnapshotValid = true;
        }

        private bool ShouldCountMonsterForNearbyRp(IMonster m)
        {
            if (m == null || !m.IsAlive || m.SnoMonster == null)
                return false;

            if (m.NormalizedXyDistanceToMe > NearbyRangeYards)
                return false;

            if (m.SnoMonster.RiftProgression <= 0)
                return false;

            // Do not count guardian/boss/unique/keywarden-style monsters for nearby spawn prediction.
            // The panel is for spawning the guardian, not boss phase.
            if (IsRiftGuardianLike(m))
                return false;

            if (m.SnoMonster.IsUnique &&
                m.Rarity != ActorRarity.Rare &&
                m.Rarity != ActorRarity.Champion &&
                m.Rarity != ActorRarity.RareMinion)
            {
                return false;
            }

            return true;
        }

        private double GetMonsterBodyProgressPct(IMonster m, double maxProg)
        {
            if (m == null || m.SnoMonster == null || maxProg <= 0)
                return 0.0;

            return m.SnoMonster.RiftProgression / maxProg * 100.0;
        }

        private double GetBluePackOrbPct()
        {
            double orbs = BlueChampionBaseOrbCount;

            if (AssumeReaperSealExtraOrb)
                orbs += ReaperSealExtraOrbCount;

            return orbs * ProgressOrbPct;
        }

        private double GetYellowPackOrbPct()
        {
            double orbs = YellowRareBaseOrbCount;

            if (AssumeReaperSealExtraOrb)
                orbs += ReaperSealExtraOrbCount;

            return orbs * ProgressOrbPct;
        }

        private ElitePackKey GetPackKey(IMonster m)
        {
            if (m == null)
                return default(ElitePackKey);

            try
            {
                if (m.Pack != null)
                {
                    return new ElitePackKey
                    {
                        Kind = 1,
                        A = m.Pack.GetHashCode()
                    };
                }
            }
            catch
            {
            }

            try
            {
                if (m.FloorCoordinate != null)
                {
                    return new ElitePackKey
                    {
                        Kind = 2,
                        A = (int)m.Rarity,
                        B = unchecked((int)m.SnoMonster.Sno),
                        C = (int)(m.FloorCoordinate.X / 80.0f),
                        D = (int)(m.FloorCoordinate.Y / 80.0f)
                    };
                }
            }
            catch
            {
            }

            return new ElitePackKey
            {
                Kind = 3,
                A = (int)m.Rarity,
                B = unchecked((int)m.SnoMonster.Sno),
                C = unchecked((int)m.AcdId)
            };
        }

        private void DrawRpLine(string label, double pct, float x, float y, IFont font)
        {
            label = s7o_Localization.Display(label);
            string timeStr = "--";

            if (_killRate > 0.001 && pct > 0)
            {
                double sec = pct / _killRate;
                var ts = TimeSpan.FromSeconds(sec);
                timeStr = s7o_Localization.Format("overlay.rift_info.duration", "{0}m {1:D2}s", (int)ts.TotalMinutes, ts.Seconds);
            }

            string text = string.Format(
                CultureInfo.InvariantCulture,
                "{0,-8} {1:F2}% = {2}",
                label,
                pct,
                timeStr
            );

            (font ?? RpFont).DrawText(text, x, y);
        }

        // ── Timers ───────────────────────────────────────────────────────
        private bool TryReadLiveGreaterRiftBarRect(out RectangleF rect)
        {
            rect = RectangleF.Empty;

            try
            {
                var bar = Hud.Render.GreaterRiftBarUiElement;

                if (bar != null)
                {
                    RectangleF r = bar.Rectangle;

                    if (r.Width > 0.0f && r.Height > 0.0f)
                    {
                        rect = r;
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private bool TryGetGreaterRiftBarRect(out RectangleF rect)
        {
            rect = RectangleF.Empty;

            if (_riftSummaryActive &&
                !_summaryGreaterRiftBarRect.IsEmpty &&
                _summaryGreaterRiftBarRect.Width > 0.0f &&
                _summaryGreaterRiftBarRect.Height > 0.0f)
            {
                rect = _summaryGreaterRiftBarRect;
                return true;
            }

            RectangleF liveRect;
            if (TryReadLiveGreaterRiftBarRect(out liveRect))
            {
                var bar = Hud.Render.GreaterRiftBarUiElement;

                if (bar != null && bar.Visible && !_riftSummaryActive)
                    _lastGreaterRiftBarRect = liveRect;

                rect = liveRect;
                return true;
            }

            if (!_lastGreaterRiftBarRect.IsEmpty &&
                _lastGreaterRiftBarRect.Width > 0.0f &&
                _lastGreaterRiftBarRect.Height > 0.0f)
            {
                rect = _lastGreaterRiftBarRect;
                return true;
            }

            // On a fast kill or a town transition the native bar can be unavailable.
            // Use the normal right-side timer area until genuine bounds are observed.
            var window = Hud.Window;
            if (!_riftSessionActive || window == null) return false;
            var size = window.Size;
            if (size.Width <= 0 || size.Height <= 0) return false;
            float barWidth = Math.Min(size.Width * .32f,size.Height * .30f);
            rect = new RectangleF(size.Width - barWidth - size.Height * .015f,
                size.Height * .54f,barWidth,size.Height * .035f);
            return true;
        }

        private int GetRiftElapsedTicks()
        {
            int startTick = _riftStartTick;
            if (startTick <= 0)
                return -1;

            int endTick = _riftCompleteTick > 0
                ? _riftCompleteTick
                : Hud.Game.CurrentGameTick;

            int elapsed = endTick - startTick;

            if (elapsed < 0)
                return 0;

            // Display correction only. Keep compact and configurable.
            elapsed += RiftElapsedDisplayOffsetTicks;

            return elapsed < 0 ? 0 : elapsed;
        }

        private int GetBossElapsedTicks()
        {
            if (_bossStartTick <= 0)
                return -1;

            int endTick = _bossEndTick > 0
                ? _bossEndTick
                : (_riftCompleteTick > 0 ? _riftCompleteTick : Hud.Game.CurrentGameTick);

            int elapsed = endTick - _bossStartTick;
            return elapsed < 0 ? 0 : elapsed;
        }

        private static string FormatRiftDuration(int ticks, string key, string fallback)
        {
            long tenths = (Math.Max(0,ticks) + 3L) / 6;
            string label = s7o_Localization.Format(key, fallback, tenths / 600, tenths / 10 % 60);
            var culture = RiftNumberCulture();
            return label + culture.NumberFormat.NumberDecimalSeparator + (tenths % 10).ToString(culture);
        }

        private static CultureInfo RiftNumberCulture()
        {
            string code = s7o_Localization.LanguageCode;
            if (string.IsNullOrEmpty(code) || code.Length != 4) return CultureInfo.CurrentCulture;
            try { return CultureInfo.GetCultureInfo(code.Insert(2,"-")); }
            catch (CultureNotFoundException) { return CultureInfo.CurrentCulture; }
        }

        private void DrawRiftTimerStack(RectangleF barRect)
        {
            bool drawBoss = ShowBossTimer &&
                            _bossStartTick > 0 &&
                            (_bossActive || _bossEndTick > 0 || _riftSummaryActive || _riftCompleteTick > 0);
            bool drawElapsed = ShowElapsedRiftTimer;

            int elapsedTicks = drawElapsed ? GetRiftElapsedTicks() : -1;
            int bossTicks = drawBoss ? GetBossElapsedTicks() : -1;

            drawElapsed = elapsedTicks >= 0;
            drawBoss = bossTicks >= 0;

            if (!drawBoss && !drawElapsed)
                return;

            SharpDX.DirectWrite.TextLayout bossLayout = null;
            SharpDX.DirectWrite.TextLayout elapsedLayout = null;

            if (drawBoss)
            {
                bossLayout = BossFont.GetTextLayout(FormatRiftDuration(bossTicks, "overlay.rift_info.boss", "Boss: {0}:{1:D2}"));
            }

            if (drawElapsed)
            {
                elapsedLayout = TimeFont.GetTextLayout(FormatRiftDuration(elapsedTicks, "overlay.rift_info.elapsed", "Elapsed: {0}:{1:D2}"));
            }

            // Split layout below the GR progress percentage:
            // Elapsed left, Boss right. Both use orange timer fonts.
            float y = _riftSummaryActive
                ? barRect.Top + RiftSummaryTimerTopOffsetY
                : barRect.Bottom + RiftTimerBelowBarOffsetY;

            if (drawElapsed && elapsedLayout != null && drawBoss && bossLayout != null)
            {
                float elapsedX = barRect.Left + RiftTimerHorizontalPadding;
                float bossX = barRect.Right - bossLayout.Metrics.Width - RiftTimerHorizontalPadding;

                TimeFont.DrawText(elapsedLayout, elapsedX, y);
                if (elapsedX + elapsedLayout.Metrics.Width + RiftTimerMinGap > bossX)
                    y += elapsedLayout.Metrics.Height + 1;
                BossFont.DrawText(bossLayout, Math.Max(barRect.Left,bossX), y);
                return;
            }

            if (drawElapsed && elapsedLayout != null)
            {
                float elapsedX = barRect.Left + RiftTimerHorizontalPadding;
                TimeFont.DrawText(elapsedLayout, elapsedX, y);
                return;
            }

            if (drawBoss && bossLayout != null)
            {
                float bossX = barRect.Right - bossLayout.Metrics.Width - RiftTimerHorizontalPadding;
                BossFont.DrawText(bossLayout, bossX, y);
            }
        }

        private bool IsRiftGuardianLike(IMonster m)
        {
            if (m == null || !m.IsAlive || m.SnoMonster == null)
                return false;

            if (m.Rarity == ActorRarity.Boss)
                return true;

            if (m.SnoMonster.Priority == MonsterPriority.boss)
                return true;

            // Fallback for guardian-like uniques in GR.
            if (Hud.Game.Me != null &&
                Hud.Game.Me.InGreaterRift &&
                Hud.Game.RiftPercentage >= 100.0 &&
                m.SnoMonster.IsUnique &&
                m.SnoMonster.RiftProgression > 0)
            {
                return true;
            }

            return false;
        }


        // ── Stricken estimator ───────────────────────────────────────────
        private void UpdateStrickenEstimator(int tick)
        {
            UpdateLocalAttackGate(tick);
            UpdateTrackedStrickenTarget(tick);
            // Native-proc mode does not need per-hit source scans. Keep them for strict attribution mode.
            if (!UseProcEdgeEstimatorForLocalPlayer ||
                (!TrackOnlyLocalPlayerStricken && !UseProcEdgeEstimatorForRemotePlayers))
                UpdateStrickenGlobalDamageSamples(tick);

            if (TrackOnlyLocalPlayerStricken)
            {
                UpdateStrickenEstimatorForPlayer(Hud.Game.Me, tick);
                return;
            }

            if (Hud.Game.Players == null)
                return;

            foreach (var player in Hud.Game.Players)
                UpdateStrickenEstimatorForPlayer(player, tick);
        }

        private void UpdateStrickenEstimatorForPlayer(IPlayer player, int tick)
        {
            if (player == null || !player.IsInGame)
                return;

            uint heroId = GetPlayerKey(player);
            if (heroId == 0)
                return;

            StrickenProcState state;
            if (!_strickenProcByHero.TryGetValue(heroId, out state))
            {
                state = new StrickenProcState();
                _strickenProcByHero[heroId] = state;
            }

            IMonster trackedTarget = GetTrackedStrickenTarget();

            if (!PlayerHasStricken(player))
            {
                state.LastProcActive = false;
                state.ProcSampleSeeded = false;
                state.LastProcSampleTick = -1;
                state.PendingProc = null;
                return;
            }

            bool procActive = IsStrickenProcActive(player);
            bool observedProc = ObserveStrickenProc(player, state, procActive, tick);

            if ((player.IsMe && UseProcEdgeEstimatorForLocalPlayer) ||
                (!player.IsMe && UseProcEdgeEstimatorForRemotePlayers))
            {
                UpdateObservedStrickenEstimator(player, heroId, state, trackedTarget, observedProc, tick);
                return;
            }

            // Optional strict path: retains source/animation attribution, with the same native events.
            if (observedProc)
            {
                state.LastProcTick = tick;

                bool localAttackRecent = HasRecentLocalAttack(tick);

                if (!localAttackRecent)
                {
                    state.PendingProc = null;
                }
                else
                {
                    state.PendingProc = new PendingStrickenProc
                    {
                        Active = true,
                        ProcTick = tick,
                        LockedTargetKey = _lastValidStrickenTargetKey,
                        LockedTargetName = GetTrackedStrickenTargetName(),
                        LocalAttackTick = _lastLocalAttackTick,
                        LocalAttackRecentAtProc = true,
                        LocalAttackState = _lastLocalAttackState,
                        LocalAttackAnimation = _lastLocalAttackAnimation
                    };

                }
            }

            ResolvePendingStrickenProc(player, heroId, state, tick);

            state.LastProcActive = procActive;

        }

        private bool ObserveStrickenProc(IPlayer player, StrickenProcState state, bool active, int tick)
        {
            if (state.LastProcSampleTick == tick)
                return false;
            if (tick < state.LastProcSampleTick)
            {
                // Re-seed after a native clock reset; old tick values must not stall observations.
                state.ProcSampleSeeded = false;
                state.PendingProc = null;
                state.LastAcceptedStackTick = state.LastRemoteAcceptedStackTick = 0;
            }

            double elapsed = -1, left = -1;
            try
            {
                var buff = player.Powers.GetBuff(StrickenSno);
                int index = StrickenProcIconIndex;
                if (buff != null && index >= 0)
                {
                    if (buff.TimeElapsedSeconds != null && index < buff.TimeElapsedSeconds.Length)
                        elapsed = buff.TimeElapsedSeconds[index];
                    if (buff.TimeLeftSeconds != null && index < buff.TimeLeftSeconds.Length)
                        left = buff.TimeLeftSeconds[index];
                }
            }
            catch { }
            if (double.IsNaN(elapsed) || double.IsInfinity(elapsed) || elapsed < 0) elapsed = -1;
            if (double.IsNaN(left) || double.IsInfinity(left) || left < 0) left = -1;

            // Continued active state can hide a new cooldown between collect frames.
            // Only an observed timer restart counts; sheet APS never manufactures stacks.
            bool restart = active && state.LastProcActive && elapsed >= 0 &&
                state.LastProcElapsed > elapsed + (1.0 / 120.0);
            bool edge = active && !state.LastProcActive;
            bool proc = state.ProcSampleSeeded && tick > state.LastProcSampleTick && (edge || restart);
            state.ProcSampleSeeded = true;
            state.LastProcSampleTick = tick;
            state.LastProcActive = active;
            state.LastProcElapsed = elapsed;
            state.LastProcLeft = left;
            if (proc)
            {
                state.LastProcTick = tick;
                state.ObservedProcs++;
                if (restart) state.ObservedTimerRestarts++;
                state.LastObservedEvent = restart ? "timer-restart" : "active-edge";
            }
            return proc;
        }

        private void UpdateObservedStrickenEstimator(
            IPlayer player, uint heroId, StrickenProcState state,
            IMonster trackedTarget, bool observedProc, int tick)
        {
            if (!observedProc)
                return;

            // A cached target is useful through a selection change, but not enough to
            // attribute a proc while that guardian is absent, dead, or on another floor.
            int targetKey = 0;
            trackedTarget = trackedTarget == null ? null :
                FindAliveMonsterByTargetKey(GetMonsterTargetKey(trackedTarget));
            if (trackedTarget != null && IsValidStrickenDisplayTarget(trackedTarget) &&
                !trackedTarget.Invulnerable && !trackedTarget.Illusion &&
                player.CoordinateKnown && player.WorldId == trackedTarget.WorldId &&
                player.FloorCoordinate != null && trackedTarget.FloorCoordinate != null &&
                player.FloorCoordinate.XYDistanceTo(trackedTarget.FloorCoordinate) <= StrickenCandidateRangeYards)
                targetKey = GetMonsterTargetKey(trackedTarget);

            // A proc while the local player explicitly targets an add is not a boss stack.
            if (player.IsMe)
            {
                var selected = Hud.Game.SelectedMonster2 ?? Hud.Game.SelectedMonster1;
                if (selected != null && selected.IsAlive && !IsRiftGuardianLike(selected))
                    targetKey = 0;
            }

            int lastAccepted = player.IsMe ? state.LastAcceptedStackTick : state.LastRemoteAcceptedStackTick;
            int minTicks = Math.Max(1, player.IsMe ? StrickenMinAcceptedStackIntervalTicks :
                RemoteStrickenMinAcceptedStackIntervalTicks);
            if (targetKey == 0 || (lastAccepted > 0 && tick - lastAccepted < minTicks))
            {
                state.RejectedProcTargets++;
                state.LastObservedEvent += targetKey == 0 ? ":no-live-boss" : ":duplicate";
                return;
            }

            string reason = player.IsMe ? "local-native-proc-estimate" : "remote-native-proc-estimate";
            IncrementStrickenStack(heroId, targetKey, tick, reason);
            if (player.IsMe) state.LastAcceptedStackTick = tick;
            else state.LastRemoteAcceptedStackTick = tick;
        }

        private void UpdateLocalAttackGate(int tick)
        {
            IPlayer me = null;

            try
            {
                me = Hud.Game.Me;
            }
            catch
            {
                me = null;
            }

            if (me == null)
                return;

            AcdAnimationState state;

            try
            {
                state = me.AnimationState;
            }
            catch
            {
                return;
            }

            bool activeAttack =
                state == AcdAnimationState.Attacking ||
                state == AcdAnimationState.Casting ||
                state == AcdAnimationState.Channeling;

            if (!activeAttack)
                return;

            string anim = "";

            try
            {
                anim = me.Animation.ToString();
            }
            catch
            {
                anim = "";
            }

            if (!IsValidStrickenAttackAnimation(state, anim))
            {
                return;
            }

            _lastLocalAttackTick = tick;
            _lastLocalAttackState = state.ToString();
            _lastLocalAttackAnimation = anim;
        }

        private bool IsBlockedUtilityAnimation(string animation)
        {
            if (string.IsNullOrEmpty(animation))
                return false;

            string a = animation.ToLowerInvariant();

            return
                a.Contains("buff") ||
                a.Contains("teleport") ||
                a.Contains("town") ||
                a.Contains("recall") ||
                a.Contains("portal");
        }

        private bool IsValidStrickenAttackAnimation(AcdAnimationState state, string animation)
        {
            if (string.IsNullOrEmpty(animation))
                return false;

            if (IsBlockedUtilityAnimation(animation))
                return false;

            if (state == AcdAnimationState.Channeling)
                return true;

            string a = animation.ToLowerInvariant();

            return
                a.Contains("attack") ||
                a.Contains("rapidstrikes") || // Way of the Hundred Fists native animation family.
                a.Contains("spellcast_aoe") ||
                a.Contains("spellcast_directed") ||
                a.Contains("orb_spellcast");
        }

        private bool HasRecentLocalAttack(int tick)
        {
            if (!RequireLocalAttackAnimationForStricken)
                return true;

            if (_lastLocalAttackTick <= 0)
                return false;

            return tick - _lastLocalAttackTick <= StrickenRecentLocalAttackTicks;
        }


        private void UpdateStrickenGlobalDamageSamples(int tick)
        {
            if (Hud.Game.AliveMonsters == null)
                return;

            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (!ShouldSampleMonsterForStricken(m))
                    continue;

                int key = GetMonsterTargetKey(m);
                if (key == 0)
                    continue;

                double curHealth;
                try
                {
                    curHealth = m.CurHealth;
                }
                catch
                {
                    continue;
                }

                StrickenGlobalDamageSample sample;
                if (!_strickenGlobalDamageSamples.TryGetValue(key, out sample))
                {
                    sample = new StrickenGlobalDamageSample
                    {
                        TargetKey = key,
                        Monster = m,
                        Name = GetSafeMonsterName(m),
                        Code = GetSafeMonsterCode(m),
                        Rarity = m.Rarity,
                        LastHealth = curHealth,
                        LastSeenTick = tick
                    };

                    _strickenGlobalDamageSamples[key] = sample;
                    continue;
                }

                sample.Monster = m;
                sample.Name = GetSafeMonsterName(m);
                sample.Code = GetSafeMonsterCode(m);
                sample.Rarity = m.Rarity;
                sample.LastSeenTick = tick;

                if (curHealth > 0 && sample.LastHealth > 0 && curHealth < sample.LastHealth)
                {
                    sample.LastDamageTick = tick;
                    sample.LastDamageAmount = sample.LastHealth - curHealth;
                    sample.LastDamageAcd = ReadActorAttributeUInt(m, Hud.Sno.Attributes.Last_Damage_ACD);
                    sample.LastAcdAttackedBy = ReadActorAttributeUInt(m, Hud.Sno.Attributes.Last_ACD_Attacked_By);
                    sample.LastDamageMainActor = ReadActorAttributeUInt(m, Hud.Sno.Attributes.Last_Damage_MainActor);

                }

                sample.LastHealth = curHealth;
            }
        }

        private bool ShouldSampleMonsterForStricken(IMonster m)
        {
            if (m == null || !m.IsAlive || m.SnoMonster == null)
                return false;

            if (!IsRiftGuardianLike(m))
                return false;

            if (m.CurHealth <= 0)
                return false;

            if (m.Invulnerable || m.Illusion)
                return false;

            if (m.NormalizedXyDistanceToMe > StrickenCandidateRangeYards)
                return false;

            return true;
        }

        private string GetSafeMonsterName(IMonster m)
        {
            try
            {
                if (m != null && m.SnoMonster != null && !string.IsNullOrEmpty(m.SnoMonster.NameLocalized))
                    return m.SnoMonster.NameLocalized;
            }
            catch
            {
            }

            return GetSafeMonsterCode(m);
        }

        private string GetSafeMonsterCode(IMonster m)
        {
            try
            {
                if (m != null && m.SnoMonster != null && !string.IsNullOrEmpty(m.SnoMonster.Code))
                    return m.SnoMonster.Code;
            }
            catch
            {
            }

            return "monster";
        }

        private uint ReadActorAttributeUInt(IActor actor, IAttribute attribute)
        {
            if (actor == null || attribute == null)
                return 0;

            foreach (uint modifier in ActorAttributeReadModifiers)
            {
                try
                {
                    uint value = actor.GetAttributeValueAsUInt(attribute, modifier, 0);
                    if (value != 0 && value != uint.MaxValue)
                        return value;
                }
                catch
                {
                }
            }

            return 0;
        }

        private StrickenDamageSourceMatch GetStrickenDamageSourceMatch(
            StrickenGlobalDamageSample sample,
            IPlayer player,
            PendingStrickenProc proc,
            int tick)
        {
            if (sample == null || player == null)
                return StrickenDamageSourceMatch.None;

            uint playerAcd = 0;
            uint playerAnn = 0;

            try { playerAcd = player.AcdId; } catch { playerAcd = 0; }
            try { playerAnn = player.AnnId; } catch { playerAnn = 0; }

            bool exactAcdMatch =
                playerAcd != 0 &&
                (sample.LastDamageAcd == playerAcd || sample.LastAcdAttackedBy == playerAcd);

            if (exactAcdMatch)
                return StrickenDamageSourceMatch.ExactAcd;

            if (StrictDirectPlayerAcdOnly)
                return StrickenDamageSourceMatch.None;

            bool annMatch =
                playerAnn != 0 &&
                (sample.LastDamageAcd == playerAnn || sample.LastAcdAttackedBy == playerAnn);

            if (!annMatch)
                return StrickenDamageSourceMatch.None;

            if (!AllowAnnIdDamageWhenLocalAttackRecent)
                return StrickenDamageSourceMatch.None;

            if (proc == null || !proc.LocalAttackRecentAtProc)
                return StrickenDamageSourceMatch.None;

            if (tick - proc.LocalAttackTick > StrickenAnnIdMaxLocalAttackAgeTicks)
                return StrickenDamageSourceMatch.None;

            return StrickenDamageSourceMatch.AnnIdWithRecentLocalAttack;
        }

        private void ResolvePendingStrickenProc(IPlayer player, uint heroId, StrickenProcState state, int tick)
        {
            if (state == null || state.PendingProc == null || !state.PendingProc.Active)
                return;

            PendingStrickenProc proc = state.PendingProc;

            if (RequireLocalAttackAnimationForStricken && !proc.LocalAttackRecentAtProc)
            {
                proc.Active = false;
                return;
            }

            int procTick = proc.ProcTick;
            int startTick = procTick; // no pre-window
            int endTick = procTick + Math.Max(1, StrickenPostProcDamageTicks);

            StrickenGlobalDamageSample first = null;
            StrickenDamageSourceMatch firstMatch = StrickenDamageSourceMatch.None;
            int firstTick = int.MaxValue;
            int sameTickAcceptedHitCount = 0;

            foreach (var kv in _strickenGlobalDamageSamples)
            {
                var sample = kv.Value;
                if (sample == null)
                    continue;

                if (sample.LastDamageTick < startTick || sample.LastDamageTick > tick)
                    continue;

                if (sample.LastDamageTick > endTick)
                    continue;

                StrickenDamageSourceMatch match = GetStrickenDamageSourceMatch(sample, player, proc, tick);

                if (match == StrickenDamageSourceMatch.None)
                    continue;

                if (sample.LastDamageTick < firstTick)
                {
                    first = sample;
                    firstMatch = match;
                    firstTick = sample.LastDamageTick;
                    sameTickAcceptedHitCount = 1;
                }
                else if (sample.LastDamageTick == firstTick)
                {
                    sameTickAcceptedHitCount++;
                }
            }

            if (first != null)
            {
                if (RejectAmbiguousStrickenFirstHits && sameTickAcceptedHitCount > 1)
                {
                    proc.Active = false;
                    return;
                }

                if (state.LastAcceptedStackTick > 0 &&
                    tick - state.LastAcceptedStackTick < StrickenMinAcceptedStackIntervalTicks)
                {
                    proc.Active = false;
                    return;
                }

                string reason =
                    firstMatch == StrickenDamageSourceMatch.ExactAcd
                        ? "exact-acd-first-hit"
                        : "annid-local-attack-first-hit";

                IncrementStrickenStack(heroId, first.TargetKey, tick, reason);
                state.LastAcceptedStackTick = tick;


                proc.Active = false;
                return;
            }

            if (tick > endTick)
            {
                proc.Active = false;
            }
        }


        private void IncrementStrickenStack(uint heroId, int targetKey, int tick, string reason)
        {
            if (heroId == 0 || targetKey == 0)
                return;

            string key = GetStrickenStackKey(heroId, targetKey);

            int stacks;
            _strickenStacksByHeroAndTarget.TryGetValue(key, out stacks);
            stacks++;

            _strickenStacksByHeroAndTarget[key] = stacks;

        }

        private IMonster GetSelectedStrickenTarget()
        {
            IMonster m = null;

            try
            {
                m = Hud.Game.SelectedMonster2 ?? Hud.Game.SelectedMonster1;
            }
            catch
            {
                m = null;
            }

            if (!IsValidStrickenDisplayTarget(m))
                return null;

            return m;
        }

        private void UpdateTrackedStrickenTarget(int tick)
        {
            IMonster current = GetSelectedStrickenTarget();
            if (current == null && Hud.Game.AliveMonsters != null)
            {
                current = FindAliveMonsterByTargetKey(_lastValidStrickenTargetKey);
                if (current == null)
                {
                    foreach (var monster in Hud.Game.AliveMonsters)
                    {
                        if (!ShouldSampleMonsterForStricken(monster) || monster.WorldId != Hud.Game.Me.WorldId)
                            continue;
                        // Multiple native boss candidates are ambiguous: wait for selection.
                        if (current != null) { current = null; break; }
                        current = monster;
                    }
                }
            }
            if (current == null)
                return;

            int key = GetMonsterTargetKey(current);
            if (key == 0)
                return;

            _lastValidStrickenTarget = current;
            _lastValidStrickenTargetKey = key;
            _lastValidStrickenTargetTick = tick;
            _lastValidStrickenTargetName = GetSafeMonsterName(current);
        }

        private IMonster GetTrackedStrickenTarget()
        {
            if (_lastValidStrickenTargetKey == 0)
                return null;

            IMonster live = FindAliveMonsterByTargetKey(_lastValidStrickenTargetKey);
            if (live != null)
            {
                _lastValidStrickenTarget = live;
                return live;
            }

            return _lastValidStrickenTarget;
        }

        private int GetFreshTrackedStrickenTargetKey(IMonster trackedTarget, int tick)
        {
            if (_bossStartTick <= 0 || _riftSummaryActive)
                return 0;

            if (trackedTarget != null && IsValidStrickenDisplayTarget(trackedTarget))
            {
                int liveKey = GetMonsterTargetKey(trackedTarget);
                if (liveKey != 0)
                    return liveKey;
            }

            if (_lastValidStrickenTargetKey == 0 || _lastValidStrickenTargetTick <= 0)
                return 0;

            if (tick - _lastValidStrickenTargetTick > StrickenBossTargetCacheTicks)
                return 0;

            return _lastValidStrickenTargetKey;
        }

        private string GetTrackedStrickenTargetName()
        {
            if (!string.IsNullOrEmpty(_lastValidStrickenTargetName))
                return _lastValidStrickenTargetName;

            return "target";
        }

        private IMonster FindAliveMonsterByTargetKey(int key)
        {
            if (key == 0 || Hud.Game.AliveMonsters == null)
                return null;

            foreach (var m in Hud.Game.AliveMonsters)
            {
                if (m == null || !m.IsAlive)
                    continue;

                if (GetMonsterTargetKey(m) == key)
                    return m;
            }

            return null;
        }


        private bool IsValidStrickenDisplayTarget(IMonster m)
        {
            return IsRiftGuardianLike(m);
        }

        private bool PlayerHasStricken(IPlayer player)
        {
            if (player == null || player.Powers == null)
                return false;

            try
            {
                var gem = player.Powers.UsedLegendaryGems.BaneOfTheStrickenPrimary;
                if (gem != null && gem.Active)
                    return true;
            }
            catch
            {
            }

            // Fallback only for gem-equipped/active detection.
            // Do not use this as the proc/counter signal.
            return SafeBuffIsActive(player, StrickenSno, 0);
        }

        private bool IsStrickenProcActive(IPlayer player)
        {
            if (player == null || player.Powers == null)
                return false;

            // Debug log proved primary 428348 index 2 is the toggling proc/cooldown pulse.
            // Primary index 0 is always active and must not be counted as procActive.
            return SafeBuffIsActive(player, StrickenSno, StrickenProcIconIndex);
        }

        private bool SafeBuffIsActive(IPlayer player, uint sno, int iconIndex)
        {
            if (player == null || player.Powers == null)
                return false;

            try
            {
                return player.Powers.BuffIsActive(sno, iconIndex);
            }
            catch
            {
                return false;
            }
        }

        private uint GetPlayerKey(IPlayer player)
        {
            if (player == null)
                return 0;

            if (player.HeroId != 0)
                return player.HeroId;

            return (uint)Math.Max(1, player.Index + 1);
        }

        private int GetMonsterTargetKey(IMonster monster)
        {
            if (monster == null)
                return 0;

            // During Rift Guardian phase, use a stable key so Stricken stacks survive
            // boss unload/reload, town portals, and ACD identity changes.
            if (_bossStartTick > 0 && !_riftSummaryActive && IsRiftGuardianLike(monster))
            {
                try
                {
                    if (monster.SnoMonster != null && monster.SnoMonster.Sno != 0)
                    {
                        int sno = unchecked((int)monster.SnoMonster.Sno);
                        return sno == 0 ? -1 : -Math.Abs(sno);
                    }
                }
                catch
                {
                    return -1;
                }

                return -1;
            }

            return unchecked((int)monster.AcdId);
        }

        private string GetStrickenStackKey(uint heroId, int targetKey)
        {
            return heroId.ToString(CultureInfo.InvariantCulture) + ":" +
                   targetKey.ToString(CultureInfo.InvariantCulture);
        }

        private int GetEstimatedStrickenStacks(IPlayer player, IMonster target)
        {
            if (player == null || target == null)
                return 0;

            uint heroId = GetPlayerKey(player);
            int targetKey = GetMonsterTargetKey(target);

            string key = GetStrickenStackKey(heroId, targetKey);

            int stacks;
            if (_strickenStacksByHeroAndTarget.TryGetValue(key, out stacks))
                return stacks;

            return 0;
        }


        private int GetEstimatedStrickenStacksByKey(IPlayer player, int targetKey)
        {
            if (player == null || targetKey == 0)
                return 0;

            uint heroId = GetPlayerKey(player);
            if (heroId == 0)
                return 0;

            string key = GetStrickenStackKey(heroId, targetKey);

            int stacks;
            _strickenStacksByHeroAndTarget.TryGetValue(key, out stacks);
            return stacks;
        }

        private string GetShortPlayerName(IPlayer player)
        {
            if (player == null)
                return "?";

            string name = null;

            try { name = player.HeroName; } catch { }

            if (string.IsNullOrEmpty(name))
            {
                try { name = player.BattleTagAbovePortrait; } catch { }
            }

            if (string.IsNullOrEmpty(name))
                name = "P" + (player.Index + 1).ToString(CultureInfo.InvariantCulture);

            if (name.Length > 7)
                name = name.Substring(0, 7);

            return name;
        }

        private void DrawStrickenOnSelectedMonster()
        {
            IMonster target = GetSelectedStrickenTarget();
            if (target == null)
                return;

            var uiBar = Hud.Render.MonsterHpBarUiElement;
            if (uiBar == null || !uiBar.Visible)
                return;

            if (Hud.Game.Players == null)
                return;

            float iconSize = StrickenIconSize;
            float startX = uiBar.Rectangle.Right + StrickenBarOffsetX;
            float y = uiBar.Rectangle.Top + (uiBar.Rectangle.Height - iconSize) * 0.5f;

            int col = 0;

            foreach (var player in Hud.Game.Players)
            {
                if (player == null || !player.IsInGame)
                    continue;

                if (TrackOnlyLocalPlayerStricken && !player.IsMe)
                    continue;

                if (!PlayerHasStricken(player))
                    continue;

                int stacks = GetEstimatedStrickenStacks(player, target);
                bool isRemotePlayer = !player.IsMe;

                if (stacks <= 0)
                {
                    if (isRemotePlayer)
                    {
                        if (!ShowRemoteStrickenZeroStacks)
                            continue;
                    }
                    else if (!ShowStrickenZeroStacks)
                    {
                        continue;
                    }
                }

                float x = startX + col * (iconSize + StrickenIconGap);

                if (StrickenTexture != null)
                    StrickenTexture.Draw(x, y, iconSize, iconSize, 1.0f);

                // Draw only the stack count below the icon. Do not draw player names.
                DrawStrickenStackTextBelowIcon(stacks, x, y + iconSize + 1.0f, iconSize);

                col++;
            }
        }

        private void DrawStrickenStackTextBelowIcon(int stacks, float x, float y, float iconSize)
        {
            if (StrickenSmallFont == null)
                return;

            string text = stacks.ToString(CultureInfo.InvariantCulture);
            var layout = StrickenSmallFont.GetTextLayout(text);

            float tx = x + iconSize * 0.5f - layout.Metrics.Width * 0.5f;

            StrickenSmallFont.DrawText(layout, tx, y);
        }

        private void DrawStrickenPlayerName(IPlayer player, float x, float y, float iconSize)
        {
            if (StrickenSmallFont == null || player == null)
                return;

            string text = GetShortPlayerName(player);
            if (string.IsNullOrEmpty(text))
                return;

            var layout = StrickenSmallFont.GetTextLayout(text);
            float tx = x + iconSize * 0.5f - layout.Metrics.Width * 0.5f;

            StrickenSmallFont.DrawText(layout, tx, y);
        }

    }
}
