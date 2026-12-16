using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using GameReaderCommon;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace GTAVHaptics
{
    /// <summary>One kind of game event and how it feels.</summary>
    public class EffectSettings
    {
        public string Kind = "";        // shot / impact / heavy / light
        public string Label = "";
        public bool Enabled = true;
        public double Frequency = 40;   // Hz
        public double DurationMs = 150; // events: length; live rumble: fade-out
        public double Strength = 100;   // %
        public string Style = "punch";  // punch / surge / rumble (events only)
    }

    public class ChannelSettings
    {
        public string Name = "";
        public double Gain = 100;       // 0..100 %
        public Dictionary<string, bool> Routes = new Dictionary<string, bool>();
        public bool Plays(string kind) => Routes != null && Routes.TryGetValue(kind, out var on) && on;
        public void Set(string kind, bool on) { if (Routes == null) Routes = new Dictionary<string, bool>(); Routes[kind] = on; }
        [JsonIgnore] public bool Active => Name.IndexOf("not active", StringComparison.OrdinalIgnoreCase) < 0;
    }

    public class DeviceSettings
    {
        public string DeviceId = "";
        public string Name = "";
        public bool Enabled = true;
        public List<ChannelSettings> Channels = new List<ChannelSettings>();
    }

    public class Settings
    {
        public bool Enabled = true;
        public double Volume = 0.8;
        public double Threshold = 15;    // % rumble below which nothing plays
        public double ShotShare = 55;    // % of light motor above which a rise counts as a shot
        public bool RoutingInitialised = false;
        public List<EffectSettings> Effects = new List<EffectSettings>();
        public List<DeviceSettings> Devices = new List<DeviceSettings>();
    }

    [PluginDescription("Bass shaker effects for GTA V Enhanced (story mode): gunfire, crashes, hits and explosions, plus the game's own rumble live (engines, rough roads, landings). Needs the GTAVHaptics XInput DLL in the game folder.")]
    [PluginAuthor("GTAVHaptics")]
    [PluginName("GTA V Haptics")]
    public class GTAVHapticsPlugin : IPlugin, IDataPlugin, IWPFSettingsV2
    {
        public static readonly string[] Kinds = { "shot", "impact", "heavy", "light" };
        public static bool IsLive(string kind) => kind == "heavy" || kind == "light";

        public PluginManager PluginManager { get; set; }
        public ImageSource PictureIcon => null;
        public string LeftMenuTitle => "GTA V Haptics";

        public Settings Settings { get; private set; } = new Settings();
        public string Status { get; private set; } = "Starting";
        public int EventCountForUi => _count;
        public string LastEventForUi => _lastUtc == DateTime.MinValue ? "none" : $"{Effect(_lastKind)?.Label ?? _lastKind} at {_lastUtc.ToLocalTime():HH:mm:ss}";
        public RumbleLink Link => _link;
        public double LiveHeavy => _liveHeavy;
        public double LiveLight => _liveLight;
        public string[] RecentOnsets { get { lock (_recent) return _recent.ToArray(); } }

        static string SimHubDir => AppDomain.CurrentDomain.BaseDirectory;
        static string SettingsPath => Path.Combine(SimHubDir, "PluginsData", "GTAVHaptics.json");
        static string ShakeItPath => Path.Combine(SimHubDir, "PluginsData", "Common", "ShakeITBassShakersSettingsV2.json");

        readonly object _audioLock = new object();
        readonly List<Output> _outputs = new List<Output>();
        readonly Dictionary<string, int> _counts = Kinds.ToDictionary(k => k, k => 0);
        readonly RumbleLink _link = new RumbleLink();
        readonly OnsetDetector _detector = new OnsetDetector();
        readonly Queue<string> _recent = new Queue<string>();
        Thread _watcher;
        volatile bool _running;
        int _count;
        string _lastKind = "";
        double _lastIntensity, _lastDurationMs = 150;
        DateTime _lastUtc = DateTime.MinValue;
        // live rumble levels the live layer follows (0..1), game + test
        volatile float _gameHeavy, _gameLight;
        double _liveHeavy, _liveLight;
        DateTime _testUntilUtc = DateTime.MinValue;
        string _testKind = "";

        class Output
        {
            public DeviceSettings Cfg;
            public WasapiOut Out;
            public MixingSampleProvider Mixer;
            public int Channels;
        }

        public void Init(PluginManager pluginManager)
        {
            LoadSettings();
            if (Settings.Devices.Count == 0)
            {
                ImportFromShakeIt(out var msg);
                Log(msg);
                Settings.RoutingInitialised = false;
            }
            if (!Settings.RoutingInitialised && Settings.Devices.Count > 0)
            {
                ApplyDefaultSplit();
                Settings.RoutingInitialised = true;
            }
            SaveSettings();

            pluginManager.AddProperty("Pulse", GetType(), 0.0, "0-100, decays after each shot/impact event");
            pluginManager.AddProperty("LastKind", GetType(), "", "shot / impact");
            pluginManager.AddProperty("EventCount", GetType(), 0, "Shot and impact events");
            foreach (var k in Kinds) pluginManager.AddProperty("Count_" + k, GetType(), 0, k + " events");
            pluginManager.AddProperty("RumbleHeavy", GetType(), 0.0, "Game's heavy (left) rumble motor, 0-100");
            pluginManager.AddProperty("RumbleLight", GetType(), 0.0, "Game's light (right) rumble motor, 0-100");
            pluginManager.AddProperty("GameLinkActive", GetType(), false, "GTA V Enhanced is running with the GTAVHaptics DLL");
            StartAudio();
            _running = true;
            _watcher = new Thread(WatchLoop) { IsBackground = true, Name = "GTAVHaptics watcher" };
            _watcher.Start();
        }

        public void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            double ms = (DateTime.UtcNow - _lastUtc).TotalMilliseconds;
            double pulse = ms < _lastDurationMs ? 100.0 * _lastIntensity * (1 - ms / _lastDurationMs) : 0;
            pluginManager.SetPropertyValue("Pulse", GetType(), pulse);
            pluginManager.SetPropertyValue("LastKind", GetType(), _lastKind);
            pluginManager.SetPropertyValue("EventCount", GetType(), _count);
            foreach (var k in Kinds) pluginManager.SetPropertyValue("Count_" + k, GetType(), _counts[k]);
            pluginManager.SetPropertyValue("RumbleHeavy", GetType(), 100.0 * _gameHeavy);
            pluginManager.SetPropertyValue("RumbleLight", GetType(), 100.0 * _gameLight);
            pluginManager.SetPropertyValue("GameLinkActive", GetType(), _link.Alive);
        }

        public void End(PluginManager pluginManager)
        {
            _running = false;
            SaveSettings();
            StopAudio();
            _link.Dispose();
        }

        public Control GetWPFSettingsControl(PluginManager pluginManager) => new SettingsControl(this);

        // ---------- settings ----------
        static List<EffectSettings> DefaultEffects() => new List<EffectSettings>
        {
            new EffectSettings { Kind = "shot",   Label = "Gunfire",                           Frequency = 55, DurationMs = 90,  Strength = 75,  Style = "punch"  },
            new EffectSettings { Kind = "impact", Label = "Crashes, hits and explosions",     Frequency = 30, DurationMs = 280, Strength = 100, Style = "punch"  },
            new EffectSettings { Kind = "heavy",  Label = "Heavy rumble (engine, rough road, landings)", Frequency = 28, DurationMs = 120, Strength = 90 },
            new EffectSettings { Kind = "light",  Label = "Light rumble (road texture, weapon buzz)",    Frequency = 48, DurationMs = 80,  Strength = 60 },
        };

        public EffectSettings Effect(string kind) => Settings.Effects.FirstOrDefault(e => e.Kind == kind);

        void LoadSettings()
        {
            try { if (File.Exists(SettingsPath)) Settings = JsonConvert.DeserializeObject<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings(); }
            catch { Settings = new Settings(); }
            if (Settings.Devices == null) Settings.Devices = new List<DeviceSettings>();
            if (Settings.Effects == null) Settings.Effects = new List<EffectSettings>();
            foreach (var d in DefaultEffects())
                if (Effect(d.Kind) == null) Settings.Effects.Add(d);
        }

        public void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(Settings, Formatting.Indented));
            }
            catch { }
        }

        /// <summary>
        /// Default split over the active channels, in order across outputs. With two outputs:
        /// output 1 = gunfire, output 2 = impacts, heavy rumble on every channel,
        /// light rumble on the first two channels of each output.
        /// </summary>
        public void ApplyDefaultSplit()
        {
            var perDevice = Settings.Devices.Select(d => d.Channels.Where(c => c.Active).ToList()).ToList();
            int total = perDevice.Sum(l => l.Count);
            foreach (var ch in Settings.Devices.SelectMany(d => d.Channels))
                foreach (var k in Kinds) ch.Set(k, false);
            if (total == 0) return;
            if (ApplyRigSplit(perDevice.SelectMany(l => l).ToList())) return;
            if (total < 4)
            {
                foreach (var ch in perDevice.SelectMany(l => l)) foreach (var k in Kinds) ch.Set(k, true);
                return;
            }
            for (int d = 0; d < perDevice.Count; d++)
            {
                var list = perDevice[d];
                string main = perDevice.Count == 1 ? null : (d % 2 == 0 ? "shot" : "impact");
                for (int i = 0; i < list.Count; i++)
                {
                    var ch = list[i];
                    ch.Set("heavy", true);
                    if (i < 2) ch.Set("light", true);
                    ch.Set(main ?? (i % 2 == 0 ? "shot" : "impact"), true);
                }
            }
        }

        /// <summary>
        /// 10-shaker rig (channel names as in ShakeIt), every effect on several shakers:
        ///   Gunfire and melee       : front corners, seat back L/R, wheel deck, seat bottom   (6)
        ///   Hits, landings, explosions: rear corners, seat bottom, seat back L/R, pedals     (7)
        ///   Heavy rumble            : all 4 corners, seat bottom, pedals                      (7)
        ///   Light rumble            : seat back L/R, wheel deck, seat bottom                  (4)
        /// Returns false (and changes nothing) when fewer than 6 channel names are recognised.
        /// </summary>
        public bool ApplyRigSplit(List<ChannelSettings> active)
        {
            string[] Roles(string name)
            {
                var n = (name ?? "").ToLowerInvariant();
                bool front = n.Contains("front"), rear = n.Contains("rear");
                if (n.Contains("corner") && front) return new[] { "shot", "heavy" };
                if (n.Contains("corner") && rear)  return new[] { "impact", "heavy" };
                if (n.Contains("seat bottom"))     return new[] { "shot", "impact", "heavy", "light" };
                if (n.Contains("seat back"))       return new[] { "shot", "impact", "light" };
                if (n.Contains("wheel") || n.Contains("deck")) return new[] { "shot", "light" };
                if (n.Contains("pedal") || n.Contains("brake") || n.Contains("throttle")) return new[] { "impact", "heavy" };
                return null;
            }
            if (active.Count(c => Roles(c.Name) != null) < 6) return false;
            foreach (var ch in active)
                foreach (var k in Roles(ch.Name) ?? new[] { "impact", "heavy" }) ch.Set(k, true);
            return true;
        }

        /// <summary>Copy enabled outputs and channel names from ShakeIt Bass Shakers' active profile.</summary>
        public bool ImportFromShakeIt(out string message)
        {
            try
            {
                var root = JObject.Parse(File.ReadAllText(ShakeItPath));
                var activeId = (string)root["activeProfileId"];
                var profile = (root["Profiles"] as JArray)?.FirstOrDefault(p => (string)p["ProfileId"] == activeId);
                var outputs = (profile?["OutputManager"]?["ChannelsSettingsV3"] ?? root["OutputManager"]?["ChannelsSettingsV3"]) as JArray;
                if (outputs == null) { message = "No ShakeIt outputs found"; return false; }

                var live = new Dictionary<string, MMDevice>(StringComparer.OrdinalIgnoreCase);
                try { foreach (var d in ListDevices()) live[d.ID] = d; }
                catch (Exception ex) { Log("Listing audio devices failed: " + ex.Message); }
                var result = new List<DeviceSettings>();
                foreach (var o in outputs.Where(o => (bool?)o["IsEnabled"] == true))
                {
                    var id = (string)o["OutputId"];
                    var ds = new DeviceSettings { DeviceId = id, Name = (string)o["Name"], Enabled = true };
                    int channels = 8;
                    try { if (live.TryGetValue(id, out var dev)) channels = dev.AudioClient.MixFormat.Channels; }
                    catch (Exception ex) { Log($"Reading channel count of {ds.Name} failed: {ex.Message}"); }

                    int mode = (int?)o["AudioMode"] ?? 3;
                    string[] modeKeys = mode == 3 ? new[] { "Custom" } : mode == 2 ? new[] { "Quad" } : mode == 1 ? new[] { "Stereo" } : new[] { "Mono", "Stereo" };
                    var maps = o["GlobalChannelsSettings"] as JObject;
                    string store = modeKeys.Select(k => (string)maps?[k]?["MapsStore"]).FirstOrDefault(s => s != null)
                                   ?? maps?.Properties().Select(p => (string)p.Value["MapsStore"]).FirstOrDefault();
                    var parsed = (store ?? "").Split('|').Where(s => s.Length > 0).Select(s => s.Split(';')).ToList();

                    for (int c = 0; c < channels; c++)
                    {
                        var e = parsed.FirstOrDefault(p => p.Length > 3 && p[0] == c.ToString());
                        bool on = e != null && e[1] == "1";
                        string name = e != null && e[3].Length > 0 ? e[3] : DefaultChannelName(c);
                        if (!on && name.IndexOf("not active", StringComparison.OrdinalIgnoreCase) < 0) name += " (not active)";
                        double gain = e != null && double.TryParse(e[2], out var g) ? g : 100;
                        ds.Channels.Add(new ChannelSettings { Name = name, Gain = gain });
                    }
                    result.Add(ds);
                }
                if (result.Count == 0) { message = "ShakeIt has no enabled outputs"; return false; }
                Settings.Devices = result;
                message = $"Imported {result.Count} output(s) from ShakeIt profile '{(string)profile?["Name"]}'";
                return true;
            }
            catch (Exception ex) { message = "Import failed: " + ex.Message; return false; }
        }

        public static void Log(string msg)
        {
            try { SimHub.Logging.Current.Info("[GTAVHaptics] " + msg); } catch { }
        }

        public bool HasRouting(string kind) => Settings.Devices.Any(d => d.Enabled && d.Channels.Any(c => c.Plays(kind)));

        public static string DefaultChannelName(int c)
        {
            string[] n = { "Front Left", "Front Right", "Center", "LFE", "Rear Left", "Rear Right", "Side Left", "Side Right" };
            return c < n.Length ? n[c] : "Channel " + (c + 1);
        }

        public static void EnsureChannels(DeviceSettings ds, int channels)
        {
            while (ds.Channels.Count < channels) ds.Channels.Add(new ChannelSettings { Name = DefaultChannelName(ds.Channels.Count) });
        }

        // ---------- audio ----------
        public static MMDevice[] ListDevices()
        {
            using (var en = new MMDeviceEnumerator())
                return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToArray();
        }

        public void StartAudio()
        {
            lock (_audioLock)
            {
                StopAudio();
                var msgs = new List<string>();
                var live = ListDevices();
                foreach (var ds in Settings.Devices.Where(d => d.Enabled))
                {
                    var dev = live.FirstOrDefault(d => string.Equals(d.ID, ds.DeviceId, StringComparison.OrdinalIgnoreCase))
                              ?? live.FirstOrDefault(d => d.FriendlyName == ds.Name);
                    if (dev == null) { msgs.Add(ds.Name + ": not connected"); continue; }
                    try
                    {
                        var mix = dev.AudioClient.MixFormat;
                        EnsureChannels(ds, mix.Channels);
                        var mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels)) { ReadFully = true };
                        mixer.AddMixerInput(new LiveLayer(this, ds, mixer.WaveFormat));
                        var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 20);
                        o.Init(new FloatToDeviceFormat(mixer, mix));
                        o.Play();
                        _outputs.Add(new Output { Cfg = ds, Out = o, Mixer = mixer, Channels = mix.Channels });
                        msgs.Add($"{dev.FriendlyName}: {mix.Channels} ch OK");
                    }
                    catch (Exception ex) { msgs.Add(ds.Name + ": " + ex.Message); }
                }
                Status = msgs.Count == 0 ? "No outputs enabled" : string.Join("   •   ", msgs);
            }
        }

        void StopAudio()
        {
            lock (_audioLock)
            {
                foreach (var o in _outputs) { try { o.Out.Stop(); o.Out.Dispose(); } catch { } }
                _outputs.Clear();
            }
        }

        /// <summary>Target level (0..1) of a live rumble layer right now: the game's motor, or a test.</summary>
        internal double LiveTarget(string kind)
        {
            var now = DateTime.UtcNow;
            if (now < _testUntilUtc && (_testKind == kind || _testKind == "*"))
            {
                double t = 1 - (_testUntilUtc - now).TotalMilliseconds / 900.0;   // 900 ms swell and fade
                return Math.Sin(Math.PI * Math.Max(0, Math.Min(1, t)));
            }
            double v = kind == "heavy" ? _gameHeavy : _gameLight;
            double th = Settings.Threshold / 100.0;
            return v < th ? 0 : (v - th) / Math.Max(1e-6, 1 - th);
        }

        internal void ReportLive(string kind, double level)
        {
            if (kind == "heavy") _liveHeavy = level; else _liveLight = level;
        }

        public void Trigger(string kind, double intensity) => Trigger(kind, intensity, null, -1);

        /// <summary>Play an effect. If onlyDevice/onlyChannel are given, play just there (channel test).</summary>
        public void Trigger(string kind, double intensity, DeviceSettings onlyDevice, int onlyChannel)
        {
            var fx = Effect(kind);
            if (fx == null) return;
            if (IsLive(kind) && onlyDevice == null)
            {
                _testKind = kind;
                _testUntilUtc = DateTime.UtcNow.AddMilliseconds(900);
                return;
            }
            intensity = Math.Max(0, Math.Min(1, intensity));
            if (onlyDevice == null)
            {
                _count++;
                if (_counts.ContainsKey(kind)) _counts[kind]++;
                _lastKind = kind;
                _lastIntensity = intensity;
                _lastDurationMs = fx.DurationMs;
                _lastUtc = DateTime.UtcNow;
                if (!Settings.Enabled || !fx.Enabled) return;
            }
            double amp = intensity * Settings.Volume * fx.Strength / 100.0;
            string style = IsLive(kind) ? "rumble" : fx.Style;
            double dur = IsLive(kind) ? 600 : fx.DurationMs;
            Output[] outs;
            lock (_audioLock) outs = _outputs.ToArray();
            foreach (var o in outs)
            {
                if (onlyDevice != null && o.Cfg != onlyDevice) continue;
                var gains = new float[o.Channels];
                bool any = false;
                for (int c = 0; c < o.Channels && c < o.Cfg.Channels.Count; c++)
                {
                    var ch = o.Cfg.Channels[c];
                    bool on = onlyChannel >= 0 ? c == onlyChannel : ch.Plays(kind);
                    if (on) { gains[c] = (float)(ch.Gain / 100.0); any = true; }
                }
                if (any) o.Mixer.AddMixerInput(new Effect(o.Mixer.WaveFormat, style, fx.Frequency, dur, amp, gains));
            }
        }

        /// <summary>F8 in game / "Test all": one of each, in turn.</summary>
        public void TestAll()
        {
            new Thread(() =>
            {
                Trigger("shot", 1); Thread.Sleep(350);
                Trigger("impact", 1); Thread.Sleep(600);
                _testKind = "*"; _testUntilUtc = DateTime.UtcNow.AddMilliseconds(900);
            }) { IsBackground = true }.Start();
        }

        // ---------- game link ----------
        void WatchLoop()
        {
            var batch = new List<RumbleLink.Sample>();
            while (_running)
            {
                try
                {
                    batch.Clear();
                    if (_link.Poll(batch))
                    {
                        _detector.Threshold = Settings.Threshold / 100.0;
                        _detector.ShotShare = Settings.ShotShare / 100.0;
                        foreach (var s in batch)
                        {
                            if (s.Test) { TestAll(); continue; }
                            var on = _detector.Feed(s);
                            if (on == null) continue;
                            var o = on.Value;
                            Trigger(o.Kind, Math.Min(1, 0.35 + 0.65 * o.Intensity));
                            lock (_recent)
                            {
                                _recent.Enqueue($"{DateTime.Now:HH:mm:ss.f}  heavy {o.Left * 100:0}%  light {o.Right * 100:0}%  →  {Effect(o.Kind).Label}");
                                while (_recent.Count > 8) _recent.Dequeue();
                            }
                        }
                        _gameHeavy = (float)_link.Left;
                        _gameLight = (float)_link.Right;
                        if (!_link.Alive) { _gameHeavy = 0; _gameLight = 0; }   // game closed with rumble on
                    }
                    else { _gameHeavy = 0; _gameLight = 0; }
                }
                catch { }
                Thread.Sleep(4);
            }
        }
    }

    /// <summary>
    /// Always-on layer per output that follows the game's two rumble motors live:
    /// heavy motor = low tone, light motor = higher tone, each on its own shakers.
    /// </summary>
    class LiveLayer : ISampleProvider
    {
        readonly GTAVHapticsPlugin _p;
        readonly DeviceSettings _ds;
        readonly int _channels;
        readonly double _rate;
        double _phH, _phL, _lvH, _lvL;
        float[] _gH = new float[0], _gL = new float[0];

        public LiveLayer(GTAVHapticsPlugin p, DeviceSettings ds, WaveFormat fmt)
        {
            _p = p; _ds = ds; WaveFormat = fmt; _channels = fmt.Channels; _rate = fmt.SampleRate;
        }

        public WaveFormat WaveFormat { get; }

        float[] Gains(string kind, float[] g)
        {
            if (g.Length != _channels) g = new float[_channels];
            for (int c = 0; c < _channels; c++)
            {
                var ch = c < _ds.Channels.Count ? _ds.Channels[c] : null;
                g[c] = ch != null && ch.Plays(kind) ? (float)(ch.Gain / 100.0) : 0f;
            }
            return g;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var s = _p.Settings;
            var fh = _p.Effect("heavy");
            var fl = _p.Effect("light");
            bool on = s.Enabled;
            double tH = on && fh.Enabled ? _p.LiveTarget("heavy") : 0;
            double tL = on && fl.Enabled ? _p.LiveTarget("light") : 0;
            _gH = Gains("heavy", _gH);
            _gL = Gains("light", _gL);
            double ampH = s.Volume * fh.Strength / 100.0, ampL = s.Volume * fl.Strength / 100.0;
            // 4 ms rise, fade as set (the effect's "length")
            double up = 1 - Math.Exp(-1 / (_rate * 0.004));
            double dnH = 1 - Math.Exp(-1 / (_rate * Math.Max(0.01, fh.DurationMs / 1000.0 / 3)));
            double dnL = 1 - Math.Exp(-1 / (_rate * Math.Max(0.01, fl.DurationMs / 1000.0 / 3)));
            double wH = 2 * Math.PI * fh.Frequency / _rate, wL = 2 * Math.PI * fl.Frequency / _rate;

            int frames = count / _channels;
            for (int i = 0; i < frames; i++)
            {
                _lvH += (tH - _lvH) * (tH > _lvH ? up : dnH);
                _lvL += (tL - _lvL) * (tL > _lvL ? up : dnL);
                _phH += wH; if (_phH > 2 * Math.PI) _phH -= 2 * Math.PI;
                _phL += wL; if (_phL > 2 * Math.PI) _phL -= 2 * Math.PI;
                float h = (float)(Math.Sin(_phH) * _lvH * ampH);
                float l = (float)(Math.Sin(_phL) * _lvL * ampL);
                int b = offset + i * _channels;
                for (int c = 0; c < _channels; c++) buffer[b + c] = h * _gH[c] + l * _gL[c];
            }
            _p.ReportLive("heavy", _lvH);
            _p.ReportLive("light", _lvL);
            return frames * _channels;   // never ends
        }
    }

    /// <summary>
    /// Low-frequency effect with per-channel gains.
    /// punch  = fast attack, quick decay, slight pitch drop (hits).
    /// surge  = swells in, pitch rises, 9 Hz tremolo.
    /// rumble = slow swell, long tail, two detuned tones beating (big moments).
    /// </summary>
    class Effect : ISampleProvider
    {
        readonly int _total, _channels;
        readonly double _f0, _amp, _rate;
        readonly string _style;
        readonly float[] _gains;
        int _pos;
        double _phase, _phase2;

        public Effect(WaveFormat fmt, string style, double freq, double durationMs, double amp, float[] gains)
        {
            WaveFormat = fmt;
            _rate = fmt.SampleRate;
            _channels = fmt.Channels;
            _style = style ?? "punch";
            _f0 = freq;
            _amp = amp;
            _gains = gains;
            _total = Math.Max(1, (int)(_rate * durationMs / 1000.0));
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = Math.Min(count / _channels, _total - _pos);
            if (frames <= 0) return 0;
            for (int i = 0; i < frames; i++, _pos++)
            {
                double t = _pos / (double)_total;
                double sec = _pos / _rate;
                double s;
                switch (_style)
                {
                    case "surge":
                    {
                        double env = Math.Sin(Math.PI * Math.Min(1, t / 0.35) / 2) * (t < 0.7 ? 1 : (1 - t) / 0.3);
                        double trem = 0.7 + 0.3 * Math.Sin(2 * Math.PI * 9 * sec);
                        _phase += 2 * Math.PI * _f0 * (0.8 + 0.45 * t) / _rate;
                        s = Math.Sin(_phase) * env * trem;
                        break;
                    }
                    case "rumble":
                    {
                        double env = Math.Min(1, t / 0.25) * Math.Exp(-2.2 * Math.Max(0, t - 0.25));
                        _phase += 2 * Math.PI * _f0 / _rate;
                        _phase2 += 2 * Math.PI * (_f0 * 1.12) / _rate;
                        s = (0.6 * Math.Sin(_phase) + 0.4 * Math.Sin(_phase2)) * env;
                        break;
                    }
                    default:
                    {
                        double env = Math.Min(1.0, _pos / (_rate * 0.004)) * Math.Exp(-4.0 * t);
                        _phase += 2 * Math.PI * _f0 * (1.25 - 0.25 * t) / _rate;
                        s = Math.Sin(_phase) * env;
                        break;
                    }
                }
                float v = (float)(s * _amp);
                int b = offset + i * _channels;
                for (int c = 0; c < _channels; c++) buffer[b + c] = v * _gains[c];
            }
            return frames * _channels;
        }
    }

    /// <summary>Feeds float samples to WASAPI using the device's own mix format (needed for >2 channels).</summary>
    class FloatToDeviceFormat : IWaveProvider
    {
        readonly ISampleProvider _src;
        float[] _buf = new float[0];
        public FloatToDeviceFormat(ISampleProvider src, WaveFormat deviceFormat) { _src = src; WaveFormat = deviceFormat; }
        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int samples = count / 4;
            if (_buf.Length < samples) _buf = new float[samples];
            int read = _src.Read(_buf, 0, samples);
            Buffer.BlockCopy(_buf, 0, buffer, offset, read * 4);
            return read * 4;
        }
    }
}
