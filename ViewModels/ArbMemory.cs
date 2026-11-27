#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace FTS_Simulator.ViewModels
{
    /// <summary>
    /// Arbitrary-waveform memory of a simulated AWG. Two families of models:
    ///
    /// Keysight 33120A (Enabled): DATA:DAC VOLATILE (12-bit signed, -2047..+2047), DATA:COPY name, DATA:DEL, DATA:DEL:ALL,
    ///   DATA:CAT?, DATA:NVOL:FREE? are answered here (4 user slots); FUNC:USER name selects, FUNC:SHAPE USER activates.
    ///
    /// Tektronix AFG1000 (ObserveAfg): DATA:DATA EMEM,... (14-bit unsigned, 0..16383) and DATA:COPY USERn,EMEM are only
    ///   observed, the simulator keeps answering the catalog itself; the waveform is selected with SOURn:FUNC USERn|EMEM|name.
    ///
    /// Built-in waveforms (Sinc, Neg Ramp, Exp Rise, Exp Fall, Cardiac) are generated, under both the 33120A spelling
    /// (NEG_RAMP, EXP_RISE, EXP_FALL) and the AFG spelling (NegRamp, ExpRise, ExpDecay).
    ///
    /// Plugged into InstSimulator.CommandInterceptor, so it must never call back into the simulator.
    /// Points are stored normalised to -1..+1.
    /// </summary>
    public sealed class ArbMemory
    {
        public const int UserSlots = 4;
        public const string VolatileName = "VOLATILE";
        public const string EditName = "EMEM";
        public static readonly string[] BuiltInNames = { "SINC", "NEG_RAMP", "EXP_RISE", "EXP_FALL", "CARDIAC" };

        private enum DacFormat { Signed12, Unsigned14 }

        private readonly object _lock = new object();
        private double[] _volatile = Array.Empty<double>();
        private double[] _edit = Array.Empty<double>();
        private readonly Dictionary<string, double[]> _user = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _userOrder = new List<string>();
        private readonly Dictionary<string, double[]> _builtIn = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        private bool _byteSwap;                 // FORMat:BORDer SWAP = least significant byte first

        /// <summary>33120A-style memory (XML defines DATA:NVOL:FREE?): the DATA: commands are answered here.</summary>
        public bool Enabled { get; set; }

        /// <summary>AFG1000-style: DATA:DATA EMEM / DATA:COPY USERn,EMEM are observed so the points can be displayed.</summary>
        public bool ObserveAfg { get; set; }

        /// <summary>Waveform selected by FUNC:USER (VOLATILE until one is selected).</summary>
        public string Selected { get; private set; } = VolatileName;

        /// <summary>True while the output function is USER (FUNC:SHAPE USER / FUNC USER).</summary>
        public bool UserActive { get; private set; }

        private static readonly Regex DacRegex = new Regex(@"^DATA:DAC\s+VOLATILE\s*,\s*(?<d>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex AfgDataRegex = new Regex(@"^DATA:DATA\s+(?:EMEM|VOLATILE)\s*,\s*(?<d>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex AfgCopyRegex = new Regex(@"^DATA:COPY\s+([A-Z][A-Z0-9_]*)\s*,\s*EMEM$", RegexOptions.Compiled);
        private static readonly Regex CopyRegex = new Regex(@"^DATA:COPY\s+([A-Z][A-Z0-9_]*)$", RegexOptions.Compiled);
        private static readonly Regex DelAllRegex = new Regex(@"^DATA:DEL(?:ETE)?:ALL$", RegexOptions.Compiled);
        private static readonly Regex DelRegex = new Regex(@"^DATA:DEL(?:ETE)?\s+([A-Z][A-Z0-9_]*)$", RegexOptions.Compiled);
        private static readonly Regex CatRegex = new Regex(@"^DATA:CAT(?:ALOG)?\?$", RegexOptions.Compiled);
        private static readonly Regex FreeRegex = new Regex(@"^DATA:NVOL:FREE\?$", RegexOptions.Compiled);
        private static readonly Regex UserSelectRegex = new Regex(@"^FUNC(?:TION)?:USER\s+([A-Z][A-Z0-9_]*)$", RegexOptions.Compiled);
        private static readonly Regex ShapeRegex = new Regex(@"^(?:[A-Z]+\d*:)?FUNC(?:TION)?(?::SHAP(?:E)?)?\s+([A-Z]+)$", RegexOptions.Compiled);
        private static readonly Regex BordRegex = new Regex(@"^FORM(?:AT)?:BORD(?:ER)?\s+([A-Z]+)$", RegexOptions.Compiled);
        private static readonly Regex UserSlotNameRegex = new Regex(@"^USER\d*$", RegexOptions.Compiled);

        /// <summary>CommandInterceptor body: null = not handled (normal XML resolution continues),
        /// "" = acknowledged write, other text = reply to a query.</summary>
        public string? Handle(string command, string upper)
        {
            Match m;

            // Tracked for every model; the XML keeps answering FUNC:USER? / FORM:BORD? itself.
            if ((m = UserSelectRegex.Match(upper)).Success)
            {
                lock (_lock) Selected = m.Groups[1].Value;
                return null;
            }
            if ((m = ShapeRegex.Match(upper)).Success)
            {
                string shape = m.Groups[1].Value;
                UserActive = shape == "USER" || shape == "ARB";
                return null;
            }
            if ((m = BordRegex.Match(upper)).Success)
            {
                _byteSwap = m.Groups[1].Value.StartsWith("SWAP", StringComparison.Ordinal);
                return null;
            }

            if (ObserveAfg)
            {
                if ((m = AfgDataRegex.Match(command)).Success)
                {
                    var pts = ParseDac(m.Groups["d"].Value, DacFormat.Unsigned14);
                    if (pts != null) lock (_lock) _edit = pts;
                    return null;                                    // the simulator's own logic still sees the command
                }
                if ((m = AfgCopyRegex.Match(upper)).Success)
                {
                    lock (_lock)
                    {
                        string name = m.Groups[1].Value;
                        if (_edit.Length > 0)
                        {
                            if (!_user.ContainsKey(name)) _userOrder.Add(name);
                            _user[name] = (double[])_edit.Clone();
                        }
                    }
                    return null;
                }
            }

            if (!Enabled) return null;

            if ((m = DacRegex.Match(command)).Success)
            {
                var pts = ParseDac(m.Groups["d"].Value, DacFormat.Signed12);
                if (pts != null) lock (_lock) _volatile = pts;
                return "";
            }
            if ((m = CopyRegex.Match(upper)).Success)
            {
                lock (_lock) CopyVolatileTo(m.Groups[1].Value);
                return "";
            }
            if (DelAllRegex.IsMatch(upper))
            {
                lock (_lock) { _user.Clear(); _userOrder.Clear(); }
                return "";
            }
            if ((m = DelRegex.Match(upper)).Success)
            {
                string name = m.Groups[1].Value;
                lock (_lock)
                {
                    if (name == "ALL") { _user.Clear(); _userOrder.Clear(); }
                    else if (_user.Remove(name)) _userOrder.RemoveAll(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
                }
                return "";
            }
            if (CatRegex.IsMatch(upper))
            {
                lock (_lock)
                    return string.Join(",", BuiltInNames.Concat(_userOrder).Select(n => "\"" + n + "\""));
            }
            if (FreeRegex.IsMatch(upper))
            {
                lock (_lock)
                    return (UserSlots - _userOrder.Count).ToString(CultureInfo.InvariantCulture);
            }
            return null;
        }

        // ---- Lookup ---------------------------------------------------------------------------------------

        /// <summary>Upper-case name without quotes, with the AFG spellings mapped to the built-in names.</summary>
        public static string Canonical(string name)
        {
            string c = (name ?? "").Trim().Trim('"', '\'').ToUpperInvariant();
            return c switch
            {
                "NEGRAMP" => "NEG_RAMP",
                "EXPRISE" => "EXP_RISE",
                "EXPDECAY" or "EXPFALL" => "EXP_FALL",
                _ => c
            };
        }

        /// <summary>True for any name a FUNC? answer can carry for an ARB output: built-in, USERn, EMEM, VOLATILE or a stored file.</summary>
        public bool IsKnownName(string name)
        {
            string c = Canonical(name);
            if (c.Length == 0) return false;
            if (c == VolatileName || c == EditName || BuiltInNames.Contains(c) || UserSlotNameRegex.IsMatch(c)) return true;
            lock (_lock) return _user.ContainsKey(c);
        }

        /// <summary>Points (-1..+1, one period) of a waveform, or null when the name is unknown or empty.</summary>
        public double[]? GetPoints(string name)
        {
            string c = Canonical(name);
            lock (_lock)
            {
                if (c.Length == 0 || c == VolatileName) return _volatile.Length > 0 ? _volatile : null;
                if (c == EditName) return _edit.Length > 0 ? _edit : null;
                if (_user.TryGetValue(c, out var u)) return u;
                if (BuiltInNames.Contains(c))
                {
                    if (!_builtIn.TryGetValue(c, out var b)) _builtIn[c] = b = GenerateBuiltIn(c);
                    return b;
                }
                return null;
            }
        }

        /// <summary>One line about the active waveform, e.g. "SINE32 · 32 pts · user memory", "EXP_FALL · built-in".</summary>
        public string Describe(string name)
        {
            string c = Canonical(name);
            if (c.Length == 0) c = VolatileName;
            lock (_lock)
            {
                if (BuiltInNames.Contains(c)) return $"{c} · built-in";
                if (_user.TryGetValue(c, out var u)) return $"{c} · {u.Length} pts · user memory";
                if (c == VolatileName) return _volatile.Length > 0 ? $"{c} · {_volatile.Length} pts · volatile" : $"{c} · empty";
                if (c == EditName) return _edit.Length > 0 ? $"{c} · {_edit.Length} pts · edit memory" : $"{c} · empty";
                return $"{c} · not stored";
            }
        }

        /// <summary>Used slots and file names, e.g. "2/4 — SINE32, SQ32".</summary>
        public string MemoryText()
        {
            lock (_lock)
                return $"{_userOrder.Count}/{UserSlots}" + (_userOrder.Count > 0 ? " — " + string.Join(", ", _userOrder) : "");
        }

        // ---- Internals ------------------------------------------------------------------------------------

        private void CopyVolatileTo(string name)
        {
            if (_volatile.Length == 0) return;                                          // nothing to copy
            if (BuiltInNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return;  // built-in names are read-only
            if (!_user.ContainsKey(name))
            {
                if (_userOrder.Count >= UserSlots) return;                              // memory full
                _userOrder.Add(name);
            }
            _user[name] = (double[])_volatile.Clone();
        }

        // ASCII "0, 399, 783, ..." or IEEE 488.2 block "#<n><len digits><len bytes of 16-bit words>".
        // The simulator hands commands over as text: each character is taken as one byte.
        private double[]? ParseDac(string payload, DacFormat format)
        {
            double[] result;

            if (payload.Length >= 2 && payload[0] == '#' && char.IsDigit(payload[1]))
            {
                int nDigits = payload[1] - '0';
                int start = 2 + nDigits;
                int available = Math.Max(0, payload.Length - start);
                int length = available;
                if (nDigits > 0 && payload.Length >= start &&
                    int.TryParse(payload.Substring(2, nDigits), NumberStyles.None, CultureInfo.InvariantCulture, out int declared))
                    length = Math.Min(declared, available);

                int count = length / 2;
                result = new double[count];
                for (int i = 0; i < count; i++)
                {
                    byte b0 = (byte)payload[start + 2 * i];
                    byte b1 = (byte)payload[start + 2 * i + 1];
                    int word = _byteSwap ? (b0 | (b1 << 8)) : (b1 | (b0 << 8));
                    result[i] = Normalise(format == DacFormat.Signed12 ? (short)word : word, format);
                }
            }
            else
            {
                var list = new List<double>();
                foreach (var token in Regex.Split(payload.Trim(), @"[,\s]+"))
                    if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                        list.Add(Normalise(v, format));
                result = list.ToArray();
            }

            return result.Length >= 2 ? result : null;
        }

        private static double Normalise(double v, DacFormat format) =>
            format == DacFormat.Signed12
                ? Math.Clamp(v / 2047.0, -1.0, 1.0)                        // -2047..+2047
                : Math.Clamp((v - 8191.5) / 8191.5, -1.0, 1.0);            // 0..16383

        // Approximation of the built-in waveforms, one period, normalised to +-1.
        private static double[] GenerateBuiltIn(string name)
        {
            const int n = 256;
            var v = new double[n];
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / n;
                switch (name)
                {
                    case "SINC":
                        double arg = 10 * Math.PI * (t * 2 - 1);
                        v[i] = Math.Abs(arg) < 1e-9 ? 1.0 : Math.Sin(arg) / arg;
                        break;
                    case "NEG_RAMP":
                        v[i] = 1 - 2 * t;
                        break;
                    case "EXP_RISE":
                        v[i] = 1 - 2 * Math.Exp(-5 * t);
                        break;
                    case "EXP_FALL":
                        v[i] = 2 * Math.Exp(-5 * t) - 1;
                        break;
                    case "CARDIAC":
                        v[i] = Bump(t, 0.18, 0.04, 0.12) + Bump(t, 0.29, 0.012, -0.15) + Bump(t, 0.32, 0.012, 1.0)
                             + Bump(t, 0.35, 0.012, -0.25) + Bump(t, 0.60, 0.07, 0.30);
                        break;
                }
            }

            double peak = v.Max(Math.Abs);
            if (peak > 0) for (int i = 0; i < n; i++) v[i] /= peak;
            return v;
        }

        private static double Bump(double t, double center, double width, double amplitude)
        {
            double x = (t - center) / width;
            return amplitude * Math.Exp(-x * x);
        }
    }
}
