#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Text;

namespace SimulatorApp
{
    /// <summary>
    /// Serial-port SCPI server (com0com).
    /// Supports ordinary newline-terminated SCPI text messages and IEEE 488.2
    /// definite-length binary blocks (#<n><length><data>). Binary payload bytes
    /// are never converted to text or filtered as control characters.
    /// </summary>
    public class SerialSimServer
    {
        private const int MaxBinaryBlockBytes = 16 * 1024 * 1024;

        private SerialPort? _serialPort;
        private readonly InstSimulator _simulator;
        private readonly string _portName;
        private readonly object _portLock = new object();
        private readonly List<byte> _rxBuffer = new List<byte>();

        /// <summary>
        /// (received command, response text sent back, or null if nothing was sent).
        /// Binary transfers are annotated in the received-command field.
        /// </summary>
        public event Action<string, string?>? Traffic;

        /// <summary>
        /// Raised when a binary block is received. The commandPrefix is the SCPI
        /// text before '#'; data contains only the binary payload, not its header.
        /// The simulator currently acknowledges the command prefix but does not
        /// itself store waveform data. A host may subscribe if it needs that data.
        /// </summary>
        public event Action<string, byte[]>? BinaryBlockReceived;

        /// <summary>
        /// Standard SCPI queries return their response line, not an additional
        /// success prompt. Set true only for a legacy serial instrument profile
        /// that explicitly requires a prompt after queries as well as writes.
        /// </summary>
        public bool SendPromptAfterQueries { get; set; } = false;

        public SerialSimServer(string portName, InstSimulator simulator)
        {
            _portName = portName;
            _simulator = simulator;
        }

        public void Start()
        {
            lock (_portLock)
            {
                if (_serialPort?.IsOpen == true)
                    return;

                // The profile decides: <Protocol PromptAfterQueries="true"> for instruments (Fluke 8808A) whose
                // drivers wait for the "=>" prompt after a query's value as well.
                if (_simulator.PromptAfterQueries)
                    SendPromptAfterQueries = true;

                int baud = _simulator.BaudRate > 0 ? _simulator.BaudRate : 9600;
                var port = new SerialPort(
                    _portName,
                    baud,
                    _simulator.Parity,
                    _simulator.DataBits,
                    _simulator.StopBits)
                {
                    Handshake = _simulator.Handshake,
                    NewLine = _simulator.NewLine ?? "\n",
                    ReadTimeout = 500,
                    WriteTimeout = 500,
                    DtrEnable = true,
                    RtsEnable = true
                };

                port.Open();
                port.DiscardInBuffer();
                _rxBuffer.Clear();
                _serialPort = port;
                port.DataReceived += SerialPort_DataReceived;
            }
        }

