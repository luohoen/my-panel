using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyPanel.Core.Infrastructure;

namespace MyPanel.Core.Engine;

/// <summary>
/// MCP（Model Context Protocol）stdio 服务器：agent 通过 stdin 发 JSON-RPC，stdout 收响应。
/// 任何支持 MCP 的 agent（WorkBuddy / Cursor / Copilot / opencode / Codex / Claude Code 等）
/// 只要在配置里登记本程序为 stdio server，就能自动发现并调用全部面板能力。
/// </summary>
public static class AgentMcpServer
{
    private const string ProtocolVersion = "2024-11-05";

    public static async Task RunAsync(PanelPaths paths, CancellationToken ct = default)
    {
        using var client = new AgentClient(paths);
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        var output = Console.OpenStandardOutput();

        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonObject response;
            try
            {
                var req = JsonNode.Parse(line) as JsonObject;
                var id = req?["id"]?.DeepClone();
                var method = req?["method"]?.GetValue<string>() ?? "";
                var isNotification = id is null;

                JsonObject result = method switch
                {
                    "initialize" => new JsonObject
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "mypanel",
                            ["version"] = AppInfo.VersionText
                        }
                    },
                    "notifications/initialized" => new JsonObject(),
                    "ping" => new JsonObject(),
                    "tools/list" => ToolList(),
                    "tools/call" => await ToolCallAsync(client, req?["params"] as JsonObject).ConfigureAwait(false),
                    _ => throw new InvalidOperationException($"未知方法：{method}")
                };

                if (isNotification) continue;
                response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
            }
            catch (Exception ex)
            {
                var reqId = JsonNode.Parse(line) is JsonObject o ? o["id"]?.DeepClone() : null;
                response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = reqId,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32603,
                        ["message"] = ex.Message
                    }
                };
            }

            var bytes = Encoding.UTF8.GetBytes(response.ToJsonString(AgentJson.Options) + "\n");
            await output.WriteAsync(bytes, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static JsonObject ToolList()
    {
        var tools = new JsonArray();
        foreach (var tool in AgentCommands.Tools)
        {
            tools.Add(new JsonObject
            {
                ["name"] = "mypanel_" + tool.Name,
                ["description"] = tool.Description +
                    (tool.Destructive ? "（破坏性操作：会要求 confirm=true）" : ""),
                ["inputSchema"] = tool.Schema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = !tool.Destructive && tool.Name.EndsWith("list") ||
                                       tool.Name is "status" or "runtime_versions" or "check_updates",
                    ["destructiveHint"] = tool.Destructive
                }
            });
        }
        return new JsonObject { ["tools"] = tools };
    }

    private static async Task<JsonObject> ToolCallAsync(AgentClient client, JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? "";
        var args = parameters?["arguments"] as JsonObject ?? new JsonObject();
        if (name.StartsWith("mypanel_", StringComparison.OrdinalIgnoreCase))
            name = name["mypanel_".Length..];

        if (AgentCommands.Tools.All(t => t.Name != name))
            return ErrorResult($"未知工具：{name}");

        var result = await client.CallAsync(name, args).ConfigureAwait(false);
        var ok = result["ok"]?.GetValue<bool>() ?? false;
        var message = result["message"]?.GetValue<string>() ?? "";
        // 直接 ToJsonString 读已有父节点的 data 会抛「node already has a parent」，
        // 用 DeepClone 取出独立副本再序列化
        var content = result["data"] is { } data
            ? message + "\n" + data.DeepClone().ToJsonString(new JsonSerializerOptions { WriteIndented = true })
            : message;
        return new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = content } },
            ["isError"] = !ok
        };
    }

    private static JsonObject ErrorResult(string message) => new()
    {
        ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = message } },
        ["isError"] = true
    };
}

/// <summary>
/// 命令行入口：mypanel &lt;命令&gt; [参数]，供不支持 MCP 但能执行 shell 的 agent 使用。
/// 输出 JSON（--json），也支持人类可读摘要（默认）。
/// </summary>
public static class AgentCli
{
    public static async Task<int> RunAsync(PanelPaths paths, string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintHelp();
            return 0;
        }

        var jsonMode = args.Contains("--json");
        var positional = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
        if (positional.Length == 0) { PrintHelp(); return 1; }

        var command = MapCommand(positional[0]);
        if (command is null) { Console.Error.WriteLine($"未知命令：{positional[0]}，用 mypanel --help 查看帮助"); return 1; }

        var parameters = new JsonObject();
        var rest = positional.Skip(1).ToArray();

