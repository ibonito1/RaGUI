using System;
using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using RaGUI.Core.Hardware;
using RaGUI.Core.Preview;
using Wpf.Ui.Controls;

namespace RaGUI.Infrastructure;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        bool b = value switch
        {
            bool x => x,
            null => false,
            string s => s.Length > 0,
            int i => i != 0,
            long l => l != 0,
            ICollection col => col.Count > 0,
            _ => true,
        };
        return b ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is bool b ? !b : value;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => value is bool b ? !b : value;
}

/// <summary>Enum ↔ bool for radio buttons: IsChecked="{Binding Op, Converter={StaticResource EnumBool}, ConverterParameter=Copy}".</summary>
public sealed class EnumBoolConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value?.ToString() == p?.ToString();
    public object ConvertBack(object value, Type t, object p, CultureInfo c) =>
        value is true ? Enum.Parse(t, p!.ToString()!) : Binding.DoNothing;
}

public sealed class DeviceClassToSymbolConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is DeviceClass d ? Symbol(d) : SymbolRegular.HardDrive20;

    // Note: WPF-UI can't draw icons above U+FFFF (e.g. HardDrive24), so HardDrive20 is used.
    public static SymbolRegular Symbol(DeviceClass d) => d switch
    {
        DeviceClass.NvmeSsd or DeviceClass.SataSsd => SymbolRegular.Storage24,
        DeviceClass.Hdd => SymbolRegular.HardDrive20,
        DeviceClass.UsbFlash or DeviceClass.UsbSsd or DeviceClass.UsbHdd => SymbolRegular.UsbStick24,
        DeviceClass.SdCard => SymbolRegular.UsbStick24,
        DeviceClass.NetworkWifi => SymbolRegular.Wifi124,
        DeviceClass.NetworkFast or DeviceClass.NetworkGigabit or DeviceClass.NetworkSlow or DeviceClass.NetworkUnknown => SymbolRegular.ServerMultiple20,
        DeviceClass.Virtual => SymbolRegular.Cloud24,
        _ => SymbolRegular.HardDrive20,
    };

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class SeverityToInfoBarConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is Severity s
        ? s switch
        {
            Severity.Info => InfoBarSeverity.Informational,
            Severity.Warning => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Error,
        }
        : InfoBarSeverity.Informational;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class ChangeKindToSymbolConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is ChangeKind k
        ? k switch
        {
            ChangeKind.New => SymbolRegular.DocumentAdd24,
            ChangeKind.Update => SymbolRegular.ArrowSync24,
            ChangeKind.OverwriteNewer => SymbolRegular.Warning24,
            ChangeKind.Delete => SymbolRegular.Delete24,
            ChangeKind.DeleteFolder => SymbolRegular.Delete24,
            ChangeKind.NewFolder => SymbolRegular.FolderAdd24,
            ChangeKind.ExtraKept => SymbolRegular.Document24,
            _ => SymbolRegular.Document24,
        }
        : SymbolRegular.Document24;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Picks a theme brush by name for a change kind (resolved at runtime so it follows the theme).</summary>
public sealed class ChangeKindToBrushConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        string key = value is ChangeKind k
            ? k switch
            {
                ChangeKind.New or ChangeKind.NewFolder => "SystemFillColorSuccessBrush",
                ChangeKind.Update => "AccentTextFillColorPrimaryBrush",
                ChangeKind.OverwriteNewer => "SystemFillColorCautionBrush",
                ChangeKind.Delete or ChangeKind.DeleteFolder => "SystemFillColorCriticalBrush",
                _ => "TextFillColorSecondaryBrush",
            }
            : "TextFillColorSecondaryBrush";
        return Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class BytesConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value switch
    {
        long l => Core.Format.Bytes(l),
        int i => Core.Format.Bytes(i),
        _ => "",
    };
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}
