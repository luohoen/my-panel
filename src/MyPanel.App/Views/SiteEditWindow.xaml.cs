using System.Windows;
using MyPanel.App.ViewModels;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.Views;

public partial class SiteEditWindow : Window
{
    private readonly SiteDefinition _draft;
    private readonly PanelEngine _engine;
    private readonly SiteEditViewModel _vm;

    public SiteEditWindow(SiteDefinition draft, PanelEngine engine, bool isNew)
    {
        InitializeComponent();
        WindowCorners.Apply(this);
        _draft = draft;
        _engine = engine;
        _vm = new SiteEditViewModel(draft, engine, isNew);
        DataContext = _vm;
        TitleText.Text = isNew ? L.T("新建站点") : L.T($"编辑站点 · {draft.Name}");
        Title = isNew ? L.T("MyPanel · 新建站点") : L.T($"MyPanel · 编辑 {draft.Name}");
    }

    public SiteDefinition Result { get; private set; } = new();

    public bool CreateSample => _vm.CreateSample;

    /// <summary>开发期视觉回归：滚到指定位置，用来检查窗口下半部分的伪静态卡片。</summary>
    public void ScrollTo(double offset) => RootScroller.ScrollToVerticalOffset(offset);

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_vm.Name))
        {
            MessageBox.Show(L.T("请填写站点名称。"), "MyPanel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_vm.ListenPort is < 1 or > 65535)
        {
            MessageBox.Show(L.T("端口需要在 1 ~ 65535 之间。"), "MyPanel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var conflict = _engine.Config.Sites.FirstOrDefault(s =>
            s.Id != _draft.Id && s.ListenPort == _vm.ListenPort && s.Kind != SiteKind.Static);
        if (conflict is not null)
        {
            MessageBox.Show(L.T($"端口 {_vm.ListenPort} 已被站点「{conflict.Name}」占用。"), "MyPanel",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var runtime = _vm.Kind switch
        {
            SiteKind.Php => RuntimeKind.Php,
            SiteKind.Python => RuntimeKind.Python,
            SiteKind.NodeJs => RuntimeKind.NodeJs,
            SiteKind.Go => RuntimeKind.Go,
            SiteKind.Java => RuntimeKind.Java,
            _ => (RuntimeKind?)null
        };
        var version = _vm.RuntimeVersion == L.T("自动选择（最新已安装）") ? null : _vm.RuntimeVersion;
        if (runtime is { } r && _engine.Runtimes.Resolve(r, version) is null)
        {
            var answer = MessageBox.Show(
                L.T($"尚未安装 {KindText.Runtime(r)}，站点可以保存但无法启动。\n是否仍要保存？"),
                "MyPanel", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        Result = _vm.ToDefinition(_draft.Clone());
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => CaptionBar.ToggleMaximize(this, MaxButton);
}
