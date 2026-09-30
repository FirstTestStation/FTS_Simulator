using System;
using System.Windows.Threading;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    public enum DmmFunction { VDC, VAC, ADC, Resistance, Continuity, Frequency }

    /// <summary>
    /// Fully SCPI-driven simulated multimeter. Every command it understands comes from
    /// the loaded XML (Fluke_8808A.xml or whatever model is configured) via InstSimulator
    /// — swapping the XML file is enough to support a different DMM, no code change.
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

        private DmmFunction _function = DmmFunction.VDC;
        public DmmFunction Function
        {
            get => _function;
            private set { if (SetField(ref _function, value)) OnPropertyChanged(nameof(Unit)); }
        }

        // Secondary display's function (FUNC2?/VDC2/etc.) — independent selection
        // from the primary display, but both read the same physical input leads
        // (Probe/CurrentProbe): no DVM_H2/DVM_I2 pin exists in the wiring, matching
        // how this DMM's real dual-display mode derives two readings from one input
        // rather than exposing two separate probe terminals.
        private DmmFunction _function2 = DmmFunction.VDC;
        public DmmFunction Function2
        {
            get => _function2;
            private set => SetField(ref _function2, value);
        }

        private double _measured;
        public double Measured { get => _measured; private set => SetField(ref _measured, value); }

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

        public string Unit => Function switch
        {
            DmmFunction.VDC or DmmFunction.VAC => "V",
            DmmFunction.ADC => "A",
            DmmFunction.Resistance => "\u03a9",
            DmmFunction.Frequency => "Hz",
            DmmFunction.Continuity => "",
            _ => ""
        };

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

            // Live-computed at the exact moment MEAS?/VAL?/MEAS1? is queried, not on
            // the 300ms UI refresh timer below — a fast automated test sequence (set a
            // digital bit -> measure, both within milliseconds) can easily outrun that
            // timer, same reasoning as AnalogAdc's OverrideQueryProvider in
            // DutViewModel.ApplyWires. Returning null falls through to this DMM's own
            // XML-driven answer, same as the old "not probed" branch below did.
            _sim.OverrideQueryProvider("MEAS?", ComputeProbeReading);
            _sim.OverrideQueryProvider("VAL?", ComputeProbeReading);
            _sim.OverrideQueryProvider("MEAS1?", ComputeProbeReading);
            _sim.OverrideQueryProvider("MEAS2?", ComputeProbeReading2);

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
        private string? ComputeProbeReading()
        {
            if (Fault) return "9.9E+37";

            // Voltage/Resistance/etc. always read the H (Probe) terminal. Current
            // (ADC) reads a dedicated CurrentProbe (DVM_I) if one is wired, falling
            // back to Probe itself so a single "PSU+ -> DMM+"-style wire still works
            // for both functions, same as before DVM_I existed.
            ILiveSignalSource? currentSource = CurrentProbe ?? Probe;
            ILiveSignalSource? voltageSource = Probe;

            bool useCurrent = Function == DmmFunction.ADC && currentSource != null && currentSource.IsLive;
            bool useVoltage = Function != DmmFunction.ADC && voltageSource != null && voltageSource.IsLive;
            if (!useCurrent && !useVoltage) return null;

            double probeValue = useCurrent ? currentSource!.Current : voltageSource!.Voltage;
            return probeValue.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Same live-probe reasoning as ComputeProbeReading, for the
        /// secondary display (MEAS2?) — dispatches on Function2 instead of Function,
        /// but reads the same physical Probe/CurrentProbe terminals since this model
        /// has no separate Display-2 leads.</summary>
        private string? ComputeProbeReading2()
        {
            if (Fault) return "9.9E+37";

            ILiveSignalSource? currentSource = CurrentProbe ?? Probe;
            ILiveSignalSource? voltageSource = Probe;

            bool useCurrent = Function2 == DmmFunction.ADC && currentSource != null && currentSource.IsLive;
            bool useVoltage = Function2 != DmmFunction.ADC && voltageSource != null && voltageSource.IsLive;
            if (!useCurrent && !useVoltage) return null;

            double probeValue2 = useCurrent ? currentSource!.Current : voltageSource!.Voltage;
            return probeValue2.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
        }

        // Re-reads current state from the simulator so the panel reflects whatever was
        // set remotely (over serial), using whichever query syntax this model's XML
        // actually defines.
        private void RefreshFromXmlState()
        {
            if (TryQuery("FUNC?", out var func))
                Function = ParseFunc(func);
            if (TryQuery("FUNC2?", out var func2))
                Function2 = ParseFunc(func2);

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
                // Primary display reading — try MEAS? first, VAL? as an alternate mnemonic,
                // MEAS1? as another (this DMM's actual XML-driven query, per its config).
                if (TryQuery("MEAS?", out var meas) || TryQuery("VAL?", out meas) || TryQuery("MEAS1?", out meas))
                    Measured = ParseD(meas, Measured);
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

        private static DmmFunction ParseFunc(string s) => s.ToUpperInvariant() switch
        {
            "VDC" => DmmFunction.VDC,
            "VAC" or "VACDC" => DmmFunction.VAC,
            "ADC" or "AAC" or "AACDC" => DmmFunction.ADC,
            "OHMS" or "RES" => DmmFunction.Resistance,
            "FREQ" => DmmFunction.Frequency,
            "CONT" or "DIODE" => DmmFunction.Continuity,
            _ => DmmFunction.VDC
        };

        private static double ParseD(string s, double fallback) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }
}
