using System.Text;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>根据站点定义生成 nginx.conf 与每个站点的 vhost，并在运行中触发 reload。</summary>
/// <remarks>
/// XAML/C# 插值原始字符串统一使用 $$"""，因此 nginx 配置里的 { } 是普通文本，
/// 只有 {{表达式}} 才是插值。
/// </remarks>
public sealed class NginxConfigWriter
{
    private readonly PanelPaths _paths;
    private readonly PanelConfig _cfg;

    public NginxConfigWriter(PanelPaths paths, PanelConfig cfg)
    {
        _paths = paths;
        _cfg = cfg;
    }

    public void GenerateAll()
    {
        _paths.Ensure();
        Directory.CreateDirectory(Path.Combine(_paths.NginxDir, "logs"));
        WriteMimeTypes();
        WriteFastCgiParams();
        WriteMainConf();

        foreach (var file in Directory.EnumerateFiles(_paths.VhostDir, "*.conf"))
        {
            try { File.Delete(file); } catch { }
        }

        // 先落盘每个站点的伪静态规则文件，vhost 才能 include 到实际存在的文件
        SyncRewriteFiles();

        var sites = _cfg.Sites.Where(s => s.Enabled).ToList();
        if (sites.Count == 0)
        {
            Scaffold.EnsureDefaultSite(_paths);
            WriteVhost("00-welcome.conf", BuildWelcomeServer());
        }
        else
        {
            for (var i = 0; i < sites.Count; i++)
                WriteVhost($"{i + 1:00}-{PanelPaths.Sanitize(sites[i].Id)}.conf", BuildServer(sites[i], i == 0));
        }
        PanelLog.Info($"Generated {Math.Max(1, sites.Count)} nginx virtual host(s) on port {_cfg.HttpPort}");
    }

    private void WriteVhost(string name, string content) =>
        File.WriteAllText(Path.Combine(_paths.VhostDir, name), content, new UTF8Encoding(false));

