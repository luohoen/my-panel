using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using MyPanel.App.ViewModels;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.Views;

public sealed class PhpExtensionRow : ObservableObject
{
    private bool _enabled;
    private bool _installed;
    private bool _installing;
    private double _installPercent = -1;
    private string _installDetail = "";

    public PhpExtensionRow(PhpExtension extension)
    {
        Ext = extension;
        _enabled = extension.Enabled;
        _installed = extension.Installed;
    }

    public PhpExtension Ext { get; }
    public string Title => L.T(Ext.Title);
    public string Name => Ext.Name;
    public string Description => L.T(Ext.Description);
    public string SourceText => L.T(Ext.SourceText);
    public bool IsBuiltIn => Ext.BuiltIn;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!Set(ref _enabled, value)) return;
            Ext.Enabled = value;                 // 勾选结果要能传到 Save()
            OnPropertyChanged(nameof(ShowEnabledBadge));
        }
    }

    public bool Installed
    {
        get => _installed;
        set
        {
            if (!Set(ref _installed, value)) return;
            Ext.Installed = value;
            OnPropertyChanged(nameof(NotInstalled));
            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(CanToggle));
            OnPropertyChanged(nameof(ShowInstallButton));
            OnPropertyChanged(nameof(ShowEnabledBadge));
        }
    }

    /// <summary>当前正在安装这一行：显示行内进度、禁用重复点击。</summary>
    public bool Installing
    {
        get => _installing;
        set
        {
            if (!Set(ref _installing, value)) return;
            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(InstallButtonText));
        }
    }

    /// <summary>行内下载进度；-1 为不确定进度（查询版本 / 解压阶段显示滑动动画）。</summary>
    public double InstallPercent
    {
        get => _installPercent;
        set
        {
            if (!Set(ref _installPercent, value)) return;
            OnPropertyChanged(nameof(InstallIsIndeterminate));
            OnPropertyChanged(nameof(InstallPercentText));
        }
    }

    public bool InstallIsIndeterminate => _installPercent < 0;

    public string InstallPercentText => InstallIsIndeterminate ? L.T("处理中") : $"{_installPercent:F0}%";

    /// <summary>下载细节：阶段、已下载 / 总量、瞬时速度，只在这一行内显示。</summary>
    public string InstallDetail
    {
        get => _installDetail;
        set => Set(ref _installDetail, value);
    }

    public void ResetProgress()
    {
        InstallPercent = -1;
        InstallDetail = "";
    }

    public bool NotInstalled => !_installed;

    /// <summary>静态编译的内置扩展不能勾选（内核自带，不需要写 extension= 行）。</summary>
    public bool CanToggle => _installed && !Ext.BuiltIn;

    public bool CanInstall => !_installed && !_installing && !Ext.BuiltIn;
    public bool ShowInstallButton => !_installed && !Ext.BuiltIn;
    public bool ShowEnabledBadge => _enabled && !Ext.BuiltIn;

    public string InstallButtonText => _installing ? L.T("安装中…") :
        Ext.Pecl is not null ? L.T("下载安装") : L.T("补齐 dll");
}

