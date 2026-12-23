using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyPanel.Core.Engine;

/// <summary>Cloudflare 命名隧道 Token 解出的公开信息（不含密钥原文）。</summary>
public sealed record TunnelTokenInfo(string AccountTag, string TunnelId, string Secret, string Token);

/// <summary>
/// Cloudflare 命名隧道（自有域名）的 Token 与域名校验工具。
/// Tunnel Token 是 base64 编码的 JSON：{"a":"账号 Tag","t":"隧道 Id","s":"密钥"}。
/// </summary>
public static class TunnelTokens
{
    private static readonly Regex HostnameRegex = new(
        @"^(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>去掉空白与换行后返回原始 Token。</summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            if (!char.IsWhiteSpace(ch)) sb.Append(ch);
        return sb.ToString();
    }

    public static bool TryParse(string? raw, out TunnelTokenInfo info, out string error)
    {
        info = null!;
        error = "";
        var token = Normalize(raw);
        if (token.Length == 0)
        {
            error = "请粘贴 Cloudflare Tunnel Token";
            return false;
        }
        byte[] bytes;
        try { bytes = DecodeBase64(token); }
        catch
        {
            error = "Token 格式不正确，请复制完整的 Tunnel Token";
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Token 格式不正确，请复制完整的 Tunnel Token";
                return false;
            }
            var root = doc.RootElement;
            var account = root.TryGetProperty("a", out var pa) && pa.ValueKind == JsonValueKind.String ? pa.GetString() ?? "" : "";
            var tunnel = root.TryGetProperty("t", out var pt) && pt.ValueKind == JsonValueKind.String ? pt.GetString() ?? "" : "";
            var secret = root.TryGetProperty("s", out var ps) && ps.ValueKind == JsonValueKind.String ? ps.GetString() ?? "" : "";
            if (account.Length == 0 || tunnel.Length == 0 || secret.Length == 0)
            {
                error = "Token 内容不完整，请重新复制完整的 Tunnel Token";
                return false;
            }
            info = new TunnelTokenInfo(account.Trim(), tunnel.Trim().ToLowerInvariant(), secret, token);
            return true;
        }
        catch
        {
            error = "Token 格式不正确，请复制完整的 Tunnel Token";
            return false;
        }
    }

    /// <summary>校验并规范化公网域名：去掉协议、路径、端口、末尾点，统一小写。</summary>
    public static bool TryNormalizeHostname(string? raw, out string hostname, out string error)
    {
        hostname = "";
        error = "";
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            error = "请填写公网域名，例如 demo.example.com";
            return false;
        }
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) text = text[8..];
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text[7..];
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        text = text.Trim().TrimEnd('.').ToLowerInvariant();
        if (text.Contains(':'))
        {
            error = "域名不要带端口，例如 demo.example.com";
            return false;
        }
        if (!HostnameRegex.IsMatch(text))
        {
            error = "域名格式不正确，例如 demo.example.com";
            return false;
        }
        if (text.EndsWith(".trycloudflare.com", StringComparison.OrdinalIgnoreCase))
        {
            error = "请填写自己的域名（不能使用 trycloudflare.com 临时地址）";
            return false;
        }
        hostname = text;
        return true;
    }

    public static string ShortId(string? tunnelId)
    {
        var id = (tunnelId ?? "").Trim();
        return id.Length <= 6 ? id : id[..6];
    }

    private static byte[] DecodeBase64(string token)
    {
        var s = token.Replace('-', '+').Replace('_', '/');
        var mod = s.Length % 4;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";
        else if (mod == 1) throw new FormatException("invalid base64");
        return Convert.FromBase64String(s);
    }
}

/// <summary>
/// Windows DPAPI（当前用户范围）加解密：命名隧道 Token 落盘前加密，避免明文出现在 panel.json。
/// 直接 P/Invoke crypt32.dll，不引入额外 NuGet 包。
/// </summary>
public static class TunnelProtector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const int CryptProtectUiForbidden = 0x1;

    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var data = Encoding.UTF8.GetBytes(plain);
        var inBlob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, inBlob.pbData, data.Length);
            if (!CryptProtectData(ref inBlob, "MyPanel Tunnel Token", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out var outBlob))
                throw new InvalidOperationException("DPAPI protect failed: " + Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return Convert.ToBase64String(result);
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    public static string Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        try
        {
            var data = Convert.FromBase64String(cipher);
            var inBlob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            try
            {
                Marshal.Copy(data, 0, inBlob.pbData, data.Length);
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        CryptProtectUiForbidden, out var outBlob))
                    return "";
                try
                {
                    var result = new byte[outBlob.cbData];
                    Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                    return Encoding.UTF8.GetString(result);
                }
                finally { LocalFree(outBlob.pbData); }
            }
            finally { Marshal.FreeHGlobal(inBlob.pbData); }
        }
        catch
        {
            return "";
        }
    }
}
