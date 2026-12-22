using System.Diagnostics;
using System.Windows;
using MyPanel.Core.Engine;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

public sealed class ServiceCard : ObservableObject
{
    private readonly PanelEngine _engine;
    private RunState _state = RunState.Stopped;
    private int _port;
    private string _password = "";
    private string _userName = "";
    private bool _autoStart;

    public ServiceCard(PanelEngine engine, ServiceDefinition def, Action<string> error)
    {
        _engine = engine;
        Definition = def;
        _port = def.Port;
        _password = def.Password;
        _userName = def.UserName;
        _autoStart = def.AutoStart;

        StartCommand = new AsyncCommand(async () =>
        {
            await engine.StartServiceAsync(Kind);
            if (engine.LastError is { } msg) error(msg);
            await engine.RefreshAsync();
        }, ex => error(L.T(ex.Message)));
        StopCommand = new AsyncCommand(async () =>
        {
            await engine.StopServiceAsync(Kind);
            await engine.RefreshAsync();
        }, ex => error(L.T(ex.Message)));
        SaveCommand = new RelayCommand(Save);
        OpenDataCommand = new RelayCommand(() =>
        {
            var dir = engine.Paths.ServiceDataDir(Kind);
            Directory.CreateDirectory(dir);
            try { Process.Start("explorer.exe", dir); } catch (Exception ex) { error(L.T(ex.Message)); }
        });
        OpenLogCommand = new RelayCommand(() =>
        {
            var file = engine.LogPath(PanelEngine.SvcKey(Kind));
            try { Process.Start("notepad.exe", file); } catch (Exception ex) { error(L.T(ex.Message)); }
        });
    }

    public ServiceDefinition Definition { get; }
    public ServiceKind Kind => Definition.Kind;
    public string Name => L.T(KindText.Service(Kind));
    public string Glyph => Kind switch
    {
        ServiceKind.Nginx => "Nx",
        ServiceKind.Redis => "Rd",
        ServiceKind.MySql => "My",
        ServiceKind.MariaDB => "Ma",
        ServiceKind.PostgreSql => "Pg",
        ServiceKind.MongoDB => "Mo",
        ServiceKind.SqlServer => "MS",
        ServiceKind.Oracle => "Or",
        _ => "·"
    };
    public string Description => Kind switch
    {
        ServiceKind.Nginx => L.T("统一入口：静态资源、反向代理、PHP FastCGI"),
        ServiceKind.Redis => L.T("内存缓存 / 消息队列，数据落盘到 AOF"),
        ServiceKind.MySql => L.T("关系型数据库，首次启动自动初始化数据目录"),
        ServiceKind.MariaDB => L.T("MySQL 分支数据库，官方 Windows zip，首次启动自动初始化数据目录"),
        ServiceKind.PostgreSql => L.T("关系型数据库，使用 initdb / pg_ctl 管理"),
        ServiceKind.MongoDB => L.T("文档型数据库，官方 Windows zip，首次启动自动初始化数据目录"),
        ServiceKind.SqlServer => L.T("Microsoft SQL Server Express，以系统服务方式运行"),
        ServiceKind.Oracle => L.T("Oracle AI Database Free，以系统服务方式运行"),
        _ => ""
    };
    public string Note => Kind switch
    {
        ServiceKind.Nginx => L.T("修改端口后会自动重建并重载全部站点配置。"),
        ServiceKind.Redis => L.T("这里的密码就是 Redis 访问密码（requirepass），每次启动自动写入；旧版 Redis 仅支持密码，不区分用户名。"),
        ServiceKind.MySql => L.T("这里的用户名 / 密码就是数据库账号密码，每次启动自动同步；允许 127.0.0.1 与局域网连接（不会出现 1130）。"),
        ServiceKind.MariaDB => L.T("这里的用户名 / 密码就是 MariaDB 账号密码，每次启动自动同步，并允许 127.0.0.1 连接。"),
        ServiceKind.PostgreSql => L.T("这里的用户名 / 密码就是 PostgreSQL 账号密码，每次启动自动同步并强制密码登录；initdb / pg_ctl 不允许管理员权限，请以普通用户运行 MyPanel。"),
        ServiceKind.MongoDB => L.T("这里的用户名 / 密码就是 MongoDB 管理员账号密码，每次启动自动同步并开启身份认证。"),
        ServiceKind.SqlServer => L.T("这里的用户名 / 密码就是 SQL Server 登录账号（默认 sa），安装和每次启动时自动同步；启停系统服务会请求管理员权限。"),
        ServiceKind.Oracle => L.T("这里的密码写入 Oracle 的 SYSTEM / SYS 账号，安装和每次启动时自动同步；启停系统服务会请求管理员权限。"),
        _ => ""
    };
    public bool IsNginx => Kind == ServiceKind.Nginx;
    /// <summary>除 Nginx 外全部是数据库服务，都允许配置用户名与密码。</summary>
    public bool HasPassword => !IsNginx;
    public bool HasUserName => !IsNginx;

    public int Port { get => _port; set => Set(ref _port, value); }
    public string Password { get => _password; set => Set(ref _password, value); }
    public string UserName { get => _userName; set => Set(ref _userName, value); }
    public bool AutoStart { get => _autoStart; set => Set(ref _autoStart, value); }
    public RunState State { get => _state; set => Set(ref _state, value); }
    public bool IsRunning => State == RunState.Running;
    public string StateText => L.T(KindText.State(State));
    public string DataPath => _engine.Paths.ServiceDataDir(Kind);

    public string ConnectionText => Kind switch
    {
        ServiceKind.Nginx => $"http://localhost:{Port}/",
        ServiceKind.Redis => $"redis://127.0.0.1:{Port}",
        ServiceKind.MySql => $"mysql -h 127.0.0.1 -P {Port} -u {UserName}",
        ServiceKind.MariaDB => $"mariadb -h 127.0.0.1 -P {Port} -u {UserName}",
        ServiceKind.PostgreSql => $"postgresql://{UserName}@127.0.0.1:{Port}/postgres",
        ServiceKind.MongoDB => $"mongodb://{UserName}@127.0.0.1:{Port}/admin",
        ServiceKind.SqlServer => $"sqlcmd -S 127.0.0.1,{Port} -U {UserName}",
        ServiceKind.Oracle => $"sqlplus {UserName}/***@127.0.0.1:{Port}/FREE",
        _ => ""
    };

    public AsyncCommand StartCommand { get; }
    public AsyncCommand StopCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand OpenDataCommand { get; }
    public RelayCommand OpenLogCommand { get; }

    public void Refresh(PanelEngine engine)
    {
        State = engine.ServiceState(Kind);
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(StateText));
    }

    private void Save()
    {
        if (Port is < 1 or > 65535)
        {
            MessageBox.Show(L.T("端口需要在 1 ~ 65535 之间。"), "MyPanel", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Definition.Port = Port;
        Definition.Password = Password;
        Definition.UserName = UserName;
        Definition.AutoStart = AutoStart;
        if (Kind == ServiceKind.Nginx)
        {
            _engine.Config.HttpPort = Port;
            _engine.Save();
            _engine.RegenerateNginx(true);
        }
        else _engine.Save();
        OnPropertyChanged(nameof(ConnectionText));
        MessageBox.Show(L.T($"{Name} 配置已保存。\n重启该服务后端口/密码生效。"), "MyPanel",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }
}

// 「服务」独立页面已移除；ServiceCard 保留给「已安装的应用 → 详情」窗口使用，
// Nginx / Redis / MySQL / PostgreSQL 的端口、账号、密码与启停都在那里配置。
