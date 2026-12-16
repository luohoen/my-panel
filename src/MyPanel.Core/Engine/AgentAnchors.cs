using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyPanel.Core.Engine;

/// <summary>
/// 把 MyPanel 注册为「所有 agent 通用可执行服务」的标准锚点：
///   1) %USERPROFILE%\.mcp.json —— MCP 用户级全局配置，Visual Studio / Copilot / Claude Code /
///      opencode / Codex 等大量工具启动即读；写一次处处生效，不需要逐个 agent 适配。
///   2) %USERPROFILE%\AGENTS.md —— 跨 20+ 工具的开放标准指令文件（Linux Foundation 维护），
///      Codex / opencode / Cursor / Windsurf / Cline / TRAE 等自动读取，告诉 agent 本机用 MyPanel 管环境。
///   3) PATH 里的 mypanel 命令目录 —— 不支持 MCP 的 agent 也能通过 shell 调用。
/// 所有写入都用「托管块」标记包裹：更新时替换、卸载时删除，绝不破坏用户原有内容。
/// </summary>
public static class AgentAnchors
{
    public const string McpServerName = "mypanel";
    private const string BeginMcp = "<!-- MyPanel:MCP:BEGIN -->";
    private const string EndMcp = "<!-- MyPanel:MCP:END -->";
    private const string BeginAgent = "<!-- MyPanel:AGENTS:BEGIN -->";
    private const string EndAgent = "<!-- MyPanel:AGENTS:END -->";

    private static string UserHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string McpConfigPath => Path.Combine(UserHome, ".mcp.json");
    public static string AgentsDocPath => Path.Combine(UserHome, "AGENTS.md");
    public static string CommandDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyPanel", "bin");

    /// <summary>用户级 PATH 里 mypanel 命令目录（用精确路径，安装/更新时追加一次）。</summary>
    public static string CommandPathEntry => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyPanel", "bin");

