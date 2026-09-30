using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using FTS_Simulator.MVVM;

namespace FTS_Simulator.ViewModels
{
    // One <Signal> row from SignalMap.xml, with its live value filled in by whoever
    // owns the matching InstSimulator (see InterconnectIOViewModel).
    public class SignalRow : ViewModelBase
    {
        public string PinRef { get; set; } = "";
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? Address { get; set; }
        public string? GetCommand { get; set; }
        public string? SetCommand { get; set; }

        // True for signals that actually have a live SCPI query (Gpio, DigitalBit,
        // AnalogAdc, RelayChannel, RelayCom, RelayPwr, OC). False for Static/Debug/
        // Instrument entries, which are wiring info only — shown for reference.
        public bool IsLive => !string.IsNullOrEmpty(GetCommand);

        private string _value = "";
        public string Value { get => _value; set => SetField(ref _value, value); }

        // Highlight styling hook for boolean-like signals (relay closed, GPIO high, ...).
        private bool _isActive;
        public bool IsActive { get => _isActive; set => SetField(ref _isActive, value); }
    }

    public static class SignalMapLoader
    {
        public static List<SignalRow> Load(string xmlPath)
        {
            var doc = XDocument.Load(xmlPath);

            return doc.Root?
                .Elements("Signal")
                .Select(e => new SignalRow
                {
                    PinRef = (string?)e.Attribute("pinRef") ?? "",
                    Name = (string?)e.Attribute("name") ?? "",
                    Kind = (string?)e.Attribute("kind") ?? "",
                    Address = (string?)e.Attribute("address"),
                    GetCommand = (string?)e.Attribute("get"),
                    SetCommand = (string?)e.Attribute("set")
                })
                .ToList()
                ?? new List<SignalRow>();
        }
    }
}
