using System;
using System.IO;
using Keys = System.Windows.Forms.Keys;
using System.Runtime.InteropServices;
using System.Globalization;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    public class s7o_PandemoniumHelper : BasePlugin, IInGameTopPainter, IAfterCollectHandler
    {
        public float OffsetX = 0, OffsetY = 74, FontSize = 13;
        public bool ShowExpirationBar = true, ShowBar = true;
        public bool AllowReposition = true;
        public Keys MoveKey = Keys.F2; // Hold to move, release to save
        private bool keyHeld, cancelled;
        private int pressedAt;
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        private bool moving;
        private float savedX, savedY=74;
        private static readonly string PositionFile=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            "plugins","s7o","settings","s7o_PandemoniumHelper.ini");

        private bool showHelper=true, showCount=true, showEffect=true;
        private int opacity=100, releasedAt;
        private bool tapped,coeGesture,approach=true;
        private Func<bool> coeOwns;
        private Func<float,float,float,float,float,float> stackY;
        private int lastCount,until,lastTick,connectedAt;
        private uint lastWorld;
        private int lastProgressTick=-1000;
        private int approachPercent=95;
        private readonly System.Collections.Generic.Queue<int> recentKills=new System.Collections.Generic.Queue<int>();
        private System.Collections.Generic.Dictionary<uint,double> previousHp=new System.Collections.Generic.Dictionary<uint,double>();
        private System.Collections.Generic.Dictionary<uint,double> sampledHp=new System.Collections.Generic.Dictionary<uint,double>();
        private int hpTick, predictionTick, bossUntil, previewUntil;
        private void ResetForecast()
        {
            lastProgressTick=-1000; recentKills.Clear(); previousHp.Clear(); sampledHp.Clear();
            hpTick=predictionTick=bossUntil=previewUntil=armedStep=armedUntil=0;
        }
        private int holdUntil,armedStep,armedUntil;
        private bool close;
        private bool bossApproach;
        private int remaining,weak;
        // Return a movement reference only. Trash remains the attack target.
        private uint trashElite;
        private bool themeSeen;
        private IMonster TrashFocus(int tick,System.Collections.Generic.List<IMonster> elites)
        {
            var me=Hud.Game.Me;
            if(!Enabled || !approach || !themeSeen || me==null || me.WorldId!=lastWorld ||
                tick<lastTick || tick-lastTick>3 || lastCount>=500 || elites==null) return null;
            IMonster best=null;
            float bestScore=float.MaxValue;
            foreach(var m in elites)
            {
                if(m==null || m.WorldId!=lastWorld || !m.IsAlive || m.FloorCoordinate==null ||
                    m.Illusion || m.Invulnerable || m.Hidden || m.Untargetable ||
                    (m.Rarity!=ActorRarity.Champion && m.Rarity!=ActorRarity.Rare && m.Rarity!=ActorRarity.Unique)) continue;
                float distance=me.FloorCoordinate.XYDistanceTo(m.FloorCoordinate);
                if(distance>120) continue;
                // Keep the same elite through minor motion, but prefer one already in reach.
                float score=distance+(distance>50?15:0)-(m.AcdId==trashElite?10:0);
                if(score<bestScore) { best=m; bestScore=score; }
            }
            trashElite=best==null?0:best.AcdId;
            return best;
        }

        private int RequestPhase(int tick,bool boss)
        {
            if(!Enabled || !approach || tick<lastTick || tick-lastTick>3 ||
                Hud.Game.Me==null || Hud.Game.Me.WorldId!=lastWorld || (boss && !bossApproach)) return 0;
            // Negative phase protects the route without authorizing an approach.
            if(!close) return !boss && tick<previewUntil ? -1 : 0;
            // Active chest/meteor pursuit can transfer to a newly attackable Guardian.
            // Keep the original deadline even if assist was released at the milestone.
            if(tick<until) return 2;
            if(boss && tick<holdUntil && tick>=bossUntil) return 0;
            if(tick<holdUntil) return 3;
            if(!boss) return armedStep==15 ? 5 : armedStep==50 ? 4 : 1;
            if(remaining<1 || remaining>2 || weak<remaining) return 0;
            bossUntil=tick+60;
            return armedStep==15 ? 5 : 1;
        }
        // Optional module contract: 0 reads, 1 cycles/toggles, -1 cycles back.
        // MoveKey accepts 1000 + a WinForms virtual key (1000 clears it).
        public Func<string,int,string> SeasonalMenuOptions { get { return MenuOption; } }
        private bool waitMoveRelease, menuKeyCapture;
        private string MenuOption(string id,int action)
        {
            if(id=="resetvoice" && action==1)
            {
                Array.Copy(VoiceDefaults,voiceStacks,voiceStacks.Length);
                SavePosition();
                return "OK";
            }
            if(id!=null && id.Length==6 && id.StartsWith("voice",StringComparison.Ordinal))
            {
                int index=id[5]-'0';
                if(index<0 || index>=voiceStacks.Length) return null;
                int next=AdjustVoice(index,voiceStacks[index],action);
                if(next!=voiceStacks[index]) { voiceStacks[index]=next; SavePosition(); }
                return next==0?"OFF":next.ToString(Inv)+"/"+Steps[index].ToString(Inv);
            }
            bool changed=false;
            switch(id)
            {
                case "voice": if(action!=0) {effectVoice=!effectVoice;changed=true;} break;
                case "overlay": if(action!=0) {showHelper=!showHelper; ResetMove(); changed=true;} break;
                case "percent": if(action!=0){approachPercent=approachPercent>=100?95:approachPercent+1;changed=true;} break;
                case "boss": if(action!=0){bossApproach=!bossApproach;changed=true;} break;
                case "approach": if(action!=0) {approach=!approach; close=false; changed=true;} break;
                case "count": if(action!=0) {showCount=!showCount; changed=true;} break;
                case "effect": if(action!=0) {showEffect=!showEffect; changed=true;} break;
                case "progress": if(action!=0) {ShowBar=!ShowBar; changed=true;} break;
                case "expiration": if(action!=0) {ShowExpirationBar=!ShowExpirationBar; changed=true;} break;
                case "reposition": if(action!=0) {AllowReposition=!AllowReposition; ResetMove(); changed=true;} break;
                case "size":
                    if(action!=0) { FontSize=FontSize<=10?13:FontSize<=13?17:10; changed=true; } break;
                case "geyserfill":
                    if(action!=0){
                        int next=StepFill(geyserFillOpacity,action);
                        changed=next!=geyserFillOpacity;
                        geyserFillOpacity=next;
                    }
                    break;
                case "opacity":
                    if(action>0) {int next=Math.Min(100,opacity+10); changed=next!=opacity; opacity=next;}
                    else if(action<0) {int next=Math.Max(0,opacity-10); changed=next!=opacity; opacity=next;} break;
                case "language":
                    if(action!=0) {forcedLanguage=forcedLanguage>=Languages.Length-1?-1:forcedLanguage+1; SyncLanguage(true); changed=true;} break;
                case "movekey":
                    if(action>=1000 && action<1255)
                    {
                        int vk=action-1000;
                        if((vk==0 || vk>=8) && Enum.IsDefined(typeof(Keys),(Keys)vk))
                        {MoveKey=(Keys)vk; ResetMove(); changed=true;}
                        else return null;
                    }
                    else if(action!=0) return null;
                    break;
                case "capture":
                    menuKeyCapture=action!=0; ResetMove(); return "";
                default: return null;
            }
            if(changed) SavePosition();
            switch(id)
            {
                
                case "voice": return effectVoice?"ON":"OFF";
                case "overlay": return showHelper?"ON":"OFF";
                case "percent": return approachPercent.ToString(Inv)+"%";
                case "boss": return bossApproach?"ON":"OFF";
                case "approach": return approach?"ON":"OFF";
                case "count": return showCount?"ON":"OFF";
                case "effect": return showEffect?"ON":"OFF";
                case "progress": return ShowBar?"ON":"OFF";
                case "expiration": return ShowExpirationBar?"ON":"OFF";
                case "reposition": return AllowReposition?"ON":"OFF";
                case "size": return SizeName();
                case "geyserfill": return geyserFillOpacity.ToString(Inv)+"%";
                case "opacity": return opacity.ToString(Inv)+"%";
                case "language": return forcedLanguage<0?"Auto":Languages[forcedLanguage];
                case "movekey": return MoveKey==Keys.None?"None":MoveKey.ToString();
                default: return null;
            }
        }
        private string SizeName() { return FontSize<=10?"Small":FontSize>=17?"Big":"Normal"; }
        private void ResetMove()
        {
            moving=keyHeld=tapped=coeGesture=false;
            cancelled=false; waitMoveRelease=true;
        }
        private void Connect()
        {
            foreach(var plugin in Hud.AllPlugins)
            {
                if(plugin==null) continue;
                var type=plugin.GetType();
                if(type.Name=="s7o_Pestilence_RGK" || type.Name=="s7o_Rathma")
                {
                    var focus=type.GetField("SeasonalTrashFocus");
                    if(focus!=null && focus.FieldType==typeof(Func<int,System.Collections.Generic.List<IMonster>,IMonster>))
                        focus.SetValue(plugin,new Func<int,System.Collections.Generic.List<IMonster>,IMonster>(TrashFocus));
                    var wave=type.GetField("SeasonalGeyser");
                    if(wave!=null && wave.FieldType==typeof(Func<IActor,bool>))
                        wave.SetValue(plugin,new Func<IActor,bool>(IsSeasonalGeyser));
                    var field=type.GetField("SeasonalPhase");
                    if(field!=null && field.FieldType==typeof(Func<int,bool,int>)) field.SetValue(plugin,new Func<int,bool,int>(RequestPhase));
                }
                if(type.Name=="s7o_PartyInspector")
                {
                    coeOwns=Delegate.CreateDelegate(typeof(Func<bool>),plugin,"CoeOwnsPointer",false,false) as Func<bool>;
                    stackY=Delegate.CreateDelegate(typeof(Func<float,float,float,float,float,float>),plugin,"StackBelowCoe",false,false)
                        as Func<float,float,float,float,float,float>;
                }
            }
        }
        private bool effectVoice=true;
        private static readonly int[] VoiceMin={5,20,35,75,130,175,275,370};
        private static readonly string[] VoiceKeys={"TTSChickens","TTSFrostNova","TTSCorpseRain","TTSTwisters",
            "TTSGeysers","TTSChests","TTSFireRing","TTSMeteors"};
        private static readonly int[] VoiceDefaults={10,25,40,80,135,185,285,385};
        private readonly int[] voiceStacks=(int[])VoiceDefaults.Clone();
        private int voiceCount=-1,voiceTick;
        private static int AdjustVoice(int index,int current,int action)
        {
            if(action==0) return current;
            if(current==0) return action<0?Steps[index]:0;
            if(action<0) return Math.Max(VoiceMin[index],current-5);
            return current>=Steps[index]?0:current+5;
        }
        private int UpcomingVoice(int previous,int count)
        {
            if(previous<0 || count<=previous) return -1;
            for(int i=0;i<voiceStacks.Length;i++)
            {
                int alert=voiceStacks[i];
                if(alert>0 && previous<alert && count>=alert &&
                    (count<=Steps[i] || alert==Steps[i])) return i;
            }
            return -1;
        }
        private void AnnounceEffect(int tick,int count)
        {
            int previous=voiceCount;
            voiceCount=count;
            bool fresh=previous>=0 && tick>=voiceTick && tick-voiceTick<=90;
            voiceTick=tick;
            if(!fresh || !effectVoice || Hud.Game.IsInTown || Hud.Game.Me.IsDead) return;
            int index=UpcomingVoice(previous,count);
            if(index<0) return;
            try
            {
                if(!Hud.Sound.IsSpeakEnabled) return;
                SyncLanguage();
                Hud.Sound.Speak(Effects[language][index]);
                
            }
            catch {  }
        }
        public void AfterCollect()
        {
            var g=Hud.Game;
            if(!g.IsInGame || g.IsLoading || g.Me==null || !g.Me.HasValidActor) {close=false;lastCount=until=holdUntil=0;ResetForecast();return;}
            int t=g.CurrentGameTick;
            if(connectedAt==0 || t<connectedAt) { Connect();connectedAt=Math.Max(1,t); }
            var buff=g.Me.Powers.GetBuff(Power);
            int n=buff!=null && buff.Active && buff.IconCounts!=null && buff.IconCounts.Length>1?buff.IconCounts[1]:0;
            WatchSeason(t,n);
            AnnounceEffect(t,n);
            
            if(!approach || g.IsInTown || g.Me.IsDead || g.Me.HeroClassDefinition.HeroClass!=HeroClass.Necromancer)
            {close=false;lastCount=until=holdUntil=0;ResetForecast();return;}
            bool reset=lastWorld!=g.Me.WorldId || t<lastTick || t-lastTick>60;
            if(reset || n<=0 || lastCount==0 || n<lastCount)
            { if(reset) until=holdUntil=0;
                if(reset || n<lastCount || lastCount==0 && n>0) ResetForecast();
                lastCount=n;lastWorld=g.Me.WorldId; }
            lastTick=t;
            if(n<=0) {close=t<until || t<holdUntil;return;}
            // Keep the position through the first frames after a static effect is awarded.
            foreach(int step in Steps)
            {
                if(step>n) break;
                if(lastCount>=step || step==30 || step>=500) continue;
                previewUntil=0;
                int armedStepBefore=armedStep;
                armedStep=armedUntil=0;
                if(step==200) until=t+FollowTicks(chestTicks);
                else if(step==400) until=t+FollowTicks(meteorTicks);
                else if(armedStepBefore==step && close && approachPercent<100) holdUntil=t+24;
                if(t<bossUntil) bossUntil=Math.Max(until,holdUntil);
            }
            while(recentKills.Count>0 && t-recentKills.Peek()>48) recentKills.Dequeue();
            for(int k=lastCount;k<n && k<lastCount+24;k++) recentKills.Enqueue(t);
            bool advanced=n>lastCount;
            if(advanced) lastProgressTick=t;
            lastCount=n;
            close=t<until || t<holdUntil;
            if(close) return;
            foreach(int step in Steps)
            {
                if(step<=n) continue;
                if(step==30 || step>=500) break;
                remaining=step-n;
                int lead=approachPercent>=100 ? 0 : step==15 ? (approachPercent==99 ? 1 : 2) :
                    Math.Max(1,step*(100-approachPercent)/100);
                // At 48/50 there were only 9-16 ticks left for a 30+ tick move.
                // Reserve travel time only for Corpse Rain. 100% still disables pre-positioning.
                if(step==50 && lead>0) lead=102-approachPercent;
                if(lead<=0 || remaining>lead+4) break;
                bool sample=t-hpTick>=5 || hpTick==0;
                if(sample) sampledHp.Clear();
                bool lotd=g.Me.Powers.BuffIsActive(465839u);
                weak=0;
                int likely=0, falling=0, projected=0;
                foreach(var m in g.AliveMonsters)
                {
                    if(m==null || m.WorldId!=lastWorld || !m.IsAlive || !m.Attackable || m.Invulnerable || m.Untargetable ||
                        m.Hidden || m.Illusion || m.Rarity==ActorRarity.Boss || m.Rarity==ActorRarity.Champion || m.Rarity==ActorRarity.Rare ||
                        m.FloorCoordinate==null || m.FloorCoordinate.XYDistanceTo(g.Me.FloorCoordinate)>55 ||
                        m.MaxHealth<=0 || m.CurHealth<=0) continue;
                    double fraction=m.CurHealth/(double)m.MaxHealth;
                    double before;
                    if(sample) sampledHp[m.AcdId]=fraction;
                    bool dropping=t-hpTick<=18 && previousHp.TryGetValue(m.AcdId,out before) && before-fraction>=0.02;
                    if(dropping && fraction<=0.55) falling++;
                    if(fraction<=0.35 || (dropping && fraction<=0.55)) projected++;
                    if(fraction<=0.15) weak++;
                    if(fraction<=0.35) likely++;
                }
                if(sample)
                {
                    var temp=previousHp;previousHp=sampledHp;sampledHp=temp;hpTick=t;
                }
                if(remaining>lead)
                {
                    if((step==50 && remaining<=lead+3) ||
                        (remaining<=lead+2 && (recentKills.Count>=2 || falling>0 || likely>=remaining)))
                        previewUntil=t+36;
                    break;
                }
                bool fast=recentKills.Count>=Math.Max(2,remaining-1);
                // Reserve travel time for a fast burst even if the next victims are still above Frailty.
                bool accelerating=advanced && recentKills.Count>=3 && remaining<=Math.Min(7,recentKills.Count*2);
                bool rainSoon=step==50 && (remaining<=4 || (remaining<=7 &&
                    (recentKills.Count>=2 || falling>0 || likely>=3)));
                // Reserve the last hop during a live burst, including the first kill after a lull.
                bool geyserSoon=step==150 && remaining<=7 &&
                    ((recentKills.Count>=2 && (likely>0 || falling>0)) ||
                     (lotd && recentKills.Count>0 && likely>=Math.Max(2,remaining-2)));
                bool forecast=geyserSoon || rainSoon || accelerating || likely>=remaining || (likely>0 && (fast || remaining<=2 && (advanced || lotd))) ||
                    (falling>0 && (remaining<=2 || fast || lotd && projected>=remaining)) ||
                    (advanced && recentKills.Count>=remaining && recentKills.Count>=2);
                // Weak but stationary health bars do not predict a trigger during downtime.
                // Already triggered chest/meteor pursuit returns before this pre-positioning gate.
                // Keep a final weak victim through a short lull; never re-arm indefinitely on static HP.
                bool finish=remaining==1 && likely>0 && (lotd || falling>0 || t-lastProgressTick<=90);
                if(!lotd && !finish && t-lastProgressTick>30 && falling==0)
                {
                    forecast=false;
                    armedStep=armedUntil=0;
                }
                if(!forecast && (step==50 || (remaining<=7 &&
                    (recentKills.Count>0 || falling>0 || (lotd && likely>0 && t-lastProgressTick<=30))))) previewUntil=t+36;
                if(forecast) {previewUntil=0;armedStep=step;armedUntil=t+54;}
                else if(advanced && armedStep==step && t<armedUntil) armedUntil=t+54;
                close=armedStep==step && t<armedUntil;
                break;
            }
        }
        private static int FollowTicks(int ticks){return ticks>0?ticks+12:0;}
        private int chestTicks=300,meteorTicks=300;
        private static readonly CultureInfo Inv=CultureInfo.InvariantCulture;

        private static bool Coordinate(string text,out float value)
        {
            return float.TryParse(text,NumberStyles.Float,Inv,out value) && Math.Abs(value)<10000;
        }

        private void ReadPosition()
        {
            try
            {
                bool exists=File.Exists(PositionFile);
                var lines=exists?File.ReadAllLines(PositionFile):new string[0];
                float x,y;
                if(lines.Length==2 && Coordinate(lines[0],out x) && Coordinate(lines[1],out y))
                { savedX=x; savedY=y; SavePosition(true); return; }
                if(lines.Length==0) { SavePosition(true); return; }
                bool hasLanguage=false;
                foreach(var line in lines)
                {
                    int split=line.IndexOf('=');
                    if(split<=0) continue;
                    string name=line.Substring(0,split).Trim().ToUpperInvariant();
                    string value=line.Substring(split+1).Trim();
                    bool flag;
                    if(bool.TryParse(value,out flag))
                    {
                        switch(name)
                        {
                            case "EFFECTTTS": effectVoice=flag; break;
                            case "ENABLED": showHelper=flag; break;
                            case "BOSSAPPROACH": bossApproach=flag; break;
                            case "SEASONALAPPROACH": approach=flag; break;
                            case "SHOWCOUNT": showCount=flag; break;
                            case "SHOWEFFECT": showEffect=flag; break;
                            case "SHOWBAR": ShowBar=flag; break;
                            case "SHOWEXPIRATIONBAR": ShowExpirationBar=flag; break;
                            case "ALLOWREPOSITION": AllowReposition=flag; break;
                        }
                    }
                    uint id; int ms;
                    if(name=="GEYSERSNO" && uint.TryParse(value,out id)) geyserId=id;
                    if(name=="GEYSERMS" && int.TryParse(value,out ms) && ms>=500 && ms<=15000)
                        geyserMs=ms==5000?3000:ms; // REV03 wrote a provisional five-second default.
                    int percent;
                    for(int slot=0;slot<VoiceKeys.Length;slot++)
                    {
                        if(!string.Equals(name,VoiceKeys[slot],StringComparison.OrdinalIgnoreCase)) continue;
                        int stack;
                        if(string.Equals(value,"OFF",StringComparison.OrdinalIgnoreCase)) voiceStacks[slot]=0;
                        else if(int.TryParse(value,out stack) && stack>=VoiceMin[slot] && stack<=Steps[slot] && stack%5==0)
                            voiceStacks[slot]=stack;
                        break;
                    }
                    if(name=="APPROACHPERCENT" && int.TryParse(value,out percent)) approachPercent=Math.Max(95,Math.Min(100,percent));
                    Keys key;
                    if(name=="LANGUAGE") { hasLanguage=true; forcedLanguage=LanguageIndex(value); }
                    if(name=="SIZE")
                        FontSize=value.Equals("Small",StringComparison.OrdinalIgnoreCase)?10:
                            value.Equals("Big",StringComparison.OrdinalIgnoreCase)?17:13;
                    if(name=="GEYSERFILLOPACITY" && int.TryParse(value.TrimEnd('%'),out percent))
                    geyserFillOpacity=Math.Max(0,Math.Min(100,percent));
                if(name=="OPACITY" && int.TryParse(value.TrimEnd('%'),out percent))
                        opacity=Math.Max(0,Math.Min(100,percent));
                    if(name=="MOVEKEY" && value.IndexOf(',')<0 && Enum.TryParse(value,true,out key)
                        && Enum.IsDefined(typeof(Keys),key) && (key==Keys.None || ((int)key>=8 && (int)key<255)))
                        MoveKey=key;
                    int duration;
                    if(int.TryParse(value,out duration) && duration>=0 && duration<=15)
                    {
                        if(name=="CHESTSECONDS") chestTicks=duration*60;
                        if(name=="METEORSECONDS") meteorTicks=duration*60;
                    }
                    if(name=="OFFSETX" && Coordinate(value,out x)) savedX=x;
                    if(name=="OFFSETY" && Coordinate(value,out y)) savedY=y;
                }
                bool upgrade=!Array.Exists(lines,l=>l.TrimStart().StartsWith("FollowDefaultsVersion=",StringComparison.OrdinalIgnoreCase));
                if(upgrade && chestTicks==180) chestTicks=300;
                bool newTiming=!Array.Exists(lines,l=>l.TrimStart().StartsWith("TimingDefaultsVersion=",StringComparison.OrdinalIgnoreCase));
                bool timing8=!Array.Exists(lines,l=>l.Trim().Equals("TimingDefaultsVersion=2",StringComparison.OrdinalIgnoreCase));
                if(timing8 && (approachPercent==97 || newTiming && approachPercent==98)) approachPercent=95;
                if(!Array.Exists(lines,l=>l.TrimStart().StartsWith("GeyserFillOpacity=",StringComparison.OrdinalIgnoreCase)) || timing8 || upgrade || !hasLanguage || Array.Exists(VoiceKeys,keyName=>!Array.Exists(lines,l=>l.TrimStart().StartsWith(keyName+"=",StringComparison.OrdinalIgnoreCase))) || Array.Exists(lines,l=>l.TrimStart().StartsWith("EffectTTSPercent=",StringComparison.OrdinalIgnoreCase)) || !Array.Exists(lines,l=>l.TrimStart().StartsWith("ApproachPercent=",StringComparison.OrdinalIgnoreCase))) SavePosition();
            }
            catch(Exception ex) { Hud.TextLog.Log("s7o_PandemoniumHelper","Settings read failed "+ex.Message); }
        }

        private void SavePosition(bool initialize=false)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PositionFile));
                var lines=new System.Collections.Generic.List<string>();
                if(initialize || !File.Exists(PositionFile))
                    lines.AddRange(new[]{
                        "[PandemoniumHelper]","Enabled=True","ShowCount=True","ShowEffect=True",
                        "ShowBar=True","ShowExpirationBar=True","; Small, Normal or Big","Size=Normal",
                        "; 0 to 100 percent. 100 is fully visible.","Opacity=100",
                        "AllowReposition=True","; Hold to move, double tap to reset. F2, F6, F10 or None",
                        "MoveKey=F2"});
                else lines.AddRange(File.ReadAllLines(PositionFile));
                SetSetting(lines,"Enabled",showHelper.ToString());
                SetSetting(lines,"EffectTTS",effectVoice.ToString());
                lines.RemoveAll(l=>l.TrimStart().StartsWith("EffectTTSPercent=",StringComparison.OrdinalIgnoreCase));
                for(int slot=0;slot<VoiceKeys.Length;slot++)
                    SetSetting(lines,VoiceKeys[slot],voiceStacks[slot]==0?"OFF":voiceStacks[slot].ToString(Inv));
                SetSetting(lines,"TimingDefaultsVersion","2");
                SetSetting(lines,"ApproachPercent",approachPercent.ToString(Inv));
                SetSetting(lines,"BossApproach",bossApproach.ToString());
                SetSetting(lines,"GeyserSno",geyserId.ToString());
                SetSetting(lines,"GeyserFillOpacity",geyserFillOpacity.ToString(Inv));
            SetSetting(lines,"GeyserMs",geyserMs.ToString());
                SetSetting(lines,"SeasonalApproach",approach.ToString());
                SetSetting(lines,"FollowDefaultsVersion","2");
                SetSetting(lines,"ChestSeconds",(chestTicks/60).ToString(Inv));
                SetSetting(lines,"MeteorSeconds",(meteorTicks/60).ToString(Inv));
                SetSetting(lines,"ShowCount",showCount.ToString());
                SetSetting(lines,"ShowEffect",showEffect.ToString());
                SetSetting(lines,"ShowBar",ShowBar.ToString());
                SetSetting(lines,"ShowExpirationBar",ShowExpirationBar.ToString());
                SetSetting(lines,"Size",SizeName());
                SetSetting(lines,"Opacity",opacity.ToString(Inv));
                SetSetting(lines,"AllowReposition",AllowReposition.ToString());
                SetSetting(lines,"MoveKey",MoveKey.ToString());
                if(!lines.Exists(l=>l.Contains("=") && l.Split('=')[0].Trim().Equals("Language",StringComparison.OrdinalIgnoreCase)))
                    lines.Add("; Auto follows HUD Menu. Override with "+Codes);
                SetSetting(lines,"Language",forcedLanguage<0?"Auto":Languages[forcedLanguage]);
                SetSetting(lines,"OffsetX",savedX.ToString("R",Inv));
                SetSetting(lines,"OffsetY",savedY.ToString("R",Inv));
                string temp=PositionFile+".tmp";
                File.WriteAllLines(temp,lines);
                if(File.Exists(PositionFile)) File.Replace(temp,PositionFile,null);
                else File.Move(temp,PositionFile);
            }
            catch(Exception ex) { Hud.TextLog.Log("s7o_PandemoniumHelper","Position save failed "+ex.Message); }
        }

        private static void SetSetting(System.Collections.Generic.List<string> lines,string name,string value)
        {
            int first=-1;
            for(int i=0;i<lines.Count;i++)
            {
                int split=lines[i].IndexOf('=');
                if(split<=0 || !lines[i].Substring(0,split).Trim().Equals(name,StringComparison.OrdinalIgnoreCase)) continue;
                if(first<0) {first=i;lines[i]=name+"="+value;}
                else {lines.RemoveAt(i);i--;}
            }
            if(first<0) lines.Add(name+"="+value);
        }

        private bool HandleKey(bool held,bool valid,int now)
        {
            if(!valid) { moving=tapped=false; cancelled=held; }
            if(held && !keyHeld) pressedAt=now;
            bool released=keyHeld && !held;
            keyHeld=held;
            if(tapped && unchecked((uint)(now-releasedAt))>400) tapped=false;
            if(held && !cancelled && unchecked((uint)(now-pressedAt))>=250)
            { tapped=false; moving=true; return true; }
            if(released && valid && !cancelled)
            {
                if(moving) { savedX=OffsetX; savedY=OffsetY; SavePosition(); }
                else if(unchecked((uint)(now-pressedAt))<250)
                {
                    if(tapped) { savedX=0; savedY=74; tapped=false; SavePosition(); }
                    else { tapped=true; releasedAt=now; }
                }
            }
            if(!held) moving=cancelled=false;
            return false;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point { public int X,Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left,Top,Right,Bottom; }
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window,out Rect rect);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window,ref Point point);

        private static bool LiveCursor(int width,int height,ref int x,ref int y)
        {
            var handle=GetForegroundWindow();
            Rect bounds;
            Point cursor;
            if(handle==IntPtr.Zero || !GetClientRect(handle,out bounds) ||
                bounds.Right!=width || bounds.Bottom!=height ||
                !GetCursorPos(out cursor) || !ScreenToClient(handle,ref cursor)) return false;
            x=cursor.X; y=cursor.Y;
            return true;
        }

        private bool Position(out float x,out float y)
        {
            var win=Hud.Window;
            var size=win.Size;
            float w=size.Width,h=size.Height,scale=Math.Max(1f,h)/1080f;
            bool rawHeld=MoveKey!=Keys.None && GetAsyncKeyState((int)MoveKey)<0;
            if(waitMoveRelease && !rawHeld && !menuKeyCapture) waitMoveRelease=false;
            bool held=AllowReposition && !menuKeyCapture && !waitMoveRelease && rawHeld;
            int cx=0,cy=0;
            bool valid=win.IsForeground;
            int now=Environment.TickCount;
            // Sample once per paint, including the key-up frame. No interpolation lag.
            if(valid && (held || keyHeld))
            {
                cx=win.CursorX; cy=win.CursorY;
                LiveCursor(size.Width,size.Height,ref cx,ref cy);
                valid=cx>=0 && cy>=0 && cx<w && cy<h;
                
            }
            float pad=Math.Min(w/2,FontSize*7);
            if(!held) coeGesture=false;
            else if(!keyHeld && !coeGesture && valid && MoveKey==Keys.F2 && coeOwns!=null) coeGesture=coeOwns();
            if(coeGesture) held=false;
            if(valid && (held || moving))
            {
                OffsetX=(Math.Max(pad,Math.Min(w-pad,cx))-w/2)/scale;
                float top=Math.Max(0,Math.Min(h-FontSize*4,cy));
                if(stackY!=null) top=stackY(w/2+OffsetX*scale,top,pad,FontSize*4,h);
                OffsetY=(top-h/2)/scale;
            }
            bool drag=HandleKey(held,valid,now);
            x=(float)Math.Round(Math.Max(pad,Math.Min(w-pad,w/2+(drag?OffsetX:savedX)*scale)));
            y=(float)Math.Round(Math.Max(0,Math.Min(h-FontSize*4,h/2+(drag?OffsetY:savedY)*scale)));
            
            if(!drag && stackY!=null) y=stackY(x,y,pad,FontSize*4,h);
            return drag;
        }

        private int displayedCount=-1;
        private string countText;
        
        private const uint Power = 483967;
        private static readonly int[] Steps = {15,30,50,100,150,200,300,400,500,1000};
        private const string Codes="enUS deDE esES esMX frFR itIT koKR plPL ptBR ptPT ruRU zhTW zhCN";
        private static readonly string[] Languages=Codes.Split(' ');
        // Steps in order, followed by the completed milestone.
        private static readonly string[][] Effects={
            "Chickens|Frost Nova|Corpse Rain|Twisters|Geysers|Chests|Fire Ring|Meteors|Angels|Diablo|! DIABLO !".Split('|'),
            "Hühner|Frostnova|Leichenregen|Wirbelstürme|Geysire|Truhen|Feuerring|Meteore|Engel|Diablo|! DIABLO !".Split('|'),
            "Pollos|Nova de escarcha|Lluvia de cadáveres|Torbellinos|Géiseres|Cofres|Anillo de fuego|Meteoritos|Ángeles|Diablo|¡DIABLO!".Split('|'),
            "Gallinas|Nova de escarcha|Lluvia de cadáveres|Torbellinos|Géiseres|Cofres|Anillo de fuego|Meteoritos|Ángeles|Diablo|¡DIABLO!".Split('|'),
            "Poulets|Nova de givre|Pluie de cadavres|Tornades|Geysers|Coffres|Anneau de feu|Météores|Anges|Diablo|! DIABLO !".Split('|'),
            "Polli|Nova gelida|Pioggia di cadaveri|Tornado|Geyser|Forzieri|Anello di fuoco|Meteore|Angeli|Diablo|DIABLO!".Split('|'),
            "닭|서릿발|시체 비|돌개바람|간헐천|궤짝|불의 고리|운석|천사|디아블로|! 디아블로 !".Split('|'),
            "Kurczaki|Nova mrozu|Deszcz zwłok|Tornada|Gejzery|Skrzynie|Krąg ognia|Meteory|Anioły|Diablo|DIABLO!".Split('|'),
            "Galinhas|Nova Gélida|Chuva de cadáveres|Tornados|Gêiseres|Baús|Anel de fogo|Meteoros|Anjos|Diablo|DIABLO!".Split('|'),
            "Galinhas|Nova de gelo|Chuva de cadáveres|Tornados|Géiseres|Baús|Anel de fogo|Meteoros|Anjos|Diablo|DIABLO!".Split('|'),
            "Куры|Кольцо льда|Дождь из трупов|Смерчи|Гейзеры|Сундуки|Кольцо огня|Метеоры|Ангелы|Диабло|! ДИАБЛО !".Split('|'),
            "雞群|冰霜新星|屍雨|旋風|間歇泉|寶箱|火環|隕石|天使|迪亞布羅|！迪亞布羅！".Split('|'),
            "鸡群|冰霜新星|尸雨|旋风|间歇泉|宝箱|火环|陨石|天使|迪亚波罗|！迪亚波罗！".Split('|')
        };
        private static readonly string HudLanguageFile=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"data","selected_language.txt");
        private int language, forcedLanguage=-1, lastCheck;
        private DateTime lastWrite;
        private static int LanguageIndex(string code)
        {
            for(int i=0;i<Languages.Length;i++)
                if(string.Equals(code,Languages[i],StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
        private void SyncLanguage(bool initial=false)
        {
            if(forcedLanguage>=0) { language=forcedLanguage; return; }
            int now=Environment.TickCount;
            if(!initial && unchecked((uint)(now-lastCheck))<2000u) return;
            lastCheck=now;
            try
            {
                var stamp=File.GetLastWriteTimeUtc(HudLanguageFile);
                if(!initial && stamp==lastWrite) return;
                int index=0;
                if(File.Exists(HudLanguageFile))
                {
                    index=-1;
                    foreach(string line in File.ReadAllLines(HudLanguageFile))
                        if((index=LanguageIndex(line.Trim()))>=0) break;
                    if(index<0) return; // Retry if the menu is still writing.
                }
                lastWrite=stamp;
                language=index;
            }
            catch(IOException) { }
            catch(UnauthorizedAccessException) { }
        }
        private IFont[] colors;
        private readonly IBrush[] fills = new IBrush[61];
        private readonly IFont[][] sizeColors=new IFont[3][];
        private readonly IFont[] sizeLabels=new IFont[3];
        private float renderedSize;
        private int renderedOpacity=-1;
        private IFont label;
        private IBrush back, purple;

        public s7o_PandemoniumHelper() { Enabled=true; }
        public override void Load(IController hud)
        {
            base.Load(hud);
            ReadPosition();
            SyncLanguage(true);
            RefreshRenderSettings();
        }

        private void RefreshRenderSettings()
        {
            int size=FontSize<=10?0:FontSize>=17?2:1;
            if(fills[0]==null)
            {
                for(int i=0;i<=60;i++)
                {
                    int red=i<=40?255:255-(i-40)*10;
                    int green=Math.Min(245,45+i*5);
                    fills[i]=Hud.Render.CreateBrush(255,red,green,55,0);
                }
                purple=Hud.Render.CreateBrush(255,185,88,255,0);
                back=Hud.Render.CreateBrush(210,0,0,0,0);
            }
            if(sizeColors[size]==null)
            {
                var palette=new IFont[61];
                for(int i=0;i<=60;i++)
                {
                    int red=i<=40?255:255-(i-40)*10;
                    int green=Math.Min(245,45+i*5);
                    palette[i]=Hud.Render.CreateFont("tahoma",FontSize,255,red,green,55,true,false,255,0,0,0,true);
                }
                sizeLabels[size]=Hud.Render.CreateFont("tahoma",FontSize*0.68f,255,255,255,255,true,false,255,0,0,0,true);
                sizeColors[size]=palette;
            }
            colors=sizeColors[size]; label=sizeLabels[size];
            if(renderedOpacity!=opacity || renderedSize!=FontSize)
            {
                float alpha=opacity/100f;
                for(int i=0;i<=60;i++)
                {
                    colors[i].Opacity=alpha;
                    // Set the shadow alpha as well: not every renderer ties it to font opacity.
                    colors[i].SetShadowBrush((255*opacity+50)/100,0,0,0,true);
                    fills[i].Opacity=alpha;
                }
                label.Opacity=alpha;
                label.SetShadowBrush((255*opacity+50)/100,0,0,0,true);
                purple.Opacity=alpha; back.Opacity=alpha;
                renderedOpacity=opacity; renderedSize=FontSize;
            }
        }

        private void DrawBars(float x,float y,int color,float progress,double seconds)
        {
            float w=FontSize*8, left=x-w/2;
            y=(float)Math.Round(y)+2;
            if(ShowBar)
            {
                back.DrawRectangle(left-1,y,w+2,5);
                if(progress>0) fills[color].DrawRectangle(left,y+1,w*progress,3);
                y+=6;
            }
            if(!ShowExpirationBar || !(seconds>=0 && seconds<60)) return;
            back.DrawRectangle(left-1,y,w+2,4);
            float remaining=(float)Math.Min(1.0,seconds/5.0);
            if(remaining>0) purple.DrawRectangle(left,y+1,w*remaining,2);
        }

        private static float Center(IFont font,string text,float x,float y)
        {
            // The HUD owns cached layouts. Only fixed labels and bounded counts are used.
            var layout=font.GetTextLayout(text);
            var metrics=layout.Metrics;
            font.DrawText(layout,x-metrics.Width*0.5f,y);
            return y+metrics.Height;
        }

        private int seasonalStart=-10000, seasonalCount,seasonalTick;
        private uint seasonalWorld;
        private void WatchSeason(int tick,int count)
        {
            uint world=Hud.Game.Me.WorldId;
            if(world!=seasonalWorld || tick<seasonalTick || tick-seasonalTick>90 || Hud.Game.IsInTown)
            { seasonalStart=-10000;seasonalCount=0;seasonalWorld=world;themeSeen=false;trashElite=0; }
            if(count>0) themeSeen=true;
            if(count>=150 && seasonalCount<150 && (seasonalCount>0 || count==150)) seasonalStart=tick;
            seasonalCount=count;seasonalTick=tick;
        }
        private uint geyserId;
        private int geyserMs=3000;
        private int geyserFillOpacity=10;
        private static int StepFill(int value,int action)
        {
            if(action>0)return value<5?value+1:Math.Min(100,(value/5+1)*5);
            return value<=5?Math.Max(0,value-1):((value-1)/5)*5;
        }
        private struct GeyserMark { public int Color,Digit; public float X,Y; }
        private readonly System.Collections.Generic.List<GeyserMark> marks=new System.Collections.Generic.List<GeyserMark>(24);
        private readonly System.Collections.Generic.List<SharpDX.Vector2> edges=new System.Collections.Generic.List<SharpDX.Vector2>(960);
        private readonly IBrush[] geyserFill=new IBrush[31];
        private readonly IBrush[] rings=new IBrush[31];
        private static readonly string[] GeyserDigits={"0","1","2","3","4","5","6","7","8","9","10","11","12","13","14","15"};
        // The two Adria SNOs also occur outside Pandemonium. Match the wave, not just the type.
        private bool IsSeasonalGeyser(IActor actor)
        {
            var game=Hud.Game;
            if(!Enabled || !game.IsInGame || game.IsLoading || game.IsInTown || game.Me==null ||
                actor==null || actor.WorldId!=game.Me.WorldId || actor.CreatedAtInGameTick<=0) return false;
            int now=game.CurrentGameTick;
            // Pestilence can scan before our AfterCollect on the crossing frame.
            if(now!=seasonalTick || seasonalWorld!=actor.WorldId)
            {
                var buff=game.Me.Powers.GetBuff(Power);
                int count=buff!=null && buff.Active && buff.IconCounts!=null && buff.IconCounts.Length>1 ? buff.IconCounts[1]:0;
                WatchSeason(now,count);
            }
            if(!themeSeen || seasonalWorld!=actor.WorldId || seasonalStart<0 || now<seasonalStart ||
                now-seasonalStart>420 || actor.CreatedAtInGameTick<seasonalStart-18 ||
                actor.CreatedAtInGameTick>seasonalStart+30 || actor.CreatedAtInGameTick>now) return false;
            foreach(var m in game.AliveMonsters)
            {
                if(m==null || m.WorldId!=actor.WorldId) continue;
                if(actor.SummonerAcdDynamicId!=0 && actor.SummonerAcdDynamicId==m.AcdId && m.IsAlive) return false;
                if(m.SnoMonster!=null && string.Equals(m.SnoMonster.NameEnglish,"Adria",StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        private void PaintGeysers()
        {
            var game=Hud.Game;
            if(!showHelper || !game.IsInGame || game.Me==null || game.IsInTown || game.IsLoading ||
                game.Me.WorldId!=seasonalWorld || seasonalStart<0 || game.CurrentGameTick<seasonalStart ||
                game.CurrentGameTick-seasonalStart>geyserMs*60/1000+240) return;
            marks.Clear(); edges.Clear();
            int fillColor=0;
            foreach(var a in game.Actors)
            {
                if(a==null || a.SnoActor==null || a.WorldId!=seasonalWorld || a.FloorCoordinate==null || !a.IsOnScreen) continue;
                var sno=a.SnoActor.Sno;
                bool active=sno==ActorSnoEnum._x1_adria_geyser;
                if(geyserId!=0 ? (uint)sno!=geyserId : !active && sno!=ActorSnoEnum._x1_adria_geyser_pending) continue;
                int born=a.CreatedAtInGameTick;
                if(born>0 && born<seasonalStart-18) continue;
                // Both Adria actors belong to the same wave. The second actor starts about nine ticks in.
                int start=geyserId==0 || born<=0 ? seasonalStart : born;
                double ms=(game.CurrentGameTick-start)*1000.0/60;
                if(ms<0 || ms>geyserMs+300) continue;
                double u=Math.Min(1,ms/geyserMs);
                int k=(int)(30*u);
                if(rings[k]==null) rings[k]=Hud.Render.CreateBrush(240,Math.Min(255,17*(30-k)),Math.Min(255,17*k),20,4);
                var c=a.FloorCoordinate;var center=c.ToScreenCoordinate();
                marks.Add(new GeyserMark{Color=k,Digit=(int)Math.Ceiling(Math.Max(0,geyserMs-ms)/1000),X=center.X,Y=center.Y});
                fillColor=Math.Max(fillColor,k);
                for(int i=0;i<20;i++)
                {
                    double angle=i*Math.PI/10+.45*u+3.2*u*u*u;
                    var l=c.Offset(10*(float)Math.Cos(angle),10*(float)Math.Sin(angle),0).ToScreenCoordinate();
                    var r=c.Offset(10*(float)Math.Cos(angle+.16),10*(float)Math.Sin(angle+.16),0).ToScreenCoordinate();
                    edges.Add(new SharpDX.Vector2(l.X,l.Y));
                    edges.Add(new SharpDX.Vector2(r.X,r.Y));
                }
            }
            if(marks.Count==0)return;
            // One winding fill for the wave. Each closed contour follows the same direction.
            // Reuse the projected dash endpoints so fill and outline match at every zoom.
            if(geyserFillOpacity>0){
                if(geyserFill[fillColor]==null)geyserFill[fillColor]=Hud.Render.CreateBrush(255,Math.Min(255,17*(30-fillColor)),Math.Min(255,17*fillColor),20,0);
                var brush=geyserFill[fillColor];
                brush.Opacity=geyserFillOpacity/100f;
                using(var path=Hud.Render.CreateGeometry()){
                    using(var sink=path.Open()){
                        sink.SetFillMode(SharpDX.Direct2D1.FillMode.Winding);
                        for(int n=0;n<edges.Count;n+=40){
                            sink.BeginFigure(edges[n],SharpDX.Direct2D1.FigureBegin.Filled);
                            for(int j=1;j<40;j++)sink.AddLine(edges[n+j]);
                            sink.EndFigure(SharpDX.Direct2D1.FigureEnd.Closed);
                        }
                        sink.Close();
                    }
                    brush.DrawGeometry(path);
                }
            }
            for(int n=0;n<marks.Count;n++){
                var ring=rings[marks[n].Color];
                for(int j=n*40;j<n*40+40;j+=2){
                    var l=edges[j];var r=edges[j+1];
                    ring.DrawLine(l.X,l.Y,r.X,r.Y);
                }
            }
            foreach(var mark in marks)Center(label,GeyserDigits[mark.Digit],mark.X,mark.Y-8);
        }
        public void PaintTopInGame(ClipState clipState)
        {
            if(clipState==ClipState.BeforeClip) PaintGeysers();
            if(!showHelper || clipState!=ClipState.BeforeClip) return;
            if(renderedSize!=FontSize || renderedOpacity!=opacity) RefreshRenderSettings();
            var game=Hud.Game;
            var me=game.Me;
            if(!game.IsInGame || me==null || !me.HasValidActor)
            { moving=tapped=false; keyHeld=false; cancelled=true;  return; }
            float x,y;
            bool preview=Position(out x,out y);
            if(!preview && !keyHeld && forcedLanguage<0) SyncLanguage();
            if(game.IsInTown && !preview)
            {  return; }
            var buff=me.Powers.GetBuff(Power);
            int count=buff!=null && buff.Active && buff.IconCounts!=null && buff.IconCounts.Length>1 ? buff.IconCounts[1] : 0;
            double seconds=count>0 && buff.TimeLeftSeconds!=null && buff.TimeLeftSeconds.Length>1 ? buff.TimeLeftSeconds[1] : -1;

            if(count<=0 || game.IsInTown)
            {

                if(!preview) return;
                if(showCount) y=Center(colors[40],"75 / 100",x,y);
                if(showEffect) y=Center(label,Effects[language][3],x,y);
                DrawBars(x,y,40,0.5f,3.5);
                return;
            }
            int next=0;
            while(next<Steps.Length-1 && count>=Steps[next]) next++;
            bool cap=count>=Steps[Steps.Length-1];
            int start=next==0?0:Steps[next-1];
            float fraction=cap?1f:(float)(count-start)/(Steps[next]-start);
            int color=cap?0:(int)Math.Round(60*fraction);
            string detail=Effects[language][cap?Steps.Length:next];
            if(showCount)
            {
                if(count!=displayedCount)
                {
                    displayedCount=count;
                    countText=cap?count.ToString():count+" / "+Steps[next];
                }
                y=Center(colors[color],countText,x,y);
            }
            if(showEffect) y=Center(label,detail,x,y);
            DrawBars(x,y,color,fraction,seconds);
        }
    }
}
