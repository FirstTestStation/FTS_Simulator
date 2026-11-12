#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace FTS_Simulator.ViewModels
{
    /// <summary>What a function measures — decides which probe terminal feeds the reading.
    /// Anything that is not Current reads the voltage (H) terminal, as before.</summary>
    public enum DmmKind { Voltage, Current, Resistance, Other }

    /// <summary>One measurement function of a DMM, as declared by a &lt;Func&gt; element
    /// of the &lt;Dialect&gt; block (same idea as DmmFuncSet in the FTS_DMM plugin).</summary>
    public class DmmSimFunc
    {
        public string Id { get; set; } = "";
        /// <summary>SCPI answers (case-insensitive, quotes ignored) that mean this function,
        /// e.g. "VDC" for the Fluke, "VOLT:DC" for the Keysight.</summary>
        public string[] Match { get; set; } = Array.Empty<string>();
        public string Unit { get; set; } = "";
        public DmmKind Kind { get; set; } = DmmKind.Other;
        /// <summary>Value of the {Sense} placeholder in range/rate queries (e.g. "SENS:VOLT:DC").
        /// Empty when the function has no per-function settings.</summary>
        public string Sense { get; set; } = "";

        public bool IsCurrent => Kind == DmmKind.Current;
        public override string ToString() => Id;
    }

    /// <summary>
    /// Everything DmmViewModel needs to know about a DMM's SCPI dialect, read from the
    /// optional &lt;Dialect&gt; block of the instrument XML. Query lists are comma-separated
    /// candidates: the first one the model's XML actually defines wins. "{Sense}" in a
    /// template is replaced by the current function's Sense token; templates that need
    /// it are skipped for functions without one.
    /// </summary>
    public class DmmSimDialect
    {
        public string[] Func { get; private set; } = Array.Empty<string>();      // primary display function
        public string[] Func2 { get; private set; } = Array.Empty<string>();     // secondary display function
        public string[] Measure { get; private set; } = Array.Empty<string>();   // reading queries (primary)
        public string[] Measure2 { get; private set; } = Array.Empty<string>();  // reading queries (secondary)
        public string[] Trigger { get; private set; } = Array.Empty<string>();
        public string[] Range { get; private set; } = Array.Empty<string>();
        public string[] AutoRange { get; private set; } = Array.Empty<string>(); // answers "1" when auto
        public string[] Rate { get; private set; } = Array.Empty<string>();
        public string RateSuffix { get; private set; } = "";                     // e.g. " NPLC"
        public List<DmmSimFunc> Funcs { get; } = new List<DmmSimFunc>();

        /// <summary>Used when the instrument answers something no &lt;Func&gt; matches.</summary>
        public DmmSimFunc Fallback => Funcs[0];

        public DmmSimFunc? Find(string scpiAnswer)
        {
            string s = scpiAnswer.Trim().Trim('"');
            return Funcs.FirstOrDefault(f => f.Match.Any(m => m.Equals(s, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Expands a template list for a function: substitutes {Sense}, drops the
        /// templates that need a Sense token the function doesn't have.</summary>
        public static IEnumerable<string> Expand(string[] templates, DmmSimFunc? f)
        {
            foreach (var t in templates)
            {
                if (!t.Contains("{Sense}")) { yield return t; continue; }
                if (string.IsNullOrEmpty(f?.Sense)) continue;
                yield return t.Replace("{Sense}", f!.Sense);
            }
        }

        private static string[] Split(string? s) =>
            (s ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();

        public static DmmSimDialect FromXml(XElement dialect)
        {
            var d = new DmmSimDialect();

            var q = dialect.Element("Queries");
            if (q != null)
            {
                d.Func = Split(q.Attribute("Func")?.Value);
                d.Func2 = Split(q.Attribute("Func2")?.Value);
                d.Measure = Split(q.Attribute("Measure")?.Value);
                d.Measure2 = Split(q.Attribute("Measure2")?.Value);
                d.Trigger = Split(q.Attribute("Trigger")?.Value);
                d.Range = Split(q.Attribute("Range")?.Value);
                d.AutoRange = Split(q.Attribute("AutoRange")?.Value);
                d.Rate = Split(q.Attribute("Rate")?.Value);
                d.RateSuffix = q.Attribute("RateSuffix")?.Value ?? "";
            }

            foreach (var e in dialect.Elements("Func"))
            {
                string id = e.Attribute("Id")?.Value ?? "";
                if (id.Length == 0) continue;

                var match = Split(e.Attribute("Match")?.Value);
                Enum.TryParse(e.Attribute("Kind")?.Value, true, out DmmKind kind);

                d.Funcs.Add(new DmmSimFunc
                {
                    Id = id,
                    Match = match.Length > 0 ? match : new[] { id },
                    Unit = e.Attribute("Unit")?.Value ?? "",
                    Kind = kind,
                    Sense = e.Attribute("Sense")?.Value ?? ""
                });
            }

            if (d.Funcs.Count == 0)
                throw new InvalidOperationException("<Dialect> defines no <Func>.");
            return d;
        }

        /// <summary>Backward compatibility for instrument XMLs that have no &lt;Dialect&gt; yet:
        /// a union of the Fluke and standard-SCPI dialects (first defined query wins), so
        /// the two models that existed before keep working unchanged.</summary>
        public static DmmSimDialect Legacy() => FromXml(XElement.Parse(
            "<Dialect>" +
            "<Queries Func='FUNC?,FUNC1?' Func2='FUNC2?' Measure='MEAS?,VAL?,MEAS1?,READ?,FETC?' Measure2='MEAS2?' " +
                "Trigger='TRIGGER?,TRIG:SOUR?' Range='{Sense}:RANG?,RANGE1?,RANGE?' " +
                "AutoRange='{Sense}:RANG:AUTO?,AUTO?' Rate='{Sense}:NPLC?,RATE?'/>" +
            "<Func Id='VDC' Match='VDC,VOLT:DC' Unit='V' Kind='Voltage' Sense='SENS:VOLT:DC'/>" +
            "<Func Id='VAC' Match='VAC,VOLT:AC' Unit='V' Kind='Voltage' Sense='SENS:VOLT:AC'/>" +
            "<Func Id='VACDC' Unit='V' Kind='Voltage'/>" +
            "<Func Id='ADC' Match='ADC,CURR:DC' Unit='A' Kind='Current' Sense='SENS:CURR:DC'/>" +
            "<Func Id='AAC' Match='AAC,CURR:AC' Unit='A' Kind='Current' Sense='SENS:CURR:AC'/>" +
            "<Func Id='AACDC' Unit='A' Kind='Current'/>" +
            "<Func Id='RES' Match='OHMS,RES' Unit='\u03a9' Kind='Resistance' Sense='SENS:RES'/>" +
            "<Func Id='FRES' Unit='\u03a9' Kind='Resistance' Sense='SENS:FRES'/>" +
            "<Func Id='FREQ' Unit='Hz'/>" +
            "<Func Id='PER' Unit='s'/>" +
            "<Func Id='CONT' Unit=''/>" +
            "<Func Id='DIODE' Match='DIODE,DIOD' Unit='V' Kind='Voltage'/>" +
            "</Dialect>"));

        /// <summary>Reads the dialect of an already-loaded InstSimulator.</summary>
        public static DmmSimDialect From(SimulatorApp.InstSimulator sim)
        {
            if (sim.DialectElement == null)
            {
                Console.WriteLine($"[DMM] {sim.ModelName}: no <Dialect> block in XML, using legacy auto-detection.");
                return Legacy();
            }
            return FromXml(sim.DialectElement);
        }
    }
}
