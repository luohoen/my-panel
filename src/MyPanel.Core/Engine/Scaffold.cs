using System.Text;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>新建站点时生成可直接运行的示例项目，以及各语言的内置启动命令模板。</summary>
public static class Scaffold
{
    public static string DefaultRoot(PanelPaths paths, string name) =>
        Path.Combine(paths.WwwDir, PanelPaths.Sanitize(name));

    public static string DefaultCommand(SiteKind kind) => kind switch
    {
        SiteKind.Python => "{exe} \"server.py\"",
        SiteKind.NodeJs => "{exe} \"{entry}\"",
        SiteKind.Go => "{exe} run .",
        SiteKind.Java => "{exe} \"Server.java\"",
        _ => ""
    };

    public static string DefaultEntry(SiteKind kind) => kind switch
    {
        SiteKind.NodeJs => "app.js",
        SiteKind.Python => "server.py",
        SiteKind.Go => "main.go",
        SiteKind.Java => "Server.java",
        SiteKind.Php => "index.php",
        _ => "index.html"
    };

    public static void EnsureDefaultSite(PanelPaths paths)
    {
        Directory.CreateDirectory(paths.WwwSampleDir);
        var index = Path.Combine(paths.WwwSampleDir, "index.html");
        if (File.Exists(index)) return;
        File.WriteAllText(index, WelcomeHtml, new UTF8Encoding(false));
    }

    public static void CreateSample(SiteDefinition site)
    {
        Directory.CreateDirectory(site.RootPath);
        var write = (string name, string content) =>
        {
            var path = Path.Combine(site.RootPath, name);
            if (!File.Exists(path)) File.WriteAllText(path, content, new UTF8Encoding(false));
        };

        var title = site.Name;
        switch (site.Kind)
        {
            case SiteKind.Static:
                write("index.html", StaticHtml.Replace("{NAME}", title));
                break;
            case SiteKind.Php:
                write("index.php", PhpIndex.Replace("{NAME}", title));
                break;
            case SiteKind.Python:
                write("server.py", PythonServer.Replace("{NAME}", title));
                write("requirements.txt", "# 在这里声明依赖，例如：flask==3.0.0\n");
                break;
            case SiteKind.NodeJs:
                write(site.EntryPoint.Length > 0 ? site.EntryPoint : "app.js", NodeApp.Replace("{NAME}", title));
                write("package.json", "{\n  \"name\": \"mypanel-site\",\n  \"version\": \"1.0.0\",\n  \"private\": true\n}\n");
                break;
            case SiteKind.Go:
                write("main.go", GoMain.Replace("{NAME}", title));
                write("go.mod", "module mypanel-site\n\ngo 1.21\n");
                break;
            case SiteKind.Java:
                write("Server.java", JavaServer.Replace("{NAME}", title));
                break;
        }
        site.CreatedSample = true;
        PanelLog.Info($"Generated {KindText.SiteEnglish(site.Kind)} sample project: {site.RootPath}");
    }

    /// <summary>创建 PHP 运行目录的 php.ini（基于官方 php.ini-production），并开启常用扩展。</summary>
    public static void EnsurePhpIni(string phpRoot)
    {
        PhpIni.Ensure(phpRoot);
        var ini = PhpIni.PathFor(phpRoot);
        // 已经写过扩展区块就不再改动，避免覆盖用户在「PHP 扩展」里的选择
        if (File.Exists(ini) && File.ReadAllText(ini, Encoding.UTF8).Contains(PhpIni.Begin, StringComparison.Ordinal))
            return;

        var extDir = Path.Combine(phpRoot, "ext");
        var wanted = new (string Dll, bool Zend)[]
        {
            ("php_opcache.dll", true), ("php_mbstring.dll", false), ("php_mysqli.dll", false),
            ("php_pdo_mysql.dll", false), ("php_pdo_pgsql.dll", false), ("php_pgsql.dll", false),
            ("php_openssl.dll", false), ("php_curl.dll", false), ("php_gd.dll", false),
            ("php_fileinfo.dll", false), ("php_zip.dll", false), ("php_intl.dll", false),
            ("php_sockets.dll", false), ("php_sodium.dll", false), ("php_exif.dll", false),
            ("php_pdo_sqlite.dll", false), ("php_sqlite3.dll", false)
        };
        PhpIni.WriteEnabled(phpRoot, wanted.Where(w => File.Exists(Path.Combine(extDir, w.Dll))));
    }

