using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Animation;
using MyPanel.Localization;

namespace MyPanel.Setup;

/// <summary>
/// 客户端「检查更新」安装阶段的动画窗口：接入 SetupEngine.Install 的真实进度，
/// 装完显示对勾并等新面板窗口出现后再淡出，让整个更新过程连贯、看得见。
/// </summary>
public partial class UpdateProgressWindow : Window
{
    private static readonly Regex VersionPattern = new(@"^\d+(?:\.\d+){1,3}$", RegexOptions.CultureInvariant);

    private readonly string _fromVersion;
    private readonly string _toVersion;
    private bool _completed;
    private double _trackWidth;
    private double _percent;
    private string _lastPhase = "";

    public UpdateProgressWindow(string? fromVersion, string toVersion)
    {
        InitializeComponent();
        MyPanel.App.WindowCorners.Apply(this);

        _fromVersion = NormalizeVersion(fromVersion);
        _toVersion = toVersion;
        VersionText.Text = _fromVersion.Length > 0 &&
                           !_fromVersion.Equals(_toVersion, StringComparison.OrdinalIgnoreCase)
            ? $"v{_fromVersion}  →  v{_toVersion}"
            : $"v{_toVersion}";

        Loaded += OnLoaded;
        SizeChanged += (_, _) => SyncTrackWidth();
    }

    private static string NormalizeVersion(string? value)
    {
        var text = (value ?? "").Trim().TrimStart('v', 'V');
        return VersionPattern.IsMatch(text) ? text : "";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _trackWidth = TrackGrid.ActualWidth;
        SyncTrackWidth();

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Root.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        RootScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        RootScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });

        // 进度环持续旋转
        SpinnerRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1150)) { RepeatBehavior = RepeatBehavior.Forever });

        // Logo 缓慢呼吸，避免窗口像卡住
        var breathe = new DoubleAnimation(1, 1.07, TimeSpan.FromMilliseconds(900))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        LogoScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, breathe);
        LogoScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, breathe.Clone());

        // 进度条流光
        ShineShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
            new DoubleAnimation(-96, 520, TimeSpan.FromMilliseconds(1500)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    private void SyncTrackWidth()
    {
        _trackWidth = TrackGrid.ActualWidth;
        if (_trackWidth <= 0) return;
        if (_completed)
        {
            ProgressFill.BeginAnimation(WidthProperty, null);
            ProgressFill.Width = _trackWidth;
        }
        else if (_percent > 0)
        {
            ProgressFill.BeginAnimation(WidthProperty, null);
            ProgressFill.Width = Math.Max(2, _trackWidth * _percent / 100.0);
        }
    }

    /// <summary>后台线程上报真实安装进度：百分比平滑推进 + 阶段文案淡入切换。</summary>
    public void ReportProgress(int percent, string phase)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ReportProgress(percent, phase)));
            return;
        }
        if (_completed) return;

        var value = Math.Clamp(percent, 0, 100);
        _percent = value;
        PercentText.Text = value + "%";

        if (!string.IsNullOrWhiteSpace(phase) && !phase.Equals(_lastPhase, StringComparison.Ordinal))
            SwapPhase(phase);

        if (_trackWidth <= 0) _trackWidth = TrackGrid.ActualWidth;
        if (_trackWidth > 0)
        {
            var target = _trackWidth * value / 100.0;
            ProgressFill.BeginAnimation(WidthProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    private void SwapPhase(string phase)
    {
        _lastPhase = phase;
        PhaseText.Text = phase;
        PhaseText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    /// <summary>安装完成：进度环换成白色对勾，文案切到「正在启动 MyPanel…」。</summary>
    public void MarkCompleted()
    {
        if (_completed) return;
        _completed = true;
        _percent = 100;

        if (_trackWidth <= 0) _trackWidth = TrackGrid.ActualWidth;
        ProgressFill.BeginAnimation(WidthProperty, new DoubleAnimation(Math.Max(0, _trackWidth), TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        PercentText.Text = "100%";
        Shine.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, 0, TimeSpan.FromMilliseconds(200)));

        // 旋转环和 Logo 淡出，对勾弹出
        Spinner.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)));
        LogoBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)));
        DoneBadge.Visibility = Visibility.Visible;
        DoneBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        var pop = new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(360))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 }
        };
        DoneScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pop);
        DoneScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pop.Clone());

        TitleText.Text = L.T("更新完成");
        SwapPhase(L.T("正在启动 MyPanel…"));
        HintText.Text = "MyPanel " + _toVersion + L.T(" 已安装完成");
    }

    /// <summary>淡出并轻微放大，给新面板腾出画面。</summary>
    public Task FadeOutAsync()
    {
        var tcs = new TaskCompletionSource();
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease };
        fade.Completed += (_, _) => tcs.TrySetResult();
        Root.BeginAnimation(OpacityProperty, fade);
        var grow = new DoubleAnimation(1, 1.035, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease };
        RootScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, grow);
        RootScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, grow.Clone());
        return tcs.Task;
    }
}
