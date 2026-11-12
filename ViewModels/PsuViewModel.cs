using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using System.Xml.Linq;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    public class PsuChannel : ViewModelBase, ILiveSignalSource, DutViewModel.IResistiveLoadTarget
    {
        public string Name { get; set; } = "OUT1";

        // Command prefix for this channel as found in the XML, e.g. "CH1:".
        // Empty for single-output instruments (e.g. the E3644A), whose commands
        // are global: VOLT, CURR, OUTP, with no channel prefix.
        public string Prefix { get; set; } = "";

        private double _setVoltage;
        public double SetVoltage { get => _setVoltage; set => SetField(ref _setVoltage, value); }

        private double _setCurrentLimit;
        public double SetCurrentLimit { get => _setCurrentLimit; set => SetField(ref _setCurrentLimit, value); }

        // Simulator-only extension so CV/CC transitions are demonstrable when a DUT
        // profile explicitly configures a real resistive load (via a future profile's
        // SIM:...LOAD query — see PsuViewModel.RefreshAll). Not part of the E3644A's
        // real SCPI surface. Defaults to open-circuit (no load connected), which is the
        // correct assumption for anything measuring voltage without drawing current —
        // a DMM, a scope probe, an unconnected output — so ReadoutVoltage always equals
        // the exact SetVoltage setpoint until a profile says otherwise.
        private double _loadResistance = 1_000_000.0;
        public double LoadResistance { get => _loadResistance; set => SetField(ref _loadResistance, value); }

        private bool _outputOn;
        public bool OutputOn { get => _outputOn; set => SetField(ref _outputOn, value); }

        private double _readoutVoltage;
        public double ReadoutVoltage { get => _readoutVoltage; set => SetField(ref _readoutVoltage, value); }

        private double _readoutCurrent;
        public double ReadoutCurrent { get => _readoutCurrent; set => SetField(ref _readoutCurrent, value); }

        private string _mode = "OFF";
        public string Mode { get => _mode; set => SetField(ref _mode, value); }

        private bool _fault;
        public bool Fault { get => _fault; set => SetField(ref _fault, value); }

        // ILiveSignalSource: matches this channel's own regulated-output readouts,
        // so a DMM/Scope probing this channel sees exactly what the panel shows.
        public double Voltage => ReadoutVoltage;
        public double Current => ReadoutCurrent;
        public bool IsLive => OutputOn && !Fault;

        // Ohm's-law CV/CC model, same math as before: recomputes ReadoutVoltage/
        // ReadoutCurrent/Mode from the programmed setpoints and simulated load.
        public void Refresh()
        {
            if (!OutputOn || Fault)
            {
                ReadoutVoltage = 0;
                ReadoutCurrent = 0;
                Mode = Fault ? "TRIP" : "OFF";
                return;
            }

            double currentIfCV = SetVoltage / Math.Max(LoadResistance, 0.01);
            if (currentIfCV <= SetCurrentLimit)
            {
                ReadoutVoltage = SetVoltage;
                ReadoutCurrent = currentIfCV;
                Mode = "CV";
            }
            else
            {
                ReadoutCurrent = SetCurrentLimit;
                ReadoutVoltage = SetCurrentLimit * LoadResistance;
                Mode = "CC";
            }
        }
    }

    /// <summary>
    /// Fully SCPI-driven simulated power supply. Every command it understands comes
    /// from the loaded XML (Keysight_E3644A.xml or whatever model is configured) via
    /// InstSimulator. Channels are auto-detected from "CHn:" command prefixes, same as
    /// the AWG; single-output instruments (like the E3644A) get one implicit channel.
    /// The XML's MEAS:VOLT?/MEAS:CURR? are raw {RAND} (no load model), so this
    /// ViewModel computes CV/CC readouts locally from VOLT/CURR/simulated load and
    /// pushes them back into the shared simulator via OverrideQueryValue, so a driver
    /// querying MEAS:VOLT?/MEAS:CURR? over the serial port sees the same numbers shown
    /// here — not independent random noise.
    /// </summary>
    public class PsuViewModel : ViewModelBase
    {
        private readonly DispatcherTimer _timer;
        private readonly InstSimulator _sim;

        public string ModelName => _sim.ModelName;
        public string Port => _sim.DefaultPort ?? "";

        // Exposed so the same instrument's serial-side host can reuse this exact
        // instance instead of loading the XML into a second, diverging InstSimulator.
        public InstSimulator Simulator => _sim;

        public ObservableCollection<PsuChannel> Channels { get; } = new();

        public RelayCommand InjectFaultCommand { get; }
        public RelayCommand ClearFaultCommand { get; }

        public PsuViewModel(InstSimulator sharedSimulator, string xmlProfilePath)
        {
            _sim = sharedSimulator;

            InjectFaultCommand = new RelayCommand(ch => { if (ch is PsuChannel c) c.Fault = true; });
            ClearFaultCommand = new RelayCommand(ch => { if (ch is PsuChannel c) c.Fault = false; });

            if (_sim.ModelName == "Unknown")
                _sim.LoadConfig(xmlProfilePath);

            BuildChannelsFromXml(xmlProfilePath);

            // Multi-output profiles that declare <Channels> (e.g. Rigol DP821: INST CH1/CH2):
            // the router maps the real "current channel" SCPI onto the CHn: state in the XML.
            // Single-output profiles have no <Channels>, so this does nothing for them.
            MultiChannelRouter.TryAttach(_sim, xmlProfilePath);

            RefreshAll();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += (_, _) => RefreshAll();
            _timer.Start();
        }

        // Convenience overload for standalone use (no shared serial-side instance).
        public PsuViewModel(string xmlProfilePath) : this(new InstSimulator(), xmlProfilePath) { }

        private void BuildChannelsFromXml(string xmlProfilePath)
        {
            var doc = XDocument.Load(xmlProfilePath);
            var prefixRegex = new Regex(@"^(CH\d+):", RegexOptions.IgnoreCase);

            var prefixes = doc.Descendants("Pair")
                .Select(p => (string?)p.Attribute("command"))
                .Where(c => c != null)
                .Select(c => prefixRegex.Match(c!))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value.ToUpperInvariant())
                .Distinct()
                .OrderBy(p => p)
                .ToList();

            if (prefixes.Count == 0)
                prefixes.Add(""); // single implicit channel, no prefix

            foreach (var prefix in prefixes)
            {
                Channels.Add(new PsuChannel
                {
                    Name = prefix == "" ? "OUT1" : prefix,
                    Prefix = prefix == "" ? "" : prefix + ":"
                });
            }
        }

        private void RefreshAll()
        {
            foreach (var ch in Channels)
            {
                if (TryQuery(ch.Prefix + "VOLT?", out var v)) ch.SetVoltage = ParseD(v, ch.SetVoltage);
                if (TryQuery(ch.Prefix + "CURR?", out var i)) ch.SetCurrentLimit = ParseD(i, ch.SetCurrentLimit);
                if (TryQuery(ch.Prefix + "OUTP?", out var o)) ch.OutputOn = IsOn(o);

                // Picked up automatically only if a profile ever defines it.
                if (TryQuery($"SIM:{ch.Prefix}LOAD?", out var load))
                    ch.LoadResistance = ParseD(load, ch.LoadResistance);

                ch.Refresh();

                PushMeasuredOverride(ch.Prefix + "MEAS:VOLT?", ch.ReadoutVoltage.ToString("F3"));
                PushMeasuredOverride(ch.Prefix + "MEAS:CURR?", ch.ReadoutCurrent.ToString("F4"));
                PushMeasuredOverride(ch.Prefix + "MEAS:POW?", (ch.ReadoutVoltage * ch.ReadoutCurrent).ToString("F4"));
                PushMeasuredOverride(ch.Prefix + "OUTP:MODE?", ch.Mode == "CC" ? "CC" : "CV");
            }
        }

        private void PushMeasuredOverride(string query, string value)
        {
            if (_sim.HasQuery(query))
                _sim.OverrideQueryValue(query, value);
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

        // "1" (E3644A, Tektronix PWS4000) or "ON" (Rigol DP800 series)
        private static bool IsOn(string s) =>
            s == "1" || s.Equals("ON", StringComparison.OrdinalIgnoreCase);

        private static double ParseD(string s, double fallback) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }
}
