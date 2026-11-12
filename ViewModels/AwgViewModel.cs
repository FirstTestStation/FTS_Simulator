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
    public enum WaveShape { Sine, Square, Triangle, Sawtooth, Noise }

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

        private WaveShape _shape = WaveShape.Sine;
        public WaveShape Shape { get => _shape; set => SetField(ref _shape, value); }

        private double _frequency = 1000;
        public double Frequency { get => _frequency; set => SetField(ref _frequency, value); }

        private double _amplitude = 1.0;
        public double Amplitude { get => _amplitude; set => SetField(ref _amplitude, value); }

        private double _offset = 0;
        public double Offset { get => _offset; set => SetField(ref _offset, value); }

        private bool _outputOn = true;
        public bool OutputOn { get => _outputOn; set => SetField(ref _outputOn, value); }

        private bool _fault;
        public bool Fault { get => _fault; set => SetField(ref _fault, value); }

        private PointCollection _preview = new();
        public PointCollection Preview { get => _preview; set => SetField(ref _preview, value); }

        // ILiveSignalSource: a generic (non-waveform-aware) consumer only gets a
        // scalar peak/offset reading — a real scope drawing this channel's actual
        // waveform (see ScopeViewModel.UpdateTraces) special-cases AwgChannel instead.
        public double Voltage => Amplitude + Offset;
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
        private double _phase;
        public const double W = 280, H = 60;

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
                        OutputQueries = new[] { prefix + ":OUTP?", prefix + ":OUTP:STAT?", prefix + ":OUTPUT?" }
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
                        OutputQueries = new[] { outKeyword + ":STAT?", outKeyword + "?", outKeyword + ":STATE?" }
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
            foreach (var ch in Channels)
            {
                TryQuery(ch.Prefix, new[] { "FUNC?", "FUNCTION?" }, v => ch.Shape = ParseShape(v));
                TryQuery(ch.Prefix, new[] { "FREQ?", "FREQUENCY?" }, v => ch.Frequency = ParseD(v, ch.Frequency));
                TryQuery(ch.Prefix, new[] { "VOLT?", "VOLTAGE?" }, v => ch.Amplitude = ParseD(v, ch.Amplitude));
                TryQuery(ch.Prefix, new[] { "VOLT:OFFS?", "VOLTAGE:OFFSET?" }, v => ch.Offset = ParseD(v, ch.Offset));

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

        // "1" (33120A, AFG1000) or "ON" (other models)
        private static bool IsOn(string s) =>
            s == "1" || s.Equals("ON", StringComparison.OrdinalIgnoreCase);

        private static WaveShape ParseShape(string s) => s.ToUpperInvariant() switch
        {
            "SIN" or "SINE" or "SINUSOID" => WaveShape.Sine,
            "SQUARE" or "SQU" or "PULS" or "PULSE" => WaveShape.Square,
            "TRIANGLE" or "TRI" => WaveShape.Triangle,
            "RAMP" => WaveShape.Sawtooth,
            "NOISE" or "NOIS" or "PRN" => WaveShape.Noise,
            _ => WaveShape.Sine
        };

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
                            _ => 0
                        };
                        double x = i / 150.0 * W;
                        double y = H / 2 - v * (H / 2 - 8);
                        pts.Add(new Point(x, y));
                    }
                }
                ch.Preview = pts;
            }
        }
    }
}
