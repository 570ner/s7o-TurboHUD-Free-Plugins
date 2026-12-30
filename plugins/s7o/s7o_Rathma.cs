using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    public class s7o_Rathma : BasePlugin, IAfterCollectHandler, INewAreaHandler, IInGameWorldPainter, IS7oRathmaControl
    {
        // Requires the matching AutoSkill input bridge. Seasonal callbacks are optional.
        public bool ManualUpkeep=true, UseSeason=true, WaitForCoE=false;
        public int NormalDamageHp=35, HighDamageHp=100;
        public bool UseCircles=true, AutoPosition=true;
        public int AssistKey=32, CycleKey=17;

        bool AssistHeld(){return AssistKey>0&&Down(AssistKey);}
        bool CycleHeld(){return CycleKey>0&&Down(CycleKey);}
        bool NormalRisk { get { return !shield&&NormalDamageHp>0&&((hp<=NormalDamageHp&&tick>=lossRearm)||burstUntil>tick); } }
        bool HazardRisk { get { return !shield&&HighDamageHp>0&&hp<=HighDamageHp; } }

        // Reserving the pair requires live Convention of Elements data.
        bool ReservePhysical { get { return !fast && WaitForCoE && hasCoE && (physical || until>0); } }
        bool SetupWindow { get { return !ReservePhysical || physical || until<=1.1; } }
        bool StunWindow { get { return !ReservePhysical || physical || until<=.55; } }
        bool ArmyWindow { get { return !ReservePhysical || physical || until<=.051; } }
        public Func<int,bool,int> SeasonalPhase;
        public Func<IActor,bool> SeasonalGeyser;
        public Func<int,List<IMonster>,IMonster> SeasonalTrashFocus;
        const uint TriuneProxySno=488071u;
        public s7o_Rathma(){ Enabled=true; Order=50; }
        public bool Equipped { get { return Enabled && Hud!=null && Hud.Game.IsInGame && Hud.Game.Me!=null &&
            Hud.Game.Me.HeroClassDefinition.HeroClass==HeroClass.Necromancer && Hud.Game.Me.GetSetItemCount(740279)>=6; } }
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
        [StructLayout(LayoutKind.Sequential)] struct Point {public int X,Y;}
        static bool Down(int k){return (GetAsyncKeyState(k)&0x8000)!=0;}
        s7o_AutoSkill auto;
        IBrush green,orange;
        public override void Load(IController hud){
            base.Load(hud);
            green=Hud.Render.CreateBrush(220,30,255,85,1.4f);
            orange=Hud.Render.CreateBrush(245,255,130,10,1.6f);
        }
        int lastCommand,channelStart;
        int lastIssue=-1, lastStart, moveAt, failedMoves, lastMoveMs;
        bool everStarted;
        IWorldCoordinate moveFrom;
        bool RestartAllowed(){return !everStarted||unchecked((uint)(Environment.TickCount-lastStart))>=450u;}
        int tick,tap,channel,shift,phase,revives,stacks,lockUntil,nextMove,nextCommand,nextRevive,nextBone,nextArmy,nextRush,nextSample,lastScan;
        bool ctrl,trash,space,physical,fast,shield,conduit,castPending;
        bool CanAim(){
            return space && AssistHeld() && Hud.Window.IsForeground && !auto.RathmaBlocked();
        }
        bool Aim(Point point){
            return CanAim() && SetCursorPos(point.X,point.Y);
        }
        uint chosen,commanded,held,sticky;
        double hp,previous=100,until,remain,ps;
        int burstUntil,side=1,probe,castTick,ctrlFlash;
        IWorldCoordinate here;
        readonly List<IActor> bodies=new List<IActor>();
        readonly HashSet<uint> attempted=new HashSet<uint>();
        int armyDownMs, entryDeadline;
        uint entryId;
        bool NearlyReady(IPlayerSkill skill){
            if(skill==null||Key(skill)==0)return false;
            if(!skill.IsOnCooldown)return Ready(skill);
            return skill.CooldownFinishTick>tick&&skill.CooldownFinishTick<=tick+32;
        }
        int burstEnd,exitCheck,backoff;
        uint armyTarget;
        IMonster focus;
        IPlayerSkill army,bone,rush,siphon,command,revive;
        readonly List<IMonster> mobs=new List<IMonster>(),leaders=new List<IMonster>();
        class Zone {public IWorldCoordinate p; public double r; public int kind;}
        readonly List<Zone> zones=new List<Zone>();
        readonly Dictionary<uint,int> dead=new Dictionary<uint,int>();
        double D(IWorldCoordinate p){return here.XYDistanceTo(p);}
        double Dist(IMonster m){return D(m.FloorCoordinate);}
        static double Life(IMonster m){return m.CurHealth/Math.Max(1d,m.MaxHealth);}
        static bool Elite(IMonster m){return m.Rarity==ActorRarity.Rare || m.Rarity==ActorRarity.Champion || m.Rarity==ActorRarity.Unique || m.Rarity==ActorRarity.Boss;}
        static bool Jug(IMonster m){return m.AffixSnoList!=null && m.AffixSnoList.Any(a=>a!=null&&a.Affix==MonsterAffix.Juggernaut);}
        void EndTap(){
            boneHeld=false;
            if(tap!=0) s7o_AutoSkill.RathmaInput(tap,true);
            tap=0;
            if(channel==0 && shift!=0){s7o_AutoSkill.RathmaInput(shift,true);shift=0;}
        }
        void Stop(){
            if(channel!=0) s7o_AutoSkill.RathmaInput(channel,true);
            channel=0; held=0; EndTap();
        }
        public void ReleaseRathma(){
            ClearSelection();wasAssisting=false;ResetCombo();Stop();space=false;focus=null;walkAt=0;
        }
        bool wasAssisting;
        int seenTick;
        IWorldCoordinate seenPoint;
        void ClearSelection(){
            trash=ctrl=false;chosen=sticky=0;seenPoint=null;seenTick=0;
        }
        public void OnNewArea(bool newGame,ISnoArea area){
            ReleaseRathma(); dead.Clear();attempted.Clear();bodies.Clear();burstEnd=exitCheck=backoff=0;armyTarget=0;moveFrom=null;failedMoves=0;zones.Clear();mobs.Clear();leaders.Clear();
            trash=ctrl=castPending=false;chosen=sticky=commanded=0;
            nextCommand=nextArmy=nextBone=nextRush=nextRevive=nextMove=burstUntil=lockUntil=nextSample=_discoverAt=0;
            previous=priorHealth=100;lastScan=-100;lastHit=lastEscape=combatPause=nextReadyLog=nextMapLog=0;probe=walkAt=0;castTick=-200;phase=0;
        }
        bool Project(IWorldCoordinate p,out Point xy,int dy=0){
            xy=new Point();var s=p.ToScreenCoordinate(true,true);
            if(s==null || !(s.X>12 && s.Y+dy>32 && s.X<Hud.Window.Size.Width-12 && s.Y+dy<Hud.Window.Size.Height*.87)) return false;
            xy.X=(int)(Hud.Window.Offset.X+s.X);xy.Y=(int)(Hud.Window.Offset.Y+s.Y+dy);return true;
        }
        int Key(IPlayerSkill s){return s==null?0:s.Key==ActionKey.LeftSkill?1:s.Key==ActionKey.RightSkill?2:auto.GetCastVirtualKey(s.Key);}
        bool Ready(IPlayerSkill s){return s!=null && !s.IsOnCooldown && Key(s)>0 && Hud.Game.Me.Stats.ResourceCurPri>=s.GetResourceRequirement();}
        bool Cast(IPlayerSkill s,IWorldCoordinate p,string what,bool hold=false,int dy=0){
            int key=s==null?auto.GetForceMoveVirtualKey():Key(s);
            Point q=new Point();
            if(space&&!CanAim())return false;
            if(!space&&(p!=null||key<=2||hold||s==null||(s!=bone&&s!=command)))return false;
            if(!space&&(ManualMouseBusy()||AssistHeld()||Down(key)))return false;

            if(lastIssue==tick || key==0 || (p!=null&&!Project(p,out q,dy)) || (Down(key)&&key!=channel))return false;
            Stop();
            if(s7o_InputReleaseArbiter.HasPendingRelease)return false;
            if(p!=null){
                if(!Aim(q))return false;
            }
            ushort stand=auto.GetForceStandstillVirtualKey();
            if(key==1 && s!=null && stand!=0 && !Down(stand)){
                if(!s7o_AutoSkill.RathmaInput(stand,false)){EndTap();return false;}
                shift=stand;
            }
            if(!s7o_AutoSkill.RathmaInput(key,false)){EndTap();return false;}
            lastIssue=tick;
            if(hold){lastStart=Environment.TickCount;everStarted=true;channelStart=tick;channel=key;held=focus.AcdId;}else tap=key;
            return true;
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
        void MonsterFields(IMonster m){
            if(shield||HighDamageHp<=0)return;
            var p=m.FloorCoordinate;
            var name=m.SnoMonster?.NameEnglish;
            if(name=="Blazing Guardian"||name=="Smoldering Construct")
                zones.Add(new Zone{p=p,r=10});
            if(IsAssistMalletSmashing(m))zones.Add(new Zone{p=p,r=m.RadiusScaled+14});
            if(!m.IsElite||m.Pack?.MonstersAlive==null||!HasAssistAffix(m,MonsterAffix.FireChains))return;
            foreach(var other in m.Pack.MonstersAlive){
                if(other==null||!other.IsAlive||other.AcdId<=m.AcdId||other.WorldId!=m.WorldId||other.FloorCoordinate==null)continue;
                var b=other.FloorCoordinate;
                if(Math.Abs(b.Z-p.Z)>=8)continue;
                int steps=Math.Max(1,(int)Math.Ceiling(p.XYDistanceTo(b)/4));
                for(int i=0;i<=steps;i++)zones.Add(new Zone{p=p.Offset((b.X-p.X)*i/steps,(b.Y-p.Y)*i/steps,0),r=4});
            }
        }
        void Scan(){
            var me=Hud.Game.Me;var attr=Hud.Sno.Attributes;
            _waller.Clear();zones.Clear();mobs.Clear();leaders.Clear();revives=0;bodies.Clear();
            foreach(var m in Hud.Game.Monsters){
                if(m==null||m.FloorCoordinate==null||m.WorldId!=me.WorldId||Dist(m)>115)continue;
                if(!m.IsAlive){
                    if(!shield&&HighDamageHp>0&&m.SnoActor!=null&&IsAssistGrotesqueSno(m.SnoActor.Sno)){
                        if(!dead.ContainsKey(m.AcdId))dead[m.AcdId]=tick+100;
                        if(dead[m.AcdId]>tick)zones.Add(new Zone{p=m.FloorCoordinate,r=25});
                    }
                    continue;
                }
                MonsterFields(m);
                if(!m.Attackable||m.Hidden||m.Invisible||m.Illusion||m.Invulnerable||m.Untargetable||m.Stealthed)continue;
                mobs.Add(m);if(Elite(m))leaders.Add(m);
            }
            foreach(var m in Hud.Game.Actors){
                if(m==null||m.SnoActor==null||m.WorldId!=me.WorldId||m.FloorCoordinate==null)continue;
                var sno=m.SnoActor.Sno; var p=m.FloorCoordinate;
                if(me.SummonerId!=0&&m.SummonerAcdDynamicId==me.SummonerId && (m.GetAttributeValueAsInt(attr.Power_Buff_1_Visual_Effect_None,462239)==1 ||
                    m.GetAttributeValueAsInt(attr.Power_Buff_1_Visual_Effect_A,462239)==1 ||
                    m.GetAttributeValueAsInt(attr.Power_Buff_1_Visual_Effect_B,462239)==1 ||
                    m.GetAttributeValueAsInt(attr.Power_Buff_1_Visual_Effect_C,462239)==1 ||
                    m.GetAttributeValueAsInt(attr.Power_Buff_1_Visual_Effect_D,462239)==1 ||
                    m.GetAttributeValueAsInt(attr.Power_Buff_1_Visual_Effect_E,462239)==1))revives++;
                if(D(p)>95)continue;
                if(sno==ActorSnoEnum._monsteraffix_waller_model){_waller.Add(m);continue;}
                if(space && sno==ActorSnoEnum._p6_necro_corpse_flesh && D(p)<45 && !attempted.Contains(m.AcdId))bodies.Add(m);
                int kind=0;
                if(sno==ActorSnoEnum._p2_itempassive_unique_ring_017_dome_blue||IsTriuneProxy(m,attr.Power_Buff_7_Visual_Effect_None))kind=3;
                else if(sno==ActorSnoEnum._generic_proxy&&m.GetAttributeValueAsInt(attr.Power_Buff_1_Visual_Effect_None,Hud.Sno.SnoPowers.OculusRing.Sno)==1)kind=2;
                else if(sno==ActorSnoEnum._p2_itempassive_unique_ring_017_dome_purple||sno==ActorSnoEnum._p75_itempassive_unique_ring_017_dome_purple_red||IsTriuneProxy(m,attr.Power_Buff_1_Visual_Effect_None))kind=1;
                if(kind>0){if(UseCircles)zones.Add(new Zone{kind=kind,p=p,r=8});continue;}
                if(shield||HighDamageHp<=0)continue;
                double r=FieldRadius(m);
                if(r>0 && !(sno==ActorSnoEnum._x1_adria_geyser && SeasonalGeyser!=null && SeasonalGeyser(m)))
                    zones.Add(new Zone{p=p,r=r,kind=IsAssistArcaneActor(m)?-1:0});
            }
            lastScan=tick;
        }
        int Ring(IWorldCoordinate p){
            if(!UseCircles)return 0;
            int n=0;foreach(var z in zones)if(z.kind>n&&z.p.XYDistanceTo(p)<=z.r)n=z.kind;return n;
        }
        bool Unsafe(IWorldCoordinate p){
            return HazardRisk&&zones.Any(z=>z.kind<=0&&z.p.XYDistanceTo(p)<z.r+1);
        }
        const double ArmorReach=30;
        readonly IWorldCoordinate[] blockedGround=new IWorldCoordinate[5];
        readonly int[] blockedExpiry=new int[5];
        int blockedIndex, groundPress;
        bool groundHeld, walkDefensive;
        void RejectGround(int duration){
            if(walkGoal==null)return;
            blockedGround[blockedIndex]=walkGoal;
            blockedExpiry[blockedIndex]=tick+duration;
            blockedIndex=(blockedIndex+1)%blockedGround.Length;
        }
        bool BlockedGround(IWorldCoordinate p){
            for(int i=0;i<blockedGround.Length;i++)
                if(tick<blockedExpiry[i]&&p.XYDistanceTo(blockedGround[i])<5)return true;
            return false;
        }
        int lateStunUntil;
        bool BlueNear(IWorldCoordinate t){
            return Ring(here)<3&&zones.Any(z=>z.kind==3&&D(z.p)<56&&z.p.XYDistanceTo(t)<55);
        }
        int BlueHits(IWorldCoordinate p){
            if(focus==null||focus.Rarity!=ActorRarity.Champion)return 0;
            return leaders.Count(m=>m.Rarity==ActorRarity.Champion&&m.FloorCoordinate.XYDistanceTo(p)<=ArmorReach);
        }
        bool ManualMouseBusy(){
            int k=Key(siphon);
            return (Down(1)&&k!=1&&Key(army)!=1)||(Down(2)&&k!=2&&Key(army)!=2);
        }
        bool dislocate { get { return bone!=null&&string.Equals(bone.RuneNameEnglish,"Dislocation",StringComparison.OrdinalIgnoreCase); } }
        bool manualArmyDown,manualArmyCd;
        int manualBurstUntil;
        bool SeasonalPack;
        bool ArcaneLanding(IWorldCoordinate p){
            if(!HazardRisk)return false;
            int n=0;
            foreach(var z in zones)if(z.kind==-1){
                double dist=p.XYDistanceTo(z.p);
                if(dist<13||dist<25&&++n>=2)return true;
            }
            return false;
        }
        bool SafeRange(IWorldCoordinate p,IWorldCoordinate center,string reason,bool panic){
            if(panic)return true;
            if(ArcaneLanding(p))return false;
            double d=p.XYDistanceTo(center);
            if(reason=="season"){
                if(d>(phase==5?19:11))return false;
                if(!SeasonalPack&&d<8)return false;
                if(!SeasonalPack&&leaders.Any(m=>m.FloorCoordinate.XYDistanceTo(p)<8))return false;
                return true;
            }
            if(reason=="circle"||reason=="setup-ring")
                return Ring(p)>=2&&d<=(reason=="setup-ring"?ArmorReach:47);
            if(d<20||leaders.Any(m=>m.FloorCoordinate.XYDistanceTo(p)<12))return false;
            return true;
        }
        int nextDangerLog, nextTravelLog, rushIssue;
        bool waitingRush, rushTransformed, rushAccepted, rushMetabolism, rushWasCooling;
        int initialRushCharges, initialRushCooldown;
        // REV15 recorded valid landings as late as tick 37. Only suppress a duplicate
        // movement request during this window. No delay is applied to a verified landing.
        const int RushObservationLimit=42;
        uint rushWorld;
        const int RushTransformLimit=60;
        IWorldCoordinate intendedLanding;
        bool Almost(IPlayerSkill skill){
            if(skill==null||Key(skill)==0)return false;
            if(!skill.IsOnCooldown)return Ready(skill);
            int left=skill.CooldownFinishTick-tick;
            return left>0&&left<=(NormalRisk?60:30);
        }
        bool CanRush(){
            if(waitingRush||rush==null||Key(rush)<=0||tick<nextRush)return false;
            bool doubleCost=rush.RuneNameEnglish=="Metabolism";
            if(hp<=(doubleCost?11:6))return false;
            return doubleCost ? rush.Charges>0 : !rush.IsOnCooldown;
        }
        IWorldCoordinate rushStart, walkGoal;
        bool urgentWalk;
        int lossRearm, entryRetry;
        double paidLife;
        void ObserveRush(){
            if(!waitingRush||intendedLanding==null||rushStart==null||tick<=rushIssue)return;
            double moved=D(rushStart), miss=D(intendedLanding);
            double planned=rushStart.XYDistanceTo(intendedLanding);
            bool landed=moved>=Math.Min(2,planned*.55)&&miss<=Math.Min(5,planned*.45);
            int age=tick-rushIssue;
            bool cooldownChanged=rush!=null&&((!rushWasCooling&&rush.IsOnCooldown)||
                (rush.CooldownStartTick>0&&rush.CooldownStartTick!=initialRushCooldown));
            bool chargeSpent=rushMetabolism&&rush!=null&&rush.Charges<initialRushCharges;
            rushAccepted|=rushTransformed||cooldownChanged||chargeSpent;
            // A cooldown edge confirms the cast but does not prove arrival.
            bool displaced=moved>=Math.Min(2,planned*.55);
            bool resolved=landed||(rushTransformed&&displaced&&age>=18);
            if(!resolved&&age<RushObservationLimit)return;
            waitingRush=false;
            if(moveAt==rushIssue)moveFrom=null;
            if(landed){failedMoves=0;backoff=0;}
        }
        bool HasCircle(IWorldCoordinate target){
            int current=Ring(here);
            return current<3&&zones.Any(z=>z.kind>=2&&z.kind>current&&D(z.p)<55&&z.p.XYDistanceTo(target)<54);
        }
        bool Reposition(IWorldCoordinate target,bool stunRange){
            if(!AutoPosition)return false;
            
            if(conduit||Ring(here)>=2||D(target)>=21||tick<holdUntil&&!CanRush())return false;
            return Move(target,28.5,"space-out",false,true);



        }








        IWorldCoordinate rushAim, rushCenter;
        int aimStarted, aimStable, aimCastMs;
        uint aimWorld;
        string aimReason;
        bool aimEmergency;
        Point aimPixel;
        const int AimSettle=2, AimLimit=10;
        bool StageRush(IWorldCoordinate goal,IWorldCoordinate center,string reason,bool panic){
            Point point;
            if(!CanRush()||!Project(goal,out point)||!CanAim())return false;
            Stop();
            if(!Aim(point))return false;
            walkAt=0;
            rushAim=goal.Offset(0,0,0);rushCenter=center.Offset(0,0,0);
            aimReason=reason;aimEmergency=panic;aimWorld=Hud.Game.Me.WorldId;
            aimStarted=aimStable=tick;aimPixel=point;
            return true;
        }
        bool ContinueRushAim(bool urgent){
            var goal=rushAim;
            if(goal==null)return false;
            rushAim=null;
            int age=tick-aimStarted;
            if(age>AimLimit){nextRush=tick+6;return false;}
            Point point,actual;
            if(!AutoPosition||!CanAim()||!CanRush()||age<0||
               aimWorld!=Hud.Game.Me.WorldId||D(goal)>49||D(goal)<1.8||
               (!aimEmergency&&(urgent||NormalRisk))||Unsafe(goal)||
               !SafeRange(goal,rushCenter,aimReason,aimEmergency)||
               !Project(goal,out point))return false;
            if((aimReason=="circle"||aimReason=="setup-ring")&&Ring(goal)<=Ring(here))return false;
            if(!aimEmergency&&aimReason!="season"&&Ring(here)==3&&D(rushCenter)<=ArmorReach)return false;
            bool shifted=Math.Abs(point.X-aimPixel.X)>3||Math.Abs(point.Y-aimPixel.Y)>3;
            bool aligned=GetCursorPos(out actual)&&Math.Abs(actual.X-point.X)<=3&&Math.Abs(actual.Y-point.Y)<=3;
            if(!aligned||shifted){
                if(!Aim(point))return false;
                aimPixel=point;
                // Reproject while moving, then verify the native pointer at the new position.
                if(!aligned)aligned=GetCursorPos(out actual)&&Math.Abs(actual.X-point.X)<=3&&Math.Abs(actual.Y-point.Y)<=3;
                if(!aligned&&tick-aimStable>=AimSettle)aimStable=tick-1;
            }
            bool sampled=Math.Abs(Hud.Window.Offset.X+Hud.Window.CursorX-point.X)<=5&&
                         Math.Abs(Hud.Window.Offset.Y+Hud.Window.CursorY-point.Y)<=5;
            if(tick-aimStable<AimSettle||!aligned||(!sampled&&(Key(rush)<=2||age<4))){
                if(age>=AimLimit){
                    nextRush=tick+6;
                    return false;
                }
                rushAim=goal;return true;
            }
            if(!BeginGeometry(tick))return false;
            var hit=Terrain("dash",here,goal,2f);
            var xyz=hit!=null&&(bool)hit["ok"]&&(string)hit["state"]=="Ready"?hit["waypoint"] as float[]:null;
            if(xyz==null||xyz.Length<3)return false;
            var check=here.Offset(xyz[0]-here.X,xyz[1]-here.Y,xyz[2]-here.Z);
            if(check.XYDistanceTo(goal)>1.5||Math.Abs(check.Z-goal.Z)>4||Unsafe(check)||
               !SafeRange(check,rushCenter,aimReason,aimEmergency))return false;
            if((aimReason=="circle"||aimReason=="setup-ring")&&Ring(check)<Ring(goal))return false;
            initialRushCharges=(int)rush.Charges;
            initialRushCooldown=(int)rush.CooldownStartTick;
            rushWasCooling=rush.IsOnCooldown;
            rushMetabolism=rush.RuneNameEnglish=="Metabolism";
            rushTransformed=rushAccepted=false;
            if(!Cast(rush,goal,"Rush-"+aimReason)){
                nextRush=tick+4;
                return false;
            }
            walkGoal=null;
            rushOrigin=here.Offset(0,0,0);rushStart=rushOrigin;rushSent=tick;
            paidLife=rushMetabolism?10:5;
            intendedLanding=goal;rushIssue=tick;rushWorld=aimWorld;waitingRush=true;
            nextRush=tick+12;nextMove=tick+10;lockUntil=tick+4;
            moveFrom=rushStart;moveAt=tick;lastMoveMs=aimCastMs=Environment.TickCount;
            return true;
        }
        private readonly List<IActor> _waller=new List<IActor>();
        private bool WallerInWalk(IWorldCoordinate from,IWorldCoordinate to)
        {
            if (_waller.Count==0) return false;
            // Use a live passability power, never a seasonal flag alone.
            var me=Hud.Game.Me;
            int power=me.GetAttributeValueAsInt(Hud.Sno.Attributes.Walk_Passability_Power_SNO,uint.MaxValue,0);
            if (power>0 && LivePassability((uint)power)) return false;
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
        private static float SegmentDistance(IWorldCoordinate a,IWorldCoordinate b,IWorldCoordinate c)
        {
            float x=b.X-a.X, y=b.Y-a.Y;
            float u=Math.Max(0f,Math.Min(1f,((c.X-a.X)*x+(c.Y-a.Y)*y)/Math.Max(0.01f,x*x+y*y)));
            float dx=c.X-a.X-u*x,dy=c.Y-a.Y-u*y;
            return (float)Math.Sqrt(dx*dx+dy*dy);
        }
        bool LivePassability(uint power){
            try{return Hud.Game.Me.Powers.BuffIsActive(power);}catch{return false;}
        }
        Point walkAim;int walkAt;
        int optionalRetry,spacingRetry,lastSpacingMiss,spacingMisses,walkKey;
        string walkReason;
        static bool WalkAllowed(bool force,bool aligned,bool actor,bool monster,bool item,bool busy){
            return aligned&&!busy&&(force||(!actor&&!monster&&!item));
        }
        static bool SkipSpacing(string reason,bool jump,bool panic,int now,int retry){
            return reason=="space-out"&&!jump&&!panic&&now<retry;
        }
        int WalkBinding(){
            int k=auto.GetForceMoveVirtualKey();
            if(k>=160&&k<=165)return 1; // modifiers alone can overlap assist/cycle shortcuts
            if(k<=6||k==AssistKey||k==CycleKey||k==auto.GetForceStandstillVirtualKey())return 1;
            foreach(var s in Hud.Game.Me.Powers.UsedSkills)if(s!=null&&Key(s)==k)return 1;
            return k;
        }
        bool WalkRoute(IWorldCoordinate p){
            if(WallerInWalk(here,p)||!ClearLine(here,p,.7f))return false;
            if(HazardRisk)for(int i=1;i<6;i++){
                var s=here.Offset((p.X-here.X)*i/6,(p.Y-here.Y)*i/6,0);
                foreach(var z in zones)if(z.kind<=0&&s.XYDistanceTo(z.p)<Math.Min(z.r+1,D(z.p)))return false;
            }
            return true;
        }
        bool Move(IWorldCoordinate center,double radius,string reason,bool panic=false,bool exit=false,bool walkOnly=false){
            if(!AutoPosition)return false;
            if(!CanAim())return false;
            if(!BeginGeometry(tick)){
                if(tick>=nextMapLog){
                    nextMapLog=tick+60;
                }
                return false;
            }
            bool urgent=panic&&Unsafe(here);
            if(waitingRush&&!panic)return false;
            bool jump=CanRush()&&!walkOnly;
            if(SkipSpacing(reason,jump,panic,tick,spacingRetry))return false;
            if(!jump&&!panic&&tick<optionalRetry&&(reason=="space-out"||
                (reason=="circle"&&!BlueNear(center))))return false;
            int moveKey=WalkBinding();
            if(!panic&&reason!="season"&&Ring(here)>=2&&focus!=null&&!Unsafe(here)&&
                reason!="circle"&&reason!="setup-ring"&&D(focus.FloorCoordinate)<=(reason=="entry"?ArmorReach:47))return false;
            if(!panic&&reason=="season"&&phase!=2&&Ring(here)==3&&focus!=null&&D(focus.FloorCoordinate)<=ArmorReach)return false;
            if(!panic&&reason!="circle"&&reason!="setup-ring"&&reason!="season"&&tick<burstEnd&&focus!=null&&D(focus.FloorCoordinate)<=49)return false;
            bool circle=reason=="circle"||reason=="setup-ring";
            bool potency=reason=="potency";
            bool entry=reason=="entry"||reason=="setup-ring";
            bool pureDash=potency||reason=="burst";
            if(pureDash&&!jump)return false;
            if(urgent){
                if(waitingRush&&tick-rushIssue<7)return false;
                if(!jump&&!walkOnly&&moveFrom!=null&&tick-moveAt<5)return false;
            }else if(jump){
                // Ready dash uses the existing aim and input checks.
            }else if(circle&&moveFrom==null){
                if(tick<nextMove&&!BlueNear(center)&&!walkOnly)return false;
            }else if(tick<nextMove||tick<backoff||moveFrom!=null){
                if(!panic||tick<moveAt+20||tick<nextMove)return false;
                if(tick<backoff&&tick<moveAt+36&&hp>NormalDamageHp)return false;
                moveFrom=null;
            }







            double angle=Math.Atan2(here.Y-center.Y,here.X-center.X);
            var pivot=center;
            if(panic){
                var anchor=focus!=null&&focus.IsAlive?focus.FloorCoordinate:center;
                var group=leaders.Where(m=>m.FloorCoordinate.XYDistanceTo(anchor)<=24).Select(m=>m.FloorCoordinate).ToList();
                if(group.Count==0)group=mobs.Where(m=>m.FloorCoordinate.XYDistanceTo(anchor)<=20).Select(m=>m.FloorCoordinate).ToList();
                pivot=group.Count==0?anchor:anchor.Offset(group.Average(p=>p.X)-anchor.X,group.Average(p=>p.Y)-anchor.Y,0);
            }
            double bearing=Math.Atan2(here.Y-pivot.Y,here.X-pivot.X);
            double score=double.MaxValue; IWorldCoordinate best=null;bool dash=false;
            Action<IWorldCoordinate> test=p=>{
                double d=D(p),range=p.XYDistanceTo(center);
                Point q;
                if(d<(circle?0.8:1.8)||d>49||!Project(p,out q)||Unsafe(p))return;
                int ring=Ring(p);
                if(range>47&&(circle||potency))return;
                
                if(!SafeRange(p,center,reason,panic))return;
                if(circle&&(ring<2||ring<=Ring(here)))return;
                if(!circle&&(entry||reason=="space-out")){
                    if(range<20||range>ArmorReach)return;
                    if(leaders.Any(m=>p.XYDistanceTo(m.FloorCoordinate)<10))return;
                }


                if(potency){
                    if(d<3||range<Math.Min(20,radius-2))return;
                    if(Ring(here)>=2&&ring<Ring(here)&&D(center)>=23)return;
                }
                
                
                if((reason=="exit"||reason=="burst")&&(range>47||range<Math.Min(31,D(center)+6)))return;
                if(reason=="burst"&&(!jump||Ring(p)<2))return;
                
                
                if(!panic&&reason=="range"&&Ring(p)<=Ring(here)&&D(center)>=17)return;
                if(reason=="range"&&range<28)return;
                if(reason=="exit"&&range<33&&D(center)>=26)return;
                if(reason=="exit"&&D(center)<26&&range<28&&ring==0)return;
                if(!panic&&reason!="entry"&&reason!="season"&&focus!=null&&Elite(focus)&&p.XYDistanceTo(focus.FloorCoordinate)>47)return;
                if(!panic&&range>Math.Max(radius+5,48)&&range>=D(center)-2)return;
                if(!panic && radius<=20 && range>radius+2 && range>D(center)-5)return;
                double value=Math.Abs(range-radius)*2+d*.19;
                if(!panic&&radius<=20&&range<=radius)value=d*.14;
                if(potency){
                    value+=mobs.Count(m=>m.FloorCoordinate.XYDistanceTo(p)<10)*16;
                    if(range<26&&!entry&&radius>28)value+=90;
                    if(range>47)return;
                    if(Ring(here)>=2&&ring<Ring(here)&&D(center)>=23)return;
                }
                if(!panic&&!circle&&radius>=30&&range<24)value+=120;
                if(circle){
                    value=d*.62+Math.Abs(26-range)*.55+(3-ring)*600;
                    if(range<12)value+=12;
                }else if(reason=="season"){
                    if(range>radius+2&&range>=D(center)-4)return;
                    value=Math.Abs(range-(phase==5?16:SeasonalPack?0:9))*5+d*.14;
                }else if(radius>20&&range<=47||range<=radius+1)value-=Ring(p)*24;
                if(reason=="exit"&&range<33)value+=(33-range)*4;
                if(reason=="exit"&&range>32&&range<=47&&ring>=2)value-=ring*90;
                if(panic&&range>48)value+=80;
                if(panic||potency||entry&&!circle||reason=="exit")value+=mobs.Count(m=>m.FloorCoordinate.XYDistanceTo(p)<10)*14;
                if(entry||reason=="space-out"||circle)value-=Math.Min(BlueHits(p),8)*14;
                if(panic&&focus!=null&&Elite(focus)){
                    double separation=p.XYDistanceTo(focus.FloorCoordinate);
                    value+=Math.Abs(28.5-separation)*2+Math.Max(0,20-separation)*20;
                }
                if(panic&&!urgent&&phase>0&&phase!=3&&hp>40&&burstUntil<=tick)value+=range*6;
                if(panic&&range<Math.Min(30,D(center)+6))value+=100;
                if(panic&&range<21)value+=(21-range)*5;
                if(panic){
                    value+=mobs.Count(m=>m.FloorCoordinate.XYDistanceTo(p)<10)*7;
                    double turn=Math.Atan2(p.Y-pivot.Y,p.X-pivot.X)-bearing;
                    double radial=p.XYDistanceTo(pivot);
                    if(D(pivot)>8){
                        value+=Math.Abs(radial-28.5)*1.7;
                        value+=Math.Max(0,1-Math.Cos(turn)-.65)*32;
                        value-=side*Math.Sin(turn)*30;
                    }

                }
                if(HazardRisk)value+=zones.Count(z=>z.kind==-1&&z.p.XYDistanceTo(p)<25)*9;
                
                // Prefer a free click point, never treat a monster along the route as terrain.
                if(!jump&&moveKey==1&&!panic&&value<score&&mobs.Any(m=>m.FloorCoordinate.XYDistanceTo(p)<3))value+=12;
                if(value>=score)return;
                bool use=jump&&(!circle||d>=1.8)&&(d>6||exit||panic||entry||circle||reason=="season");
                if(use&&!CanRush())return;
                if(use){
                    var hit=Terrain("dash",here,p,2f);
                    var xyz=hit!=null&&(bool)hit["ok"]&&(string)hit["state"]=="Ready"?hit["waypoint"] as float[]:null;
                    if(xyz==null||xyz.Length<3)return;
                    var landing=here.Offset(xyz[0]-here.X,xyz[1]-here.Y,xyz[2]-here.Z);
                    if(landing.XYDistanceTo(p)>1.5||Math.Abs(landing.Z-p.Z)>4||Unsafe(landing)||!Project(landing,out q))return;
                    if(!SafeRange(landing,center,reason,panic))return;
                    if((circle||potency)&&Ring(landing)<ring)return;
                    if((circle||potency||exit)&&landing.XYDistanceTo(center)>48)return;
                    if((entry||reason=="space-out")&&(landing.XYDistanceTo(center)>ArmorReach||!circle&&landing.XYDistanceTo(center)<19))return;
                    p=landing;
                }else{
                    if(!WalkRoute(p))return;
                }
                if(!use&&BlockedGround(p))return;
                best=p;score=value;dash=use;
            };
            foreach(var z in zones){
                if(z.kind<=0)continue;
                if(circle&&(z.kind<2||z.kind<=Ring(here)))continue;
                test(z.p);
                if(!circle&&!potency&&!entry&&!exit&&!panic)continue;
                if(D(z.p)>57||z.p.XYDistanceTo(center)>56)continue;
                for(int j=0;j<8;j++){
                    double theta=j*Math.PI/4;
                    test(z.p.Offset((float)(5*Math.Cos(theta)),(float)(5*Math.Sin(theta)),0));
                }
            }
            for(int i=0;!circle&&i<16;i++){
                double a=angle+side*i*Math.PI/8;
                if(reason=="season"&&SeasonalPack&&i==0)test(center);
                if(panic&&i<4){
                    double arc=bearing+side*(i<2?1:-1)*(i%2==0?.48:.91);
                    test(pivot.Offset((float)(28.5*Math.Cos(arc)),(float)(28.5*Math.Sin(arc)),0));
                }
                if(reason=="entry"&&i==0&&D(center)<33)test(center.Offset((float)(27*Math.Cos(a)),(float)(27*Math.Sin(a)),0));
                test(center.Offset((float)(radius*Math.Cos(a)),(float)(radius*Math.Sin(a)),0));
                if(panic||radius>20)test(center.Offset((float)(26*Math.Cos(a)),(float)(26*Math.Sin(a)),0));
                if(exit||panic){
                if(potency||exit){
                    test(here.Offset((float)(4.5*Math.Cos(a)),(float)(4.5*Math.Sin(a)),0));
                }
                if(panic){
                        test(here.Offset((float)(6*Math.Cos(a)),(float)(6*Math.Sin(a)),0));
                        test(here.Offset((float)(14*Math.Cos(a)),(float)(14*Math.Sin(a)),0));
                    }
                    test(here.Offset((float)(10*Math.Cos(a)),(float)(10*Math.Sin(a)),0));
                    test(here.Offset((float)(29*Math.Cos(a)),(float)(29*Math.Sin(a)),0));
                }
                if(reason=="exit"||panic||D(center)>48)test(here.Offset((float)(19*Math.Cos(a)),(float)(19*Math.Sin(a)),0));
            }
            if(best==null){
                if(jump&&(circle||panic||entry)&&tick>=nextTravelLog){
                    nextTravelLog=tick+12;
                }
                if(reason=="season"&&tick>=nextSeasonLog){
                    nextSeasonLog=tick+15;
                }
                if(jump&&(panic||circle))return Move(center,radius,reason,panic,false,true);
                if(!circle){nextMove=tick+5;side=-side;}return false;
            }
            
            if(dash){
                if(StageRush(best,center,reason,panic))return true;
                if(panic||circle)return Move(center,radius,reason,panic,false,true);
                return false;
            }else{
                // Keep an existing channel until the destination and input are actionable.
                if(!Project(best,out walkAim)||!Aim(walkAim))return false;
                walkReason=reason;walkKey=moveKey;
                walkAt=tick;walkDefensive=panic;urgentWalk=urgent;walkGoal=best.Offset(0,0,0);
                nextMove=tick+10;lockUntil=tick+4;
            }
            if(walkAt==0){moveFrom=here.Offset(0,0,0);moveAt=tick;lastMoveMs=Environment.TickCount;}
            if(walkAt==0&&panic&&!urgent&&hp<=NormalDamageHp&&burstUntil<=tick)lossRearm=tick+18;
            return true;
        }
        int armor;
        double armorLeft;
        bool hasCoE;
        int nextReadyLog, nextMapLog, lastHit, nextProbeLimit, lastEscape, combatPause, nextIdleLog, rushSent;
        IWorldCoordinate rushOrigin;
        void Idle(string reason){
            if(tick<nextIdleLog)return;
            nextIdleLog=tick+18;
        }
        double priorHealth=100;
        
        void Read(){
            if(moveFrom!=null&&(!waitingRush||moveAt!=rushIssue)){
                if(D(moveFrom)>2||(walkGoal!=null&&moveAt!=rushIssue&&
                    (D(walkGoal)<=1||moveFrom.XYDistanceTo(walkGoal)-D(walkGoal)>=1))){
                    moveFrom=null;failedMoves=0;
                }
                else if(tick-moveAt>=25 && unchecked((uint)(Environment.TickCount-lastMoveMs))>=320u){
                    RejectGround(30);moveFrom=null;failedMoves++;side=-side;
                    backoff=tick+Math.Min(90,failedMoves*20);
                    // A failed optional walk must not immediately take the cursor back from combat.
                    if(walkReason=="circle"||walkReason=="space-out")optionalRetry=tick+12;
                }
            }
            var me=Hud.Game.Me;var b=me.Powers;var powers=Hud.Sno.SnoPowers;
            army=bone=rush=siphon=command=revive=null;
            foreach(var s in b.UsedSkills){
                if(s==null||s.SnoPower==null)continue;
                uint n=s.SnoPower.Sno;
                if(n==powers.Necromancer_ArmyOfTheDead.Sno)army=s;
                if(n==powers.Necromancer_BoneArmor.Sno)bone=s;
                if(n==powers.Necromancer_BloodRush.Sno)rush=s;
                if(n==powers.Necromancer_SiphonBlood.Sno)siphon=s;
                if(n==powers.Necromancer_CommandSkeletons.Sno)command=s;
                if(n==powers.Necromancer_Revive.Sno)revive=s;
            }
            var c=b.GetBuff(430674u);
            hasCoE=c!=null&&c.Active&&c.TimeLeftSeconds!=null&&c.TimeLeftSeconds.Length>7;
            remain=hasCoE?c.TimeLeftSeconds[6]:0;physical=remain>0;
            until=!hasCoE||physical?0:c.TimeLeftSeconds[2]>0?c.TimeLeftSeconds[2]:4+c.TimeLeftSeconds[7];
            
            
            
            var buff=b.GetBuff(453563u);
            stacks=buff!=null&&buff.Active&&buff.IconCounts!=null&&buff.IconCounts.Length>10?buff.IconCounts[10]:0;ps=stacks>0&&buff.TimeLeftSeconds!=null&&buff.TimeLeftSeconds.Length>10?buff.TimeLeftSeconds[10]:0;
            var ab=b.GetBuff(466857u);
            armor=ab!=null&&ab.Active?ab.IconCounts[0]:0;armorLeft=armor>0?ab.TimeLeftSeconds[0]:0;
            shield=b.BuffIsActive(266254u);conduit=b.BuffIsActive(403404u)||b.BuffIsActive(263029u);
            hp=100d*me.Defense.HealthCur/Math.Max(1d,me.Defense.HealthMax);
            
            double loss=previous-hp;
            if(paidLife>0&&tick-rushSent<=15&&loss>0){
                double cost=Math.Min(paidLife,loss);
                loss-=cost;priorHealth-=cost;paidLife-=cost;
            }
            if(hp>=priorHealth){priorHealth=hp;lastHit=tick;}
            if(hp>NormalDamageHp||loss>=5)lossRearm=0;
            if(loss>=15||priorHealth-hp>=20){
                burstUntil=tick+18;priorHealth=hp;lastHit=tick;
            }else if(tick-lastHit>=24){priorHealth=hp;lastHit=tick;}
            previous=hp;


            if(tick-lastScan>=3||tick<lastScan)Scan();
            fast=Ring(here)==3||b.BuffIsActive(266258u);
            ObserveRush();
            if(castPending&&(army==null||army.IsOnCooldown||tick-castTick>=24)){
                bool ok=army!=null&&army.IsOnCooldown;
                if(ok){
                    lateStunUntil=paired==0?castTick+120:0;paired=0;retreat=true;holdUntil=castTick+90;
                    burstEnd=castTick+120;
                    exitCheck=tick+44;
                    
                }
                castPending=false;
            }
        }
        IMonster Pick(){
            leaders.Sort((a,b)=>Jug(a)!=Jug(b)?(Jug(a)?-1:1):Life(a).CompareTo(Life(b)));
            var weak=mobs.Where(m=>!Elite(m)&&m.Rarity!=ActorRarity.RareMinion&&Dist(m)<55).OrderBy(Life).FirstOrDefault();
            bool c=CycleHeld();
            if(c&&!ctrl){
                if(chosen==0&&!trash&&weak!=null)trash=true;
                else{
                    trash=false;int index=chosen==0?0:leaders.FindIndex(m=>m.AcdId==chosen)+1;
                    chosen=index<leaders.Count?leaders[index].AcdId:0;
                }
                ctrlFlash=tick+24;sticky=0;
            }
            ctrl=c;
            if(weak==null)trash=false;
            if(trash)return mobs.FirstOrDefault(m=>m.AcdId==sticky&&!Elite(m)&&Dist(m)<48)??weak;
            var forced=leaders.Find(m=>m.AcdId==chosen);
            if(forced!=null)return forced;
            chosen=0;
            return leaders.Find(m=>m.AcdId==sticky)??leaders.OrderBy(m=>Dist(m)+(Jug(m)?20:0)).FirstOrDefault()
                ??mobs.Find(m=>m.AcdId==sticky&&Dist(m)<48)??mobs.OrderBy(Dist).FirstOrDefault();
        }
        bool Bone(bool opening){
            if(!Ready(bone)||tick<nextBone)return false;
            if(!space&&Key(bone)<=2)return false;
            int near=mobs.Count(m=>Dist(m)<=ArmorReach);
            if(near==0)return false;
            if(!opening&&!space&&!dislocate)return false;
            
            
            if(opening){
                if(armor>0&&armorLeft>2)return false;
                
            }
            if(!Cast(bone,Key(bone)<=2?here:null,opening?"Armor":"Dislocation"))return false;
            if(space&&opening&&ArmyWindow&&Almost(army)&&sticky!=0&&leaders.Any(m=>m.AcdId==sticky&&Dist(m)<=ArmorReach)){
                paired=sticky;stunTick=tick;
            }
            bonePress=Environment.TickCount;boneHeld=true;
            nextBone=tick+14;return true;
        }
        bool Command(IMonster m){
            if(command==null||auto.RathmaCommandGreen(command)||tick<nextCommand||!Ready(command))return false;
            bool buff=Hud.Game.Me.Powers.BuffIsActive(476047u);
            if(m!=null&&Dist(m)>60)return false;
            if(buff&&(m==null||commanded==m.AcdId))return false;
            if(space&&m!=null&&sticky!=m.AcdId&&leaders.Any(e=>e.AcdId==sticky))return false;
            int key=Key(command);
            if(!space&&(key<=2||ManualMouseBusy()))return false;
            if(m==null&&key<=2)return false;
            if(channel!=0){
                if(key<=2||key==channel||tap!=0||Down(key)||!CanAim()||lastIssue==tick)return false;
                if(!s7o_AutoSkill.RathmaInput(key,false))return false;
                tap=key;lastIssue=tick;
            }else if(!Cast(command,null,"Command-"+(m==null?"pending":m.AcdId.ToString())))return false;
            commanded=m==null?0:m.AcdId;lastCommand=tick;nextCommand=tick+(m==null?12:20);
            return true;
        }








        bool Revive(){
            // Only spend a cast on a fresh cluster. Never retry the same bodies.
            if(!space||revives>=10||bodies.Count<3||tick<nextRevive||!Ready(revive)||
                castPending||tick<burstEnd||Ready(army))return false;
            IActor best=null;int count=2;
            foreach(var body in bodies){
                Point p;
                if(!Project(body.FloorCoordinate,out p))continue;
                int n=0;
                foreach(var other in bodies)if(other.FloorCoordinate.XYDistanceTo(body.FloorCoordinate)<=17)n++;
                if(n>count){count=n;best=body;if(count>=10)break;}
            }
            if(best==null||!Cast(revive,best.FloorCoordinate,"Revive"))return false;
            foreach(var body in bodies)if(body.FloorCoordinate.XYDistanceTo(best.FloorCoordinate)<=20)attempted.Add(body.AcdId);
            nextRevive=tick+150;return true;
        }
        // Use the visible elite cluster. A wider pull than the documented damage radius
        // is not assumed. Every candidate must include the selected elite.
        bool groupAim,protectPoint;
        int groupAimTick;
        uint groupFocus;
        IWorldCoordinate ArmyCenter(IWorldCoordinate target){
            groupAim=false;
            // Planning tolerance only. Death Valley has no published separate pull radius.
            const double reach=30.001;
            var pack=leaders.Where(m=>m.IsAlive&&Math.Abs(m.FloorCoordinate.Z-target.Z)<7&&
                m.FloorCoordinate.XYDistanceTo(target)<=2*reach&&Dist(m)<=49+reach)
                .OrderBy(m=>m.FloorCoordinate.XYDistanceTo(target)).Take(24).ToList();
            if(pack.Count==0)return target;
            Func<IWorldCoordinate,bool> valid=p=>{
                Point screen;
                return D(p)<=49&&p.XYDistanceTo(target)<=reach&&Project(p,out screen);
            };
            // Anchor on an immovable elite, even when another elite owns the Siphon lock.
            var fixedElite=pack.Where(m=>Jug(m)&&valid(m.FloorCoordinate))
                .OrderByDescending(m=>pack.Count(n=>n.FloorCoordinate.XYDistanceTo(m.FloorCoordinate)<=reach))
                .ThenByDescending(m=>m.AcdId==sticky).ThenBy(m=>m.AcdId).FirstOrDefault();
            if(fixedElite!=null){
                groupAim=true;
                return fixedElite.FloorCoordinate;
            }
            if(pack.Count<2)return target;
            var pts=pack.Select(m=>m.FloorCoordinate).ToList();
            IWorldCoordinate result=target;
            int covered=0;
            double cost=double.MaxValue;
            Action<IWorldCoordinate> score=p=>{
                if(!valid(p))return;
                int n=0;double sum=0;
                foreach(var e in pts){
                    double d=e.XYDistanceTo(p);
                    if(d<=reach){n++;sum+=d*d;}
                }
                if(n>covered||n==covered&&sum<cost){covered=n;cost=sum;result=p;}
            };
            // Minimize squared distance for the largest reachable group. Two elites yield their midpoint.
            score(target.Offset(pts.Average(e=>e.X)-target.X,pts.Average(e=>e.Y)-target.Y,0));
            if(covered<pts.Count){
                for(int i=0;i<pts.Count;i++)for(int j=i+1;j<pts.Count;j++){
                    var a=pts[i];var b=pts[j];
                    var mid=target.Offset((a.X+b.X)*.5f-target.X,(a.Y+b.Y)*.5f-target.Y,0);
                    score(mid);
                    if(pts.Count>2&&valid(mid)){
                        var local=pts.Where(e=>e.XYDistanceTo(mid)<=reach).ToList();
                        if(local.Count>2)score(target.Offset(local.Average(e=>e.X)-target.X,local.Average(e=>e.Y)-target.Y,0));
                    }
                }
                score(target);
            }
            groupAim=covered>=2;
            return groupAim?result:target;
        }
        bool StartArmy(IWorldCoordinate target,bool requireBone){
            if(!ArmyWindow||D(target)>50)return false;
            // Only a real cooldown can release the combo. Input throttles and elapsed ticks cannot.
            if(requireBone&&!bone.IsOnCooldown)return false;
            var aimPoint=ArmyCenter(target);
            if(groupAim){
                Point q;
                if(!Project(aimPoint,out q)||!CanAim())return false;
                bool sampled=Math.Abs(Hud.Window.Offset.X+Hud.Window.CursorX-q.X)<=5&&
                    Math.Abs(Hud.Window.Offset.Y+Hud.Window.CursorY-q.Y)<=5;
                if(!sampled&&(groupFocus!=sticky||tick<groupAimTick||tick-groupAimTick>6)){
                    Stop();
                    if(!Aim(q))return false;
                    groupFocus=sticky;groupAimTick=tick;
                    return true;
                }
                if(!sampled&&tick-groupAimTick<3){Aim(q);return true;}
            }
            groupFocus=0;
            if(!Cast(army,aimPoint,"Army"))return false;
            protectPoint=groupAim;
            armyDownMs=Environment.TickCount;
            lastBurstPoint=target.Offset(0,0,0);armyTarget=focus.AcdId;castTick=tick;castPending=true;nextArmy=tick+15;
            walkAt=0;
            return true;
        }
        void Play(){
            if(!Equipped){ReleaseRathma();return;}
            var me=Hud.Game.Me;
            if(auto==null)auto=Hud.GetPlugin<s7o_AutoSkill>();
            // Transform may outlast the old 24-tick window. Never send inputs while transformed.
            tick=Hud.Game.CurrentGameTick;
            if(waitingRush){
                int age=tick-rushIssue;
                if(me==null||me.WorldId!=rushWorld||age<0||age>=RushTransformLimit){
                    ReleaseRathma();
                    return;
                }
                if(me.AnimationState==AcdAnimationState.Transform && auto!=null && me.HasValidActor &&
                    !me.IsDead && Hud.Game.IsInGame && !Hud.Game.IsInTown && !Hud.Game.IsLoading &&
                    !Hud.Game.IsPaused && Hud.Window.IsForeground && AssistHeld() &&
                    (Hud.Game.MapMode==MapMode.Minimap||Hud.Game.MapMode==MapMode.PermaMap) &&
                    !s7o_InputReleaseArbiter.HasOtherOwner("Rathma")){
                    rushTransformed=true;
                    Stop();
                    return;
                }
            }
            if(auto==null||!Hud.Window.IsForeground||Hud.Game.IsInTown||Hud.Game.IsPaused||Hud.Game.IsLoading||
                me.IsDead||!me.HasValidActor||me.AnimationState==AcdAnimationState.CastingPortal||me.AnimationState==AcdAnimationState.Transform||
                (Hud.Game.MapMode!=MapMode.Minimap&&Hud.Game.MapMode!=MapMode.PermaMap)||auto.RathmaBlocked()||
                s7o_InputReleaseArbiter.HasOtherOwner("Rathma")||s7o_InputReleaseArbiter.HasPendingRelease){ReleaseRathma();return;}
            space=AssistHeld();
            if(!space){
                if(wasAssisting){
                    ClearSelection();
                    commanded=0;
                    nextCommand=tick+15;
                }
                wasAssisting=false;
                ResetCombo();phase=0;Stop();walkAt=0;focus=null;
                if(!ManualUpkeep){manualArmyDown=manualArmyCd=false;manualBurstUntil=0;return;}
            }
            here=me.FloorCoordinate;Read();
            if(!space){
                // Never move or suppress the player's pointer or Army key.
                bool down=army!=null&&Key(army)>0&&Down(Key(army));
                bool cd=army!=null&&army.IsOnCooldown;
                if((down&&!manualArmyDown&&!cd)||(cd&&!manualArmyCd))manualBurstUntil=tick+120;
                manualArmyDown=down;manualArmyCd=cd;
                if(ManualMouseBusy()||Down(16)||Down(17)||Down(18)||Hud.Inventory.HoveredItem!=null)return;
                var hover=Hud.Game.SelectedMonster2;
                var manual=hover==null?null:mobs.Find(m=>m.AcdId==hover.AcdId&&m.IsOnScreen);
                if(tick>=nextSample){
                    nextSample=tick+60;
                }
                if(Key(bone)>2){
                    if(Bone(true))return;
                    if(dislocate&&(tick<manualBurstUntil||NormalRisk&&!CanRush())&&Bone(false)){manualBurstUntil=0;return;}
                }
                Command(manual);











                return;
            }
            manualArmyDown=false;manualArmyCd=army!=null&&army.IsOnCooldown;manualBurstUntil=0;
            if(!wasAssisting){
                ctrl=CycleHeld();wasAssisting=true;
                var initial=Hud.Game.SelectedMonster2;
                if(initial!=null&&leaders.Any(m=>m.AcdId==initial.AcdId))sticky=initial.AcdId;
            }
            bool urgentNow=AutoPosition&&Unsafe(here);
            if(rushAim!=null&&ContinueRushAim(urgentNow))return;
            // Leave the cursor at the confirmed aim until the game consumes the press.
            if(waitingRush&&tick-rushIssue<7&&!urgentNow&&D(rushStart)<2)return;
            if(walkAt!=0&&((urgentNow||NormalRisk)&&CanRush()||walkGoal==null||Unsafe(walkGoal)||urgentNow!=urgentWalk))walkAt=0;
            if(urgentNow){
                if(walkAt==0){

                    var threat=zones.Where(z=>z.kind<=0&&D(z.p)<z.r+1).OrderBy(z=>D(z.p)-z.r).First();
                    if(!CanRush()&&NormalRisk&&dislocate&&Bone(false))return;
                    bool issued=Move(threat.p,33,"avoid",true);
                    if(tick>=nextDangerLog){
                        nextDangerLog=tick+10;
                    }
                    if(!issued)Stop();
                            return;
                }
            }else if(castPending&&!NormalRisk){
                // Keep the ground aim until the cooldown is observed or the existing attempt expires.
                if(protectPoint)return;
                var locked=mobs.Find(m=>m.AcdId==armyTarget&&m.IsAlive&&Dist(m)<=49&&m.IsOnScreen);
                if(locked!=null&&!NormalRisk){focus=locked;Channel(locked.FloorCoordinate);}
                return;
            }
            // Recover mitigation on the first reachable pack, including a partial Physical cycle.
            if(walkAt==0&&!Unsafe(here)&&(armor==0||armorLeft<=2)&&Bone(true)){
                walkAt=0;
                return;
            }

            if(!AutoPosition)walkAt=0;
            if(walkAt!=0){
                if(tick==walkAt)return;
                int age=tick-walkAt;
                walkAt=0;
                Point pos,projected;
                bool force=walkKey>6;
                bool pointer=GetCursorPos(out pos)&&Math.Abs(pos.X-walkAim.X)<4&&Math.Abs(pos.Y-walkAim.Y)<4;
                bool sampled=Math.Abs(Hud.Window.Offset.X+Hud.Window.CursorX-walkAim.X)<=5&&Math.Abs(Hud.Window.Offset.Y+Hud.Window.CursorY-walkAim.Y)<=5;
                bool route=age>0&&age<=12&&CanAim()&&WalkBinding()==walkKey&&Project(walkGoal,out projected)&&
                    Math.Abs(projected.X-walkAim.X)<12&&Math.Abs(projected.Y-walkAim.Y)<12&&
                    BeginGeometry(tick)&&WalkRoute(walkGoal);
                bool ringWalk=walkReason=="circle"||walkReason=="setup-ring";
                if(ringWalk&&Ring(walkGoal)<=Ring(here))route=false;
                bool actor=Hud.Game.SelectedActor!=null,monster=Hud.Game.SelectedMonster2!=null,item=Hud.Inventory.HoveredItem!=null;
                bool busy=(walkKey!=channel&&Down(walkKey))||(auto.GetForceStandstillVirtualKey()!=0&&shift==0&&Down(auto.GetForceStandstillVirtualKey()));
                bool sent=false;
                if(route&&WalkAllowed(force,pointer&&sampled,actor,monster,item,busy)){
                    Stop();
                    if(!s7o_InputReleaseArbiter.HasPendingRelease&&s7o_AutoSkill.RathmaInput(walkKey,false)){
                        sent=true;tap=walkKey;groundPress=Environment.TickCount;groundHeld=true;
                        if(walkDefensive&&!urgentWalk&&hp<=NormalDamageHp&&burstUntil<=tick)lossRearm=tick+18;
                        moveFrom=here.Offset(0,0,0);moveAt=tick;lastMoveMs=Environment.TickCount;
                        spacingMisses=0;
                    }
                }
                if(sent)return;
                if(route&&pointer&&sampled&&(actor||monster||item)&&!force)RejectGround(24);
                if(walkReason=="space-out"){
                    spacingMisses=tick-lastSpacingMiss>30?1:spacingMisses+1;
                    lastSpacingMiss=tick;
                    if(spacingMisses>=2){spacingRetry=tick+36;spacingMisses=0;}
                }
                backoff=nextMove=tick+(urgentNow||walkDefensive?1:4);
                if(walkDefensive){lossRearm=0;lastEscape=tick;}
                lockUntil=0;
                if(urgentNow||!pointer||busy||!CanAim())return;
                // Continue normal combat on this update after a rejected optional walk.
            }
            focus=Pick();
            if(channel!=0&&!trash&&chosen==0&&focus!=null&&!Elite(focus)){
                var current=mobs.Find(m=>m.AcdId==held&&Dist(m)<=48&&m.IsOnScreen&&!Elite(m));
                if(current!=null)focus=current;
            }
            if(tick<burstEnd&&(chosen==0||chosen==armyTarget)&&!trash&&sticky==armyTarget)
                focus=mobs.Find(m=>m.AcdId==armyTarget&&(Elite(m)||focus==null||!Elite(focus))&&Dist(m)<=50)??focus;
            // Ignore short visibility gaps during a dash without chasing a confirmed corpse.
            if(!trash&&seenPoint!=null&&tick>=seenTick&&tick-seenTick<45&&
               (focus==null||!Elite(focus))&&!Hud.Game.Monsters.Any(m=>m!=null&&m.AcdId==sticky&&!m.IsAlive)){
                if((Unsafe(here)||NormalRisk)&&Move(seenPoint,41,"avoid",true))return;
                if(D(seenPoint)>48&&Move(seenPoint,39,"reacquire"))return;
                if(channel!=0&&held==sticky)return;
                if(focus!=null)Channel(focus.FloorCoordinate);
                return;
            }
            if(focus==null){
                paired=0;Stop();Idle("no-target");
                if((Unsafe(here)||NormalRisk)&&lastBurstPoint!=null&&D(lastBurstPoint)<48&&
                    Move(lastBurstPoint,42,"avoid",true))return;
                phase=UseSeason&&SeasonalPhase!=null?SeasonalPhase(tick,false):0;
                if(phase>0){

                    return;
                }
                if(retreat&&lastBurstPoint!=null&&D(lastBurstPoint)<18&&!conduit&&Ring(here)<2&&
                    (CanRush()||tick>=holdUntil)&&Move(lastBurstPoint,28.5,"space-out",false,true))return;

                Revive();return;
            }
            if(Elite(focus)){seenPoint=focus.FloorCoordinate.Offset(0,0,0);seenTick=tick;}
            else seenPoint=null;
            if(sticky!=focus.AcdId){
                paired=0;
                sticky=focus.AcdId;ResetProbe();Stop();
            }
            var target=focus.FloorCoordinate;
            var anchor=Elite(focus)?focus:leaders.OrderBy(Dist).FirstOrDefault()??focus;
            phase=UseSeason&&SeasonalPhase!=null?SeasonalPhase(tick,anchor.Rarity==ActorRarity.Boss):0;
            if(phase>0&&leaders.Count==0&&SeasonalTrashFocus!=null)anchor=SeasonalTrashFocus(tick,mobs)??anchor;
            var center=anchor.FloorCoordinate;
            SeasonalPack=false;
            if(phase>0&&leaders.Count>1){
                // Use the tightest of the most populated accessible elite clusters.
                int bestCount=1;
                double bestCost=double.MaxValue;
                foreach(var seed in leaders){
                    if(Dist(seed)>60||Math.Abs(seed.FloorCoordinate.Z-here.Z)>8)continue;
                    var origin=seed.FloorCoordinate;
                    var group=leaders.Where(m=>Math.Abs(m.FloorCoordinate.Z-origin.Z)<7&&m.FloorCoordinate.XYDistanceTo(origin)<=22).ToList();
                    if(group.Count<bestCount||group.Count<2)continue;
                    var point=origin.Offset(group.Average(m=>m.FloorCoordinate.X)-origin.X,group.Average(m=>m.FloorCoordinate.Y)-origin.Y,0);
                    int count=group.Count(m=>m.FloorCoordinate.XYDistanceTo(point)<=11);
                    if(count<2||D(point)>55)continue;
                    double cost=D(point)+point.XYDistanceTo(anchor.FloorCoordinate)*.5+group.Average(m=>m.FloorCoordinate.XYDistanceTo(point));
                    if(count<bestCount||count==bestCount&&cost>=bestCost)continue;
                    bestCount=count;bestCost=cost;center=point;
                    SeasonalPack=group.Any(m=>m.FloorCoordinate.XYDistanceTo(point)>2&&m.FloorCoordinate.XYDistanceTo(point)<=11);
                }
            }




            if(phase!=lastPhase){
                lastPhase=phase;
            }
            bool hazard=!shield&&Unsafe(here);
            bool panic=NormalRisk;
            bool danger=hazard||panic;
            if(panic)combatPause=tick+12;
            if(tick>=nextSample){
                nextSample=tick+30;
            }
            bool ready=!castPending&&Ready(army)&&tick>=nextArmy;
            bool canStun=Ready(bone)&&tick>=nextBone;
            bool reachable=D(target)<=50&&focus.IsOnScreen;
            bool near=D(target)<=ArmorReach;
            bool isolatedJug=Jug(focus)&&mobs.Count(m=>!Elite(m)&&m.FloorCoordinate.XYDistanceTo(target)<=ArmorReach)<3;
            bool needStun=(!isolatedJug||near)&&bone!=null&&Key(bone)!=0;
            bool attackNow=ready&&ArmyWindow;
            bool pairLive=paired!=0&&paired==sticky&&tick-stunTick<=66;
            if(!pairLive)paired=0;
            if(pairLive&&!ready&&!Almost(army)&&tick-stunTick>58){paired=0;pairLive=false;}
            if(tick>=nextReadyLog&&ready){
                nextReadyLog=tick+18;
            }
            bool prep=ready||Almost(army);
            if(panic&&!CanRush()&&dislocate&&canStun&&Bone(false))return;
            if(!hazard&&needStun&&reachable&&canStun&&near){
                if(StunWindow&&prep&&Pair())return;
                if(!ready&&tick<lateStunUntil&&Bone(false)){lateStunUntil=0;return;}
            }
            if(danger&&(tick>=lastEscape||CanRush()&&tick>=moveAt+12)){
                bool flank=phase>0&&phase!=3&&!panic;
                if(Move(flank?center:target,flank?10:28.5,"avoid",true)){
                    lastEscape=tick+10;return;
                }
                lastEscape=tick+5;
            }
            if(attackNow&&reachable&&StartArmy(target,needStun))return;
            if(!danger&&near&&needStun&&!bone.IsOnCooldown&&prep&&StunWindow){
                // Keep the cursor on the pack while the game processes Bone Armor.
                if(tick>=nextBone)Channel(target);
                return;
            }
            if(pairLive&&!danger&&reachable&&!attackNow){Channel(target);return;}
            bool blueHold=phase!=2&&Ring(here)==3&&D(target)<=ArmorReach&&!danger;
            bool seasonal=!blueHold&&phase>0&&phase!=3&&(phase==2||prep||tick<burstEnd);
            bool stay=seasonal||phase==3;

            bool imminent=needStun&&prep&&canStun&&SetupWindow;
            bool closing=!stay&&imminent&&!danger&&AutoPosition;

            bool pursue=seasonal&&!danger&&(D(center)>(phase==5?19:SeasonalPack?6:11)||(!SeasonalPack&&D(center)<8));
            if(pursue&&(phase!=2||leaders.Count>0||tick>=burstEnd)&&Move(center,phase==5?16:SeasonalPack?5:9,"season"))return;
            // Take a useful ring before optional spacing or sustained channeling.
            if(!danger&&!stay&&HasCircle(target)&&Move(target,28.5,imminent?"setup-ring":"circle"))return;
            if(!danger&&tick<burstEnd&&reachable&&!attackNow){Channel(target);return;}
            
            if(tick<lockUntil&&!CanRush()&&!attackNow)return;
















            if(!closing||near||sticky!=entryId){entryId=0;entryDeadline=0;}
            if(closing&&!near&&tick>=entryRetry){
                if(entryId==0){
                    entryId=sticky;
                    entryDeadline=tick+48;
                }
                if(tick<entryDeadline){
                    if(moveFrom==null&&(tick>=nextMove||CanRush())){

                        if(Move(target,28.5,"entry"))return;
                    }
                    if(waitingRush){Channel(target);return;}
                    if(moveFrom!=null||walkAt!=0)return;
                }
                entryRetry=tick+5;entryId=0;
            }
            if(attackNow&&reachable&&needStun&&!near){
                if(moveFrom==null||waitingRush)Channel(target);
                return;
            }
            if(!danger&&!stay&&D(target)>49&&Move(target,28.5,"approach"))return;













            // No hover, revive, or movement should split a pending pair during the last Cold frames.

            if(!danger&&!stay){
                if(Reposition(target,imminent&&!conduit))return;
            }





            if(tick<burstEnd){Channel(target);return;}
            if(!closing&&!ready&&!stay&&!WalkOwnsAim()&&Revive())return;
            Channel(target);
        }
        int lastPhase,nextSeasonLog;
        bool Pair(){
            if(!Bone(false))return false;
            paired=sticky;stunTick=tick;
            return true;
        }
        IWorldCoordinate lastBurstPoint;
        bool boneHeld; int bonePress;
        uint paired,probeId,learnedId;
        int stunTick,holdUntil,probeTick,dx,dy,wrongSince,probeRound;
        bool retreat,direct;
        Point lastProbe;
        void ResetCombo(){
            rushAim=rushCenter=null;
            if(waitingRush){
            }
            entryRetry=lossRearm=lateStunUntil=0;Array.Clear(blockedExpiry,0,blockedExpiry.Length);groundHeld=false;optionalRetry=spacingRetry=lastSpacingMiss=spacingMisses=0;waitingRush=false;intendedLanding=null;
            rushStart=walkGoal=null;paidLife=0;urgentWalk=false;
            groupFocus=0;protectPoint=false;entryId=0;entryDeadline=lastPhase=nextSeasonLog=0;paired=0;retreat=false;ResetProbe();castPending=false;moveFrom=null;walkAt=0;
            backoff=nextMove=lockUntil=burstEnd=holdUntil=exitCheck=nextIdleLog=0;rushOrigin=null;
        }
        void BeginProbeWindow(){
            probe=0;probeTick=tick-2;nextProbeLimit=tick+9;
        }
        void ResetProbe(){probeId=0;probe=probeRound=wrongSince=0;probeTick=-10;direct=false;}
        bool Debuffed(IMonster m){
            return m.GetAttributeValue(Hud.Sno.Attributes.Power_Buff_11_Visual_Effect_D,453563u,0)==1||
                   m.GetAttributeValue(Hud.Sno.Attributes.Power_Buff_9_Visual_Effect_D,453563u,0)==1;
        }
        // Native selection can lag pointer motion. Keep the last verified offset relative to the feet.
        static readonly double[] Horizontal={0,0,-.55,.55,0,-.85,.85,0,.45,-.45};
        static readonly double[] Vertical={.35,1,1.4,1.4,2,.6,.6,2.6,2,.12};
        bool Acquire(IMonster m,out bool fallback){
            fallback=false;
            Point feet;
            if(!Project(m.FloorCoordinate,out feet)){fallback=true;return false;}
            if(probeId!=m.AcdId){ResetProbe();probeId=m.AcdId;BeginProbeWindow();}
            if(tick<=probeTick)return false;
            if(probe==0&&(nextProbeLimit==0||tick>=nextProbeLimit))BeginProbeWindow();
            if(Hud.Game.SelectedMonster2?.AcdId==probeId){
                Point actual;
                if(GetCursorPos(out actual)&&Math.Abs(actual.X-feet.X)<110&&Math.Abs(actual.Y-feet.Y)<190){
                    dx=actual.X-feet.X;dy=actual.Y-feet.Y;learnedId=probeId;
                    return true;
                }
            }
            if(tick==probeTick+1&&(m.IsSelected||Hud.Game.SelectedMonster1?.AcdId==probeId||Hud.Game.SelectedActor?.AcdId==probeId))return false;
            if(probe>=Horizontal.Length||(tick>=nextProbeLimit&&(probe>=3||tick>=nextProbeLimit+5))){fallback=true;return false;}
            var edge=m.FloorCoordinate.Offset((float)Math.Max(2,m.RadiusScaled),0,0).ToScreenCoordinate(true,true);
            double scale=Math.Max(12,Math.Min(49,Math.Abs(edge.X+Hud.Window.Offset.X-feet.X)*1.4));
            int k=(probe+probeRound*3)%Horizontal.Length;
            bool learned=probe==0&&learnedId==probeId&&probeRound==0;
            lastProbe=feet;
            lastProbe.X+=learned?dx:(int)(scale*Horizontal[k]);
            lastProbe.Y+=learned?dy:-(int)(scale*Vertical[k]);
            probe++;probeTick=tick;
            if(lastProbe.X>Hud.Window.Offset.X+12&&lastProbe.X<Hud.Window.Offset.X+Hud.Window.Size.Width-12&&
               lastProbe.Y>Hud.Window.Offset.Y+32&&lastProbe.Y<Hud.Window.Offset.Y+Hud.Window.Size.Height*.87)
                Aim(lastProbe);
            return false;
        }
        // Force Move and hover probing share the pointer. Yield only the optional targeting
        // pass until the first yard of progress, never a pending burst or emergency.
        bool WalkOwnsAim(){
            if(!space||walkKey<=6||moveFrom==null||walkGoal==null||moveAt==rushIssue||
                waitingRush||castPending||tick<burstEnd||NormalRisk||Unsafe(here))return false;
            int age=tick-moveAt;
            if(age<0||age>=9||unchecked((uint)(Environment.TickCount-lastMoveMs))>=150u)return false;
            double gap=D(walkGoal);
            return gap>3&&moveFrom.XYDistanceTo(walkGoal)-gap<1;
        }
        void Channel(IWorldCoordinate target){
            if(WalkOwnsAim())return;
            Point screen;
            if(D(target)>49||!Project(target,out screen)){
                
                var nearby=mobs.Where(m=>Dist(m)<49&&Project(m.FloorCoordinate,out screen)).OrderBy(m=>m.AcdId==held?0:Elite(m)?1:2).FirstOrDefault();
                if(nearby==null){Stop();Idle("projection-or-range");return;}
                focus=nearby;target=nearby.FloorCoordinate;
            }
            if(siphon==null){Stop();Idle("missing");return;}
            if(rushOrigin!=null){
                if(D(rushOrigin)<2&&tick-rushSent<12&&!castPending&&tick>=burstEnd){Idle("landing");return;}
                rushOrigin=null;ResetProbe();
            }
            if(channel!=0){
                if(held!=focus.AcdId){Stop();ResetProbe();return;}
                bool match=Hud.Game.SelectedMonster2?.AcdId==held;
                bool applied=Debuffed(focus);
                if(match)direct=true;
                if(!Elite(focus)&&stacks>0&&ps>0.9&&(match||applied))return;
                if(match&&Key(command)>2&&Command(focus))return;
                if(!castPending&&tick>=burstEnd&&!auto.RathmaCommandGreen(command)&&Key(command)<=2&&match&&Elite(focus)&&held==sticky&&commanded!=held&&tick>=nextCommand&&Ready(command)&&RestartAllowed()){
                    Stop();ResetProbe();return;
                }
                if((match||direct&&applied&&Hud.Game.SelectedMonster2==null)&&(stacks>0||tick-channelStart<65)){
                    wrongSince=0;return;
                }
                if(wrongSince==0)wrongSince=tick;
                int grace=direct?16:Math.Min(70,20+probeRound*10);
                if(tick-wrongSince<grace||!RestartAllowed())return;
                Stop();BeginProbeWindow();probeTick=tick;probeRound=(probeRound+1)%6;wrongSince=0;direct=false;return;
            }
            bool fallback;
            bool exact=Acquire(focus,out fallback);
            if(!exact&&!fallback){Idle("hover");return;}
            if(!exact){
                var live=mobs.Find(m=>Hud.Game.SelectedMonster2?.AcdId==m.AcdId&&Dist(m)<=49);
                if(live!=null&&!Elite(focus)){focus=live;target=live.FloorCoordinate;exact=true;}
            }
            if(!castPending&&tick>=burstEnd&&exact&&focus.AcdId==sticky&&Command(focus)){BeginProbeWindow();probeTick=tick;return;}
            if(!RestartAllowed()){Idle("restart");return;}
            if(Ready(siphon)&&Cast(siphon,exact?null:target,"Siphon",true,-5)){
                nextProbeLimit=0;
                direct=exact;wrongSince=0;probe=0;
            }
            else Idle("skill-or-input");
        }
        public void AfterCollect(){
            try{
                if(groundHeld&&tap==walkKey&&space&&AssistHeld()&&Hud.Window.IsForeground&&Equipped&&
                    !Hud.Game.Me.IsDead&&!Hud.Game.IsLoading&&!Hud.Game.IsPaused&&!auto.RathmaBlocked()&&
                    Hud.Game.CurrentGameTick-moveAt<3&&unchecked((uint)(Environment.TickCount-groundPress))<50u)return;
                groundHeld=false;
                if(waitingRush&&tap!=0&&tap==Key(rush)&&space&&AssistHeld()&&Hud.Window.IsForeground&&
                Equipped&&!Hud.Game.Me.IsDead&&!Hud.Game.IsLoading&&!Hud.Game.IsPaused&&
                Hud.Game.Me.WorldId==rushWorld&&Hud.Game.CurrentGameTick-rushIssue<3&&
                unchecked((uint)(Environment.TickCount-aimCastMs))<60u&&!auto.RathmaBlocked())return;
            if(boneHeld&&tap!=0&&unchecked((uint)(Environment.TickCount-bonePress))<48u&&
                    Hud.Window.IsForeground&&Equipped&&(!space||AssistHeld())&&!Hud.Game.IsLoading&&!Hud.Game.IsPaused&&
                    !Hud.Game.Me.IsDead&&!auto.RathmaBlocked()&&bone!=null&&!bone.IsOnCooldown)return;
                // Keep the Army input down across short collection frames. Release on cancellation.
                if(castPending&&tap!=0&&unchecked((uint)(Environment.TickCount-armyDownMs))<65u&&
                    Hud.Window.IsForeground&&AssistHeld()&&Equipped&&!Hud.Game.IsLoading&&!Hud.Game.IsPaused&&
                    !Hud.Game.Me.IsDead&&!auto.RathmaBlocked()&&army!=null&&!army.IsOnCooldown)return;
                if(castPending&&tap!=0){
                }
                EndTap();
                Play();
            }catch(Exception){
                ReleaseRathma();
                if(tick>=nextSample){
                    nextSample=tick+30;
                }
            }
        }
        public void PaintWorld(WorldLayer layer){
            if(!space||focus==null||layer!=WorldLayer.Ground)return;
            var p=focus.FloorCoordinate;
            var brush=Jug(focus)||tick<ctrlFlash?orange:green;
            double r=Math.Max(5,focus.RadiusScaled+2);
            for(int i=0;i<24;i++){
                double a=i*Math.PI/12;
                brush.DrawLineWorld(p.Offset((float)(Math.Cos(a)*r),(float)(Math.Sin(a)*r),0),p.Offset((float)(Math.Cos(a+.13)*r),(float)(Math.Sin(a+.13)*r),0));
            }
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
        private IPlugin _provider;
        private Func<string,object[],object> _query;
        private object _epoch;
        private int _discoverAt;
        private static readonly object[] NoArgs = new object[0];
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

    }
}
