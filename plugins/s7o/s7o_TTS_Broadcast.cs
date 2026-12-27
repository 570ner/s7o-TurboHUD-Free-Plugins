// Greater Rift party chat and shared speech service for banner and pylon alerts.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Turbo.Plugins;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    public class s7o_TTS_Broadcast : BasePlugin, IChatLineChangedHandler
    {
        public bool UseIndependentSapiVoice = true;
        public int Volume = 100;       // SAPI only: 0-100
        public int Rate = 0;           // SAPI only: -10 to 10

        // IMPORTANT:
        // Keep this false if you have other plugins using Hud.Sound.Speak(),
        // such as pylon alerts. Hud.Sound is shared/global. Enabling fallback
        // can conflict with native HUD TTS queues/state.
        public bool UseHudSoundSpeakFallback = false;

        // Respect HUD MENU Global TTS master enable/volume when HUD MENU is installed.
        // This is set by HUD MENU through optional reflection; no compile-time dependency.
        public bool RespectGlobalTtsSettings = true;
        private bool _sapiUnavailable;

        private bool _globalTtsEnabled = true;
        private int _globalTtsVolume = 100;

        private readonly object _sapiLock = new object();
        private readonly List<object> _activeSapiVoices = new List<object>();

        public s7o_TTS_Broadcast()
        {
            Enabled = true;
            Order = 0;
        }


        public void SetGlobalTtsSettings(bool enabled, int volume)
        {
            try
            {
                _globalTtsEnabled = enabled;
                _globalTtsVolume = Clamp(volume, 0, 100);

                if (!_globalTtsEnabled)
                    StopAllSapiSpeech();
                else
                    ApplyVolumeToActiveSapiVoices();
            }
            catch { }
        }

        public void ForceStopForDisable()
        {
            try { StopAllSapiSpeech(); }
            catch { }
        }

        private static readonly System.Text.RegularExpressions.Regex PartyLine =
            new System.Text.RegularExpressions.Regex(
            @"^\s*(?:[\[(]?\d{1,2}:\d{2}(?::\d{2})?(?:\s*[AP]M)?[\])]?\s*:?\s*)?" +
            @"(?:(?<party>\[Party\])\s*[:\-]?\s*)?(?:<[^<>\r\n]{1,24}>\s*)?(?<br>\[)?\s*(?:<[^<>\r\n]{1,24}>\s*)?" +
            @"(?<who>[\p{L}\p{M}\d_'-]{1,48}(?:#\d{2,12})?)(?(br)\s*:?\s*\])" +
            @"(?(party)(?:\s*[:\-]\s*|[ \t]+)|\s*:?\s*\[Party\]\s*:?\s*)(?<msg>[^\r\n]{1,240})\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        private static bool MatchesSender(string who,string name)
        {
            if(string.IsNullOrWhiteSpace(name)) return false;
            name=name.Trim();
            int clan=name.LastIndexOf('>');
            if(clan>=0) name=name.Substring(clan+1).Trim();
            if(who.IndexOf('#')>=0 && name.IndexOf('#')>=0)
                return string.Equals(who,name,StringComparison.OrdinalIgnoreCase);
            return string.Equals(who.Split('#')[0],name.Split('#')[0],StringComparison.OrdinalIgnoreCase);
        }
        private void ReadParty(string line)
        {
            var g=Hud.Game;
            if(string.IsNullOrWhiteSpace(line) || !g.IsInGame || g.IsLoading || g.IsInTown ||
                g.Me==null || !g.Me.InGreaterRift) return;
            if(!Hud.Window.IsForeground || !CanSpeakByGlobalTts()) { return; }
            string plain=System.Text.RegularExpressions.Regex.Replace(line,@"\|c[0-9a-fA-F]{8}|\|r|\{/?c(?::[a-zA-Z0-9]+)?\}","").Trim();
            if(plain.IndexOf("[Party]",StringComparison.OrdinalIgnoreCase)<0) { return; }
            if(plain.Length>1024 || plain.IndexOfAny(new[]{'\r','\n'})>=0) { return; }
            plain=System.Text.RegularExpressions.Regex.Replace(plain,@"[\u200B-\u200F\uFEFF]","")
                .Replace('\u00A0',' ').Replace('\uFF1A',':');
            // Strip link wrappers, retaining the displayed sender. Never search inside arbitrary chat for a command.
            plain=System.Text.RegularExpressions.Regex.Replace(plain,@"\|H[^|\r\n]{1,256}\|h([^|\r\n]{1,160})\|h","$1");
            plain=System.Text.RegularExpressions.Regex.Replace(plain,@"\{(?:a:[^{}\r\n]{1,256}|/a|icon:[^{}\r\n]{1,96})\}","",System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            var hit=PartyLine.Match(plain);
            if(!hit.Success) { return; }
            string who=hit.Groups["who"].Value;
            // Speak the delivered party line once, including our own. Never monitor typed drafts.
            bool self=MatchesSender(who,g.Me.HeroName) || MatchesSender(who,Hud.MyBattleTag) ||
                MatchesSender(who,g.Me.BattleTagAbovePortrait);
            bool member=self;
            if(!self) foreach(var player in g.Players)
            {
                if(player==null || player.IsMe) continue;
                if(MatchesSender(who,player.HeroName) || MatchesSender(who,player.BattleTagAbovePortrait))
                { member=true; break; }
            }
            if(!member) { return; }
            string msg=hit.Groups["msg"].Value.Trim();
            if(msg.Length==0) return;
            switch(msg.ToUpperInvariant()){case "M":msg="Move";break;case "T":msg="Take";break;case "S":msg="Skip";break;case "J":msg="Juggernaut";break;}
            SpeakNow(msg);return;
        }
        public void OnChatLineChanged(string currentLine, string previousLine)
        {
            if(Enabled) ReadParty(currentLine);
        }
        private bool CanSpeakByGlobalTts()
        {
            try
            {
                return !RespectGlobalTtsSettings || _globalTtsEnabled;
            }
            catch
            {
                return true;
            }
        }

        private int EffectiveSapiVolume()
        {
            try
            {
                int local = Clamp(Volume, 0, 100);

                if (!RespectGlobalTtsSettings)
                    return local;

                int global = Clamp(_globalTtsVolume, 0, 100);
                return Clamp((int)Math.Round(local * (global / 100.0)), 0, 100);
            }
            catch
            {
                return Clamp(Volume, 0, 100);
            }
        }

        private void ApplyVolumeToActiveSapiVoices()
        {
            object[] voices = null;

            try
            {
                lock (_sapiLock)
                    voices = _activeSapiVoices.ToArray();
            }
            catch { }

            if (voices == null)
                return;

            int volume = EffectiveSapiVolume();

            for (int i = 0; i < voices.Length; i++)
            {
                try
                {
                    object voice = voices[i];
                    if (voice == null)
                        continue;

                    Type t = voice.GetType();
                    t.InvokeMember("Volume", BindingFlags.SetProperty, null, voice, new object[] { volume });
                }
                catch { }
            }
        }

        private void StopAllSapiSpeech()
        {
            object[] voices = null;

            try
            {
                lock (_sapiLock)
                    voices = _activeSapiVoices.ToArray();
            }
            catch { }

            if (voices == null)
                return;

            for (int i = 0; i < voices.Length; i++)
                TryPurgeSapiVoice(voices[i]);
        }

        private void TryPurgeSapiVoice(object voice)
        {
            try
            {
                if (voice == null)
                    return;

                Type t = voice.GetType();

                // SAPI flags: 1 = async, 2 = purge before speak, 3 = async + purge.
                t.InvokeMember("Speak", BindingFlags.InvokeMethod, null, voice, new object[] { string.Empty, 3 });
            }
            catch { }
        }

        public bool SpeakExternal(string text)
        {
            return SpeakNow(text);
        }

        private bool SpeakNow(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            if (!CanSpeakByGlobalTts())
                return false;

            if (UseIndependentSapiVoice && !_sapiUnavailable && StartSapiWorker(text))
                return true;

            if (UseHudSoundSpeakFallback && CanSpeakByGlobalTts())
            {
                try
                {
                    if (Hud != null && Hud.Sound != null)
                    {
                        Hud.Sound.Speak(text);
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        private bool StartSapiWorker(string text)
        {
            try
            {
                if (Type.GetTypeFromProgID("SAPI.SpVoice") == null)
                {
                    _sapiUnavailable = true;
                    return false;
                }

                Thread thread = new Thread(delegate() { SpeakSapiBlocking(text); });
                thread.IsBackground = true;
                thread.Name = "s7o speech";
                try { thread.SetApartmentState(ApartmentState.STA); } catch { }
                thread.Start();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SpeakSapiBlocking(string text)
        {
            object voice = null;

            try
            {
                if (!CanSpeakByGlobalTts())
                    return;

                Type t = Type.GetTypeFromProgID("SAPI.SpVoice");
                if (t == null)
                    return;

                voice = Activator.CreateInstance(t);

                try
                {
                    lock (_sapiLock)
                        _activeSapiVoices.Add(voice);
                }
                catch { }

                t.InvokeMember("Volume", BindingFlags.SetProperty, null, voice, new object[] { EffectiveSapiVolume() });
                t.InvokeMember("Rate", BindingFlags.SetProperty, null, voice, new object[] { Clamp(Rate, -10, 10) });

                // 1 = async. This lets the worker poll for Global TTS OFF and purge speech.
                t.InvokeMember("Speak", BindingFlags.InvokeMethod, null, voice, new object[] { text, 17 });

                while (true)
                {
                    if (!CanSpeakByGlobalTts())
                    {
                        TryPurgeSapiVoice(voice);
                        break;
                    }

                    object doneObj = null;
                    try
                    {
                        doneObj = t.InvokeMember("WaitUntilDone", BindingFlags.InvokeMethod, null, voice, new object[] { 50 });
                    }
                    catch
                    {
                        break;
                    }

                    bool done = false;
                    try
                    {
                        if (doneObj is bool)
                            done = (bool)doneObj;
                    }
                    catch { }

                    if (done)
                        break;
                }
            }
            catch { }
            finally
            {
                try
                {
                    if (voice != null)
                    {
                        lock (_sapiLock)
                            _activeSapiVoices.Remove(voice);
                    }
                }
                catch { }

                try
                {
                    if (voice != null && Marshal.IsComObject(voice))
                        Marshal.FinalReleaseComObject(voice);
                }
                catch { }
            }
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
