using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace FTS_Simulator
{
    // One row from SimulationSetup.xml's <Instruments> section.
    public record InstrumentConfig(string Role, string Model, string XmlProfile, string Port, bool Enabled);

    /// <summary>
    /// Reads SimulationSetup.xml (see Instruments/SimulationSetup.xml) to resolve which
    /// instrument profile(s) are currently enabled, so ViewModels and the serial host
    /// don't hardcode a model/file name. "role" values match the OpenTAP instrument
    /// type: Scope / Dmm / Psu / Awg / InterconnectIO.
    /// </summary>
    public static class SimulationConfig
    {
        private const string SetupFileName = "SimulationSetup.xml";
        // Folder (next to the exe) holding SimulationSetup.xml and every instrument profile.
        private const string InstrumentFolder = "Instruments";
        private const string DutProfileFolder = "DutProfiles";

        private static string SetupPath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, InstrumentFolder, SetupFileName);

        // Any other root-level config file (e.g. SignalMap.xml), resolved next to the
        // exe, not inside Instruments/. If SignalMap.xml was moved into Instruments/ as
        // well, add InstrumentFolder to this Path.Combine.
        public static string ResolveConfigPath(string fileName) =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);

        // Folder containing every DutProfile*.xml file, resolved next to the exe.
        // DutViewModel scans this folder for its profile dropdown — drop new
        // DutProfile_xxx.xml files in here and they show up automatically, no
        // code change needed.
        public static string ResolveDutProfilesFolder() =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, DutProfileFolder);

        // All <Instrument> entries declared in SimulationSetup.xml, enabled or not.
        public static List<InstrumentConfig> LoadAllInstruments()
        {
            var doc = XDocument.Load(SetupPath);

            return doc.Root?
                .Element("Instruments")?
                .Elements("Instrument")
                .Select(e => new InstrumentConfig(
                    Role: (string)e.Attribute("role")!,
                    Model: (string)e.Attribute("model")!,
                    XmlProfile: (string)e.Attribute("xmlProfile")!,
                    Port: (string)e.Attribute("port")!,
                    Enabled: (string?)e.Attribute("enabled") == "true"))
                .ToList()
                ?? new List<InstrumentConfig>();
        }

        // Only the entries currently switched on — this is the "only enabled models
        // get loaded" filter, applied once, in one place.
        public static List<InstrumentConfig> LoadEnabledInstruments() =>
            LoadAllInstruments().Where(i => i.Enabled).ToList();

        // Full path to a profile file inside Instruments/, from its file name alone.
        public static string ResolveProfilePath(string xmlProfileFileName) =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, InstrumentFolder, xmlProfileFileName);

        // Convenience for callers that only care about one role (e.g. wiring AwgViewModel).
        // Throws if that role isn't enabled, so a misconfigured setup fails fast.
        public static string GetProfilePath(string role)
        {
            var entry = LoadEnabledInstruments()
                .FirstOrDefault(i => string.Equals(i.Role, role, StringComparison.OrdinalIgnoreCase));

            if (entry == null)
                throw new InvalidOperationException($"No enabled '{role}' instrument found in {SetupFileName}.");

            return ResolveProfilePath(entry.XmlProfile);
        }

        // Enables the given model of a role and disables the other models of that role,
        // then saves SimulationSetup.xml (comments and indentation are preserved).
        public static void SelectInstrument(string role, string model)
        {
            var doc = XDocument.Load(SetupPath, LoadOptions.PreserveWhitespace);

            foreach (var e in doc.Root!.Element("Instruments")!.Elements("Instrument")
                .Where(e => string.Equals((string?)e.Attribute("role"), role, StringComparison.OrdinalIgnoreCase)))
            {
                e.SetAttributeValue("enabled", (string?)e.Attribute("model") == model ? "true" : "false");
            }

            doc.Save(SetupPath, SaveOptions.DisableFormatting);
        }
    }
}