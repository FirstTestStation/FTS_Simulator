using System;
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
    public class ScopeChannel : ViewModelBase
    {
        public string Name { get; set; } = "CH1";

        // Channel id as it appears in the XML, e.g. "CH1" — used to build both the
        // "CH1:SCA?" style commands and the "SEL:CH1?" selection query.
        public string Id { get; set; } = "CH1";

        public Brush TraceColor { get; set; } = Brushes.Yellow;

        private bool _enabled = true;
        public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }

        // The virtual "probe cable": null = nothing physically connected to this
        // input, same as an open BNC on a real scope. Set via ScopeViewModel.Connect
        // to point at any ILiveSignalSource — an AwgChannel draws its real waveform
        // (see UpdateTraces), any other source draws a flat line at its live Voltage.
        private ILiveSignalSource? _probe;
        public ILiveSignalSource? Probe { get => _probe; set => SetField(ref _probe, value); }

        // No fake waveform: a real scope has no SCPI command for "what signal is on
        // the probe" (that's physically wired in), so this simulator never invents one.
        // An enabled channel with no source draws a flat line at its offset — the same
        // thing a real scope shows on an open/unconnected input.

        private double _offset = 0; // Volts (converted from CH:POS, which is in divisions)
        public double Offset { get => _offset; set => SetField(ref _offset, value); }

        private double _voltsPerDiv = 1.0;
        public double VoltsPerDiv { get => _voltsPerDiv; set => SetField(ref _voltsPerDiv, value); }

        private PointCollection _points = new();
        public PointCollection Points { get => _points; set => SetField(ref _points, value); }
    }

    /// <summary>
    /// Fully SCPI-driven simulated oscilloscope. Channel enable, vertical scale/position,
    /// horizontal (timebase) scale and run/stop state all come from the loaded XML via
    /// InstSimulator — swapping the XML file supports a different scope, no code change.
    /// Channels are auto-detected from "CHn:" command prefixes. There is no synthetic
    /// waveform of its own: a real scope's SCPI has no command for "what signal is on
    /// the probe" (that's physically wired in). An enabled channel with nothing plugged
    /// in (Probe == null) traces a flat line, same as a real scope's open input. Call
    /// Connect() to simulate plugging an AwgChannel's output into a channel — the scope
    /// then draws that source's real signal through its own timebase/vertical scaling.
    /// </summary>
    public class ScopeViewModel : ViewModelBase
    {
        private readonly DispatcherTimer _timer;
        private readonly Random _rng = new();
        private readonly InstSimulator _sim;
        private double _phase;

        public string ModelName => _sim.ModelName;
        public string Port => _sim.DefaultPort ?? "";

        // Exposed so the same instrument's serial-side host can reuse this exact
        // instance instead of loading the XML into a second, diverging InstSimulator.
        public InstSimulator Simulator => _sim;

        public ObservableCollection<ScopeChannel> Channels { get; } = new();

        private double _timePerDiv = 0.001; // seconds/div (10 div across the screen)
        public double TimePerDiv { get => _timePerDiv; private set => SetField(ref _timePerDiv, value); }

        private bool _running = true;
        public bool Running { get => _running; private set => SetField(ref _running, value); }

        private bool _fault;
        public bool Fault
        {
            get => _fault;
            private set
            {
                if (!SetField(ref _fault, value)) return;
                // Force the immediate measurement to overrange while faulted, same
                // pattern used for the DMM's Fault -> MEAS?/VAL? override.
                _sim.OverrideQueryValue("MEASU:IMM:VAL?", value ? "9.9E+37" : null);
            }
        }

        public const double PlotWidth = 260;
        public const double PlotHeight = 120;
        public const int SampleCount = 300;

        public RelayCommand InjectFaultCommand { get; }
        public RelayCommand ClearFaultCommand { get; }

        public ScopeViewModel(InstSimulator sharedSimulator, string xmlProfilePath)
        {
            _sim = sharedSimulator;

            InjectFaultCommand = new RelayCommand(_ => Fault = true);
            ClearFaultCommand = new RelayCommand(_ => Fault = false);

            if (_sim.ModelName == "Unknown")
                _sim.LoadConfig(xmlProfilePath);

            BuildChannelsFromXml(xmlProfilePath);
            RefreshAll();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _timer.Tick += (_, _) => UpdateTraces();
            _timer.Start();
        }

        // Convenience overload for standalone use (no shared serial-side instance).
        public ScopeViewModel(string xmlProfilePath) : this(new InstSimulator(), xmlProfilePath) { }

        /// <summary>
        /// Simulates plugging a probe cable from any live signal source into this
        /// scope channel — an AwgChannel draws its real waveform (see UpdateTraces),
        /// any other ILiveSignalSource (PSU, eventually DAC/Digital IO...) draws a
        /// flat line at its live Voltage, same as a real scope on a DC-coupled input.
        /// Nothing is inferred automatically — like a real bench, two instruments
        /// sitting side by side don't affect each other until a cable actually links
        /// them. Pass null (or call Disconnect) to unplug.
        /// </summary>
        public void Connect(string scopeChannelId, ILiveSignalSource? source)
        {
            var ch = Channels.FirstOrDefault(c => c.Id == scopeChannelId);
            if (ch != null) ch.Probe = source;
        }

        public void Disconnect(string scopeChannelId) => Connect(scopeChannelId, null);

        private void BuildChannelsFromXml(string xmlProfilePath)
        {
            var doc = XDocument.Load(xmlProfilePath);
            var prefixRegex = new Regex(@"^(CH\d+):", RegexOptions.IgnoreCase);

            var ids = doc.Descendants("Pair")
                .Select(p => (string?)p.Attribute("command"))
                .Where(c => c != null)
                .Select(c => prefixRegex.Match(c!))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value.ToUpperInvariant())
                .Distinct()
                .OrderBy(p => p)
                .ToList();

            if (ids.Count == 0)
                ids.Add("CH1"); // always draw at least one trace

            var palette = new[] { Brushes.Yellow, Brushes.Cyan, Brushes.Magenta, Brushes.LimeGreen };

            for (int i = 0; i < ids.Count; i++)
            {
                Channels.Add(new ScopeChannel
                {
                    Name = ids[i],
                    Id = ids[i],
                    TraceColor = palette[i % palette.Length]
                });
            }
        }

        private void RefreshAll()
        {
            if (TryQuery("HOR:SCA?", out var hor)) TimePerDiv = ParseD(hor, TimePerDiv);
            if (TryQuery("ACQ:STATE?", out var acq)) Running = acq == "1";

            foreach (var ch in Channels)
            {
                if (TryQuery($"SEL:{ch.Id}?", out var sel)) ch.Enabled = sel == "1";
                if (TryQuery($"{ch.Id}:SCA?", out var sca)) ch.VoltsPerDiv = ParseD(sca, ch.VoltsPerDiv);

                // CH:POS is in divisions on a real scope; convert to volts for drawing.
                if (TryQuery($"{ch.Id}:POS?", out var pos))
                    ch.Offset = ParseD(pos, 0) * ch.VoltsPerDiv;
            }
        }

        private bool TryQuery(string query, out string value)
        {
            value = "";
            if (!_sim.HasQuery(query)) return false;

            var resp = _sim.GetFullResponse(query).Text;
            if (string.IsNullOrWhiteSpace(resp)) return false;

            value = resp.Trim();
            return true;
        }

        private static double ParseD(string s, double fallback) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

        // A probe reached through a bank/relay hub (DutViewModel.HubLiveSignalSource)
        // is a generic ILiveSignalSource wrapper, not the real AwgChannel/etc. object
        // — "src is AwgChannel" below would silently miss it and draw a flat line
        // instead of the actual waveform. Unwrap via ILiveSignalProxy first so the
        // concrete-type checks see the real source, same as a direct (non-hub) probe.
        private static ILiveSignalSource? Unwrap(ILiveSignalSource? src) =>
            (src as ILiveSignalProxy)?.Resolve() ?? src;

        private void UpdateTraces()
        {
            RefreshAll();
            if (!Running) return;
            _phase += 0.15;

            foreach (var ch in Channels)
            {
                var pts = new PointCollection();
                var src = Unwrap(ch.Probe);

                if (ch.Enabled && !Fault && src is AwgChannel awg && awg.IsLive)
                {
                    // A probe is plugged into a live AWG channel: draw its actual
                    // signal, scaled by this scope's own timebase/vertical settings —
                    // exactly what a real scope does with a real probe connected.
                    double totalTime = TimePerDiv * 10;
                    for (int i = 0; i < SampleCount; i++)
                    {
                        double t = (double)i / SampleCount * totalTime;
                        double angle = 2 * Math.PI * awg.Frequency * t + _phase;
                        double v = awg.Shape switch
                        {
                            WaveShape.Sine => awg.Amplitude * Math.Sin(angle),
                            WaveShape.Square => awg.Amplitude * Math.Sign(Math.Sin(angle)),
                            WaveShape.Triangle => awg.Amplitude * (2 / Math.PI) * Math.Asin(Math.Sin(angle)),
                            WaveShape.Sawtooth => awg.Amplitude * (2 * (angle / (2 * Math.PI) - Math.Floor(angle / (2 * Math.PI) + 0.5))),
                            WaveShape.Noise => (_rng.NextDouble() * 2 - 1) * awg.Amplitude,
                            _ => 0
                        } + awg.Offset + ch.Offset;

                        double x = i / (double)SampleCount * PlotWidth;
                        double y = PlotHeight / 2 - (v / ch.VoltsPerDiv) * (PlotHeight / 10);
                        pts.Add(new Point(x, y));
                    }

                    // Also push the probe's amplitude into whatever real SCPI
                    // measurement query this channel exposes, so a real master
                    // querying the scope sees the same coupled value shown here —
                    // not just a cosmetic WPF trace with nothing behind it.
                    PushMeasurementOverride(ch, awg);
                }
                else if (ch.Enabled && !Fault && src != null && src.IsLive)
                {
                    // A probe is plugged into a live source with no waveform of its
                    // own (PSU, eventually DAC/Digital IO...): draw a flat line at its
                    // live Voltage, same as a real scope on a DC-coupled input.
                    double v = src.Voltage + ch.Offset;
                    double y = PlotHeight / 2 - (v / ch.VoltsPerDiv) * (PlotHeight / 10);
                    pts.Add(new Point(0, y));
                    pts.Add(new Point(PlotWidth, y));

                    PushGenericMeasurementOverride(ch, v);
                }
                else if (ch.Enabled && !Fault)
                {
                    // No probe connected (or source off/faulted): flat line at
                    // this channel's own offset, same as a real scope's open input.
                    double y = PlotHeight / 2 - (ch.Offset / ch.VoltsPerDiv) * (PlotHeight / 10);
                    pts.Add(new Point(0, y));
                    pts.Add(new Point(PlotWidth, y));

                    ClearMeasurementOverride(ch);
                }
                ch.Points = pts;
            }

            RefreshImmediateMeasurement();
        }

        // Per-channel measurement queries (e.g. "MEASU:CH1:VAL?"), for scope models
        // that expose one per channel — harmless no-ops on models like this one that
        // only have the single global MEASU:IMM slot (see RefreshImmediateMeasurement).
        private void PushMeasurementOverride(ScopeChannel ch, AwgChannel src)
        {
            string amplitude = src.Amplitude.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            if (_sim.HasQuery($"MEASU:{ch.Id}:VAL?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:VAL?", amplitude);

            string frequency = src.Frequency.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            if (_sim.HasQuery($"MEASU:{ch.Id}:FREQ?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:FREQ?", frequency);
        }

        private void ClearMeasurementOverride(ScopeChannel ch)
        {
            if (_sim.HasQuery($"MEASU:{ch.Id}:VAL?")) _sim.OverrideQueryValue($"MEASU:{ch.Id}:VAL?", null);
            if (_sim.HasQuery($"MEASU:{ch.Id}:FREQ?")) _sim.OverrideQueryValue($"MEASU:{ch.Id}:FREQ?", null);
        }

        // Same idea as PushMeasurementOverride, for a source with no waveform of its
        // own (PSU, eventually DAC/Digital IO...): only a VAL? override makes sense —
        // any stale FREQ? override from a previous AWG probe is cleared instead, since
        // a DC-like source has no frequency to report.
        private void PushGenericMeasurementOverride(ScopeChannel ch, double value)
        {
            string formatted = value.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            if (_sim.HasQuery($"MEASU:{ch.Id}:VAL?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:VAL?", formatted);
            if (_sim.HasQuery($"MEASU:{ch.Id}:FREQ?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:FREQ?", null);
        }

        /// <summary>
        /// The scope's single "immediate measurement" slot (MEASU:IMM:SOU/TYP/VAL?/
        /// UNI?) is global, not per-channel: the real master selects a channel via SOU
        /// and a measurement kind via TYP, then always queries the same VAL?/UNI?. This
        /// reads that live SOU/TYP state so VAL?/UNI? report the right quantity for the
        /// right channel, instead of always being overwritten with whichever connected
        /// channel happened to be processed last in the per-channel trace loop above.
        /// Only Frequency vs. everything-else (treated as a voltage-like reading) is
        /// distinguished for now — enough for AWG (real frequency) and any other
        /// ILiveSignalSource (no frequency of its own, so FREQuency mode reads 0 Hz,
        /// same as a real scope with nothing periodic to trigger on).
        /// </summary>
        private void RefreshImmediateMeasurement()
        {
            if (Fault) return; // Scope.Fault already forces MEASU:IMM:VAL? to overrange.

            string sou = TryQuery("MEASU:IMM:SOU?", out var souVal) ? souVal.Trim() : "";
            var ch = Channels.FirstOrDefault(c => string.Equals(c.Id, sou, StringComparison.OrdinalIgnoreCase));
            bool isFrequencyType = TryQuery("MEASU:IMM:TYP?", out var typVal)
                && typVal.Trim().StartsWith("FREQ", StringComparison.OrdinalIgnoreCase);

            var src = Unwrap(ch?.Probe);

            if (ch != null && ch.Enabled && src is AwgChannel awg && awg.IsLive)
                SetImmediateMeasurement(isFrequencyType ? awg.Frequency : awg.Amplitude, isFrequencyType ? "Hz" : "V");
            else if (ch != null && ch.Enabled && src != null && src.IsLive)
                SetImmediateMeasurement(isFrequencyType ? 0 : src.Voltage, isFrequencyType ? "Hz" : "V");
            else if (isFrequencyType)
                // No live/periodic signal on this channel (open input, disconnected
                // relay, etc.) — a real scope can't measure a frequency with nothing
                // to trigger on and reports 0 Hz, not an error or a stale reading.
                SetImmediateMeasurement(0, "Hz");
            else
                // Voltage-type query with nothing connected: fall back to the XML
                // default (floating-input noise), same as an open BNC on a real scope.
                ClearImmediateMeasurement();
        }

        private void SetImmediateMeasurement(double value, string unit)
        {
            if (_sim.HasQuery("MEASU:IMM:VAL?"))
                _sim.OverrideQueryValue("MEASU:IMM:VAL?", value.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
            if (_sim.HasQuery("MEASU:IMM:UNI?"))
                _sim.OverrideQueryValue("MEASU:IMM:UNI?", unit);
        }

        private void ClearImmediateMeasurement()
        {
            if (_sim.HasQuery("MEASU:IMM:VAL?")) _sim.OverrideQueryValue("MEASU:IMM:VAL?", null);
            if (_sim.HasQuery("MEASU:IMM:UNI?")) _sim.OverrideQueryValue("MEASU:IMM:UNI?", null);
        }
    }
}