        void Set(int index, string key)
        {
            if (index < rest.Length) parameters[key] = rest[index];
        }

        switch (command)
        {
            case "site_start": Set(0, "site"); break;
            case "site_stop": Set(0, "site"); break;
            case "site_delete":
                Set(0, "site");
                parameters["confirm"] = HasFlag(args, "yes") || HasFlag(args, "force");
                break;
            case "site_create":
                Set(0, "name"); Set(1, "kind"); Set(2, "domain"); Set(3, "runtimeVersion");
                break;
            case "service_start":
            case "service_stop":
            case "runtime_versions":
                Set(0, "kind"); break;
            case "stop_all":
                parameters["confirm"] = HasFlag(args, "yes") || HasFlag(args, "force");
                break;
            case "runtime_install": Set(0, "kind"); Set(1, "version"); break;
            case "runtime_set_default": Set(0, "kind"); Set(1, "version"); break;
            case "runtime_update": Set(0, "kind"); Set(1, "version"); break;
            case "runtime_remove":
                Set(0, "kind"); Set(1, "version");
                parameters["confirm"] = HasFlag(args, "yes") || HasFlag(args, "force");
                break;
        }

        try
        {
            using var client = new AgentClient(paths);
            var result = await client.CallAsync(command, parameters).ConfigureAwait(false);
            if (jsonMode)
            {
                Console.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                var ok = result["ok"]?.GetValue<bool>() ?? false;
                var message = result["message"]?.GetValue<string>() ?? "";
                Console.WriteLine((ok ? "✓ " : "✗ ") + message);
                if (result["data"] is not null)
                    Console.WriteLine(result["data"]!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            return result["ok"]?.GetValue<bool>() == true ? 0 : 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("调用失败：" + ex.Message);
            return 1;
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => a is "--yes" or "--force" or "-y" || a == "--" + flag);

    private static string? MapCommand(string input) => input.ToLowerInvariant() switch
    {
        "status" or "st" => "status",
        "sites" or "site-list" => "site_list",
        "runtimes" or "runtime-list" => "runtime_list",
        "services" or "service-list" => "service_list",
        "versions" => "runtime_versions",
        "site-start" or "site_start" => "site_start",
        "site-stop" or "site_stop" => "site_stop",
        "site-create" or "site_create" => "site_create",
        "site-delete" or "site_delete" => "site_delete",
        "service-start" or "service_start" => "service_start",
        "service-stop" or "service_stop" => "service_stop",
        "start-all" or "start_all" => "start_all",
        "stop-all" or "stop_all" => "stop_all",
        "runtime-install" or "runtime_install" => "runtime_install",
        "runtime-default" or "runtime_set_default" => "runtime_set_default",
        "runtime-update" or "runtime_update" => "runtime_update",
        "runtime-remove" or "runtime_remove" => "runtime_remove",
        "check-updates" or "check_updates" => "check_updates",
        _ => null
    };

    private static void PrintHelp()
    {
        Console.WriteLine("MyPanel 执行服务 CLI — 用法：mypanel <命令> [参数] [--json]");
        Console.WriteLine();
        Console.WriteLine("  status                          查看面板状态");
        Console.WriteLine("  sites | runtimes | services     列出站点 / 运行时 / 服务");
        Console.WriteLine("  versions <kind>                 查询可安装版本");
        Console.WriteLine("  site-start <名称|ID>            启动站点");
        Console.WriteLine("  site-stop <名称|ID>             停止站点");
        Console.WriteLine("  site-create <名称> <类型> [域名] [版本]");
        Console.WriteLine("  site-delete <名称|ID> --yes     删除站点（需确认）");
        Console.WriteLine("  service-start|stop <kind>       启停基础服务（nginx/redis/mysql/postgresql）");
        Console.WriteLine("  start-all | stop-all [--yes]    一键启停（停止需确认）");
        Console.WriteLine("  runtime-install <kind> <版本>   安装运行时");
        Console.WriteLine("  runtime-default <kind> <版本>   设为默认版本");
        Console.WriteLine("  runtime-update <kind> <版本>    更新到同线最新版（删旧版、迁站点、同步包）");
        Console.WriteLine("  runtime-remove <kind> <版本> --yes  删除运行时（需确认）");
        Console.WriteLine("  check-updates                   检查所有运行时更新");
        Console.WriteLine();
        Console.WriteLine("MCP 模式：mypanel mcp（由 agent 通过配置自动拉起，无需手动运行）");
    }
}
