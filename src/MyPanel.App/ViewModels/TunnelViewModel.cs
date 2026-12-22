using System.Windows;
using System.Windows.Media;
using MyPanel.App.Converters;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

/// <summary>
/// 站点「外网访问」小窗口的视图模型：展示 Cloudflare Tunnel 状态、公网地址与二维码，
/// 提供一键开启 / 关闭；窗口打开期间由 DispatcherTimer 定时调用 Refresh() 跟随隧道状态。
/// </summary>
public sealed class TunnelViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private readonly SiteDefinition _site;
    private TunnelStatus _status = new();
    private string _lastQrUrl = "";
    private ImageSource? _qrImage;
    private bool _busy;
    private string _errorText = "";
    private bool _copied;

    public TunnelViewModel(PanelEngine engine, SiteDefinition site)
    {
        _engine = engine;
        _site = site;
        // 不用 AsyncCommand：开启/下载途中按钮要能立刻响应「取消」，不能被命令自身的运行锁挡住
        ToggleCommand = new RelayCommand(() => _ = ToggleAsync());
        CopyCommand = new RelayCommand(Copy);
        Refresh();
    }

    public string WindowTitle => $"{L.T("外网访问")} · {_site.Name}";
    public string SiteName => _site.Name;

    public RelayCommand ToggleCommand { get; }
    public RelayCommand CopyCommand { get; }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!Set(ref _busy, value)) return;
            OnPropertyChanged(nameof(PrimaryText));
            OnPropertyChanged(nameof(CanToggle));
        }
    }

    /// <summary>正在下载 / 等待公网地址时也允许点击按钮，用来随时取消本次开启。</summary>
    public bool CanToggle => !_busy || _status.State == TunnelState.Starting;

    public string PrimaryText =>
        _status.State == TunnelState.Starting
            ? (ShowProgress ? L.T("取消下载") : L.T("取消"))
            : _busy ? L.T("处理中…")
            : _status.State is TunnelState.Running or TunnelState.Reconnecting
                ? L.T("关闭外网访问")
                : L.T("开启外网访问");

    public string StatusText => _status.State switch
    {
        TunnelState.Running => L.T("运行中"),
        TunnelState.Starting => L.T("启动中"),
        TunnelState.Reconnecting => L.T("重连中"),
        TunnelState.Error => L.T("异常"),
        _ => _site.TunnelEnabled ? L.T("已暂停") : L.T("未开启")
    };

    public string StatusDetail
    {
        get
        {
            var detail = _status.State switch
            {
                TunnelState.Running => L.T("公网地址已生成，外网可直接访问"),
                TunnelState.Starting => _status.Message.Length > 0 ? L.T(_status.Message) : L.T("正在获取外网地址…"),
                TunnelState.Reconnecting => L.T("连接中断，正在自动重连…"),
                TunnelState.Error => _status.Message.Length > 0 ? L.T(_status.Message) : L.T("开启外网访问失败，请检查网络连接"),
                _ => _site.TunnelEnabled
                    ? L.T("站点未运行，启动站点后会自动恢复外网访问")
                    : L.T("开启后会生成一个临时公网地址")
            };
            return detail;
        }
    }

    public Brush StatusBrush => _status.State switch
    {
        TunnelState.Running => UiPalette.Green,
        TunnelState.Starting or TunnelState.Reconnecting => UiPalette.Amber,
        TunnelState.Error => UiPalette.Red,
        _ => UiPalette.Gray
    };

    public Brush StatusSoftBrush => _status.State switch
    {
        TunnelState.Running => UiPalette.GreenSoft,
        TunnelState.Starting or TunnelState.Reconnecting => UiPalette.AmberSoft,
        TunnelState.Error => UiPalette.RedSoft,
        _ => UiPalette.GraySoft
    };

    public string Url => _status.State == TunnelState.Running ? _status.Url : "";
    public bool HasUrl => Url.Length > 0;

    public double Progress => _status.Progress >= 0 ? Math.Clamp(_status.Progress, 0, 100) : 0;
    public bool ShowProgress => _status.State == TunnelState.Starting && _status.Progress >= 0;
    public string ProgressText => ShowProgress
        ? L.T($"正在下载 Cloudflare Tunnel {Progress:0}%")
        : "";

    public ImageSource? QrImage
    {
        get => _qrImage;
        private set
        {
            if (!Set(ref _qrImage, value)) return;
            OnPropertyChanged(nameof(HasQr));
        }
    }

    public bool HasQr => _qrImage is not null;

    public string CopyText => _copied ? L.T("已复制") : L.T("复制地址");

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (!Set(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _errorText.Length > 0;

    public string Note => L.T("临时公网地址，面板重启后会变化");

    /// <summary>定时与操作后调用：把引擎里的最新隧道状态同步到界面绑定。</summary>
    public void Refresh()
    {
        _status = _engine.Tunnel.GetStatus(_site);
        var url = Url;
        if (url != _lastQrUrl)
        {
            _lastQrUrl = url;
            QrImage = url.Length > 0 ? BuildQr(url) : null;
        }
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(StatusSoftBrush));
        OnPropertyChanged(nameof(Url));
        OnPropertyChanged(nameof(HasUrl));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(CanToggle));
    }

    private async Task ToggleAsync()
    {
        if (_busy)
        {
            // 正在开启 / 下载客户端：此时按钮是「取消下载」，立即中止本次开启，由原任务负责收尾
            if (_status.State == TunnelState.Starting) _engine.Tunnel.CancelEnable(_site);
            return;
        }
        SetError("");
        IsBusy = true;
        Refresh();
        try
        {
            var state = _engine.Tunnel.GetStatus(_site).State;
            if (state is TunnelState.Starting or TunnelState.Running or TunnelState.Reconnecting)
            {
                // 关闭外网访问会先取消正在进行的下载 / 开启，再立刻收回端口
                await _engine.Tunnel.DisableAsync(_site).ConfigureAwait(true);
            }
            else
            {
                var ok = await _engine.Tunnel.EnableAsync(_site).ConfigureAwait(true);
                if (!ok)
                {
                    var status = _engine.Tunnel.GetStatus(_site);
                    SetError(status.Message.Length > 0
                        ? L.T(status.Message)
                        : L.T("开启外网访问失败，请检查网络连接"));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 用户在下载途中点了取消：安静回到未开启状态，不弹错误
        }
        catch (Exception ex)
        {
            SetError(L.T(ex.Message));
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private void Copy()
    {
        var url = Url;
        if (url.Length == 0) return;
        try
        {
            Clipboard.SetText(url);
            SetError("");
            _copied = true;
            OnPropertyChanged(nameof(CopyText));
            _ = ResetCopyLabelAsync();
        }
        catch (Exception ex) { SetError(L.T(ex.Message)); }
    }

    private async Task ResetCopyLabelAsync()
    {
        await Task.Delay(1600).ConfigureAwait(true);
        _copied = false;
        OnPropertyChanged(nameof(CopyText));
    }

    private void SetError(string message)
    {
        ErrorText = message;
    }

    /// <summary>把公网地址画成二维码（纯托管生成矩阵，按行合并深色块绘制，边缘清晰）。</summary>
    public static ImageSource? BuildQr(string text)
    {
        try
        {
            var matrix = QrCode.Encode(text);
            var n = matrix.GetLength(0);
            // 二维码规范要求四周留 4 个模块的空白区，手机相机才能稳定识别
            const int quiet = 4;
            var total = n + quiet * 2;
            var group = new DrawingGroup();

            var background = new GeometryDrawing(Brushes.White, null,
                new RectangleGeometry(new Rect(0, 0, total, total)));
            group.Children.Add(background);

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                for (var row = 0; row < n; row++)
                {
                    var col = 0;
                    while (col < n)
                    {
                        if (!matrix[row, col]) { col++; continue; }
                        var start = col;
                        while (col < n && matrix[row, col]) col++;
                        var width = col - start;
                        var rect = new Rect(start + quiet, row + quiet, width, 1);
                        ctx.BeginFigure(rect.TopLeft, true, true);
                        ctx.LineTo(rect.TopRight, true, false);
                        ctx.LineTo(rect.BottomRight, true, false);
                        ctx.LineTo(rect.BottomLeft, true, false);
                    }
                }
            }
            geometry.Freeze();
            var dark = new SolidColorBrush(Color.FromRgb(0x17, 0x18, 0x1A));
            dark.Freeze();
            group.Children.Add(new GeometryDrawing(dark, null, geometry));
            group.Freeze();
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }
}
