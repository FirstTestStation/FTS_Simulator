using System;

namespace FTS_Simulator.Models
{
    public class LogEntry
    {
        public DateTime Time { get; set; } = DateTime.Now;
        public string Instrument { get; set; } = "";

        public string Role { get; set; } = "";
        public string Direction { get; set; } = ""; // "RX" or "TX"
        public string Text { get; set; } = "";

        public string TimeText => Time.ToString("HH:mm:ss.fff");
    }
}