    /// <summary>
    /// 写入 MCP 全局配置。用户文件里已有的其它 server 完整保留，只替换 mypanel 这一段。
    /// </summary>
    public static string InstallMcpConfig(string agentExe, Action<string> log)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(McpConfigPath)!);
            JsonObject root;
            if (File.Exists(McpConfigPath))
            {
                var text = File.ReadAllText(McpConfigPath);
                root = string.IsNullOrWhiteSpace(text) ? new JsonObject()
                    : JsonNode.Parse(text) as JsonObject ?? new JsonObject();
            }
            else root = new JsonObject();

            var servers = root["mcpServers"] as JsonObject ?? new JsonObject();
            servers[McpServerName] = new JsonObject
            {
                ["command"] = agentExe,
                ["args"] = new JsonArray("mcp"),
                ["description"] = "MyPanel 本地 Web 环境执行服务：站点、运行时、服务、扩展管理"
            };
            root["mcpServers"] = servers;
            File.WriteAllText(McpConfigPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);
            log("Registered MCP: ~/.mcp.json (all MCP-capable agents discover MyPanel)");
            return "ok";
        }
        catch (Exception ex)
        {
            log("Failed to register global MCP config (panel unaffected): " + ex.Message);
            return ex.Message;
        }
    }

    /// <summary>写入 / 替换用户级 AGENTS.md 里的 MyPanel 托管块，不动用户原有内容。</summary>
    public static void InstallAgentsDoc(string mypanelCommand, Action<string> log)
    {
        try
        {
            var block = $"""
            {BeginAgent}
            ## 本机 Web 开发环境（MyPanel）

            这台电脑使用 MyPanel 管理 PHP / Python / Node.js / Go / Java / Rust 运行时、Nginx、数据库和网站。
            涉及环境安装、启停站点、切换版本、装扩展等操作时，优先调用 MyPanel 的 `mypanel` MCP 工具
            或命令行 `{mypanelCommand} <命令>`，不要直接用系统包管理器或手工改 Nginx / hosts / PATH ——
            MyPanel 会统一管理端口、进程、配置同步和默认版本的 PATH，避免冲突。

            常用命令：
            - `{mypanelCommand} status` 查看状态；`sites` / `runtimes` / `services` 列出资源
            - `site-start <名称>` / `site-stop <名称>` 启停站点
            - `runtime-install <kind> <版本>` 安装运行时；`runtime-update <kind> <版本>` 更新（自动迁移站点、删旧版、同步包）
            - 不确定版本号时先用 `versions <kind>` 查询可选项
            {EndAgent}
            """;

            var existing = File.Exists(AgentsDocPath) ? File.ReadAllText(AgentsDocPath) : "";
            var updated = ReplaceBlock(existing, BeginAgent, EndAgent, block);
            File.WriteAllText(AgentsDocPath, updated, Encoding.UTF8);
            log("Wrote AGENTS.md (agents that support this standard learn MyPanel usage)");
        }
        catch (Exception ex)
        {
            log("Failed to write AGENTS.md (panel unaffected): " + ex.Message);
        }
    }

    /// <summary>
    /// 在用户可写目录放一个 mypanel.cmd 包装，并把该目录加入用户 PATH，
    /// 使所有 agent 在 shell 里直接输入 mypanel 就能用（无需管理员权限）。
    /// </summary>
    public static void InstallCommand(string agentExe, Action<string> log)
    {
        try
        {
            Directory.CreateDirectory(CommandDir);
            var cmdPath = Path.Combine(CommandDir, "mypanel.cmd");
            File.WriteAllText(cmdPath, $"@echo off\r\n\"{agentExe}\" %*\r\n", Encoding.ASCII);
            var env = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "";
            var parts = env.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!parts.Any(p => string.Equals(p, CommandDir, StringComparison.OrdinalIgnoreCase)))
            {
                var updated = string.IsNullOrWhiteSpace(env) ? CommandDir : env.TrimEnd(';') + ";" + CommandDir;
                Environment.SetEnvironmentVariable("PATH", updated, EnvironmentVariableTarget.User);
            }
            log("Added mypanel command to user PATH");
        }
        catch (Exception ex)
        {
            log("Failed to register mypanel command (MCP access unaffected): " + ex.Message);
        }
    }

    /// <summary>卸载时移除自己写入的全部锚点，保留用户的其它 MCP server 与 AGENTS.md 内容。</summary>
    public static void UninstallAll(Action<string> log)
    {
        try
        {
            if (File.Exists(McpConfigPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(McpConfigPath)) as JsonObject;
                var servers = root?["mcpServers"] as JsonObject;
                if (servers is not null && servers.Remove(McpServerName))
                {
                    File.WriteAllText(McpConfigPath,
                        root!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                    log("Removed mypanel from global MCP config");
                }
                // 配置里一个 server 都不剩就删掉空文件，避免留下 {}
                var finalRoot = JsonNode.Parse(File.ReadAllText(McpConfigPath)) as JsonObject;
                if (finalRoot?["mcpServers"] is JsonObject { Count: 0 }) File.Delete(McpConfigPath);
            }
        }
        catch (Exception ex) { log("Failed to clean MCP config: " + ex.Message); }

        try
        {
            if (File.Exists(AgentsDocPath))
            {
                var text = File.ReadAllText(AgentsDocPath);
                var updated = ReplaceBlock(text, BeginAgent, EndAgent, "");
                if (string.IsNullOrWhiteSpace(updated)) File.Delete(AgentsDocPath);
                else File.WriteAllText(AgentsDocPath, updated, Encoding.UTF8);
                log("Removed MyPanel block from AGENTS.md");
            }
        }
        catch (Exception ex) { log("Failed to clean AGENTS.md: " + ex.Message); }

        try
        {
            var cmdPath = Path.Combine(CommandDir, "mypanel.cmd");
            if (File.Exists(cmdPath)) File.Delete(cmdPath);
            var env = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "";
            var updated = string.Join(';', env.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => !string.Equals(p, CommandDir, StringComparison.OrdinalIgnoreCase)));
            Environment.SetEnvironmentVariable("PATH", updated, EnvironmentVariableTarget.User);
            log("Removed mypanel command");
        }
        catch (Exception ex) { log("Failed to clean mypanel command: " + ex.Message); }
    }

    private static string ReplaceBlock(string text, string begin, string end, string replacement)
    {
        var start = text.IndexOf(begin, StringComparison.Ordinal);
        var stop = text.IndexOf(end, StringComparison.Ordinal);
        if (start >= 0 && stop > start)
        {
            var before = text[..start].TrimEnd();
            var after = text[(stop + end.Length)..].TrimStart();
            return string.IsNullOrEmpty(replacement)
                ? (before + "\n" + after).Trim() + (before.Length + after.Length > 0 ? "\n" : "")
                : before + "\n\n" + replacement + "\n\n" + after.Trim() + "\n";
        }
        if (string.IsNullOrEmpty(replacement)) return text;
        return string.IsNullOrWhiteSpace(text) ? replacement + "\n" : text.TrimEnd() + "\n\n" + replacement + "\n";
    }
}
