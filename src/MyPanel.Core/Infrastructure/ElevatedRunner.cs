using System.Diagnostics;
using System.Text;

namespace MyPanel.Core.Infrastructure;

/// <summary>
/// 以管理员权限执行一次外部命令并等待结束（用于 SQL Server / Oracle 安装器与系统服务启停）。
/// Windows 上普通进程无法直接创建提升权限的子进程；这里把命令写进临时 .cmd，
/// 再通过 PowerShell Start-Process -Verb RunAs 触发 UAC，等待用户确认后返回退出码。
/// </summary>
public static class ElevatedRunner
{
    public static async Task<(bool Ok, int ExitCode, string Output)> RunAsync(
        string commandLine, string workingDirectory, int timeoutMs, CancellationToken ct = default)
    {
        var script = Path.Combine(Path.GetTempPath(), $"mypanel-elev-{Guid.NewGuid():N}.cmd");
        var logFile = script + ".log";
        try
        {
            var body = new StringBuilder();
            body.AppendLine("@echo off");
            body.AppendLine("chcp 65001 >nul");
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                body.AppendLine($"cd /d \"{workingDirectory}\"");
            body.AppendLine($"({commandLine}) > \"{logFile}\" 2>&1");
            body.AppendLine("exit /b %errorlevel%");
            await File.WriteAllTextAsync(script, body.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);

            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(
                "$p = Start-Process -FilePath $env:ComSpec -ArgumentList '/c', ('\"' + $env:MYPANEL_ELEV_SCRIPT + '\"') " +
                "-Verb RunAs -Wait -PassThru -WindowStyle Hidden; exit $p.ExitCode"));
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encoded);
            psi.Environment["MYPANEL_ELEV_SCRIPT"] = script;

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动权限提升进程");
            var outTask = process.StandardOutput.ReadToEndAsync(ct);
            var errTask = process.StandardError.ReadToEndAsync(ct);
            var wait = process.WaitForExitAsync(ct);
            var done = await Task.WhenAny(wait, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            if (done != wait)
            {
                try { process.Kill(true); } catch { }
                return (false, -1, "管理员命令执行超时");
            }
            var output = (await outTask.ConfigureAwait(false) + await errTask.ConfigureAwait(false)).Trim();
            if (File.Exists(logFile))
                output = (output + "\n" + await File.ReadAllTextAsync(logFile, ct).ConfigureAwait(false)).Trim();
            return (process.ExitCode == 0, process.ExitCode, output);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, -1, ex.Message);
        }
        finally
        {
            try { if (File.Exists(script)) File.Delete(script); } catch { }
            try { if (File.Exists(logFile)) File.Delete(logFile); } catch { }
        }
    }
}
