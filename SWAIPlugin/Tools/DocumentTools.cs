using Newtonsoft.Json.Linq;
using SWAIPlugin.Agent;
using System.Threading.Tasks;

namespace SWAIPlugin.Tools
{
    // =========================================================================
    // 文档类工具
    // =========================================================================

    /// <summary>new_part：创建新零件文档</summary>
    public class NewPartTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        public NewPartTool(SwOperationExecutor exec) { _exec = exec; }

        public string Name        => "new_part";
        public string Description => "创建一个新的 SolidWorks 零件文档。建模任务的第一步。";

        public JObject ParameterSchema => new JObject
        {
            ["type"]       = "object",
            ["properties"] = new JObject(),
            ["required"]   = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            _exec.ResetState();
            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "NewPart" });
            return Task.FromResult(ok
                ? ToolResult.Ok("✅ 新零件文档已创建，请继续选择基准面并插入草图。")
                : ToolResult.Fail($"新建零件失败：{err}"));
        }
    }

    // =========================================================================
    // 查询工具
    // =========================================================================

    /// <summary>get_sw_state：查询 SolidWorks 当前状态</summary>
    public class GetSwStateTool : ISwTool
    {
        private readonly AgentMemory _memory;
        public GetSwStateTool(AgentMemory memory) { _memory = memory; }

        public string Name        => "get_sw_state";
        public string Description => "查询 SolidWorks 当前状态：是否有打开的文档、草图是否激活、已有哪些特征。遇到不确定状态时先调用此工具。";

        public JObject ParameterSchema => new JObject
        {
            ["type"]       = "object",
            ["properties"] = new JObject(),
            ["required"]   = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args) =>
            Task.FromResult(ToolResult.Ok($"当前 SW 状态：{_memory.SwState}"));
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>list_features：列出当前零件的所有用户特征</summary>
    public class ListFeaturesTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        public ListFeaturesTool(SwOperationExecutor exec) { _exec = exec; }

        public string Name        => "list_features";
        public string Description => "列出当前 SolidWorks 文档中所有用户建模特征（名称和类型）。" +
                                     "用于在修改现有零件前，先了解已有哪些特征。";

        public JObject ParameterSchema => new JObject
        {
            ["type"]       = "object",
            ["properties"] = new JObject(),
            ["required"]   = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            var (ok, result) = _exec.ExecuteQuery("listfeatures");
            return Task.FromResult(ok ? ToolResult.Ok(result) : ToolResult.Fail(result));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>inspect_model：获取当前零件的综合信息（文档类型 + 特征树）</summary>
    public class InspectModelTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        public InspectModelTool(SwOperationExecutor exec) { _exec = exec; }

        public string Name        => "inspect_model";
        public string Description => "获取当前 SolidWorks 零件的综合信息：文档类型、所有特征名称和类型。" +
                                     "在修改现有零件、继续已有建模工作时，先调用此工具了解现状。";

        public JObject ParameterSchema => new JObject
        {
            ["type"]       = "object",
            ["properties"] = new JObject(),
            ["required"]   = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            var (ok, result) = _exec.ExecuteQuery("inspectmodel");
            return Task.FromResult(ok ? ToolResult.Ok(result) : ToolResult.Fail(result));
        }
    }
}
