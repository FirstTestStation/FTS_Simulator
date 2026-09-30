using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace FTS_Simulator.ViewModels
{
    public class DutConnectionDef
    {
        public string DutLabel { get; set; } = "";
        public string SignalName { get; set; } = "";
    }

    public class DutFaultDef
    {
        public string Label { get; set; } = "";
        public string SignalName { get; set; } = "";
        public string ForcedValue { get; set; } = "0";

        // "Open wire" fault: cuts a specific <Wire> (or all wires into a pin, when
        // OpenWireFrom is empty) instead of forcing a signal's own query value —
        // for pins with no SCPI query of their own (PWR_RES_H, DVM_I, CUR_SENS_H...)
        // that ForcedValue/OverrideQueryValue has nothing to attach to.
        public string OpenWireFrom { get; set; } = "";
        public string OpenWireTo { get; set; } = "";
    }

    // A named-pin link between two instruments (or an instrument and an InterconnectIO
    // signal), e.g. <Wire from="AWG+" to="SCOPE_CH1+"/>. Resolved by DutViewModel
    // against whichever instrument ViewModels it was constructed with.
    public class DutWireDef
    {
        public string From { get; set; } = "";
        public string To { get; set; } = "";
    }

    public class DutProfile
    {
        public string Name { get; set; } = "DUT";
        public List<DutConnectionDef> Connections { get; set; } = new();
        public List<DutFaultDef> Faults { get; set; } = new();
        public List<DutWireDef> Wires { get; set; } = new();
    }

    public static class DutProfileLoader
    {
        public static DutProfile Load(string xmlPath)
        {
            var root = XDocument.Load(xmlPath).Root;

            var profile = new DutProfile
            {
                Name = (string?)root?.Attribute("name") ?? "DUT"
            };

            profile.Connections = root?
                .Elements("Connection")
                .Select(e => new DutConnectionDef
                {
                    DutLabel = (string?)e.Attribute("dutLabel") ?? "",
                    SignalName = (string?)e.Attribute("signal") ?? ""
                })
                .Where(c => c.SignalName.Length > 0)
                .ToList() ?? new List<DutConnectionDef>();

            // Only the first 3 faults become buttons — DutView.xaml expects exactly that many.
            profile.Faults = root?
                .Elements("Fault")
                .Select(e => new DutFaultDef
                {
                    Label = (string?)e.Attribute("label") ?? "Fault",
                    SignalName = (string?)e.Attribute("signal") ?? "",
                    ForcedValue = (string?)e.Attribute("forcedValue") ?? "0",
                    OpenWireFrom = (string?)e.Attribute("wireFrom") ?? "",
                    OpenWireTo = (string?)e.Attribute("wireTo") ?? ""
                })
                .Where(f => f.SignalName.Length > 0 || f.OpenWireTo.Length > 0)
                .Take(3)
                .ToList() ?? new List<DutFaultDef>();

            profile.Wires = root?
                .Elements("Wire")
                .Select(e => new DutWireDef
                {
                    From = (string?)e.Attribute("from") ?? "",
                    To = (string?)e.Attribute("to") ?? ""
                })
                .Where(w => w.From.Length > 0 && w.To.Length > 0)
                .ToList() ?? new List<DutWireDef>();

            return profile;
        }
    }
}
