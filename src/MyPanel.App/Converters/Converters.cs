using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.Converters;

public static class UiPalette
{
    // Fluent 蓝主色，与 Theme.xaml 的 AccentBrush 保持一致
    public static readonly SolidColorBrush Accent = Freeze("#0F6CBD");
    public static readonly SolidColorBrush AccentSoft = Freeze("#E8F1FB");
    public static readonly SolidColorBrush Green = Freeze("#17803C");
    public static readonly SolidColorBrush GreenSoft = Freeze("#E7F6EC");
    public static readonly SolidColorBrush Red = Freeze("#C62F23");
    public static readonly SolidColorBrush RedSoft = Freeze("#FDECEA");
    public static readonly SolidColorBrush Amber = Freeze("#A85C09");
    public static readonly SolidColorBrush AmberSoft = Freeze("#FEF3E4");
    public static readonly SolidColorBrush Gray = Freeze("#7A7B82");
    public static readonly SolidColorBrush GraySoft = Freeze("#F1F1F4");
    public static readonly SolidColorBrush Text = Freeze("#17181A");
    public static readonly SolidColorBrush Muted = Freeze("#63646A");
    public static readonly SolidColorBrush Transparent = Freeze("#00FFFFFF");
    public static readonly SolidColorBrush Purple = Freeze("#8138B3");
    public static readonly SolidColorBrush White = Freeze("#FFFFFF");
    public static readonly SolidColorBrush PurpleSoft = Freeze("#F6ECFC");
    public static readonly SolidColorBrush Cyan = Freeze("#0B7F8C");
    public static readonly SolidColorBrush CyanSoft = Freeze("#E6F6F8");
    public static readonly SolidColorBrush Orange = Freeze("#B23E0B");
    public static readonly SolidColorBrush OrangeSoft = Freeze("#FEF0E7");

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class StateBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RunState s ? s switch
        {
            RunState.Running => UiPalette.Green,
            RunState.Starting or RunState.Stopping => UiPalette.Amber,
            RunState.Failed => UiPalette.Red,
            _ => UiPalette.Gray
        } : UiPalette.Gray;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StateSoftBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RunState s ? s switch
        {
            RunState.Running => UiPalette.GreenSoft,
            RunState.Starting or RunState.Stopping => UiPalette.AmberSoft,
            RunState.Failed => UiPalette.RedSoft,
            _ => UiPalette.GraySoft
        } : UiPalette.GraySoft;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StateTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RunState s ? L.T(KindText.State(s)) : L.T("已停止");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class KindBrushConverter : IValueConverter
{
    public bool Soft { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is SiteKind k)
        {
            return k switch
            {
                SiteKind.Php => Soft ? UiPalette.PurpleSoft : UiPalette.Purple,
                SiteKind.Python => Soft ? UiPalette.AccentSoft : UiPalette.Accent,
                SiteKind.NodeJs => Soft ? UiPalette.GreenSoft : UiPalette.Green,
                SiteKind.Go => Soft ? UiPalette.CyanSoft : UiPalette.Cyan,
                SiteKind.Java => Soft ? UiPalette.OrangeSoft : UiPalette.Orange,
                _ => Soft ? UiPalette.GraySoft : UiPalette.Gray
            };
        }
        return Soft ? UiPalette.GraySoft : UiPalette.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>按运行时类型给「已安装的应用」卡片上色；Soft=true 取浅色底。</summary>
public sealed class RuntimeKindBrushConverter : IValueConverter
{
    public bool Soft { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RuntimeKind k ? k switch
        {
            RuntimeKind.Php => Soft ? UiPalette.PurpleSoft : UiPalette.Purple,
            RuntimeKind.Python => Soft ? UiPalette.AccentSoft : UiPalette.Accent,
            RuntimeKind.NodeJs => Soft ? UiPalette.GreenSoft : UiPalette.Green,
            RuntimeKind.Go => Soft ? UiPalette.CyanSoft : UiPalette.Cyan,
            RuntimeKind.Java => Soft ? UiPalette.OrangeSoft : UiPalette.Orange,
            RuntimeKind.Rust => Soft ? UiPalette.OrangeSoft : UiPalette.Orange,
            RuntimeKind.Nginx => Soft ? UiPalette.GreenSoft : UiPalette.Green,
            RuntimeKind.Redis => Soft ? UiPalette.RedSoft : UiPalette.Red,
            RuntimeKind.MySql => Soft ? UiPalette.AccentSoft : UiPalette.Accent,
            RuntimeKind.PostgreSql => Soft ? UiPalette.CyanSoft : UiPalette.Cyan,
            RuntimeKind.Dbx => Soft ? UiPalette.PurpleSoft : UiPalette.Purple,
            RuntimeKind.VsCode => Soft ? UiPalette.AccentSoft : UiPalette.Accent,
            RuntimeKind.Apache => Soft ? UiPalette.RedSoft : UiPalette.Red,
            RuntimeKind.Caddy => Soft ? UiPalette.CyanSoft : UiPalette.Cyan,
            RuntimeKind.Tomcat => Soft ? UiPalette.OrangeSoft : UiPalette.Orange,
            RuntimeKind.DotNet => Soft ? UiPalette.PurpleSoft : UiPalette.Purple,
            RuntimeKind.Ruby => Soft ? UiPalette.RedSoft : UiPalette.Red,
            RuntimeKind.MongoDB => Soft ? UiPalette.GreenSoft : UiPalette.Green,
            RuntimeKind.MariaDB => Soft ? UiPalette.CyanSoft : UiPalette.Cyan,
            RuntimeKind.SqlServer => Soft ? UiPalette.AccentSoft : UiPalette.Accent,
            RuntimeKind.Oracle => Soft ? UiPalette.OrangeSoft : UiPalette.Orange,
            RuntimeKind.Cloudflared => Soft ? UiPalette.OrangeSoft : UiPalette.Orange,
            _ => Soft ? UiPalette.GraySoft : UiPalette.Gray
        } : Soft ? UiPalette.GraySoft : UiPalette.Gray;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>启停切换按钮配色：运行中红底白字（停止动作），未启动蓝底白字（启动动作）。</summary>
public sealed class RunModeBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string mode && mode == "Running" ? UiPalette.Red : UiPalette.Accent;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>按「语言运行时 / 数据库 / 工具软件」给总览分组标题与分类徽标上色；Soft=true 取浅色底。</summary>
public sealed class CategoryBrushConverter : IValueConverter
{
    public bool Soft { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RuntimeCategory c ? c switch
        {
            RuntimeCategory.Language => Soft ? UiPalette.AccentSoft : UiPalette.Accent,
            RuntimeCategory.WebServer => Soft ? UiPalette.OrangeSoft : UiPalette.Orange,
            RuntimeCategory.Database => Soft ? UiPalette.PurpleSoft : UiPalette.Purple,
            RuntimeCategory.Tool => Soft ? UiPalette.CyanSoft : UiPalette.Cyan,
            _ => Soft ? UiPalette.GraySoft : UiPalette.Gray
        } : Soft ? UiPalette.GraySoft : UiPalette.Gray;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var b = value is bool v && v;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && v == Visibility.Visible;
}

public sealed class StringVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b && !b;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b && !b;
}

public sealed class PageActiveBackgroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value as string, parameter as string, StringComparison.Ordinal)
            ? UiPalette.Accent : UiPalette.Transparent;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class PageActiveForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value as string, parameter as string, StringComparison.Ordinal)
            ? UiPalette.White : UiPalette.Muted;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToOnOffConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b && b ? L.T("已启用") : L.T("未启用");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
