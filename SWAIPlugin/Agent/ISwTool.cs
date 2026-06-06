using Newtonsoft.Json.Linq;
using System.Threading.Tasks;

namespace SWAIPlugin.Agent
{
    /// <summary>
    /// 所有 SolidWorks 工具的公共接口。
    /// 每个工具 = 一个原子能力，AI 通过 function calling 调用。
    /// </summary>
    public interface ISwTool
    {
        /// <summary>工具名（snake_case，与 AI tool calling 的 name 字段对应）</summary>
        string Name { get; }

        /// <summary>供 AI 理解的功能说明（英中均可，中文更利于 DeepSeek 理解）</summary>
        string Description { get; }

        /// <summary>JSON Schema 格式的参数定义，用于生成 tool calling 定义</summary>
        JObject ParameterSchema { get; }

        /// <summary>执行工具，返回结构化结果供 AI 读取</summary>
        Task<ToolResult> ExecuteAsync(JObject arguments);
    }
}
