using System.Text.Json;
using System.Text.Json.Nodes;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>
/// agent 可调用的面板能力集合：状态查询 + 站点/服务/运行时的完整读写。
/// 删除等破坏性操作要求 confirm=true，防止 agent 误删站点和运行时。
/// </summary>
public static class AgentCommands
{
    public sealed record Tool(string Name, string Description, bool Destructive, JsonObject Schema);

    private static JsonObject Params(params (string name, string type, string desc)[] fields)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, type, desc) in fields)
        {
            props[name] = new JsonObject { ["type"] = type, ["description"] = desc };
            if (!name.StartsWith("confirm", StringComparison.OrdinalIgnoreCase)) required.Add(name);
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = required
        };
    }

    /// <summary>对外暴露的工具清单，MCP tools/list 直接用它生成。</summary>
    public static readonly IReadOnlyList<Tool> Tools =
    [
        new("status", "查看 MyPanel 状态：版本、数据目录、服务与站点运行情况、已装运行时数量", false,
            Params()),
        new("site_list", "列出所有站点：名称、类型、域名、访问地址、绑定运行时版本、运行状态", false,
            Params()),
        new("runtime_list", "列出已安装的运行时与工具：类型、版本、是否默认版本", false,
            Params()),
        new("service_list", "列出 Nginx / Redis / MySQL / PostgreSQL 的运行状态与端口", false,
            Params()),
        new("runtime_versions", "查询某个运行时可选的在线版本列表（用于安装或更新前确认版本号）", false,
            Params(("kind", "string", "运行时类型：php/python/nodejs/go/java/nginx/redis/mysql/postgresql/rust/vscode/composer/maven/git"))),
        new("site_start", "启动一个站点（按站点 ID 或名称匹配）", false,
            Params(("site", "string", "站点 ID 或站点名称"))),
        new("site_stop", "停止一个站点", false,
            Params(("site", "string", "站点 ID 或站点名称"))),
        new("site_create", "新建站点：自动创建目录与可运行示例项目并生成 Nginx 配置", false,
            Params(("name", "string", "站点名称"),
                   ("kind", "string", "站点类型：static/php/python/nodejs/go/java"),
                   ("domain", "string", "访问域名，多个用空格分隔，默认 localhost"),
                   ("runtimeVersion", "string", "绑定的运行时版本，留空用默认版本"))),
        new("site_delete", "删除站点及其目录和 Nginx 配置（不可恢复），需 confirm=true", true,
            Params(("site", "string", "站点 ID 或站点名称"),
                   ("confirm", "boolean", "必须为 true 才会真正删除"))),
        new("service_start", "启动一个基础服务（nginx/redis/mysql/postgresql）", false,
            Params(("kind", "string", "服务类型：nginx/redis/mysql/postgresql"))),
        new("service_stop", "停止一个基础服务", false,
            Params(("kind", "string", "服务类型：nginx/redis/mysql/postgresql"))),
        new("start_all", "一键启动：拉起全部已安装服务与已启用站点", false, Params()),
        new("stop_all", "一键停止：停止全部站点与服务（会中断网站访问），需 confirm=true", true,
            Params(("confirm", "boolean", "必须为 true 才会真正停止"))),
        new("runtime_install", "下载并安装指定类型的运行时/工具（自动接好命令行 PATH）", false,
            Params(("kind", "string", "运行时类型"), ("version", "string", "版本号"))),
        new("runtime_set_default", "把已安装的某个版本设为默认（同步用户与系统 PATH）", false,
            Params(("kind", "string", "运行时类型"), ("version", "string", "版本号"))),
        new("runtime_update", "把某个运行时更新到最新版本：语言/数据库/Web 服务器只做同版本线补丁，工具软件直接升到官方最新版；自动迁移站点、删除旧版、同步包与扩展", false,
            Params(("kind", "string", "运行时类型"), ("version", "string", "当前安装的版本号"))),
        new("runtime_remove", "卸载删除一个已安装的运行时版本（不可恢复），需 confirm=true", true,
            Params(("kind", "string", "运行时类型"), ("version", "string", "版本号"),
                   ("confirm", "boolean", "必须为 true 才会真正删除"))),
        new("check_updates", "检查所有已安装运行时与工具是否有可用更新（工具软件按官方最新版判断）", false, Params())
    ];

    private static JsonObject Ok(string message, object? data = null)
    {
        var obj = new JsonObject { ["ok"] = true, ["message"] = message };
        if (data is not null) obj["data"] = JsonSerializer.SerializeToNode(data, AgentJson.Options);
        return obj;
    }

    private static JsonObject Fail(string message) => new() { ["ok"] = false, ["message"] = message };

    private static string Str(JsonObject p, string key) =>
        p.TryGetPropertyValue(key, out var v) ? v?.GetValue<string>() ?? "" : "";

    private static bool Confirm(JsonObject p) =>
        p.TryGetPropertyValue("confirm", out var v) && v is JsonValue jv && jv.TryGetValue<bool>(out var b) && b;

    public static Task<JsonObject> DispatchAsync(PanelEngine engine, string method, JsonObject p) =>
        method switch
        {
            "status" => Task.FromResult(Status(engine)),
            "site_list" => Task.FromResult(SiteList(engine)),
            "runtime_list" => Task.FromResult(RuntimeList(engine)),
            "service_list" => Task.FromResult(ServiceList(engine)),
            "runtime_versions" => RuntimeVersions(engine, p),
            "site_start" => SiteStart(engine, p),
            "site_stop" => Task.FromResult(SiteStop(engine, p)),
            "site_create" => Task.FromResult(SiteCreate(engine, p)),
            "site_delete" => SiteDelete(engine, p),
            "service_start" => ServiceStart(engine, p),
            "service_stop" => Task.FromResult(ServiceStop(engine, p)),
            "start_all" => StartAll(engine),
            "stop_all" => StopAll(engine, p),
            "runtime_install" => RuntimeInstall(engine, p),
            "runtime_set_default" => Task.FromResult(RuntimeSetDefault(engine, p)),
            "runtime_update" => RuntimeUpdate(engine, p),
            "runtime_remove" => RuntimeRemove(engine, p),
            "check_updates" => CheckUpdates(engine),
            _ => Task.FromResult(Fail($"未知方法：{method}。可用方法见 tools/list。"))
        };

    private static JsonObject Status(PanelEngine engine)
    {
        var data = new
        {
            version = AppInfo.VersionText,
            dataRoot = engine.Paths.Root,
            sites = engine.Config.Sites.Count,
            runningSites = engine.Config.Sites.Count(s => engine.SiteState(s) == RunState.Running),
            runtimes = engine.Config.Runtimes.Count,
            services = engine.Config.Services.Select(s => new
            {
                kind = s.Kind.ToString(),
                port = s.Port,
                state = engine.ServiceState(s.Kind).ToString()
            }).ToList()
        };
        return Ok("MyPanel 执行服务正常", data);
    }

    private static JsonObject SiteList(PanelEngine engine)
    {
        var list = engine.Config.Sites.Select(s => new
        {
            id = s.Id,
            name = s.Name,
            kind = s.Kind.ToString(),
            domains = s.Domains,
            url = engine.PreviewUrl(s),
            runtimeVersion = s.RuntimeVersion,
            enabled = s.Enabled,
            state = engine.SiteState(s).ToString()
        }).ToList();
        return Ok($"共 {list.Count} 个站点", list);
    }

    private static JsonObject RuntimeList(PanelEngine engine)
    {
        var list = engine.Config.Runtimes.Select(r => new
        {
            kind = r.Kind.ToString(),
            version = r.Version,
            name = r.DisplayName,
            isDefault = engine.Runtimes.IsPathVersion(r),
            imported = r.Imported
        }).ToList();
        return Ok($"共 {list.Count} 个已安装运行时", list);
    }

    private static JsonObject ServiceList(PanelEngine engine)
    {
        var list = engine.Config.Services.Select(s => new
        {
            kind = s.Kind.ToString(),
            port = s.Port,
            bind = s.BindAddress,
            state = engine.ServiceState(s.Kind).ToString()
        }).ToList();
        return Ok($"共 {list.Count} 个基础服务", list);
    }

    private static async Task<JsonObject> RuntimeVersions(PanelEngine engine, JsonObject p)
    {
        if (!TryParseKind(Str(p, "kind"), out var kind))
            return Fail("kind 无效：" + Str(p, "kind"));
        try
        {
            var versions = await MyPanel.Core.Models.RuntimeCatalog.FetchVersionsAsync(kind).ConfigureAwait(false);
            return Ok($"{kind} 可选 {versions.Count} 个版本", versions);
        }
        catch (Exception ex) { return Fail("获取版本列表失败：" + ex.Message); }
    }

    private static SiteDefinition? FindSite(PanelEngine engine, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return engine.Config.Sites.FirstOrDefault(s =>
            string.Equals(s.Id, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<JsonObject> SiteStart(PanelEngine engine, JsonObject p)
    {
        var site = FindSite(engine, Str(p, "site"));
        if (site is null) return Fail("未找到站点：" + Str(p, "site"));
        var ok = await engine.StartSiteAsync(site).ConfigureAwait(false);
        return ok ? Ok($"站点「{site.Name}」已启动：{engine.PreviewUrl(site)}")
                  : Fail($"站点「{site.Name}」启动失败：{engine.LastError}");
    }

    private static JsonObject SiteStop(PanelEngine engine, JsonObject p)
    {
        var site = FindSite(engine, Str(p, "site"));
        if (site is null) return Fail("未找到站点：" + Str(p, "site"));
        engine.StopSiteAsync(site).GetAwaiter().GetResult();
        return Ok($"站点「{site.Name}」已停止");
    }

    private static JsonObject SiteCreate(PanelEngine engine, JsonObject p)
    {
        var name = Str(p, "name");
        if (string.IsNullOrWhiteSpace(name)) return Fail("name 不能为空");
        var kindText = Str(p, "kind");
        if (!Enum.TryParse<SiteKind>(kindText, true, out var kind))
            return Fail("kind 无效：" + kindText);
        var site = new SiteDefinition
        {
            Name = name,
            Kind = kind,
            Domains = string.IsNullOrWhiteSpace(Str(p, "domain")) ? "localhost" : Str(p, "domain"),
            RuntimeVersion = Str(p, "runtimeVersion")
        };
        engine.AddSite(site);
        return Ok($"站点「{name}」已创建：{engine.PreviewUrl(site)}", new { id = site.Id });
    }

    private static async Task<JsonObject> SiteDelete(PanelEngine engine, JsonObject p)
    {
        var site = FindSite(engine, Str(p, "site"));
        if (site is null) return Fail("未找到站点：" + Str(p, "site"));
        if (!Confirm(p)) return Fail($"确认删除站点「{site.Name}」请传 confirm=true");
        await engine.DeleteSiteAsync(site).ConfigureAwait(false);
        return Ok($"站点「{site.Name}」已删除");
    }

    private static async Task<JsonObject> ServiceStart(PanelEngine engine, JsonObject p)
    {
        if (!TryParseService(Str(p, "kind"), out var kind))
            return Fail("kind 无效：" + Str(p, "kind"));
        var ok = await engine.StartServiceAsync(kind).ConfigureAwait(false);
        return ok ? Ok($"{kind} 已启动") : Fail($"{kind} 启动失败：{engine.LastError}");
    }

    private static JsonObject ServiceStop(PanelEngine engine, JsonObject p)
    {
        if (!TryParseService(Str(p, "kind"), out var kind))
            return Fail("kind 无效：" + Str(p, "kind"));
        engine.StopServiceAsync(kind).GetAwaiter().GetResult();
        return Ok($"{kind} 已停止");
    }

    private static async Task<JsonObject> StartAll(PanelEngine engine)
    {
        await engine.StartAllAsync().ConfigureAwait(false);
        return Ok("已执行一键启动");
    }

    private static async Task<JsonObject> StopAll(PanelEngine engine, JsonObject p)
    {
        if (!Confirm(p)) return Fail("确认一键停止（会中断所有网站访问）请传 confirm=true");
        await engine.StopAllAsync().ConfigureAwait(false);
        return Ok("已执行一键停止");
    }

    private static async Task<JsonObject> RuntimeInstall(PanelEngine engine, JsonObject p)
    {
        if (!TryParseKind(Str(p, "kind"), out var kind))
            return Fail("kind 无效：" + Str(p, "kind"));
        var version = Str(p, "version");
        if (string.IsNullOrWhiteSpace(version)) return Fail("version 不能为空");
        try
        {
            var progress = new Progress<InstallProgress>();
            var installed = await engine.Runtimes.InstallAsync(kind, version, null, progress).ConfigureAwait(false);
            return Ok($"{installed.DisplayName} 安装完成", new { kind = kind.ToString(), version = installed.Version });
        }
        catch (Exception ex) { return Fail("安装失败：" + ex.Message); }
    }

    private static JsonObject RuntimeSetDefault(PanelEngine engine, JsonObject p)
    {
        if (!TryParseKind(Str(p, "kind"), out var kind))
            return Fail("kind 无效：" + Str(p, "kind"));
        var version = Str(p, "version");
        var instance = engine.Config.Runtimes.FirstOrDefault(r =>
            r.Kind == kind && string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase));
        if (instance is null) return Fail($"未安装 {kind} {version}");
        var result = engine.Runtimes.SetDefaultVersion(instance);
        var summary = result.MachineMessage ?? "";
        return result.UserOk ? Ok($"已设为默认：{instance.DisplayName}{summary}")
                             : Fail("设置默认失败：" + summary);
    }

    private static async Task<JsonObject> RuntimeUpdate(PanelEngine engine, JsonObject p)
    {
        if (!TryParseKind(Str(p, "kind"), out var kind))
            return Fail("kind 无效：" + Str(p, "kind"));
        var version = Str(p, "version");
        var instance = engine.Config.Runtimes.FirstOrDefault(r =>
            r.Kind == kind && string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase));
        if (instance is null) return Fail($"未安装 {kind} {version}");
        try
        {
            var info = await engine.Runtimes.CheckUpdateAsync(instance).ConfigureAwait(false);
            var isTool = RuntimeCatalog.Get(kind).Category == RuntimeCategory.Tool;
            if (!info.HasUpdate)
                return Ok(isTool ? $"{instance.DisplayName} 已是最新版本" : $"{instance.DisplayName} 已是同版本线最新版");
            var installed = await engine.UpdateRuntimeReplacingOldAsync(instance, info.LatestVersion!).ConfigureAwait(false);
            var msg = $"已更新到 {installed.DisplayName}，旧版本已删除";
            if (!string.IsNullOrWhiteSpace(engine.LastPackageSyncMessage))
                msg += "；" + engine.LastPackageSyncMessage;
            return Ok(msg, new { kind = kind.ToString(), version = installed.Version });
        }
        catch (Exception ex) { return Fail("更新失败：" + ex.Message); }
    }

    private static async Task<JsonObject> RuntimeRemove(PanelEngine engine, JsonObject p)
    {
        if (!TryParseKind(Str(p, "kind"), out var kind))
            return Fail("kind 无效：" + Str(p, "kind"));
        var version = Str(p, "version");
        var instance = engine.Config.Runtimes.FirstOrDefault(r =>
            r.Kind == kind && string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase));
        if (instance is null) return Fail($"未安装 {kind} {version}");
        if (!Confirm(p)) return Fail($"确认删除 {instance.DisplayName} 请传 confirm=true");
        var result = await engine.RemoveRuntimeAsync(instance).ConfigureAwait(false);
        return result.Ok ? Ok($"已删除 {instance.DisplayName}") : Fail("删除失败：" + result.Message);
    }

    private static async Task<JsonObject> CheckUpdates(PanelEngine engine)
    {
        try
        {
            var updates = await engine.Runtimes.CheckUpdatesAsync().ConfigureAwait(false);
            var list = updates.Where(u => u.HasUpdate).Select(u => new
            {
                kind = u.Kind.ToString(),
                current = u.InstalledVersion,
                target = u.LatestVersion
            }).ToList();
            return Ok($"发现 {list.Count} 个可更新项", list);
        }
        catch (Exception ex) { return Fail("检查更新失败：" + ex.Message); }
    }

    private static bool TryParseKind(string text, out RuntimeKind kind)
    {
        if (Enum.TryParse(text, true, out kind)) return true;
        kind = text.ToLowerInvariant() switch
        {
            "node" => RuntimeKind.NodeJs,
            "php" => RuntimeKind.Php,
            "python" => RuntimeKind.Python,
            "go" => RuntimeKind.Go,
            "java" => RuntimeKind.Java,
            "mysql" => RuntimeKind.MySql,
            "postgresql" or "postgres" => RuntimeKind.PostgreSql,
            "vscode" => RuntimeKind.VsCode,
            "nodejs" => RuntimeKind.NodeJs,
            "dotnet" or ".net" or "net" => RuntimeKind.DotNet,
            "ruby" => RuntimeKind.Ruby,
            "apache" or "httpd" => RuntimeKind.Apache,
            "caddy" => RuntimeKind.Caddy,
            "tomcat" => RuntimeKind.Tomcat,
            "mongodb" or "mongo" => RuntimeKind.MongoDB,
            "mariadb" => RuntimeKind.MariaDB,
            "sqlserver" or "mssql" or "sql" => RuntimeKind.SqlServer,
            "oracle" => RuntimeKind.Oracle,
            "cloudflared" or "cloudflare" or "cloudflare-tunnel" => RuntimeKind.Cloudflared,
            _ => default
        };
        return Enum.IsDefined(kind);
    }

    private static bool TryParseService(string text, out ServiceKind kind)
    {
        if (Enum.TryParse(text, true, out kind)) return true;
        kind = text.ToLowerInvariant() switch
        {
            "mysql" => ServiceKind.MySql,
            "mariadb" => ServiceKind.MariaDB,
            "mongodb" or "mongo" => ServiceKind.MongoDB,
            "postgresql" or "postgres" => ServiceKind.PostgreSql,
            "sqlserver" or "mssql" or "sql" => ServiceKind.SqlServer,
            "oracle" => ServiceKind.Oracle,
            _ => default
        };
        return Enum.IsDefined(kind);
    }
}
