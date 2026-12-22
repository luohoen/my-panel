using System.ComponentModel;
using System.Runtime.CompilerServices;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Engine;

public enum DownloadState
{
    Queued,
    Downloading,
    Paused,
    Verifying,
    Extracting,
    Completed,
    Failed,
    Canceled
}

/// <summary>一个运行时的下载 / 安装任务（每个「运行时 + 版本」一条）。</summary>
public sealed class RuntimeDownloadTask : INotifyPropertyChanged
{
    private DownloadState _state = DownloadState.Queued;
    private double _percent;
    private string _message = "等待开始";
    private long _received;
    private long _total = -1;
    private double _speed;

    internal RuntimeDownloadTask(RuntimeKind kind, string version, string? customUrl)
    {
        Kind = kind;
        Version = version;
        CustomUrl = customUrl;
        Name = RuntimeCatalog.Get(kind).Name;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public RuntimeKind Kind { get; }
    public string Version { get; }
    public string Name { get; }
    public string? CustomUrl { get; }
    public string Id => $"{Kind}:{Version}";
    public string DisplayName => $"{Name} {Version}";

    /// <summary>解析出来的下载文件路径（下载开始时才知道）。</summary>
    public string? ArchivePath { get; internal set; }

    /// <summary>安装完成后的运行时实例，供界面做「启动」等后续操作。</summary>
    public RuntimeInstance? Instance { get; internal set; }

    internal CancellationTokenSource? Cts;
    internal bool PauseRequested;
    internal bool CancelRequested;

    public DownloadState State
    {
        get => _state;
        internal set
        {
            if (_state == value) return;
            _state = value;
            Raise(nameof(State));
            Raise(nameof(StateText));
            Raise(nameof(PercentText));
            Raise(nameof(CanPause));
            Raise(nameof(CanResume));
            Raise(nameof(CanCancel));
            Raise(nameof(IsFinished));
            Raise(nameof(IsRunning));
            Raise(nameof(IsIndeterminate));
        }
    }

    public double Percent
    {
        get => _percent;
        internal set
        {
            if (Math.Abs(_percent - value) < 0.01) return;
            _percent = value;
            Raise();
            Raise(nameof(PercentText));
        }
    }

    /// <summary>下载阶段的百分比文字（安装阶段由状态文字表达，这里留空）。</summary>
    public string PercentText => State == DownloadState.Downloading && Percent >= 0
        ? $"{Percent:F0}%"
        : "";

    public string Message
    {
        get => L.T(_message);
        internal set { if (_message == value) return; _message = value; Raise(); }
    }

    public long Received
    {
        get => _received;
        internal set { if (_received == value) return; _received = value; Raise(nameof(StateText)); }
    }

    public long Total
    {
        get => _total;
        internal set { if (_total == value) return; _total = value; Raise(nameof(StateText)); }
    }

    public double Speed
    {
        get => _speed;
        internal set { if (Math.Abs(_speed - value) < 1) return; _speed = value; Raise(nameof(StateText)); }
    }

    public string Glyph => Kind switch
    {
        RuntimeKind.Php => "PHP",
        RuntimeKind.Python => "Py",
        RuntimeKind.NodeJs => "JS",
        RuntimeKind.Go => "Go",
        RuntimeKind.Java => "Jv",
        RuntimeKind.Nginx => "Nx",
        RuntimeKind.Redis => "Rd",
        RuntimeKind.MySql => "My",
        RuntimeKind.PostgreSql => "Pg",
        RuntimeKind.Dbx => "DB",
        RuntimeKind.Rust => "Rs",
        RuntimeKind.VsCode => "VS",
        RuntimeKind.Composer => "Co",
        RuntimeKind.Maven => "Mv",
        RuntimeKind.Git => "Gt",
        RuntimeKind.Apache => "Ap",
        RuntimeKind.Caddy => "Cd",
        RuntimeKind.Tomcat => "Tc",
        RuntimeKind.DotNet => ".N",
        RuntimeKind.Ruby => "Rb",
        RuntimeKind.MongoDB => "Mo",
        RuntimeKind.MariaDB => "Ma",
        RuntimeKind.SqlServer => "MS",
        RuntimeKind.Oracle => "Or",
        RuntimeKind.Cloudflared => "CF",
        _ => "·"
    };

    public string StateText => State switch
    {
        DownloadState.Queued => L.T("排队中"),
        DownloadState.Downloading => Total > 0
            ? L.T($"下载中 {Mb(Received)} / {Mb(Total)}" + (Speed > 0 ? $" · {Speed / 1048576:F1} MB/s" : ""))
            : L.T($"下载中 {Mb(Received)}"),
        DownloadState.Paused => L.T("已暂停"),
        DownloadState.Verifying => L.T("校验中"),
        DownloadState.Extracting => L.T("解压安装中"),
        DownloadState.Completed => L.T("已完成"),
        DownloadState.Failed => L.T("下载失败"),
        DownloadState.Canceled => L.T("已取消"),
        _ => ""
    };

    public bool IsIndeterminate => Percent < 0 && State == DownloadState.Downloading;
    public bool IsFinished => State is DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled;
    public bool IsRunning => State is DownloadState.Queued or DownloadState.Downloading
        or DownloadState.Verifying or DownloadState.Extracting;
    public bool CanPause => State is DownloadState.Queued or DownloadState.Downloading;
    public bool CanResume => State == DownloadState.Paused;
    public bool CanCancel => !IsFinished;

    private static string Mb(long bytes) => $"{bytes / 1048576.0:F1} MB";

    /// <summary>界面语言切换后刷新依赖当前语言的展示属性。</summary>
    public void NotifyLanguageChanged()
    {
        Raise(nameof(Message));
        Raise(nameof(StateText));
        Raise(nameof(PercentText));
    }

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 运行环境下载中心：多个运行时 / 多个版本可以同时排队下载（默认最多 3 个并发），
/// 每个任务都能随时暂停（保留 .part，重新开始时续传）或取消（删除临时文件）。
/// </summary>
public sealed class DownloadCenter
{
    private const int MaxConcurrent = 3;

    private readonly PanelEngine _engine;
    private readonly PanelPaths _paths;
    private readonly SemaphoreSlim _slots = new(MaxConcurrent, MaxConcurrent);
    private readonly List<RuntimeDownloadTask> _tasks = [];
    private readonly object _lock = new();

    public DownloadCenter(PanelEngine engine, PanelPaths paths)
    {
        _engine = engine;
        _paths = paths;
    }

    /// <summary>任务列表或任务状态发生变化（界面用来刷新「有任务 / 无任务」）。</summary>
    public event Action? Changed;

    public IReadOnlyList<RuntimeDownloadTask> Tasks
    {
        get { lock (_lock) return _tasks.ToArray(); }
    }

    public bool HasRunningTasks
    {
        get { lock (_lock) return _tasks.Any(t => t.IsRunning || t.State == DownloadState.Paused); }
    }

    /// <summary>把某个运行时的某个版本加入下载队列；重复加入会返回已有任务。</summary>
    public RuntimeDownloadTask Enqueue(RuntimeKind kind, string version, string? customUrl)
    {
        version = version.Trim();
        RuntimeDownloadTask task;
        lock (_lock)
        {
            var existing = _tasks.FirstOrDefault(t =>
                t.Kind == kind && t.Version.Equals(version, StringComparison.OrdinalIgnoreCase) && !t.IsFinished);
            if (existing is not null) return existing;

            // 已完成的同名任务先移除，避免队列里出现两条一样的
            _tasks.RemoveAll(t => t.Kind == kind && t.Version.Equals(version, StringComparison.OrdinalIgnoreCase)
                                  && t.IsFinished);

            task = new RuntimeDownloadTask(kind, version, customUrl);
            _tasks.Add(task);
        }
        Changed?.Invoke();
        _ = RunAsync(task);
        return task;
    }

    public void Pause(RuntimeDownloadTask task)
    {
        if (!task.CanPause) return;
        task.PauseRequested = true;
        task.Cts?.Cancel();
        if (task.State == DownloadState.Queued) task.State = DownloadState.Paused;
        else task.Message = "正在暂停…";
        Changed?.Invoke();
    }

    public void Resume(RuntimeDownloadTask task)
    {
        if (!task.CanResume) return;
        task.PauseRequested = false;
        task.CancelRequested = false;
        task.State = DownloadState.Queued;
        task.Message = "等待继续…";
        Changed?.Invoke();
        _ = RunAsync(task);
    }

    public void Cancel(RuntimeDownloadTask task)
    {
        if (task.IsFinished) return;
        task.CancelRequested = true;
        task.Cts?.Cancel();
        if (task.State is DownloadState.Queued or DownloadState.Paused) task.State = DownloadState.Canceled;
        DeletePartial(task);
        Changed?.Invoke();
    }

    /// <summary>把已完成 / 失败 / 已取消的任务从列表里清掉。</summary>
    public void Remove(RuntimeDownloadTask task)
    {
        if (!task.IsFinished) return;
        DeletePartial(task);
        lock (_lock) _tasks.Remove(task);
        Changed?.Invoke();
    }

    public void ClearFinished()
    {
        lock (_lock) _tasks.RemoveAll(t => t.IsFinished);
        Changed?.Invoke();
    }

    private async Task RunAsync(RuntimeDownloadTask task)
    {
        await _slots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (task.CancelRequested)
            {
                task.State = DownloadState.Canceled;
                return;
            }
            if (task.PauseRequested)
            {
                task.State = DownloadState.Paused;
                task.Message = "已暂停";
                return;
            }

            task.State = DownloadState.Downloading;
            task.Percent = 0;
            task.Message = "正在解析下载地址…";
            using var cts = new CancellationTokenSource();
            task.Cts = cts;

            try
            {
                var source = await RuntimeCatalog.ResolveAsync(task.Kind, task.Version, task.CustomUrl, cts.Token)
                    .ConfigureAwait(false);
                // 文件名带上运行时与版本：不同版本可能来自同名压缩包（比如都是 nginx.zip），
                // 直接共用同一个 .part 会互相覆盖
                var archive = Path.Combine(_paths.DownloadsDir,
                    PanelPaths.Sanitize($"{task.Kind}-{task.Version}-{source.FileName}"));
                task.ArchivePath = archive;
                task.Message = $"下载中：{source.Url}";

                var progress = new Progress<InstallProgress>(p => ApplyProgress(task, p));
                await RuntimeManager.DownloadFileAsync(source.Url, archive, progress, cts.Token).ConfigureAwait(false);

                task.State = DownloadState.Verifying;
                task.Percent = 92;
                var instance = await _engine.Runtimes.InstallFromArchiveAsync(
                    task.Kind, task.Version, archive, source.Archive, source.Sha256, progress, cts.Token)
                    .ConfigureAwait(false);

                task.Instance = instance;
                task.Percent = 100;
                task.Message = _engine.Runtimes.IsPathVersion(instance)
                    ? "安装完成 · 已设为默认版本并写入用户 + 系统 PATH"
                    : "安装完成";
                task.State = DownloadState.Completed;

                // 桌面工具装完即可用：安装成功直接拉起
                if (RuntimeCatalog.Get(task.Kind).DesktopApp)
                {
                    var (ok, message) = ToolLauncher.Launch(instance, _paths);
                    task.Message = message;
                    if (!ok) PanelLog.Warn($"Failed to start {instance.DisplayName}: {L.En(message)}");
                }
            }
            catch (OperationCanceledException) when (task.CancelRequested)
            {
                task.State = DownloadState.Canceled;
                task.Message = "已取消";
                DeletePartial(task);
            }
            catch (OperationCanceledException) when (task.PauseRequested)
            {
                task.State = DownloadState.Paused;
                task.Message = "已暂停";
            }
            catch (Exception ex)
            {
                task.State = DownloadState.Failed;
                task.Message = ex.Message;
                PanelLog.Warn($"Failed to download {task.DisplayName}: {ex.Message}");
            }
            finally
            {
                task.Cts = null;
            }
        }
        finally
        {
            _slots.Release();
            Changed?.Invoke();
        }
    }

    private static void ApplyProgress(RuntimeDownloadTask task, InstallProgress p)
    {
        if (p.Percent >= 0) task.Percent = p.Percent;
        if (p.Received > 0) task.Received = p.Received;
        if (p.Total > 0) task.Total = p.Total;
        task.Speed = p.BytesPerSecond;
        if (p.Message.Length > 0) task.Message = p.Message;

        // 下载阶段的百分比最高 90，之后由安装步骤接手
        if (task.State == DownloadState.Downloading && p.Percent >= 92) task.State = DownloadState.Verifying;
        if (task.State == DownloadState.Verifying && p.Percent >= 94) task.State = DownloadState.Extracting;
    }

    private static void DeletePartial(RuntimeDownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(task.ArchivePath)) return;
        foreach (var file in new[] { task.ArchivePath + ".part", task.ArchivePath })
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch (Exception ex) { PanelLog.Warn($"Failed to delete temporary download file: {ex.Message}"); }
        }
    }
}
