using System;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using System.Xml.Linq;
using System.IO;
using System.Collections.Generic;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    // ── Small display models ──────────────────────────────────────────────

    public class ContactVm : ViewModelBase
    {
        public string Name { get; set; } = "";  // e.g. "B1_10_H" or "PORT0.BIT7" fallback
        private bool _isActive;
        public bool IsActive { get => _isActive; set => SetField(ref _isActive, value); }
    }

    public class RelayChannelVm : ViewModelBase
    {
        public int Index { get; set; }          // 0-7 within the bank
        public int Channel { get; set; }         // e.g. 100-107 for bank 1
        public int ReverseChannel { get; set; }  // e.g. 108-115 for bank 1
        public ContactVm H { get; } = new();
        public ContactVm L { get; } = new();

        // Back-reference to the owning bank, set in BuildRelayBanks. Lets the WPF
        // channel template bind to ParentBank.IsReversed directly, to highlight when
        // this channel's L side is actually routed to COM H (crossover), not COM L.
        public RelayBankVm? ParentBank { get; set; }
    }

    public class RelayBankVm : ViewModelBase
    {
        public int Bank { get; set; }
        public string Label => $"RELAYS BANK {Bank}";
        public ObservableCollection<RelayChannelVm> Channels { get; } = new();
        public ContactVm ComH { get; } = new();
        public ContactVm ComL { get; } = new();

        // True when this bank's shared reverse relay (ROUTE:REV:STATE? BANKn) is
        // engaged. COM_H/COM_L stay in fixed position (no text reordering) — the
        // crossover is shown by color instead: COM_H highlights orange, COM_L
        // highlights green, when reversed (see InterconnectIOView.xaml).
        private bool _isReversed;
        public bool IsReversed { get => _isReversed; set => SetField(ref _isReversed, value); }
    }

    public class DigitalBitVm : ViewModelBase
    {
        public int Bit { get; set; }
        public ContactVm Signal { get; } = new(); // Signal.Name = friendly name from SignalMap, or PORTn.BITn fallback

        // True = pin configured as output, false = input. Refreshed from
        // DIGITAL:DIRECTION:PORTn? (bit=0 -> input, bit=1 -> output), same
        // bitmask pattern as Signal.IsActive from DIGITAL:IN:PORTn?.
        private bool _isOutput;
        public bool IsOutput { get => _isOutput; set => SetField(ref _isOutput, value); }
    }

    public class DigitalPortVm : ViewModelBase
    {
        public int Port { get; set; }
        public string Label => $"PORT {Port}";
        public ObservableCollection<DigitalBitVm> Bits { get; } = new();
    }

    public class NamedRelayVm : ViewModelBase
    {
        public string Name { get; set; } = "";   // "LPR1",LPR2, "SSR1", "OC1"...
        private bool _isActive;
        public bool IsActive { get => _isActive; set => SetField(ref _isActive, value); }
    }

    public class NamedGpioVm : ViewModelBase
    {
        public string Name { get; set; } = "";   // friendly name from SignalMap, e.g. "PS1_IO8"

        private bool _isActive;
        public bool IsActive { get => _isActive; set => SetField(ref _isActive, value); }

        // True = pin configured as output, false = input. GPIO pins on this board are
        // bidirectional, refreshed from GPIO:DIRECTION:DEVICEd:GPn? (0=input, 1=output),
        // same convention as DigitalBitVm.IsOutput.
        private bool _isOutput;
        public bool IsOutput { get => _isOutput; set => SetField(ref _isOutput, value); }
    }

    // A single displayed parameter for a comm bus, e.g. ("ADDRESS", "80") or ("BAUDRATE", "100000").
    public class TelecomParamVm : ViewModelBase
    {
        public string Label { get; set; } = "";
        private string _value = "—";
        public string Value { get => _value; set => SetField(ref _value, value); }
    }

    // Enable/disable state for a communication bus (I2C, SPI, SERIAL), backed by
    // COM:INITIALIZE:ENABLE/DISABLE <bus>  <->  COM:INITIALIZE:STATUS? <bus>.
    // Read-only in the UI: the simulator only reflects what the real SCPI master
    // sends over the wire, it doesn't originate the enable/disable itself.
    public class TelecomBusVm : ViewModelBase
    {
        public string Name { get; set; } = "";  // "I2C", "SPI", "SERIAL"

        private bool _isEnabled;
        public bool IsEnabled { get => _isEnabled; set => SetField(ref _isEnabled, value); }

        // Bus-specific config values (ADDRESS/BAUDRATE/DATABITS for I2C, etc.),
        // built once in BuildTelecomBuses and refreshed in place by RefreshAll —
        // each param's query command is captured in the tuple below.
        public ObservableCollection<TelecomParamVm> Params { get; } = new();
    }

    /// <summary>
    /// Simulated InterconnectIO board (800-1010). All LIVE STATE (relay banks,
    /// named power relays, digital ports, GPIO) comes directly from InstSimulator
    /// via its addressable &lt;Pattern&gt; / &lt;Pair&gt; queries — this works with
    /// InterfaceIO_Sim.xml alone, no SignalMap required.
    ///
    /// SignalMap.xml (optional, see ctor) is a pure enrichment layer: it supplies
    /// friendly connector-pin names for GPIO/digital-bit rows. If signalMapPath is
    /// null or the file is missing, everything above still works — GPIO/digital
    /// rows just show PORTn.BITn / DEVICEd.GPn instead of a schematic name.
    /// </summary>
    public class InterconnectIOViewModel : ViewModelBase
    {
        private readonly DispatcherTimer _timer;
        private readonly InstSimulator _sim;

        public string ModelName => _sim.ModelName;
        public string Port => _sim.DefaultPort ?? "";
        public InstSimulator Simulator => _sim;

        // 4 banks x 8 channels, each with H/L contacts + a per-channel reverse relay.
        public ObservableCollection<RelayBankVm> RelayBanks { get; } = new();

        // Named power relays (LPR1, LPR2, HPR1, SSR1) — fixed <Pair> commands.
        public ObservableCollection<NamedRelayVm> PowerRelays { get; } = new();

        // Open-collector outputs (OC1-3) — fixed <Pair> commands.
        public ObservableCollection<NamedRelayVm> OcRelays { get; } = new();

        // 2 digital ports x 8 bits, per-bit addressable. Friendly names filled in
        // from SignalMap when available (PR0_x/PR1_x), else "PORTn.BITn".
        public ObservableCollection<DigitalPortVm> DigitalPorts { get; } = new();

        // Named GPIO only — populated exclusively from SignalMap (no SignalMap =
        // no entries here; there is no generic "every device/pin" fallback grid
        // anymore, since most of that address space is meaningless on real hardware).
        public ObservableCollection<NamedGpioVm> NamedGpios { get; } = new();

        // Communication buses (I2C, SPI, SERIAL) — enable/disable via
        // COM:INITIALIZE:ENABLE/DISABLE <bus>, status from COM:INITIALIZE:STATUS? <bus>.
        public ObservableCollection<TelecomBusVm> TelecomBuses { get; } = new();

        // Analog readouts, split into 3 groups matching the physical subsystems on this
        // board. Read-only display — DAC:SAVE and PWR:CAL are write-only actions with
        // no query counterpart in the XML, so they aren't shown here.
        public ObservableCollection<TelecomParamVm> AdcChannels { get; } = new();
        public ObservableCollection<TelecomParamVm> DacChannels { get; } = new();
        public ObservableCollection<TelecomParamVm> PowerChannels { get; } = new();

        // Signal data resolved from SignalMap.xml, keyed by name — not shown in any
        // UI panel; consumed internally (e.g. by DutViewModel) to resolve DUT wiring
        // and fault signals to their live SCPI get command.
        public ObservableCollection<SignalRow> Signals { get; } = new();

        private bool _outputOn;
        public bool OutputOn { get => _outputOn; private set => SetField(ref _outputOn, value); }

        private bool _errorLedOn;
        public bool ErrorLedOn { get => _errorLedOn; private set => SetField(ref _errorLedOn, value); }

        // Internal: pinAddress -> friendly name, built from SignalMap.xml (if loaded).
        // Keys: "DEVICEd:GPn" for Gpio kind, "PORTn:BITn" for DigitalBit kind.
        private readonly Dictionary<string, string> _friendlyNames = new();

        public InterconnectIOViewModel(InstSimulator sharedSimulator, string xmlProfilePath, string? signalMapPath = null)
        {
            _sim = sharedSimulator;

            if (_sim.ModelName == "Unknown")
                _sim.LoadConfig(xmlProfilePath);

            if (!string.IsNullOrWhiteSpace(signalMapPath) && File.Exists(signalMapPath))
                LoadSignalMap(signalMapPath!);

            BuildRelayBanks();
            BuildNamedRelays();
            BuildDigitalPorts();
            BuildNamedGpios();
            BuildTelecomBuses();
            BuildAnalogChannels();

            RefreshAll();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _timer.Tick += (_, _) => RefreshAll();
            _timer.Start();
        }

        public InterconnectIOViewModel(string xmlProfilePath) : this(new InstSimulator(), xmlProfilePath, null) { }

        // ── Construction ────────────────────────────────────────────────

        private void BuildRelayBanks()
        {
            for (int bank = 1; bank <= 4; bank++)
            {
                var bankVm = new RelayBankVm { Bank = bank };
                for (int ch = 0; ch <= 7; ch++)
                {
                    int channel = bank * 100 + ch;
                    int reverse = bank * 100 + 8 + ch;
                    var chVm = new RelayChannelVm { Index = ch, Channel = channel, ReverseChannel = reverse, ParentBank = bankVm };
                    chVm.H.Name = $"B{bank}{ch}_H";
                    chVm.L.Name = $"B{bank}{ch}_L";
                    bankVm.Channels.Add(chVm);
                }
                bankVm.ComH.Name = $"B{bank}_COM_H";
                bankVm.ComL.Name = $"B{bank}_COM_L";
                RelayBanks.Add(bankVm);
            }
        }

        private void BuildNamedRelays()
        {
            foreach (var name in new[] { "LPR1", "LPR2", "HPR1", "SSR1" })
                PowerRelays.Add(new NamedRelayVm { Name = name });

            foreach (var name in new[] { "OC1", "OC2", "OC3" })
                OcRelays.Add(new NamedRelayVm { Name = name });
        }

        private void BuildDigitalPorts()
        {
            for (int port = 0; port <= 1; port++)
            {
                var portVm = new DigitalPortVm { Port = port };
                for (int bit = 7; bit >= 0; bit--)
                {
                    var bitVm = new DigitalBitVm { Bit = bit };
                    string key = $"PORT{port}:BIT{bit}";
                    bitVm.Signal.Name = _friendlyNames.TryGetValue(key, out var friendly)
                        ? friendly
                        : $"PORT{port}.BIT{bit}";
                    portVm.Bits.Add(bitVm);
                }
                DigitalPorts.Add(portVm);
            }
        }

        // Only pins SignalMap actually names end up here — replaces the old
        // generic "every DEVICE0-3 x GP0-7" grid, most of which was never
        // physically meaningful on the real board.
        private void BuildNamedGpios()
        {
            foreach (var kvp in _friendlyNames)
            {
                if (!kvp.Key.StartsWith("DEVICE")) continue;
                NamedGpios.Add(new NamedGpioVm { Name = kvp.Value });
            }
        }

        // Which config values are displayed per bus, and the SCPI query that reads each
        // one. Label is what's shown in the UI; Query is what RefreshAll polls.
        private static readonly Dictionary<string, (string Label, string Query)[]> TelecomParamDefs = new()
        {
            ["I2C"] = new[]
            {
                ("ADDRESS", "COM:I2C:ADDRESS?"),
                ("BAUDRATE", "COM:I2C:BAUDRATE?"),
                ("DATABITS", "COM:I2C:DATABITS?"),
            },
            ["SPI"] = new[]
            {
                ("BAUDRATE", "COM:SPI:BAUDRATE?"),
                ("CS", "COM:SPI:CS?"),
                ("DATABITS", "COM:SPI:DATABITS?"),
                ("MODE", "COM:SPI:MODE?"),
            },
            ["SERIAL"] = new[]
            {
                ("BAUDRATE", "COM:SERIAL:BAUDRATE?"),
                ("PROTOCOL", "COM:SERIAL:PROTOCOL?"),
                ("EOL", "COM:SERIAL:EOL?"),
                ("HANDSHAKE", "COM:SERIAL:HANDSHAKE?"),
                ("TIMEOUT", "COM:SERIAL:TIMEOUT?"),
            },
        };

        // I2C, SPI and SERIAL are the buses reported by COM:INITIALIZE:STATUS? on this
        // board (800-1010). Read-only here — enable/disable is driven by whatever SCPI
        // master (e.g. the OpenTAP driver) sends the ENABLE/DISABLE command, not by this UI.
        private void BuildTelecomBuses()
        {
            foreach (var name in new[] { "I2C", "SPI", "SERIAL" })
            {
                var busVm = new TelecomBusVm { Name = name };
                if (TelecomParamDefs.TryGetValue(name, out var defs))
                    foreach (var (label, _) in defs)
                        busVm.Params.Add(new TelecomParamVm { Label = label });
                TelecomBuses.Add(busVm);
            }
        }

        // Label -> query command, one array per analog subsystem group.
        // DAC/PWR:CAL and DAC:SAVE are write-only actions on this board (no matching
        // query in the XML), so they're intentionally absent — only ADC/DAC/POWER
        // values that can actually be read back are listed here.
        private static readonly (string Label, string Query)[] AdcChannelDefs =
        {
            ("ADC0", "ANALOG:ADC0:VOLT?"),
            ("ADC1", "ANALOG:ADC1:VOLT?"),
            ("VSYS", "ANALOG:ADC:VSYS?"),
            ("TEMP", "ANALOG:ADC:TEMP?"),
        };

        private static readonly (string Label, string Query)[] DacChannelDefs =
        {
            ("VOLT", "ANALOG:DAC:VOLT?"),
        };

        private static readonly (string Label, string Query)[] PowerChannelDefs =
        {
            ("VOLT(Vdc)", "ANALOG:PWR:VOLT?"),
            ("SHUNT(Vdc)", "ANALOG:PWR:SHUNT?"),
            ("CURRENT(mA)", "ANALOG:PWR:IMA?"),
            ("POWER(mW)", "ANALOG:PWR:PMW?"),
        };

        private void BuildAnalogChannels()
        {
            foreach (var (label, _) in AdcChannelDefs) AdcChannels.Add(new TelecomParamVm { Label = label });
            foreach (var (label, _) in DacChannelDefs) DacChannels.Add(new TelecomParamVm { Label = label });
            foreach (var (label, _) in PowerChannelDefs) PowerChannels.Add(new TelecomParamVm { Label = label });
        }

        private void LoadSignalMap(string path)
        {
            var doc = XDocument.Load(path);
            foreach (var el in doc.Descendants("Signal"))
            {
                string pinRef = (string?)el.Attribute("pinRef") ?? "";
                string name = (string?)el.Attribute("name") ?? "";
                string kind = (string?)el.Attribute("kind") ?? "";
                string address = (string?)el.Attribute("address") ?? "";
                string get = (string?)el.Attribute("get") ?? "";
                string set = (string?)el.Attribute("set") ?? "";

                // Only store get commands that are fully resolved (no leftover
                // {placeholder} for an unknown address) — unresolved templates
                // stay blank, so DUT faults on them are simply no-ops.
                string resolvedGet = (!string.IsNullOrEmpty(get) && !get.Contains('{')) ? get : "";
                Signals.Add(new SignalRow { PinRef = pinRef, Name = name, Kind = kind, Address = address, GetCommand = resolvedGet, SetCommand = set });

                // Friendly-name lookup keys, built from address for the two kinds
                // the live panels care about:
                if (kind == "Gpio" && address.StartsWith("DEVICE"))
                    _friendlyNames[address] = name;               // "DEVICE1:GP8" -> "PS1_IO8"
                else if (kind == "DigitalBit" && address.Contains(':'))
                {
                    var parts = address.Split(':');
                    _friendlyNames[$"PORT{parts[0]}:BIT{parts[1]}"] = name; // "0:7" -> "PORT0:BIT7"
                }
            }
        }

        // ── Live refresh ────────────────────────────────────────────────

        /// <summary>Silence from the real SCPI master after which the Telecom / Analog values are cleared.</summary>
        private static readonly TimeSpan MasterIdleTimeout = TimeSpan.FromSeconds(10);

        private void RefreshAll()
        {
            foreach (var bank in RelayBanks)
            {
                foreach (var ch in bank.Channels)
                {
                    if (TryQuery($"ROUTE:CHANNEL:STATE? (@{ch.Channel})", out var v))
                    {
                        ch.H.IsActive = v == "1";
                        ch.L.IsActive = v == "1"; // same physical relay closes both H and L
                    }
                }

                // Bank-wide reverse relay. Triggered only by a Single-Low address
                // (108-115 etc.) or ROUTE:CLOSE:REV BANKn — never by which/how many
                // channels are closed. ComH/ComL both mirror it directly (they light
                // together, not exclusively) and it also drives the "H L" -> "L H"
                // label swap below.
                if (TryQuery($"ROUTE:REV:STATE? BANK{bank.Bank}", out var revVal))
                    bank.IsReversed = revVal == "1";
                bank.ComH.IsActive = bank.IsReversed;
                bank.ComL.IsActive = bank.IsReversed;
            }

            foreach (var r in PowerRelays)
                if (TryQuery($"ROUTE:STATE:PWR? {r.Name}", out var v))
                    r.IsActive = v == "1";

            foreach (var r in OcRelays)
                if (TryQuery($"ROUTE:STATE:OC? {r.Name}", out var v))
                    r.IsActive = v == "1";

            foreach (var port in DigitalPorts)
            {
                if (TryQuery($"DIGITAL:IN:PORT{port.Port}?", out var v)
                    && byte.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var portVal))
                {
                    foreach (var b in port.Bits)
                        b.Signal.IsActive = (portVal & (1 << b.Bit)) != 0;
                }

                if (TryQuery($"DIGITAL:DIRECTION:PORT{port.Port}?", out var d)
                    && byte.TryParse(d, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var dirVal))
                {
                    foreach (var b in port.Bits)
                        b.IsOutput = (dirVal & (1 << b.Bit)) != 0;
                }
            }

            foreach (var g in NamedGpios)
            {
                // g.Name is the friendly name; recover the DEVICEd:GPn key to query.
                foreach (var kvp in _friendlyNames)
                {
                    if (kvp.Value != g.Name || !kvp.Key.StartsWith("DEVICE")) continue;
                    var addr = kvp.Key.Replace("DEVICE", "").Replace(":GP", ":");
                    var parts = addr.Split(':');
                    if (TryQuery($"GPIO:IN:DEVICE{parts[0]}:GP{parts[1]}?", out var v))
                        g.IsActive = v == "1";
                    if (TryQuery($"GPIO:DIRECTION:DEVICE{parts[0]}:GP{parts[1]}?", out var dir))
                        g.IsOutput = dir == "1";
                    break;
                }
            }

            if (TryQuery("SYSTEM:OUTPUT?", out var o)) OutputOn = o == "1";
            if (TryQuery("SYSTEM:LED:ERROR?", out var led)) ErrorLedOn = led == "1";

            // Fixed power rails (e.g. PWR_5V) are gated by their own named relay
            // (e.g. 5V_UUT) rather than a routing contact group - poll that relay's
            // query directly. A PsuRail with no get command (none defined yet) falls
            // back to mirroring the system output-enable state.
            foreach (var s in Signals.Where(s => s.Kind == "PsuRail"))
            {
                if (!string.IsNullOrEmpty(s.GetCommand) && TryQuery(s.GetCommand, out var railVal))
                    s.IsActive = railVal == "1";
                else
                    s.IsActive = OutputOn;
            }

            // The master (OpenTAP) is considered gone once it has been silent for MasterIdleTimeout: the values it last
            // set or received are forgotten, so the Telecom / Analog read-outs go back to "—" instead of staying forever.
            if (_sim.LastExternalCommandUtc is DateTime lastCmd && DateTime.UtcNow - lastCmd > MasterIdleTimeout)
                _sim.ClearLastResponses();

            foreach (var bus in TelecomBuses)
            {
                if (TryQuery($"COM:INITIALIZE:STATUS? {bus.Name}", out var v))
                    bus.IsEnabled = v == "1";

                // Passive read only: shows the last value the real SCPI master actually
                // set/queried, never the XML's static default before that ever happened.
                if (TelecomParamDefs.TryGetValue(bus.Name, out var defs))
                {
                    for (int i = 0; i < defs.Length && i < bus.Params.Count; i++)
                        bus.Params[i].Value = _sim.TryPeekLastResponse(defs[i].Query, out var pv) ? pv : "—";
                }
            }

            // Same passive-only rule for analog readouts: a {RAND} channel must show
            // exactly what the real master last received, not a fresh number rolled by
            // our own display refresh — so this never calls TryQuery/GetFullResponse.
            RefreshAnalogGroup(AdcChannels, AdcChannelDefs);
            RefreshAnalogGroup(DacChannels, DacChannelDefs);
            RefreshAnalogGroup(PowerChannels, PowerChannelDefs);
        }

        private void RefreshAnalogGroup(ObservableCollection<TelecomParamVm> channels, (string Label, string Query)[] defs)
        {
            for (int i = 0; i < defs.Length && i < channels.Count; i++)
                channels[i].Value = _sim.TryPeekLastResponse(defs[i].Query, out var v) ? FormatAnalog(v) : "—";
        }

        // The simulator answers in native SCPI scientific notation (e.g. "+1.23456780E+00"),
        // which is correct on the wire but noisy for the UI — round to 3 decimals for display.
        // Falls back to the raw text unchanged if it isn't a parseable number.
        private static string FormatAnalog(string raw)
        {
            return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                ? d.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)
                : raw;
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
    }
}
