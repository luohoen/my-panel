using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;

namespace MyPanel.Agent;

/// <summary>
/// MyPanel 的对外入口：既是 MCP stdio server（供所有支持 MCP 的 agent 自动发现），
/// 也是命令行工具（供只能执行 shell 的 agent 使用）。
/// 引擎本身仍由 GUI 进程持有，本程序只通过本地桥调用它，不会启动第二个引擎。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var paths = PanelPaths.Discover();

        // mcp：stdio 模式，agent 按 MCP 配置拉起本进程，通过标准输入输出通信
        if (args.Length > 0 && args[0] is "mcp" or "--mcp" or "/mcp")
        {
            try
            {
                await AgentMcpServer.RunAsync(paths).ConfigureAwait(false);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("MCP server failed to start: " + ex.Message);
                return 1;
            }
        }

        // 其余交给 CLI
        return await AgentCli.RunAsync(paths, args).ConfigureAwait(false);
    }
}
