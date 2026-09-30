using System.Collections.Specialized;
using System.Text;
using System.Windows;
using System.Windows.Input;
using FTS_Simulator.ViewModels;

namespace FTS_Simulator
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            Title = AppInfo.Title;
            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is MainViewModel vm)
            {
                // Auto-scroll the log to the newest entry.
                ((INotifyCollectionChanged)vm.Log).CollectionChanged += (_, args) =>
                {
                    if (LogListView.Items.Count > 0)
                        LogListView.ScrollIntoView(LogListView.Items[^1]);
                };
            }
        }

        private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (DataContext is MainViewModel vm)
                vm.Shutdown();
        }

        /// <summary>
        /// Wired from MainWindow.xaml via a CommandBinding on LogListView
        /// (ApplicationCommands.Copy) plus a Ctrl+C KeyBinding on the same
        /// control. Copies the selected log rows to the clipboard as
        /// tab-separated text (Time / Instrument / Direction / Text).
        /// </summary>
        private void LogListView_Copy_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (LogListView.SelectedItems.Count == 0)
                return;

            var sb = new StringBuilder();
            foreach (var item in LogListView.SelectedItems)
            {
                if (item is FTS_Simulator.Models.LogEntry entry)
                    sb.AppendLine($"{entry.TimeText}\t{entry.Instrument}\t{entry.Direction}\t{entry.Text}");
            }

            if (sb.Length > 0)
                Clipboard.SetText(sb.ToString());
        }
    }
}
