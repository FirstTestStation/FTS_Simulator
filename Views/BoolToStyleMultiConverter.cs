using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace FTS_Simulator.Views
{
    // Picks one of two Style objects based on a bool. WPF forbids a Style's own
    // Setter/Trigger from targeting the Style property of the element it applies
    // to ("Style object is not allowed to affect the Style property of the object
    // to which it applies"), so the Active -> FaultButton/ClearFaultButton swap in
    // DutView.xaml is done here instead, via a MultiBinding:
    //
    //   <Button.Style>
    //       <MultiBinding Converter="{StaticResource BoolToStyleMultiConverter}">
    //           <Binding Path="Active"/>
    //           <Binding Source="{StaticResource FaultButton}"/>
    //           <Binding Source="{StaticResource ClearFaultButton}"/>
    //       </MultiBinding>
    //   </Button.Style>
    public class BoolToStyleMultiConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values.Length < 3) return Binding.DoNothing;
            bool active = values[0] is bool b && b;
            return active ? values[1] : values[2];
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
