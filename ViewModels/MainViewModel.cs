using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

        // Serial (com0com) instrument simulators, one InstSimulator+SerialSimServer per
        // enabled <Instrument> entry in SimulationSetup.xml.
        private readonly List<(InstSimulator Sim, SerialSimServer Server)> _serialInstruments = new();

        public MainViewModel()
        {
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
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        AddLog(label, "RX", cmd);
                        if (resp != null)
                            AddLog(label, "TX", resp);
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

        private void AddLog(string instrument, string direction, string text)
        {
            Log.Add(new LogEntry { Instrument = instrument, Direction = direction, Text = text });
            while (Log.Count > 500)
                Log.RemoveAt(0);
        }

        public void Shutdown()
        {
            foreach (var (_, server) in _serialInstruments)
                server.Stop();
        }
    }
}
