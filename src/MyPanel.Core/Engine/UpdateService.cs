using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.Core.Engine;

/// <summary>更新清单（latest.json）的内容。</summary>
public sealed class UpdateManifest
{
    /// <summary>最新版本号，如 1.4.0 或 v1.4.0。</summary>
    public string Version { get; set; } = "";

    /// <summary>安装包地址，支持 http(s)、file:// 与本地绝对路径。</summary>
    public string Url { get; set; } = "";

    /// <summary>安装包 SHA256（小写十六进制）；留空则跳过校验，不建议。</summary>
    public string? Sha256 { get; set; }

    /// <summary>安装包字节数，用于显示大小；0 表示未知。</summary>
    public long Size { get; set; }

    /// <summary>更新说明，纯文本，支持换行。</summary>
    public string Notes { get; set; } = "";

    /// <summary>强制更新：客户端不允许跳过。</summary>
    public bool Mandatory { get; set; }

    /// <summary>
    /// 发布仓库里的安装程序分片（只在安装包超过 100 MB 时出现）。
    /// 正常情况下清单直接给整包地址，这里为空；保留解析逻辑兼容旧布局。
    /// </summary>
    public List<UpdatePart> Parts { get; set; } = new();
}

/// <summary>安装程序的一个分片。</summary>
public sealed class UpdatePart
{
    /// <summary>仓库里的文件名，如 MyPanelSetup-1.8.1.exe.001。</summary>
    public string Name { get; set; } = "";

    /// <summary>该分片的下载地址。</summary>
    public string Url { get; set; } = "";

    /// <summary>分片字节数；0 表示未知。</summary>
    public long Size { get; set; }

    /// <summary>Git blob SHA1（Gitee contents API 的 sha 字段）；留空跳过校验。</summary>
    public string? Sha1 { get; set; }
}

/// <summary>一次检查更新的结果。</summary>
public sealed class UpdateCheck
{
    public bool Available { get; init; }
    public Version? Latest { get; init; }
    public UpdateManifest? Manifest { get; init; }
    public string Message { get; init; } = "";
    public string FeedUrl { get; init; } = "";

    public static UpdateCheck Fail(string message, string feedUrl) =>
        new() { Message = message, FeedUrl = feedUrl };
}

/// <summary>
/// 客户端更新：读取发布清单 → 比较版本 → 下载安装包 → 校验 → 调起安装程序静默升级。
/// 清单来源优先级：panel.json 的 UpdateFeedUrl → 安装目录下的 update.json → 内置默认地址。
/// 默认地址是发布仓库根目录的 latest.json（安装包作为发行版附件，清单给地址与 SHA256）；
/// latest.json 缺失时回退到仓库文件列表，兼容旧的「分片放仓库」布局。
/// </summary>
public sealed class UpdateService
{
    /// <summary>公开发布仓库的 owner / repo / 分支。</summary>
    public const string ReleaseOwner = "luohonen";
    public const string ReleaseRepo = "my-panel";
    public const string ReleaseBranch = "master";

    /// <summary>
    /// 默认清单地址：仓库根目录的 latest.json。
    /// 安装包本身不放在仓库文件树里（Gitee 对 >10 MB 的 raw 文件要求登录才能下载），
    /// 而是作为 tag v&lt;版本&gt; 的发行版（Release）附件，清单里给出它的下载地址与 SHA256。
    /// </summary>
    public const string DefaultFeedUrl =
        "https://gitee.com/luohonen/my-panel/raw/master/latest.json";

    /// <summary>
    /// 旧布局的清单地址（安装包分片直接放在仓库根目录时用）。
    /// 仓库里还没有 latest.json、或用户自定义了旧的更新源时，回退到文件列表解析。
    /// </summary>
    public const string LegacyListingUrl =
        "https://gitee.com/api/v5/repos/luohonen/my-panel/contents?ref=master&per_page=100";

    /// <summary>仓库 raw 下载地址前缀（清单里没有 download_url 时用文件名拼接）。</summary>
    public const string ReleaseRawBase =
        "https://gitee.com/luohonen/my-panel/raw/master/";

