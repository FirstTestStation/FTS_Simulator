using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    /// <summary>A live-signal wrapper that stands in for some other, possibly
    /// concretely-typed, ILiveSignalSource (e.g. an AwgChannel reached through a
    /// bank/relay hub — see DutViewModel.HubLiveSignalSource). Consumers that
    /// special-case a concrete source type (ScopeViewModel.UpdateTraces drawing an
    /// AwgChannel's real waveform instead of a flat line) must unwrap via Resolve()
    /// BEFORE doing that type check, or the pattern match silently sees the proxy's
    /// own type instead and falls back to generic/flat behavior.</summary>
    public interface ILiveSignalProxy
    {
        ILiveSignalSource? Resolve();
    }


    public class DutConnection : ViewModelBase
    {
        public string DutLabel { get; set; } = "";
        public SignalRow? Signal { get; set; }
    }

    public class DutFaultSlot : ViewModelBase
    {
        public string Label { get; set; } = "";
        public string SignalName { get; set; } = "";
        public string ForcedValue { get; set; } = "0";
        public string OpenWireFrom { get; set; } = "";
        public string OpenWireTo { get; set; } = "";

        private bool _active;
        public bool Active { get => _active; set => SetField(ref _active, value); }
    }

    /// <summary>
    /// A swappable DUT: its wiring to the InterconnectIO board and its fault
    /// scenarios come entirely from DutProfile.xml — pointing this at a different
    /// file simulates a different DUT, no code change. Connections are resolved
    /// by signal NAME against InterconnectIOViewModel.Signals, so they stay valid
    /// as long as the name exists in SignalMap.xml, regardless of address/pin.
    /// Fault buttons force the target signal's live query via the same
    /// InstSimulator.OverrideQueryValue mechanism used for the DMM/PSU/Scope Fault.
    ///
    /// The DUT can be swapped at runtime from a dropdown: every *.xml file found in
    /// the profiles folder is listed in AvailableProfiles, and selecting one reloads
    /// Connections/Faults from that file.
    ///
    /// A profile can also declare &lt;Wire from="AWG+" to="SCOPE_CH1+"/&gt; entries —
    /// named-pin links between instrument channels, resolved against whichever
    /// Awg/Scope/Dmm/Psu ViewModels this was constructed with (all optional; a Wire
    /// naming an instrument that wasn't passed in is simply skipped, nothing invented).
    /// Applying a Wire calls the target instrument's existing Connect() "virtual probe
    /// cable" method, which both draws the real signal (Scope) and pushes it into the
    /// real SCPI measurement queries (Scope/Dmm), so a real master sees the same
    /// coupled value shown in the UI.
    /// </summary>
    public partial class DutViewModel : ViewModelBase, IDisposable
    {
        private readonly InterconnectIOViewModel _io;
        private readonly AwgViewModel? _awg;
        private readonly ScopeViewModel? _scope;
        private readonly DmmViewModel? _dmm;
        private readonly PsuViewModel? _psu;
        private readonly string _profilesFolder;

        // "to" pins wired by the currently-loaded profile, so LoadProfile can cleanly
        // disconnect them before applying a different DUT's wiring.
        private readonly System.Collections.Generic.List<string> _appliedWireTargets = new();

        // The currently-loaded profile's Wires, kept around so the relay-watch timer
        // below can reapply them without needing LoadProfile to run again.
        private System.Collections.Generic.List<DutWireDef> _currentWires = new();

        // Last-seen closed/open state per relay group (Address, Pole), so the timer
        // only reapplies wiring when something actually changed.
        private readonly System.Collections.Generic.Dictionary<(string? Address, string Pole), bool> _lastRelayClosedStates = new();

        // Last-seen closed/open state per bank channel (Bank, Channel index), and
        // last-seen reverse state per bank, so the timer also reapplies wiring when a
        // relay-channel bank's routing changes — same idea as _lastRelayClosedStates.
        private readonly System.Collections.Generic.Dictionary<(int Bank, int Channel), bool> _lastBankChannelStates = new();
        private readonly System.Collections.Generic.Dictionary<int, bool> _lastBankReversedStates = new();

        // AnalogAdc reader pins (e.g. "ADC0") currently wired to a driver, keyed by
        // the reader's own pin name. Tracked here only so ApplyWires can clear each
        // one's OverrideQueryProvider on unload/reload — the live value itself is
        // computed on demand by the provider registered in ConnectOrBindReader, not
        // pushed from here.
        private readonly System.Collections.Generic.Dictionary<string, (SignalRow Signal, ResolvedPin Driver, string? HubContact)> _analogReaderBindings = new();

        // "DIGITAL:IN:PORTn?" aggregate queries registered by RegisterDigitalPortAggregates
        // below, tracked so the cleanup pass at the top of ApplyWires can clear them the
        // same way _analogReaderBindings' per-bit overrides are cleared.
        private readonly System.Collections.Generic.HashSet<string> _digitalPortAggregateCommands = new(StringComparer.OrdinalIgnoreCase);

        // Relay contacts (RelayPwr) can be opened/closed by a real SCPI master at any
        // time after this profile was loaded — unlike AWG/Scope/Psu/Dmm pins, which
        // this app fully owns, so ApplyWires only needs to run once for them at load
        // time. Polling at the same 150ms cadence as InterconnectIOViewModel's own
        // refresh timer keeps a relay-routed Wire (e.g. AWG -> relay contact -> Scope)
        // in sync with whatever the master last commanded, without requiring the DUT
        // profile to be reselected every time a relay toggles.
        private readonly DispatcherTimer _relayWatchTimer;

        public string DutName { get; private set; } = "DUT";
        public ObservableCollection<DutConnection> Connections { get; } = new();
        public ObservableCollection<DutFaultSlot> Faults { get; } = new();

        // Every *.xml profile found in the profiles folder, shown in a dropdown.
        public ObservableCollection<string> AvailableProfiles { get; } = new();

        // Status of the currently loaded XML only - overwritten on each load, not
        // a history. Bound to a TextBlock on the right side of DutView.xaml.
        private string? _profileStatusMessage;
        public string? ProfileStatusMessage
        {
            get => _profileStatusMessage;
            private set => SetField(ref _profileStatusMessage, value);
        }

        private string? _selectedProfile;
        public string? SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                if (!SetField(ref _selectedProfile, value) || string.IsNullOrEmpty(value))
                    return;

                try
                {
                    LoadProfile(Path.Combine(_profilesFolder, value));
                }
                catch (Exception ex)
                {
                    // A malformed profile (bad XML, missing file, etc.) must not crash
                    // the app or leave the ComboBox binding desynced from
                    // _selectedProfile - revert to whatever was loaded before and
                    // log the error instead (MessageBox isn't reliably seen - e.g.
                    // popped behind the main window, or the app running headless).
                    string logMsg = $"[DutProfile] Failed to load '{value}': {ex.Message}";
                    Console.WriteLine(logMsg);
                    LogToFile(logMsg);
                    AddLogMessage(logMsg);
                    LogSink?.Invoke("DUT", "ERR", logMsg);
                    _selectedProfile = _lastSuccessfulProfile;
                    OnPropertyChanged(nameof(SelectedProfile));
                    return;
                }

                _lastSuccessfulProfile = value;
                SaveLastProfile(value);
                AddLogMessage($"[DutProfile] Loaded '{value}' OK ({Connections.Count} connections, {Faults.Count} faults, {_currentWires.Count} wires, {_devices.Count} devices)");
                LogSink?.Invoke("DUT", "SYS", $"DUT profile in use: {value} ({Connections.Count} connections, {Faults.Count} faults, {_currentWires.Count} wires, {_devices.Count} devices)");
            }
        }

        // Last profile filename that loaded without throwing - restored into
        // SelectedProfile if a later selection fails, so the ComboBox always
        // reflects a profile that's actually applied.
        private string? _lastSuccessfulProfile;

        // Name of the last DUT profile that loaded, kept next to the exe so the next start (or a
        // simulator restart) comes back on the same profile instead of the first one in the list.
        private static string LastProfileFile => Path.Combine(AppContext.BaseDirectory, "LastDutProfile.txt");

        private static void SaveLastProfile(string profile)
        {
            try { File.WriteAllText(LastProfileFile, profile); }
            catch { /* read-only folder: the simulator just starts on the first profile next time */ }
        }

        // The remembered profile, only if it is still in the profiles folder.
        private string? ReadLastProfile()
        {
            try
            {
                string name = File.ReadAllText(LastProfileFile).Trim();
                return AvailableProfiles.FirstOrDefault(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Appends a timestamped line to DutProfile_errors.log in the
        /// profiles folder. Best-effort - a logging failure must never throw back
        /// into SelectedProfile's setter.</summary>
        private void LogToFile(string message)
        {
            try
            {
                string logPath = Path.Combine(_profilesFolder, "DutProfile_errors.log");
                File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DutProfile] LogToFile failed: {ex.Message}");
            }
        }

        /// <summary>Overwrites ProfileStatusMessage with the current load result -
        /// this reflects only the XML that's loaded right now, not a history.</summary>
        private void AddLogMessage(string message)
        {
            ProfileStatusMessage = $"{DateTime.Now:HH:mm:ss} {message}";
        }

        // Writes a line to the main SCPI log (instrument, direction, text). Set by MainViewModel.
        public Action<string, string, string>? LogSink { get; set; }

        public RelayCommand ToggleFaultCommand { get; }

        /// <param name="dutProfilePathOrFolder">
        /// Either a single DutProfile.xml file (kept for backward compatibility — its
        /// sibling *.xml files in the same folder are still discovered and listed in
        /// AvailableProfiles, with this one preselected), or a folder containing
        /// several DutProfile*.xml files, in which case the first one found is loaded.
        /// </param>
        /// <param name="awg">Optional — needed only if a loaded profile's &lt;Wire&gt;
        /// entries reference "AWG..." pins.</param>
        /// <param name="scope">Optional — needed only for "SCOPE..." pins.</param>
        /// <param name="dmm">Optional — needed only for "DMM..." pins.</param>
        /// <param name="psu">Optional — needed only for "PSU..." pins.</param>
        public DutViewModel(InterconnectIOViewModel io, string dutProfilePathOrFolder,
            AwgViewModel? awg = null, ScopeViewModel? scope = null,
            DmmViewModel? dmm = null, PsuViewModel? psu = null)
        {
            _io = io;
            _io.Simulator.CommandInterceptor = InterceptBusCommand; // simulated DUT bus devices (I2C/SPI/Serial)
            _awg = awg;
            _scope = scope;
            _dmm = dmm;
            _psu = psu;
            ToggleFaultCommand = new RelayCommand(f => { if (f is DutFaultSlot slot) ToggleFault(slot); });

            bool isSingleFile = File.Exists(dutProfilePathOrFolder);
            _profilesFolder = isSingleFile
                ? Path.GetDirectoryName(dutProfilePathOrFolder) ?? "."
                : dutProfilePathOrFolder;

            RefreshAvailableProfiles();

            string? initial = isSingleFile
                ? Path.GetFileName(dutProfilePathOrFolder)
                : ReadLastProfile() ?? AvailableProfiles.FirstOrDefault();

            if (initial != null)
                SelectedProfile = initial; // triggers LoadProfile via the setter above

            // The remembered profile may have become unreadable: fall back to the first one.
            if (!isSingleFile && _lastSuccessfulProfile == null && AvailableProfiles.FirstOrDefault() is string first && first != initial)
                SelectedProfile = first;

            _relayWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _relayWatchTimer.Tick += (_, _) => RefreshRelayWiringIfChanged();
            _relayWatchTimer.Start();

            // Generic current/power-sense monitor, e.g. an INA219/226-style chip
            // internally wired between "CUR_SENS_H"/"CUR_SENS_L" (SignalMap "Static",
            // no query of their own — like GND/PWR_RES_H/L). Registered once here so
            // it works no matter what a DutProfile wires onto those two pins — a
            // resistor's lead, a relay contact, anything with a live Current/Voltage —
            // not hardcoded to any one profile's topology. Computed fresh at query
            // time (see LiveSourceFor), same reasoning as DmmViewModel's providers:
            // a fast automated test sequence can easily outrun a polling timer.
            // NOTE: registered under "ANALOG:PWR:..." (full form), not "ANA:PWR:..." —
            // InstSimulator's RootAliases rewrites "ANA" to "ANALOG" on every incoming
            // query before checking overrides, but OverrideQueryProvider itself does
            // NOT apply that same normalization at registration time. Registering
            // under the short form here would silently never match, same class of
            // bug as "MEAS1?" needing to be registered as "MEAS?" for DmmViewModel.
            _io.Simulator.OverrideQueryProvider("ANALOG:PWR:VOLT?", () =>
            {
                var h = LiveSourceFor(_curSensHSource);
                return h == null ? "0.0000" : h.Voltage.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            });
            _io.Simulator.OverrideQueryProvider("ANALOG:PWR:SHUNT?", () =>
            {
                var h = LiveSourceFor(_curSensHSource);
                double shuntVolts = (h?.Current ?? 0) * CurSensShuntOhms;
                return (shuntVolts * 1000.0).ToString("F4", System.Globalization.CultureInfo.InvariantCulture); // mV
            });
            _io.Simulator.OverrideQueryProvider("ANALOG:PWR:Ima?", () =>
            {
                var h = LiveSourceFor(_curSensHSource);
                return ((h?.Current ?? 0) * 1000.0).ToString("F4", System.Globalization.CultureInfo.InvariantCulture); // mA
            });
            _io.Simulator.OverrideQueryProvider("ANALOG:PWR:Pmw?", () =>
            {
                var h = LiveSourceFor(_curSensHSource);
                double watts = (h?.Voltage ?? 0) * (h?.Current ?? 0);
                return (watts * 1000.0).ToString("F4", System.Globalization.CultureInfo.InvariantCulture); // mW
            });
        }

        private bool _disposed;

        /// <summary>
        /// Stops the 150ms relay-watch timer and releases whatever this instance
        /// registered on the shared InstSimulator (digital port/net providers,
        /// analog reader providers). MUST be called whenever this DutViewModel is
        /// replaced (profile reload, test-plan restart, etc.) — DispatcherTimer is
        /// NOT garbage-collected while running, so without this the old instance's
        /// timer keeps ticking forever in the background. Every leaked instance
        /// adds another independent 150ms poll of every relay/bank/channel, and
        /// each of those polls takes InstSimulator's _stateLock — the SAME lock
        /// real SCPI command handling needs. Enough leaked instances competing for
        /// that lock is what was causing SCPI reads (e.g. GPIO:IN:...?) to get
        /// progressively slower every time the test was re-run.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _relayWatchTimer.Stop();
            _io.Simulator.CommandInterceptor = null;

            foreach (var cmd in _digitalPortAggregateCommands)
                _io.Simulator.OverrideQueryProvider(cmd, null);
            foreach (var cmd in _digitalNetCommands)
                _io.Simulator.OverrideQueryProvider(cmd, null);
            foreach (var binding in _analogReaderBindings.Values)
                if (!string.IsNullOrEmpty(binding.Signal.GetCommand))
                    _io.Simulator.OverrideQueryProvider(binding.Signal.GetCommand!, null);
        }

        // Physical internal shunt resistor of the InterconnectIO box's current/power
        // monitor circuit, per its own datasheet/measured value — not adjustable via
        // SCPI, same status as the 10Ω PWR_RES load resistor.
        private const double CurSensShuntOhms = 0.1;

        // Whatever pin a profile's <Wire> actually connects to "CUR_SENS_H"/
        // "CUR_SENS_L" — same recording mechanism as _pwrResHSource, reset each
        // ApplyWires run, generic to whatever's wired there (see the ANA:PWR:*
        // providers registered in the constructor above).
        private (string? HubContact, ResolvedPin? Direct) _curSensHSource;
        private (string? HubContact, ResolvedPin? Direct) _curSensLSource;

        /// <summary>Resolves a recorded _pwrResHSource/_curSensHSource/_curSensLSource
        /// tuple to its live ILiveSignalSource right now — re-resolving through
        /// ResolveLiveDriverForContact when it came via a relay/bank hub, so a relay
        /// toggled between profile-load and query time is picked up.</summary>
        private ILiveSignalSource? LiveSourceFor((string? HubContact, ResolvedPin? Direct) state)
        {
            ResolvedPin? resolved = state.HubContact != null
                ? ResolveLiveDriverForContact(state.HubContact)
                : state.Direct;
            return resolved?.Channel as ILiveSignalSource;
        }

        private void RefreshAvailableProfiles()
        {
            AvailableProfiles.Clear();
            if (!Directory.Exists(_profilesFolder)) return;

            foreach (var file in Directory.GetFiles(_profilesFolder, "*.xml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                AvailableProfiles.Add(Path.GetFileName(file));
        }

        private void LoadProfile(string dutProfilePath)
        {
            // Clear any fault still forced by the DUT we're switching away from, so it
            // doesn't leak into the newly selected DUT's signals.
            foreach (var f in Faults.Where(f => f.Active))
            {
                var sig = FindSignal(f.SignalName);
                if (sig?.GetCommand != null)
                    _io.Simulator.OverrideQueryValue(sig.GetCommand, null);
            }

            // The wiring/overrides tied to the OLD profile are fully torn down below
            // by ApplyWires, but the instrument's own raw register memory — digital
            // port levels and directions in particular — is separate simulated
            // "hardware" state that ApplyWires never touches (a real interconnect
            // box doesn't forget its output register just because you rewired what's
            // connected to it). Left alone, values and directions left over from
            // whatever test last ran on the OLD profile (e.g. PORT0 all-output with
            // RESET held high) silently carry into the NEW profile and make it look
            // broken until the whole program is restarted. Reset it explicitly here
            // instead, as if the instrument had just been power-cycled.
            _io.Simulator.ResetRuntimeState();

            Connections.Clear();
            Faults.Clear();

            var profile = DutProfileLoader.Load(dutProfilePath);
            DutName = profile.Name;
            OnPropertyChanged(nameof(DutName));

            foreach (var c in profile.Connections)
            {
                Connections.Add(new DutConnection
                {
                    DutLabel = c.DutLabel,
                    Signal = FindSignal(c.SignalName)
                });
            }

            foreach (var f in profile.Faults)
            {
                Faults.Add(new DutFaultSlot
                {
                    Label = f.Label,
                    SignalName = f.SignalName,
                    ForcedValue = f.ForcedValue,
                    OpenWireFrom = f.OpenWireFrom,
                    OpenWireTo = f.OpenWireTo
                });
            }

            LoadDevices(dutProfilePath); // must run before ApplyWires so device nodes resolve as pins

            ApplyWires(profile.Wires);

            _currentWires = profile.Wires;
            _lastRelayClosedStates.Clear();
            foreach (var group in GetRelayGroups())
                _lastRelayClosedStates[(group.Address, group.Pole)] = IsRelayGroupClosed(group.Common);

            _lastBankChannelStates.Clear();
            _lastBankReversedStates.Clear();
            foreach (var bank in _io.RelayBanks)
            {
                _lastBankReversedStates[bank.Bank] = IsBankReversedLive(bank.Bank);
                foreach (var ch in bank.Channels)
                    _lastBankChannelStates[(bank.Bank, ch.Channel)] = IsChannelClosedLive(ch.Channel);
            }
        }

        /// <summary>Logs a warning when a Wire endpoint's pin name didn't resolve to
        /// any known instrument channel, relay contact, or DMM terminal — instead of
        /// disappearing without a trace, same "nothing invented" rule as everywhere
        /// else, but now at least visible during development (e.g. a typo'd pin name,
        /// an instrument not passed to this DutViewModel, or a "GND"-style reference
        /// pin that this simulator's single-ended model has no use for).</summary>
        private void WarnIfUnresolved(string pinName, ResolvedPin resolved)
        {
            if (resolved.Channel == null)
                Console.WriteLine($"[DutProfile] Warning: pin '{pinName}' did not resolve to any known instrument, relay contact, or DMM terminal - this Wire endpoint will have no effect.");
        }

        /// <summary>
        /// Adapts a generic SignalMap.xml "Signal" row (e.g. AnalogAdc, AnalogDac) into
        /// the ILiveSignalSource contract, so a named signal that isn't AWG/PSU/relay
        /// can still drive a Scope trace or a DMM reading once wired via a DutProfile
        /// &lt;Wire&gt;. Voltage is read live from the simulator on every access (no
        /// local caching): via the signal's own GetCommand if it has one (e.g.
        /// "ANALOG:ADC0:VOLT?"), or - for a write-only signal like a DAC output with
        /// no GetCommand of its own - a "&lt;root&gt;?" query derived from its
        /// SetCommand. That derivation is a naming convention, confirmed for
        /// ANALOG:DAC:VOLT / ANALOG:DAC:VOLT? in this board's XML — verify it holds
        /// before relying on it for a new write-only signal that doesn't follow the
        /// same "SET cmd" / "SET cmd?" pairing.
        /// IsLive is always true: SignalMap signals have no independent on/off state
        /// of their own the way an AWG/PSU channel does.
        /// </summary>
        private sealed class SignalRowSource : ILiveSignalSource
        {
            private readonly InstSimulator _sim;
            private readonly string? _query;
            private readonly bool _isDigitalLogic;

            public SignalRowSource(InstSimulator sim, SignalRow signal)
            {
                _sim = sim;
                _query = !string.IsNullOrEmpty(signal.GetCommand)
                    ? signal.GetCommand
                    : DeriveQueryFromSetCommand(signal.SetCommand);
                _isDigitalLogic = signal.Kind == "Gpio" || signal.Kind == "DigitalBit";
            }

            public double Voltage
            {
                get
                {
                    if (_query == null || !_sim.HasQuery(_query)) return 0;
                    string text = _sim.GetFullResponse(_query).Text ?? "";
                    bool parsed = double.TryParse(text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double raw);
                    if (!parsed) return 0;
                    if (!_isDigitalLogic) return raw;

                    // GPIO:IN.../DIGITAL:IN... report the raw logic level (0 or 1), not
                    // a voltage. The digital port's actual logic-high level is a fixed
                    // 5V rail (PWR_5V/DIG_PWR_IN) gated by the "5V UUT" output enable —
                    // same SYSTEM:OUTPUT? this app's own "5V UUT" LED reflects
                    // (InterconnectIOViewModel.OutputOn) — not a routed/variable
                    // voltage, so no Wire-graph hub lookup is involved here. Enable off
                    // or query unavailable -> nothing invented -> 0V.
                    const double DigitalRailVoltsWhenOn = 5.0;
                    bool railOn = _sim.HasQuery("SYSTEM:OUTPUT?")
                        && (_sim.GetFullResponse("SYSTEM:OUTPUT?").Text ?? "").Trim() == "1";
                    double result = raw * (railOn ? DigitalRailVoltsWhenOn : 0.0);
                    return result;
                }
            }

            public double Current => 0; // Not modeled for generic SignalMap signals.
            public bool IsLive => true;

            private static string? DeriveQueryFromSetCommand(string? setCommand)
            {
                if (string.IsNullOrEmpty(setCommand)) return null;
                int placeholderIdx = setCommand.IndexOf("{value}", StringComparison.OrdinalIgnoreCase);
                string root = placeholderIdx >= 0 ? setCommand.Substring(0, placeholderIdx).TrimEnd() : setCommand.TrimEnd();
                return root + "?";
            }
        }

        /// <summary>Fixed 0V reference for a "GND"/"Earth" pin (SignalMap kind
        /// "Static"). These are physical ground points with no SCPI query of their
        /// own — unlike PWR_5V/DIG_PWR_IN they're not gated by anything, always 0V —
        /// so a Wire from one just needs a constant source, not SignalRowSource's
        /// query-driven lookup.</summary>
        private sealed class GroundSource : ILiveSignalSource
        {
            public double Voltage => 0;
            public double Current => 0;
            public bool IsLive => true;
        }

        /// <summary>Implemented by any live source that can have a resistive load
        /// pushed onto it so its Current reflects real V/R draw — PsuChannel
        /// (Ohm's-law CV/CC model) and FixedRailSource (idealized rail) both
        /// implement this, so ResistiveLoadCurrentSource.Upstream() can push
        /// PWR_RES's fixed 10Ω generically onto whichever one is actually driving it,
        /// instead of special-casing PsuChannel only.</summary>
        internal interface IResistiveLoadTarget
        {
            double LoadResistance { get; set; }
        }

        /// <summary>Fixed 5V rail for the "PWR_5V" pin (SignalMap "Static", no SCPI
        /// query of its own) — gated by "SYSTEM:OUTPUT?" on the InterconnectIO's own
        /// simulator, the same "5V UUT" output enable the app's own LED reflects
        /// (InterconnectIOViewModel.OutputOn) and that the digital-port logic-high
        /// scaling in SignalRowSource already uses. Output disabled or query
        /// unavailable -> nothing invented -> 0V, not a random/default value.
        /// Idealized (zero-impedance) source: Current is a straight V/LoadResistance,
        /// no CV/CC current-limit modeling like PsuChannel — same "not invented"
        /// default of open-circuit (1MΩ, effectively 0A) until something pushes a
        /// real LoadResistance via IResistiveLoadTarget.</summary>
        private sealed class FixedRailSource : ILiveSignalSource, IResistiveLoadTarget
        {
            private readonly InstSimulator _sim;
            private const double RailVolts = 5.0;
            public FixedRailSource(InstSimulator sim) => _sim = sim;

            public double LoadResistance { get; set; } = 1_000_000.0;

            public double Voltage
            {
                get
                {
                    bool on = _sim.HasQuery("SYSTEM:OUTPUT?")
                        && (_sim.GetFullResponse("SYSTEM:OUTPUT?").Text ?? "").Trim() == "1";
                    return on ? RailVolts : 0;
                }
            }
            public double Current => Voltage / Math.Max(LoadResistance, 0.01);
            public bool IsLive => true;
        }

        /// <summary>Live source for a SignalMap "OC" pin (e.g. "OC1_OUT") — an
        /// open-collector transistor output. IsLive reflects whether it's currently
        /// commanded closed/conducting (ROUTE:STATE:OC? == "1"): only THEN does it
        /// actually drive anything, at ~0V (a saturated transistor pulling its node
        /// to near-ground) — same "not live -> don't override whatever else is on
        /// the node" contract ApplyWires/ResistiveLoadCurrentSource rely on
        /// elsewhere. Commanded open (not conducting) -> high-Z -> IsLive false ->
        /// nothing invented, so a pull-up resistor wired to the same node is free to
        /// win instead.</summary>
        private sealed class OcOutputSource : ILiveSignalSource
        {
            private readonly InstSimulator _sim;
            private readonly string? _query;
            public OcOutputSource(InstSimulator sim, SignalRow signal)
            {
                _sim = sim;
                _query = signal.GetCommand;
            }

            private bool Active => _query != null && _sim.HasQuery(_query)
                && (_sim.GetFullResponse(_query).Text ?? "").Trim() == "1";

            public double Voltage => 0; // Saturated-low when conducting; not meaningful otherwise (see IsLive).
            public double Current => 0; // Not modeled.
            public bool IsLive => Active;
        }

        // ── Instrument-pin wiring (<Wire from="" to=""/>) ──────────────────────

        /// <summary>Disconnects whatever the previous profile wired, then applies
        /// this profile's Wires. A "from" pin that can't be resolved (instrument
        /// not passed to this DutViewModel, or unknown pin name) is silently
        /// skipped — nothing invented, same rule as everywhere else in this app.
        ///
        /// A Wire touching a "hub" pin — a SignalMap "RelayPwr" contact (e.g.
        /// "K1_LP_C1") or a relay-channel bank pin (e.g. "B13_H", "B1_COM_H") — is a
        /// special case: the pin itself isn't an instrument, it's just a name for
        /// where a cable lands on the relay/bank. Whether that value actually reaches
        /// the far side depends on the relay's/bank's own live state, so those wires
        /// are staged and resolved together — see PropagateAll, which resolves each
        /// relay's own C/NC/NO linkage and chains across hub-to-hub Wires bridging
        /// different relays/banks (e.g. "K1_LP_NO1 -> K2_LP_C1"), repeating until
        /// nothing more propagates. Arrow direction doesn't matter for these wires: which
        /// end is the "driver" (Awg/Psu/AnalogDac) vs the "reader" (Scope/Dmm/AnalogAdc)
        /// is decided by instrument kind, not by from/to order — a hub pin has no
        /// inherent direction of its own.
        ///
        /// An AnalogAdc reader (e.g. "ADC0") has no owning instrument with its own
        /// Connect()/refresh loop the way Scope/Dmm do, so its live value is served
        /// via a live-computed query provider instead (see ConnectOrBindReader /
        /// InstSimulator.OverrideQueryProvider) — computed fresh at the moment a
        /// master actually queries it, not on a polling cadence that could otherwise
        /// lag behind a fast automated test sequence (relay close -> DAC set -> ADC
        /// read, all within milliseconds).</summary>
        private void ApplyWires(System.Collections.Generic.List<DutWireDef> wires)
        {
            // Faults that "open" a specific <Wire> (see ToggleFault) remove it
            // entirely from consideration below — as if it were never in the
            // profile. Matched by "to" alone (cuts every wire feeding that pin), or
            // by "to"+"from" together to target one specific wire among several
            // feeding the same pin (fan-in).
            var openFaults = Faults.Where(f => f.Active && !string.IsNullOrEmpty(f.OpenWireTo)).ToList();
            if (openFaults.Count > 0)
            {
                wires = wires.Where(w => !openFaults.Any(f =>
                    string.Equals(f.OpenWireTo, w.To, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(f.OpenWireFrom) || string.Equals(f.OpenWireFrom, w.From, StringComparison.OrdinalIgnoreCase))
                )).ToList();
                foreach (var f in openFaults)
                    System.Diagnostics.Debug.WriteLine(
                        $"[DIAG] ApplyWires: fault '{f.Label}' active -> wire(s) to '{f.OpenWireTo}'" +
                        (string.IsNullOrEmpty(f.OpenWireFrom) ? "" : $" from '{f.OpenWireFrom}'") + " excluded");
            }

            _effectiveWires = wires; // wires left after open-wire faults; bus devices check connectivity against these

            // Nothing is disconnected or unregistered up front: this runs on the UI thread
            // (150ms relay-watch tick) while the SCPI thread may be mid-read (DMM MEAS1?,
            // ADC/DIGITAL queries). A probe or provider removed here would answer with an
            // open/floating value until it is put back. Everything is re-connected /
            // re-registered IN PLACE below; only what is no longer wired is released at the end.
            var previousTargets = _appliedWireTargets.ToList();
            _appliedWireTargets.Clear();

            var previousCommands = CollectRegisteredCommands();
            _analogReaderBindings.Clear();
            _digitalPortAggregateCommands.Clear();
            _digitalNetCommands.Clear();

            var contactDrivers = new System.Collections.Generic.Dictionary<string, ResolvedPin>(StringComparer.OrdinalIgnoreCase);
            var contactReaders = new System.Collections.Generic.List<(string Contact, string ReaderPin)>();
            var directWires = new System.Collections.Generic.List<DutWireDef>();
            var hubLinks = new System.Collections.Generic.List<(string A, string B)>();

            foreach (var w in wires)
            {
                var a = ResolvePin(w.From);
                var b = ResolvePin(w.To);
                WarnIfUnresolved(w.From, a);
                WarnIfUnresolved(w.To, b);

                // "Hub" pins (RelayContact, BankPin) carry no value of their own —
                // what's actually connected through them depends on live relay/bank
                // state, resolved below by PropagateRelayContacts/PropagateBankBuses.
                bool aIsHub = a.Kind == "RelayContact" || a.Kind == "BankPin";
                bool bIsHub = b.Kind == "RelayContact" || b.Kind == "BankPin";

                if (!aIsHub && !bIsHub)
                {
                    directWires.Add(w);
                    continue;
                }

                if (aIsHub && !bIsHub)
                {
                    if (IsDriverKind(b.Kind)) contactDrivers[w.From] = b;
                    else if (IsReaderKind(b.Kind)) contactReaders.Add((w.From, w.To));
                }
                else if (bIsHub && !aIsHub)
                {
                    if (IsDriverKind(a.Kind)) contactDrivers[w.To] = a;
                    else if (IsReaderKind(a.Kind)) contactReaders.Add((w.To, w.From));
                }
                else
                {
                    // Both ends are hubs. Same relay/bank: its own physical linkage
                    // already expresses this (see PropagateRelayContacts/
                    // PropagateBankBuses), so an explicit Wire is redundant here.
                    // DIFFERENT relays/banks (e.g. "K1_LP_NO1 -> K2_LP_C1", chaining
                    // one relay's contact into another's common — see PropagateAll)
                    // is a genuine bridge: record it so a driver reaching either side
                    // can flow through to the other once that side's own relay/bank
                    // state allows it.
                    hubLinks.Add((w.From, w.To));
                }
            }

            // Snapshot before propagation: which external pin is directly wired to
            // each hub, straight from the profile's <Wire> graph, independent of
            // relay/bank state. Doesn't need recomputing when a relay toggles - only
            // when the profile's Wires themselves change - so AnalogAdc providers can
            // re-run just the propagation step fresh at query time (see
            // ResolveLiveDriverForContact) instead of relying on the slower polled
            // ApplyWires re-run to notice a relay/bank state change first.
            _staticHubDrivers = new System.Collections.Generic.Dictionary<string, ResolvedPin>(contactDrivers, StringComparer.OrdinalIgnoreCase);
            _staticHubLinks = hubLinks;

            PropagateAll(contactDrivers, hubLinks);

            // Reset the bookkeeping BEFORE any wire (direct or hub) records into it,
            // otherwise direct wires (e.g. PWR_RES_L -> CUR_SENS_H) are wiped right after being recorded.
            _pwrResHSource = default;
            _pwrResLDriverSource = default;
            _curSensHSource = default;
            _curSensLSource = default;

            foreach (var w in directWires)
            {
                var source = ResolvePin(w.From);
                // A Wire between two terminals of the same DMM (e.g. DVM_H -> DVM_L) is a short
                // circuit across its input: feed both terminals a 0 V / 0 A live source so the
                // DMM reads 0 (0 ohm on the resistance function) instead of overload (9.9E+37).
                var shortTarget = ResolvePin(w.To);
                if (source.Kind == "Dmm" && shortTarget.Kind == "Dmm" && source.Channel is DmmViewModel shortDmm)
                {
                    var shortSource = new GroundSource();
                    shortDmm.Connect(source.Terminal, shortSource);
                    shortDmm.Connect(shortTarget.Terminal, shortSource);
                    _appliedWireTargets.Add(w.From);
                    _appliedWireTargets.Add(w.To);
                    continue;
                }

                bool connected = source.Channel != null && ConnectOrBindReader(w.To, source);

                if (connected)
                {
                    _appliedWireTargets.Add(w.To);
                    continue;
                }

                // Direct (non-hub) Wires are written as plain pin-to-pin pairs in the
                // profile, with no hub to disambiguate direction the way aIsHub/bIsHub
                // does above for relay/bank contacts — so, like a real cable, a Wire
                // should read the same regardless of which end is listed first. Try
                // the reverse before giving up on this Wire entirely: whichever end
                // actually resolves to a live driver becomes the source. Only reached
                // when the forward attempt found no live source on w.From, or w.To
                // wasn't a kind ConnectOrBindReader recognizes as a reader/bookkeeping
                // target at all — so this can't silently override a correct forward
                // match (that already "continue"d above).
                var reverseSource = ResolvePin(w.To);
                if (reverseSource.Channel != null && ConnectOrBindReader(w.From, reverseSource))
                    _appliedWireTargets.Add(w.From);
            }

            // PWR_RES_H/CUR_SENS_H/CUR_SENS_L only need bookkeeping (who feeds them),
            // not an immediately-resolved driver — their value is always looked up
            // lazily via ResolveLiveDriverForContact at read time (see LiveSourceFor).
            // Record them unconditionally, even if contactDrivers[contact] isn't
            // populated yet (e.g. the relay feeding them is still open at this
            // ApplyWires run) — otherwise a relay that only closes later in the test
            // would never get picked up at all, since the gated loop below skips any
            // entry with no driver resolved THIS EARLY.
            // Reset right before re-recording (not at the top) so the window where these
            // sources are empty is as short as possible for a concurrent SCPI read.

            foreach (var (contact, readerPin) in contactReaders)
            {
                if (string.Equals(readerPin, "PWR_RES_H", StringComparison.OrdinalIgnoreCase))
                    _pwrResHSource = (contact, null);
                else if (string.Equals(readerPin, "PWR_RES_L", StringComparison.OrdinalIgnoreCase))
                    _pwrResLDriverSource = (contact, null);
                else if (string.Equals(readerPin, "CUR_SENS_H", StringComparison.OrdinalIgnoreCase))
                    _curSensHSource = (contact, null);
                else if (string.Equals(readerPin, "CUR_SENS_L", StringComparison.OrdinalIgnoreCase))
                    _curSensLSource = (contact, null);
            }

            // AnalogAdc/Dmm/Scope readers wired through a hub (bank/relay contact)
            // are, once registered, ALREADY fully live — the AnalogAdc provider and
            // the Dmm/Scope HubLiveSignalSource proxy both call
            // ResolveLiveDriverForContact fresh on every actual read (see
            // ConnectOrBindReader/HubLiveSignalSource) and simply ignore the
            // "source" ResolvedPin passed in here when hubContact is set. The only
            // thing this loop was gating on was whether contactDrivers[contact]
            // happened to resolve AT THIS ApplyWires PASS — but a hub-fed reader's
            // registration must not depend on that any more than PWR_RES_H/L's
            // bookkeeping above does: a bank channel that only closes LATER in the
            // test (after this ApplyWires run, and possibly never observed by the
            // 150ms relay-watch timer if a test Delay step blocks the UI thread for
            // its whole duration — see RefreshRelayWiringIfChanged) must still end
            // up with its provider registered NOW, so the live lookup inside it has
            // something to be called on once the channel does close. Register
            // unconditionally; "driver" is a placeholder default(ResolvedPin) since
            // the hub-based path never touches it.
            foreach (var (contact, readerPin) in contactReaders)
            {
                if (ConnectOrBindReader(readerPin, default, contact))
                    _appliedWireTargets.Add(readerPin);
            }

            BindLogicDevices();
            RegisterDigitalPortAggregates();
            RegisterBidirectionalDigitalNets(wires);
            RegisterLogicProviders(); // last, so a device-driven port bit is not overridden by a generic provider

            // Release only what this pass did NOT re-connect / re-register. Compared without the
            // trailing '+'/'-' because "DMM+" and "DMM-" resolve to the same probe terminal.
            // The '-' side of a bare Scope/Dmm pin is reference-only (see ConnectOrBindReader): it
            // never connects anything, so it must neither keep its '+' partner alive (otherwise an
            // open-wire fault on e.g. SCOPE_CH1+ is ignored because "GND -> SCOPE_CH1-" is still
            // applied) nor be released on its own.
            static string Bare(string pin) => pin.Trim().TrimEnd('+', '-');
            static bool IsReferenceSide(string pin) => pin.TrimEnd().EndsWith("-", StringComparison.Ordinal);
            foreach (var to in previousTargets)
            {
                if (IsReferenceSide(to)) continue;
                bool stillApplied = _appliedWireTargets.Any(n =>
                    !IsReferenceSide(n) &&
                    string.Equals(Bare(n), Bare(to), StringComparison.OrdinalIgnoreCase));
                if (!stillApplied)
                    DisconnectPin(to);
            }

            var currentCommands = CollectRegisteredCommands();
            foreach (var cmd in previousCommands)
                if (!currentCommands.Contains(cmd))
                    _io.Simulator.OverrideQueryProvider(cmd, null);
        }

        /// <summary>Every query command ApplyWires currently has a provider registered on
        /// (analog reader bits, DIGITAL:IN:PORTn? aggregates, bidirectional/logic nets).</summary>
        private System.Collections.Generic.HashSet<string> CollectRegisteredCommands() =>
            new(_analogReaderBindings.Values.Select(b => b.Signal.GetCommand)
                    .Where(c => !string.IsNullOrEmpty(c)).Select(c => c!)
                    .Concat(_digitalPortAggregateCommands)
                    .Concat(_digitalNetCommands),
                StringComparer.OrdinalIgnoreCase);

        // Tracks the DIGITAL:IN:PORTn:BITm?/GPIO:IN:DEVICEn:GPx? commands currently
        // overridden by RegisterBidirectionalDigitalNets, so they can be cleanly
        // unregistered on the next ApplyWires run (see the top of ApplyWires).
        private readonly System.Collections.Generic.List<string> _digitalNetCommands = new System.Collections.Generic.List<string>();

        /// <summary>
        /// Ties every Wire between two digital pins ("Gpio" DUT pins like PM1_IO0
        /// and "DigitalBit" InterconnectIO port bits like PR0_0) into an UNDIRECTED
        /// net — from/to in the profile only documents intent, it does not decide
        /// who drives. At each query, whichever InterconnectIO port bit on the net
        /// is CURRENTLY set to OUTPUT (DIGITAL:DIRECTION:PORTn:BITm? == "1") wins as
        /// the net's driver; if none is, the DUT's own Gpio pin is treated as the
        /// driver (SignalMap.xml has no direction command for "Gpio" rows, so it's
        /// the only sensible default). This lets one DutProfile cover a GPIO tested
        /// in every direction (Port0 out/Port1 in, Port1 out/Port0 in, DUT driving
        /// both ports in, ...) instead of needing a different static Wire direction
        /// per test phase.
        ///
        /// Uses InstSimulator.GetRawQueryValue rather than GetFullResponse/HasQuery
        /// for every value this method itself needs, since GetFullResponse would
        /// re-enter the very override this method is registering (infinite
        /// recursion) once more than one net member shares a query answered here.
        ///
        /// ASSUMPTION to verify against real hardware: DIGITAL:DIRECTION bit "1"
        /// means OUTPUT. Flip the comparison below if your board's convention is
        /// the opposite.
        ///
        /// If more than one port bit on a net is set to OUTPUT at the same time,
        /// that's a real bus-contention condition (two drivers fighting over one
        /// wire) — logged via Debug.WriteLine rather than silently resolved, since
        /// it's usually a genuine test/profile bug worth catching, not something to
        /// paper over with an arbitrary pick.
        /// </summary>
        private void RegisterBidirectionalDigitalNets(System.Collections.Generic.List<DutWireDef> wires)
        {
            var parent = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string Find(string x)
            {
                if (!parent.ContainsKey(x)) parent[x] = x;
                while (!string.Equals(parent[x], x, StringComparison.OrdinalIgnoreCase))
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }
            void Union(string a, string b)
            {
                string ra = Find(a), rb = Find(b);
                if (!string.Equals(ra, rb, StringComparison.OrdinalIgnoreCase)) parent[ra] = rb;
            }

            const double LogicHighThreshold = 2.5;

            var members = new System.Collections.Generic.Dictionary<string, SignalRow>(StringComparer.OrdinalIgnoreCase);
            var netHubs = new System.Collections.Generic.List<string>(); // relay contacts wired to a digital pin

            foreach (var w in wires)
            {
                var a = ResolvePin(w.From);
                var b = ResolvePin(w.To);
                bool aDig = (a.Kind == "Gpio" || a.Kind == "DigitalBit") && a.Signal != null;
                bool bDig = (b.Kind == "Gpio" || b.Kind == "DigitalBit") && b.Signal != null;

                // A digital pin wired to a relay contact (e.g. PR0_6 -> K1_LP_C1) shares
                // that contact's node, so two digital pins on the same contact belong
                // to the same net (e.g. PR0_6 <-> PR1_6).
                if (aDig && b.Kind == "RelayContact")
                {
                    members[w.From] = a.Signal!;
                    netHubs.Add(w.To);
                    Union(w.From, w.To);
                    continue;
                }
                if (bDig && a.Kind == "RelayContact")
                {
                    members[w.To] = b.Signal!;
                    netHubs.Add(w.From);
                    Union(w.To, w.From);
                    continue;
                }

                if (!aDig || !bDig) continue; // only digital<->digital wires (direct or via a relay contact) form a bidirectional net here

                members[w.From] = a.Signal!;
                members[w.To] = b.Signal!;
                Union(w.From, w.To);
            }

            var nets = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<(string Name, SignalRow Signal)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in members)
            {
                string root = Find(kv.Key);
                if (!nets.TryGetValue(root, out var list))
                    nets[root] = list = new System.Collections.Generic.List<(string, SignalRow)>();
                list.Add((kv.Key, kv.Value));
            }

            foreach (var (root, net) in nets)
            {
                if (net.Count < 2) continue;

                var hubsOfNet = netHubs
                    .Where(h => string.Equals(Find(h), root, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var portMembers = net.Where(m => m.Signal.Kind == "DigitalBit").ToList();
                var dutMembers = net.Where(m => m.Signal.Kind == "Gpio").ToList();
                string netDescription = string.Join(", ", net.Select(n => n.Name));

                // Last contention state already reported for this net, so the warning is
                // logged once per change instead of on every single query.
                string lastContention = "";

                Func<string?> resolveNet = () =>
                {
                    var outputDrivers = new System.Collections.Generic.List<(string Name, string Value)>();
                    foreach (var m in portMembers)
                    {
                        if (string.IsNullOrEmpty(m.Signal.GetCommand)) continue;
                        string dirQuery = m.Signal.GetCommand.Replace("DIGITAL:IN:", "DIGITAL:DIRECTION:");
                        string? dir = _io.Simulator.GetRawQueryValue(dirQuery);
                        if ((dir ?? "").Trim() == "1")
                        {
                            string val = (_io.Simulator.GetRawQueryValue(m.Signal.GetCommand) ?? "0").Trim();
                            outputDrivers.Add((m.Name, val));
                        }
                    }

                    string contention = outputDrivers.Count > 1
                        ? string.Join(", ", outputDrivers.Select(d => d.Name))
                        : "";
                    if (contention != lastContention)
                    {
                        lastContention = contention;
                        if (contention.Length > 0)
                            System.Diagnostics.Debug.WriteLine(
                                $"[WARN] Bus contention on digital net ({netDescription}): multiple drivers set to OUTPUT simultaneously: {contention}");
                    }

                    if (outputDrivers.Count > 0)
                        return outputDrivers[0].Value;

                    var dut = dutMembers.FirstOrDefault();
                    if (dut.Signal != null && !string.IsNullOrEmpty(dut.Signal.GetCommand))
                        return _io.Simulator.GetRawQueryValue(dut.Signal.GetCommand) ?? "0";

                    // No port driving and no DUT pin: fall back to what a relay contact
                    // on this net currently carries (e.g. 5V through NO1 when closed).
                    foreach (var hub in hubsOfNet)
                    {
                        if (ResolveLiveDriverForContact(hub)?.Channel is ILiveSignalSource hubLive)
                            return hubLive.Voltage > LogicHighThreshold ? "1" : "0";
                    }

                    return "0";
                };

                foreach (var m in net)
                {
                    if (string.IsNullOrEmpty(m.Signal.GetCommand)) continue;
                    System.Diagnostics.Debug.WriteLine($"[DIAG] Registering bidirectional digital net provider for '{m.Signal.GetCommand}' (net: {netDescription})");
                    _io.Simulator.OverrideQueryProvider(m.Signal.GetCommand, resolveNet);
                    _digitalNetCommands.Add(m.Signal.GetCommand);
                }
            }
        }

        /// <summary>"DIGITAL:IN:PORTn?" (the whole-port read the real test plan
        /// actually uses — see "Read Port 0/1") is a SEPARATE command from the
        /// per-bit "DIGITAL:IN:PORTn:BITm?" registered above, and InstSimulator
        /// normally keeps the two in sync itself by having both addressing styles
        /// read/write the SAME "_patternMemory[DIG_LEVEL:port]" byte (see
        /// InstSimulator.TryHandleDigitalBitCommand's own doc comment). But our
        /// per-bit live override answers "...:BITm?" directly — via
        /// OverrideQueryProvider, which SHORT-CIRCUITS before that shared-byte
        /// engine ever runs — so it never writes the resolved bit back into that
        /// byte, and the whole-port query (reading straight from the byte, since
        /// it's untouched by our per-bit override) never reflects a Wire-driven
        /// bit: it stays at whatever this InstSimulator's own state (0, until an
        /// explicit "DIGITAL:OUT:PORTn ..." sets it) was to begin with. Rather than
        /// reach into InstSimulator's private _patternMemory to push writes into
        /// it, register the SAME kind of live override for the whole-port query
        /// too, computing its 8-bit value fresh from each wired bit's live
        /// driver at query time — any bit this profile does NOT wire is left as
        /// this InstSimulator's own state for that bit, so a partially-wired port
        /// (e.g. only bits 0-5 driven) still reports the other bits correctly.</summary>
        private void RegisterDigitalPortAggregates()
        {
            const double LogicHighThreshold = 2.5;

            var byPort = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<(int Bit, ResolvedPin Driver, string? HubContact)>>();

            foreach (var binding in _analogReaderBindings.Values)
            {
                if (binding.Signal.Kind != "DigitalBit") continue;
                var addr = binding.Signal.Address; // "port:bit", e.g. "0:0", "1:7"
                if (string.IsNullOrEmpty(addr)) continue;
                var parts = addr!.Split(':');
                if (parts.Length != 2 || !int.TryParse(parts[0], out int port) || !int.TryParse(parts[1], out int bit)) continue;

                if (!byPort.TryGetValue(port, out var list))
                    byPort[port] = list = new System.Collections.Generic.List<(int, ResolvedPin, string?)>();
                list.Add((bit, binding.Driver, binding.HubContact));
            }

            // Ports carrying bits driven by a simulated logic device (MC14599B, 74HC138...): no binding above,
            // but the whole-port read must still go through the per-bit providers.
            foreach (int latchPort in LogicBoundPorts())
                if (!byPort.ContainsKey(latchPort))
                    byPort[latchPort] = new System.Collections.Generic.List<(int, ResolvedPin, string?)>();

            foreach (var (port, bits) in byPort)
            {
                string portQuery = $"DIGITAL:IN:PORT{port}?";

                Func<string?> provider = () =>
                {
                    int value = 0;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        var wired = bits.FirstOrDefault(b => b.Bit == bit);
                        string bitQuery = $"DIGITAL:IN:PORT{port}:BIT{bit}?";
                        bool bitHigh;

                        // A bit this profile has configured as OUTPUT (DIGITAL:DIRECTION = 1)
                        // is being DRIVEN by the master, never read from a wired DUT pin — even
                        // if that pin happens to resolve to something (e.g. a device's own
                        // control input, like an MC14599B's WD/CE/WR/RESET, which has no live
                        // signal to read back). Checked first so such a bit always falls through
                        // to its own real value below, regardless of what it's wired to.
                        bool isOutputBit = (_io.Simulator.GetRawQueryValue(
                            $"DIGITAL:DIRECTION:PORT{port}:BIT{bit}?") ?? "").Trim() == "1";

                        // A bit that belongs to a digital net is answered by that net's own
                        // per-bit provider (see RegisterBidirectionalDigitalNets), so a port
                        // bit driven as OUTPUT on the same net is reflected here too.
                        if (!isOutputBit && !_digitalNetCommands.Contains(bitQuery) && (wired.Driver.Channel != null || wired.HubContact != null))
                        {
                            // Wired by this profile: use the live driver, same
                            // resolution as the per-bit override above.
                            ILiveSignalSource? live = wired.HubContact != null
                                ? ResolveLiveDriverForContact(wired.HubContact)?.Channel as ILiveSignalSource
                                : wired.Driver.Channel as ILiveSignalSource;
                            bitHigh = live != null && live.Voltage > LogicHighThreshold;
                        }
                        else
                        {
                            // Not wired by this profile (e.g. an output-direction bit
                            // like PR0_7 driven by the master itself via
                            // DIGITAL:OUT:PORT0:BIT7): read its OWN per-bit query — a
                            // DIFFERENT command key from the one this provider is
                            // answering, so no re-entrant recursion into ourselves —
                            // to preserve whatever InstSimulator's own shared byte
                            // already has for it instead of forcing it to 0.
                            bitHigh = _io.Simulator.HasQuery(bitQuery)
                                && (_io.Simulator.GetFullResponse(bitQuery).Text ?? "").Trim() == "1";
                        }

                        if (bitHigh) value |= (1 << bit);
                    }

                    return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                };

                _io.Simulator.OverrideQueryProvider(portQuery, provider);
                _digitalPortAggregateCommands.Add(portQuery);
            }
        }

        // Populated once per ApplyWires run, before PropagateRelayContacts/
        // PropagateBankBuses mutate a copy of it — see ResolveLiveDriverForContact.
        private System.Collections.Generic.Dictionary<string, ResolvedPin> _staticHubDrivers = new(StringComparer.OrdinalIgnoreCase);

        // Wires from the profile whose BOTH ends are hub contacts on different
        // relays/banks (e.g. "K1_LP_NO1 -> K2_LP_C1") — bridges PropagateAll walks
        // to chain propagation across more than one relay. Same
        // captured-once-per-ApplyWires-run lifetime as _staticHubDrivers, reused by
        // ResolveLiveDriverForContact.
        private System.Collections.Generic.List<(string A, string B)> _staticHubLinks = new();

        // Whatever pin name a profile's <Wire> actually connects to "PWR_RES_H" —
        // recorded in ConnectOrBindReader once that connection succeeds. Lets
        // "PWR_RES_L" (the resistor's other lead) read the SAME live source/current at
        // query time: a two-terminal resistor carries one current through both leads,
        // and this simulator has no separate per-terminal current model, so mirroring
        // is the correct (and only representable) behavior. HubContact is set when
        // PWR_RES_H was fed through a relay/bank hub (e.g. "K1_LP_NO1") — re-resolved
        // fresh via ResolveLiveDriverForContact so a relay toggle is picked up
        // immediately; Direct is set when it was wired straight from a Psu/Awg/etc.
        // pin with no hub in between. Reset at the top of every ApplyWires run.
        private (string? HubContact, ResolvedPin? Direct) _pwrResHSource;

        // Whatever pin name a profile's <Wire> connects INTO "PWR_RES_L" from below
        // (e.g. an open-collector output routed there through a relay, as in the
        // open-collector/pull-up tutorial profiles) — same recording mechanism as
        // _pwrResHSource/_curSensHSource. Distinct from _pwrResHSource: that one
        // tracks what feeds the resistor from ABOVE (for the current-mirror
        // fallback below); this tracks anything actively pulling the node from
        // BELOW, which — while live — should win over that fallback, same as a
        // real open-collector output overpowering a pull-up resistor. Reset at the
        // top of every ApplyWires run.
        private (string? HubContact, ResolvedPin? Direct) _pwrResLDriverSource;

        /// <summary>Live current/voltage on the resistor's bottom lead
        /// ("PWR_RES_L"). Two roles, resolved in priority order:
        /// 1) Anything actively/live driving PWR_RES_L from below (see
        ///    _pwrResLDriverSource) — e.g. a conducting open-collector output — wins,
        ///    same as it would electrically overpower a pull-up resistor.
        /// 2) Otherwise, mirrors whatever's actually driving "PWR_RES_H" right now
        ///    (see _pwrResHSource) — same current flows through both leads of a
        ///    two-terminal resistor. This is the original ammeter-in-series
        ///    behavior (e.g. HPR1 -> PWR_RES_H -> resistor -> PWR_RES_L -> CUR_SENS_H)
        ///    and stays exactly as before when nothing is wired to PWR_RES_L from
        ///    below.
        /// Nothing driving either side yet -> nothing invented -> 0.</summary>
        private sealed class ResistiveLoadCurrentSource : ILiveSignalSource
        {
            private readonly DutViewModel _owner;
            public ResistiveLoadCurrentSource(DutViewModel owner) => _owner = owner;

            // Fixed by the physical hardware (10Ω/10W resistor inside the
            // InterconnectIO box), not settable via SCPI like the SIM:LOAD mechanism.
            private const double FixedLoadResistorOhms = 10.0;

            // Pushed fresh on every access, not once at ApplyWires time: ApplyWires
            // usually runs at profile load, before a test even closes the relay
            // feeding PWR_RES_H — pushing this once there would freeze LoadResistance
            // at whatever the relay's state happened to be at THAT moment (open ->
            // stuck at the default 1MΩ for the rest of the run, only correct on a
            // SECOND profile load after the relay had already been left closed).
            private ILiveSignalSource? Upstream()
            {
                var src = _owner.LiveSourceFor(_owner._pwrResHSource);
                if (src is IResistiveLoadTarget loadTarget)
                    loadTarget.LoadResistance = FixedLoadResistorOhms;
                return src;
            }

            private ILiveSignalSource? LiveLowerDriver()
            {
                var src = _owner.LiveSourceFor(_owner._pwrResLDriverSource);
                return (src != null && src.IsLive) ? src : null;
            }

            public double Voltage => LiveLowerDriver()?.Voltage ?? Upstream()?.Voltage ?? 0;
            public double Current => LiveLowerDriver()?.Current ?? Upstream()?.Current ?? 0;
            public bool IsLive => LiveLowerDriver() != null || (Upstream()?.IsLive ?? false);
        }

        /// <summary>Re-runs the hub-to-driver propagation fresh against CURRENT
        /// relay/bank state, starting from the profile's static (wire-graph-only)
        /// driver bindings captured in _staticHubDrivers. An AnalogAdc reader has no
        /// periodic refresh loop of its own, so without this it would keep whatever
        /// driver was resolved at the last ApplyWires run — which only happens on the
        /// 150ms relay-watch poll — even after a relay/bank toggle makes that stale.
        /// Calling this fresh inside the reader's query provider means its value is
        /// correct at the instant it's queried, no matter how quickly a real test
        /// sequence closes a relay and reads the result afterward.</summary>
        private ResolvedPin? ResolveLiveDriverForContact(string contact)
        {
            var fresh = new System.Collections.Generic.Dictionary<string, ResolvedPin>(_staticHubDrivers, StringComparer.OrdinalIgnoreCase);
            PropagateAll(fresh, _staticHubLinks);
            return fresh.TryGetValue(contact, out var d) ? d : (ResolvedPin?)null;
        }

        /// <summary>Connects a resolved source to a "to" pin, whichever form that
        /// target takes: an AnalogAdc signal (no owning instrument of its own) gets a
        /// live-computed query provider registered on the simulator, so its value is
        /// always read fresh from the source at the moment it's actually queried, not
        /// however stale a periodic push would leave it; anything else goes through
        /// ConnectPin's normal Scope/Dmm virtual-probe mechanism. Shared by both the
        /// direct-wire and hub-resolved (contactReaders) paths so an AnalogAdc target
        /// works the same either way — e.g. a plain "DAC_VOUT -> ADC0" direct wire,
        /// not just one routed through a relay/bank hub.
        ///
        /// hubContact: when this reader was resolved through a relay/bank hub (not a
        /// direct wire), pass that hub's contact name so the provider re-resolves the
        /// CURRENT driver fresh via ResolveLiveDriverForContact on every query — a
        /// direct wire has no such relay-state dependency, so source's own live
        /// Voltage is always already correct as-is.</summary>
        private bool ConnectOrBindReader(string toPinName, ResolvedPin source, string? hubContact = null)
        {
            var to = ResolvePin(toPinName);
            if (to.Kind == "AnalogAdc" && to.Signal != null && !string.IsNullOrEmpty(to.Signal.GetCommand))
            {
                SignalRow signal = to.Signal;
                _analogReaderBindings[toPinName] = (signal, source, hubContact);

                System.Diagnostics.Debug.WriteLine($"[DIAG] Registering provider for '{signal.GetCommand}' (pin '{toPinName}', hubContact='{hubContact ?? "<direct>"}')");

                Func<string?> provider = hubContact != null
                    ? () =>
                    {
                        var resolved = ResolveLiveDriverForContact(hubContact);
                        if (resolved?.Channel is ILiveSignalSource hubLive)
                            return hubLive.Voltage.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
                        return null;
                    }
                : () => (source.Channel is ILiveSignalSource directLive)
                    ? directLive.Voltage.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)
                    : null;

                _io.Simulator.OverrideQueryProvider(signal.GetCommand!, provider);
                return true;
            }

            // DIGITAL:IN:PORTx:BITy? reports a logic level ("0"/"1"), not a voltage —
            // this was simply never handled before (no case for "DigitalBit" existed
            // anywhere in this method or in ConnectPin's fallback), so a Wire like
            // "PM1_IO0 -> PR0_0" silently connected nothing: the port readback always
            // answered from its own static/dynamic memory regardless of the GPIO's
            // actual state. Same live re-resolution contract as the AnalogAdc case
            // above, just thresholding instead of formatting raw volts — a Gpio-kind
            // driver's own Voltage (see SignalRowSource) already encodes its 0/1 state
            // as 0V/5V, gated by the 5V UUT rail (SYSTEM:OUTPUT?), so that rail must be
            // enabled for a "1" to read back as "1" here, same as on the real board.
            // NOTE: for a Wire where BOTH ends are digital (Gpio <-> DigitalBit),
            // this one-directional branch still runs first but is immediately
            // superseded — RegisterBidirectionalDigitalNets (called at the end of
            // ApplyWires) re-registers the same GetCommand with a direction-aware,
            // bidirectional provider. Left in place for any digital wire whose
            // OTHER end isn't itself a Gpio/DigitalBit pin.
            if (to.Kind == "DigitalBit" && to.Signal != null && !string.IsNullOrEmpty(to.Signal.GetCommand))
            {
                SignalRow signal = to.Signal;
                _analogReaderBindings[toPinName] = (signal, source, hubContact);

                System.Diagnostics.Debug.WriteLine($"[DIAG] Registering digital provider for '{signal.GetCommand}' (pin '{toPinName}', hubContact='{hubContact ?? "<direct>"}')");

                const double LogicHighThreshold = 2.5;
                Func<string?> provider2 = hubContact != null
                    ? () =>
                    {
                        var resolved = ResolveLiveDriverForContact(hubContact);
                        return (resolved?.Channel is ILiveSignalSource hubLive)
                            ? (hubLive.Voltage > LogicHighThreshold ? "1" : "0")
                            : null;
                    }
                : () => (source.Channel is ILiveSignalSource directLive)
                    ? (directLive.Voltage > LogicHighThreshold ? "1" : "0")
                    : null;

                _io.Simulator.OverrideQueryProvider(signal.GetCommand!, provider2);
                return true;
            }

            // PWR_RES_H is pure bookkeeping too — no UI object, just record what
            // feeds it. LoadResistance is no longer set here (that was a one-shot
            // effect frozen at ApplyWires time, wrong if the relay closes only later
            // in the test); it's now pushed fresh on every read, in
            // ResistiveLoadCurrentSource.Upstream() below.
            if (string.Equals(toPinName, "PWR_RES_H", StringComparison.OrdinalIgnoreCase))
            {
                _pwrResHSource = hubContact != null ? (hubContact, (ResolvedPin?)null) : (null, source);
                System.Diagnostics.Debug.WriteLine(
                    $"[DIAG] ConnectOrBindReader('{toPinName}'): recorded PWR_RES_H source (hubContact='{hubContact}', direct={source.Channel?.GetType().Name ?? "<null>"})");
                return true;
            }

            // PWR_RES_L is pure bookkeeping too when something is wired INTO it from
            // below (e.g. an open-collector output through a relay) — recorded so
            // ResistiveLoadCurrentSource can give it priority over the PWR_RES_H
            // mirror while it's actually live (see _pwrResLDriverSource).
            if (string.Equals(toPinName, "PWR_RES_L", StringComparison.OrdinalIgnoreCase))
            {
                _pwrResLDriverSource = hubContact != null ? (hubContact, (ResolvedPin?)null) : (null, source);
                System.Diagnostics.Debug.WriteLine(
                    $"[DIAG] ConnectOrBindReader('{toPinName}'): recorded PWR_RES_L lower driver (hubContact='{hubContact}', direct={source.Channel?.GetType().Name ?? "<null>"})");
                return true;
            }

            // CUR_SENS_H/L are pure bookkeeping — no UI object to hook up, just
            // record what's live-wired there for the ANA:PWR:* providers to read.
            if (string.Equals(toPinName, "CUR_SENS_H", StringComparison.OrdinalIgnoreCase))
            {
                _curSensHSource = hubContact != null ? (hubContact, (ResolvedPin?)null) : (null, source);
                System.Diagnostics.Debug.WriteLine(
                    $"[DIAG] ConnectOrBindReader('{toPinName}'): recorded CUR_SENS_H source (hubContact='{hubContact}', direct={source.Channel?.GetType().Name ?? "<null>"})");
                return true;
            }
            if (string.Equals(toPinName, "CUR_SENS_L", StringComparison.OrdinalIgnoreCase))
            {
                _curSensLSource = hubContact != null ? (hubContact, (ResolvedPin?)null) : (null, source);
                System.Diagnostics.Debug.WriteLine(
                    $"[DIAG] ConnectOrBindReader('{toPinName}'): recorded CUR_SENS_L source (hubContact='{hubContact}', direct={source.Channel?.GetType().Name ?? "<null>"})");
                return true;
            }

            return ConnectPin(toPinName, source, hubContact);
        }

        /// <summary>Live proxy for a reader (Dmm/Scope) wired to a bank/relay hub
        /// contact — e.g. "B17_H" in a DMM/AWG-on-bank profile. Re-runs
        /// ResolveLiveDriverForContact on every Voltage/Current access instead of
        /// caching the driver found at the ApplyWires pass that created this proxy,
        /// so a relay/bank channel that closes AFTER Connect() was called (the
        /// normal case: a test sequence does ROUTE:CLOSE then immediately measures,
        /// well inside the 150ms relay-watch poll — see RefreshRelayWiringIfChanged)
        /// is still picked up. Mirrors the same "resolve fresh at query time"
        /// contract already used for AnalogAdc's OverrideQueryProvider and for
        /// PWR_RES_H/L via LiveSourceFor.</summary>
        private sealed class HubLiveSignalSource : ILiveSignalSource, ILiveSignalProxy
        {
            private readonly DutViewModel _owner;
            private readonly string _hubContact;
            public HubLiveSignalSource(DutViewModel owner, string hubContact)
            {
                _owner = owner;
                _hubContact = hubContact;
            }

            private ILiveSignalSource? Live()
            {
                var resolved = _owner.ResolveLiveDriverForContact(_hubContact);
                return resolved?.Channel as ILiveSignalSource;
            }

            public double Voltage => Live()?.Voltage ?? 0;
            public double Current => Live()?.Current ?? 0;
            public bool IsLive => Live()?.IsLive ?? false;

            // ILiveSignalProxy: lets a waveform-aware consumer (ScopeViewModel) see
            // past this proxy to the real underlying source (an AwgChannel, say) so
            // its "is AwgChannel" check still fires instead of silently degrading to
            // a flat-line trace. Same live lookup as Voltage/Current/IsLive above —
            // resolved fresh on every call, never cached.
            public ILiveSignalSource? Resolve() => Live();
        }

        private static bool IsDriverKind(string kind) => kind == "Awg" || kind == "Psu" || kind == "AnalogDac" || kind == "PowerRail" || kind == "OC" || kind == "Gpio";
        private static bool IsReaderKind(string kind) => kind == "Scope" || kind == "Dmm" || kind == "AnalogAdc" || kind == "DigitalBit" || kind == "ResistiveLoad" || kind == "CurrentSenseHi" || kind == "CurrentSenseLo";

        /// <summary>
        /// Extends contactDrivers to cover whichever OTHER contact of the same relay
        /// is currently linked to a driven one, based on the relay's live
        /// ROUTE:STATE:PWR? state: closed ("1") links Common to the NO contact, open
        /// links Common to the NC contact.
        /// </summary>
        private void PropagateRelayContacts(System.Collections.Generic.Dictionary<string, ResolvedPin> contactDrivers)
        {
            foreach (var group in GetRelayGroups())
            {
                bool closed = IsRelayGroupClosed(group.Common);
                SignalRow? active = closed ? group.No : group.Nc;
                if (active == null) continue;

                if (contactDrivers.TryGetValue(group.Common.Name, out var fromCommon) && !contactDrivers.ContainsKey(active.Name))
                    contactDrivers[active.Name] = fromCommon;
                else if (contactDrivers.TryGetValue(active.Name, out var fromActive) && !contactDrivers.ContainsKey(group.Common.Name))
                    contactDrivers[group.Common.Name] = fromActive;
            }
        }

        /// <summary>Runs PropagateRelayContacts/PropagateBankBuses, then bridges any
        /// driver across each profile Wire that links two hub contacts on DIFFERENT
        /// relays/banks (e.g. "K1_LP_NO1 -> K2_LP_C1", chaining OC2/OC3 through K1
        /// into K2 in the open-collector tutorial), and repeats until nothing
        /// changes. A single pass only resolves one relay's own C/NC/NO linkage; a
        /// driver that only reaches a relay's contact THROUGH a hub-to-hub bridge
        /// needs a further pass to then propagate on through that relay's own
        /// linkage too — same reasoning as a real relay chain, one hop at a time.
        /// Capped rather than a true while-changed loop, to guard against a profile
        /// wiring a cycle back on itself; every entry here only ever gets ADDED
        /// once (PropagateRelayContacts/MergeBusGroup/the bridge loop below all
        /// check ContainsKey first), so a handful of chained relays converges in a
        /// couple of passes well within the cap, and a genuine cycle just stops
        /// changing once every reachable contact has a driver.</summary>
        private void PropagateAll(System.Collections.Generic.Dictionary<string, ResolvedPin> contactDrivers,
            System.Collections.Generic.List<(string A, string B)> hubLinks)
        {
            const int MaxPasses = 8;
            for (int pass = 0; pass < MaxPasses; pass++)
            {
                int before = contactDrivers.Count;

                PropagateRelayContacts(contactDrivers);
                PropagateBankBuses(contactDrivers);

                foreach (var (pinA, pinB) in hubLinks)
                {
                    if (contactDrivers.TryGetValue(pinA, out var da) && !contactDrivers.ContainsKey(pinB))
                        contactDrivers[pinB] = da;
                    else if (contactDrivers.TryGetValue(pinB, out var db) && !contactDrivers.ContainsKey(pinA))
                        contactDrivers[pinA] = db;
                }

                if (contactDrivers.Count == before) break; // Fixed point reached.
            }
        }

        /// <summary>
        /// Extends contactDrivers across each relay-channel bank's shared bus: for
        /// every bank, whichever channels are currently closed have their H/L pins
        /// electrically joined to the bank's COM_H/COM_L — crossed over (H&lt;-&gt;L)
        /// when the bank's reverse relay is engaged, straight through otherwise. Bank
        /// STRUCTURE (which channels/pins exist, their names) comes from
        /// InterconnectIOViewModel.RelayBanks, but open/closed and reversed STATE is
        /// queried live via IsChannelClosedLive/IsBankReversedLive below — NOT via
        /// RelayChannelVm.H.IsActive/RelayBankVm.IsReversed, which are only refreshed
        /// on InterconnectIOViewModel's own 150ms timer and would otherwise still lag
        /// behind a relay that closed a moment ago, even though this method itself may
        /// be called fresh at query time (see ResolveLiveDriverForContact). A closed
        /// channel's pin is just an alias for whichever bus it's currently tied to —
        /// any driver/reader wired to it merges into that bus's group. If more than
        /// one real driver ends up on the same closed bus, the first one found wins —
        /// same as a real wiring conflict on the actual hardware, this simulator
        /// doesn't try to arbitrate it.
        /// </summary>
        private void PropagateBankBuses(System.Collections.Generic.Dictionary<string, ResolvedPin> contactDrivers)
        {
            foreach (var bank in _io.RelayBanks)
            {
                var comHGroup = new System.Collections.Generic.List<string> { bank.ComH.Name };
                var comLGroup = new System.Collections.Generic.List<string> { bank.ComL.Name };
                bool reversed = IsBankReversedLive(bank.Bank);

                foreach (var ch in bank.Channels)
                {
                    bool closed = IsChannelClosedLive(ch.Channel);
                    if (!closed) continue; // Channel open - not tied to the bus.

                    if (reversed)
                    {
                        comLGroup.Add(ch.H.Name);
                        comHGroup.Add(ch.L.Name);
                    }
                    else
                    {
                        comHGroup.Add(ch.H.Name);
                        comLGroup.Add(ch.L.Name);
                    }
                }

                MergeBusGroup(comHGroup, contactDrivers);
                MergeBusGroup(comLGroup, contactDrivers);
            }
        }

        /// <summary>Live "ROUTE:CHANNEL:STATE? (@address)" query, bypassing
        /// InterconnectIOViewModel's own polled RelayChannelVm.H.IsActive cache — see
        /// PropagateBankBuses for why that distinction matters here.</summary>
        private bool IsChannelClosedLive(int channelAddress)
        {
            string query = $"ROUTE:CHANNEL:STATE? (@{channelAddress})";
            return _io.Simulator.HasQuery(query) && _io.Simulator.GetFullResponse(query).Text?.Trim() == "1";
        }

        /// <summary>Live "ROUTE:REV:STATE? BANKn" query, bypassing
        /// InterconnectIOViewModel's own polled RelayBankVm.IsReversed cache — see
        /// PropagateBankBuses for why that distinction matters here.</summary>
        private bool IsBankReversedLive(int bank)
        {
            string query = $"ROUTE:REV:STATE? BANK{bank}";
            return _io.Simulator.HasQuery(query) && _io.Simulator.GetFullResponse(query).Text?.Trim() == "1";
        }

        private static void MergeBusGroup(System.Collections.Generic.List<string> memberPinNames,
            System.Collections.Generic.Dictionary<string, ResolvedPin> contactDrivers)
        {
            ResolvedPin? driver = null;
            foreach (var name in memberPinNames)
                if (contactDrivers.TryGetValue(name, out var d)) { driver = d; break; }

            if (driver == null) return;

            foreach (var name in memberPinNames)
                if (!contactDrivers.ContainsKey(name))
                    contactDrivers[name] = driver.Value;
        }

        /// <summary>Runs on a timer (150ms, matching InterconnectIOViewModel's own poll
        /// rate) so a relay opened/closed by a real SCPI master AFTER the profile was
        /// loaded is picked up without requiring the DUT to be reselected. Only
        /// reapplies the whole Wire graph when a relay's closed/open state, a bank
        /// channel's routed state, or a bank's reverse state actually changed, to
        /// avoid needless Connect()/Disconnect() churn every tick.</summary>
        private void RefreshRelayWiringIfChanged()
        {
            bool changed = false;

            foreach (var group in GetRelayGroups())
            {
                bool closed = IsRelayGroupClosed(group.Common);
                var key = (group.Address, group.Pole);
                if (!_lastRelayClosedStates.TryGetValue(key, out bool prev) || prev != closed)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[DIAG] IsRelayGroupClosed('{group.Common.Name}'): GetCommand='{group.Common.GetCommand}' -> closed={closed}");
                    _lastRelayClosedStates[key] = closed;
                    changed = true;
                }
            }

            foreach (var bank in _io.RelayBanks)
            {
                bool reversedNow = IsBankReversedLive(bank.Bank);
                if (!_lastBankReversedStates.TryGetValue(bank.Bank, out bool prevRev) || prevRev != reversedNow)
                {
                    _lastBankReversedStates[bank.Bank] = reversedNow;
                    changed = true;
                }

                foreach (var ch in bank.Channels)
                {
                    bool closedNow = IsChannelClosedLive(ch.Channel);
                    var key = (bank.Bank, ch.Channel);
                    if (!_lastBankChannelStates.TryGetValue(key, out bool prevCh) || prevCh != closedNow)
                    {
                        _lastBankChannelStates[key] = closedNow;
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[DIAG] RefreshRelayWiringIfChanged: change detected at {DateTime.Now:HH:mm:ss.fff} -> re-running ApplyWires");
                ApplyWires(_currentWires);
            }
        }

        private readonly record struct RelayGroup(string? Address, string Pole, SignalRow Common, SignalRow? Nc, SignalRow? No);

        /// <summary>
        /// Groups SignalMap's "RelayPwr" signals into physical relay contact sets —
        /// one Common + up to one NC + one NO per (Address, Pole). RelayPwr signals
        /// are grouped by (Address, pole number) rather than Address alone, since a
        /// DPDT relay like "LPR1" carries two independent C/NC/NO contact sets (e.g.
        /// K1_LP_C1/NC1/NO1 and K1_LP_C2/NC2/NO2) sharing one coil/address. Groups
        /// with no Common, or with neither NC nor NO, are skipped — nothing to resolve.
        /// </summary>
        private System.Collections.Generic.IEnumerable<RelayGroup> GetRelayGroups()
        {
            var relaySignals = _io.Signals.Where(s => s.Kind == "RelayPwr" && !string.IsNullOrEmpty(s.Address));
            var groups = relaySignals.GroupBy(s => (s.Address, Pole: ParseRelayContact(s.Name).Pole));

            foreach (var group in groups)
            {
                SignalRow? common = null, nc = null, no = null;
                foreach (var s in group)
                {
                    switch (ParseRelayContact(s.Name).Role)
                    {
                        case "C": common = s; break;
                        case "NC": nc = s; break;
                        case "NO": no = s; break;
                    }
                }

                if (common == null || (nc == null && no == null))
                    continue; // Unrecognized naming or incomplete pole - can't resolve, skip.

                yield return new RelayGroup(group.Key.Address, group.Key.Pole, common, nc, no);
            }
        }

        /// <summary>True if the relay is currently commanded closed, per the live
        /// ROUTE:STATE:PWR? query for its Common contact's GetCommand.</summary>
        private bool IsRelayGroupClosed(SignalRow common)
        {
            if (string.IsNullOrEmpty(common.GetCommand))
                return false;

            bool has = _io.Simulator.HasQuery(common.GetCommand);
            string? text = has ? _io.Simulator.GetFullResponse(common.GetCommand).Text : null;
            return has && text?.Trim() == "1";
        }

        /// <summary>Splits a RelayPwr signal name into its contact role ("C"/"NC"/"NO")
        /// and pole number from a trailing suffix, e.g. "K1_LP_NC1" -> ("NC", "1").
        /// Both empty if the name doesn't end in a recognized contact suffix.
        ///
        /// Also recognizes a simple 2-lead solid-state relay's "_POS"/"_NEG" suffix
        /// (e.g. "SSR1_POS"/"SSR1_NEG") — no separate Common/NC/NO on one of these,
        /// just a plain pass-through switch. Mapped onto the same Common/No slots
        /// PropagateRelayContacts already knows how to handle (POS as "C", NEG as
        /// "NO"; arbitrary but symmetric — when closed the two leads are just tied
        /// together). No "normally closed" alternate path exists for this kind of
        /// relay, so Nc is simply never populated for it, which already propagates
        /// correctly as-is: closed -> NEG mirrors POS's driver, open -> nothing
        /// propagates and both leads float, exactly the right open-circuit behavior.</summary>
        private static (string Role, string Pole) ParseRelayContact(string name)
        {
            if (Regex.IsMatch(name, @"_POS$", RegexOptions.IgnoreCase))
                return ("C", "");
            if (Regex.IsMatch(name, @"_NEG$", RegexOptions.IgnoreCase))
                return ("NO", "");

            Match m = Regex.Match(name, @"(NC|NO|C)(\d*)$", RegexOptions.IgnoreCase);
            return m.Success ? (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value) : ("", "");
        }

        private readonly struct ResolvedPin
        {
            public readonly object? Channel;
            public readonly string Kind; // "Awg", "Scope", "Dmm", "Psu", "RelayContact", "BankPin", "AnalogAdc", "AnalogDac"

            // Only meaningful when Kind == "Dmm" — which of the DMM's terminals this
            // pin name referred to (VoltageHi for plain "DMM"/"DMM+", or whichever
            // DVM_* terminal was named). See DmmViewModel.DmmTerminal.
            public readonly DmmViewModel.DmmTerminal Terminal;

            // Only meaningful when Kind == "AnalogAdc"/"AnalogDac" — the underlying
            // SignalMap row, needed to push a live value into its GetCommand when it's
            // wired as a reader (see ApplyWires' AnalogAdc handling).
            public readonly SignalRow? Signal;

            public ResolvedPin(object? channel, string kind,
                DmmViewModel.DmmTerminal terminal = DmmViewModel.DmmTerminal.VoltageHi, SignalRow? signal = null)
            {
                Channel = channel;
                Kind = kind;
                Terminal = terminal;
                Signal = signal;
            }
        }

        /// <summary>
        /// Resolves a pin name like "AWG+", "AWG:CH2+", "SCOPE_CH1+", "PSU+", "DMM+"
        /// to the concrete instrument channel it refers to. The trailing +/- mirrors
        /// real BNC/banana connector labeling and is stripped before matching — this
        /// simulator only models a single-ended value per pin, no separate return path.
        /// An unqualified instrument name (no ":Channel" / "_CHn" suffix) resolves to
        /// that instrument's first channel, which covers the common single-channel
        /// case (e.g. plain "AWG+", "PSU+") used in the example profiles.
        /// </summary>
        private ResolvedPin ResolvePin(string pinName)
        {
            string bare = pinName.TrimEnd('+', '-');

            // Simulated DUT devices and the box's bus pins first, so a device name can
            // never be shadowed by an instrument prefix such as "PSU..." or "DMM...".
            var devicePin = ResolveDevicePin(bare);
            if (devicePin.HasValue)
                return devicePin.Value;

            if (bare.StartsWith("AWG", StringComparison.OrdinalIgnoreCase) && _awg != null)
            {
                string chName = ExtractChannelSuffix(bare, "AWG");
                var ch = string.IsNullOrEmpty(chName)
                    ? _awg.Channels.FirstOrDefault()
                    : _awg.Channels.FirstOrDefault(c => string.Equals(c.Name, chName, StringComparison.OrdinalIgnoreCase));
                return new ResolvedPin(ch, "Awg");
            }

            // The scope's own front-panel probe-compensation output (1 kHz square, see ScopeViewModel.ProbeComp).
            // Must come before the generic "SCOPE..." prefix below, which would parse "_Probe_Comp" as a channel id.
            // Kind "Awg" = waveform driver, so it also flows through relay/bank hubs like the AWG does.
            if (string.Equals(bare, "Scope_Probe_Comp", StringComparison.OrdinalIgnoreCase) && _scope != null)
                return new ResolvedPin(_scope.ProbeComp, "Awg");

            if (bare.StartsWith("SCOPE", StringComparison.OrdinalIgnoreCase) && _scope != null)
            {
                string chId = ExtractChannelSuffix(bare, "SCOPE");
                var ch = string.IsNullOrEmpty(chId)
                    ? _scope.Channels.FirstOrDefault()
                    : _scope.Channels.FirstOrDefault(c => ScopeChannelIdEquals(c.Id, chId));
                return new ResolvedPin(ch, "Scope");
            }

            if (bare.StartsWith("PSU", StringComparison.OrdinalIgnoreCase) && _psu != null)
            {
                string chName = ExtractChannelSuffix(bare, "PSU");
                var ch = string.IsNullOrEmpty(chName)
                    ? _psu.Channels.FirstOrDefault()
                    : _psu.Channels.FirstOrDefault(c => string.Equals(c.Name, chName, StringComparison.OrdinalIgnoreCase));
                return new ResolvedPin(ch, "Psu");
            }

            // "PSn_OUT_HI"/"PSn_OUT_LO" (optionally followed by a duplicate-post
            // digit, e.g. "PS1_OUT_HI1"/"PS1_OUT_HI2" for a supply with two physical
            // posts on the same node) is an alias for the PSU pin, matching the
            // naming used in some schematics instead of "PSU+"/"PSU-". This naming
            // scheme doesn't encode which channel of a multi-channel supply, so it
            // always resolves to the first channel, same as a bare "PSU+".
            if (Regex.IsMatch(bare, @"^PS\d*_OUT_(HI|LO)\d*$", RegexOptions.IgnoreCase) && _psu != null)
                return new ResolvedPin(_psu.Channels.FirstOrDefault(), "Psu");

            if (bare.StartsWith("DMM", StringComparison.OrdinalIgnoreCase) && _dmm != null)
                return new ResolvedPin(_dmm, "Dmm"); // plain "DMM"/"DMM+" -> VoltageHi (default Terminal)

            // "DVM_H"/"DVM_L"/"DVM_SENSE_H"/"DVM_SENSE_L"/"DVM_I" name one of the
            // DMM's real terminals explicitly — see DmmViewModel.DmmTerminal.
            if (bare.StartsWith("DVM_", StringComparison.OrdinalIgnoreCase) && _dmm != null)
            {
                string suffix = bare.Substring(4).ToUpperInvariant();
                DmmViewModel.DmmTerminal? terminal = suffix switch
                {
                    "H" => DmmViewModel.DmmTerminal.VoltageHi,
                    "L" => DmmViewModel.DmmTerminal.VoltageLo,
                    "SENSE_H" => DmmViewModel.DmmTerminal.SenseHi,
                    "SENSE_L" => DmmViewModel.DmmTerminal.SenseLo,
                    "I" => DmmViewModel.DmmTerminal.Current,
                    _ => null
                };
                if (terminal != null)
                    return new ResolvedPin(_dmm, "Dmm", terminal.Value);
            }

            // Not an instrument prefix: check whether it's a named relay contact from
            // SignalMap (kind="RelayPwr", e.g. "K1_LP_C1"). The contact itself carries
            // no value on its own — see ApplyWires/PropagateRelayContacts for how its
            // value is derived from the relay's live state.
            SignalRow? relayContact = _io.Signals.FirstOrDefault(s =>
                s.Kind == "RelayPwr" && string.Equals(s.Name, bare, StringComparison.OrdinalIgnoreCase));
            if (relayContact != null)
                return new ResolvedPin(relayContact, "RelayContact");

            // An open-collector output from SignalMap (kind="OC", e.g. "OC1_OUT") —
            // wrapped as a live driver so it can be wired straight into a relay
            // contact or hub, same as PWR_5V/PowerRail. Only actually asserts a
            // value while commanded closed (see OcOutputSource.IsLive) so a pull-up
            // resistor sharing its node isn't overridden while OC is open.
            SignalRow? ocSignal = _io.Signals.FirstOrDefault(s =>
                s.Kind == "OC" && string.Equals(s.Name, bare, StringComparison.OrdinalIgnoreCase));
            if (ocSignal != null)
                return new ResolvedPin(new OcOutputSource(_io.Simulator, ocSignal), "OC");

            // A relay-channel bank pin ("B13_H", "B1_COM_H", SignalMap kind
            // "RelayChannel"/"RelayCom"). Same idea as RelayContact — the pin itself
            // carries no value — but resolved against InterconnectIOViewModel's own
            // live RelayBanks state (already refreshed by its own timer) instead of
            // re-deriving addresses here, so it can never drift from what the board
            // panel shows. See ApplyWires/PropagateBankBuses.
            bool isBankPin = _io.RelayBanks.Any(bk =>
                string.Equals(bk.ComH.Name, bare, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(bk.ComL.Name, bare, StringComparison.OrdinalIgnoreCase) ||
                bk.Channels.Any(c => string.Equals(c.H.Name, bare, StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(c.L.Name, bare, StringComparison.OrdinalIgnoreCase)));
            if (isBankPin)
                return new ResolvedPin(bare, "BankPin");

            // A generic analog signal from SignalMap ("AnalogAdc"/"AnalogDac", e.g.
            // "ADC0", "DAC_VOUT") — wrapped so it can be probed like any instrument
            // channel. Kind is the SignalMap kind itself ("AnalogAdc"/"AnalogDac"), so
            // ApplyWires' driver/reader classification can match on it directly.
            SignalRow? analogSignal = _io.Signals.FirstOrDefault(s =>
                (s.Kind == "AnalogAdc" || s.Kind == "AnalogDac") && string.Equals(s.Name, bare, StringComparison.OrdinalIgnoreCase));
            if (analogSignal != null)
                return new ResolvedPin(new SignalRowSource(_io.Simulator, analogSignal), analogSignal.Kind, default, analogSignal);

            // A digital I/O pin from SignalMap ("Gpio", e.g. "PM1_IO1", "PS1_IO8", or
            // "DigitalBit", e.g. "PR0_1" — Port 0/Port 1 digital port bits, a distinct
            // signal family from the single-bit Gpio pins, addressed as "port:bit"
            // with DIGITAL:IN/OUT:PORTn:BITb commands rather than GPIO:IN/OUT:DEVICEn).
            // Both wrapped the same way as AnalogAdc/AnalogDac so a digital pin's live
            // 0/1 state can drive a Scope trace or DMM reading once wired via a
            // DutProfile <Wire>. SignalRowSource itself scales the raw 0/1 logic
            // level up to the digital rail's real voltage (see its Voltage getter).
            SignalRow? digitalSignal = _io.Signals.FirstOrDefault(s =>
                (s.Kind == "Gpio" || s.Kind == "DigitalBit") && string.Equals(s.Name, bare, StringComparison.OrdinalIgnoreCase));
            if (digitalSignal != null)
                return new ResolvedPin(new SignalRowSource(_io.Simulator, digitalSignal), digitalSignal.Kind, default, digitalSignal);

            // "GND"/"Earth" — SignalMap "Static" ground pins, always 0V, no query of
            // their own. Matched by name only (several duplicate entries exist across
            // the connector, all the same ground net), not against a specific row.
            if (string.Equals(bare, "GND", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(bare, "Earth", StringComparison.OrdinalIgnoreCase))
                return new ResolvedPin(new GroundSource(), "Ground");

            // "PWR_5V" — SignalMap "Static" 5V rail, no query of its own. Was already
            // relied on by SignalRowSource's digital logic-high scaling, but never had
            // its own resolution here — so a profile wiring it directly (e.g. to
            // PWR_RES_H) previously connected to nothing at all.
            if (string.Equals(bare, "PWR_5V", StringComparison.OrdinalIgnoreCase))
                return new ResolvedPin(new FixedRailSource(_io.Simulator), "PowerRail");

            // "PWR_RES_H"/"PWR_RES_L" — the InterconnectIO box's fixed 10Ω/10W load
            // resistor's two leads. PWR_RES_H is where ConnectPin's LoadResistance
            // side-effect happens (it has no live value of its own — Channel stays
            // null, only its Kind matters so ApplyWires classifies it as a reader).
            // PWR_RES_L mirrors whatever's actually driving PWR_RES_H right now (see
            // ResistiveLoadCurrentSource / _pwrResHSource) so it can feed a DMM's
            // DVM_I terminal with the same current, same as a real ammeter in series
            // with this resistor would read.
            if (string.Equals(bare, "PWR_RES_H", StringComparison.OrdinalIgnoreCase))
                return new ResolvedPin(null, "ResistiveLoad");
            if (string.Equals(bare, "PWR_RES_L", StringComparison.OrdinalIgnoreCase))
                return new ResolvedPin(new ResistiveLoadCurrentSource(this), "ResistiveLoad");

            // "CUR_SENS_H"/"CUR_SENS_L" — the two sense leads of the InterconnectIO
            // box's internal current/power monitor (see ANA:PWR:* providers
            // registered in the constructor). Pure reader-trigger pins, no live value
            // of their own — whatever's wired here is recorded (ConnectOrBindReader)
            // for those providers to read live, generic to any DutProfile topology.
            if (string.Equals(bare, "CUR_SENS_H", StringComparison.OrdinalIgnoreCase))
                return new ResolvedPin(null, "CurrentSenseHi");
            if (string.Equals(bare, "CUR_SENS_L", StringComparison.OrdinalIgnoreCase))
                return new ResolvedPin(null, "CurrentSenseLo");

            return new ResolvedPin(null, "");
        }

        // "AWG" -> "", "AWG:CH2" -> "CH2", "SCOPE_CH1" -> "CH1"
        // "SCOPE_CH1" names the channel whatever the model's own prefix is: Tektronix XML ids are "CH1",
        // Keysight ones "CHAN1" (same normalisation as ScopeViewModel.Connect).
        private static bool ScopeChannelIdEquals(string channelId, string pinChannel) =>
            string.Equals(channelId.Replace("CHAN", "CH", StringComparison.OrdinalIgnoreCase),
                          pinChannel.Replace("CHAN", "CH", StringComparison.OrdinalIgnoreCase),
                          StringComparison.OrdinalIgnoreCase);

        private static string ExtractChannelSuffix(string bare, string root)
        {
            string rest = bare.Substring(root.Length);
            if (rest.StartsWith(":") || rest.StartsWith("_"))
                return rest.Substring(1);
            return "";
        }

        /// <summary>Applies a resolved source to the "to" pin's instrument, via that
        /// instrument's own Connect() virtual-probe method. Returns false if "to"
        /// doesn't resolve, or if the source doesn't implement ILiveSignalSource
        /// (nothing invented — an instrument that can't be probed just isn't wired).</summary>
        private bool ConnectPin(string toPinName, ResolvedPin source, string? hubContact = null)
        {
            var to = ResolvePin(toPinName);
            System.Diagnostics.Debug.WriteLine(
                $"[DIAG] ConnectPin('{toPinName}'): to.Kind='{to.Kind}' to.Channel={to.Channel?.GetType().Name ?? "<null>"} source.Kind='{source.Kind}' source.Channel={source.Channel?.GetType().Name ?? "<null>"}");

            // ResolvePin strips the trailing '+'/'-' before resolving (see "bare"
            // there), so "SCOPE_CH1+" and "SCOPE_CH1-" — like "DMM+"/"DMM-" — both
            // resolve to the exact same instrument object: this model has no real
            // differential input, one live probe per channel. A profile commonly
            // still wires the '-' side to GND for documentation/schematic-matching
            // purposes. Without this guard, whichever of the two wires happens to
            // be processed LAST silently wins Connect() and overwrites the other —
            // e.g. a "SCOPE_CH1- -> GND" wire listed after "AWG+ -> SCOPE_CH1+"
            // would rewire the channel to GND, leaving the scope reading a flat
            // 0V with no visible error. The '-' side of a bare (non-terminal-
            // qualified) Scope/Dmm pin is therefore treated as reference-only:
            // matched (so it isn't reported as unresolved) but never (re)connected.
            if (toPinName.TrimEnd().EndsWith("-", StringComparison.Ordinal) &&
                (to.Kind == "Scope" || to.Kind == "Dmm"))
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[DIAG] ConnectPin('{toPinName}'): '-' side of a {to.Kind} channel is reference-only here — not (re)connecting.");
                return true;
            }

            if (to.Kind == "Scope" && to.Channel is ScopeChannel scopeCh && (hubContact != null || source.Channel is ILiveSignalSource))
            {
                // Same staleness risk as the Dmm case just below: a scope trace fed
                // through a bank/relay contact must track the bus's CURRENT driver,
                // not the one resolved at this ApplyWires pass — see HubLiveSignalSource.
                // hubContact != null means "source" may be a placeholder
                // default(ResolvedPin) (see ApplyWires' unconditional contactReaders
                // registration) — the hub proxy below never touches source.Channel.
                ILiveSignalSource scopeSource = hubContact != null
                    ? new HubLiveSignalSource(this, hubContact)
                    : (ILiveSignalSource)source.Channel!;
                _scope!.Connect(scopeCh.Id, scopeSource);
                return true;
            }



            if (to.Kind == "Dmm" && to.Channel is DmmViewModel dmmVm && (hubContact != null || source.Channel is ILiveSignalSource))
            {
                // A hub-fed reader (bank/relay contact) must not freeze the driver
                // resolved at THIS ApplyWires pass — the bank's channel state (and
                // therefore which driver actually reaches the bus) can change
                // between now and the next relay-watch tick (150ms), and a fast
                // automated sequence (ROUTE:CLOSE -> DMM measure, both within
                // ~1ms) reads through the stale binding well before that tick
                // fires. Same "re-resolve at query time" contract already used for
                // AnalogAdc (see ConnectOrBindReader) and PWR_RES/CUR_SENS
                // (LiveSourceFor) — wrap in a proxy so DmmViewModel.Connect still
                // gets one stable ILiveSignalSource, but its Voltage/Current getters
                // re-run the hub lookup fresh every time the DMM actually reads it.
                // hubContact != null means "source" may be a placeholder
                // default(ResolvedPin) (see ApplyWires' unconditional contactReaders
                // registration) — the hub proxy below never touches source.Channel.
                ILiveSignalSource dmmSource = hubContact != null
                    ? new HubLiveSignalSource(this, hubContact)
                    : (ILiveSignalSource)source.Channel!;

                dmmVm.Connect(to.Terminal, dmmSource);
                System.Diagnostics.Debug.WriteLine($"[DIAG] ConnectPin('{toPinName}'): connected to Dmm terminal {to.Terminal} (hubContact='{hubContact ?? "<direct>"}')");
                return true;
            }

            System.Diagnostics.Debug.WriteLine($"[DIAG] ConnectPin('{toPinName}'): NOT connected (no matching Kind/Channel/ILiveSignalSource combination)");
            return false;
        }

        private void DisconnectPin(string toPinName)
        {
            var to = ResolvePin(toPinName);
            if (to.Kind == "Scope" && to.Channel is ScopeChannel scopeCh) _scope!.Disconnect(scopeCh.Id);
            else if (to.Kind == "Dmm" && to.Channel is DmmViewModel dmmVm) dmmVm.Disconnect(to.Terminal);
        }

        private SignalRow? FindSignal(string name) =>
            _io.Signals.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

        private void ToggleFault(DutFaultSlot slot)
        {
            slot.Active = !slot.Active;

            // Log the press (ON) and release (OFF) of the fault button.
            string detail = !string.IsNullOrEmpty(slot.OpenWireTo)
                ? $"open wire to {slot.OpenWireTo}"
                : $"{slot.SignalName} forced to {slot.ForcedValue}";
            LogSink?.Invoke("DUT", "SYS", $"Fault '{slot.Label}' {(slot.Active ? "ON" : "OFF")} ({detail})");

            if (!string.IsNullOrEmpty(slot.OpenWireTo))
            {
                // Wire-graph fault: re-run ApplyWires so the current fault states are
                // re-evaluated against the profile's own wires, same as a fresh
                // profile load — see the filtering at the top of ApplyWires.
                ApplyWires(_currentWires);
                return;
            }

            var signal = FindSignal(slot.SignalName);
            if (signal?.GetCommand == null) return;

            _io.Simulator.OverrideQueryValue(signal.GetCommand, slot.Active ? slot.ForcedValue : null);
        }
    }
}