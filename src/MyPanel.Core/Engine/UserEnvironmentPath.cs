using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MyPanel.Localization;

namespace MyPanel.Core.Engine;

public enum PathScope { User, Machine }

/// <summary>一次 PATH 更新的结果：用户级与系统级分开报告，系统级失败不阻断用户级。</summary>
public readonly record struct PathUpdateResult(bool UserOk, bool MachineOk, string? MachineMessage)
{
    public bool AllOk => UserOk && MachineOk;

    public string Summary => AllOk
        ? "用户 + 系统环境变量已更新"
        : UserOk
            ? $"用户环境变量已更新；系统环境变量未写入（{MachineMessage}）"
            : "环境变量写入失败";
}

/// <summary>
/// 读写用户级（HKCU\Environment）与系统级（HKLM\...\Environment）的 PATH。
/// 直接操作注册表而不是 Environment.SetEnvironmentVariable，是为了保留原来的 REG_EXPAND_SZ
/// 类型，避免把 %USERPROFILE% 这类变量固化成实际路径。只增删面板自己写入的条目，
/// 用户原有的其它路径一律不动。系统级写入需要管理员权限，未提权时会启动自身提权进程。
/// </summary>
public static class UserEnvironmentPath
{
    private const string UserSubKey = "Environment";
    private const string MachineSubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
    private const int KeyRead = 0x20019;
    private const int KeyWrite = 0x20006;
    private const int RegSz = 1;
    private const int RegExpandSz = 2;

    private static readonly IntPtr HkeyCurrentUser = new(0x80000001);
    private static readonly IntPtr HkeyLocalMachine = new(unchecked((int)0x80000002));