    /// <summary>安装程序分片文件名：MyPanelSetup-&lt;版本&gt;.exe.NNN（仅旧布局 / 超 100 MB 时使用）。</summary>
    private static readonly Regex PartFileName = new(
        @"^MyPanelSetup-(?<version>\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z.]+)?)\.exe\.(?<index>\d{3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>安装程序整包文件名：MyPanelSetup-&lt;版本&gt;.exe（≤100 MB 时的正常形态）。</summary>
    private static readonly Regex SingleFileName = new(
        @"^MyPanelSetup-(?<version>\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z.]+)?)\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ContentsFeed = new(
        @"^https?://gitee\.com/api/v5/repos/(?<owner>[^/]+)/(?<repo>[^/]+)/contents",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly PanelPaths _paths;
    private readonly Func<string?> _configuredFeed;
    private readonly string _appDir;

    /// <param name="appDir">程序文件目录，默认取运行中的 exe 所在目录；测试可注入临时目录。</param>
    public UpdateService(PanelPaths paths, Func<string?>? configuredFeed = null, string? appDir = null)
    {
        _paths = paths;
        _configuredFeed = configuredFeed ?? (() => null);
        _appDir = appDir ?? paths.AppDir;
    }

    /// <summary>当前客户端版本（与界面显示共用 AppInfo，保证处处一致）。</summary>
    public static Version CurrentVersion => AppInfo.Version;

    /// <summary>安装包缓存目录。</summary>
    public string DownloadDir => Path.Combine(_paths.DownloadsDir, "updates");

    /// <summary>实际使用的清单地址。</summary>
    public string FeedUrl
    {
        get
        {
            var configured = _configuredFeed()?.Trim();
            if (!string.IsNullOrWhiteSpace(configured)) return configured;
            var local = Path.Combine(_appDir, "update.json");
            return File.Exists(local) && IsUsableLocalManifest(local) ? local : DefaultFeedUrl;
        }
    }

    /// <summary>
    /// 旧版本在 bin 目录留过一份占位 update.json（version 1.5.0、url 为空），覆盖安装不会删它。
    /// 若无条件信任，检查更新会被这份空清单永久锁死，永远连不到 Gitee 发布仓库。
    /// 只有带有效版本号且含下载地址（或分片）的本地清单才允许覆盖默认发布源；
    /// 文件损坏、缺字段、空占位一律安全回退到默认地址，内网手动配置的清单不受影响。
    /// </summary>
    public static bool IsUsableLocalManifest(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            string? version = null, url = null;
            var hasParts = false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("version", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String)
                    version = property.Value.GetString();
                else if (property.Name.Equals("url", StringComparison.OrdinalIgnoreCase) &&
                         property.Value.ValueKind == JsonValueKind.String)
                    url = property.Value.GetString();
                else if (property.Name.Equals("parts", StringComparison.OrdinalIgnoreCase) &&
                         property.Value.ValueKind == JsonValueKind.Array &&
                         property.Value.GetArrayLength() > 0)
                    hasParts = true;
            }
            return Normalize(version) is not null &&
                   (!string.IsNullOrWhiteSpace(url) || hasParts);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>检查是否有新版本。网络/解析失败时返回带错误信息的失败结果，不抛异常。</summary>
    public async Task<UpdateCheck> CheckAsync(CancellationToken ct = default)
    {
        var feed = FeedUrl;
        try
        {
            string text;
            if (IsLocal(feed))
            {
                text = File.ReadAllText(LocalPath(feed));
            }
            else
            {
                try
                {
                    text = await ReadRemoteAsync(feed, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsDefaultFeed(feed))
                {
                    // 发布仓库还没生成 latest.json（旧布局）时回退到文件列表解析，
                    // 否则「检查更新」会直接报错，用户只看到一句网络异常。
                    PanelLog.Warn($"Default manifest unavailable ({ex.Message}); falling back to repository file list");
                    feed = LegacyListingUrl;
                    text = await ReadRemoteAsync(feed, ct).ConfigureAwait(false);
                }
            }

            var isListing = text.TrimStart().StartsWith('[');
            UpdateManifest? manifest;
            try
            {
                manifest = isListing
                    ? FromRepositoryListing(text.TrimStart(), feed)
                    : JsonSerializer.Deserialize<UpdateManifest>(text, JsonOptions);
            }
            catch (Exception ex)
            {
                return UpdateCheck.Fail("发布清单解析失败：" + ex.Message, feed);
            }

            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
                return UpdateCheck.Fail(isListing
                    ? "发布仓库里还没有上传安装程序"
                    : "更新清单格式不正确：缺少 version 字段", feed);

            var latest = Normalize(manifest.Version);
            if (latest is null)
                return UpdateCheck.Fail($"更新清单里的版本号无法识别：{manifest.Version}", feed);

            var current = CurrentVersion;
            if (latest <= current)
                return new UpdateCheck
                {
                    Available = false,
                    Latest = latest,
                    Manifest = manifest,
                    FeedUrl = feed,
                    Message = $"已是最新版本（{current.ToString(3)}）"
                };

            return new UpdateCheck
            {
                Available = true,
                Latest = latest,
                Manifest = manifest,
                FeedUrl = feed,
                Message = $"发现新版本 {latest.ToString(3)}"
            };
        }
        catch (OperationCanceledException)
        {
            return UpdateCheck.Fail("检查更新已取消", feed);
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Update check failed ({feed}): {ex.Message}");
            return UpdateCheck.Fail($"无法获取更新清单：{ex.Message}", feed);
        }
    }

    /// <summary>下载清单文本；超时比安装包短，避免点「检查更新」转圈太久。</summary>
    private static async Task<string> ReadRemoteAsync(string feed, CancellationToken ct)
    {
        using var http = CreateClient(feed);
        http.Timeout = TimeSpan.FromSeconds(20);
        return await http.GetStringAsync(feed, ct).ConfigureAwait(false);
    }

    /// <summary>是否为内置的 latest.json 清单（只有它允许回退到旧布局）。</summary>
    private static bool IsDefaultFeed(string feed) =>
        feed.Trim().Equals(DefaultFeedUrl, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把 Gitee contents API 返回的文件列表转成更新清单：按文件名里的版本号分组，
    /// 优先取整包 MyPanelSetup-&lt;版本&gt;.exe，其次才按 .001/.002/... 拼接分片。
    /// 只用于旧布局或用户自定义更新源；默认走 latest.json 清单。
    /// </summary>
    private static UpdateManifest? FromRepositoryListing(string json, string feed)
    {
        var rawBase = RawBaseFromFeed(feed);
        var groups = new Dictionary<string, List<(int Index, UpdatePart Part)>>(StringComparer.OrdinalIgnoreCase);
        var singles = new Dictionary<string, UpdatePart>(StringComparer.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                !string.Equals(type.GetString(), "file", StringComparison.OrdinalIgnoreCase)) continue;

            var name = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString() ?? "" : "";
            var isPart = PartFileName.IsMatch(name);
            var isSingle = !isPart && SingleFileName.IsMatch(name);
            if (!isPart && !isSingle) continue;

            var match = isPart ? PartFileName.Match(name) : SingleFileName.Match(name);
            var version = match.Groups["version"].Value;
            long size = item.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number &&
                        sizeEl.TryGetInt64(out var sizeValue) ? sizeValue : 0;
            var sha1 = item.TryGetProperty("sha", out var shaEl) && shaEl.ValueKind == JsonValueKind.String
                ? shaEl.GetString() : null;
            var url = item.TryGetProperty("download_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                url = rawBase + Uri.EscapeDataString(name);

            var part = new UpdatePart { Name = name, Url = url, Size = size, Sha1 = sha1 };
            if (isSingle)
            {
                singles[version] = part;
                continue;
            }
            var index = int.Parse(match.Groups["index"].Value, CultureInfo.InvariantCulture);
            if (!groups.TryGetValue(version, out var list)) groups[version] = list = new();
            list.Add((index, part));
        }

        string? best = null;
        Version? bestVersion = null;
        foreach (var candidate in groups.Keys.Concat(singles.Keys))
        {
            var parsed = Normalize(candidate);
            if (parsed is null) continue;
            if (bestVersion is null || parsed > bestVersion)
            {
                bestVersion = parsed;
                best = candidate;
            }
        }
        if (best is null) return null;

        // 整包优先：同一个版本同时存在整包与分片时，直接下整包，不必拼接。
        if (singles.TryGetValue(best, out var whole))
            return new UpdateManifest { Version = best, Url = whole.Url, Size = whole.Size };

        if (!groups.TryGetValue(best, out var parts)) return null;

        parts.Sort((a, b) => a.Index.CompareTo(b.Index));
        for (var i = 0; i < parts.Count; i++)
            if (parts[i].Index != i + 1)
                throw new FormatException($"安装程序分片不连续：{best} 缺少第 {i + 1} 片");

        long total = parts.Sum(p => Math.Max(0, p.Part.Size));
        return new UpdateManifest
        {
            Version = best,
            Url = parts[0].Part.Url,
            Parts = parts.Select(p => p.Part).ToList(),
            Size = total > 0 ? total : 0
        };
    }

    /// <summary>从 contents API 的地址推导出同分支的 raw 下载地址前缀。</summary>
    private static string RawBaseFromFeed(string feed)
    {
        var match = ContentsFeed.Match(feed);
        if (!match.Success) return ReleaseRawBase;
        var owner = Uri.UnescapeDataString(match.Groups["owner"].Value);
        var repo = Uri.UnescapeDataString(match.Groups["repo"].Value);
        var branch = ReleaseBranch;
        var q = feed.IndexOf('?');
        if (q >= 0)
        {
            foreach (var pair in feed[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length == 2 && kv[0].Equals("ref", StringComparison.OrdinalIgnoreCase))
                    branch = Uri.UnescapeDataString(kv[1]);
            }
        }
        return $"https://gitee.com/{owner}/{repo}/raw/{branch}/";
    }

    /// <summary>下载安装包到 &lt;安装目录&gt;\downloads\updates，校验通过后返回本地路径。</summary>
    public async Task<string> DownloadAsync(UpdateManifest manifest, IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var version = Normalize(manifest.Version);
        Directory.CreateDirectory(DownloadDir);
        var fileName = $"MyPanelSetup-{version?.ToString(3) ?? "latest"}.exe";
        var target = Path.Combine(DownloadDir, fileName);

        progress?.Report(new InstallProgress { Message = "准备下载…", Percent = 2 });

        if (manifest.Parts.Count > 0)
        {
            if (manifest.Parts.Any(p => string.IsNullOrWhiteSpace(p.Url)))
                throw new InvalidOperationException("更新清单里的分片缺少 url 字段");
            await DownloadPartsAsync(manifest, target, progress, ct).ConfigureAwait(false);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(manifest.Url))
                throw new InvalidOperationException("更新清单缺少 url 字段");

            if (IsLocal(manifest.Url))
            {
                var source = LocalPath(manifest.Url);
                progress?.Report(new InstallProgress { Message = "复制安装包…", Percent = 40 });
                File.Copy(source, target, true);
            }
            else
            {
                await DownloadFileAsync(manifest.Url, target, progress, ct).ConfigureAwait(false);
            }
        }

        progress?.Report(new InstallProgress { Message = "校验安装包…", Percent = 94 });
        if (!string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            var actual = await Fs.Sha256Async(target, ct).ConfigureAwait(false);
            if (!actual.Equals(manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(target);
                throw new InvalidOperationException($"安装包校验失败：期望 {manifest.Sha256}，实际 {actual}");
            }
        }

        progress?.Report(new InstallProgress { Message = "下载完成，可以安装", Percent = 100 });
        return target;
    }

    /// <summary>
    /// 检查下载目录里是否已有本版本且校验通过的安装包（自动检查更新在每次启动时复用，
    /// 避免重复下载几十 MB；校验不通过返回 null 让调用方重新下载）。
    /// </summary>
    public async Task<string?> FindCachedInstallerAsync(UpdateManifest manifest, CancellationToken ct = default)
    {
        try
        {
            if (manifest.Parts.Count > 0) return null;
            var version = Normalize(manifest.Version);
            var target = Path.Combine(DownloadDir, $"MyPanelSetup-{version?.ToString(3) ?? "latest"}.exe");
            if (!File.Exists(target)) return null;
            if (!string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                var actual = await Fs.Sha256Async(target, ct).ConfigureAwait(false);
                if (!actual.Equals(manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
            }
            else if (manifest.Size > 0 && new FileInfo(target).Length != manifest.Size)
            {
                return null;
            }
            return target;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// <summary>逐片下载、逐片校验，再按顺序拼回一个完整的 MyPanelSetup.exe。</summary>
    private async Task DownloadPartsAsync(UpdateManifest manifest, string target,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var parts = manifest.Parts;
        long total = parts.Sum(p => Math.Max(0, p.Size));
        // Gitee 对超过 1 MB 的文件在 contents API 里把 size 返回成 null。此时按分片数均分
        // 整体进度，每片内部再按 HTTP Content-Length 推进，进度条才不会停在 0% 或转圈。
        var byCount = total <= 0;
        var perPartSpan = byCount ? 88.0 / Math.Max(1, parts.Count) : 0;
        long done = 0;
        var merged = target + ".merge";
        // 分片缓存按版本隔离（target 文件名里已经带版本号）。下载失败时保留，
        // 用户点「重试」或下次打开检查更新时，已完成的分片直接复用，不必重下 140 MB。
        var cacheDir = target + ".parts";
        Directory.CreateDirectory(cacheDir);
        foreach (var stale in Directory.EnumerateDirectories(DownloadDir, "*.parts"))
            if (!Path.GetFullPath(stale).Equals(Path.GetFullPath(cacheDir), StringComparison.OrdinalIgnoreCase))
                TryDeleteDirectory(stale);

        try
        {
            await using (var output = new FileStream(merged, FileMode.Create, FileAccess.Write, FileShare.None,
                             81920, true))
            {
                for (var i = 0; i < parts.Count; i++)
                {
                    var part = parts[i];
                    var temp = Path.Combine(cacheDir, $"{i + 1:000}.bin");
                    var span = byCount ? perPartSpan : Math.Max(0, part.Size) * 88.0 / total;
                    var basePct = byCount ? 4 + i * perPartSpan : 4 + done * 88.0 / total;

                    progress?.Report(new InstallProgress
                    {
                        Message = $"下载分片 {i + 1}/{parts.Count}…",
                        Percent = basePct
                    });

                    if (IsLocal(part.Url))
                    {
                        File.Copy(LocalPath(part.Url), temp, true);
                    }
                    else if (await IsCachedPartValidAsync(temp, part, ct).ConfigureAwait(false))
                    {
                        progress?.Report(new InstallProgress
                        {
                            Message = $"分片 {i + 1}/{parts.Count} 已下载，跳过…",
                            Percent = basePct
                        });
                    }
                    else
                    {
                        await DownloadFileAsync(part.Url, temp, progress, ct, basePct, span,
                            $"分片 {i + 1}/{parts.Count}：", basePct).ConfigureAwait(false);
                    }

                    var actual = new FileInfo(temp).Length;
                    if (part.Size > 0 && actual != part.Size)
                        throw new IOException($"分片 {i + 1} 大小不符：{actual}/{part.Size} 字节");
                    if (!string.IsNullOrWhiteSpace(part.Sha1))
                    {
                        var hash = await GitBlobSha1Async(temp, ct).ConfigureAwait(false);
                        if (!hash.Equals(part.Sha1.Trim(), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException(
                                $"分片 {i + 1} 校验失败：期望 {part.Sha1}，实际 {hash}");
                    }

                    await using (var input = new FileStream(temp, FileMode.Open, FileAccess.Read,
                                     FileShare.None, 81920, true))
                        await input.CopyToAsync(output, ct).ConfigureAwait(false);

                    done += actual;
                }
            }
            File.Move(merged, target, true);
            TryDeleteDirectory(cacheDir);
        }
        finally
        {
            TryDelete(merged);
        }
    }

    /// <summary>缓存里的分片只有长度与 Git blob SHA1 都对得上才复用，避免把半截文件当成成功。</summary>
    private static async Task<bool> IsCachedPartValidAsync(string file, UpdatePart part, CancellationToken ct)
    {
        if (!File.Exists(file)) return false;
        try
        {
            var length = new FileInfo(file).Length;
            if (length == 0 || (part.Size > 0 && length != part.Size)) return false;
            if (string.IsNullOrWhiteSpace(part.Sha1)) return part.Size <= 0 || length == part.Size;
            var hash = await GitBlobSha1Async(file, ct).ConfigureAwait(false);
            return hash.Equals(part.Sha1.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// 调起安装程序静默升级：/silent /restart 会显示重新安装动画并自动重新拉起面板；
    /// /from 把当前版本传给安装器用于展示版本跨度（v2.0.2 → v2.0.3）。
    /// 安装程序会先把同目录下正在运行的 MyPanel 结束掉，所以调用后应及时退出当前进程。
    /// </summary>
    public Process StartInstaller(string installerPath)
    {
        if (!File.Exists(installerPath))
            throw new FileNotFoundException("安装包不存在：" + installerPath);

        // /dir 必须是「程序文件所在的安装目录」，不能直接用数据根：
        // 绿色版 / 旧迁移布局里 Root 可能指向 AppData，带错目录会把新版本装到另一个地方，
        // 用户看到的就是「更新装完了，界面还是旧版」。识别不了安装布局时不传 /dir，
        // 让安装程序按注册表里登记的 InstallLocation 自己定位。
        var installDir = InstallDirForUpdate();
        var arguments = "/silent /restart" +
                        $" /from={CurrentVersion.ToString(3)}" +
                        (installDir is null ? "" : $" /dir=\"{installDir}\"");
        PanelLog.Info($"Starting installer: {installerPath} {arguments}");
        // 安装程序清单要求管理员权限：主面板是普通权限，必须走 ShellExecute 并显式 runas，
        // 否则 CreateProcess 会直接返回「需要提升」而安装根本不会开始。
        // UAC 被取消时给用户看得懂的中文提示，而不是 Win32Exception 的英文原文。
        try
        {
            return Process.Start(new ProcessStartInfo(installerPath, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(installerPath)!
            }) ?? throw new InvalidOperationException("无法启动安装程序");
        }
        catch (Exception ex)
        {
            PanelLog.Warn($"Failed to start installer: {ex.Message}");
            throw new InvalidOperationException(L.T(
                "需要管理员权限才能安装更新。请在弹出的权限提示里点「是」；如果已经取消，可以重新点「立即安装」，或手动运行下载目录里的 MyPanelSetup.exe。"), ex);
        }
    }

    /// <summary>
    /// 当前 exe 位于 &lt;安装目录&gt;\bin 且同级已有 MyPanel.exe 时，把上一级安装目录交给安装程序；
    /// 其它布局（开发目录、绿色版）返回 null，由安装程序读注册表定位，避免装错目录。
    /// </summary>
    private string? InstallDirForUpdate()
    {
        try
        {
            var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(Path.GetFileName(appDir), "bin", StringComparison.OrdinalIgnoreCase)) return null;
            var parent = Path.GetDirectoryName(appDir);
            if (string.IsNullOrWhiteSpace(parent)) return null;
            return File.Exists(Path.Combine(appDir, "MyPanel.exe")) ? parent : null;
        }
        catch { return null; }
    }

    /// <param name="noLengthPercent">
    /// CDN 用 chunked 传输时没有 Content-Length；分片下载会传当前片的起始百分比，
    /// 让进度条停在该片区间而不是退回不确定状态反复闪烁。单文件下载保持默认 -1。
    /// </param>
    private const int MaxDownloadAttempts = 4;

    /// <summary>
    /// 单片 / 单文件下载的外层重试。Gitee raw CDN 偶尔会提前关闭连接（ResponseEnded），
    /// 以前任一片断流都会让整次更新失败、点「重试」也要把 18 片全部重下；
    /// 现在只重下当前这一片，并且已完成的分片由 DownloadPartsAsync 缓存复用。
    /// </summary>
    private async Task DownloadFileAsync(string url, string file, IProgress<InstallProgress>? progress,
        CancellationToken ct, double percentBase = 4, double percentSpan = 88, string prefix = "",
        double noLengthPercent = -1)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadFileOnceAsync(url, file, progress, ct, percentBase, percentSpan,
                    prefix, noLengthPercent).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsRetryableDownloadError(ex))
            {
                TryDelete(file);   // 半截文件绝不能留到下次被当成已完成分片
                if (attempt >= MaxDownloadAttempts)
                    throw new IOException(
                        $"下载被服务器中断，已自动重试 {MaxDownloadAttempts - 1} 次仍失败。" +
                        "请检查网络后点「重试」，已完成的分片不会重新下载。", ex);
                var delay = TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1)));
                PanelLog.Warn($"{prefix}Download interrupted on attempt {attempt} ({ex.GetType().Name}); " +
                              $"retrying in {delay.TotalSeconds:0.#}s: {ex.Message}");
                progress?.Report(new InstallProgress
                {
                    Message = prefix + $"连接中断，正在自动重试（{attempt}/{MaxDownloadAttempts - 1}）…",
                    Percent = noLengthPercent >= 0 ? noLengthPercent : percentBase
                });
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>值得重试的是网络 / 流被重置 / 读超时；用户取消、参数错误不重试。</summary>
    private static bool IsRetryableDownloadError(Exception ex) =>
        ex is HttpRequestException or IOException &&
        ex is not OperationCanceledException &&
        ex is not DirectoryNotFoundException &&
        ex is not UnauthorizedAccessException;

    private async Task DownloadFileOnceAsync(string url, string file, IProgress<InstallProgress>? progress,
        CancellationToken ct, double percentBase, double percentSpan, string prefix, double noLengthPercent)
    {
        using var http = CreateClient(url);
        // 大文件不用总超时，靠「连接」与「空闲」两个看门狗判断断流
        http.Timeout = Timeout.InfiniteTimeSpan;

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(60));
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("连接超时（60 秒未收到响应）");
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1;
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, true);
            var buffer = new byte[81920];
            long received = 0;
            var lastReport = DateTime.UtcNow;
            while (true)
            {
                int read;
                using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idleCts.CancelAfter(TimeSpan.FromSeconds(90));
                    try
                    {
                        read = await input.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException($"下载中断（90 秒无数据，已收到 {received / 1048576.0:F1} MB）");
                    }
                }
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;
                if (DateTime.UtcNow - lastReport < TimeSpan.FromMilliseconds(150)) continue;
                lastReport = DateTime.UtcNow;
                progress?.Report(new InstallProgress
                {
                    Message = prefix + $"下载中 {received / 1048576.0:F1} MB" +
                              (total > 0 ? $" / {total / 1048576.0:F1} MB" : ""),
                    Percent = total > 0 ? percentBase + received * percentSpan / total : noLengthPercent
                });
            }

            if (total > 0 && received != total)
                throw new IOException($"下载不完整：{received}/{total} 字节");
        }
    }

    /// <summary>计算 Git blob 的 SHA1，可直接与 Gitee contents API 返回的 sha 字段比对。</summary>
    public static async Task<string> GitBlobSha1Async(string file, CancellationToken ct = default)
    {
        var length = new FileInfo(file).Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes("blob " + length.ToString(CultureInfo.InvariantCulture) + "\0"));
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var buffer = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            hash.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// 更新用的 HttpClient。系统配了 HTTP 代理时，访问 127.0.0.1 / localhost 的清单和安装包
    /// 必须绕开代理，否则会被代理隧道拦掉（内网更新源同理）。
    /// </summary>
    private static HttpClient CreateClient(string url)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = !IsLoopback(url)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
        // Gitee raw CDN 的 HTTP/2 连接偶尔会把流中途重置，表现为
        // HttpIOException: The response ended prematurely. (ResponseEnded)，整次更新直接失败。
        // 固定走 HTTP/1.1（与匿名下载校验脚本一致）后分片下载稳定得多。
        client.DefaultRequestVersion = HttpVersion.Version11;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyPanel/" + CurrentVersion.ToString(3));
        return client;
    }

    private static bool IsLoopback(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private static bool IsLocal(string location) =>
        location.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
        (location.Length > 1 && location[1] == ':') || location.StartsWith('\\') || location.StartsWith('/');

    private static string LocalPath(string location) =>
        location.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            ? new Uri(location).LocalPath
            : location;

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { /* 占用时留给下次覆盖 */ }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* 占用时留给下次覆盖 */ }
    }

    /// <summary>把 "v1.4.0" / "1.4" / "1.4.0-beta2" 统一成可比较的 Version。</summary>
    public static Version? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        var cut = text.IndexOfAny(['-', '+', ' ']);
        if (cut > 0) text = text[..cut];
        return Version.TryParse(text, out var version) ? version : null;
    }
}
