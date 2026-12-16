using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;
using MyPanel.Localization;

namespace MyPanel.App.Localization;

/// <summary>
/// 把 key（中文原文）交给 LocConverter 查字典的转换器。
/// </summary>
public sealed class LocConverter : IValueConverter
{
    public static readonly LocConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = parameter as string ?? value as string ?? "";
        return L.T(key);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// XAML 文案标记扩展。把界面上的中文字面量包一层即可随语言切换：
/// 例：&lt;TextBlock Text="{loc:Loc '保存设置'}" /&gt;
/// 参数就是中文原文，同时作为字典的 key；中文模式原样显示，英文模式查字典。
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        // 关键：必须绑定到具体条目对象的 Value 属性。
        // 之前绑定到 TranslationSource 实例本身（无 Path + Converter）时 WPF 只在首次求值，
        // 切换语言发出 PropertyChanged 也不会重新调用转换器，界面会停留在旧语言。
        var binding = new Binding(nameof(TranslationEntry.Value))
        {
            Source = TranslationSource.Instance.Entry(Key),
            Mode = BindingMode.OneWay
        };
        return binding.ProvideValue(serviceProvider);
    }
}
