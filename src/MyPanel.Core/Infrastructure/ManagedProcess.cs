using System.Diagnostics;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Infrastructure;

public sealed class LaunchOptions
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Executable { get; init; }
    public string Arguments { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public string LogFile { get; init; } = "";
    public Dictionary<string, string> Environment { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>启动后等待该端口可用（0 表示不检查）。</summary>
    public int WaitForPort { get; init; }
    public int WaitTimeoutMs { get; init; } = 15000;

    /// <summary>pg_ctl 等命令会自行后台化，进程退出不算失败。</summary>
    public bool Detached { get; init; }
}

/// <summary>
/// 统一托管子进程：无窗口、输出落盘、整棵进程树停止、异常退出上报。
/// 使用 .NET 的 Process.Kill(entireProcessTree: true)，无需 taskkill / Job Object P-Invoke。
/// </summary>
public sealed class ManagedProcess : IDisposable
{
    private readonly object _gate = new();
    private Process? _process;
    private int _logLines;

    public string Key { get; }
    public string Title { get; }
    public string LogFile { get; private set; } = "";
    public RunState State { get; private set; } = RunState.Stopped;
    public string? LastError { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public int? Pid { get; private set; }
    public bool Detached { get; private set; }

    public event Action<ManagedProcess>? Changed;

    /// <summary>每收到一行进程输出时触发（已落盘），供隧道等需要解析输出的模块使用。</summary>
    public event Action<string>? Output;

    public ManagedProcess(string key, string title)
    {
        Key = key;
        Title = title;
    }

    public bool IsAlive
    {
        get
        {
            lock (_gate)
            {
                try { return _process is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    public async Task<bool> StartAsync(LaunchOptions options, CancellationToken ct = default)
    {
        StopCore(force: true);

        var dir = string.IsNullOrWhiteSpace(options.WorkingDirectory) || !Directory.Exists(options.WorkingDirectory)
            ? Path.GetDirectoryName(options.Executable) ?? AppContext.BaseDirectory
            : options.WorkingDirectory;
        LogFile = string.IsNullOrWhiteSpace(options.LogFile)
            ? Path.Combine(Path.GetTempPath(), "mypanel-" + PanelPaths.Sanitize(Key) + ".log")
            : options.LogFile;
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);

        if (!File.Exists(options.Executable))
            return Fail($"可执行文件不存在：{options.Executable}");

        var psi = new ProcessStartInfo
        {
            FileName = options.Executable,
            Arguments = options.Arguments,
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var (k, v) in options.Environment) psi.Environment[k] = v;

        SetState(RunState.Starting);
        Detached = options.Detached;
        _logLines = 0;
        LastError = null;
        PanelLog.Info($"Starting {Title}: {options.Executable} {options.Arguments}");

        try
        {
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += OnOutput;
            p.ErrorDataReceived += OnOutput;
            p.Exited += OnExited;
            if (!p.Start()) return Fail("进程启动失败（Process.Start 返回 false）");

            lock (_gate) _process = p;
            Pid = p.Id;
            StartedAt = DateTime.Now;
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            if (options.WaitForPort > 0)
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(options.WaitTimeoutMs);
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await PortProbe.IsOpenAsync(options.WaitForPort, 150, ct).ConfigureAwait(false)) break;
                    if (!Detached && p.HasExited) return Fail($"进程提前退出，退出码 {p.ExitCode}，详见日志 {LogFile}");
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }

            if (!Detached && p.HasExited)
                return Fail($"进程启动后立即退出，退出码 {p.ExitCode}，详见日志 {LogFile}");

            // Detached 进程（nginx / pg_ctl）会自行后台化，必须用端口确认它真的活着
            if (options.WaitForPort > 0 &&
                !await PortProbe.IsOpenAsync(options.WaitForPort, 300, ct).ConfigureAwait(false))
                return Fail($"进程已启动但端口 {options.WaitForPort} 未开放，详见日志 {LogFile}");

            SetState(RunState.Running);
            PanelLog.Info($"{Title} started (PID {Pid})");
            return true;
        }
        catch (OperationCanceledException) { SetState(RunState.Stopped); throw; }
        catch (Exception ex) { return Fail(ex.Message, ex); }
    }

    private bool Fail(string message, Exception? ex = null)
    {
        LastError = message;
        PanelLog.Error($"{Title} failed to start: {message}" + (ex is null ? "" : " | " + ex));
        SetState(RunState.Failed);
        return false;
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;
        PanelLog.AppendProcessLog(LogFile, e.Data);
        if (Interlocked.Increment(ref _logLines) <= 25)
            PanelLog.Write("PROC", $"[{Title}] {e.Data}");
        try { Output?.Invoke(e.Data); } catch { /* 解析失败不影响进程托管 */ }
    }

    private void OnExited(object? sender, EventArgs e)
    {
        Process? p;
        lock (_gate) p = _process;
        var code = -1;
        try { if (p is not null) code = p.ExitCode; } catch { }
        if (Detached) return;
        PanelLog.Warn($"{Title} exited (code {code})");
        lock (_gate) _process = null;
        Pid = null;
        SetState(RunState.Stopped);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (State is RunState.Stopped or RunState.Stopping) return;
        SetState(RunState.Stopping);
        StopCore(force: true);
        await Task.Delay(150, ct).ConfigureAwait(false);
        SetState(RunState.Stopped);
        PanelLog.Info($"Stopped {Title}");
    }

    private void StopCore(bool force)
    {
        Process? p;
        lock (_gate) { p = _process; _process = null; }
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                // 整棵进程树：go run / npm / php-cgi 的子进程一并结束
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
        }
        catch (Exception ex) { PanelLog.Warn($"Error while stopping {Title}: {ex.Message}"); }
        finally
        {
            try
            {
                p.OutputDataReceived -= OnOutput;
                p.ErrorDataReceived -= OnOutput;
                p.Exited -= OnExited;
                p.Dispose();
            }
            catch { }
        }
        Pid = null;
    }

    private void SetState(RunState state)
    {
        State = state;
        Changed?.Invoke(this);
    }

    public void Dispose() => StopCore(true);
}