    /// <summary>提权写系统 PATH 的辅助进程参数（必须在单实例判断之前处理）。</summary>
    public const string ApplyArgument = "--apply-machine-path";

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string subKey, int options, int samDesired, out IntPtr result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(IntPtr hKey, string valueName, IntPtr reserved, out int type,
        byte[]? data, ref int dataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegSetValueExW(IntPtr hKey, string valueName, int reserved, int type,
        byte[] data, int dataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegDeleteValueW(IntPtr hKey, string valueName);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, int msg, IntPtr wParam, string lParam,
        int flags, int timeout, out IntPtr result);

    private static IntPtr RootOf(PathScope scope) =>
        scope == PathScope.Machine ? HkeyLocalMachine : HkeyCurrentUser;

    private static string SubKeyOf(PathScope scope) =>
        scope == PathScope.Machine ? MachineSubKey : UserSubKey;

    /// <summary>自动化测试用：设置后完全不碰真实注册表，也不弹 UAC。</summary>
    private static bool Disabled =>
        Environment.GetEnvironmentVariable("MYPANEL_NO_PATH_WRITE") is { Length: > 0 };

    /// <summary>是否与 PATH 中某一条相等（忽略大小写、尾部反斜杠与引号）。</summary>
    public static bool SameEntry(string a, string b) =>
        Normalize(a).Equals(Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) =>
        path.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>读取某个作用域的 PATH 原始值（未展开环境变量）。</summary>
    public static string Read(PathScope scope = PathScope.User)
    {
        TryRead(scope, out var value, out _);
        return value;
    }

    private static bool TryRead(PathScope scope, out string value, out int type)
    {
        value = "";
        type = RegExpandSz;
        if (RegOpenKeyExW(RootOf(scope), SubKeyOf(scope), 0, KeyRead, out var key) != 0) return false;
        try
        {
            var size = 0;
            var rc = RegQueryValueExW(key, "Path", IntPtr.Zero, out var valueType, null, ref size);
            if (rc != 0) return false;   // 值不存在也当作「已成功读到空」，允许后续写入
            if (size <= 0) { type = valueType == RegSz ? RegSz : RegExpandSz; return true; }
            var buffer = new byte[size];
            rc = RegQueryValueExW(key, "Path", IntPtr.Zero, out _, buffer, ref size);
            if (rc != 0) return false;
            type = valueType == RegSz ? RegSz : RegExpandSz;
            value = Encoding.Unicode.GetString(buffer, 0, Math.Max(0, size)).TrimEnd('\0');
            return true;
        }
        finally { RegCloseKey(key); }
    }

    private static bool TryWrite(PathScope scope, string value, int type)
    {
        if (RegOpenKeyExW(RootOf(scope), SubKeyOf(scope), 0, KeyWrite, out var key) != 0) return false;
        try
        {
            var bytes = Encoding.Unicode.GetBytes(value + "\0");
            return RegSetValueExW(key, "Path", 0, type, bytes, bytes.Length) == 0;
        }
        finally { RegCloseKey(key); }
    }

    /// <summary>写回当前用户 PATH（保留原类型），并通知系统环境变量已变化。</summary>
    public static void Write(string value)
    {
        if (Disabled) return;
        TryRead(PathScope.User, out _, out var type);
        TryWrite(PathScope.User, value, type);
        Broadcast();
    }

    /// <summary>设置普通用户环境变量（如 Maven / Tomcat 需要的 JAVA_HOME），写完广播变更。</summary>
    public static bool SetVariable(string name, string value, PathScope scope = PathScope.User)
    {
        if (Disabled) return true;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            if (RegOpenKeyExW(RootOf(scope), SubKeyOf(scope), 0, KeyWrite, out var key) != 0) return false;
            try
            {
                var bytes = Encoding.Unicode.GetBytes(value + "\0");
                var ok = RegSetValueExW(key, name, 0, RegExpandSz, bytes, bytes.Length) == 0;
                // 当前进程（以及它启动的 Maven / Tomcat 子进程）也要立刻看到新值，
                // 不能只等用户重开终端或重启面板。
                if (ok) Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.Process);
                return ok;
            }
            finally { RegCloseKey(key); }
        }
        finally { Broadcast(); }
    }

    /// <summary>读取普通环境变量（如 JAVA_HOME）的原始值；不存在返回空串。</summary>
    public static string GetVariable(string name, PathScope scope = PathScope.User)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        if (RegOpenKeyExW(RootOf(scope), SubKeyOf(scope), 0, KeyRead, out var key) != 0) return "";
        try
        {
            var size = 0;
            var rc = RegQueryValueExW(key, name, IntPtr.Zero, out _, null, ref size);
            if (rc != 0 || size <= 0) return "";
            var buffer = new byte[size];
            rc = RegQueryValueExW(key, name, IntPtr.Zero, out _, buffer, ref size);
            if (rc != 0) return "";
            return Encoding.Unicode.GetString(buffer, 0, Math.Max(0, size)).TrimEnd('\0');
        }
        finally { RegCloseKey(key); }
    }

    /// <summary>删除用户环境变量（例如最后一个 JDK 卸载后清掉失效的 JAVA_HOME）。</summary>
    public static bool RemoveVariable(string name, PathScope scope = PathScope.User)
    {
        if (Disabled) return true;
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            if (RegOpenKeyExW(RootOf(scope), SubKeyOf(scope), 0, KeyWrite, out var key) != 0) return false;
            try
            {
                var rc = RegDeleteValueW(key, name);
                return rc == 0 || rc == 2;   // 0 成功；2 = 值本来就不存在
            }
            finally { RegCloseKey(key); }
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.Process);
            Broadcast();
        }
    }

    /// <summary>
    /// 纯字符串合并：从分号列表里去掉 <paramref name="removeDir"/>，再把 <paramref name="addDir"/> 追加到末尾。
    /// 保持旧签名是为了离线冒烟测试可直接调用。
    /// </summary>
    public static string Merge(string current, string? removeDir, string? addDir) =>
        MergeMany(current, removeDir is null ? Array.Empty<string>() : new[] { removeDir }, addDir);

    /// <summary>一次移除同一应用的所有历史版本目录，只追加默认版本的目录。</summary>
    public static string MergeMany(string current, IEnumerable<string> removeDirs, string? addDir) =>
        MergeManyDirs(current, removeDirs,
            string.IsNullOrWhiteSpace(addDir) ? Array.Empty<string>() : new[] { addDir });

    /// <summary>
    /// 一次移除同一应用的所有历史版本目录，再追加默认版本需要的全部目录
    /// （例如 Python 既有版本根目录，又有存放 pip 命令的 Scripts 目录）。
    /// </summary>
    public static string MergeManyDirs(string current, IEnumerable<string> removeDirs, IEnumerable<string> addDirs)
    {
        var entries = current
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Trim())
            .Where(e => e.Length > 0)
            .ToList();
        var removals = removeDirs.Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
        if (removals.Count > 0)
            entries.RemoveAll(e => removals.Any(r => SameEntry(e, r)));
        foreach (var add in addDirs)
        {
            if (string.IsNullOrWhiteSpace(add)) continue;
            if (!entries.Any(e => SameEntry(e, add))) entries.Add(add.Trim());
        }
        return string.Join(';', entries);
    }

    /// <summary>从用户与系统 PATH 中移除一个目录，再把新目录追加进去（同时更新两个作用域）。</summary>
    public static PathUpdateResult Replace(string? removeDir, string? addDir) =>
        ReplaceMany(removeDir is null ? Array.Empty<string>() : new[] { removeDir }, addDir);

    /// <summary>
    /// 把同一应用的所有旧版本目录从用户 PATH 与系统 PATH 中一次性清掉，再写入默认版本目录。
    /// 系统级写入失败时会尝试以管理员身份重启自身完成，不会把用户级写入一起回滚。
    /// </summary>
    public static PathUpdateResult ReplaceMany(IReadOnlyList<string> removeDirs, string? addDir) =>
        ReplaceManyDirs(removeDirs,
            string.IsNullOrWhiteSpace(addDir) ? Array.Empty<string>() : new[] { addDir });

    /// <summary>同上，但允许一次写入多个目录（如 Python 版本目录 + Scripts）。</summary>
    public static PathUpdateResult ReplaceManyDirs(IReadOnlyList<string> removeDirs, IReadOnlyList<string> addDirs)
    {
        if (Disabled) return new PathUpdateResult(true, true, null);

        var userOk = Apply(PathScope.User, removeDirs, addDirs);
        var machineOk = Apply(PathScope.Machine, removeDirs, addDirs);
        string? message = null;
        if (!machineOk)
        {
            message = ApplyMachineElevated(removeDirs, addDirs);
            machineOk = message is null;
            if (!machineOk) Infrastructure.PanelLog.Warn("Failed to write system environment variables: " + L.En(message ?? ""));
        }
        Broadcast();
        return new PathUpdateResult(userOk, machineOk, message);
    }

    private static bool Apply(PathScope scope, IReadOnlyList<string> removeDirs, IReadOnlyList<string> addDirs)
    {
        // 读失败时坚决不写，避免把只包含我们目录的短 PATH 覆盖掉系统原有的 PATH
        if (!TryRead(scope, out var current, out var type)) return false;
        var merged = MergeManyDirs(current, removeDirs, addDirs);
        if (merged.Equals(current, StringComparison.Ordinal)) return true;
        return TryWrite(scope, merged, type);
    }

    /// <summary>把某一条目录从用户与系统 PATH 中同时移除。</summary>
    public static void Remove(string dir) => Replace(dir, null);

    private static string? ApplyMachineElevated(IReadOnlyList<string> removeDirs, IReadOnlyList<string> addDirs)
    {
        if (Environment.GetEnvironmentVariable("MYPANEL_NO_ELEVATE") is { Length: > 0 })
            return "需要管理员权限（当前禁止提权）";

        var temp = Path.Combine(Path.GetTempPath(), $"mypanel-machine-path-{Guid.NewGuid():N}.json");
        try
        {
            var payload = JsonSerializer.Serialize(new { remove = removeDirs.ToArray(), adds = addDirs.ToArray() });
            File.WriteAllText(temp, payload, new UTF8Encoding(false));

            var exe = Environment.ProcessPath;
            if (exe is null || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                var local = Path.Combine(AppContext.BaseDirectory, "MyPanel.exe");
                if (File.Exists(local)) exe = local;
            }
            if (exe is null) return "找不到可执行文件";

            var psi = new ProcessStartInfo(exe, $"{ApplyArgument} \"{temp}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var process = Process.Start(psi);
            if (process is null) return "无法启动提权进程";
            if (!process.WaitForExit(120000))
            {
                try { process.Kill(true); } catch { }
                return "等待管理员授权超时";
            }
            return process.ExitCode == 0 ? null : "管理员授权未通过或写入失败";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "已取消管理员授权（用户环境变量已生效）";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    /// <summary>提权子进程入口：用管理员权限把变更应用到系统 PATH。</summary>
    public static int ApplyMachineFromFile(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
            var removes = new List<string>();
            if (doc.RootElement.TryGetProperty("remove", out var arr))
                foreach (var item in arr.EnumerateArray())
                {
                    var dir = item.GetString();
                    if (!string.IsNullOrWhiteSpace(dir)) removes.Add(dir!);
                }
            var adds = new List<string>();
            if (doc.RootElement.TryGetProperty("adds", out var addsNode) &&
                addsNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in addsNode.EnumerateArray())
                {
                    var dir = item.GetString();
                    if (!string.IsNullOrWhiteSpace(dir)) adds.Add(dir!);
                }
            }
            else if (doc.RootElement.TryGetProperty("add", out var addNode) &&
                     addNode.ValueKind == JsonValueKind.String)
            {
                var dir = addNode.GetString();
                if (!string.IsNullOrWhiteSpace(dir)) adds.Add(dir!);
            }
            var ok = Apply(PathScope.Machine, removes, adds);
            Broadcast();
            return ok ? 0 : 2;
        }
        catch
        {
            return 2;
        }
    }

    /// <summary>通知系统环境变量已修改，新启动的进程会拿到新的 PATH。</summary>
    public static void Broadcast()
    {
        try
        {
            SendMessageTimeoutW(new IntPtr(0xFFFF), 0x001A /* WM_SETTINGCHANGE */, IntPtr.Zero, "Environment",
                0x0002 /* SMTO_ABORTIFHUNG */, 1500, out _);
        }
        catch { /* 通知失败不影响写入本身 */ }
    }
}
