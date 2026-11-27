using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using FTS_Simulator.MVVM;
using FTS_Simulator.Models;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    public class MainViewModel : ViewModelBase
    {
        public ScopeViewModel Scope { get; }
        public DmmViewModel Dmm { get; }
        public PsuViewModel Psu { get; }
        public AwgViewModel Awg { get; }
        public InterconnectIOViewModel InterconnectIO { get; }
        public DutViewModel Dut { get; }

        public ObservableCollection<LogEntry> Log { get; } = new();

        // Text log of this session (Logs\FTS_Simulator-<date>.txt), like the OpenTAP log of a test run.
        // Clear log closes the file and starts a new one (SessionLog.StartNewFile), so LogFilePath follows the current file.
        // Null if no folder is writable: the simulator then simply runs without a file.
        private readonly SessionLog? _sessionLog;
        public string? LogFilePath => _sessionLog?.FilePath;
        public RelayCommand OpenLogFolderCommand { get; }
        public RelayCommand ClearLogCommand { get; }

        // Serial (com0com) instrument simulators, one InstSimulator+SerialSimServer per
        // enabled <Instrument> entry in SimulationSetup.xml.
        private readonly List<(InstSimulator Sim, SerialSimServer Server)> _serialInstruments = new();

        public MainViewModel()
        {
            _sessionLog = SessionLog.TryCreate(AppInfo.Title);
            OpenLogFolderCommand = new RelayCommand(_ => OpenLogFile());
            ClearLogCommand = new RelayCommand(_ => ClearLog());

            RunProfileCheck();

            // The AWG's InstSimulator is created here (not inside AwgViewModel) so the
            // exact same instance can be reused below for its serial-side host — TCP
            // and com0com are the same simulated AWG and must share one state.
            var awgSim = new InstSimulator();
            Awg = new AwgViewModel(awgSim, SimulationConfig.GetProfilePath("AWG"));

            var dmmSim = new InstSimulator();
            Dmm = new DmmViewModel(dmmSim, SimulationConfig.GetProfilePath("DMM"));

            var psuSim = new InstSimulator();
            Psu = new PsuViewModel(psuSim, SimulationConfig.GetProfilePath("PSU"));

            var scopeSim = new InstSimulator();
            Scope = new ScopeViewModel(scopeSim, SimulationConfig.GetProfilePath("Scope"));

            var interconnectSim = new InstSimulator();
            InterconnectIO = new InterconnectIOViewModel(
                interconnectSim,
                SimulationConfig.GetProfilePath("InterconnectIO"),
                SimulationConfig.ResolveConfigPath("SignalMap.xml"));

            Dut = new DutViewModel(InterconnectIO, SimulationConfig.ResolveDutProfilesFolder(),
                Awg, Scope, Dmm, Psu);

            // DUT fault buttons write their ON/OFF state to the SCPI log.
            Dut.LogSink = (instrument, direction, text) => AddLog(instrument, direction, text);
            LogDutContext();

            AddLog("SIM", "SYS", _sessionLog != null
                ? $"Session log: {_sessionLog.FilePath}"
                : "Session log: no writable folder, the log is not saved.");

            StartSerialInstruments();
        }

        /// <summary>
        /// Starts a serial (com0com) SCPI server for every instrument marked
        /// enabled="true" in SimulationSetup.xml — the source of truth for which
        /// models are live is that file now, not the presence of a file on disk.
        /// The AWG role reuses AwgViewModel's own InstSimulator so the TCP-facing
        /// preview and the serial-facing driver session never drift apart; every
        /// other role gets its own fresh InstSimulator.
        /// </summary>
        private void StartSerialInstruments()
        {
            foreach (var config in SimulationConfig.LoadEnabledInstruments())
            {
                InstSimulator sim;

                if (string.Equals(config.Role, "AWG", StringComparison.OrdinalIgnoreCase))
                {
                    sim = Awg.Simulator; // already loaded in the constructor above
                }
                else if (string.Equals(config.Role, "DMM", StringComparison.OrdinalIgnoreCase))
                {
                    sim = Dmm.Simulator; // already loaded in the constructor above
                }
                else if (string.Equals(config.Role, "PSU", StringComparison.OrdinalIgnoreCase))
                {
                    sim = Psu.Simulator; // already loaded in the constructor above
                }
                else if (string.Equals(config.Role, "Scope", StringComparison.OrdinalIgnoreCase))
                {
                    sim = Scope.Simulator; // already loaded in the constructor above
                }
                else if (string.Equals(config.Role, "InterconnectIO", StringComparison.OrdinalIgnoreCase))
                {
                    sim = InterconnectIO.Simulator; // already loaded in the constructor above
                }
                else
                {
                    sim = new InstSimulator();
                    sim.LoadConfig(SimulationConfig.ResolveProfilePath(config.XmlProfile));
                }

                if (string.IsNullOrWhiteSpace(sim.DefaultPort))
                {
                    AddLog(config.Role.ToUpperInvariant(), "ERR", "No \"port\" attribute in XML — skipped.");
                    continue;
                }

                var server = new SerialSimServer(sim.DefaultPort, sim);
                string label = config.Role.ToUpperInvariant();

                server.Traffic += (cmd, resp) =>
                {
                    // BeginInvoke (async), not Invoke: this callback runs inside
                    // SerialSimServer's _portLock, on the serial worker thread. A
                    // blocking Invoke here holds that lock — and therefore stalls
                    // processing of the NEXT already-arrived command — for however
                    // long the UI thread takes to catch up, which grows over a long
                    // test sequence as Log approaches its 500-entry cap (each Add
                    // AND each trimming RemoveAt(0) is its own CollectionChanged
                    // notification). BeginInvoke queues the UI update and returns
                    // immediately, so the serial thread is never held hostage by
                    // how backed up the UI thread happens to be.
                    // The time stamp is taken here, on the serial thread, so the session file keeps the real timing
                    // even when the UI thread is late (the time is the end of the exchange: the answer has been sent).
                    var when = DateTime.Now;
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        AddLog(label, "RX", cmd, when);
                        if (resp != null)
                            AddLog(label, "TX", resp, when);
                    });
                };

                try
                {
                    server.Start();
                    AddLog(label, "SYS", $"Serial simulator started on {sim.DefaultPort} ({sim.ModelName}).");
                }
                catch (Exception ex)
                {
                    AddLog(label, "ERR", $"Failed to open {sim.DefaultPort}: {ex.Message}");
                    continue;
                }

                _serialInstruments.Add((sim, server));
            }
        }

        private void AddLog(string instrument, string direction, string text, DateTime? time = null)
        {
            _sessionLog?.Write(time ?? DateTime.Now, instrument, direction, text);
            Log.Add(new LogEntry { Instrument = instrument, Direction = direction, Text = text });
            while (Log.Count > 500)
                Log.RemoveAt(0);
        }

        // True once an instrument selection was saved to SimulationSetup.xml but not applied yet.
        private bool _restartPending;
        public bool RestartPending { get => _restartPending; set => SetField(ref _restartPending, value); }

        /// <summary>Startup check of SimulationSetup.xml, the enabled instrument profiles and the DUT
        /// profiles (see ProfileValidator). Findings go to the SCPI LOG and to the session file.</summary>
        private void RunProfileCheck()
        {
            var issues = ProfileValidator.Run(SimulationConfig.ResolveDutProfilesFolder());
            foreach (var issue in issues)
                AddLog("CHECK", issue.Level, issue.Text);

            int errors = issues.Count(i => i.Level == "ERR");
            AddLog("CHECK", "SYS", issues.Count == 0
                ? "Profile check OK."
                : $"Profile check: {errors} error(s), {issues.Count - errors} warning(s).");
        }

        /// <summary>Empties the SCPI LOG panel and starts a new session file (button of the SCPI LOG panel).
        /// The previous file is closed and keeps its history; the new one starts with the DUT context.</summary>
        private void ClearLog()
        {
            Log.Clear();
            _sessionLog?.StartNewFile();      // closes the current file, opens the next one
            AddLog("SIM", "SYS", "Log cleared, new session file started.");
            LogDutContext();
        }

        // Context line written at the top of every session file (startup and after Clear log).
        private void LogDutContext()
        {
            AddLog("DUT", "SYS", $"DUT profile in use: {Dut.SelectedProfile ?? "none"}");
        }

        /// <summary>Shows the session log file in Explorer (button of the SCPI LOG panel).</summary>
        private void OpenLogFile()
        {
            try
            {
                if (_sessionLog == null) return;
                if (File.Exists(_sessionLog.FilePath))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_sessionLog.FilePath}\"") { UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo(_sessionLog.Folder) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AddLog("SIM", "ERR", $"Cannot open the log folder: {ex.Message}");
            }
        }

        // Shutdown runs twice on a restart (explicit call, then the window's Closing event):
        // the second call must not touch the already disposed session log.
        private bool _isShutDown;

        public void Shutdown()
        {
            if (_isShutDown) return;
            _isShutDown = true;

            foreach (var (_, server) in _serialInstruments)
                server.Stop();
            _serialInstruments.Clear();

            AddLog("SIM", "SYS", "Session ended.");
            _sessionLog?.Dispose();
        }
    }
}