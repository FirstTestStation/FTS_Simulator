using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    /// <summary>
    /// Simulated devices living INSIDE the DUT, declared in the DutProfile XML as
    /// &lt;Device type="..." name="..."&gt; elements. Every device exposes named
    /// NODES that a &lt;Wire&gt; can connect to, exactly like any other pin:
    ///
    ///   VoltageSource  one node per &lt;Output&gt; (name chosen in the XML). Each is a
    ///                  live "PowerRail" driver, so it can feed ADC pins, DMM/Scope
    ///                  probes and relay/bank contacts through the existing wiring.
    ///   I2cSlave       nodes {name}_SDA, {name}_SCL.
    ///   SpiSlave       nodes {name}_SCLK, {name}_MOSI, {name}_MISO, {name}_CS.
    ///   SerialDevice   nodes {name}_TX, {name}_RX.
    ///   (any other type)  parallel logic parts (MC14599B, 74HC138, SN74ACT164...):
    ///                  defined by DevicesTypes\{type}.xml next to the DutProfile - see
    ///                  "Generic logic devices" below. No C# needed per part.
    ///
    /// A bus device only answers the InterconnectIO's COM:* commands while its
    /// nodes are really wired (through any chain of Wires) to the box's own bus
    /// pins (I2C_SDA, USPI0_CLK, SERIAL_TX, ...). A wire cut by a &lt;Fault&gt; makes it
    /// go silent, like a real broken cable.
    /// </summary>
    /// <summary>What DutView shows for one simulated device: a box with its name.</summary>
    public sealed class DutDeviceBox
    {
        public string Name { get; init; } = "";
        public string Kind { get; init; } = "";   // e.g. "I2C SLAVE"
        public string Detail { get; init; } = ""; // e.g. "addr 0x20 | SDA SCL"
        public string Tip => $"{Kind}: {Detail}";  // tooltip on the compact box
    }

    public partial class DutViewModel
    {
        /// <summary>One box per simulated device of the loaded profile (bound by DutView).</summary>
        public ObservableCollection<DutDeviceBox> Devices { get; } = new();

        private static DutDeviceBox DescribeDevice(SimDevice dev)
        {
            string Nodes() => string.Join(" ", dev.Nodes.Select(n =>
                n.StartsWith(dev.Name + "_", StringComparison.OrdinalIgnoreCase) ? n.Substring(dev.Name.Length + 1) : n));

            return dev switch
            {
                VoltageSourceDevice vs => new DutDeviceBox { Name = vs.Name, Kind = "VOLTAGE SOURCE", Detail = $"{vs.Outputs.Count} outputs" },
                I2cSlaveDevice i2c => new DutDeviceBox { Name = i2c.Name, Kind = "I2C SLAVE", Detail = $"addr 0x{i2c.Address:X2} | {Nodes()}" },
                SpiSlaveDevice spi => new DutDeviceBox { Name = spi.Name, Kind = "SPI SLAVE", Detail = Nodes() },
                SerialSimDevice ser => new DutDeviceBox { Name = ser.Name, Kind = "SERIAL DEVICE", Detail = Nodes() },
                LogicDevice logic => new DutDeviceBox { Name = logic.Name, Kind = logic.Type.Name.ToUpperInvariant(), Detail = Nodes() },
                _ => new DutDeviceBox { Name = dev.Name, Kind = "DEVICE", Detail = Nodes() }
            };
        }

        // ── Device model ────────────────────────────────────────────────────

        private abstract class SimDevice
        {
            public string Name { get; init; } = "";
            public abstract IEnumerable<string> Nodes { get; }
        }

        private sealed class VoltageSourceDevice : SimDevice
        {
            public Dictionary<string, double> Outputs { get; } = new(StringComparer.OrdinalIgnoreCase);
            public override IEnumerable<string> Nodes => Outputs.Keys;
        }

        /// <summary>Sparse byte-addressed memory shared by I2cSlaveDevice and
        /// SpiSlaveDevice: explicit writes/&lt;Register&gt; override, &lt;Fill&gt; ranges
        /// cover a span, anything else answers DefaultValue - exactly like a real EEPROM
        /// or register file where every address always has SOME content.</summary>
        private sealed class AddressedMemory
        {
            public long DefaultValue { get; set; }
            public List<(int From, int To, long Value)> Fills { get; } = new();
            private readonly Dictionary<int, long> _cells = new();

            public long Read(int addr)
            {
                if (_cells.TryGetValue(addr, out long v)) return v;
                for (int i = Fills.Count - 1; i >= 0; i--) // last matching <Fill> wins
                    if (addr >= Fills[i].From && addr <= Fills[i].To) return Fills[i].Value;
                return DefaultValue;
            }

            public void Write(int addr, long value) => _cells[addr] = value;
        }

        /// <summary>Combines address bytes into one integer, most-significant byte first
        /// (so a 1-byte address is just that byte; a 2-byte address is byte0&lt;&lt;8|byte1).</summary>
        private static int CombineAddressBytes(IEnumerable<int> bytes)
        {
            int addr = 0;
            foreach (int b in bytes) addr = (addr << 8) | (b & 0xFF);
            return addr;
        }

        private sealed class I2cSlaveDevice : SimDevice
        {
            public int Address { get; init; }
            public bool Invert { get; init; } = true; // false -> echo the written byte as-is
            public AddressedMemory Memory { get; } = new();
            public string Sda => Name + "_SDA";
            public string Scl => Name + "_SCL";
            public override IEnumerable<string> Nodes => new[] { Sda, Scl };
        }

        private sealed class SpiSlaveDevice : SimDevice
        {
            public bool Invert { get; init; } = true; // false -> echo the word back as-is
            public AddressedMemory Memory { get; } = new();
            public string Sclk => Name + "_SCLK";
            public string Mosi => Name + "_MOSI";
            public string Miso => Name + "_MISO";
            public string Cs => Name + "_CS";
            public override IEnumerable<string> Nodes => new[] { Sclk, Mosi, Miso, Cs };
        }

        private sealed class SerialSimDevice : SimDevice
        {
            public bool Echo { get; init; } = true; // no matching rule -> reply with what was received
            public bool CtsAsserted { get; init; } = true; // device's own CTS line: ready to receive
            public List<(string Send, string Reply)> Rules { get; } = new();
            public string? Pending;                 // reply waiting for the next COM:SERIAL:READ?
            public string Tx => Name + "_TX";
            public string Rx => Name + "_RX";
            public string Rts => Name + "_RTS"; // device output -> wired to the box's SERIAL_CTS
            public string Cts => Name + "_CTS"; // device input  -> wired to the box's SERIAL_RTS
            public override IEnumerable<string> Nodes => new[] { Tx, Rx, Rts, Cts };
        }

        /// <summary>One output of a VoltageSource — a fixed, always-live ideal source.</summary>
        private sealed class VoltageOutputSource : ILiveSignalSource, IResistiveLoadTarget
        {
            private readonly double _volts;
            public VoltageOutputSource(double volts) => _volts = volts;

            public double LoadResistance { get; set; } = 1_000_000.0;
            public double Voltage => _volts;
            public double Current => _volts / Math.Max(LoadResistance, 0.01);
            public bool IsLive => true;
        }

        // Replaced (never mutated) on every profile load: the SCPI thread reads these
        // through InterceptBusCommand while the UI thread may be loading another profile.
        private List<SimDevice> _devices = new();
        private List<DutWireDef> _effectiveWires = new();

        // Bus configuration last set by the master (observed, never answered here).
        private int? _busI2cAddress;
        private int _busI2cDataBits = 8;
        private int _busSpiDataBits = 8;
        private bool _busHandshakeEnabled;

        private readonly HashSet<string> _warnedDeviceKeys = new(StringComparer.Ordinal);

        // The InterconnectIO's own bus pins (SignalMap "Debug" rows). They carry no
        // value, they only exist so a Wire can tie them to a device node.
        private static readonly HashSet<string> BoxBusPins = new(StringComparer.OrdinalIgnoreCase)
        {
            "I2C_SDA", "I2C_SCL",
            "USPI0_CLK", "USPI0_TX", "USPI0_RX", "USPI0_CS",
            "SERIAL_TX", "SERIAL_RX", "SERIAL_RTS", "SERIAL_CTS"
        };

        // ── Loading ─────────────────────────────────────────────────────────

        private void WarnDevice(string message)
        {
            string msg = $"[DutDevice] {message}";
            Console.WriteLine(msg);
            LogToFile(msg);
        }

        /// <summary>Parses the &lt;Memory default="..."/&gt;, &lt;Fill from="" to="" value=""/&gt;
        /// and &lt;Register key="" value=""/&gt; children shared by I2cSlave and SpiSlave.
        /// &lt;Register&gt; accepts a multi-byte key (address bytes, MSB first) and a
        /// multi-byte value (written starting at that address, one byte per value).</summary>
        private void ParseAddressedMemory(XElement el, AddressedMemory mem, string label)
        {
            var memEl = el.Element("Memory");
            if (memEl != null && TryParseInt(memEl.Attribute("default")?.Value, out int def))
                mem.DefaultValue = def;

            foreach (var f in el.Elements("Fill"))
            {
                if (!TryParseInt(f.Attribute("from")?.Value, out int from) ||
                    !TryParseInt(f.Attribute("to")?.Value, out int to) ||
                    !TryParseInt(f.Attribute("value")?.Value, out int value))
                {
                    WarnDevice($"{label}: <Fill> needs from, to and value - skipped.");
                    continue;
                }
                mem.Fills.Add((from, to, value));
            }

            foreach (var r in el.Elements("Register"))
            {
                if (!TryParseIntList(r.Attribute("key")?.Value, out int[] key) ||
                    !TryParseIntList(r.Attribute("value")?.Value, out int[] value))
                {
                    WarnDevice($"{label}: <Register> needs key and value - skipped.");
                    continue;
                }
                int addr = CombineAddressBytes(key);
                for (int i = 0; i < value.Length; i++)
                    mem.Write(addr + i, value[i]);
            }
        }

        private void LoadDevices(string dutProfilePath)
        {
            var devices = new List<SimDevice>();

            var doc = XDocument.Load(dutProfilePath);
            foreach (var el in doc.Root?.Elements("Device") ?? Enumerable.Empty<XElement>())
            {
                string type = (el.Attribute("type")?.Value ?? "").Trim();
                string name = (el.Attribute("name")?.Value ?? "").Trim();
                if (name.Length == 0)
                {
                    WarnDevice($"<Device type=\"{type}\"> has no name - skipped.");
                    continue;
                }

                switch (type.ToLowerInvariant())
                {
                    case "voltagesource":
                        {
                            var dev = new VoltageSourceDevice { Name = name };
                            foreach (var o in el.Elements("Output"))
                            {
                                string outName = (o.Attribute("name")?.Value ?? "").Trim();
                                if (outName.Length == 0 ||
                                    !double.TryParse(o.Attribute("volts")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double volts))
                                {
                                    WarnDevice($"VoltageSource '{name}': <Output> needs name and volts - skipped.");
                                    continue;
                                }
                                dev.Outputs[outName] = volts;
                            }
                            devices.Add(dev);
                            break;
                        }

                    case "i2cslave":
                        {
                            if (!TryParseInt(el.Attribute("address")?.Value, out int address))
                            {
                                WarnDevice($"I2cSlave '{name}': missing/invalid address - skipped.");
                                continue;
                            }
                            string response = (el.Attribute("response")?.Value ?? "invert").Trim();
                            var dev = new I2cSlaveDevice
                            {
                                Name = name,
                                Address = address,
                                Invert = !string.Equals(response, "echo", StringComparison.OrdinalIgnoreCase)
                            };
                            ParseAddressedMemory(el, dev.Memory, $"I2cSlave '{name}'");
                            devices.Add(dev);
                            break;
                        }

                    case "spislave":
                        {
                            string response = (el.Attribute("response")?.Value ?? "invert").Trim();
                            var dev = new SpiSlaveDevice
                            {
                                Name = name,
                                Invert = !string.Equals(response, "echo", StringComparison.OrdinalIgnoreCase)
                            };
                            ParseAddressedMemory(el, dev.Memory, $"SpiSlave '{name}'");
                            devices.Add(dev);
                            break;
                        }

                    case "serialdevice":
                        {
                            string echo = (el.Attribute("echo")?.Value ?? "true").Trim();
                            string cts = (el.Attribute("cts")?.Value ?? "high").Trim(); // device's own CTS line at load time
                            var dev = new SerialSimDevice
                            {
                                Name = name,
                                Echo = !string.Equals(echo, "false", StringComparison.OrdinalIgnoreCase),
                                CtsAsserted = !string.Equals(cts, "low", StringComparison.OrdinalIgnoreCase)
                            };
                            foreach (var r in el.Elements("Rule"))
                                dev.Rules.Add(((r.Attribute("send")?.Value ?? ""), (r.Attribute("reply")?.Value ?? "")));
                            devices.Add(dev);
                            break;
                        }

                    default:
                        {
                            var logicType = LoadLogicDeviceType(type, dutProfilePath);
                            if (logicType == null)
                            {
                                WarnDevice($"Unknown device type '{type}' for '{name}' - skipped.");
                                break;
                            }
                            var ldev = new LogicDevice { Name = name, Type = logicType };
                            foreach (var p in logicType.Pins)
                            {
                                string? attrVal = el.Attributes()
                                    .FirstOrDefault(a => string.Equals(a.Name.LocalName, p.Pin, StringComparison.OrdinalIgnoreCase))
                                    ?.Value?.Trim();
                                bool tie = p.TieDefault;
                                if (attrVal != null)
                                {
                                    if (string.Equals(attrVal, "high", StringComparison.OrdinalIgnoreCase) || attrVal is "1" or "true") tie = true;
                                    else if (string.Equals(attrVal, "low", StringComparison.OrdinalIgnoreCase) || attrVal is "0" or "false") tie = false;
                                }
                                ldev.Ties[p.Pin] = tie;
                            }
                            devices.Add(ldev);
                            break;
                        }
                }
            }

            _devices = devices;
            _logicDevices = devices.OfType<LogicDevice>().ToArray();
            Devices.Clear();
            foreach (var dev in devices)
                Devices.Add(DescribeDevice(dev));
            _busI2cAddress = null;
            _busI2cDataBits = 8;
            _busSpiDataBits = 8;
            lock (_warnedDeviceKeys) _warnedDeviceKeys.Clear();
        }

        // ── Pin resolution (called first thing by ResolvePin) ───────────────

        /// <summary>Resolves a device node, or one of the InterconnectIO's bus pins, to a
        /// pin a Wire can use. Voltage outputs are live "PowerRail" drivers; every bus
        /// node is a plain "BusNode" whose only role is being connected (see IsConnected).</summary>
        private ResolvedPin? ResolveDevicePin(string bare)
        {
            if (BoxBusPins.Contains(bare))
                return new ResolvedPin(bare, "BusNode");

            foreach (var dev in _devices)
            {
                if (dev is VoltageSourceDevice vs)
                {
                    if (vs.Outputs.TryGetValue(bare, out double volts))
                        return new ResolvedPin(new VoltageOutputSource(volts), "PowerRail");
                }
                else if (dev.Nodes.Any(n => string.Equals(n, bare, StringComparison.OrdinalIgnoreCase)))
                {
                    return new ResolvedPin(bare, "BusNode");
                }
            }
            return null;
        }

        /// <summary>True when two pins belong to the same net through the profile's
        /// CURRENT wires (fault-cut wires already removed by ApplyWires). Relay state is
        /// deliberately ignored: a bus line is a plain cable here.</summary>
        private bool IsConnected(string a, string b)
        {
            var wires = _effectiveWires;
            static string Norm(string s) => s.Trim().TrimEnd('+', '-');

            string target = Norm(b);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Norm(a) };
            var queue = new Queue<string>();
            queue.Enqueue(Norm(a));

            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                if (string.Equals(cur, target, StringComparison.OrdinalIgnoreCase))
                    return true;

                foreach (var w in wires)
                {
                    string from = Norm(w.From), to = Norm(w.To);
                    string? next = string.Equals(from, cur, StringComparison.OrdinalIgnoreCase) ? to
                                 : string.Equals(to, cur, StringComparison.OrdinalIgnoreCase) ? from
                                 : null;
                    if (next != null && visited.Add(next))
                        queue.Enqueue(next);
                }
            }
            return false;
        }

        // ── Generic address-selected logic device (data-driven, /DevicesTypes/{type}.xml) ──
        //
        // Covers parts shaped like the MC14599B: an address bus selects one cell of a
        // 1-bit-per-address memory; a handful of control pins gate reads/writes. Not a
        // general logic simulator - arbitrary combinational parts (counters, ALUs) are
        // out of scope. See /DevicesTypes/MC14599B.xml for the reference definition.

        /// <summary>Parsed once per type name and cached; shared by every instance of
        /// that type in the profile.</summary>
        private sealed class LogicDeviceType
        {
            public string Name = "";
            // (pin name, dir "in"/"out"/"inout", default tie level when unwired)
            public List<(string Pin, string Dir, bool TieDefault)> Pins = new();
            public string MemoryName = "mem";
            public int MemoryBits;
            public string[] AddressPins = Array.Empty<string>(); // MSB..LSB, as written in the XML
            // (pin, expression, optional "when" gate, optional literal for when when is false)
            public List<(string Pin, string Expr, string? When, string? WhenFalse)> Outputs = new();
            // First matching row wins, like a real truth table read top to bottom.
            public List<(string When, string Do)> Rules = new();
        }

        private sealed class LogicDevice : SimDevice
        {
            public LogicDeviceType Type = null!;
            public Dictionary<string, bool> Ties = new(StringComparer.OrdinalIgnoreCase);
            public long Memory; // bit n = memory cell at address n
            public readonly object Sync = new();
            public volatile Dictionary<string, List<SignalRow>> Bound = new(StringComparer.OrdinalIgnoreCase);
            // Pin levels as of the end of the previous EvaluateLogicDevices() pass - only
            // used by Rule "when" (CLK:rise/CLK:fall); Output "when" stays level-only.
            public Dictionary<string, bool> PrevLevels = new(StringComparer.OrdinalIgnoreCase);
            public string NodeName(string pin) => Name + "_" + pin;
            public override IEnumerable<string> Nodes => Type.Pins.Select(p => NodeName(p.Pin));
        }

        private readonly Dictionary<string, LogicDeviceType?> _logicDeviceTypeCache = new(StringComparer.OrdinalIgnoreCase);
        private LogicDevice[] _logicDevices = Array.Empty<LogicDevice>();

        /// <summary>Loads and caches a /DevicesTypes/{type}.xml definition, looked up first
        /// next to the DutProfile, then next to the executable. Returns null (cached) if
        /// no such file exists or it fails to parse.</summary>
        private LogicDeviceType? LoadLogicDeviceType(string type, string dutProfilePath)
        {
            if (_logicDeviceTypeCache.TryGetValue(type, out var cached)) return cached;

            string? path = null;
            string? dir = Path.GetDirectoryName(dutProfilePath);
            if (dir != null)
            {
                string candidate = Path.Combine(dir, "DevicesTypes", type + ".xml");
                if (File.Exists(candidate)) path = candidate;
            }
            if (path == null)
            {
                string candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DevicesTypes", type + ".xml");
                if (File.Exists(candidate)) path = candidate;
            }
            if (path == null)
            {
                _logicDeviceTypeCache[type] = null;
                return null;
            }

            try
            {
                var root = XDocument.Load(path).Root;
                if (root == null) { _logicDeviceTypeCache[type] = null; return null; }

                var t = new LogicDeviceType { Name = type };

                foreach (var p in root.Elements("Pin"))
                {
                    string pname = (p.Attribute("name")?.Value ?? "").Trim();
                    if (pname.Length == 0) continue;
                    string dirAttr = (p.Attribute("dir")?.Value ?? "in").Trim().ToLowerInvariant();
                    bool tieDefault = string.Equals((p.Attribute("tie")?.Value ?? "low").Trim(), "high", StringComparison.OrdinalIgnoreCase);
                    t.Pins.Add((pname, dirAttr, tieDefault));
                }

                var mem = root.Element("Memory");
                if (mem != null)
                {
                    t.MemoryName = (mem.Attribute("name")?.Value ?? "mem").Trim();
                    int.TryParse(mem.Attribute("bits")?.Value, out t.MemoryBits);
                }

                var addr = root.Element("AddressBus");
                if (addr != null)
                    t.AddressPins = (addr.Attribute("pins")?.Value ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim()).ToArray();

                foreach (var o in root.Elements("Output"))
                {
                    string pinPattern = (o.Attribute("pin")?.Value ?? "").Trim();
                    string expr = (o.Attribute("expr")?.Value ?? "").Trim();
                    string? when = o.Attribute("when")?.Value;
                    string? whenFalse = o.Attribute("whenFalse")?.Value;
                    string? nRange = o.Attribute("n")?.Value; // "0..7" expands {n} in pin/expr
                    if (pinPattern.Contains("{n}") && nRange != null)
                    {
                        var parts = nRange.Split("..");
                        if (parts.Length == 2 && int.TryParse(parts[0], out int lo) && int.TryParse(parts[1], out int hi))
                            for (int i = lo; i <= hi; i++)
                                t.Outputs.Add((pinPattern.Replace("{n}", i.ToString()), expr.Replace("{n}", i.ToString()), when, whenFalse));
                    }
                    else
                    {
                        t.Outputs.Add((pinPattern, expr, when, whenFalse));
                    }
                }

                foreach (var r in root.Elements("Rule"))
                    t.Rules.Add(((r.Attribute("when")?.Value ?? "").Trim(), (r.Attribute("do")?.Value ?? "").Trim()));

                _logicDeviceTypeCache[type] = t;
                return t;
            }
            catch (Exception ex)
            {
                WarnDevice($"DeviceType '{type}': failed to load '{path}' - {ex.Message}");
                _logicDeviceTypeCache[type] = null;
                return null;
            }
        }


        //
        // ── MC14599B latch (hardcoded, unaffected by the generic engine above) ──
        //
        // Pull model, like the rest of this file. The latch is level-sensitive, so its
        // state is recomputed from the CURRENT level of its input nets:
        //   - at the start of every SCPI command (InterceptBusCommand) — that samples the
        //     state left by the previous command, so a WD low pulse spread over two
        //     DIGITAL:OUT commands is seen;
        //   - whenever a wired digital-port bit is read (providers below).
        // A net is driven by the InterconnectIO port bit wired to it, if that bit is set
        // to OUTPUT (same "DIGITAL:DIRECTION == 1 means OUTPUT" convention as
        // RegisterBidirectionalDigitalNets). Only PRn_m port bits are supported.

        [ThreadStatic] private static bool _evaluatingLogicDevices;

        private static string DirectionQuery(SignalRow s) =>
            s.GetCommand!.Replace("DIGITAL:IN:", "DIGITAL:DIRECTION:");

        private bool IsBoxBitOutput(SignalRow s) =>
            (_io.Simulator.GetRawQueryValue(DirectionQuery(s)) ?? "").Trim() == "1";

        private bool BoxBitLevel(SignalRow s) =>
            (_io.Simulator.GetRawQueryValue(s.GetCommand!) ?? "0").Trim() == "1";

        private void RegisterQueryProvider(string command, Func<string?> provider)
        {
            _io.Simulator.OverrideQueryProvider(command, provider);
            _digitalNetCommands.Add(command); // unregistered by the next ApplyWires; also makes the port aggregate read through it
        }

        /// <summary>Ports that contain at least one logic-device-bound bit, so
        /// RegisterDigitalPortAggregates also answers DIGITAL:IN:PORTn? for them.</summary>
        private IEnumerable<int> LogicBoundPorts()
        {
            var ports = new HashSet<int>();
            foreach (var d in _logicDevices)
                foreach (var rows in d.Bound.Values)
                    foreach (var r in rows)
                    {
                        var parts = (r.Address ?? "").Split(':'); // "port:bit"
                        if (parts.Length == 2 && int.TryParse(parts[0], out int port)) ports.Add(port);
                    }
            return ports;
        }

        // ── Generic logic devices (LogicDevice, driven by /DevicesTypes/*.xml) ──
        //
        // Same pull-model, same three-phase wiring as the MC14599B above:
        // BindLogicDevices (end of ApplyWires) -> RegisterLogicProviders (end of
        // ApplyWires, after Bind) -> EvaluateLogicDevices (start of every SCPI
        // command, and again whenever a bound query is actually read).

        /// <summary>Binds each logic-device node to the port bits wired to it.</summary>
        private void BindLogicDevices()
        {
            if (_logicDevices.Length == 0) return;
            var portBits = _io.Signals
                .Where(s => s.Kind == "DigitalBit" && !string.IsNullOrEmpty(s.GetCommand))
                .ToList();

            foreach (var d in _logicDevices)
            {
                var bound = new Dictionary<string, List<SignalRow>>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in d.Nodes)
                {
                    var rows = portBits.Where(r => IsConnected(r.Name, node)).ToList();
                    if (rows.Count > 0) bound[node] = rows;
                }
                d.Bound = bound;

                foreach (var p in d.Type.Pins)
                {
                    if (p.Dir == "power" || bound.ContainsKey(d.NodeName(p.Pin))) continue;
                    bool first;
                    lock (_warnedDeviceKeys) first = _warnedDeviceKeys.Add($"{d.Name}:logic:{p.Pin}");
                    if (first)
                        WarnDevice($"{d.Type.Name} '{d.Name}': {d.NodeName(p.Pin)} is not wired to a digital port bit - tied {(d.Ties.TryGetValue(p.Pin, out bool t) && t ? "high" : "low")}.");
                }
            }
        }

        /// <summary>Level of a logic-device pin: the driving port bit if there is one and
        /// it is configured as OUTPUT, the instance's tie level if the pin has no wire,
        /// low if it is wired but nothing currently drives it.</summary>
        private bool LogicInputLevel(LogicDevice d, string pin)
        {
            if (!d.Bound.TryGetValue(d.NodeName(pin), out var rows))
                return d.Ties.TryGetValue(pin, out bool tie) && tie;
            foreach (var r in rows)
                if (IsBoxBitOutput(r)) return BoxBitLevel(r);
            return false;
        }

        /// <summary>Value on the type's address bus (first pin listed = MSB).</summary>
        private int LogicAddress(LogicDevice d)
        {
            int addr = 0, n = d.Type.AddressPins.Length;
            for (int i = 0; i < n; i++)
                if (LogicInputLevel(d, d.Type.AddressPins[i])) addr |= 1 << (n - 1 - i);
            return addr;
        }

        /// <summary>"when" DSL: ';'-separated pin names, each optionally prefixed with '!'
        /// for "low". Empty/omitted means always true. Level-only - used for &lt;Output&gt;
        /// "when"; &lt;Rule&gt; "when" uses EvalRuleCondition below instead, which adds edges.</summary>
        private bool EvalLogicCondition(string when, LogicDevice d)
        {
            if (string.IsNullOrWhiteSpace(when)) return true;
            foreach (var term in when.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string t = term.Trim();
                bool negate = t.StartsWith("!");
                string pin = negate ? t.Substring(1) : t;
                if (LogicInputLevel(d, pin) == negate) return false;
            }
            return true;
        }

        /// <summary>"when" DSL for &lt;Rule&gt; only: same as EvalLogicCondition (level
        /// terms, ';'-separated, '!' for low), plus edge terms "PIN:rise" / "PIN:fall"
        /// comparing against the level PIN had at the end of the previous evaluation
        /// pass (first pass ever: no edge, since there is no "previous" yet).</summary>
        private bool EvalRuleCondition(string when, LogicDevice d, Dictionary<string, bool> current)
        {
            if (string.IsNullOrWhiteSpace(when)) return true;
            foreach (var term in when.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string t = term.Trim();
                bool negate = t.StartsWith("!");
                string body = negate ? t.Substring(1) : t;

                int colon = body.IndexOf(':');
                bool value;
                if (colon > 0)
                {
                    string pin = body.Substring(0, colon);
                    string kind = body.Substring(colon + 1);
                    bool cur = current.TryGetValue(pin, out bool cv) ? cv : LogicInputLevel(d, pin);
                    bool prev = d.PrevLevels.TryGetValue(pin, out bool pv) ? pv : cur; // no prior sample: no edge
                    value = kind.Equals("rise", StringComparison.OrdinalIgnoreCase) ? (!prev && cur)
                          : kind.Equals("fall", StringComparison.OrdinalIgnoreCase) ? (prev && !cur)
                          : false;
                }
                else
                {
                    value = current.TryGetValue(body, out bool lv) ? lv : LogicInputLevel(d, body);
                }
                if (value == negate) return false;
            }
            return true;
        }

        /// <summary>"do" DSL: ';'-separated statements. Supports "{mem}[*]=0|1"
        /// (clear/set every cell), "{mem}[addr]=PIN" (write the addressed cell from a
        /// pin's current level), and "{mem}=shift(PIN[&amp;PIN...])" (shift left by one,
        /// inserting the AND of one or more pin levels as the new bit 0).</summary>
        private void ExecLogicAction(string doStr, LogicDevice d)
        {
            foreach (var stmt in doStr.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string s = stmt.Trim();
                int eq = s.IndexOf('=');
                if (eq < 0) continue;
                string lhs = s.Substring(0, eq).Trim();
                string rhs = s.Substring(eq + 1).Trim();
                string mem = d.Type.MemoryName;

                if (string.Equals(lhs, $"{mem}[*]", StringComparison.OrdinalIgnoreCase))
                {
                    long mask = d.Type.MemoryBits >= 64 ? -1L : (1L << d.Type.MemoryBits) - 1;
                    d.Memory = rhs == "0" ? 0 : mask;
                }
                else if (string.Equals(lhs, $"{mem}[addr]", StringComparison.OrdinalIgnoreCase))
                {
                    int addr = LogicAddress(d);
                    if (LogicInputLevel(d, rhs)) d.Memory |= 1L << addr;
                    else d.Memory &= ~(1L << addr);
                }
                else if (string.Equals(lhs, mem, StringComparison.OrdinalIgnoreCase) &&
                         Regex.Match(rhs, @"^shift\((.+)\)$", RegexOptions.IgnoreCase) is { Success: true } sm)
                {
                    long mask = d.Type.MemoryBits >= 64 ? -1L : (1L << d.Type.MemoryBits) - 1;
                    bool bitIn = EvalLogicCondition(sm.Groups[1].Value.Replace('&', ';'), d);
                    d.Memory = ((d.Memory << 1) | (bitIn ? 1L : 0L)) & mask;
                }
                else
                {
                    WarnDevice($"{d.Type.Name} '{d.Name}': unsupported action '{s}' - ignored.");
                }
            }
        }

        private void EvaluateLogicDevices()
        {
            if (_logicDevices.Length == 0 || _evaluatingLogicDevices) return; 
            _evaluatingLogicDevices = true;
            try
            {
                foreach (var d in _logicDevices)
                {
                    lock (d.Sync)
                    {
                        // Snapshot every pin once so an edge decision is consistent for
                        // every rule in this pass, then becomes next pass's "previous".
                        var current = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                        foreach (var p in d.Type.Pins) current[p.Pin] = LogicInputLevel(d, p.Pin);

                        foreach (var (when, doStr) in d.Type.Rules)
                        {
                            if (!EvalRuleCondition(when, d, current)) continue;
                            ExecLogicAction(doStr, d);
                            break; // first matching row wins, like reading the table top to bottom
                        }

                        d.PrevLevels = current;
                    }
                }
            }
            finally { _evaluatingLogicDevices = false; }
        }

        /// <summary>"expr" DSL for &lt;Output&gt;: "{mem}[addr]" (the addressed cell),
        /// "{mem}[N]" (a fixed cell, for parallel outputs like Q0..Q7), or "addr==N" /
        /// "addr!=N" (pure address comparison, for decoders with no memory at all).</summary>
        private string? EvalLogicExpr(string expr, LogicDevice d)
        {
            string mem = d.Type.MemoryName;
            if (string.Equals(expr, $"{mem}[addr]", StringComparison.OrdinalIgnoreCase))
                lock (d.Sync) return ((d.Memory >> LogicAddress(d)) & 1) == 1 ? "1" : "0";

            var m = Regex.Match(expr, @"^" + Regex.Escape(mem) + @"\[(\d+)\]$", RegexOptions.IgnoreCase);
            if (m.Success)
                lock (d.Sync) return ((d.Memory >> int.Parse(m.Groups[1].Value)) & 1) == 1 ? "1" : "0";

            var cmp = Regex.Match(expr, @"^addr\s*(==|!=)\s*(\d+)$", RegexOptions.IgnoreCase);
            if (cmp.Success)
            {
                bool equal = LogicAddress(d) == int.Parse(cmp.Groups[2].Value);
                bool wantEqual = cmp.Groups[1].Value == "==";
                return equal == wantEqual ? "1" : "0";
            }

            return null; // unsupported expression - falls back to the box's own value
        }

        /// <summary>Registers a query provider for every bound &lt;Output&gt;. Called last
        /// in ApplyWires, after BindLogicDevices, so these win over any generic provider.</summary>
        private void RegisterLogicProviders()
        {
            foreach (var d in _logicDevices)
            {
                var dev = d;
                foreach (var (pin, expr, when, whenFalse) in dev.Type.Outputs)
                {
                    if (!dev.Bound.TryGetValue(dev.NodeName(pin), out var rows)) continue;
                    foreach (var r in rows)
                    {
                        var row = r;
                        RegisterQueryProvider(row.GetCommand!, () =>
                        {
                            // A bit the master has configured as OUTPUT is being driven BY
                            // the master, so its read-back must reflect what was written to
                            // it, never the device's own value (null falls through to that).
                            if (IsBoxBitOutput(row)) return null;
                            EvaluateLogicDevices();
                            if (when != null && !EvalLogicCondition(when, dev))
                                return whenFalse ?? _io.Simulator.GetRawQueryValue(row.GetCommand!);
                            return EvalLogicExpr(expr, dev) ?? _io.Simulator.GetRawQueryValue(row.GetCommand!);
                        });
                    }
                }
            }
        }

        // ── SCPI bus interception (InstSimulator.CommandInterceptor) ────────

        private static readonly Regex I2cAddressRegex = new(@"^COM:I2C:ADDRESS\s+(\S+)$", RegexOptions.Compiled);
        private static readonly Regex I2cDataBitsRegex = new(@"^COM:I2C:DATABITS\s+(\d+)$", RegexOptions.Compiled);
        private static readonly Regex SpiDataBitsRegex = new(@"^COM:SPI:DATABITS\s+(\d+)$", RegexOptions.Compiled);
        private static readonly Regex SerialHandshakeRegex = new(@"^COM:SERIAL:HANDSHAKE\s+(\S+)$", RegexOptions.Compiled);
        private static readonly Regex I2cWriteRegex = new(@"^COM:I2C:WRITE\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex I2cReadRegex = new(@"^COM:I2C:READ:LEN(\d+)\?\s*(.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SpiWriteRegex = new(@"^COM:SPI:WRITE\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SpiReadRegex = new(@"^COM:SPI:READ:LEN(\d+)\?\s*(.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SerialWriteRegex = new(@"^COM:SERIAL:WRITE\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SerialReadRegex = new(@"^COM:SERIAL:READ\?\s*(.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>First-chance handler installed on InstSimulator. Returns null when the
        /// command is not for a wired device (the simulator then answers exactly as it
        /// did before), "" for an acknowledged write, or the reply text for a read.</summary>
        private string? InterceptBusCommand(string command, string upperCmd)
        {
            EvaluateLogicDevices();
            Match m;

            // Observers only: remember what the master configured, never answer.
            if ((m = I2cAddressRegex.Match(upperCmd)).Success)
            {
                _busI2cAddress = TryParseInt(m.Groups[1].Value, out int addr) ? addr : null;
                return null;
            }
            if ((m = I2cDataBitsRegex.Match(upperCmd)).Success)
            {
                if (int.TryParse(m.Groups[1].Value, out int bits) && bits > 0 && bits <= 32)
                    _busI2cDataBits = bits;
                return null;
            }
            if ((m = SpiDataBitsRegex.Match(upperCmd)).Success)
            {
                if (int.TryParse(m.Groups[1].Value, out int bits) && bits > 0 && bits <= 32)
                    _busSpiDataBits = bits;
                return null;
            }
            if ((m = SerialHandshakeRegex.Match(upperCmd)).Success)
            {
                _busHandshakeEnabled = m.Groups[1].Value != "0";
                return null;
            }


            var devices = _devices;
            if (devices.Count == 0 || !upperCmd.StartsWith("COM:", StringComparison.Ordinal))
                return null;

            if ((m = I2cWriteRegex.Match(command)).Success)
                return I2cWrite(devices, ParseListOrEmpty(m.Groups[1].Value));
            if ((m = I2cReadRegex.Match(command)).Success)
                return I2cRead(devices, int.Parse(m.Groups[1].Value), ParseListOrEmpty(m.Groups[2].Value));

            if ((m = SpiWriteRegex.Match(command)).Success)
                return SpiWrite(devices, ParseListOrEmpty(m.Groups[1].Value));
            if ((m = SpiReadRegex.Match(command)).Success)
                return SpiRead(devices, int.Parse(m.Groups[1].Value), ParseListOrEmpty(m.Groups[2].Value).FirstOrDefault());

            if ((m = SerialWriteRegex.Match(command)).Success)
                return SerialWrite(devices, Unquote(m.Groups[1].Value));
            if ((m = SerialReadRegex.Match(command)).Success)
                return SerialRead(devices, m.Groups[1].Value);

            return null;
        }

        private I2cSlaveDevice? FindI2cDevice(List<SimDevice> devices) =>
            _busI2cAddress == null ? null : devices.OfType<I2cSlaveDevice>().FirstOrDefault(d =>
                d.Address == _busI2cAddress && IsConnected("I2C_SDA", d.Sda) && IsConnected("I2C_SCL", d.Scl));

        private string? I2cWrite(List<SimDevice> devices, int[] payload)
        {
            var dev = FindI2cDevice(devices);
            if (dev == null) return null;

            // [addr bytes..., value]: writes one byte at that address.
            if (payload.Length >= 2)
            {
                int addr = CombineAddressBytes(payload.Take(payload.Length - 1));
                long mask = _busI2cDataBits >= 32 ? 0xFFFFFFFFL : (1L << _busI2cDataBits) - 1;
                long raw = payload[^1];
                dev.Memory.Write(addr, (dev.Invert ? ~raw : raw) & mask);
            }
            return "";
        }

        private string? I2cRead(List<SimDevice> devices, int length, int[] payload)
        {
            var dev = FindI2cDevice(devices);
            if (dev == null) return null;

            int addr = CombineAddressBytes(payload);
            return string.Join(",", Enumerable.Range(0, Math.Max(length, 1))
                .Select(i => dev.Memory.Read(addr + i).ToString(CultureInfo.InvariantCulture)));
        }

        private List<SpiSlaveDevice> WiredSpiDevices(List<SimDevice> devices)
        {
            var result = new List<SpiSlaveDevice>();
            foreach (var d in devices.OfType<SpiSlaveDevice>())
            {
                bool clk = IsConnected("USPI0_CLK", d.Sclk);
                bool tx = IsConnected("USPI0_TX", d.Mosi);
                bool rx = IsConnected("USPI0_RX", d.Miso);
                bool cs = IsConnected("USPI0_CS", d.Cs);
                if (clk && tx && rx && cs) result.Add(d);
            }
            return result;
        }

        private string? SpiWrite(List<SimDevice> devices, int[] bytes)
        {
            var wired = WiredSpiDevices(devices);
            if (wired.Count == 0) return null;

            // [regAddr, data...]: bit 7 of regAddr is the read/write flag, stripped here.
            if (bytes.Length >= 2)
            {
                int addr = bytes[0] & 0x7F;
                long value = 0;
                foreach (int b in bytes.Skip(1)) value = (value << 8) | (uint)(b & 0xFF);
                foreach (var d in wired) d.Memory.Write(addr, value);
            }
            return "";
        }

        private string? SpiRead(List<SimDevice> devices, int length, int address)
        {
            var dev = WiredSpiDevices(devices).FirstOrDefault();
            if (dev == null) return null;

            int addr = address & 0x7F;
            long mask = _busSpiDataBits >= 32 ? 0xFFFFFFFFL : (1L << _busSpiDataBits) - 1;

            return string.Join(",", Enumerable.Range(0, Math.Max(length, 1))
                .Select(i =>
                {
                    long raw = dev.Memory.Read((addr + i) & 0x7F);
                    long word = (dev.Invert ? ~raw : raw) & mask;
                    return word.ToString(CultureInfo.InvariantCulture);
                }));
        }

        private List<SerialSimDevice> WiredSerialDevices(List<SimDevice> devices)
        {
            var result = new List<SerialSimDevice>();
            foreach (var d in devices.OfType<SerialSimDevice>())
            {
                bool tx = IsConnected("SERIAL_TX", d.Rx);
                bool rx = IsConnected("SERIAL_RX", d.Tx);
                if (tx && rx) result.Add(d);
            }
            return result;
        }

        // True only when BOTH flow-control lines are wired (RTS/CTS crossed, like TX/RX).
        // A device with no RTS/CTS wires is treated as not supporting handshake at all,
        // so it keeps answering even while COM:SERIAL:Handshake is enabled.
        private bool HandshakeWired(SerialSimDevice d) =>
            IsConnected("SERIAL_RTS", d.Cts) && IsConnected("SERIAL_CTS", d.Rts);

        private string? SerialWrite(List<SimDevice> devices, string text)
        {
            var wired = WiredSerialDevices(devices);
            if (wired.Count == 0) return null;

            foreach (var d in wired)
            {
                // Device holding CTS low under an active handshake: the byte is
                // dropped, exactly like a real device that isn't ready to receive.
                if (_busHandshakeEnabled && HandshakeWired(d) && !d.CtsAsserted)
                {
                    continue;
                }

                var rule = d.Rules.FirstOrDefault(r => string.Equals(r.Send, text, StringComparison.Ordinal));
                d.Pending = rule.Send != null ? rule.Reply : (d.Echo ? text : null);
            }
            return "";
        }

        private string? SerialRead(List<SimDevice> devices, string argument)
        {
            var wired = WiredSerialDevices(devices);
            if (wired.Count == 0) return null;

            // "COM:SERIAL:READ? \"text\"" sends the text first, then reads the reply.
            if (!string.IsNullOrWhiteSpace(argument))
                SerialWrite(devices, Unquote(argument));

            string? reply = wired[0].Pending;
            wired[0].Pending = null;
            return "\"" + (reply ?? "") + "\"";
        }

        // ── Small parsing helpers ───────────────────────────────────────────

        private static string Unquote(string s)
        {
            s = s.Trim();
            return s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s.Substring(1, s.Length - 2) : s;
        }

        private static int[] ParseListOrEmpty(string s) =>
            TryParseIntList(s, out int[] values) ? values : Array.Empty<int>();

        private static bool TryParseInt(string? s, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
                : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseIntList(string? s, out int[] values)
        {
            values = Array.Empty<int>();
            if (string.IsNullOrWhiteSpace(s)) return false;

            var list = new List<int>();
            foreach (string part in s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryParseInt(part, out int v)) return false;
                list.Add(v);
            }
            values = list.ToArray();
            return values.Length > 0;
        }
    }
}