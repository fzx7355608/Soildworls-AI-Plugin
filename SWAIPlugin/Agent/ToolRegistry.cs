using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SWAIPlugin.Agent
{
    /// <summary>
    /// 工具注册中心。
    /// 所有 ISwTool 在此注册，AgentOrchestrator 从这里获取工具定义和实例。
    /// 扩展：只需实现 ISwTool 并调用 Register() 即可，无需修改其他文件。
    /// </summary>
    public class ToolRegistry
    {
        private readonly Dictionary<string, ISwTool> _tools =
            new Dictionary<string, ISwTool>(StringComparer.OrdinalIgnoreCase);

        // ── 注册 ──────────────────────────────────────────────────────────

        public void Register(ISwTool tool)
        {
            if (tool == null) throw new ArgumentNullException(nameof(tool));
            _tools[tool.Name] = tool;
        }

        public void RegisterAll(IEnumerable<ISwTool> tools)
        {
            foreach (var t in tools) Register(t);
        }

        // ── 查找 ──────────────────────────────────────────────────────────

        public ISwTool Find(string name) =>
            _tools.TryGetValue(name, out var t) ? t : null;

        public bool Contains(string name) => _tools.ContainsKey(name);

        // ── 生成 DeepSeek / OpenAI function calling 格式的 tools 数组 ───

        /// <summary>
        /// 返回符合 OpenAI tool calling 格式的 JSON 数组，
        /// 直接序列化后放入 API 请求的 "tools" 字段。
        /// </summary>
        public JArray ToApiDefinitions()
        {
            var arr = new JArray();
            foreach (var tool in _tools.Values)
            {
                arr.Add(new JObject
                {
                    ["type"] = "function",
                    ["function"] = new JObject
                    {
                        ["name"]        = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"]  = tool.ParameterSchema
                    }
                });
            }
            return arr;
        }

        public IEnumerable<ISwTool> All => _tools.Values;

        public int Count => _tools.Count;
    }
}
