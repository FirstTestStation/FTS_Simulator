using System;
using System.IO.Ports;
using System.Linq;

namespace SimulatorApp
{
    /// <summary>
    /// Serial-port SCPI server (com0com). Formerly logged directly to Console —
    /// now fires the Traffic event so the host app (WPF rack) can display it
    /// in its own log panel alongside the TCP-based instruments.
    /// </summary>
    public class SerialSimServer
    {
        private SerialPort? _serialPort;
        private readonly InstSimulator _simulator;
        private readonly string _portName;

        /// <summary>(received command, response text sent back, or null if nothing was sent)</summary>
        public event Action<string, string?>? Traffic;

        public SerialSimServer(string portName, InstSimulator simulator)
        {
            _portName = portName;
            _simulator = simulator;
        }

        public void Start()
        {
            // Initialize SerialPort using settings loaded from the XML via the simulator object.
            int baud = _simulator.BaudRate > 0 ? _simulator.BaudRate : 9600;

            _serialPort = new SerialPort(_portName, baud, _simulator.Parity, _simulator.DataBits, _simulator.StopBits)
            {
                Handshake = _simulator.Handshake,
                NewLine = _simulator.NewLine ?? "\n",
                ReadTimeout = 500,
                WriteTimeout = 500,
                // DTR/RTS are often required for USB-to-serial adapters to work correctly.
                DtrEnable = true,
                RtsEnable = true
            };

            _serialPort.DataReceived += SerialPort_DataReceived;

            // Let the caller (MainViewModel) catch and log failures — no Console here in a WPF app.
            _serialPort.Open();
            _serialPort.DiscardInBuffer();
        }

        // DataReceived can fire again on a new ThreadPool thread before a previous
        // invocation has finished — without this lock, two overlapping firings can
        // interleave their buffer/WriteLine access on the same SerialPort instance
        // (SerialPort is not safe for concurrent access).
        private readonly object _portLock = new object();

        // Manual accumulation buffer — see rationale on SerialPort_DataReceived below.
        private readonly System.Text.StringBuilder _rxBuffer = new System.Text.StringBuilder();

        private void SerialPort_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            lock (_portLock)
            {
                try
                {
                    if (_serialPort == null || !_serialPort.IsOpen) return;

                    // Do NOT use ReadTo/ReadLine here: both block the calling thread until
                    // the terminator shows up or ReadTimeout elapses, and on com0com virtual
                    // port pairs ReadTimeout is not always honored reliably — the thread can
                    // end up stuck inside ReadTo forever if a line's terminator never lands
                    // in the buffer the way ReadTo expects. That produces exactly the
                    // symptom seen here: no exception, no log, no response, and a leaked
                    // blocked thread that piles up across runs.
                    //
                    // Instead, drain whatever is already sitting in the OS receive buffer
                    // right now (non-blocking) and append it to our own buffer, then peel
                    // off complete lines from that buffer.
                    string chunk = _serialPort.ReadExisting();
                    _rxBuffer.Append(chunk);

                    string nl = _serialPort.NewLine;
                    int idx;
                    while ((idx = _rxBuffer.ToString().IndexOf(nl, StringComparison.Ordinal)) >= 0)
                    {
                        string rawIncoming = _rxBuffer.ToString(0, idx);
                        _rxBuffer.Remove(0, idx + nl.Length);

                        // Strip null bytes (\0) and other non-printable control characters.
                        string incoming = new string(rawIncoming.Where(c => !char.IsControl(c)).ToArray()).Trim();
                        if (string.IsNullOrEmpty(incoming)) continue;

                        var response = _simulator.GetFullResponseForExternalCommand(incoming);
                        string? sentText = null;

                        // Queries (?) return a value; setters usually return nothing but the prompt.
                        if (incoming.Contains("?"))
                        {
                            _serialPort.WriteLine(response.Text ?? "");
                            sentText = response.Text ?? "";
                        }

                        // Append the success prompt (e.g. "=>") if required by the instrument profile,
                        // to avoid timeouts/IO errors in drivers like OpenTAP or NI-VISA.
                        if (response.SendPrompt)
                        {
                            _serialPort.WriteLine(_simulator.SuccessPrompt);
                            sentText = sentText == null ? _simulator.SuccessPrompt : $"{sentText} | {_simulator.SuccessPrompt}";
                        }

                        Traffic?.Invoke(incoming, sentText);
                    }
                }
                catch (Exception ex)
                {
                    // Surface it instead of swallowing it — a silent catch here is
                    // exactly why the ADC0 "not responding" cause was invisible.
                    Traffic?.Invoke($"[ERROR on {_portName}]", ex.ToString());
                }
            }
        }

        public void Stop()
        {
            if (_serialPort != null && _serialPort.IsOpen)
            {
                _serialPort.Close();
                _serialPort.Dispose();
            }
        }
    }
}
