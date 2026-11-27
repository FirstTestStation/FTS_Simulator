using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SimulatorApp;

namespace FTS_Simulator
{
    // One finding of the startup profile check. Level is the log direction: "ERR" or "WARN".
    public record ProfileIssue(string Level, string Text);

    /// <summary>
    /// Startup check of the XML configuration, so a mismatch between a profile and the code shows up
    /// once in the log instead of as a silent wrong value during a test:
    ///  - SimulationSetup.xml: exactly one enabled instrument per role, no shared port, profile files present
    ///  - enabled instrument profiles: every query named in the &lt;Dialect&gt; has an answer at power-on
    ///  - DUT profiles: well-formed XML
    /// </summary>
    public static class ProfileValidator
    {
        private static readonly string[] RequiredRoles = { "AWG", "DMM", "PSU", "Scope", "InterconnectIO" };

        // Query, Query2, ... : attributes of a <Pair> naming the query its command stores a value in.
        private static readonly Regex QueryAttribute = new(@"^Query\d*$", RegexOptions.IgnoreCase);

        // Dialect entries containing these are templates (expanded per function), not plain queries.
        private static readonly char[] TemplateChars = { '{', '}', '<', '>', '$', '%' };

        public static List<ProfileIssue> Run(string dutProfilesFolder)
        {
            var issues = new List<ProfileIssue>();

            List<InstrumentConfig> all;
            try
            {
                all = SimulationConfig.LoadAllInstruments();
            }
            catch (Exception ex)
            {
                issues.Add(new("ERR", $"SimulationSetup.xml cannot be read: {ex.Message}"));
                all = new List<InstrumentConfig>();
            }

            CheckRoster(all, issues);
            foreach (var cfg in all)
                CheckInstrumentProfile(cfg, issues);
            CheckDutProfiles(dutProfilesFolder, issues);

            return issues;
        }

        // ---- SimulationSetup.xml -------------------------------------------------------------

        private static void CheckRoster(List<InstrumentConfig> all, List<ProfileIssue> issues)
        {
            foreach (var role in RequiredRoles)
            {
                var enabled = all.Where(i => i.Enabled && string.Equals(i.Role, role, StringComparison.OrdinalIgnoreCase)).ToList();
                if (enabled.Count == 0)
                    issues.Add(new("ERR", $"No enabled {role} in SimulationSetup.xml."));
                else if (enabled.Count > 1)
                    issues.Add(new("ERR", $"{enabled.Count} {role} instruments are enabled ({string.Join(", ", enabled.Select(i => i.Model))}), only one can run."));
            }

            foreach (var group in all.Where(i => i.Enabled && !string.IsNullOrWhiteSpace(i.Port))
                                     .GroupBy(i => i.Port, StringComparer.OrdinalIgnoreCase)
                                     .Where(g => g.Count() > 1))
            {
                issues.Add(new("ERR", $"Port {group.Key} is used by several enabled instruments ({string.Join(", ", group.Select(i => i.Model))})."));
            }
        }

        // ---- Instrument profiles -------------------------------------------------------------

        private static void CheckInstrumentProfile(InstrumentConfig cfg, List<ProfileIssue> issues)
        {
            // A problem in a disabled profile is only a warning: it does not run.
            string level = cfg.Enabled ? "ERR" : "WARN";
            string path = SimulationConfig.ResolveProfilePath(cfg.XmlProfile);

            if (!File.Exists(path))
            {
                issues.Add(new(level, $"{cfg.Role} {cfg.Model}: profile file {cfg.XmlProfile} not found."));
                return;
            }

            XDocument doc;
            try
            {
                doc = XDocument.Load(path);
            }
            catch (Exception ex)
            {
                issues.Add(new(level, $"{cfg.XmlProfile}: invalid XML ({ex.Message})"));
                return;
            }

            if (cfg.Enabled)
                CheckDialect(cfg.XmlProfile, doc, issues);
        }

        // Every query listed in <Dialect><Queries .../> must answer at power-on. A query that only exists
        // as the target of a command (<Pair command="CONF:VOLT:DC" Query="CONF?" .../>) has no value until
        // that command is sent, so the DMM panel reads nothing and the simulator logs "Query not found".
        // The entries of one attribute are alternatives (first defined wins): one answering entry is enough.
        private static void CheckDialect(string file, XDocument doc, List<ProfileIssue> issues)
        {
            var staticQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // <Pair command="X?" .../>
            var targetQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // <Pair ... Query="X?" .../>

            foreach (var pair in doc.Descendants("Pair"))
            {
                string? command = (string?)pair.Attribute("command");
                if (command != null && command.Contains('?'))
                    staticQueries.Add(Normalize(command));

                foreach (var attr in pair.Attributes().Where(a => QueryAttribute.IsMatch(a.Name.LocalName)))
                    targetQueries.Add(Normalize(attr.Value));
            }

            foreach (var queries in doc.Descendants("Dialect").Elements("Queries"))
            {
                foreach (var attr in queries.Attributes())
                {
                    var tokens = attr.Value.Split(',')
                        .Select(Normalize)
                        .Where(t => t.Contains('?') && t.IndexOfAny(TemplateChars) < 0)
                        .ToList();
                    if (tokens.Count == 0) continue;

                    // The simulator rewrites some mnemonics before lookup (e.g. RANGE1? -> RANGE?).
                    var names = tokens.SelectMany(NamesWithAlias).ToList();

                    if (names.Any(staticQueries.Contains))
                        continue;

                    string where = $"{file}: Dialect {attr.Name.LocalName}=\"{attr.Value}\"";
                    if (names.Any(targetQueries.Contains))
                        issues.Add(new("WARN", $"{where} has no power-on value, it is only set by commands. Add <Pair command=\"{tokens[0]}\" response=\"...\"/>."));
                    else
                        issues.Add(new("WARN", $"{where} has no matching <Pair> in the profile."));
                }
            }
        }

        private static IEnumerable<string> NamesWithAlias(string query)
        {
            yield return query;
            if (InstSimulator.FullCommandAliases.TryGetValue(query, out var target))
                yield return Normalize(target);
        }

        private static string Normalize(string query) => query.Trim().TrimStart(':').ToUpperInvariant();

        // ---- DUT profiles --------------------------------------------------------------------

        private static void CheckDutProfiles(string folder, List<ProfileIssue> issues)
        {
            if (!Directory.Exists(folder))
            {
                issues.Add(new("WARN", $"DUT profiles folder not found: {folder}"));
                return;
            }

            foreach (var file in Directory.GetFiles(folder, "*.xml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(file);
                try
                {
                    var doc = XDocument.Load(file);
                    int incomplete = doc.Descendants("Wire").Count(w => w.Attribute("from") == null || w.Attribute("to") == null);
                    if (incomplete > 0)
                        issues.Add(new("WARN", $"{name}: {incomplete} <Wire> without from/to."));
                }
                catch (Exception ex)
                {
                    issues.Add(new("ERR", $"{name}: invalid XML ({ex.Message})"));
                }
            }
        }
    }
}
