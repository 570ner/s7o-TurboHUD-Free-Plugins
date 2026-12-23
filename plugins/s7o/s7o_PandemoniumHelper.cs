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
        private int lastCount,rateCount,rateTick,until,lastTick,connectedAt;
        private uint lastWorld;
        private double rate;
        private bool close;
        private bool RequestClose(int tick)
        {
            return Enabled && approach && close && tick>=lastTick && tick-lastTick<=3 &&
                Hud.Game.Me!=null && Hud.Game.Me.WorldId==lastWorld;
        }
        // Optional module contract: 0 reads, 1 cycles/toggles, -1 cycles back.
        // MoveKey accepts 1000 + a WinForms virtual key (1000 clears it).
        public Func<string,int,string> SeasonalMenuOptions { get { return MenuOption; } }
        private bool waitMoveRelease, menuKeyCapture;
        private string MenuOption(string id,int action)
        {
            bool changed=false;
            switch(id)
            {
                case "overlay": if(action!=0) {showHelper=!showHelper; ResetMove(); changed=true;} break;
                case "approach": if(action!=0) {approach=!approach; close=false; changed=true;} break;
                case "count": if(action!=0) {showCount=!showCount; changed=true;} break;
                case "effect": if(action!=0) {showEffect=!showEffect; changed=true;} break;
                case "progress": if(action!=0) {ShowBar=!ShowBar; changed=true;} break;
                case "expiration": if(action!=0) {ShowExpirationBar=!ShowExpirationBar; changed=true;} break;
                case "reposition": if(action!=0) {AllowReposition=!AllowReposition; ResetMove(); changed=true;} break;
                case "size":
                    if(action!=0) { FontSize=FontSize<=10?13:FontSize<=13?17:10; changed=true; } break;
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
                case "overlay": return showHelper?"ON":"OFF";
                case "approach": return approach?"ON":"OFF";
                case "count": return showCount?"ON":"OFF";
                case "effect": return showEffect?"ON":"OFF";
                case "progress": return ShowBar?"ON":"OFF";
                case "expiration": return ShowExpirationBar?"ON":"OFF";
                case "reposition": return AllowReposition?"ON":"OFF";
                case "size": return SizeName();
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
                if(type.Name=="s7o_Pestilence_RGK")
                {
                    var field=type.GetField("CloseRangeRequested");
                    if(field!=null && field.FieldType==typeof(Func<int,bool>))
                        field.SetValue(plugin,new Func<int,bool>(RequestClose));
                }
                if(type.Name=="s7o_PartyInspector")
                {
                    coeOwns=Delegate.CreateDelegate(typeof(Func<bool>),plugin,"CoeOwnsPointer",false,false) as Func<bool>;
                    stackY=Delegate.CreateDelegate(typeof(Func<float,float,float,float,float,float>),plugin,"StackBelowCoe",false,false)
                        as Func<float,float,float,float,float,float>;
                }
            }
        }
        public void AfterCollect()
        {
            var g=Hud.Game;
            if(!g.IsInGame || g.IsLoading || g.Me==null || !g.Me.HasValidActor) {close=false;lastCount=until=0;return;}
            int t=g.CurrentGameTick;
            if(connectedAt==0 || t<connectedAt) { Connect();connectedAt=Math.Max(1,t); }
            if(!approach || g.IsInTown || g.Me.IsDead || g.Me.HeroClassDefinition.HeroClass!=HeroClass.Necromancer)
            {close=false;lastCount=until=0;rate=0;return;}
            var buff=g.Me.Powers.GetBuff(Power);
            int n=buff!=null && buff.Active && buff.IconCounts!=null && buff.IconCounts.Length>1?buff.IconCounts[1]:0;
            if(n<=0 || lastCount==0 || lastWorld!=g.Me.WorldId || t<lastTick || t-lastTick>60 || n<lastCount)
            { rateCount=n;rateTick=t;rate=0;until=0;lastCount=n;lastWorld=g.Me.WorldId; }
            lastTick=t;
            if(n<=0) {close=false;return;}
            if(t-rateTick>=30)
            {
                rate=0.5*rate+0.5*(n-rateCount)*60.0/(t-rateTick);
                rateTick=t;rateCount=n;
            }
            // Tracking durations are configurable estimates, independent of streak expiration.
            if(lastCount<200 && n>=200) until=t+chestTicks;
            if(lastCount<400 && n>=400) until=t+meteorTicks;
            lastCount=n;
            close=t<until;
            foreach(int step in Steps)
            {
                if(step<=n) continue;
                if(step==30 || step>=500) break;
                int lead=step==15?5:10;
                if(rate>12) lead+=Math.Min(5,(int)(rate/6));
                else if(rate>0 && rate<2) lead-=2;
                close|=step-n<=lead;
                break;
            }
        }
        private int chestTicks=180,meteorTicks=300;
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
                            case "ENABLED": showHelper=flag; break;
                            case "SEASONALAPPROACH": approach=flag; break;
                            case "SHOWCOUNT": showCount=flag; break;
                            case "SHOWEFFECT": showEffect=flag; break;
                            case "SHOWBAR": ShowBar=flag; break;
                            case "SHOWEXPIRATIONBAR": ShowExpirationBar=flag; break;
                            case "ALLOWREPOSITION": AllowReposition=flag; break;
                        }
                    }
                    int percent;
                    Keys key;
                    if(name=="LANGUAGE") { hasLanguage=true; forcedLanguage=LanguageIndex(value); }
                    if(name=="SIZE")
                        FontSize=value.Equals("Small",StringComparison.OrdinalIgnoreCase)?10:
                            value.Equals("Big",StringComparison.OrdinalIgnoreCase)?17:13;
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
                if(!hasLanguage || !Array.Exists(lines,l=>l.TrimStart().StartsWith("SeasonalApproach=",StringComparison.OrdinalIgnoreCase))) SavePosition();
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
                SetSetting(lines,"SeasonalApproach",approach.ToString());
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

        public void PaintTopInGame(ClipState clipState)
        {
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
