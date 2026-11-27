using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FTS_Simulator.ViewModels;

namespace FTS_Simulator
{
    public static class InstrumentPicker
    {
        // Saves the selection to SimulationSetup.xml only; the simulator keeps running
        // with the current instruments until the user clicks the restart button in the log bar.
        public static void Show(Button anchor, string role)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            foreach (var cfg in SimulationConfig.LoadAllInstruments()
                .Where(i => string.Equals(i.Role, role, StringComparison.OrdinalIgnoreCase)))
            {
                var item = new MenuItem { Header = cfg.Model, IsChecked = cfg.Enabled };
                item.Click += (_, _) =>
                {
                    if (cfg.Enabled) return;
                    SimulationConfig.SelectInstrument(role, cfg.Model);
                    if (Application.Current.MainWindow?.DataContext is MainViewModel vm)
                        vm.RestartPending = true;
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        // Restarts the simulator: frees the com0com ports, then opens a fresh MainWindow whose
        // MainViewModel re-reads SimulationSetup.xml (only enabled instruments are started).
        public static void Restart()
        {
            var app = Application.Current;
            var old = app.MainWindow;

            (old?.DataContext as MainViewModel)?.Shutdown();

            var fresh = new MainWindow();
            if (old != null)
            {
                fresh.WindowStartupLocation = WindowStartupLocation.Manual;
                fresh.Left = old.Left; fresh.Top = old.Top;
                fresh.Width = old.Width; fresh.Height = old.Height;
            }
            app.MainWindow = fresh;
            fresh.Show();
            old?.Close();
        }
    }
}