    /// <summary>
    /// 按站点同步 conf/rewrites/&lt;站点ID&gt;.conf：
    /// 预设每次重建（切换预设立即生效），custom 保留磁盘上用户用记事本改过的内容；
    /// 顺手清掉已删除站点留下的孤儿规则文件。这里不区分站点类型，以后新增类型同样适用。
    /// </summary>
    private void SyncRewriteFiles()
    {
        Directory.CreateDirectory(_paths.RewriteDir);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var site in _cfg.Sites)
        {
            var file = _paths.RewriteFile(site.Id);
            if (!RewritePresets.NeedsInclude(site.RewritePreset))
            {
                TryDelete(file);
                continue;
            }
            keep.Add(file);
            if (RewritePresets.Normalize(site.RewritePreset) == RewritePresets.CustomKey && File.Exists(file))
            {
                try
                {
                    var text = File.ReadAllText(file);
                    if (RewritePresets.IsBuiltinRules(text))
                    {
                        // 还是上一次预设 / 模板生成的内容：说明用户没改过，按当前站点配置重建
                        File.WriteAllText(file, RewritePresets.RulesFor(site), new UTF8Encoding(false));
                    }
                    else
                    {
                        // 自定义规则文件本身是唯一真相：采纳外部记事本修改并同步回配置做备份
                        site.RewriteRules = text;
                    }
                }
                catch (Exception ex) { PanelLog.Warn($"Failed to sync rewrite rules ({site.Name}): {ex.Message}"); }
                continue;
            }
            try { File.WriteAllText(file, RewritePresets.RulesFor(site), new UTF8Encoding(false)); }
            catch (Exception ex) { PanelLog.Warn($"Failed to write rewrite rules ({site.Name}): {ex.Message}"); }
        }
        foreach (var file in Directory.EnumerateFiles(_paths.RewriteDir, "*.conf"))
            if (!keep.Contains(file)) TryDelete(file);
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }

    private void WriteMainConf()
    {
        var p = _paths;
        var pidFile = Path.Combine(p.NginxDir, "logs", "nginx.pid");
        // nginx 的相对 include 相对于「主配置文件所在目录」；temp 路径统一用绝对路径更稳妥
        var clientBody = PanelPaths.N(Path.Combine(p.NginxTempDir, "client_body"));
        var proxyTemp = PanelPaths.N(Path.Combine(p.NginxTempDir, "proxy"));
        var fastCgiTemp = PanelPaths.N(Path.Combine(p.NginxTempDir, "fastcgi"));
        var uwsgiTemp = PanelPaths.N(Path.Combine(p.NginxTempDir, "uwsgi"));
        var scgiTemp = PanelPaths.N(Path.Combine(p.NginxTempDir, "scgi"));
        var conf = $$"""
# 由 MyPanel 自动生成，请勿手工修改（面板重启会覆盖）
worker_processes  auto;
error_log  "{{PanelPaths.N(p.NginxErrorLog)}}"  warn;
pid        "{{PanelPaths.N(pidFile)}}";

events {
    worker_connections  1024;
}

http {
    include        mime.types;
    default_type   application/octet-stream;

    log_format  main  '$remote_addr - $remote_user [$time_local] "$request" '
                      '$status $body_bytes_sent "$http_referer" "$http_user_agent"';
    access_log  "{{PanelPaths.N(p.NginxAccessLog)}}"  main;

    sendfile        on;
    tcp_nopush      on;
    keepalive_timeout  65;
    client_max_body_size  128m;
    server_names_hash_bucket_size  128;

    client_body_temp_path  "{{clientBody}}";
    proxy_temp_path        "{{proxyTemp}}";
    fastcgi_temp_path      "{{fastCgiTemp}}";
    uwsgi_temp_path        "{{uwsgiTemp}}";
    scgi_temp_path         "{{scgiTemp}}";

    gzip  on;
    gzip_types  text/plain text/css application/json application/javascript text/xml application/xml image/svg+xml;

    include  vhosts/*.conf;
}
""";
        File.WriteAllText(p.NginxMainConf, conf, new UTF8Encoding(false));
    }

    private void WriteMimeTypes()
    {
        const string mime = """
types {
    text/html                             html htm shtml;
    text/css                              css;
    text/xml                              xml;
    text/plain                            txt md;
    image/gif                             gif;
    image/jpeg                            jpeg jpg;
    image/png                             png;
    image/webp                            webp;
    image/svg+xml                         svg svgz;
    image/x-icon                          ico;
    application/javascript                js mjs;
    application/json                      json map;
    application/pdf                       pdf;
    application/zip                       zip;
    application/font-woff                 woff;
    application/font-woff2                woff2;
    application/octet-stream              bin exe dll;
    audio/mpeg                            mp3;
    video/mp4                             mp4;
}
""";
        File.WriteAllText(_paths.NginxMimeTypes, mime, new UTF8Encoding(false));
    }

    private void WriteFastCgiParams()
    {
        const string content = """
fastcgi_param  QUERY_STRING       $query_string;
fastcgi_param  REQUEST_METHOD     $request_method;
fastcgi_param  CONTENT_TYPE       $content_type;
fastcgi_param  CONTENT_LENGTH     $content_length;
fastcgi_param  SCRIPT_NAME        $fastcgi_script_name;
fastcgi_param  REQUEST_URI        $request_uri;
fastcgi_param  DOCUMENT_URI       $document_uri;
fastcgi_param  DOCUMENT_ROOT      $document_root;
fastcgi_param  SERVER_PROTOCOL    $server_protocol;
fastcgi_param  REQUEST_SCHEME     $scheme;
fastcgi_param  HTTPS              $https if_not_empty;
fastcgi_param  GATEWAY_INTERFACE  CGI/1.1;
fastcgi_param  SERVER_SOFTWARE    nginx/$nginx_version;
fastcgi_param  REMOTE_ADDR        $remote_addr;
fastcgi_param  REMOTE_PORT        $remote_port;
fastcgi_param  SERVER_ADDR        $server_addr;
fastcgi_param  SERVER_PORT        $server_port;
fastcgi_param  SERVER_NAME        $server_name;
fastcgi_param  REDIRECT_STATUS    200;
""";
        File.WriteAllText(_paths.NginxFastCgiParams, content, new UTF8Encoding(false));
    }

    private string BuildServer(SiteDefinition site, bool isDefault)
    {
        var port = _cfg.HttpPort;
        var listen = $"listen {port}{(isDefault ? " default_server" : "")};";
        // 多个站点用了同一个域名时，Nginx 只会把请求交给第一个 server。
        // 给这些站点各加一个专属端口，面板「打开」走这个端口就能直达对应站点。
        if (site.AccessPort > 0 && site.AccessPort != port)
            listen += $"\n    listen {site.AccessPort} default_server;";
        var names = string.Join(' ', site.DomainList.Select(EscapeServerName));
        var access = PanelPaths.N(_paths.LogFile("site-" + site.Id));
        var header = $$"""
# 站点 {{site.Name}} ({{KindText.Site(site.Kind)}}) —— MyPanel 自动生成
server {
    {{listen}}
    server_name  {{names}};
    access_log  "{{access}}";
    client_max_body_size  128m;
""";
        // 伪静态：用绝对路径 include 站点自己的规则文件，避免相对 include 的基准目录歧义；
        // 默认 / 不使用预设不写 include，保持各类型内置的 location / 写法。
        var rewrite = RewritePresets.NeedsInclude(site.RewritePreset)
            ? $"        include  \"{PanelPaths.N(_paths.RewriteFile(site.Id))}\";\n"
            : "";
        var body = site.Kind switch
        {
            SiteKind.Static => BuildStatic(site, rewrite),
            SiteKind.Php => BuildPhp(site, rewrite),
            _ => BuildProxy(site, rewrite)
        };
        return header + body + "\n}\n";
    }

    private static string EscapeServerName(string name)
    {
        var cleaned = name.Trim().Trim('*').Replace("..", ".");
        return string.IsNullOrWhiteSpace(cleaned) ? "localhost" : cleaned;
    }

    private string BuildStatic(SiteDefinition site, string rewrite)
    {
        var root = PanelPaths.N(site.RootPath);
        return $$"""

    root  "{{root}}";
    index  index.html index.htm;
    autoindex  on;

    location / {
{{rewrite}}        try_files  $uri  $uri/  =404;
    }
    location ~ /\.(?!well-known) { deny all; }
""";
    }

    private string BuildPhp(SiteDefinition site, string rewrite)
    {
        var root = PanelPaths.N(site.RootPath);
        // 正常情况下 PanelEngine.NormalizePhpPorts 已经给每个版本分配好独立端口；
        // 兜底也按版本散列，绝不退回公共基准端口（否则所有站点又会挤到默认版本上）
        var cgiPort = site.PhpCgiPort > 0
            ? site.PhpCgiPort
            : PanelEngine.PhpCgiPortFor(_cfg,
                string.IsNullOrWhiteSpace(site.RuntimeVersion) ? "default" : site.RuntimeVersion);
        return $$"""

    root  "{{root}}";
    index  index.php index.html index.htm;

    location / {
{{rewrite}}        try_files  $uri  $uri/  /index.php?$query_string;
    }
    location ~ \.php(.*)$ {
        fastcgi_pass  127.0.0.1:{{cgiPort}};
        fastcgi_index  index.php;
        fastcgi_split_path_info  ^(.+\.php)(.*)$;
        fastcgi_param  SCRIPT_FILENAME  $document_root$fastcgi_script_name;
        fastcgi_param  PATH_INFO        $fastcgi_path_info;
        include        fastcgi_params;
        fastcgi_connect_timeout  10s;
        fastcgi_send_timeout     300s;
        fastcgi_read_timeout     300s;
        fastcgi_buffer_size      64k;
        fastcgi_buffers          16 64k;
        fastcgi_busy_buffers_size 128k;
    }
    location ~ /\.(?!well-known) { deny all; }
""";
    }

    private string BuildProxy(SiteDefinition site, string rewrite)
    {
        var port = site.ListenPort;
        return $$"""

    location / {
{{rewrite}}        proxy_pass  http://127.0.0.1:{{port}};
        proxy_http_version  1.1;
        proxy_set_header  Host               $host;
        proxy_set_header  X-Real-IP         $remote_addr;
        proxy_set_header  X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header  X-Forwarded-Proto $scheme;
        proxy_set_header  Upgrade           $http_upgrade;
        proxy_set_header  Connection        "upgrade";
        proxy_connect_timeout  10s;
        proxy_read_timeout     300s;
        proxy_buffering        off;
    }
    location ~ /\.(?!well-known) { deny all; }
""";
    }

    private string BuildWelcomeServer()
    {
        return $$"""
# MyPanel 欢迎页
server {
    listen {{_cfg.HttpPort}} default_server;
    server_name  localhost;
    root  "{{PanelPaths.N(_paths.WwwSampleDir)}}";
    index  index.html;
    location / { try_files $uri $uri/ =404; }
}
""";
    }
}
