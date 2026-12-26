using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyPanel.App.ViewModels;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Localization;

namespace MyPanel.App;

public partial class App : Application
{
    public static PanelEngine? Engine { get; private set; }

    /// <summary>本地执行服务桥：供 MCP / CLI 调用唯一引擎实例，截图模式不启动。</summary>
    private static AgentBridge? _agentBridge;

    // 单实例：面板常驻托盘，重复双击 exe 时不再起第二个进程，而是把已有窗口唤到前台。
    // 锁和唤醒事件按数据目录区分：同一台机器上并存的安装版 / 绿色版各自管理自己的数据目录，
    // 不会再出现「第二个面板刚启动就被第一个实例接管、自己的数据目录根本打不开」的情况。
    private static readonly string DataRootScope = ComputeDataRootScope();
    private static readonly string InstanceMutexName = @"Local\MyPanel.SingleInstance." + DataRootScope;
    private static readonly string ShowEventName = @"Local\MyPanel.ShowWindow." + DataRootScope;

    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _showEvent;

    /// <summary>数据目录的稳定短哈希（FNV-1a 64），只用来给单实例锁与唤醒事件加作用域后缀。</summary>
    private static string ComputeDataRootScope()
    {
        string root;
        try { root = PanelPaths.Discover().Root; }
        catch { root = PanelPaths.DefaultRoot; }
        var normalized = root.TrimEnd('\\', '/').ToLowerInvariant();
        ulong hash = 14695981039346656037UL;
        foreach (var ch in normalized)
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }
        return hash.ToString("x16");
    }

    /// <summary>兜底：连 WindowCorners.Apply 都没调用的窗口，也在 Loaded 时补上图标。</summary>
    private static void EnsureWindowIcons()
    {
        if (WindowCorners.WindowIcon is null) return;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window) WindowCorners.ApplyIcon(window);
            }));
    }

    private void Application_Startup(object sender, StartupEventArgs e)
    {
        EnsureWindowIcons();
        // 提权辅助进程：不创建窗口，写完即退出（必须排在单实例判断之前）
        if (e.Args.Length >= 2 && e.Args[0] == HostsFile.ApplyArgument)
        {
            Shutdown(HostsFile.ApplyFromFile(e.Args[1]));
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == UserEnvironmentPath.ApplyArgument)
        {
            Shutdown(UserEnvironmentPath.ApplyMachineFromFile(e.Args[1]));
            return;
        }

        // 截图是开发期工具，允许与正在运行的面板并存（只读配置，不抢单实例锁）
        var capturing = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MYPANEL_CAPTURE"));
        if (!capturing && !ClaimSingleInstance())
        {
            Shutdown(0);
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        StartShowListener();

        try
        {
            Engine = PanelEngine.Create();
            // 界面语言：配置里没指定时按系统 UI 语言（中文系统中文，其余英文），必须在建窗口前应用。
            L.Apply(Engine.Config.Language);
            // agent 执行服务：面板运行时在本地开一个仅本机可访问的桥，
            // MCP / CLI 通过它复用这唯一的引擎，避免第二个进程重复管理端口和子进程。
            if (!capturing)
            {
                try { _agentBridge = AgentBridge.Start(Engine); }
                catch (Exception ex) { PanelLog.Warn("Agent bridge failed to start (panel unaffected): " + L.En(ex.Message)); }
            }
            var window = new MainWindow(Engine);
            MainWindow = window;
            window.Show();
            // --tray / /tray：启动后直接收进托盘（开机自启、脚本拉起时用）
            if (e.Args.Any(a => a is "--tray" or "/tray" or "--minimized" or "/minimized"))
                window.Hide();
            CaptureForReview(window);
        }
        catch (Exception ex)
        {
            PanelLog.Error("Panel initialization failed", ex);
            MessageBox.Show(L.T($"MyPanel 初始化失败：{L.T(ex.Message)}"), "MyPanel",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>唯一的安全退出入口。主窗口默认「关闭即收进托盘」，直接 Shutdown 会被拦下来。</summary>
    public static void ExitApp()
    {
        if (Current is null) return;
        // 先把主窗口标记成「真退出」并关掉，再显式 Shutdown：
        // 截图 / 更新流程里可能还有别的窗口开着，只靠 OnLastWindowClose 退不掉
        if (Current.MainWindow is MainWindow window) window.ForceClose();
        Current.Shutdown();
    }

    /// <summary>关机 / 注销时不要再把窗口收进托盘，否则会挡住系统关机。</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        (MainWindow as MainWindow)?.ForceClose();
        base.OnSessionEnding(e);
    }

    /// <summary>抢单实例锁；已有实例运行时通知它显示窗口并返回 false。</summary>
    private static bool ClaimSingleInstance()
    {
        _instanceMutex = new Mutex(true, InstanceMutexName, out var createdNew);
        if (createdNew) return true;

        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var show))
            {
                show.Set();
                show.Dispose();
            }
        }
        catch (Exception ex) { PanelLog.Warn("Failed to activate existing instance: " + L.En(ex.Message)); }

        _instanceMutex.Dispose();
        _instanceMutex = null;
        return false;
    }

    /// <summary>后台线程等待「显示窗口」信号（由重复启动的第二个实例发出）。</summary>
    private static void StartShowListener()
    {
        if (_showEvent is null) return;
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!_showEvent.WaitOne()) continue;
                    Current?.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (Current.MainWindow is MainWindow window) window.ShowWindow();
                    }));
                }
                catch { return; }
            }
        })
        {
            IsBackground = true,
            Name = "MyPanel show-window listener"
        };
        thread.Start();
    }

    /// <summary>开发期视觉回归：设置 MYPANEL_CAPTURE 后渲染各页面截图并退出，不影响正常使用。</summary>
    private void CaptureForReview(Window window)
    {
        var target = Environment.GetEnvironmentVariable("MYPANEL_CAPTURE");
        if (string.IsNullOrWhiteSpace(target)) return;
        var pages = (Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_PAGES") ?? "Overview")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // 视觉回归：给「下载队列」造两个真实任务（URL 由外部脚本提供慢速服务），只用于截图
        var demoUrl = Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_DOWNLOAD_URL");
        if (!string.IsNullOrWhiteSpace(demoUrl) && Engine is not null)
        {
            Engine.Downloads.Enqueue(MyPanel.Core.Models.RuntimeKind.Nginx, "1.26.2", demoUrl);
            Engine.Downloads.Enqueue(MyPanel.Core.Models.RuntimeKind.Python, "3.12.9", demoUrl + "?v=2");
        }

        var index = 0;
        // 每种对话框一个实例，避免截后续页面时重复使用第一个窗口
        var dialogs = new Dictionary<string, Window>();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        timer.Tick += (_, _) =>
        {
            try
            {
                var page = pages[index];
                Window shot = window;
                if (page == "SiteDialog")
                {
                    var draft = new MyPanel.Core.Models.SiteDefinition { Name = "demo" };
                    // 视觉回归：用一段自定义伪静态规则把卡片渲染成「可编辑」状态
                    if (Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_SITE_REWRITE") == "custom")
                    {
                        draft.RewritePreset = "custom";
                        draft.RewriteRules = """
if (!-e $request_filename) { rewrite ^(.*)$ /index.php$1 last; }
rewrite ^/old/(.*)$ /new/$1 permanent;
""";
                    }
                    shot = ShowDialog(dialogs, page, () =>
                        new Views.SiteEditWindow(draft, Engine!, true), window, 120, 60);
                }
                else if (page is "Tunnel" or "TunnelConfig" or "Tunnel429")
                {
                    // 外网访问窗口视觉回归：演示自有域名运行态、429 引导态与配置表单
                    var demo = new MyPanel.Core.Models.SiteDefinition
                    {
                        Id = "capture-tunnel",
                        Name = "德弘数据平台",
                        Domains = "www.jxdh.com",
                        Enabled = true,
                        AccessPort = 20081,
                        TunnelMode = page == "Tunnel429" ? "quick" : "named",
                        TunnelHostname = page == "Tunnel429" ? "" : "demo.example.com",
                        TunnelCredentialId = page == "Tunnel429" ? "" : "capture"
                    };
                    var status = page switch
                    {
                        "Tunnel" => new MyPanel.Core.Engine.TunnelStatus(
                            MyPanel.Core.Engine.TunnelState.Running, "https://demo.example.com", ""),
                        "Tunnel429" => new MyPanel.Core.Engine.TunnelStatus(
                            MyPanel.Core.Engine.TunnelState.Error, "",
                            "Cloudflare 暂时限制了快速隧道申请（429），请稍后再试"),
                        _ => new MyPanel.Core.Engine.TunnelStatus()
                    };
                    SetDemoTunnelStatus(Engine!.Tunnel, demo.Id, status);
                    shot = ShowDialog(dialogs, page, () => new Views.TunnelWindow(Engine!, demo), window, 120, 60);
                    if (page == "TunnelConfig" && shot.DataContext is ViewModels.TunnelViewModel vm)
                    {
                        vm.OpenConfigCommand.Execute(null);
                        vm.TokenInput = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
                            "{\"a\":\"acc1234567890\",\"t\":\"8f3c2a1b-1234-4abc-9def-0123456789ab\",\"s\":\"secret\"}"));
                        vm.HostnameInput = "demo.example.com";
                    }
                }
                else if (page == "About")
                {
                    shot = ShowDialog(dialogs, page, () => new Views.AboutWindow(Engine!), window, 180, 120);
                }
                else if (page is "AppDetail" or "AppDetailConfig")
                {
                    var wanted = Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_APP");
                    var app = Engine!.Runtimes.Installed.FirstOrDefault(r => wanted is null ||
                                  r.Kind.ToString().Equals(wanted, StringComparison.OrdinalIgnoreCase))
                              ?? Engine.Runtimes.Installed.FirstOrDefault();
                    if (app is null &&
                        (Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_UPDATES") == "1" ||
                         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_UPDATE_PROGRESS"))))
                    {
                        // 视觉回归：本机没有已安装应用时，用一条服务类演示实例渲染详情页，
                        // 这样「版本更新」与合并后的启停按钮都能被截到。
                        var demoDir = Path.Combine(Engine.Paths.Root, "runtime", "mysql", "8.4.13");
                        Directory.CreateDirectory(demoDir);
                        if (Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_APP_NO_SERVICE") == "1")
                        {
                            // 没有服务配置的应用：卡片里应该只剩配置文件
                            app = new MyPanel.Core.Models.RuntimeInstance
                            {
                                Kind = MyPanel.Core.Models.RuntimeKind.Php,
                                Version = "8.4.13",
                                InstallPath = demoDir,
                                ExecutablePath = Path.Combine(demoDir, "php-cgi.exe")
                            };
                            File.WriteAllText(Path.Combine(demoDir, "php.ini"), L.T("; 演示用 php.ini\n"));
                        }
                        else
                        {
                            app = new MyPanel.Core.Models.RuntimeInstance
                            {
                                Kind = MyPanel.Core.Models.RuntimeKind.MySql,
                                Version = "8.4.13",
                                InstallPath = demoDir,
                                ExecutablePath = Path.Combine(demoDir, "bin", "mysqld.exe")
                            };
                            File.WriteAllText(Path.Combine(demoDir, "my.ini"), "[mysqld]\nport=3306\n");
                        }
                    }
                    if (app is not null)
                    {
                        shot = ShowDialog(dialogs, page, () => new Views.AppDetailWindow(Engine!, app), window, 110, 50);
                        var raw = Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_APP_SCROLL");
                        if (page == "AppDetailConfig" && string.IsNullOrWhiteSpace(raw)) raw = "620";
                        if (double.TryParse(raw, out var offset) && shot is Views.AppDetailWindow detail)
                            detail.ScrollTo(offset);
                    }
                }
                else if (page is "Donate" or "QqGroup")
                {
                    shot = ShowDialog(dialogs, page, () => new Views.DonateWindow(), window, 180, 100);
                }
                else if (page == "Update")
                {
                    shot = ShowDialog(dialogs, page, () => new Views.UpdateWindow(Engine!), window, 150, 90);
                }
                else if (page == "PhpExtensions")
                {
                    var php = Engine!.Runtimes.Resolve(MyPanel.Core.Models.RuntimeKind.Php);
                    if (php is not null)
                    {
                        shot = ShowDialog(dialogs, page, () => new Views.PhpExtensionsWindow(Engine!, php), window, 120, 80);
                        // 视觉回归：把安装中的进度条 / 行内动画渲染出来（只在截图模式下）
                        if (Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_PHP_PROGRESS") == "1" &&
                            shot.DataContext is Views.PhpExtensionsViewModel extVm)
                        {
                            var row = extVm.Rows.FirstOrDefault(r => r.ShowInstallButton && r.Ext.Pecl is not null)
                                      ?? extVm.Rows.FirstOrDefault(r => r.ShowInstallButton);
                            extVm.Busy = true;
                            extVm.Status = L.T($"正在安装 {row?.Title ?? "扩展"}…");
                            if (row is not null)
                            {
                                row.Installing = true;
                                row.InstallPercent = 46;
                                row.InstallDetail = L.T("下载中 1.8 MB / 3.9 MB · 1.2 MB/s");
                                extVm.Filter = row.Name;   // 把列表聚焦到正在安装的这一行
                            }
                        }
                    }
                }
                else if (window.DataContext is MainViewModel vm && index > 0)
                {
                    vm.NavigateCommand.Execute(page);
                    window.UpdateLayout();
                }

                // 视觉回归：站点设置窗口滚到下半部分，检查「Nginx 伪静态」卡片
                if (page == "SiteDialog" &&
                    double.TryParse(Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_SITE_SCROLL"), out var siteOffset) &&
                    shot is Views.SiteEditWindow siteEdit)
                    siteEdit.ScrollTo(siteOffset);

                // 视觉回归：造几个站点，只让其中一行处于「启动中」，
                // 用来检查逐行启停动画不会串到其它网站（仅截图模式生效）
                if (page == "Sites" &&
                    Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_SITES_DEMO") == "1" &&
                    window.DataContext is MainViewModel host &&
                    Engine is { } captureEngine)
                {
                    // 演示数据按新装默认值来，避免本机旧 panel.json 里的 8080 混进截图
                    captureEngine.Config.HttpPort = 80;
                    captureEngine.Config.Service(MyPanel.Core.Models.ServiceKind.Nginx).Port = 80;
                    if (captureEngine.Config.Sites.Count == 0)
                    {
                        captureEngine.Config.Sites.Add(new MyPanel.Core.Models.SiteDefinition
                        {
                            Id = "demo-static", Name = L.T("MyPanel 官网"),
                            Kind = MyPanel.Core.Models.SiteKind.Static,
                            Domains = "mypanel.test localhost",
                            RootPath = Path.Combine(captureEngine.Paths.WwwDir, "mypanel")
                        });
                        captureEngine.Config.Sites.Add(new MyPanel.Core.Models.SiteDefinition
                        {
                            Id = "demo-php", Name = L.T("商城前台"),
                            Kind = MyPanel.Core.Models.SiteKind.Php,
                            Domains = "shop.test localhost", ListenPort = 10001,
                            RootPath = Path.Combine(captureEngine.Paths.WwwDir, "shop"),
                            RuntimeVersion = "8.4.13"
                        });
                        captureEngine.Config.Sites.Add(new MyPanel.Core.Models.SiteDefinition
                        {
                            Id = "demo-node", Name = L.T("订单服务"),
                            Kind = MyPanel.Core.Models.SiteKind.NodeJs,
                            Domains = "order.test localhost", ListenPort = 10002,
                            RootPath = Path.Combine(captureEngine.Paths.WwwDir, "order")
                        });
                    }
                    host.Sites.Refresh();
                    host.SyncRunState();
                    if (host.Sites.Rows.Count > 1) host.Sites.Rows[1].BeginToggle(true);
                }

                // 总览分组较多时，可按环境变量滚到下半部分再拍（视觉回归专用）
                if (page == "Overview" &&
                    double.TryParse(Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_OVERVIEW_SCROLL"), out var ov) &&
                    FindVisualChild<Views.OverviewView>(window) is { } overview)
                    overview.ScrollTo(ov);

                // 视觉回归：把下载进度画到「检查更新」按钮上，检查动画与百分比排版
                if (double.TryParse(Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_UPDATE_PROGRESS"),
                        out var demoPercent) &&
                    page is "AppDetail" or "AppDetailConfig" &&
                    shot.DataContext is ViewModels.AppDetailViewModel progressVm)
                    progressVm.ApplyDemoUpdateProgress(demoPercent, L.T("下载中"));

                // 视觉回归：给「可更新」状态造几个演示值，否则本机没有更新时截不到徽标
                if (Environment.GetEnvironmentVariable("MYPANEL_CAPTURE_UPDATES") == "1")
                {
                    // 应用详情：注入一个同版本线内的补丁版本，检查「更新到 x」按钮的排版
                    if (page is "AppDetail" or "AppDetailConfig" &&
                        shot.DataContext is ViewModels.AppDetailViewModel detailVm)
                        detailVm.ApplyDemoUpdate(BumpVersion(detailVm.Version));
                    if (page == "Overview" &&
                        FindVisualChild<Views.OverviewView>(window)?.DataContext is ViewModels.OverviewViewModel ovm)
                    {
                        // 空数据时补两张演示卡片，检查「可更新」徽标在卡片里的排版
                        if (ovm.InstalledApps.Count == 0)
                        {
                            MyPanel.Core.Models.RuntimeInstance Make(MyPanel.Core.Models.RuntimeKind kind, string version) => new()
                            {
                                Kind = kind, Version = version,
                                InstallPath = Path.Combine(Engine!.Paths.Root, "runtime", kind.ToString(), version),
                                ExecutablePath = Path.Combine(Engine!.Paths.Root, "runtime", kind.ToString(), version, "x.exe")
                            };
                            var phpApp = new ViewModels.InstalledApp(
                                Make(MyPanel.Core.Models.RuntimeKind.Php, "8.4.27"), true)
                                { UpdateBadge = L.T("可更新"), UpdateTip = L.T("可更新到 8.4.28") };
                            var mysqlApp = new ViewModels.InstalledApp(
                                Make(MyPanel.Core.Models.RuntimeKind.MySql, "8.4.13"), false,
                                MyPanel.Core.Models.RunState.Stopped);
                            ovm.InstalledApps.Add(phpApp);
                            ovm.InstalledApps.Add(mysqlApp);
                            var language = new ViewModels.AppGroup(MyPanel.Core.Models.RuntimeCategory.Language, [phpApp]);
                            var database = new ViewModels.AppGroup(MyPanel.Core.Models.RuntimeCategory.Database, [mysqlApp]);
                            language.NotifyCount();
                            database.NotifyCount();
                            ovm.AppGroups.Add(language);
                            ovm.AppGroups.Add(database);
                            // 让统计数字与演示卡片一致，截图才对得上
                            ovm.InstalledRuntimes = ovm.InstalledApps.Count;
                            ovm.OnPropertyChanged(nameof(ViewModels.OverviewViewModel.AppsCount));
                        }
                        foreach (var app in ovm.InstalledApps.Take(2))
                        {
                            app.UpdateBadge = L.T("可更新");
                            app.UpdateTip = L.T("可更新到 ") + BumpVersion(app.Version);
                        }
                    }
                }

                // 注入演示状态 / 切换页面后，绑定与布局要刷新一次再渲染，否则截到的是上一帧
                shot.UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(shot);
                var width = Math.Max(1, (int)(shot.ActualWidth * dpi.DpiScaleX));
                var height = Math.Max(1, (int)(shot.ActualHeight * dpi.DpiScaleY));
                var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                    PixelFormats.Pbgra32);
                bitmap.Render(shot);

                // RenderTargetBitmap 拿不到 DWM 的窗口圆角，这里按同样的半径把四角抠成透明，
                // 让截图与真实窗口观感一致
                var rounded = new DrawingVisual();
                using (var dc = rounded.RenderOpen())
                {
                    dc.PushClip(WindowCorners.RoundedClip(new Rect(0, 0, width, height),
                        WindowCorners.Radius * dpi.DpiScaleX));
                    dc.DrawImage(bitmap, new Rect(0, 0, width, height));
                    dc.Pop();
                }
                var composed = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                    PixelFormats.Pbgra32);
                composed.Render(rounded);

                var name = Path.GetFileNameWithoutExtension(target);
                var dir = Path.GetDirectoryName(target);
                var file = index == 0
                    ? target
                    : Path.Combine(dir ?? ".", $"{name}-{page}.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(composed));
                using (var stream = File.Create(file)) encoder.Save(stream);
            }
            catch (Exception ex)
            {
                PanelLog.Warn("Visual snapshot failed: " + L.En(ex.Message));
            }

            index++;
            if (index >= pages.Length)
            {
                timer.Stop();
                ExitApp();
            }
        };
        timer.Start();
    }

    /// <summary>截图演示用：直接注入一个隧道状态快照，不经过真实 cloudflared 进程。</summary>
    private static void SetDemoTunnelStatus(MyPanel.Core.Engine.TunnelService tunnel, string siteId,
        MyPanel.Core.Engine.TunnelStatus status)
    {
        var field = typeof(MyPanel.Core.Engine.TunnelService).GetField("_status",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (field?.GetValue(tunnel) is Dictionary<string, MyPanel.Core.Engine.TunnelStatus> map)
            map[siteId] = status;
    }

    /// <summary>截图演示用：把版本最后一段 +1，构造一个同版本线内的「可更新」版本。</summary>
    private static string BumpVersion(string version)
    {
        var numbers = MyPanel.Core.Engine.RuntimeVersionRules.Parse(version).ToList();
        if (numbers.Count == 0) return version;
        numbers[^1] += 1;
        return string.Join('.', numbers);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } found) return found;
        }
        return null;
    }

    private static Window ShowDialog(Dictionary<string, Window> dialogs, string key, Func<Window> factory,
        Window owner, double dx, double dy)
    {
        if (!dialogs.TryGetValue(key, out var dialog))
        {
            dialog = factory();
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = owner.Left + dx;
            dialog.Top = owner.Top + dy;
            dialogs[key] = dialog;
            dialog.Show();
        }
        dialog.UpdateLayout();
        return dialog;
    }

    private void Application_Exit(object sender, ExitEventArgs e)
    {
        _showEvent?.Dispose();
        _agentBridge?.Dispose();
        _agentBridge = null;
        try { _instanceMutex?.ReleaseMutex(); } catch { /* 非持有者或已释放，忽略 */ }
        _instanceMutex?.Dispose();

        if (Engine is null) return;
        try
        {
            // 退出面板时结束其托管的所有子进程，避免留下孤儿 node/python/go/php-cgi
            Task.Run(() => Engine.StopAllAsync()).Wait(TimeSpan.FromSeconds(8));
        }
        catch (Exception ex) { PanelLog.Warn("Error stopping processes on exit: " + L.En(ex.Message)); }
    }

    private void Application_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        PanelLog.Error("Unhandled UI exception", e.Exception);
        MessageBox.Show(L.T($"发生未处理异常：{e.Exception.Message}\n\n详见日志目录。"), "MyPanel",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
