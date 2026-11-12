using System;
using System.Collections.Generic;
using System.Windows.Threading;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    /// <summary>
    /// Fully SCPI-driven simulated multimeter. Every command it understands comes from
    /// the loaded XML (Fluke_8808A.xml, Keysight_34401A.xml, or whatever model is
    /// configured) via InstSimulator. Both command dialects are understood: Fluke
    /// mnemonics (FUNC?/RANGE1?/RATE?/TRIGGER?/MEAS?) and standard SCPI
    /// (FUNC? "VOLT:DC"/SENS:xxx:RANG?/NPLC?/TRIG:SOUR?/READ?/FETC?).
    /// — swapping the XML file is enough to support a different DMM, no code change:
    /// which queries to poll, how to decode FUNC answers, units and per-function SENSe
    /// prefixes all come from the XML's &lt;Dialect&gt; block (see DmmSimDialect).
    /// Only the fault-injection buttons are manual; everything else is set remotely,
    /// same as the AWG. A PSU channel can be "probed" via Connect() — see Probe below —
    /// in which case Measured reflects that channel's real regulated output instead of
    /// the DMM's own (floating/unconnected) XML-driven state.
    /// </summary>
    public class DmmViewModel : ViewModelBase
    {
        private readonly DispatcherTimer _timer;
        private readonly InstSimulator _sim;

        public string ModelName => _sim.ModelName;
        public string Port => _sim.DefaultPort ?? "";

        // Exposed so the same instrument's serial-side host can reuse this exact
        // instance instead of loading the XML into a second, diverging InstSimulator.
        public InstSimulator Simulator => _sim;

        /// <summary>This model's SCPI dialect, read from the XML's &lt;Dialect&gt; block.</summary>
        public DmmSimDialect Dialect { get; }

        private DmmSimFunc _function = null!; // set in the constructor, once the dialect is loaded
        public DmmSimFunc Function
        {
            get => _function;
            private set { if (SetField(ref _function, value)) OnPropertyChanged(nameof(Unit)); }
        }

        // Secondary display's function (FUNC2?/VDC2/etc.) — independent selection
        // from the primary display, but both read the same physical input leads
        // (Probe/CurrentProbe): no DVM_H2/DVM_I2 pin exists in the wiring, matching
        // how this DMM's real dual-display mode derives two readings from one input
        // rather than exposing two separate probe terminals.
        private DmmSimFunc _function2 = null!;
        public DmmSimFunc Function2
        {
            get => _function2;
            private set { if (SetField(ref _function2, value)) OnPropertyChanged(nameof(Unit2)); }
        }

        /// <summary>Unit of the secondary display's function (Vdc, Hz, ...).</summary>
        public string Unit2 => Function2.Unit;

        // True while the secondary display is on: the model's XML answers FUNC2? with a
        // function the dialect knows. False when the model has no secondary display, or when
        // it was turned off (CLR2) and FUNC2? answers something else (e.g. NONE). The view
        // hides the second readout when false.
        private bool _secondaryActive;
        public bool SecondaryActive { get => _secondaryActive; private set => SetField(ref _secondaryActive, value); }

        // Secondary display reading, same sources as Measured: a live probe first, then the
        // dialect's Measure2 queries (MEAS2? / VAL2? ...).
        private double _measured2;
        public double Measured2
        {
            get => _measured2;
            private set
            {
                if (SetField(ref _measured2, value))
                {
                    OnPropertyChanged(nameof(IsOverload2));
                    OnPropertyChanged(nameof(DisplayText2));
                }
            }
        }

        /// <summary>True when the secondary display reading is an overload (9.9E+37).</summary>
        public bool IsOverload2 => Math.Abs(Measured2) >= OverloadThreshold;

        /// <summary>What the panel shows for the secondary display: OverloadText on overload, else the number.</summary>
        public string DisplayText2 => IsOverload2 ? OverloadText : FormatReading(Measured2);

        // Front-panel settings shown on the display. Raw SCPI answers from the loaded
        // XML; "--" when the model's XML defines none of the candidate queries.
        private string _range = "--";
        public string Range { get => _range; private set => SetField(ref _range, value); }

        private string _speed = "--";
        public string Speed { get => _speed; private set => SetField(ref _speed, value); }

        private string _triggerSource = "--";
        public string TriggerSource { get => _triggerSource; private set => SetField(ref _triggerSource, value); }

        // Value the instrument reports on overload (open ohms input, injected fault): 9.9E+37 on the
        // real meters. Anything at or above this threshold is shown as OverloadText on the panel.
        private const double OverloadThreshold = 9.0E+37;

        /// <summary>Text shown instead of the number on overload ("OL" on the Fluke; another model may use a different text).</summary>
        public string OverloadText { get; set; } = "OL";

        private double _measured;
        public double Measured
        {
            get => _measured;
            private set
            {
                if (SetField(ref _measured, value))
                {
                    OnPropertyChanged(nameof(IsOverload));
                    OnPropertyChanged(nameof(DisplayText));
                }
            }
        }

        /// <summary>True when the primary display reading is an overload (9.9E+37).</summary>
        public bool IsOverload => Math.Abs(Measured) >= OverloadThreshold;

        /// <summary>What the panel shows for the primary display: OverloadText on overload, else the number.
        /// Bind the readout to this instead of Measured.</summary>
        public string DisplayText => IsOverload ? OverloadText : FormatReading(Measured);

        private static string FormatReading(double v) =>
            v.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);

        // Virtual "probe cables" for this DMM's real-world terminals. Probe (H) and
        // CurrentProbe (I) are independently wired and read — a real bench DMM has
        // separate Voltage/Resistance and Current jacks, so two different sources can
        // be probed at once. LoProbe/SenseHiProbe/SenseLoProbe are accepted pin names
        // too (see DmmTerminal/Connect below) but aren't used in the reading yet —
        // this simulator has no differential/lead-resistance model, same single-ended
        // simplification already used for the AWG's +/- pins.
        private ILiveSignalSource? _probe;
        public ILiveSignalSource? Probe { get => _probe; private set => SetField(ref _probe, value); }

        private ILiveSignalSource? _currentProbe;
        public ILiveSignalSource? CurrentProbe { get => _currentProbe; private set => SetField(ref _currentProbe, value); }

        private ILiveSignalSource? _loProbe;
        public ILiveSignalSource? LoProbe { get => _loProbe; private set => SetField(ref _loProbe, value); }

        private ILiveSignalSource? _senseHiProbe;
        public ILiveSignalSource? SenseHiProbe { get => _senseHiProbe; private set => SetField(ref _senseHiProbe, value); }

        private ILiveSignalSource? _senseLoProbe;
        public ILiveSignalSource? SenseLoProbe { get => _senseLoProbe; private set => SetField(ref _senseLoProbe, value); }

        public enum DmmTerminal { VoltageHi, VoltageLo, SenseHi, SenseLo, Current }

        /// <summary>Simulates plugging a lead from any live signal source into one of
        /// this DMM's terminals — VoltageHi ("DVM_H") and Current ("DVM_I") are
        /// independently readable (see RefreshFromXmlState); VoltageLo/SenseHi/SenseLo
        /// are accepted but not yet used in the reading. Pass null to unplug.</summary>
        public void Connect(DmmTerminal terminal, ILiveSignalSource? source)
        {
            switch (terminal)
            {
                case DmmTerminal.VoltageHi: Probe = source; break;
                case DmmTerminal.VoltageLo: LoProbe = source; break;
                case DmmTerminal.SenseHi: SenseHiProbe = source; break;
                case DmmTerminal.SenseLo: SenseLoProbe = source; break;
                case DmmTerminal.Current: CurrentProbe = source; break;
            }
        }

        public void Disconnect(DmmTerminal terminal) => Connect(terminal, null);

        /// <summary>Backward-compatible single-probe API for profiles that just name
        /// "DMM"/"DMM+" — wires the VoltageHi terminal, same as before DVM_* pins
        /// existed.</summary>
        public void Connect(ILiveSignalSource? source) => Connect(DmmTerminal.VoltageHi, source);
        public void Disconnect() => Connect(DmmTerminal.VoltageHi, null);

        private bool _fault;
        public bool Fault
        {
            get => _fault;
            private set => SetField(ref _fault, value); // overrange forcing now lives in ComputeProbeReading
        }

        public string Unit => Function.Unit;

        public RelayCommand InjectFaultCommand { get; }
        public RelayCommand ClearFaultCommand { get; }

        // sharedSimulator: the SAME InstSimulator instance used by whatever else talks
        // to this DMM (e.g. the serial/com0com listener). If it hasn't been loaded yet,
        // this constructor loads it; if it's already loaded, it's reused as-is.
        public DmmViewModel(InstSimulator sharedSimulator, string xmlProfilePath)
        {
            _sim = sharedSimulator;

            InjectFaultCommand = new RelayCommand(_ => Fault = true);
            ClearFaultCommand = new RelayCommand(_ => Fault = false);

            if (_sim.ModelName == "Unknown")
                _sim.LoadConfig(xmlProfilePath);

            Dialect = DmmSimDialect.From(_sim);
            _function = _function2 = Dialect.Fallback;

            // Live-computed at the exact moment MEAS?/VAL?/MEAS1? is queried, not on
            // the 300ms UI refresh timer below — a fast automated test sequence (set a
            // digital bit -> measure, both within milliseconds) can easily outrun that
            // timer, same reasoning as AnalogAdc's OverrideQueryProvider in
            // DutViewModel.ApplyWires. Returning null falls through to this DMM's own
            // XML-driven answer, same as the old "not probed" branch below did.
            // Which queries return a reading comes from <Dialect><Queries Measure=... Measure2=...>.
            foreach (var q in Dialect.Measure) _sim.OverrideQueryProvider(q, ComputeProbeReading);
            foreach (var q in Dialect.Measure2) _sim.OverrideQueryProvider(q, ComputeProbeReading2);

            RefreshFromXmlState();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _timer.Tick += (_, _) => Update();
            _timer.Start();
        }

        // Convenience overload for standalone use (no shared serial-side instance).
        public DmmViewModel(string xmlProfilePath) : this(new InstSimulator(), xmlProfilePath) { }

        private void Update() => RefreshFromXmlState();

        /// <summary>Shared by the live query provider (MEAS?/VAL?/MEAS1?, computed
        /// fresh at the instant a master actually queries) and by RefreshFromXmlState
        /// (which still polls this every 300ms purely to keep the UI's Measured
        /// property current — that lag is fine for a human watching the panel, just
        /// not for a fast automated test sequence). Null means "not probed / no
        /// override" — falls through to this DMM's own XML-driven answer.</summary>
        private string? ComputeProbeReading() => ComputeReading(Function);

        /// <summary>Same live-probe reasoning as ComputeProbeReading, for the
        /// secondary display — dispatches on Function2 instead of Function, but reads
        /// the same physical Probe/CurrentProbe terminals since this model has no
        /// separate Display-2 leads.</summary>
        private string? ComputeProbeReading2() => ComputeReading(Function2);

        private string? ComputeReading(DmmSimFunc f)
        {
            if (Fault) return "9.9E+37";

            // Voltage/Resistance/etc. always read the H (Probe) terminal. Current
            // functions read a dedicated CurrentProbe (DVM_I) if one is wired, falling
            // back to Probe itself so a single "PSU+ -> DMM+"-style wire still works
            // for both functions, same as before DVM_I existed.
            ILiveSignalSource? currentSource = CurrentProbe ?? Probe;
            ILiveSignalSource? voltageSource = Probe;

            bool useCurrent = f.IsCurrent && currentSource != null && currentSource.IsLive;
            bool useVoltage = !f.IsCurrent && voltageSource != null && voltageSource.IsLive;
            if (!useCurrent && !useVoltage)
            {
                // Nothing connected. Voltage and current read near zero (floating input noise, the XML's
                // {RAND}), but an OPEN input on the resistance function reads overload on the real meter,
                // never ~0 ohm: without this, a resistance test with limits around 0 passed with no short.
                // Connect a short-circuit source (0 V / 0 A) to the input to get a real 0 ohm reading.
                return f.Unit == "\u03A9" ? "9.9E+37" : null;
            }

            double probeValue = useCurrent ? currentSource!.Current : voltageSource!.Voltage;
            return probeValue.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
        }

        // Re-reads current state from the simulator so the panel reflects whatever was
        // set remotely (over serial), using whichever query syntax this model's XML
        // actually defines.
        private void RefreshFromXmlState()
        {
            if (TryQueryFirst(Dialect.Func, out var func))
                Function = Dialect.Find(func) ?? Dialect.Fallback;
            var secondaryFunc = TryQueryFirst(Dialect.Func2, out var func2) ? Dialect.Find(func2) : null;
            SecondaryActive = secondaryFunc != null;
            if (secondaryFunc != null)
                Function2 = secondaryFunc;

            RefreshSettings();

            string? probeReading = !Fault ? ComputeProbeReading() : null;
            if (probeReading != null)
            {
                // A lead is plugged into a live signal source: read its actual
                // Voltage/Current instead of this DMM's own (floating/unconnected)
                // XML-driven state — same "virtual probe cable" pattern used for
                // Scope<-AWG. The real MEAS?/VAL?/MEAS1? queries already see this same
                // value via ComputeProbeReading's live provider; this just keeps the
                // UI's Measured property in sync for display.
                Measured = ParseD(probeReading, Measured);
            }
            else
            {
                // Primary display reading — first of the dialect's Measure queries that
                // this model's XML actually defines.
                if (TryQueryFirst(Dialect.Measure, out var meas))
                    Measured = ParseD(meas, Measured);
            }

            // Secondary display: same logic with Function2 and the Measure2 queries. Both
            // displays read the same physical input leads (Probe / CurrentProbe).
            if (SecondaryActive)
            {
                string? probeReading2 = !Fault ? ComputeProbeReading2() : null;
                if (probeReading2 != null)
                    Measured2 = ParseD(probeReading2, Measured2);
                else if (TryQueryFirst(Dialect.Measure2, out var meas2))
                    Measured2 = ParseD(meas2, Measured2);
            }
        }

        /// <summary>Updates Range / Speed / TriggerSource from the query templates of the
        /// loaded XML's &lt;Dialect&gt; (per-function SENS:xxx queries or Fluke-style
        /// mnemonics — the XML decides, not this code).</summary>
        private void RefreshSettings()
        {
            TriggerSource = QueryFirst(Dialect.Trigger);

            // Auto-range answers "1" while on; otherwise show the fixed range.
            Range = QueryFirst(DmmSimDialect.Expand(Dialect.AutoRange, Function)) == "1"
                ? "AUTO"
                : QueryFirst(DmmSimDialect.Expand(Dialect.Range, Function));

            string rate = QueryFirst(DmmSimDialect.Expand(Dialect.Rate, Function));
            Speed = rate == "--" ? rate : rate + Dialect.RateSuffix;
        }

        /// <summary>Returns the answer of the first query this model defines, or "--".</summary>
        private string QueryFirst(IEnumerable<string> queries) =>
            TryQueryFirst(queries, out var v) ? v : "--";

        private bool TryQueryFirst(IEnumerable<string> queries, out string value)
        {
            foreach (var q in queries)
                if (TryQuery(q, out value))
                    return true;
            value = "";
            return false;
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
    }
}