    private const string WelcomeHtml = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><title>MyPanel</title>
<style>body{margin:0;font:15px/1.7 "Segoe UI","Microsoft YaHei",sans-serif;background:#f5f7fb;color:#1f2937;display:grid;place-items:center;min-height:100vh}
.card{background:#fff;padding:48px 56px;border-radius:16px;box-shadow:0 8px 30px rgba(30,64,175,.09);max-width:680px;border:1px solid #e6eaf2}
h1{margin:0 0 8px;font-size:30px;color:#2563eb}.sub{color:#6b7280;margin-bottom:28px}code{background:#f1f5f9;padding:2px 7px;border-radius:5px}
ul{padding-left:20px}li{margin:6px 0}</style></head><body><div class="card">
<h1>MyPanel 已就绪</h1><div class="sub">Nginx 正在正常提供服务。还没有创建任何站点。</div>
<p>在左侧「网站」中新建站点，即可一键托管：</p>
<ul><li>PHP / Python / Node.js / Go / Java 应用</li><li>纯静态网站</li><li>Redis、MySQL、PostgreSQL 数据库服务</li></ul>
<p style="color:#6b7280;font-size:13px">此页面由 MyPanel 自动生成，创建第一个站点后会自动消失。</p>
</div></body></html>
""";

    private const string StaticHtml = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>{NAME}</title>
<style>body{font:16px/1.7 "Segoe UI","Microsoft YaHei",sans-serif;background:#f8fafc;color:#0f172a;display:grid;place-items:center;min-height:100vh}
div{text-align:center}h1{color:#2563eb}code{background:#e2e8f0;padding:3px 8px;border-radius:5px}</style></head>
<body><div><h1>{NAME}</h1><p>静态站点已由 MyPanel + Nginx 托管。</p><p>把文件放到 <code>站点根目录</code> 即可，修改后刷新浏览器生效。</p></div></body></html>
""";

    private const string PhpIndex = """
<?php
// MyPanel PHP 示例页；访问 /info.php 可查看 phpinfo()
?>
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>{NAME}</title>
<style>body{font:16px/1.7 "Segoe UI","Microsoft YaHei",sans-serif;background:#f8fafc;color:#0f172a;display:grid;place-items:center;min-height:100vh}
div{text-align:center}h1{color:#7c3aed}</style></head><body><div>
<h1>{NAME}</h1><p>PHP <?= PHP_VERSION ?> 正在通过 Nginx FastCGI 运行。</p>
<p>MySQL: <?= extension_loaded('mysqli') ? 'mysqli 已启用' : 'mysqli 未启用' ?> ·
Redis: <?= extension_loaded('redis') ? '已启用' : '未启用（需手动放置 php_redis.dll）' ?></p>
<p>把你的 PHP 项目放进站点根目录即可。</p></div></body></html>
""";

    private const string PythonServer = """
# MyPanel Python 示例：仅使用标准库，无需安装依赖
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = int(os.environ.get("PORT", "10000"))
SITE = "{NAME}"

class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        body = f'''<html lang="zh-CN"><meta charset="utf-8"><title>{SITE}</title>
        <body style="font:16px/1.7 'Segoe UI','Microsoft YaHei',sans-serif;background:#f8fafc;display:grid;place-items:center;min-height:90vh">
        <div style="text-align:center"><h1 style="color:#2563eb">{SITE}</h1>
        <p>Python {os.sys.version.split()[0]} 正在由 MyPanel 托管，端口 {PORT}。</p>
        <p>换成 uvicorn / flask / django 时，在站点设置里修改启动命令即可。</p></div>'''.encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, fmt, *args):
        print("[%s] %s" % (self.address_string(), fmt % args), flush=True)

if __name__ == "__main__":
    print(f"MyPanel Python site listening on 127.0.0.1:{PORT}", flush=True)
    ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
""";

    private const string NodeApp = """
// MyPanel Node.js 示例：仅使用内置 http 模块
const http = require('http');
const port = Number(process.env.PORT || 10000);
const site = '{NAME}';

http.createServer((req, res) => {
  const html = `<!doctype html><html lang="zh-CN"><meta charset="utf-8"><title>${site}</title>
  <body style="font:16px/1.7 'Segoe UI','Microsoft YaHei',sans-serif;background:#f8fafc;display:grid;place-items:center;min-height:90vh">
  <div style="text-align:center"><h1 style="color:#16a34a">${site}</h1>
  <p>Node.js ${process.version} 正在由 MyPanel 托管，端口 ${port}。</p>
  <p>换成 Express / Nest / Next 时，在站点设置里修改启动命令即可。</p></div>`;
  res.writeHead(200, {'Content-Type': 'text/html; charset=utf-8'});
  res.end(html);
}).listen(port, '127.0.0.1', () => console.log(`MyPanel Node site listening on 127.0.0.1:${port}`));
""";

    private const string GoMain = """
package main

import (
    "fmt"
    "net/http"
    "os"
)

func main() {
    port := os.Getenv("PORT")
    if port == "" { port = "10000" }
    site := "{NAME}"
    http.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
        w.Header().Set("Content-Type", "text/html; charset=utf-8")
        fmt.Fprintf(w, `<!doctype html><html lang="zh-CN"><meta charset="utf-8"><title>%s</title>
        <body style="font:16px/1.7 'Segoe UI','Microsoft YaHei',sans-serif;background:#f8fafc;display:grid;place-items:center;min-height:90vh">
        <div style="text-align:center"><h1 style="color:#0891b2">%s</h1><p>Go 正在由 MyPanel 托管，端口 %s。</p></div></body></html>`, site, site, port)
    })
    fmt.Println("MyPanel Go site listening on 127.0.0.1:" + port)
    http.ListenAndServe("127.0.0.1:"+port, nil)
}
""";

    private const string JavaServer = """
import com.sun.net.httpserver.HttpServer;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;

// MyPanel Java 示例：JDK 11+ 支持单文件源码直接运行 (java Server.java)
public class Server {
    public static void main(String[] args) throws Exception {
        int port = Integer.parseInt(System.getenv().getOrDefault("PORT", "10000"));
        String site = "{NAME}";
        HttpServer server = HttpServer.create(new InetSocketAddress("127.0.0.1", port), 0);
        server.createContext("/", exchange -> {
            String html = "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>" + site + "</title>"
                + "<body style=\"font:16px/1.7 'Segoe UI','Microsoft YaHei',sans-serif;background:#f8fafc;"
                + "display:grid;place-items:center;min-height:90vh\"><div style=\"text-align:center\">"
                + "<h1 style=\"color:#ea580c\">" + site + "</h1><p>Java " + System.getProperty("java.version")
                + " 正在由 MyPanel 托管，端口 " + port + "。</p></div></body></html>";
            byte[] body = html.getBytes(StandardCharsets.UTF_8);
            exchange.getResponseHeaders().add("Content-Type", "text/html; charset=utf-8");
            exchange.sendResponseHeaders(200, body.length);
            exchange.getResponseBody().write(body);
            exchange.close();
        });
        server.start();
        System.out.println("MyPanel Java site listening on 127.0.0.1:" + port);
    }
}
""";
}
