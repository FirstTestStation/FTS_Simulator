#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    /// <summary>
    /// Gives InstSimulator a "current channel" for multi-output supplies that select the
    /// channel first (Rigol DP800: INST CH1, then VOLT / CURR / OUTP ... act on CH1).
    ///
    /// The state of each output lives in the XML under an internal prefix ("CH1:VOLT",
    /// "CH2:VOLT?", ...). This router is installed as the simulator's CommandInterceptor and
    /// translates the real SCPI into those internal commands:
    ///   INST CH2            -> remembers CH2 as the current channel
    ///   INST?               -> the label of the current channel (e.g. "CH2:8V/10A")
    ///   VOLT 5 / VOLT?      -> CH{current}:VOLT 5 / CH{current}:VOLT?
    ///   OUTP CH1,ON         -> CH1:OUTP ON            (explicit channel, current one unchanged)
    ///   OUTP? CH2           -> CH2:OUTP?
    ///   MEAS:VOLT? CH1      -> CH1:MEAS:VOLT?
    ///   APPL CH2,5,1        -> CH2:VOLT 5 and CH2:CURR 1, and CH2 becomes the current channel
    /// Anything without an internal twin (IDN, display, SYST...) is left to the normal XML.
    ///
    /// Configured by an optional &lt;Channels select="INST" selectQuery="INST?"&gt; element at the
    /// root of the profile (InstSimulator ignores it). With fewer than two &lt;Channel&gt; entries
    /// nothing is installed, so single-output profiles behave exactly as before.
    ///
    /// NOTE: Intercept runs while the simulator's state lock is held. It calls
    /// InstSimulator.GetFullResponse again on the SAME thread (the lock is reentrant) and a
    /// thread-static flag makes that inner call skip the interceptor, so there is no recursion.
    /// </summary>
    public sealed class MultiChannelRouter
    {
        [ThreadStatic] private static bool _routing;

        private static readonly Regex ApplyRegex = new(@"^APPL\s+(CH\d+)\s*,\s*([^,]+?)\s*,\s*([^,]+?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ExplicitQueryRegex = new(@"^(.+\?)\s+(CH\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ExplicitSetRegex = new(@"^(\S+)\s+(CH\d+)\s*,\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly InstSimulator _sim;
        private readonly Dictionary<string, string> _labels = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _scoped = new(StringComparer.OrdinalIgnoreCase);
        private readonly Regex _selectRegex;
        private readonly string _selectQuery;
        private Func<string, string, string?>? _previous;
        private string _current = "";

        private MultiChannelRouter(InstSimulator sim, XDocument doc, XElement channelsEl)
        {
            _sim = sim;

            string select = (channelsEl.Attribute("select")?.Value ?? "INST").Trim().ToUpperInvariant();
            _selectQuery = (channelsEl.Attribute("selectQuery")?.Value ?? select + "?").Trim().ToUpperInvariant();
            _selectRegex = new Regex("^" + Regex.Escape(select) + @"\s+(CH\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

            foreach (var c in channelsEl.Elements("Channel"))
            {
                string? name = ((string?)c.Attribute("Name"))?.Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(name)) continue;
                _labels[name] = (string?)c.Attribute("Label") ?? name;
                if (_current.Length == 0) _current = name;
            }

            // Every command the XML defines under the first channel's prefix has a twin per
            // channel: strip the prefix to get the list of "channel-scoped" real commands.
            string prefix = _current + ":";
            foreach (var pair in doc.Descendants("Pair"))
            {
                string? cmd = ((string?)pair.Attribute("command"))?.Trim().ToUpperInvariant();
                if (cmd != null && cmd.StartsWith(prefix, StringComparison.Ordinal))
                    _scoped.Add(cmd.Substring(prefix.Length));
            }
        }

        /// <summary>Installs the router on the simulator when the profile declares two or more
        /// channels; returns null (and changes nothing) otherwise.</summary>
        public static MultiChannelRouter? TryAttach(InstSimulator sim, string xmlProfilePath)
        {
            var doc = XDocument.Load(xmlProfilePath);
            var channelsEl = doc.Root?.Element("Channels");
            if (channelsEl == null) return null;

            var router = new MultiChannelRouter(sim, doc, channelsEl);
            if (router._labels.Count < 2 || router._scoped.Count == 0) return null;

            router._previous = sim.CommandInterceptor;   // keep any interceptor already there
            sim.CommandInterceptor = router.Intercept;
            return router;
        }

        private bool IsScoped(string cmd) =>
            _scoped.Contains(cmd) || _scoped.Contains(cmd.Split(' ')[0]);

        private string Run(string command)
        {
            _routing = true;
            try { return _sim.GetFullResponse(command).Text ?? ""; }
            finally { _routing = false; }
        }

        // Returns null = not handled (normal resolution continues), "" = acknowledged write,
        // text = answer to a query. Always called under the simulator's state lock.
        private string? Intercept(string trimmed, string upper)
        {
            if (_routing) return null;

            var sel = _selectRegex.Match(upper);
            if (sel.Success)
            {
                if (_labels.ContainsKey(sel.Groups[1].Value)) _current = sel.Groups[1].Value;
                return "";
            }
            if (upper == _selectQuery) return _labels[_current];

            var apply = ApplyRegex.Match(upper);
            if (apply.Success && _labels.ContainsKey(apply.Groups[1].Value))
            {
                string ch = apply.Groups[1].Value;
                _current = ch;
                Run($"{ch}:VOLT {apply.Groups[2].Value}");
                Run($"{ch}:CURR {apply.Groups[3].Value}");
                return "";
            }

            var eq = ExplicitQueryRegex.Match(upper);
            if (eq.Success && _labels.ContainsKey(eq.Groups[2].Value) && _scoped.Contains(eq.Groups[1].Value))
                return Run($"{eq.Groups[2].Value}:{eq.Groups[1].Value}");

            var es = ExplicitSetRegex.Match(upper);
            if (es.Success && _labels.ContainsKey(es.Groups[2].Value))
            {
                string baseCmd = es.Groups[1].Value + " " + es.Groups[3].Value;   // OUTP CH1,ON -> OUTP ON
                if (IsScoped(baseCmd))
                {
                    Run($"{es.Groups[2].Value}:{baseCmd}");
                    return "";
                }
            }

            bool isQuery = upper.Contains('?');
            if (isQuery ? _scoped.Contains(upper) : IsScoped(upper))
            {
                string text = Run($"{_current}:{upper}");
                return isQuery ? text : "";
            }

            return _previous?.Invoke(trimmed, upper);
        }
    }
}
