using Newtonsoft.Json.Linq;
using SWAIPlugin.Agent;
using System.Threading.Tasks;

namespace SWAIPlugin.Tools
{
    // =========================================================================
    // 控制类工具 —— 终止 Agent 循环或请求用户输入
    // =========================================================================

    /// <summary>
    /// finish：AI 调用此工具表示任务已完成。
    /// Agent 收到后终止 ReAct 循环，向用户显示 summary。
    /// </summary>
    public class FinishTool : ISwTool
    {
        public string Name        => "finish";
        public string Description => "任务完成时调用此工具，向用户汇报建模结果摘要。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["summary"] = new JObject
                {
                    ["type"]        = "string",
                    ["description"] = "建模完成说明：做了什么、关键参数、用户需要注意的事项"
                }
            },
            ["required"] = new JArray("summary")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string summary = args["summary"]?.ToString() ?? "任务完成。";
            return Task.FromResult(ToolResult.Terminal(summary));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// ask_user：AI 遇到必须由用户决策的信息缺口时调用。
    /// Agent 暂停循环，把问题显示给用户，等待下一轮输入。
    /// </summary>
    public class AskUserTool : ISwTool
    {
        public string Name        => "ask_user";
        public string Description => "当缺少必要参数且无法自行判断时，向用户提问。尽量把所有疑问合并成一次提问。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["question"] = new JObject
                {
                    ["type"]        = "string",
                    ["description"] = "向用户提出的问题，清晰、具体"
                }
            },
            ["required"] = new JArray("question")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string question = args["question"]?.ToString() ?? "请提供更多信息：";
            return Task.FromResult(ToolResult.AskUser(question));
        }
    }
}
