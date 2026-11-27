using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    public enum WaveShape { Sine, Square, Triangle, Sawtooth, Noise, Arb, Dc }

    public class AwgChannel : ViewModelBase, ILiveSignalSource
    {
        public string Name { get; set; } = "CH1";

        // Command prefix of this channel's waveform parameters (FUNC?, FREQ?, VOLT?, VOLT:OFFS?)
        // as found in the XML, e.g. "CH1:" or "SOUR2:".
        // Empty for single-channel instruments (e.g. the 33120A) whose
        // commands are global: FREQ, VOLT, VOLT:OFFS, with no channel prefix.
        public string Prefix { get; set; } = "";

        // Candidate queries for the output state, tried in order (first one defined in the XML wins).
        // Not always Prefix + "OUTP?": on the Tektronix AFG1000 the output has its own numbered
        // keyword ("OUTP1:STAT?") while the waveform parameters use "SOUR1:".
        public string[] OutputQueries { get; set; } = { "OUTP?", "OUTP:STAT?", "OUTPUT?" };

        // Power-on signal = the scope's probe-compensation output: 5 V (0 to 5 V) square wave, 1 kHz,
        // i.e. 5 Vpp with a 2.5 V offset. The values read back from the loaded XML profile
        // (FUNC? / FREQ? / VOLT? / VOLT:OFFS?) replace these as soon as the profile defines them,
        // so the profile's default responses carry the same signal.
        private WaveShape _shape = WaveShape.Square;
        public WaveShape Shape
        {
            get => _shape;
            set { if (SetField(ref _shape, value)) { OnPropertyChanged(nameof(IsArb)); OnPropertyChanged(nameof(ShapeText)); } }
        }

        /// <summary>True while the output is an ARB waveform (FUNC:SHAPE USER, or a built-in / USERn / EMEM name).</summary>
        public bool IsArb => _shape == WaveShape.Arb;

        /// <summary>Waveform name for the panel: Sine, Square, Triangle, Ramp, Noise, DC or ARB.</summary>
        public string ShapeText => _shape switch
        {
            WaveShape.Sine => "Sine",
            WaveShape.Square => "Square",
            WaveShape.Triangle => "Triangle",
            WaveShape.Sawtooth => "Ramp",
            WaveShape.Noise => "Noise",
            WaveShape.Dc => "DC",
            WaveShape.Arb => "ARB",
            _ => _shape.ToString()
        };

        private string _arbName = "";
        /// <summary>Name of the active ARB waveform (SINE32, EXP_FALL, USER1, EMEM, VOLATILE...), empty when not ARB.</summary>
        public string ArbName { get => _arbName; set => SetField(ref _arbName, value); }

        private string _arbInfo = "";
        /// <summary>"SINE32 · 32 pts · user memory" (the "ARB file:" title is in AwgView.xaml); empty when the output is not an ARB waveform.</summary>
        public string ArbInfo { get => _arbInfo; set => SetField(ref _arbInfo, value); }

        // ARB (FUNC:SHAPE USER): one period of the selected user waveform, normalised to -1..+1.
        // null = no data for the selected name (the trace then stays flat at the offset).
        private double[] _arbPoints;
        public double[] ArbPoints
        {
            get => _arbPoints;
            set { if (!ReferenceEquals(_arbPoints, value)) { _arbPoints = value; ArbVersion++; } }
        }

        /// <summary>Incremented whenever ArbPoints changes, so the scope's measurement caches know to recompute.</summary>
        public int ArbVersion { get; private set; }

        /// <summary>Value (-1..+1) of the ARB waveform at position frac of the period (any real number, wrapped), linearly interpolated.</summary>
        public double ArbAt(double frac)
        {
            var p = _arbPoints;
            if (p == null || p.Length == 0) return 0;
            frac -= Math.Floor(frac);
            double pos = frac * p.Length;
            int i0 = Math.Min((int)pos, p.Length - 1);
            int i1 = (i0 + 1) % p.Length;
            return p[i0] + (p[i1] - p[i0]) * (pos - i0);
        }

        private double _frequency = 1000;
        public double Frequency { get => _frequency; set => SetField(ref _frequency, value); }

        private double _amplitude = 5.0;
        public double Amplitude { get => _amplitude; set => SetField(ref _amplitude, value); }

        private double _offset = 2.5;
        public double Offset { get => _offset; set => SetField(ref _offset, value); }

        // Candidate queries for the output load the instrument is programmed for (OUTP:LOAD? on the
        // 33120A, OUTP1:IMP? on the AFG1000). None defined in the XML -> the 50 ohm power-on default stays.
        public string[] LoadQueries { get; set; } = { "OUTP:LOAD?", "OUTPUT:LOAD?" };

        public const double SourceOhms = 50;

        // Load the instrument is programmed for (OUTP:LOAD): VOLT and VOLT:OFFS are the values this load
        // would see. Power-on default of a real AWG is 50 ohm; PositiveInfinity = High-Z.
        private double _loadOhms = 50;
        public double LoadOhms
        {
            get => _loadOhms;
            set
            {
                SetField(ref _loadOhms, value);
                LoadText = double.IsInfinity(value) ? "Hi-Z" : $"{value:G3}\u03A9";
            }
        }

        // Text shown on the panel: "50\u03A9" or "Hi-Z".
        private string _loadText = "50\u03A9";
        public string LoadText { get => _loadText; private set => SetField(ref _loadText, value); }

        // Impedance really connected to the output (scope 1 Mohm / DMM 10 Mohm input = practically open).
        // Whatever routes this channel to an instrument can set it (e.g. a 50 ohm termination in the DUT).
        public double ActualLoadOhms { get; set; } = 1e6;

        // Real output / programmed value. The programmed value assumes LoadOhms, and the 50 ohm source
        // impedance forms a divider with the actual load:
        //   open-circuit voltage = programmed * (LoadOhms + 50) / LoadOhms   (x2 for 50 ohm, x1 for High-Z)
        //   actual output        = open-circuit * ActualLoadOhms / (ActualLoadOhms + 50)
        // Example: 1 Vpp programmed with the 50 ohm default, read by a 1 Mohm scope input -> ~2 Vpp.
        public double OutputScale
        {
            get
            {
                double open = double.IsInfinity(LoadOhms) ? 1 : (LoadOhms + SourceOhms) / LoadOhms;
                double div = double.IsInfinity(ActualLoadOhms) ? 1 : ActualLoadOhms / (ActualLoadOhms + SourceOhms);
                return open * div;
            }
        }

        // What is really present on the output connector (amplitude = peak-to-peak, like VOLT).
        public double ActualAmplitude => Amplitude * OutputScale;
        public double ActualOffset => Offset * OutputScale;

        // Vertical scale of the graticule drawn behind the preview (volts per division, 1-2-5 steps),
        // chosen in AwgViewModel.Update so the waveform always fits the screen.
        private double _voltsPerDiv = 1.0;
        public double VoltsPerDiv { get => _voltsPerDiv; set => SetField(ref _voltsPerDiv, value); }

        private bool _outputOn = true;
        public bool OutputOn { get => _outputOn; set => SetField(ref _outputOn, value); }

        private bool _fault;
        public bool Fault { get => _fault; set => SetField(ref _fault, value); }

        private PointCollection _preview = new();
        public PointCollection Preview { get => _preview; set => SetField(ref _preview, value); }

        // ILiveSignalSource: a generic (non-waveform-aware) consumer only gets a
        // scalar peak/offset reading — a real scope drawing this channel's actual
        // waveform (see ScopeViewModel.UpdateTraces) special-cases AwgChannel instead.
        public double Voltage => ActualAmplitude + ActualOffset;
        public double Current => 0; // Not current-limited in this simulator.
        public bool IsLive => OutputOn && !Fault;
    }

    /// <summary>
    /// Fully SCPI-driven simulated arbitrary waveform generator. Every command it
    /// understands comes from the loaded AwgSim XML via <see cref="InstSimulator"/> —
    /// swapping the XML file is enough to support a different AWG model, no code change.
    /// Channels are auto-detected from the command prefixes present in that XML:
    ///   1. "CHn:"            (CH1:FREQ?, CH2:FREQ?)
    ///   2. "SOURn:/OUTPn:"   (SOUR1:FREQ?, SOUR2:FREQ?, OUTP1:STAT? — Tektronix AFG1000 style;
    ///                         the long spellings SOURCEn / OUTPUTn are accepted too)
    ///   3. no prefix         (FREQ?, VOLT? — single-channel instruments like the 33120A get
    ///                         one implicit channel).
    /// Only the fault-injection buttons are manual — everything else is set remotely.
    /// </summary>
    public class AwgViewModel : ViewModelBase
    {
        private readonly DispatcherTimer _timer;
        private readonly Random _rng = new();
        private readonly InstSimulator _sim;
        private readonly ArbMemory _arb = new ArbMemory();

        /// <summary>User-waveform memory (DATA:DAC / DATA:COPY / DATA:CAT? / FUNC:USER).</summary>
        public ArbMemory Arb => _arb;

        private string _arbMemoryText = "";
        /// <summary>E.g. "2/4 — SINE32, SQ32" (the "User memory:" title is in AwgView.xaml).</summary>
        public string ArbMemoryText { get => _arbMemoryText; private set => SetField(ref _arbMemoryText, value); }
        private double _phase;
        public const double W = 200, H = 48;

        // Graticule: 8 x 4 divisions over the W x H screen (25 px x 12 px each). Must match AwgView.xaml.
        public const int DivisionsX = 8, DivisionsY = 4;

        public string ModelName => _sim.ModelName;
        public string Port => _sim.DefaultPort ?? "";

        // Exposed so the same instrument's serial-side (com0com) host can reuse this
        // exact instance instead of loading the XML into a second, diverging InstSimulator.
        public InstSimulator Simulator => _sim;

        public ObservableCollection<AwgChannel> Channels { get; } = new();

        public RelayCommand InjectFaultCommand { get; }
        public RelayCommand ClearFaultCommand { get; }

        // sharedSimulator: the SAME InstSimulator instance used by whatever else talks
        // to this AWG (e.g. the serial/com0com listener in StartSerialInstruments()).
        // Passing a shared instance keeps the TCP-facing preview and the serial-facing
        // driver session in sync on one state instead of drifting apart. If it hasn't
        // been loaded yet, this constructor loads it; if it's already loaded (someone
        // else got there first), it's reused as-is.
        // xmlProfilePath: path to the AwgSim XML file for the currently selected
        // instrument model (e.g. Keysight_33120A.xml). Pointing this at a different
        // file is the only thing needed to support a different model.
        public AwgViewModel(InstSimulator sharedSimulator, string xmlProfilePath)
        {
            _sim = sharedSimulator;

            InjectFaultCommand = new RelayCommand(ch => { if (ch is AwgChannel c) c.Fault = true; });
            ClearFaultCommand = new RelayCommand(ch => { if (ch is AwgChannel c) c.Fault = false; });

            if (_sim.ModelName == "Unknown")
                _sim.LoadConfig(xmlProfilePath);

            // ARB memory: 33120A-style models define DATA:NVOL:FREE?. Chained in front of any interceptor already set.
            _arb.Enabled = _sim.HasQuery("DATA:NVOL:FREE?");                       // 33120A: memory answered by ArbMemory
            _arb.ObserveAfg = !_arb.Enabled && _sim.HasQuery("DATA:CAT?");        // AFG1000: DATA:DATA EMEM / DATA:COPY USERn,EMEM observed
            var previousInterceptor = _sim.CommandInterceptor;
            _sim.CommandInterceptor = (cmd, upper) => _arb.Handle(cmd, upper) ?? previousInterceptor?.Invoke(cmd, upper);

            BuildChannelsFromXml(xmlProfilePath);
            RefreshChannelsFromXmlState();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _timer.Tick += (_, _) => Update();
            _timer.Start();
        }

        // Convenience overload for standalone use (no shared serial-side instance),
        // e.g. quick testing of the panel in isolation.
        public AwgViewModel(string xmlProfilePath) : this(new InstSimulator(), xmlProfilePath) { }

        // ── Channel detection ───────────────────────────────────────────────────
        private static readonly Regex ChPrefixRegex   = new(@"^(CH\d+):", RegexOptions.IgnoreCase);
        // SOUR1: / SOURCE1: (numbered) and SOUR: / SOURCE: (no number = channel 1 on the AFG1000)
        private static readonly Regex SourNumRegex    = new(@"^(SOUR(?:CE)?)(\d+):", RegexOptions.IgnoreCase);
        private static readonly Regex SourPlainRegex  = new(@"^(SOUR(?:CE)?):", RegexOptions.IgnoreCase);
        // OUTP1:STAT? / OUTP1? / OUTPUT1 ... and the unnumbered OUTP:STAT? / OUTP?
        private static readonly Regex OutpNumRegex    = new(@"^(OUTP(?:UT)?)(\d+)(?=[:?\s]|$)", RegexOptions.IgnoreCase);
        private static readonly Regex OutpPlainRegex  = new(@"^(OUTP(?:UT)?)(?=[:?\s]|$)", RegexOptions.IgnoreCase);

        // Scans the XML command prefixes to discover channels generically.
        private void BuildChannelsFromXml(string xmlProfilePath)
        {
            var doc = XDocument.Load(xmlProfilePath);

            var commands = doc.Descendants("Pair")
                .Select(p => (string?)p.Attribute("command"))
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c!.Trim())
                .ToList();

            // 1) "CHn:" style: all the commands of the channel share one prefix
            var chPrefixes = commands
                .Select(c => ChPrefixRegex.Match(c))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value.ToUpperInvariant())
                .Distinct()
                .OrderBy(p => int.Parse(p.Substring(2)))
                .ToList();

            if (chPrefixes.Count > 0)
            {
                foreach (var prefix in chPrefixes)
                {
                    Channels.Add(new AwgChannel
                    {
                        Name = prefix,
                        Prefix = prefix + ":",
                        OutputQueries = new[] { prefix + ":OUTP?", prefix + ":OUTP:STAT?", prefix + ":OUTPUT?" },
                        LoadQueries = new[] { prefix + ":OUTP:LOAD?", prefix + ":OUTP:IMP?" }
                    });
                }
                return;
            }

            // 2) "SOURn:" + "OUTPn:" style (Tektronix AFG1000): waveform parameters and
            //    output state use two different numbered keywords.
            //    A single-channel model (33120A: FREQ?, OUTP?) has no NUMBERED keyword,
            //    so it never lands here.
            var sources = new SortedDictionary<int, string>();   // channel -> "SOUR1"
            var outputs = new SortedDictionary<int, string>();   // channel -> "OUTP1"

            foreach (var c in commands)
            {
                var ms = SourNumRegex.Match(c);
                if (ms.Success) sources.TryAdd(int.Parse(ms.Groups[2].Value), ms.Groups[1].Value.ToUpperInvariant() + ms.Groups[2].Value);

                var mo = OutpNumRegex.Match(c);
                if (mo.Success) outputs.TryAdd(int.Parse(mo.Groups[2].Value), mo.Groups[1].Value.ToUpperInvariant() + mo.Groups[2].Value);
            }

            if (sources.Count > 0 || outputs.Count > 0)
            {
                // The AFG1000 accepts commands without a channel number for channel 1
                // ("SOUR:FREQ", "OUTP:STAT"). Use them for channel 1 if the numbered form is absent.
                if (!sources.ContainsKey(1))
                {
                    var plain = commands.Select(c => SourPlainRegex.Match(c)).FirstOrDefault(m => m.Success);
                    if (plain != null) sources[1] = plain.Groups[1].Value.ToUpperInvariant();
                }
                if (!outputs.ContainsKey(1))
                {
                    var plain = commands.Select(c => OutpPlainRegex.Match(c)).FirstOrDefault(m => m.Success);
                    if (plain != null) outputs[1] = plain.Groups[1].Value.ToUpperInvariant();
                }

                foreach (int n in sources.Keys.Union(outputs.Keys).OrderBy(i => i))
                {
                    string outKeyword = outputs.TryGetValue(n, out var o) ? o : "OUTP" + n;
                    Channels.Add(new AwgChannel
                    {
                        Name = "CH" + n,
                        Prefix = sources.TryGetValue(n, out var s) ? s + ":" : "",
                        OutputQueries = new[] { outKeyword + ":STAT?", outKeyword + "?", outKeyword + ":STATE?" },
                        LoadQueries = new[] { outKeyword + ":LOAD?", outKeyword + ":IMP?", outKeyword + ":IMPEDANCE?" }
                    });
                }
                return;
            }

            // 3) single implicit channel, no prefix
            Channels.Add(new AwgChannel { Name = "OUT1", Prefix = "" });
        }

        // Reads back current values from the simulator so the UI reflects whatever
        // was just set remotely — using whichever query syntax this model's XML
        // actually defines. Fields with no matching query in the XML keep their
        // last value (or, for OutputOn, default to "always on" like the 33120A).
        private void RefreshChannelsFromXmlState()
        {
            ArbMemoryText = _arb.Enabled || _arb.ObserveAfg ? _arb.MemoryText() : "";
            foreach (var ch in Channels)
            {
                TryQuery(ch.Prefix, new[] { "FUNC?", "FUNCTION?" }, v => ApplyFunction(ch, v));
                if (_arb.UserActive) { ch.Shape = WaveShape.Arb; ch.ArbName = _arb.Selected; }   // FUNC:SHAPE USER already sent
                ch.ArbPoints = ch.Shape == WaveShape.Arb ? _arb.GetPoints(ch.ArbName) : null;
                ch.ArbInfo = ch.Shape == WaveShape.Arb
                    ? _arb.Describe(ch.ArbName) + (ch.ArbPoints == null && !ArbMemory.BuiltInNames.Contains(ArbMemory.Canonical(ch.ArbName)) ? " — no data (flat line)" : "")
                    : "";
                TryQuery(ch.Prefix, new[] { "FREQ?", "FREQUENCY?" }, v => ch.Frequency = ParseD(v, ch.Frequency));
                TryQuery(ch.Prefix, new[] { "VOLT?", "VOLTAGE?" }, v => ch.Amplitude = ParseD(v, ch.Amplitude));
                TryQuery(ch.Prefix, new[] { "VOLT:OFFS?", "VOLTAGE:OFFSET?" }, v => ch.Offset = ParseD(v, ch.Offset));

                TryQueryAny(ch.LoadQueries, v => ch.LoadOhms = ParseLoad(v, ch.LoadOhms));

                if (!TryQueryAny(ch.OutputQueries, v => ch.OutputOn = IsOn(v)))
                    ch.OutputOn = true; // no output-enable command in this XML -> always on
            }
        }

        // Tries each candidate query suffix (behind the channel prefix) in order and applies the
        // first one the loaded XML actually defines. Returns false if none of them exist.
        private bool TryQuery(string prefix, string[] candidateSuffixes, Action<string> apply) =>
            TryQueryAny(candidateSuffixes.Select(s => prefix + s), apply);

        // Same, with complete query strings.
        private bool TryQueryAny(IEnumerable<string> queries, Action<string> apply)
        {
            foreach (var query in queries)
            {
                if (!_sim.HasQuery(query)) continue;

                var resp = _sim.GetFullResponse(query).Text;
                if (string.IsNullOrWhiteSpace(resp)) continue;

                apply(resp.Trim());
                return true;
            }
            return false;
        }

        // Leading number of a reply. The AFG1000 plugin sends "1VPP" / "0DEG" and the simulator
        // stores the text as received, so a trailing unit must not make the parse fail.
        private static readonly Regex NumberPrefixRegex =
            new(@"^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?", RegexOptions.Compiled);

        private static double ParseD(string s, double fallback)
        {
            var m = NumberPrefixRegex.Match(s ?? "");
            return m.Success && double.TryParse(m.Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }

        // "50", "5.0E+01", "INF", "MAX" or "9.9E+37" (High-Z). Anything from 1 Mohm up counts as High-Z.
        private static double ParseLoad(string s, double fallback)
        {
            var text = (s ?? "").Trim();
            if (text.StartsWith("INF", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("MAX", StringComparison.OrdinalIgnoreCase))
                return double.PositiveInfinity;

            double v = ParseD(text, double.NaN);
            if (double.IsNaN(v)) return fallback;
            return v >= 1e6 ? double.PositiveInfinity : Math.Max(v, 1);
        }

        // "1" (33120A, AFG1000) or "ON" (other models)
        private static bool IsOn(string s) =>
            s == "1" || s.Equals("ON", StringComparison.OrdinalIgnoreCase);

        // FUNC? answer -> waveform. Basic shapes of both XML profiles (33120A: SIN SQU TRI RAMP NOIS DC USER;
        // AFG1000: SIN SQU PULS RAMP PRN Triangle DC) and the ARB names (built-ins Sinc / NegRamp / ExpRise / ExpDecay /
        // Cardiac, USERn, EMEM, VOLATILE, or a stored file name). "USER" = the waveform chosen with FUNC:USER name.
        private void ApplyFunction(AwgChannel ch, string response)
        {
            string u = response.Trim().Trim('"', '\'').ToUpperInvariant();

            WaveShape? basic = u switch
            {
                "SIN" or "SINE" or "SINUSOID" => WaveShape.Sine,
                "SQUARE" or "SQU" or "PULS" or "PULSE" => WaveShape.Square,
                "TRIANGLE" or "TRI" => WaveShape.Triangle,
                "RAMP" => WaveShape.Sawtooth,
                "NOISE" or "NOIS" or "PRN" => WaveShape.Noise,
                "DC" => WaveShape.Dc,
                _ => null
            };

            if (basic != null) { ch.Shape = basic.Value; ch.ArbName = ""; return; }

            if (u == "USER" || u == "ARB") { ch.Shape = WaveShape.Arb; ch.ArbName = _arb.Selected; return; }

            if (_arb.IsKnownName(u)) { ch.Shape = WaveShape.Arb; ch.ArbName = ArbMemory.Canonical(u); return; }

            ch.Shape = WaveShape.Sine;          // unknown answer: same fallback as before
            ch.ArbName = "";
        }

        /// <summary>Smallest 1-2-5 volts/division that keeps a waveform reaching maxExcursion volts from the
        /// centre line inside the +-DivisionsY/2 divisions of the screen (5 percent margin).</summary>
        private static double ChooseVoltsPerDiv(double maxExcursion)
        {
            if (maxExcursion < 1e-3) return 1.0;            // nothing to draw: default 1 V/div

            double needed = maxExcursion / ((DivisionsY / 2.0) * 0.95);
            double decade = Math.Pow(10, Math.Floor(Math.Log10(needed)));
            foreach (double step in new[] { 1.0, 2.0, 5.0, 10.0 })
                if (step * decade >= needed) return step * decade;
            return 10 * decade;
        }

        private void Update()
        {
            // Re-read state on every tick (not just after HandleScpiCommand) so
            // changes made via the serial/com0com path — which talks to the same
            // shared InstSimulator but never goes through HandleScpiCommand — are
            // reflected here too, regardless of which transport issued the command.
            RefreshChannelsFromXmlState();

            _phase += 0.1;
            foreach (var ch in Channels)
            {
                // Amplitude is the SCPI VOLT value: peak-to-peak on the 33120A and the AFG, so peak = Amplitude / 2.
                // The actual output depends on the programmed load vs. the load really connected.
                double peak = Math.Abs(ch.ActualAmplitude) / 2;
                ch.VoltsPerDiv = ChooseVoltsPerDiv(Math.Abs(ch.ActualOffset) + peak);
                double pxPerVolt = (H / DivisionsY) / ch.VoltsPerDiv;

                var pts = new PointCollection();
                if (ch.OutputOn && !ch.Fault)
                {
                    for (int i = 0; i < 150; i++)
                    {
                        double angle = 2 * Math.PI * 2 * i / 150.0 + _phase;
                        double v = ch.Shape switch
                        {
                            WaveShape.Sine => Math.Sin(angle),
                            WaveShape.Square => Math.Sign(Math.Sin(angle)),
                            WaveShape.Triangle => (2 / Math.PI) * Math.Asin(Math.Sin(angle)),
                            WaveShape.Sawtooth => 2 * (angle / (2 * Math.PI) - Math.Floor(angle / (2 * Math.PI) + 0.5)),
                            WaveShape.Noise => _rng.NextDouble() * 2 - 1,
                            WaveShape.Arb => ch.ArbAt(angle / (2 * Math.PI)),
                            _ => 0
                        };
                        double x = i / 150.0 * W;
                        // Real amplitude and offset on the graticule: 1 division = VoltsPerDiv.
                        double y = Math.Clamp(H / 2 - (v * peak + ch.ActualOffset) * pxPerVolt, 0, H);
                        pts.Add(new Point(x, y));
                    }
                }
                ch.Preview = pts;
            }
        }
    }
}