public sealed class PhpExtensionsViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private RuntimeInstance? _php;
    private string _selectedVersion = "";
    private string _status = "";
    private string _filter = "";
    private bool _busy;

    public PhpExtensionsViewModel(PanelEngine engine, RuntimeInstance php)
    {
        _engine = engine;
        _php = php;
        foreach (var item in engine.Runtimes.Installed.Where(r => r.Kind == RuntimeKind.Php)
                     .Select(r => r.Version).Distinct())
            PhpVersions.Add(item);
        // 从某个版本的「应用详情」直接进来时，即使它刚被导入/登记，也要能在下拉里选中
        if (!PhpVersions.Any(v => v.Equals(php.Version, StringComparison.OrdinalIgnoreCase)))
            PhpVersions.Add(php.Version);
        _selectedVersion = php.Version;

        RowsView = System.Windows.Data.CollectionViewSource.GetDefaultView(Rows);
        RowsView.Filter = o => o is PhpExtensionRow row &&
                               (string.IsNullOrWhiteSpace(_filter) ||
                                row.Title.Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
                                row.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
                                row.Description.Contains(_filter, StringComparison.OrdinalIgnoreCase));

        DownloadCommand = new AsyncCommand(DownloadAsync, ex => Status = L.T("下载失败：") + L.T(ex.Message));
        SaveCommand = new RelayCommand(Save);
        ReloadCommand = new RelayCommand(Reload);
        OpenExtDirCommand = new RelayCommand(() =>
        {
            if (_php is null) return;
            var dir = PhpExtensionManager.ExtDirOf(_php);
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch (Exception ex) { Status = L.T(ex.Message); }
        });

        Reload();
    }

    public ObservableCollection<string> PhpVersions { get; } = [];
    public ObservableCollection<PhpExtensionRow> Rows { get; } = [];
    public System.ComponentModel.ICollectionView RowsView { get; }

    public string Filter
    {
        get => _filter;
        set
        {
            if (!Set(ref _filter, value)) return;
            RowsView.Refresh();
        }
    }

    public string SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (!Set(ref _selectedVersion, value)) return;
            _php = _engine.Runtimes.Installed.FirstOrDefault(r => r.Kind == RuntimeKind.Php && r.Version == value);
            Reload();
        }
    }

    public string PhpVersionText => _php is null ? "" : $"PHP {_php.Version}";
    public string ExtDirText => _php is null ? "" : PhpExtensionManager.ExtDirOf(_php);

    public bool Busy
    {
        get => _busy;
        set
        {
            if (!Set(ref _busy, value)) return;
            OnPropertyChanged(nameof(Idle));
        }
    }

    public bool Idle => !_busy;

    /// <summary>底部只放扫描统计 / 安装结果，不放任何下载进度（进度全部在扩展行内）。</summary>
    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public AsyncCommand DownloadCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand ReloadCommand { get; }
    public RelayCommand OpenExtDirCommand { get; }

    public void Reload()
    {
        Rows.Clear();
        if (_php is null)
        {
            Status = L.T("没有可用的 PHP 版本");
            return;
        }
        foreach (var extension in _engine.PhpExtensions.Scan(_php))
            Rows.Add(new PhpExtensionRow(extension));

        var installed = Rows.Count(r => r.Installed);
        var enabled = Rows.Count(r => r.Enabled && r.Installed);
        var builtIn = Rows.Count(r => r.IsBuiltIn);
        Status = L.T($"共 {Rows.Count} 个扩展 · 已安装 {installed} 个（内核内置 {builtIn} 个） · 已启用 {enabled} 个 · 保存后重启站点生效");
        OnPropertyChanged(nameof(PhpVersionText));
        OnPropertyChanged(nameof(ExtDirText));
    }

    private void Save()
    {
        if (_php is null) return;
        _engine.PhpExtensions.Save(_php, Rows.Select(r => r.Ext));
        Status = L.T($"已保存到 {PhpIni.PathFor(PhpExtensionManager.RootOf(_php))} · 重启站点后生效");
    }

    private async Task DownloadAsync(object? parameter)
    {
        if (_php is null || parameter is not PhpExtensionRow row) return;
        Busy = true;
        row.ResetProgress();
        row.Installing = true;
        Status = L.T($"正在安装 {row.Title}…");
        try
        {
            // Progress<T> 在 UI 线程构造，回调会自动封送回 UI 线程；
            // 百分比 / 字节 / 速度全部写回当前行，底部状态栏不再重复展示
            var progress = new Progress<InstallProgress>(p =>
            {
                row.InstallPercent = p.Percent;
                var speed = p.BytesPerSecond > 0 ? " · " + Speed(p.BytesPerSecond) : "";
                row.InstallDetail = (string.IsNullOrWhiteSpace(p.Message) ? L.T("准备中…") : L.T(p.Message)) + speed;
            });
            await _engine.PhpExtensions.InstallAsync(_php, row.Ext, progress).ConfigureAwait(true);
            row.Installed = row.Ext.Installed;
            row.Enabled = row.Ext.Enabled;
            Status = row.Ext.BuiltIn
                ? L.T($"{row.Title} 已编译进 PHP 内核，无需安装")
                : L.T($"{row.Title} 已安装并启用，重启站点后生效");
        }
        catch (Exception ex)
        {
            Status = L.T($"{row.Title} 安装失败：{L.T(ex.Message)}");
            MessageBox.Show(L.T($"{row.Title} 安装失败：\n{L.T(ex.Message)}\n\n可以点「打开 ext 目录」手动放入与当前 PHP 版本匹配的 dll。"),
                L.T("PHP 扩展"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            row.Installing = false;
            row.ResetProgress();
            Busy = false;
        }
    }

    private static string Speed(double bytes) => bytes >= 1048576
        ? $"{bytes / 1048576d:F1} MB/s"
        : $"{bytes / 1024d:F0} KB/s";
}

public partial class PhpExtensionsWindow : Window
{
    public PhpExtensionsWindow(PanelEngine engine, RuntimeInstance php)
    {
        InitializeComponent();
        WindowCorners.Apply(this);
        DataContext = new PhpExtensionsViewModel(engine, php);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => CaptionBar.ToggleMaximize(this, MaxButton);
}
