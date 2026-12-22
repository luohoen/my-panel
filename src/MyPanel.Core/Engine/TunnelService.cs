using System.IO;
using System.Text.RegularExpressions;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>单个站点的外网访问状态。</summary>
public enum TunnelState
{
    Stopped,
    Starting,
    Running,
    Reconnecting,
    Error
}

/// <summary>单个站点的隧道状态快照（界面轮询读取，不直接共享可变对象）。</summary>
public sealed record TunnelStatus(
    TunnelState State = TunnelState.Stopped,
    string Url = "",
    string Message = "",
    double Progress = -1);

/// <summary>
/// 内网穿透：基于 Cloudflare Tunnel 官方客户端（cloudflared 快速隧道）。
///
/// 每个开启外网访问的站点对应一个 cloudflared 子进程：
///   cloudflared tunnel --url http://127.0.0.1:&lt;站点独立访问端口&gt; --no-autoupdate --protocol http2
/// 从进程输出中解析 https://xxx.trycloudflare.com 地址返回给界面；
/// 进程意外退出时按指数退避自动重连；不需要账号、域名、公网服务器或路由器设置。
/// </summary>
public sealed partial class TunnelService : IDisposable
{
    public const string KeyPrefix = "tunnel-";

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30)
    ];

    private sealed class SiteSession
    {
        public required string SiteId { get; init; }
        public ManagedProcess? Process { get; set; }
        public string Url { get; set; } = "";
        public string LastError { get; set; } = "";
        public bool Stopping { get; set; }
        public bool Starting { get; set; }
        public int Attempt { get; set; }
        public CancellationTokenSource? RetryCts { get; set; }
        public Task? RetryTask { get; set; }
    }

    private readonly PanelEngine _engine;
    private readonly object _gate = new();
    private readonly Dictionary<string, SiteSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TunnelStatus> _status = new(StringComparer.OrdinalIgnoreCase);
    // 每个站点正在进行的「开启外网访问」取消源：下载客户端 / 等公网地址时点取消或关闭可立即中止
    private readonly Dictionary<string, CancellationTokenSource> _enabling = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private bool _disposed;

    public event Action? Changed;

    public TunnelService(PanelEngine engine) => _engine = engine;

    public static string LogKey(SiteDefinition site) => KeyPrefix + site.Id;

    public TunnelStatus GetStatus(string siteId)
    {
        lock (_gate) return _status.TryGetValue(siteId, out var s) ? s : new TunnelStatus();
    }

    public TunnelStatus GetStatus(SiteDefinition site) => GetStatus(site.Id);

    /// <summary>是否有本站在运行 / 重连中的隧道会话。</summary>
    public bool HasSession(string siteId)
    {
        lock (_gate) return _sessions.ContainsKey(siteId);
    }

    /// <summary>从 cloudflared 任意一行输出中提取快速隧道公网地址；没有则返回 null。</summary>
    public static string? ParseQuickTunnelUrl(string? line)
    {
        if (string.IsNullOrEmpty(line) || !line.Contains("trycloudflare.com", StringComparison.OrdinalIgnoreCase))
            return null;
        var match = QuickTunnelRegex().Match(line);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    /// <summary>取消某站点正在进行的「开启外网访问」（含下载客户端、等待公网地址）。</summary>
    public void CancelEnable(string siteId)
    {
        if (string.IsNullOrEmpty(siteId)) return;
        CancellationTokenSource? cts;
        lock (_gate) _enabling.TryGetValue(siteId, out cts);
        try { cts?.Cancel(); } catch { /* 已释放 */ }
    }

    public void CancelEnable(SiteDefinition site) => CancelEnable(site?.Id ?? "");

    /// <summary>
    /// 开启某站点的外网访问：记住开关、分配独立访问端口、确保站点已启动、
    /// 按需下载 cloudflared 并等待公网地址就绪；任何一步失败都会回滚开关并返回 false。
    /// 下载与等待过程中可通过 <see cref="CancelEnable(string)"/> 或取消令牌随时中止。
    /// </summary>
    public async Task<bool> EnableAsync(SiteDefinition site, CancellationToken ct = default)
    {
        if (site is null) return false;
        if (!site.Enabled)
        {
            SetStatus(site.Id, TunnelState.Error, message: "站点已禁用，无法开启外网访问");
            return false;
        }

        var enableCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            // 同一站点重复开启时，先取消旧的一次
            if (_enabling.TryGetValue(site.Id, out var prev)) { try { prev.Cancel(); } catch { } }
            _enabling[site.Id] = enableCts;
        }
        var token = enableCts.Token;
        var flagSet = false;
        try
        {
            await _opLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (HasRunningSession(site.Id)) return true;

                site.TunnelEnabled = true;
                flagSet = true;
                // 开启外网访问需要站点专属监听端口：vhost 会在该端口上 listen ... default_server，
                // 这样隧道请求不依赖 Host 头，也不会串到其它站点。
                _engine.NormalizeSiteAccessPorts();
                _engine.Save();
                _engine.RegenerateNginx();
                if (site.AccessPort <= 0)
                {
                    RollbackFlag(site);
                    flagSet = false;
                    SetStatus(site.Id, TunnelState.Error, message: "站点未分配独立访问端口");
                    return false;
                }
                return await EnsureRunningCoreAsync(site, token, rollbackOnFailure: true, startSiteIfNeeded: true)
                    .ConfigureAwait(false);
            }
            finally
            {
                _opLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // 用户点了「取消下载」/「关闭外网访问」：回滚开关、回收端口，保持未开启状态
            if (flagSet && site.TunnelEnabled)
            {
                RollbackFlag(site);
                SetStatus(site.Id, TunnelState.Stopped);
            }
            throw;
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to enable tunnel for site {site.Name}: {ex.Message}");
            if (flagSet && site.TunnelEnabled) RollbackFlag(site);
            SetStatus(site.Id, TunnelState.Error, message: ex.Message);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (_enabling.TryGetValue(site.Id, out var current) && ReferenceEquals(current, enableCts))
                    _enabling.Remove(site.Id);
            }
            try { enableCts.Dispose(); } catch { /* 已释放 */ }
        }
    }

    /// <summary>
    /// 站点重新启动后恢复已开启的外网访问（不改变开关、不重复下载）。
    /// 只对「当前确实在运行」的站点生效：恢复任务都是在站点启动之后发起的，
    /// 若这时站点已被用户停止 / 一键停止，就绝不能再把站点重新拉起来。
    /// </summary>
    public async Task<bool> EnsureRunningAsync(SiteDefinition site, CancellationToken ct = default)
    {
        if (site is null || !site.Enabled || !site.TunnelEnabled) return false;
        if (_engine.SiteState(site) != RunState.Running) return false;
        if (HasRunningSession(site.Id)) return true;
        var ensureCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            if (_enabling.TryGetValue(site.Id, out var prev)) { try { prev.Cancel(); } catch { } }
            _enabling[site.Id] = ensureCts;
        }
        var token = ensureCts.Token;
        try
        {
            await _opLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!site.Enabled || !site.TunnelEnabled) return false;
                if (_engine.SiteState(site) != RunState.Running) return false;
                if (HasRunningSession(site.Id)) return true;
                return await EnsureRunningCoreAsync(site, token, rollbackOnFailure: false, startSiteIfNeeded: false)
                    .ConfigureAwait(false);
            }
            finally
            {
                _opLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            if (GetStatus(site.Id).State == TunnelState.Starting) SetStatus(site.Id, TunnelState.Stopped);
            throw;
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to resume tunnel for site {site.Name}: {ex.Message}");
            SetStatus(site.Id, TunnelState.Error, message: ex.Message);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (_enabling.TryGetValue(site.Id, out var current) && ReferenceEquals(current, ensureCts))
                    _enabling.Remove(site.Id);
            }
            try { ensureCts.Dispose(); } catch { /* 已释放 */ }
        }
    }

    /// <summary>后台恢复（不阻塞调用方，一键启动 / 运行时更新后使用）。</summary>
    public void ResumeInBackground(SiteDefinition site)
    {
        if (site is null || !site.Enabled || !site.TunnelEnabled) return;
        _ = Task.Run(async () =>
        {
            try { await EnsureRunningAsync(site).ConfigureAwait(false); }
            catch (Exception ex) { PanelLog.Warn($"Tunnel resume failed for {site.Name}: {ex.Message}"); }
        });
    }

    /// <summary>站点配置变化（端口 / 域名 / 类型 / 启停状态）后重启隧道，使新端口立即生效。</summary>
    public async Task ReloadAsync(SiteDefinition site, CancellationToken ct = default)
    {
        if (site is null) return;
        await StopSiteAsync(site, ct).ConfigureAwait(false);
        if (site.Enabled && site.TunnelEnabled)
            await EnsureRunningAsync(site, ct).ConfigureAwait(false);
    }

    /// <summary>关闭外网访问：停止隧道、取消重连并清除开关与独立访问端口。</summary>
    public async Task DisableAsync(SiteDefinition site, CancellationToken ct = default)
    {
        if (site is null) return;
        // 如果这个站点此刻正在开启（下载客户端 / 等公网地址），先取消它再拿锁：
        // 否则关闭会一直卡在等下载结束，界面看起来就像卡死
        CancelEnable(site.Id);
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wasEnabled = site.TunnelEnabled;
            site.TunnelEnabled = false;
            // 先断开隧道，再回收独立访问端口并重建 vhost
            await StopSessionAsync(site.Id, ct).ConfigureAwait(false);
            if (wasEnabled)
            {
                _engine.NormalizeSiteAccessPorts();
                _engine.Save();
                _engine.RegenerateNginx();
            }
            SetStatus(site.Id, TunnelState.Stopped);
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>站点停止或删除时停掉它的隧道，但保留 TunnelEnabled 开关（再次启动站点会自动恢复）。</summary>
    public async Task StopSiteAsync(SiteDefinition site, CancellationToken ct = default)
    {
        if (site is null) return;
        try
        {
            CancelEnable(site.Id);
            await _opLock.WaitAsync(ct).ConfigureAwait(false);
            try { await StopSessionAsync(site.Id, ct).ConfigureAwait(false); }
            finally { _opLock.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>删除站点：停掉隧道并清掉状态缓存。</summary>
    public async Task RemoveSiteAsync(SiteDefinition site)
    {
        if (site is null) return;
        try
        {
            CancelEnable(site.Id);
            await _opLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopSessionAsync(site.Id, CancellationToken.None).ConfigureAwait(false);
                lock (_gate)
                {
                    _sessions.Remove(site.Id);
                    _status.Remove(site.Id);
                }
            }
            finally { _opLock.Release(); }
        }
        catch (Exception ex) { PanelLog.Warn($"Failed to remove tunnel state for {site.Name}: {ex.Message}"); }
        Changed?.Invoke();
    }

    /// <summary>停止全部隧道（退出、一键停止、更新安装前调用）。</summary>
    public async Task StopAllAsync(CancellationToken ct = default)
    {
        List<string> ids;
        List<string> enabling;
        lock (_gate)
        {
            ids = _sessions.Keys.ToList();
            enabling = _enabling.Keys.ToList();
        }
        if (ids.Count == 0 && enabling.Count == 0) return;
        // 先把仍在下载 / 开启中的隧道取消掉，避免退出或更新安装被下载拖住
        foreach (var id in enabling) CancelEnable(id);
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var id in ids) await StopSessionAsync(id, ct).ConfigureAwait(false);
        }
        finally { _opLock.Release(); }
    }

    private bool HasRunningSession(string siteId)
    {
        lock (_gate)
        {
            // 运行中或等待重连的会话都算已开启，避免重复拉起第二个 cloudflared
            return _sessions.TryGetValue(siteId, out var session) && !session.Stopping;
        }
    }

    private void RollbackFlag(SiteDefinition site)
    {
        site.TunnelEnabled = false;
        _engine.NormalizeSiteAccessPorts();
        _engine.Save();
        _engine.RegenerateNginx();
    }

    /// <summary>调用方必须持有 _opLock。</summary>
    private async Task<bool> EnsureRunningCoreAsync(SiteDefinition site, CancellationToken ct, bool rollbackOnFailure,
        bool startSiteIfNeeded)
    {
        if (site.AccessPort <= 0)
        {
            _engine.NormalizeSiteAccessPorts();
            _engine.Save();
            _engine.RegenerateNginx();
        }
        if (site.AccessPort <= 0)
        {
            if (rollbackOnFailure) RollbackFlag(site);
            SetStatus(site.Id, TunnelState.Error, message: "站点未分配独立访问端口");
            return false;
        }

        SetStatus(site.Id, TunnelState.Starting, message: "正在准备外网访问…");

        // 站点没在运行就先拉起来：外网访问的是「正在运行的站点」。
        // 只有用户主动开启（EnableAsync）才允许顺带启动站点；启动后自动恢复隧道只认已经在跑的站点。
        if (_engine.SiteState(site) != RunState.Running)
        {
            if (!startSiteIfNeeded) return false;
            var started = await _engine.StartSiteAsync(site, ct).ConfigureAwait(false);
            if (!started)
            {
                var error = _engine.LastError ?? "站点启动失败";
                if (rollbackOnFailure) RollbackFlag(site);
                SetStatus(site.Id, TunnelState.Error, message: error);
                return false;
            }
        }

        string exe;
        try
        {
            var instance = await EnsureClientAsync(site.Id, ct).ConfigureAwait(false);
            exe = instance.ExecutablePath;
        }
        catch (OperationCanceledException)
        {
            if (rollbackOnFailure) RollbackFlag(site);
            SetStatus(site.Id, TunnelState.Stopped);
            throw;
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to prepare cloudflared for site {site.Name}: {ex.Message}");
            if (rollbackOnFailure) RollbackFlag(site);
            SetStatus(site.Id, TunnelState.Error, message: ex.Message);
            return false;
        }

        if (!File.Exists(exe))
        {
            if (rollbackOnFailure) RollbackFlag(site);
            SetStatus(site.Id, TunnelState.Error, message: "未找到 cloudflared.exe，请重新开启外网访问");
            return false;
        }

        var session = new SiteSession { SiteId = site.Id };
        lock (_gate) _sessions[site.Id] = session;
        SetStatus(site.Id, TunnelState.Starting, message: "正在获取外网地址…");

        bool ok;
        try
        {
            ok = await StartProcessAsync(site, session, exe, ct, initial: true).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate) _sessions.Remove(site.Id);
            await StopSessionObjectAsync(session, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (ok) return true;

        lock (_gate) _sessions.Remove(site.Id);
        await StopSessionObjectAsync(session, CancellationToken.None).ConfigureAwait(false);
        if (rollbackOnFailure) RollbackFlag(site);
        SetStatus(site.Id, TunnelState.Error, message: session.LastError.Length > 0
            ? session.LastError
            : "开启外网访问失败，请检查网络连接");
        return false;
    }

    /// <summary>按需下载并安装 cloudflared 运行时；已安装则直接返回。</summary>
    private async Task<RuntimeInstance> EnsureClientAsync(string siteId, CancellationToken ct)
    {
        var existing = _engine.Runtimes.Resolve(RuntimeKind.Cloudflared);
        if (existing is not null && File.Exists(existing.ExecutablePath)) return existing;

        SetStatus(siteId, TunnelState.Starting, message: "正在下载 Cloudflare Tunnel…", progress: 0);
        var descriptor = RuntimeCatalog.Get(RuntimeKind.Cloudflared);
        var versions = await RuntimeCatalog.FetchVersionsAsync(RuntimeKind.Cloudflared, ct).ConfigureAwait(false);
        var version = versions.FirstOrDefault() ?? descriptor.DefaultVersion;
        PanelLog.Info($"Installing Cloudflare Tunnel client {version} for tunnel");

        var progress = new Progress<InstallProgress>(p =>
        {
            lock (_gate)
            {
                // 下载回调可能晚于启动完成到达：只在仍处于下载阶段时更新界面
                if (!_status.TryGetValue(siteId, out var current) ||
                    current.State != TunnelState.Starting || current.Url.Length > 0 ||
                    current.Progress >= 100) return;
            }
            SetStatus(siteId, TunnelState.Starting, message: "正在下载 Cloudflare Tunnel…",
                progress: p.Percent >= 0 ? Math.Clamp(p.Percent, 0, 100) : -1);
        });
        return await _engine.Runtimes.InstallAsync(RuntimeKind.Cloudflared, version, null, progress, ct)
            .ConfigureAwait(false);
    }

    private async Task<bool> StartProcessAsync(SiteDefinition site, SiteSession session, string exe,
        CancellationToken ct, bool initial)
    {
        if (session.Stopping) return false;
        session.Starting = true;
        var ready = false;
        try
        {
            var port = site.AccessPort;
            if (port <= 0)
            {
                session.LastError = "站点未分配独立访问端口";
                return false;
            }

            session.Url = "";
            session.LastError = "";
            var key = LogKey(site);
            var proc = new ManagedProcess(key, $"Tunnel {site.Name}");
            proc.Output += line =>
            {
                if (session.Stopping || !ReferenceEquals(session.Process, proc)) return;
                var url = ParseQuickTunnelUrl(line);
                if (url is not null)
                {
                    session.Url = url;
                    session.Attempt = 0;
                    if (!session.Starting && !session.Stopping)
                        SetStatus(site.Id, TunnelState.Running, url, "");
                    return;
                }
                if (session.Url.Length == 0)
                {
                    var failure = DescribeFailure(line);
                    if (failure is not null) { session.LastError = failure; return; }
                    if (line.Contains("ERR", StringComparison.Ordinal))
                        session.LastError = Shorten(line);
                }
            };
            proc.Changed += p => OnProcessChanged(site, session, p);

            var old = session.Process;
            session.Process = proc;
            try { old?.Dispose(); } catch { /* 旧进程已退出 */ }

            // 使用 http2 传输：国内网络对 UDP 7844（QUIC）干扰较多，TCP 443 的 http2 更稳
            var args = $"tunnel --url http://127.0.0.1:{port} --no-autoupdate --protocol http2";
            var started = await proc.StartAsync(new LaunchOptions
            {
                Key = key,
                Title = $"Tunnel {site.Name}",
                Executable = exe,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                LogFile = _engine.Paths.LogFile(key)
            }, ct).ConfigureAwait(false);
            if (!started)
            {
                session.LastError = Shorten(proc.LastError ?? "Cloudflare Tunnel 启动失败");
                return false;
            }

            // 等待 cloudflared 输出快速隧道地址（通常 2–8 秒；网络差时需要更久）
            var timeout = initial ? TimeSpan.FromSeconds(40) : TimeSpan.FromSeconds(30);
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (session.Stopping) return false;
                if (session.Url.Length > 0)
                {
                    SetStatus(site.Id, TunnelState.Running, session.Url);
                    PanelLog.Info($"Tunnel ready for site {site.Name}: {session.Url}");
                    ready = true;
                    return true;
                }
                if (!proc.IsAlive)
                {
                    session.LastError = session.LastError.Length > 0
                        ? session.LastError
                        : "Cloudflare Tunnel 进程提前退出";
                    return false;
                }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            session.LastError = session.LastError.Length > 0
                ? session.LastError
                : "获取外网地址超时，请检查网络连接";
            try { await proc.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            return false;
        }
        finally
        {
            session.Starting = false;
            // 极小概率：进程刚输出公网地址就立刻退出，此时回调因 Starting 被忽略；
            // 这里补一次检查，避免界面永远停在「运行中」却不触发重连
            if (ready && !session.Stopping && !_disposed &&
                session.Process is { IsAlive: false } dead)
                OnProcessChanged(site, session, dead);
        }
    }

    private void OnProcessChanged(SiteDefinition site, SiteSession session, ManagedProcess proc)
    {
        if (session.Stopping || session.Starting) return;
        if (!ReferenceEquals(session.Process, proc)) return;
        if (proc.State is not (RunState.Stopped or RunState.Failed)) return;
        if (!site.Enabled || !site.TunnelEnabled) return;

        // 运行中的隧道意外断开（断网、休眠恢复、进程被杀）：清掉旧地址，自动重连
        session.Url = "";
        SetStatus(site.Id, TunnelState.Reconnecting, message: "正在重连…");
        ScheduleRetry(site, session);
    }

    private void ScheduleRetry(SiteDefinition site, SiteSession session)
    {
        if (session.Stopping || _disposed) return;
        lock (_gate)
        {
            if (session.RetryTask is { IsCompleted: false }) return;
        }
        var cts = new CancellationTokenSource();
        session.RetryCts = cts;
        session.RetryTask = Task.Run(() => RetryLoopAsync(site, session, cts.Token));
    }

    private async Task RetryLoopAsync(SiteDefinition site, SiteSession session, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !session.Stopping && !_disposed)
            {
                if (!site.Enabled || !site.TunnelEnabled) return;
                if (_engine.SiteState(site) != RunState.Running) return;

                var delay = RetryDelays[Math.Min(session.Attempt, RetryDelays.Length - 1)];
                session.Attempt++;
                await Task.Delay(delay, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || session.Stopping) return;
                if (!site.Enabled || !site.TunnelEnabled) return;
                if (_engine.SiteState(site) != RunState.Running) return;

                var exe = _engine.Runtimes.Resolve(RuntimeKind.Cloudflared)?.ExecutablePath;
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;

                SetStatus(site.Id, TunnelState.Reconnecting, message: "正在重连…");
                if (await StartProcessAsync(site, session, exe, ct, initial: false).ConfigureAwait(false))
                    return;
                // 失败后继续下一轮退避重连
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PanelLog.Warn($"Tunnel reconnect failed for site {site.Name}: {ex.Message}");
        }
    }

    /// <summary>调用方必须持有 _opLock。</summary>
    private async Task StopSessionAsync(string siteId, CancellationToken ct)
    {
        SiteSession? session;
        lock (_gate) _sessions.TryGetValue(siteId, out session);
        if (session is not null)
        {
            await StopSessionObjectAsync(session, ct).ConfigureAwait(false);
            lock (_gate) _sessions.Remove(siteId);
        }
        if (session is not null || GetStatus(siteId).State != TunnelState.Stopped)
            SetStatus(siteId, TunnelState.Stopped);
    }

    private async Task StopSessionObjectAsync(SiteSession session, CancellationToken ct)
    {
        session.Stopping = true;
        try { session.RetryCts?.Cancel(); } catch { /* 已释放 */ }
        var proc = session.Process;
        session.Process = null;
        if (proc is not null)
        {
            try { await proc.StopAsync(ct).ConfigureAwait(false); } catch { /* 已退出 */ }
            try { proc.Dispose(); } catch { }
        }
        session.Url = "";
        session.Starting = false;
        try { session.RetryCts?.Dispose(); } catch { }
    }

    private void SetStatus(string siteId, TunnelState state, string url = "", string message = "",
        double progress = -1)
    {
        lock (_gate)
        {
            _status[siteId] = new TunnelStatus(state, url, message, progress);
        }
        try { Changed?.Invoke(); } catch { /* 界面未订阅时忽略 */ }
        try { _engine.NotifyTunnelChanged(); } catch { }
    }

    /// <summary>
    /// 把 cloudflared 常见的失败输出翻成用户能看懂的一句话（英文界面由 L.T 字典翻译）。
    /// 例如 Cloudflare 对快速隧道申请限流时会输出「quick tunnel provisioning failed with status 429」。
    /// </summary>
    private static string? DescribeFailure(string line)
    {
        if (line.Contains("quick tunnel", StringComparison.OrdinalIgnoreCase) &&
            line.Contains("failed", StringComparison.OrdinalIgnoreCase))
        {
            if (line.Contains("429", StringComparison.Ordinal))
                return "Cloudflare 暂时限制了快速隧道申请（429），请稍后再试";
            return "申请公网地址失败，请检查网络连接后重试";
        }
        return null;
    }

    private static string Shorten(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 200 ? trimmed : trimmed[..200];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            List<SiteSession> sessions;
            lock (_gate) sessions = _sessions.Values.ToList();
            foreach (var s in sessions)
            {
                s.Stopping = true;
                try { s.RetryCts?.Cancel(); } catch { }
                try { s.Process?.Dispose(); } catch { }
            }
        }
        catch { }
    }

    [GeneratedRegex(@"https://[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.trycloudflare\.com", RegexOptions.IgnoreCase)]
    private static partial Regex QuickTunnelRegex();
}
