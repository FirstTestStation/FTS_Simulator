using System.Windows;
using System.Windows.Controls;

namespace FTS_Simulator.Views
{
    public partial class ScopeView : UserControl
    {
        public ScopeView()
        {
            InitializeComponent();
        }
        private void SelectInstrument_Click(object sender, RoutedEventArgs e) =>
          InstrumentPicker.Show((Button)sender, "SCOPE");
    }
}
