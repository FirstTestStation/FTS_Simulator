using System.Windows;
using System.Windows.Controls;

namespace FTS_Simulator.Views
{
    public partial class AwgView : UserControl
    {
        public AwgView()
        {
            InitializeComponent();
        }

        // Opens the model menu for the AWG role; picking another model updates
        // SimulationSetup.xml and restarts the simulator (see InstrumentPicker).
        private void SelectInstrument_Click(object sender, RoutedEventArgs e) =>
            InstrumentPicker.Show((Button)sender, "AWG");
    }
}