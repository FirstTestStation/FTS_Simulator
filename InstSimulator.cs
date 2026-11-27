#nullable enable
using System;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SimulatorApp
{
    public struct ResponseData
    {
        public string? Text;
        public bool SendPrompt;
    }

    /// <summary>
    /// Rule for parameterized SCPI commands (address encoded in the command itself),
    /// e.g. "GPIO:OUT:DEVICE1:GP8 1" / "GPIO:IN:DEVICE1:GP8?".
    /// Set and Get share the same "MemoryGroup" to retrieve the stored value.
    /// </summary>
    public class PatternRule
    {
        public string Name = "";
        public string MemoryGroup = "";
        public Regex? SetRegex;      // last captured group = value, unless FixedSetValue is set
        public string? FixedSetValue; // e.g. ROUTe:CLOSe -> "1", ROUTe:OPEN -> "0"
        public Regex? GetRegex;
        public string DefaultValue = "0";
    }

    public class InstSimulator
    {
        // RS-232 Protocol Settings — overridable via <Protocol> in XML
        public int BaudRate { get; set; } = 9600;
        public int DataBits { get; set; } = 8;
        public Parity Parity { get; set; } = Parity.None;
        public StopBits StopBits { get; set; } = StopBits.One;
        public Handshake Handshake { get; set; } = Handshake.None;
        public string NewLine { get; set; } = "\n";

        /// <summary>
        /// Set via PromptAfterQueries="true" on &lt;Protocol&gt;. For instruments (Fluke 8808A) whose drivers
        /// wait for the success prompt ("=>") after a query's value as well as after a write.
        /// Read by SerialSimServer.Start().
        /// </summary>
        public bool PromptAfterQueries { get; set; } = false;

        /// <summary>Simulator-side COM port, if set via the "port" attribute on the XML root.</summary>
        public string? DefaultPort { get; private set; }

        /// <summary>Optional &lt;Dialect&gt; element of the loaded XML (null if absent). The
        /// simulator itself ignores it; instrument view models (e.g. DmmViewModel via
        /// DmmSimDialect) read it to learn model-specific query names without code changes.</summary>
        public XElement? DialectElement { get; private set; }

        /// <summary>Optional first-chance handler for commands that need outside state
        /// (e.g. simulated bus devices living in the DUT). Receives the trimmed command
        /// and its normalized upper-case form. Returns null when it does not handle the
        /// command (normal resolution continues untouched), "" for an acknowledged write,
        /// or the reply text for a query. Called while the simulator's state lock is held,
        /// so it must not call back into this simulator.</summary>
        public Func<string, string, string?>? CommandInterceptor { get; set; }

        // Guards every plain Dictionary below. InstSimulator instances are shared
        // across threads by design (e.g. ScopeViewModel's UI-thread DispatcherTimer
        // calls OverrideQueryValue/HasQuery every 50ms on the *same* instance that
        // SerialSimServer/a TCP host reads and writes from a background port thread —
        // see ScopeViewModel.Simulator). Plain Dictionary is not safe for concurrent
        // access, so every method that touches this state takes this lock. It's a
        // plain (non-reentrant-tracking) object lock, but C# lock/Monitor is reentrant
        // per-thread, so a live-override provider that calls back into GetFullResponse
        // on the same thread (e.g. DutViewModel wiring one signal's read into another's)
        // does not deadlock.
        private readonly object _stateLock = new object();

        private Dictionary<string, string?> _responses = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string?> _dynamicMemory = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // Last response text actually returned for a given query, recorded every time
        // GetFullResponseSingle answers one — used by TryPeekLastResponse so UI panels
        // can passively display "what the real SCPI master last received" without
        // re-invoking the command themselves (which would re-roll {RAND} readings or
        // surface an XML default that was never actually communicated over the wire).
        private Dictionary<string, string> _lastRealResponses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string?> _commandLinks = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string?> _queryValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // Optional Format="..." attribute of a Pair: .NET custom numeric format applied to the value a
        // setting command stores for its query, so the readback has the real instrument's number
        // format (e.g. Format="+0.00000E+000;-0.00000E+000": "TIM:SCAL 10E-3" is read back as
        // +1.00000E-002). Values that are not numbers (ON, CH1, INF ...) are stored unchanged.
        private Dictionary<string, string> _queryFormats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Commands whose Pair has ResetState="true" (typically *RST): like a real instrument returning to
        // its factory settings, every value stored by earlier setting commands is forgotten, so queries
        // answer their XML default again. Opt-in per Pair; stored *SAV slots and ARB memories are kept.
        private HashSet<string> _resetCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pair with Join="q1;q2;q3": the answer to that query is the answers to q1, q2 and q3, read at the
        // moment of the query and joined with ';' (e.g. Tektronix CURSor:VBArs? = units;position1;position2),
        // so it is always consistent with the individual settings, whatever was just written.
        private Dictionary<string, string[]> _joinQueries = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        private string ApplyQueryFormat(string commandKey, string value)
        {
            if (!_queryFormats.TryGetValue(commandKey, out string? format)) return value;
            return double.TryParse(value, System.Globalization.NumberStyles.Float,
                       System.Globalization.CultureInfo.InvariantCulture, out double d)
                ? d.ToString(format, System.Globalization.CultureInfo.InvariantCulture)
                : value;
        }

        // Optional second state updated by the same command, from the Pair attributes
        // Query2/QueryValue2 (e.g. RANGE n also sets AUTO? to 0, since a fixed range
        // switches auto-range off on the real instrument).
        private Dictionary<string, (string Query, string Value)> _secondaryLinks = new Dictionary<string, (string Query, string Value)>(StringComparer.OrdinalIgnoreCase);

        // BitQuery / SetBit / ClearBit: a command that switches bits of a status word on or off, e.g. the 8808A's REL sets
        // bit 32 of MOD? and RELCLR clears it. The word is the numeric answer of the query (0 until a command touches it).
        private Dictionary<string, (string Query, int Set, int Clear)> _bitLinks = new Dictionary<string, (string Query, int Set, int Clear)>(StringComparer.OrdinalIgnoreCase);

        private List<PatternRule> _patternRules = new List<PatternRule>();
        private Dictionary<string, string> _patternMemory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ── Relay bank model (800-1010 InterconnectIO) ──────────────────────
        // 4 banks x 8 channel relays, plus one shared reverse relay per bank.
        // Three SCPI address forms all close/open the SAME per-channel relay:
        //   @10   = 10*bank + channel   (differential)
        //   @100  = 100*bank + channel  (single-ended, High column)
        //   @108  = 100*bank + channel + 8  (single-ended, Low column)
        // Closing a Low-column address ALSO actuates the bank's shared reverse
        // relay as a side effect ("actuated at the same time"). The reverse
        // relay is otherwise independent — it does not change what
        // ROUTE:CHANNEL:STATE? reports for a channel (closed stays closed
        // either way); it only affects the bus polarity underneath.
        private Dictionary<(int Bank, int Channel), bool> _relayClosed = new Dictionary<(int, int), bool>();

        private static readonly Regex RouteCloseRegex = new Regex(@"^ROUTE:CLOSE\s*\(@([\d,]+)\)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RouteOpenRegex = new Regex(@"^ROUTE:OPEN\s*\(@([\d,]+)\)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RouteStateRegex = new Regex(@"^ROUTE:CHANNEL:STATE\?\s*\(@([\d,]+)\)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ROUTE:CLOSE:EXCLUSIVE (@addr[,addr...]) — closes the given channel(s) and
        // opens every OTHER channel in the same bank(s), so only one route per bank
        // stays active. Also resets that bank's reverse relay first, so a reverse left
        // on by an earlier command doesn't leak into an otherwise-exclusive route;
        // CloseRelay's normal side effect (Single-Low still actuates the bank reverse
        // relay) re-asserts it afterward if one of the requested addresses is Low-column.
        private static readonly Regex RouteCloseExclusiveRegex = new Regex(@"^ROUTE:CLOSE:EXCLUSIVE\s*\(@([\d,]+)\)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ── Bank-wide reverse relay ──────────────────────────────────────────
        // Shared per bank. Set explicitly via ROUTE:CLOSE:REV/OPEN:REV BANKn,
        // or implicitly (close only, never auto-cleared) when a Single-Low
        // channel address is closed on that bank — see CloseRelay below.
        private Dictionary<int, bool> _bankReverse = new Dictionary<int, bool>();

        private static readonly Regex RouteCloseRevRegex = new Regex(@"^ROUTE:CLOSE:REV\s+BANK(\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RouteOpenRevRegex = new Regex(@"^ROUTE:OPEN:REV\s+BANK(\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RouteRevStateRegex = new Regex(@"^ROUTE:REV:STATE\?\s+BANK(\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ── Whole-bank channel state ──────────────────────────────────────
        // ROUTE:BANK:STATE? BANKn returns an 8-bit mask, one bit per channel
        // (bit N = channel N), reflecting _relayClosed regardless of which
        // address family (differential/single-high/single-low) closed it.
        // e.g. bank1 channels 0,3,5,7 closed -> 1+8+32+128 = 169.
        private static readonly Regex RouteBankStateRegex = new Regex(@"^ROUTE:BANK:STATE\?\s+BANK(\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ROUTE:OPEN:ALL BANKn[,BANKm...] — opens every channel of each listed bank
        // (a single bank or a comma-separated list, e.g. "BANK1,BANK2,BANK3,BANK4").
        private static readonly Regex RouteOpenAllRegex = new Regex(@"^ROUTE:OPEN:ALL\s+(BANK\d(?:\s*,\s*BANK\d)*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BankNumberRegex = new Regex(@"BANK(\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ── Digital port bit-level accessors ────────────────────────────────
        // DIGital:OUT/IN:PORTn:BITn and DIGital:DIRection:PORTn:BITn read/modify/
        // write the SAME port-wide byte used by the port-level commands
        // (DIG_LEVEL / DIG_DIR pattern groups from the XML), so both addressing
        // styles stay in sync — see TryHandleDigitalBitCommand.
        private static readonly Regex DigOutBitRegex = new Regex(@"^DIGITAL:OUT:PORT(\d):BIT(\d)\s+([01])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DigInBitRegex = new Regex(@"^DIGITAL:IN:PORT(\d):BIT(\d)\?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DigDirBitSetRegex = new Regex(@"^DIGITAL:DIRECTION:PORT(\d):BIT(\d)\s+([01])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DigDirBitGetRegex = new Regex(@"^DIGITAL:DIRECTION:PORT(\d):BIT(\d)\?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Handles ROUTE:CLOSE:REV / ROUTE:OPEN:REV / ROUTE:REV:STATE? for a whole bank.</summary>
        private bool TryHandleBankReverseCommand(string upperCmd, bool isQuery, out string? responseText)
        {
            responseText = null;

            if (isQuery)
            {
                var mRev = RouteRevStateRegex.Match(upperCmd);
                if (mRev.Success)
                {
                    int bank = int.Parse(mRev.Groups[1].Value);
                    responseText = (_bankReverse.TryGetValue(bank, out bool rev) && rev) ? "1" : "0";
                    return true;
                }

                var mBankState = RouteBankStateRegex.Match(upperCmd);
                if (mBankState.Success)
                {
                    int bank = int.Parse(mBankState.Groups[1].Value);
                    int mask = 0;
                    for (int channel = 0; channel < 8; channel++)
                    {
                        if (_relayClosed.TryGetValue((bank, channel), out bool closed) && closed)
                            mask |= (1 << channel);
                    }
                    responseText = mask.ToString();
                    return true;
                }

                return false;
            }
            else
            {
                var mClose = RouteCloseRevRegex.Match(upperCmd);
                if (mClose.Success)
                {
                    _bankReverse[int.Parse(mClose.Groups[1].Value)] = true;
                    responseText = "";
                    return true;
                }

                var mOpen = RouteOpenRevRegex.Match(upperCmd);
                if (mOpen.Success)
                {
                    _bankReverse[int.Parse(mOpen.Groups[1].Value)] = false;
                    responseText = "";
                    return true;
                }

                var mOpenAll = RouteOpenAllRegex.Match(upperCmd);
                if (mOpenAll.Success)
                {
                    foreach (Match bm in BankNumberRegex.Matches(mOpenAll.Groups[1].Value))
                    {
                        int bank = int.Parse(bm.Groups[1].Value);
                        for (int channel = 0; channel < 8; channel++)
                            _relayClosed[(bank, channel)] = false;
                        _bankReverse[bank] = false; // OPEN:ALL fully resets the bank, including COM/reverse
                    }
                    responseText = "";
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Handles DIGital:OUT/IN:PORTn:BITn and DIGital:DIRection:PORTn:BITn.
        /// These are an alternate addressing style for the SAME underlying byte
        /// as the port-level commands (DIGital:OUT/IN:PORTn and
        /// DIGital:DIRection:PORTn, handled by the generic PatternRule engine
        /// under memory groups "DIG_LEVEL:port" and "DIG_DIR:port"). Runs ahead
        /// of the PatternRule engine so a bit-level set/get always reads/writes
        /// the exact same stored byte as the port-level one — without this,
        /// each <Pattern> would keep its own isolated memory group and the two
        /// addressing styles would silently desync (bit-level set wouldn't show
        /// up in a port-level read, and vice versa).
        /// </summary>
        private bool TryHandleDigitalBitCommand(string upperCmd, bool isQuery, out string? responseText)
        {
            responseText = null;

            if (isQuery)
            {
                var mIn = DigInBitRegex.Match(upperCmd);
                if (mIn.Success)
                {
                    responseText = GetDigitalPortBit("DIG_LEVEL", mIn.Groups[1].Value, int.Parse(mIn.Groups[2].Value));
                    return true;
                }

                var mDirGet = DigDirBitGetRegex.Match(upperCmd);
                if (mDirGet.Success)
                {
                    responseText = GetDigitalPortBit("DIG_DIR", mDirGet.Groups[1].Value, int.Parse(mDirGet.Groups[2].Value));
                    return true;
                }

                return false;
            }
            else
            {
                var mOut = DigOutBitRegex.Match(upperCmd);
                if (mOut.Success)
                {
                    SetDigitalPortBit("DIG_LEVEL", mOut.Groups[1].Value, int.Parse(mOut.Groups[2].Value), mOut.Groups[3].Value == "1");
                    responseText = "";
                    return true;
                }

                var mDirSet = DigDirBitSetRegex.Match(upperCmd);
                if (mDirSet.Success)
                {
                    SetDigitalPortBit("DIG_DIR", mDirSet.Groups[1].Value, int.Parse(mDirSet.Groups[2].Value), mDirSet.Groups[3].Value == "1");
                    responseText = "";
                    return true;
                }

                return false;
            }
        }

        /// <summary>Reads one bit out of the port-wide byte stored under "memoryGroup:port"
        /// (shared with the PatternRule engine's port-level get/set for that same group).</summary>
        private string GetDigitalPortBit(string memoryGroup, string port, int bit)
        {
            string memKey = memoryGroup + ":" + port;
            int portVal = _patternMemory.TryGetValue(memKey, out var v) && int.TryParse(v, out var parsed) ? parsed : 0;
            return ((portVal & (1 << bit)) != 0) ? "1" : "0";
        }

        /// <summary>Read-modify-write of one bit in the port-wide byte stored under
        /// "memoryGroup:port" — same storage the port-level DIGital:OUT/DIRection
        /// command reads and writes, so both addressing styles stay in sync.</summary>
        private void SetDigitalPortBit(string memoryGroup, string port, int bit, bool value)
        {
            string memKey = memoryGroup + ":" + port;
            int portVal = _patternMemory.TryGetValue(memKey, out var v) && int.TryParse(v, out var parsed) ? parsed : 0;

            if (value) portVal |= (1 << bit);
            else portVal &= ~(1 << bit);

            _patternMemory[memKey] = portVal.ToString();
        }
        /// meaningful for single-ended addresses (>=100); it's false for differential addresses.</summary>
        private static (int Bank, int Channel, bool IsLowColumn) DecodeRelayAddress(int addr)
        {
            if (addr >= 100)
            {
                int bank = addr / 100;
                int rem = addr % 100;
                bool isLow = rem >= 8;
                int channel = isLow ? rem - 8 : rem;
                return (bank, channel, isLow);
            }
            else
            {
                int bank = addr / 10;
                int channel = addr % 10;
                return (bank, channel, false); // differential addresses have no Low column
            }
        }

        private void CloseRelay(int addr)
        {
            var (bank, channel, isLowColumn) = DecodeRelayAddress(addr);
            _relayClosed[(bank, channel)] = true;

            // Closing a Single-Low address actuates the shared bank reverse relay too —
            // this is how a 1x8 differential mux becomes a 1x16 common-mode mux.
            if (isLowColumn)
                _bankReverse[bank] = true;
        }

        private void OpenRelay(int addr)
        {
            var (bank, channel, _) = DecodeRelayAddress(addr);
            _relayClosed[(bank, channel)] = false;
            // Note: opening a SINGLE channel does NOT clear the bank's shared reverse
            // relay — other channels on the bank may still depend on it. Only
            // ROUTE:OPEN:ALL BANKn or ROUTE:OPEN:REV BANKn clear it explicitly.
        }

        private bool QueryRelay(int addr)
        {
            var (bank, channel, _) = DecodeRelayAddress(addr);
            return _relayClosed.TryGetValue((bank, channel), out var closed) && closed;
        }

        /// <summary>
        /// Handles ROUTE:CLOSE / ROUTE:OPEN / ROUTE:CHANNEL:STATE? with support for
        /// comma-separated channel lists, e.g. "(@10,14)". Runs ahead of the generic
        /// PatternRule engine since it needs the two-bit physical relay model above.
        /// </summary>
        private bool TryHandleRelayCommand(string upperCmd, bool isQuery, out string? responseText)
        {
            responseText = null;

            if (isQuery)
            {
                var m = RouteStateRegex.Match(upperCmd);
                if (!m.Success) return false;

                // Response is a comma-separated 1/0 per queried channel, in list order —
                // e.g. (@10,13,15,17) all closed -> "1,1,1,1".
                var addrs = m.Groups[1].Value.Split(',');
                var states = new List<string>(addrs.Length);
                foreach (var a in addrs)
                {
                    bool closed = int.TryParse(a, out int addr) && QueryRelay(addr);
                    states.Add(closed ? "1" : "0");
                }
                responseText = string.Join(",", states);
                return true;
            }
            else
            {
                var mCloseExcl = RouteCloseExclusiveRegex.Match(upperCmd);
                if (mCloseExcl.Success)
                {
                    var addrs = mCloseExcl.Groups[1].Value.Split(',')
                        .Select(a => int.TryParse(a, out int addr) ? addr : (int?)null)
                        .Where(a => a.HasValue).Select(a => a!.Value).ToList();

                    // Open every channel in each bank touched, then close the requested ones.
                    var banks = addrs.Select(a => DecodeRelayAddress(a).Bank).Distinct();
                    foreach (var bank in banks)
                    {
                        for (int ch = 0; ch < 8; ch++)
                            _relayClosed[(bank, ch)] = false;

                        // True exclusivity also means the bank's reverse relay doesn't
                        // survive from a previous command — reset it here, same as the
                        // channels above. CloseRelay's normal Low-column -> bank-reverse
                        // side effect (below) re-asserts it if any requested address on
                        // this bank actually is a Low-column one, same as always.
                        _bankReverse[bank] = false;
                    }

                    // "Exclusive" means every other channel on the bank is opened first
                    // (above) so only this one stays connected — CloseRelay's normal
                    // Low-column -> bank-reverse side effect still applies unchanged.
                    foreach (var a in addrs)
                        CloseRelay(a);

                    responseText = "";
                    return true;
                }

                var mClose = RouteCloseRegex.Match(upperCmd);
                if (mClose.Success)
                {
                    foreach (var a in mClose.Groups[1].Value.Split(','))
                        if (int.TryParse(a, out int addr)) CloseRelay(addr);
                    responseText = "";
                    return true;
                }

                var mOpen = RouteOpenRegex.Match(upperCmd);
                if (mOpen.Success)
                {
                    foreach (var a in mOpen.Groups[1].Value.Split(','))
                        if (int.TryParse(a, out int addr)) OpenRelay(addr);
                    responseText = "";
                    return true;
                }
            }

            return false;
        }

        private Random _rng = new Random();

        // Simulated response latency, configured via an optional <ResponseDelay
        // MinMs="x" MaxMs="y" /> element at the root of the instrument's XML. Zero
        // by default (no delay) until LoadConfig finds that element. Applied only
        // to real incoming SCPI commands via GetFullResponseForExternalCommand —
        // never to internal recursive calls (e.g. the digital-latch model reading
        // several bits per query), which keep calling GetFullResponse directly so
        // one incoming command doesn't accumulate several delays.
        private int _minResponseDelayMs;
        private int _maxResponseDelayMs;

        public string SuccessPrompt { get; private set; } = "";
        public string ModelName { get; private set; } = "Unknown";

        public void LoadConfig(string path)
        {
            Debug.WriteLine("\n****************************************************");
            Debug.WriteLine("            DEBUG: LOADING CONFIGURATION             ");
            Debug.WriteLine($"Target File: {path}");
            Debug.WriteLine("****************************************************");

            if (!File.Exists(path))
            {
                Debug.WriteLine($"[!!!] ERROR: FILE NOT FOUND!");
                return;
            }

            try
            {
                var doc = XDocument.Load(path);
                _responses.Clear();
                _commandLinks.Clear();
                _dynamicMemory.Clear();
                _lastRealResponses.Clear();
                _queryValues.Clear();
                _queryFormats.Clear();
                _resetCommands.Clear();
                _joinQueries.Clear();
                _secondaryLinks.Clear();
                _bitLinks.Clear();
                _patternRules.Clear();
                _patternMemory.Clear();
                _arbUserSlots.Clear();
                _savedStates.Clear();
                ResetProtection();
                _relayClosed.Clear();
                _bankReverse.Clear();
                _minResponseDelayMs = 0;
                _maxResponseDelayMs = 0;

                // The root tag name is no longer hardcoded (DmmSimulator, InstrumentSimulator, etc.)
                var root = doc.Root;
                if (root == null) return;

                // Optional: <ResponseDelay MinMs="2" MaxMs="15" /> — simulates realistic
                // instrument latency. MaxMs alone (no Min) gives a fixed delay.
                var delayEl = root.Element("ResponseDelay");
                if (delayEl != null)
                {
                    int.TryParse(delayEl.Attribute("MinMs")?.Value, out _minResponseDelayMs);
                    if (!int.TryParse(delayEl.Attribute("MaxMs")?.Value, out _maxResponseDelayMs))
                        _maxResponseDelayMs = _minResponseDelayMs;
                    if (_maxResponseDelayMs < _minResponseDelayMs)
                        _maxResponseDelayMs = _minResponseDelayMs;
                    Debug.WriteLine($"[CONFIG] Response delay: {_minResponseDelayMs}-{_maxResponseDelayMs} ms");
                }

                SuccessPrompt = root.Attribute("prompt")?.Value ?? "";
                ModelName = root.Attribute("model")?.Value ?? "Unknown";
                DefaultPort = root.Attribute("port")?.Value;
                DialectElement = root.Element("Dialect");

                // Parse optional <Protocol> section
                var protocol = root.Element("Protocol");
                if (protocol != null)
                {
                    if (int.TryParse(protocol.Attribute("BaudRate")?.Value, out int b)) BaudRate = b;
                    if (int.TryParse(protocol.Attribute("DataBits")?.Value, out int d)) DataBits = d;
                    if (Enum.TryParse(protocol.Attribute("Parity")?.Value, out Parity p)) Parity = p;
                    if (Enum.TryParse(protocol.Attribute("StopBits")?.Value, out StopBits s)) StopBits = s;
                    if (Enum.TryParse(protocol.Attribute("Handshake")?.Value, out Handshake h)) Handshake = h;

                    PromptAfterQueries = string.Equals(
                        protocol.Attribute("PromptAfterQueries")?.Value, "true", StringComparison.OrdinalIgnoreCase);

                    string? nl = protocol.Attribute("NewLine")?.Value;
                    if (!string.IsNullOrEmpty(nl))
                        NewLine = nl.Replace("\\n", "\n").Replace("\\r", "\r");
                }

                Debug.WriteLine($"[DEBUG] Model: {ModelName} | Baud: {BaudRate} | Prompt: '{SuccessPrompt}' | Port: '{DefaultPort ?? "(will prompt)"}'");

                int count = 0;
                foreach (var pair in doc.Descendants("Pair"))
                {
                    string? cmd = pair.Attribute("command")?.Value?.Trim().ToUpper();
                    string? res = pair.Attribute("response")?.Value;
                    string? queryAttr = pair.Attribute("Query")?.Value?.Trim().ToUpper();
                    string? queryValue = pair.Attribute("QueryValue")?.Value?.Trim();
                    string? queryFormat = pair.Attribute("Format")?.Value;

                    if (string.IsNullOrEmpty(cmd)) continue;
                    if (!string.IsNullOrEmpty(queryFormat)) _queryFormats[cmd!] = queryFormat!;
                    if (string.Equals(pair.Attribute("ResetState")?.Value, "true", StringComparison.OrdinalIgnoreCase))
                        _resetCommands.Add(cmd!);
                    string? joinAttr = pair.Attribute("Join")?.Value;
                    if (!string.IsNullOrWhiteSpace(joinAttr))
                        _joinQueries[cmd!] = joinAttr.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                    _responses[cmd] = res;
                    count++;

                    string? query2Attr = pair.Attribute("Query2")?.Value?.Trim().ToUpper();
                    string? queryValue2 = pair.Attribute("QueryValue2")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(query2Attr) && queryValue2 != null)
                    {
                        string query2Key = query2Attr!.Contains("?") ? query2Attr : query2Attr + "?";
                        _secondaryLinks[cmd] = (query2Key, queryValue2);
                    }

                    string? bitQueryAttr = pair.Attribute("BitQuery")?.Value?.Trim().ToUpper();
                    if (!string.IsNullOrEmpty(bitQueryAttr))
                    {
                        int.TryParse(pair.Attribute("SetBit")?.Value, out int setBits);
                        int.TryParse(pair.Attribute("ClearBit")?.Value, out int clearBits);
                        _bitLinks[cmd] = (bitQueryAttr!.Contains("?") ? bitQueryAttr : bitQueryAttr + "?", setBits, clearBits);
                    }

                    if (!string.IsNullOrEmpty(queryAttr))
                    {
                        // Contains, not EndsWith: a parameterized query like "ROUTE:STATE:PWR? LPR1"
                        // has its '?' mid-string, not at the end — EndsWith would miss it and append
                        // a spurious extra '?', producing a dynamic-memory key that never matches
                        // the real incoming query.
                        string queryKey = queryAttr!.Contains("?") ? queryAttr : queryAttr + "?";
                        _commandLinks[cmd] = queryKey;
                        if (!string.IsNullOrEmpty(queryValue))
                            _queryValues[cmd] = queryValue;
                    }
                }

                int patternCount = 0;
                foreach (var pat in doc.Descendants("Pattern"))
                {
                    var rule = new PatternRule
                    {
                        Name = pat.Attribute("name")?.Value ?? $"Pattern{patternCount}",
                        DefaultValue = pat.Attribute("default")?.Value ?? "0",
                        FixedSetValue = pat.Attribute("setValue")?.Value
                    };
                    rule.MemoryGroup = pat.Attribute("group")?.Value ?? rule.Name;

                    string? setPat = pat.Attribute("set")?.Value;
                    if (!string.IsNullOrEmpty(setPat))
                        rule.SetRegex = new Regex(setPat, RegexOptions.IgnoreCase | RegexOptions.Compiled);

                    string? getPat = pat.Attribute("get")?.Value;
                    if (!string.IsNullOrEmpty(getPat))
                        rule.GetRegex = new Regex(getPat, RegexOptions.IgnoreCase | RegexOptions.Compiled);

                    _patternRules.Add(rule);
                    patternCount++;
                }

                Debug.WriteLine($"[SUCCESS] Loaded {count} commands, {patternCount} pattern rules.");
                Debug.WriteLine("****************************************************\n");
                System.Threading.Thread.Sleep(1000);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FATAL XML ERROR] {ex.Message}");
            }
        }

        /// <summary>
        /// Forces the answer to a given query, overriding whatever the XML/dynamic-memory
        /// state would normally return — e.g. an overrange reading ("9.9E+37") while a
        /// fault is injected on the simulated front panel. Pass null to clear the override
        /// and go back to normal behavior (XML response, {RAND}, dynamic memory, ...).
        /// </summary>
        /// <summary>Resets the instrument's mutable runtime state — digital port
        /// levels/directions and every other value a &lt;Pattern&gt; rule has stored
        /// (_patternMemory), plus OverrideQueryValue's memory (_dynamicMemory) and
        /// the last-response cache (_lastRealResponses) — back to empty, as if the
        /// instrument had just been power-cycled. Does NOT touch _responses,
        /// _commandLinks or _patternRules (the command set loaded from XML — this
        /// is a runtime reset, not a reconfiguration) nor _relayClosed/_bankReverse
        /// (the InterconnectIO box's own relay hardware state, which belongs to the
        /// test station, not to whichever DUT is currently wired up, and a real
        /// interconnect box wouldn't de-energize its relays just because the DUT
        /// changed). Called by DutViewModel.LoadProfile so leftover digital port
        /// state from the PREVIOUS profile's test run — bit levels, directions,
        /// anything a device like the MC14599B model reads through them — can't
        /// bleed into the newly loaded profile and make it look broken.</summary>
        public void ResetRuntimeState()
        {
            lock (_stateLock)
            {
                _dynamicMemory.Clear();
                _lastRealResponses.Clear();
                _patternMemory.Clear();
                _arbUserSlots.Clear();
                _savedStates.Clear();
                ResetProtection();
            }
        }

        public void OverrideQueryValue(string queryCommand, string? value)
        {
            if (string.IsNullOrWhiteSpace(queryCommand)) return;
            string key = queryCommand.Trim().ToUpper();
            if (!key.Contains('?')) key += "?";

            lock (_stateLock)
            {
                if (value == null)
                    _dynamicMemory.Remove(key);
                else
                    _dynamicMemory[key] = value;
            }
        }

        // Live-computed overrides, checked before dynamic memory/static XML on every
        // matching query (see GetFullResponseSingle). Unlike OverrideQueryValue's
        // fixed string, the provider delegate runs fresh on every query, so a value
        // driven by something that changes between polling cycles (e.g. a DUT wire
        // coupling one live signal into another — see DutViewModel) is never stale
        // for however long a periodic push would otherwise take to catch up. A
        // provider that itself returns null falls through to the normal resolution
        // for that one call, same as if no override existed.
        private readonly ConcurrentDictionary<string, Func<string?>> _liveOverrides = new ConcurrentDictionary<string, Func<string?>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Registers (value != null) or clears (null) a live-computed
        /// override for a query command. See _liveOverrides above.</summary>
        public void OverrideQueryProvider(string queryCommand, Func<string?>? provider)
        {
            if (string.IsNullOrWhiteSpace(queryCommand)) return;
            string key = queryCommand.Trim().ToUpper();
            if (!key.Contains('?')) key += "?";

            if (provider == null)
                _liveOverrides.TryRemove(key, out _);
            else
                _liveOverrides[key] = provider;
        }

        /// <summary>
        /// True if the given query (e.g. "FREQ?", or an addressable one like
        /// "GPIO:IN:DEVICE0:GP3?") is actually defined by the loaded XML — as an
        /// explicit &lt;Pair&gt; entry, the Query="..." target of another Pair, or
        /// matched by a &lt;Pattern&gt;'s get regex. Lets callers avoid guessing from
        /// a response that could legitimately be empty.
        /// </summary>
        public bool HasQuery(string queryCommand)
        {
            if (string.IsNullOrWhiteSpace(queryCommand)) return false;
            string key = queryCommand.Trim().ToUpper();
            if (!key.Contains('?')) key += "?";

            lock (_stateLock)
            {
                if (_responses.ContainsKey(key) || _commandLinks.Values.Contains(key))
                    return true;

                if (RouteStateRegex.IsMatch(key) || RouteRevStateRegex.IsMatch(key) || RouteBankStateRegex.IsMatch(key))
                    return true;

                // DIGITAL:IN/DIRECTION:PORTn:BITn? — answered by TryHandleDigitalBitCommand,
                // a dedicated handler like the relay regexes just above, not by the generic
                // _patternRules XML-driven system. Missing this made HasQuery say "no" for
                // a query GetFullResponse could actually answer just fine — silently
                // starving any caller (e.g. DutViewModel's SignalRowSource) that checks
                // HasQuery first before bothering to query at all.
                if (DigInBitRegex.IsMatch(key) || DigDirBitGetRegex.IsMatch(key))
                    return true;

                return _patternRules.Any(r => r.GetRegex != null && r.GetRegex.IsMatch(key));
            }
        }

        // SCPI compound commands: multiple commands chained with ';' on one line,
        // e.g. "FUNC SQU;*OPC?" -> apply FUNC SQU, then answer *OPC?. Each part is
        // processed independently and in order (so the set actually lands in dynamic
        // memory before any later part queries it); only response text from parts
        // that are themselves queries is kept, joined with ';' like a real instrument's
        // compound-query reply.
        private long _lastExternalTicks;

        /// <summary>UTC time of the last command received from the real SCPI master (null until one arrives).
        /// Internal calls (GetFullResponse) from the UI do not count.</summary>
        public DateTime? LastExternalCommandUtc
        {
            get
            {
                long t = System.Threading.Volatile.Read(ref _lastExternalTicks);
                return t == 0 ? (DateTime?)null : new DateTime(t, DateTimeKind.Utc);
            }
        }

        /// <summary>Forgets what TryPeekLastResponse remembers (the values the master last set or received), e.g. once the master
        /// is considered disconnected. Does not touch the instrument's own state (relays, settings...).</summary>
        public void ClearLastResponses()
        {
            lock (_stateLock) _lastRealResponses.Clear();
        }

        /// <summary>Entry point for a real incoming SCPI command (from the serial
        /// port / socket listener) — applies the configured simulated response
        /// delay, then returns GetFullResponse(command) unchanged. Internal code
        /// (live-override providers, EvaluateLatches, etc.) must keep calling
        /// GetFullResponse directly, never this method, so one incoming command
        /// doesn't accumulate a delay per internal sub-query.</summary>
        public ResponseData GetFullResponseForExternalCommand(string command)
        {
            System.Threading.Volatile.Write(ref _lastExternalTicks, DateTime.UtcNow.Ticks);   // the real master is alive
            int max = _maxResponseDelayMs; // read once — LoadConfig can change these between calls
            int min = _minResponseDelayMs;
            if (max > 0)
            {
                int delayMs = min >= max ? max : _rng.Next(min, max + 1);
                if (delayMs > 0)
                    System.Threading.Thread.Sleep(delayMs);
            }
            return GetFullResponse(command);
        }

        public ResponseData GetFullResponse(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return new ResponseData { Text = "", SendPrompt = false };

            // A leading ':' (as in "CALC:FUNC NULL;:CALC:STAT ON") only means "start from the root".
            if (!command.Contains(';'))
                return GetFullResponseSingle(command.TrimStart(':'));

            var responses = new List<string>();
            bool sendPrompt = false;

            foreach (var part in command.Split(';'))
            {
                string trimmedPart = part.Trim().TrimStart(':');
                if (trimmedPart.Length == 0) continue;

                var sub = GetFullResponseSingle(trimmedPart);
                sendPrompt |= sub.SendPrompt;

                if (trimmedPart.Contains('?') && sub.Text != null)
                    responses.Add(sub.Text);
            }

            return new ResponseData { Text = string.Join(";", responses), SendPrompt = sendPrompt };
        }

        // Short-form SCPI root aliases the real master may send instead of the full
        // keyword used in the XML (e.g. "ANA:ADC0:VOLT?" instead of "ANALOG:ADC0:VOLT?").
        // Add more here if other abbreviated roots show up in the field.
        private static readonly Dictionary<string, string> RootAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANA"] = "ANALOG",
        };

        /// <summary>Rewrites an abbreviated root keyword (before the first ':') to its
        /// full form from RootAliases, so every downstream match (static XML, patterns,
        /// relay/digital handlers) only ever has to know the full spelling.</summary>
        private static string NormalizeRootAlias(string upperCmd)
        {
            int colonIdx = upperCmd.IndexOf(':');
            if (colonIdx <= 0) return upperCmd;

            string root = upperCmd.Substring(0, colonIdx);
            return RootAliases.TryGetValue(root, out var full)
                ? full + upperCmd.Substring(colonIdx)
                : upperCmd;
        }

        // Whole-command aliases for cases RootAliases can't express (no ':' separator
        // to split on, e.g. a numeric display-index suffix). The alias target must be
        // an EXACT full command already defined elsewhere — this makes the alias fully
        // share that command's static response, dynamic memory, and passive-peek cache,
        // so it can never drift out of sync with a stale value of its own.
        // Example: some drivers query "FUNC1?" for a dual-display DMM's primary
        // function, while this simulator's XML only defines the bare "FUNC?".
        internal static readonly Dictionary<string, string> FullCommandAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["FUNC1?"] = "FUNC?",
            ["MEAS1?"] = "MEAS?",
            ["RANGE1?"] = "RANGE?",
        };

        private static string NormalizeFullCommandAlias(string upperCmd) =>
            FullCommandAliases.TryGetValue(upperCmd, out var full) ? full : upperCmd;

        // Matches the bare "{RAND}" token or a ranged "{RAND:min:max}" token.
        private static readonly Regex RandTokenRegex = new Regex(@"\{RAND(?::(-?[\d.]+):(-?[\d.]+))?\}", RegexOptions.Compiled);

        /// <summary>Replaces every {RAND} / {RAND:min:max} token in a response string.
        /// Bare {RAND} keeps the existing near-zero floating-input noise behavior
        /// (unchanged, so every other instrument profile using it is unaffected);
        /// {RAND:min:max} generates a uniform reading in that specific range, e.g.
        /// {RAND:0:3} for an ADC channel with a known 0-3V input range.</summary>
        private string ResolveRandomTokens(string text)
        {
            if (!text.Contains("{RAND")) return text;

            return RandTokenRegex.Replace(text, m =>
            {
                if (m.Groups[1].Success && m.Groups[2].Success
                    && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var min)
                    && double.TryParse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var max))
                {
                    return GenerateRandomReading(min, max);
                }
                return GenerateRandomReading();
            });
        }

        // Thin locking wrapper — see _stateLock. Keeps the actual logic (renamed
        // …Core below) untouched/unindented rather than wrapping ~130 lines in a
        // lock block.
        private ResponseData GetFullResponseSingle(string command)
        {
            lock (_stateLock)
                return GetFullResponseSingleCore(command);
        }

        private ResponseData GetFullResponseSingleCore(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return new ResponseData { Text = "", SendPrompt = false };

            string upperCmd = NormalizeFullCommandAlias(NormalizeRootAlias(command.Trim().ToUpper()));
            string? responseText = null;
            bool shouldSendExtraPrompt = false;
            bool isQuery = upperCmd.Contains("?");

            // CASE -3: ResetState command (e.g. *RST): forget the stored settings first, so the Pair's own
            // QueryValue (e.g. OPER:COND? = 8) is stored again right after by the normal flow below.
            if (!isQuery && _resetCommands.Contains(upperCmd))
            {
                _dynamicMemory.Clear();
                _lastRealResponses.Clear();
            }

            // Status-word bits (BitQuery / SetBit / ClearBit), e.g. REL -> MOD? gets bit 32.
            if (!isQuery) ApplyBitLinks(upperCmd);

            // CASE -2: latched OVP trip — answers the trip query and forces the output state OFF,
            // taking priority over the external interceptor, live overrides and dynamic memory.
            if (isQuery && TryHandleOvpTripQuery(upperCmd, out string? ovpEarly))
            {
                _lastRealResponses[upperCmd] = ovpEarly!;
                return new ResponseData { Text = ovpEarly, SendPrompt = !string.IsNullOrEmpty(SuccessPrompt) };
            }

            // CASE -1: external interceptor (see CommandInterceptor)
            var interceptor = CommandInterceptor;
            if (interceptor != null)
            {
                string? intercepted = interceptor(command.Trim(), upperCmd);
                if (intercepted != null)
                {
                    string text = isQuery ? intercepted : SuccessPrompt;
                    if (isQuery && !string.IsNullOrEmpty(text))
                        _lastRealResponses[upperCmd] = text;
                    if (!isQuery)
                        TrackProtection(upperCmd);
                    return new ResponseData { Text = text, SendPrompt = isQuery && !string.IsNullOrEmpty(SuccessPrompt) };
                }
            }

            // CASE 0: Live-computed override — takes priority over everything else,
            // including dynamic memory, so a value is always fresh at the moment of
            // the query rather than however stale the last periodic push left it.
            if (isQuery && _liveOverrides.TryGetValue(upperCmd, out var liveProvider))
            {
                string? live = liveProvider();
                if (live != null)
                {
                    _lastRealResponses[upperCmd] = live;
                    return new ResponseData { Text = live, SendPrompt = !string.IsNullOrEmpty(SuccessPrompt) };
                }
                // Provider returned null this time - fall through to normal resolution.
            }

            // CASE A.0: *SAV n / *RCL n — state snapshot and restore
            if (TryHandleSaveRecall(upperCmd, isQuery, out string? saveRecallResponse))
            {
                responseText = saveRecallResponse;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE A.1: OVP trip query (latched trip flag, see TrackProtection)
            else if (isQuery && TryHandleOvpTripQuery(upperCmd, out string? ovpTripResponse))
            {
                responseText = ovpTripResponse;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE A.2: joined query (Join="q1;q2;q3")
            else if (isQuery && _joinQueries.TryGetValue(upperCmd, out string[]? joinParts))
            {
                responseText = string.Join(";", joinParts!.Select(q => (GetFullResponse(q).Text ?? "").Trim()));
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE A: Dynamic memory — last set value takes priority for queries
            else if (isQuery && _dynamicMemory.TryGetValue(upperCmd, out string? learned))
            {
                responseText = learned;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE A.5: ARB user-waveform catalog (DATA:COPY / DATA:DEL / DATA:CAT?)
            else if (TryHandleArbCatalog(upperCmd, isQuery, out string? arbResponse))
            {
                responseText = arbResponse;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE B: Exact static XML match
            else if (_responses.TryGetValue(upperCmd, out string? xmlRes))
            {
                responseText = (xmlRes != null && xmlRes.Contains("{RAND"))
                    ? ResolveRandomTokens(xmlRes)
                    : xmlRes;

                if (!isQuery && _commandLinks.TryGetValue(upperCmd, out string? queryKey))
                {
                    string linkedValue;
                    if (_queryValues.TryGetValue(upperCmd, out string? overrideValue))
                        linkedValue = overrideValue!;
                    else
                    {
                        string[] parts = upperCmd.Split(' ');
                        linkedValue = parts.Length > 1 ? ApplyQueryFormat(upperCmd, StripUnit(parts[1].Trim())) : upperCmd;
                    }

                    _dynamicMemory[queryKey!] = linkedValue;

                    // A real SET is itself a piece of information the master actually
                    // communicated — record it as if it had also been queried back, so
                    // write-only actuators (e.g. ANALOG:DAC:VOLT, no readback query ever
                    // sent) still show up for TryPeekLastResponse without waiting for a
                    // "?" that may never come.
                    _lastRealResponses[queryKey!] = linkedValue;
                    ApplySecondaryLink(upperCmd);
                }

                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt)
                                        && responseText != SuccessPrompt;
            }
            // CASE B.5a: Relay bank commands — ROUTE:CLOSE/OPEN/CHANNEL:STATE? with
            // channel-list + polarity-aliasing support (see TryHandleRelayCommand).
            else if (TryHandleRelayCommand(upperCmd, isQuery, out string? relayResponse))
            {
                responseText = relayResponse;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE B.5b: Bank-wide reverse relay — ROUTE:CLOSE:REV/OPEN:REV/REV:STATE? BANKn
            else if (TryHandleBankReverseCommand(upperCmd, isQuery, out string? revResponse))
            {
                responseText = revResponse;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE B.5c: Digital port bit-level accessors — DIGital:OUT/IN:PORTn:BITn and
            // DIGital:DIRection:PORTn:BITn, sharing the same byte as the port-level commands.
            else if (TryHandleDigitalBitCommand(upperCmd, isQuery, out string? digBitResponse))
            {
                responseText = digBitResponse;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE B.5d: Pattern rules — addressable SCPI commands (GPIO/DIGital/...)
            else if (TryHandlePattern(upperCmd, isQuery, out string? patternResponse))
            {
                responseText = patternResponse;
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }
            // CASE C: Prefix match — parameterized commands sent with a value
            // e.g. "COMPHI 5.0"     matches XML entry "COMPHI"
            // e.g. "SYSTem:TESTboard 3" matches XML entry "SYSTEM:TESTBOARD"
            else if (!isQuery)
            {
                string prefix = upperCmd.Split(' ')[0];

                string? prefixMatch = _responses.Keys
                    .FirstOrDefault(k => k.Equals(prefix, StringComparison.OrdinalIgnoreCase));

                if (prefixMatch != null)
                {
                    responseText = _responses[prefixMatch];
                    if (responseText != null && responseText.Contains("{RAND"))
                        responseText = ResolveRandomTokens(responseText);

                    if (_commandLinks.TryGetValue(prefixMatch, out string? queryKey))
                    {
                        string linkedValue;
                        if (_queryValues.TryGetValue(prefixMatch, out string? overrideValue))
                            linkedValue = overrideValue!;
                        else
                        {
                            int spaceIdx = upperCmd.IndexOf(' ');
                            linkedValue = spaceIdx >= 0
                                ? ApplyQueryFormat(prefixMatch, StripUnit(upperCmd.Substring(spaceIdx + 1).Trim()))
                                : upperCmd;
                        }

                        _dynamicMemory[queryKey!] = linkedValue;

                        // Same reasoning as CASE B: a real SET is real information even
                        // without a follow-up "?", so cache it immediately for passive display.
                        _lastRealResponses[queryKey!] = linkedValue;
                        ApplySecondaryLink(prefixMatch);
                    }

                    shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt)
                                            && responseText != SuccessPrompt;
                }
                else
                {
                    Debug.WriteLine($"   [WARN] Command '{upperCmd}' not found");
                    responseText = SuccessPrompt;
                    shouldSendExtraPrompt = false;
                }
            }
            // CASE D: Unknown query
            else
            {
                Debug.WriteLine($"   [WARN] Query '{upperCmd}' not found");
                responseText = "";
                shouldSendExtraPrompt = !string.IsNullOrEmpty(SuccessPrompt);
            }

            if (isQuery && !string.IsNullOrEmpty(responseText))
                _lastRealResponses[upperCmd] = responseText!;

            if (!isQuery)
                TrackProtection(upperCmd);

            return new ResponseData { Text = responseText, SendPrompt = shouldSendExtraPrompt };
        }

        // OVP trip emulation (PSU profiles): when the output is ON, OVP is enabled and the
        // programmed voltage is above the OVP level, the output turns OFF and the trip latches
        // until the clear command. Supports both dialects:
        //   Keysight E3644A : VOLT:PROT[:STAT], VOLT:PROT:TRIP? (1/0), VOLT:PROT:CLE, OUTP 1/0
        //   Tektronix PWS4000: Keysight set commands, trip = STAT:QUES:COND? bit0, clear OUTP:PROT:CLE
        //   Rigol DP800     : OUTP:OVP[:VAL], OUTP:OVP:QUES? (YES/NO), OUTP:OVP:CLEAR, OUTP ON/OFF
        // State is global (the selected channel of a multi-channel PSU is not distinguished).
        private bool _ovpOut, _ovpEnabled, _ovpTripped, _ovpRigol;
        private double _ovpVset;
        private double _ovpLevel = double.PositiveInfinity;

        private const string NumRx = @"([+-]?\d*\.?\d+(?:E[+-]?\d+)?)";
        private static readonly Regex OvpOutRegex = new Regex(@"^OUTP(?:UT)?(?::STAT(?:E)?)?\s+(?:CH\d\s*,\s*)?(ON|1|OFF|0)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OvpVoltRegex = new Regex(@"^VOLT(?:AGE)?\s+" + NumRx + @"\s*V?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OvpApplRegex = new Regex(@"^APPL(?:Y)?\s+(?:CH\d\s*,\s*)?" + NumRx, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OvpLevelRegex = new Regex(@"^(?:VOLT(?:AGE)?:PROT(?:ECTION)?(?::LEV(?:EL)?)?|OUTP(?:UT)?:OVP:VAL(?:UE)?)\s+" + NumRx + @"\s*V?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OvpStateRegex = new Regex(@"^(?:VOLT(?:AGE)?:PROT(?:ECTION)?:STAT(?:E)?|OUTP(?:UT)?:OVP)\s+(ON|1|OFF|0)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OvpClearRegex = new Regex(@"^(?:VOLT(?:AGE)?:PROT(?:ECTION)?:CLE(?:AR)?|OUTP(?:UT)?:PROT(?:ECTION)?:CLE(?:AR)?|OUTP(?:UT)?:OVP:CLE(?:AR)?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OvpTripQueryKeysight = new Regex(@"^VOLT(?:AGE)?:PROT(?:ECTION)?:TRIP\?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Tektronix PWS4000: no trip query, bit0 (OV) of the questionable condition register.
        private static readonly Regex OvpQuesCondRegex = new Regex(@"^STAT(?:US)?:QUES(?:TIONABLE)?:COND(?:ITION)?\?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OvpTripQueryRigol = new Regex(@"^OUTP(?:UT)?:OVP:QUES(?:TIONABLE)?\?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private void ResetProtection()
        {
            _ovpOut = _ovpEnabled = _ovpTripped = false;
            _ovpVset = 0;
            _ovpLevel = double.PositiveInfinity;
        }

        private bool TryHandleOvpTripQuery(string upperCmd, out string? responseText)
        {
            responseText = null;
            if (OvpTripQueryKeysight.IsMatch(upperCmd)) { responseText = _ovpTripped ? "1" : "0"; return true; }
            if (OvpTripQueryRigol.IsMatch(upperCmd)) { responseText = _ovpTripped ? "YES" : "NO"; return true; }
            if (OvpQuesCondRegex.IsMatch(upperCmd)) { responseText = _ovpTripped ? "1" : "0"; return true; }

            // While the protection is latched the output is OFF, whatever was stored for OUTP?.
            if (_ovpTripped && (upperCmd == "OUTP?" || upperCmd == "OUTP:STAT?" || upperCmd == "OUTPUT?"))
            {
                responseText = _ovpRigol ? "OFF" : "0";
                return true;
            }
            return false;
        }

        private static bool IsOn(string v) => v == "1" || v.Equals("ON", StringComparison.OrdinalIgnoreCase);

        private static double ParseNum(string v) =>
            double.Parse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);

        // Called after a set command has been processed (so the output-state memory it stored
        // can be overridden when the protection trips).
        private void TrackProtection(string upperCmd)
        {
            if (upperCmd.StartsWith("*RST", StringComparison.Ordinal)) { ResetProtection(); return; }

            Match m;
            if ((m = OvpOutRegex.Match(upperCmd)).Success) _ovpOut = IsOn(m.Groups[1].Value);
            else if ((m = OvpVoltRegex.Match(upperCmd)).Success) _ovpVset = ParseNum(m.Groups[1].Value);
            else if ((m = OvpApplRegex.Match(upperCmd)).Success) _ovpVset = ParseNum(m.Groups[1].Value);
            else if ((m = OvpStateRegex.Match(upperCmd)).Success)
            {
                _ovpEnabled = IsOn(m.Groups[1].Value);
                if (upperCmd.StartsWith("OUTP", StringComparison.Ordinal)) _ovpRigol = true;
            }
            else if ((m = OvpLevelRegex.Match(upperCmd)).Success)
            {
                _ovpLevel = ParseNum(m.Groups[1].Value);
                if (upperCmd.StartsWith("OUTP", StringComparison.Ordinal)) _ovpRigol = true;
            }
            else if (OvpClearRegex.IsMatch(upperCmd))
            {
                _ovpTripped = false;
                return;
            }
            else return;

            // A tripped protection stays latched and keeps the output OFF until cleared.
            if (_ovpOut && _ovpEnabled && _ovpVset > _ovpLevel && !_ovpTripped)
            {
                _ovpTripped = true;
                Debug.WriteLine($"   [OVP] TRIP: Vset={_ovpVset} > level={_ovpLevel}, output forced OFF");
            }
            if (_ovpOut && _ovpTripped)
            {
                _ovpOut = false;
                string off = _ovpRigol ? "OFF" : "0";
                _dynamicMemory["OUTP?"] = off;
                _lastRealResponses["OUTP?"] = off;
                if (_dynamicMemory.ContainsKey("OUTP:STAT?"))
                {
                    _dynamicMemory["OUTP:STAT?"] = off;
                    _lastRealResponses["OUTP:STAT?"] = off;
                }
            }
        }

        // *SAV n / *RCL n: snapshot and restore of the values set so far (what the
        // set commands stored for their matching queries). Memory slots survive until a
        // new XML is loaded or ResetRuntimeState is called, like a real instrument's
        // non-volatile state memories survive *RST.
        private readonly Dictionary<int, (Dictionary<string, string?> Dynamic, Dictionary<string, string> Pattern)> _savedStates
            = new Dictionary<int, (Dictionary<string, string?>, Dictionary<string, string>)>();

        private static readonly Regex SaveRecallRegex = new Regex(@"^\*(SAV|RCL)\s*(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private bool TryHandleSaveRecall(string upperCmd, bool isQuery, out string? responseText)
        {
            responseText = null;
            if (isQuery) return false;

            var m = SaveRecallRegex.Match(upperCmd);
            if (!m.Success) return false;

            int slot = int.Parse(m.Groups[2].Value);
            responseText = "";

            if (m.Groups[1].Value.Equals("SAV", StringComparison.OrdinalIgnoreCase))
            {
                _savedStates[slot] = (
                    new Dictionary<string, string?>(_dynamicMemory, StringComparer.OrdinalIgnoreCase),
                    new Dictionary<string, string>(_patternMemory, StringComparer.OrdinalIgnoreCase));
                return true;
            }

            // *RCL on a never-saved slot: nothing to restore, state is left unchanged.
            if (!_savedStates.TryGetValue(slot, out var saved)) return true;

            // Queries set after the save but absent from the snapshot fall back to their
            // static XML default, so drop their stale passive-peek value too.
            foreach (var key in _dynamicMemory.Keys.ToList())
                if (!saved.Dynamic.ContainsKey(key))
                    _lastRealResponses.Remove(key);

            _dynamicMemory = new Dictionary<string, string?>(saved.Dynamic, StringComparer.OrdinalIgnoreCase);
            _patternMemory = new Dictionary<string, string>(saved.Pattern, StringComparer.OrdinalIgnoreCase);

            foreach (var kv in saved.Dynamic)
                if (!string.IsNullOrEmpty(kv.Value))
                    _lastRealResponses[kv.Key] = kv.Value!;

            return true;
        }

        // ARB user-waveform catalog (AFG1000 style): DATA:COPY USERn,EMEM adds a slot,
        // DATA:DEL USERn / DATA:DEL:ALL removes slots, DATA:CAT? lists them after the
        // static XML <Pair command="DATA:CAT?" response="..."/> entries (e.g. "EMEM","USER0").
        // Only active when the XML defines DATA:CAT?, so other profiles are unaffected.
        private readonly SortedSet<int> _arbUserSlots = new SortedSet<int>();

        private static readonly Regex ArbCopyRegex = new Regex(@"^(?:DATA|TRAC(?:E)?):COPY\s+USER(\d+)\s*,\s*EMEM(?:ORY)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ArbCopyBackRegex = new Regex(@"^(?:DATA|TRAC(?:E)?):COPY\s+EMEM(?:ORY)?\s*,\s*USER\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ArbDeleteRegex = new Regex(@"^(?:DATA|TRAC(?:E)?):DEL(?:ETE)?\s+USER(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ArbDeleteAllRegex = new Regex(@"^(?:DATA|TRAC(?:E)?):DEL(?:ETE)?:ALL$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ArbCatalogRegex = new Regex(@"^(?:DATA|TRAC(?:E)?):CAT(?:ALOG)?\?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private bool TryHandleArbCatalog(string upperCmd, bool isQuery, out string? responseText)
        {
            responseText = null;
            if (!_responses.TryGetValue("DATA:CAT?", out string? baseCatalog)) return false;

            if (isQuery)
            {
                if (!ArbCatalogRegex.IsMatch(upperCmd)) return false;

                string catalog = baseCatalog ?? "";
                foreach (int n in _arbUserSlots)
                {
                    string name = "\"USER" + n + "\"";
                    if (catalog.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    catalog = catalog.Length == 0 ? name : catalog + "," + name;
                }
                responseText = catalog;
                return true;
            }

            var mCopy = ArbCopyRegex.Match(upperCmd);
            if (mCopy.Success)
            {
                _arbUserSlots.Add(int.Parse(mCopy.Groups[1].Value));
                responseText = "";
                return true;
            }
            if (ArbCopyBackRegex.IsMatch(upperCmd))
            {
                responseText = "";
                return true;
            }
            var mDel = ArbDeleteRegex.Match(upperCmd);
            if (mDel.Success)
            {
                _arbUserSlots.Remove(int.Parse(mDel.Groups[1].Value));
                responseText = "";
                return true;
            }
            if (ArbDeleteAllRegex.IsMatch(upperCmd))
            {
                _arbUserSlots.Clear();
                responseText = "";
                return true;
            }
            return false;
        }

        // Strips a trailing unit from a stored set value: "2VPP" -> "2", "75 OHM" -> "75".
        // Non-numeric values (INF, MAX, BANK1, ON...) are returned unchanged.
        private static readonly Regex TrailingUnitRegex = new Regex(
            @"^([+-]?\d*\.?\d+(?:E[+-]?\d+)?)\s*(?:VPP|VRMS|DBM|HZ|OHM|V)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string StripUnit(string value)
        {
            var m = TrailingUnitRegex.Match(value.Trim());
            return m.Success ? m.Groups[1].Value : value;
        }

        /// <summary>Sets / clears the bits of the Pair's BitQuery word: (word | SetBit) &amp; ~ClearBit. The command is matched as
        /// written first ("RELSET 0.1"), then by its first word ("RELSET 0.5" -> "RELSET").</summary>
        private void ApplyBitLinks(string upperCmd)
        {
            if (_bitLinks.Count == 0) return;

            if (!_bitLinks.TryGetValue(upperCmd, out var link))
            {
                int space = upperCmd.IndexOf(' ');
                if (space <= 0 || !_bitLinks.TryGetValue(upperCmd.Substring(0, space), out link)) return;
            }

            int word = 0;
            if (_dynamicMemory.TryGetValue(link.Query, out var current))
                int.TryParse(current, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out word);

            string next = ((word | link.Set) & ~link.Clear).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _dynamicMemory[link.Query] = next;
            _lastRealResponses[link.Query] = next;
        }

        /// <summary>Applies the optional Query2/QueryValue2 of a Pair: the same command
        /// also sets a second query's value (called with the XML command key).</summary>
        private void ApplySecondaryLink(string commandKey)
        {
            if (_secondaryLinks.TryGetValue(commandKey, out var link))
            {
                _dynamicMemory[link.Query] = link.Value;
                _lastRealResponses[link.Query] = link.Value;
            }
        }

        /// <summary>
        /// Passive read of the last response actually returned for a query — does NOT
        /// execute the command, does NOT re-roll a {RAND} reading, and does NOT fall
        /// back to an XML default that was never really sent over the wire. Returns
        /// false (value = "") if that exact query has never actually been answered yet.
        /// Intended for UI panels that must show "only what the real SCPI master
        /// received", never an invented/placeholder value.
        /// </summary>
        public bool TryPeekLastResponse(string queryCommand, out string value)
        {
            value = "";
            if (string.IsNullOrWhiteSpace(queryCommand)) return false;
            string key = queryCommand.Trim().ToUpper();
            if (!key.Contains('?')) key += "?";

            lock (_stateLock)
            {
                if (_lastRealResponses.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v))
                {
                    value = v;
                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Tries to match the command against a parameterized rule (GPIO#, PORT#, @channel, etc.).
        /// For a Set: stores the value under key "MemoryGroup:id1,id2,...".
        /// For a Get: reads back the same key (or the default value if never set).
        /// </summary>
        private bool TryHandlePattern(string upperCmd, bool isQuery, out string? responseText)
        {
            responseText = null;

            if (isQuery)
            {
                foreach (var rule in _patternRules)
                {
                    if (rule.GetRegex == null) continue;
                    var m = rule.GetRegex.Match(upperCmd);
                    if (!m.Success) continue;

                    string idKey = string.Join(",", m.Groups.Cast<Group>().Skip(1).Select(g => g.Value));
                    string memKey = rule.MemoryGroup + ":" + idKey;

                    responseText = _patternMemory.TryGetValue(memKey, out var v) ? v : rule.DefaultValue;
                    return true;
                }
            }
            else
            {
                foreach (var rule in _patternRules)
                {
                    if (rule.SetRegex == null) continue;
                    var m = rule.SetRegex.Match(upperCmd);
                    if (!m.Success) continue;

                    var groups = m.Groups.Cast<Group>().Skip(1).Select(g => g.Value).ToList();
                    string value;
                    string idKey;

                    if (rule.FixedSetValue != null)
                    {
                        // e.g. ROUTe:CLOSe (@101) -> all groups form the id (channel), value is fixed
                        idKey = string.Join(",", groups);
                        value = rule.FixedSetValue;
                    }
                    else
                    {
                        // Last captured group = the sent value, the rest = the id (device/pin/port)
                        value = groups.Count > 0 ? groups[^1] : "0";
                        idKey = groups.Count > 1 ? string.Join(",", groups.Take(groups.Count - 1)) : "";
                    }

                    string memKey = rule.MemoryGroup + ":" + idKey;
                    _patternMemory[memKey] = value;
                    responseText = "";
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Reads a query's raw stored value the same way TryHandleDigitalBitCommand
        /// or TryHandlePattern would — completely bypassing GetFullResponseSingleCore's
        /// CASE 0 (_liveOverrides) and CASE A (_dynamicMemory). Intended for a caller
        /// that has itself registered a live override on this exact query (e.g.
        /// DutViewModel's bidirectional digital-net resolution) and needs the
        /// simulator's OWN underlying value without recursing back into its own
        /// override provider. Returns null if nothing (digital-bit handler or
        /// pattern rule) answers this query at all.
        /// </summary>
        public string? GetRawQueryValue(string queryCommand)
        {
            if (string.IsNullOrWhiteSpace(queryCommand)) return null;
            string upperCmd = NormalizeFullCommandAlias(NormalizeRootAlias(queryCommand.Trim().ToUpper()));

            lock (_stateLock)
            {
                if (TryHandleDigitalBitCommand(upperCmd, true, out string? digBitResponse))
                    return digBitResponse;

                if (TryHandlePattern(upperCmd, true, out string? patternResponse))
                    return patternResponse;

                return null;
            }
        }

        private string GenerateRandomReading()
        {
            // Simulates a near-zero signal with slight noise (e.g. floating/shorted input).
            double noise = (_rng.NextDouble() - 0.5) * 0.002;
            return noise.ToString("+0.00000000E+00;-0.00000000E+00");
        }

        // Uniformly-distributed reading in [min, max] — used by the {RAND:min:max} token
        // for channels with a known physical range (e.g. a 0-3V ADC input), as opposed to
        // the bare {RAND} token above which simulates near-zero floating-input noise.
        private string GenerateRandomReading(double min, double max)
        {
            double value = min + _rng.NextDouble() * (max - min);
            return value.ToString("+0.00000000E+00;-0.00000000E+00");
        }
    }
}