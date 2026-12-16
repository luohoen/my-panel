using System.Windows;

namespace MyPanel.App.Views;

/// <summary>打赏作者：并排展示支付宝与微信收款码。</summary>
public partial class DonateWindow : Window
{
    public DonateWindow()
    {
        InitializeComponent();
        WindowCorners.Apply(this);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