        private void SerialPort_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            lock (_portLock)
            {
                try
                {
                    SerialPort? port = _serialPort;
                    if (port == null || !port.IsOpen)
                        return;

                    // Read raw bytes. ReadExisting() is deliberately avoided because
                    // it decodes the stream as text and corrupts arbitrary binary data.
                    int available = port.BytesToRead;
                    if (available > 0)
                    {
                        byte[] chunk = new byte[available];
                        int read = port.Read(chunk, 0, chunk.Length);
                        for (int i = 0; i < read; i++)
                            _rxBuffer.Add(chunk[i]);
                    }

                    while (TryExtractMessage(out string command, out byte[]? binaryData))
                    {
                        if (string.IsNullOrWhiteSpace(command))
                            continue;

                        if (binaryData != null)
                        {
                            string prefix = command;
                            BinaryBlockReceived?.Invoke(prefix, binaryData);
                            ProcessCommand(prefix, binaryData.Length);
                        }
                        else
                        {
                            ProcessCommand(command, null);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Traffic?.Invoke($"[ERROR on {_portName}]", ex.ToString());
                }
            }
        }

        /// <summary>
        /// Extracts one complete SCPI message from the byte buffer.
        /// For definite-length blocks, the payload length comes from the IEEE 488.2
        /// header, so LF, NUL and other control bytes inside the payload are harmless.
        /// The message is terminated by LF (optionally preceded by CR).
        /// </summary>
        private bool TryExtractMessage(out string command, out byte[]? binaryData)
        {
            command = string.Empty;
            binaryData = null;

            int lfIndex = IndexOfByte(0x0A, 0);
            int hashIndex = IndexOfByte((byte)'#', 0);

            // A '#' before the first LF starts an IEEE 488.2 block.
            if (hashIndex >= 0 && (lfIndex < 0 || hashIndex < lfIndex))
            {
                // Need at least '#', the digit-count character and its first length digit.
                if (_rxBuffer.Count < hashIndex + 3)
                    return false;

                byte digitCountByte = _rxBuffer[hashIndex + 1];
                if (digitCountByte < (byte)'1' || digitCountByte > (byte)'9')
                {
                    // #0 (indefinite block) cannot safely be framed when payload data
                    // itself may contain LF. Fail explicitly rather than desynchronize.
                    throw new FormatException(
                        $"Unsupported or invalid IEEE 488.2 block header at byte {hashIndex}. " +
                        "This server expects definite-length blocks (#1 through #9). ");
                }

                int lengthDigits = digitCountByte - (byte)'0';
                int headerEnd = hashIndex + 2 + lengthDigits;
                if (_rxBuffer.Count < headerEnd)
                    return false;

                var lengthText = new StringBuilder(lengthDigits);
                for (int i = hashIndex + 2; i < headerEnd; i++)
                {
                    byte b = _rxBuffer[i];
                    if (b < (byte)'0' || b > (byte)'9')
                        throw new FormatException("Invalid digit in IEEE 488.2 binary block length.");
                    lengthText.Append((char)b);
                }

                if (!int.TryParse(lengthText.ToString(), NumberStyles.None,
                                  CultureInfo.InvariantCulture, out int payloadLength) ||
                    payloadLength < 0 || payloadLength > MaxBinaryBlockBytes)
                {
                    throw new FormatException(
                        $"Invalid or excessive IEEE 488.2 binary block length '{lengthText}'. " +
                        $"Maximum supported size is {MaxBinaryBlockBytes} bytes.");
                }

                int payloadStart = headerEnd;
                int payloadEnd = checked(payloadStart + payloadLength);

                // Wait for all payload bytes and the message terminator.
                if (_rxBuffer.Count <= payloadEnd)
                    return false;

                int lfAfterBlock = IndexOfByte(0x0A, payloadEnd);
                if (lfAfterBlock < 0)
                    return false;

                int prefixLength = hashIndex;
                while (prefixLength > 0 &&
                       (_rxBuffer[prefixLength - 1] == (byte)',' ||
                        _rxBuffer[prefixLength - 1] == (byte)' ' ||
                        _rxBuffer[prefixLength - 1] == (byte)'\t'))
                {
                    prefixLength--;
                }

                string prefix = BytesToCommandText(_rxBuffer.GetRange(0, prefixLength).ToArray());
                string suffix = BytesToCommandText(
                    _rxBuffer.GetRange(payloadEnd, lfAfterBlock - payloadEnd).ToArray());

                // Preserve any SCPI text after the block (for example ;*OPC?).
                command = suffix.Length == 0
                    ? prefix
                    : (prefix.Length == 0 ? suffix : prefix + suffix);

                binaryData = _rxBuffer.GetRange(payloadStart, payloadLength).ToArray();
                _rxBuffer.RemoveRange(0, lfAfterBlock + 1);
                return true;
            }

            // Ordinary text SCPI message: wait for its LF terminator.
            if (lfIndex < 0)
                return false;

            int textLength = lfIndex;
            if (textLength > 0 && _rxBuffer[textLength - 1] == (byte)'\r')
                textLength--;

            command = BytesToCommandText(_rxBuffer.GetRange(0, textLength).ToArray());
            _rxBuffer.RemoveRange(0, lfIndex + 1);
            return true;
        }

        /// <summary>
        /// Converts the text part of a message (never a binary payload) to a command string.
        /// NUL bytes are dropped: a client opening the port can emit a stray 0x00 before its
        /// first command, and string.Trim() does not remove it, so "\0*IDN?" would not match.
        /// </summary>
        private static string BytesToCommandText(byte[] bytes)
        {
            byte[] clean = bytes.Where(b => b != 0x00).ToArray();
            return Encoding.ASCII.GetString(clean).Trim();
        }

        private int IndexOfByte(byte value, int startIndex)
        {
            for (int i = Math.Max(0, startIndex); i < _rxBuffer.Count; i++)
            {
                if (_rxBuffer[i] == value)
                    return i;
            }
            return -1;
        }

        private void ProcessCommand(string command, int? binaryLength)
        {
            if (string.IsNullOrWhiteSpace(command))
                return;

            ResponseData response = _simulator.GetFullResponseForExternalCommand(command);
            string? sentText = null;
            bool isQuery = command.Contains("?", StringComparison.Ordinal);

            if (isQuery)
            {
                // A query gets exactly one response line. Sending a success prompt
                // as a second line can leave stale data for the next query and shift
                // every subsequent response by one.
                _serialPort!.WriteLine(response.Text ?? string.Empty);
                sentText = response.Text ?? string.Empty;

                if (SendPromptAfterQueries && response.SendPrompt)
                {
                    _serialPort.WriteLine(_simulator.SuccessPrompt);
                    sentText += " | " + _simulator.SuccessPrompt;
                }
            }
            else if (response.SendPrompt)
            {
                _serialPort!.WriteLine(_simulator.SuccessPrompt);
                sentText = _simulator.SuccessPrompt;
            }

            string loggedCommand = binaryLength.HasValue
                ? $"{command} [IEEE 488.2 binary block: {binaryLength.Value} bytes]"
                : command;
            Traffic?.Invoke(loggedCommand, sentText);
        }

        public void Stop()
        {
            lock (_portLock)
            {
                if (_serialPort == null)
                    return;

                _serialPort.DataReceived -= SerialPort_DataReceived;
                if (_serialPort.IsOpen)
                {
                    _serialPort.Close();
                    _serialPort.Dispose();
                }
                _serialPort = null;
                _rxBuffer.Clear();
            }
        }
    }
}