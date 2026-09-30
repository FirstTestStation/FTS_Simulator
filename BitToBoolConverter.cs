using System;
using System.Globalization;
using System.Windows.Data;

namespace FTS_Simulator.Converters
{
    /// <summary>
    /// Converts an int (e.g. InterconnectIOViewModel.Port0/Port1) into a bool for a single bit,
    /// so a byte value can drive 8 individual LED dots in XAML.
    /// ConverterParameter is the bit index as a string ("0".."7").
    /// </summary>
    public class BitToBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value == null || parameter == null) return false;
            int val = System.Convert.ToInt32(value);
            int bit = int.Parse((string)parameter, CultureInfo.InvariantCulture);
            return (val & (1 << bit)) != 0;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException("BitToBoolConverter is one-way.");
    }
}
