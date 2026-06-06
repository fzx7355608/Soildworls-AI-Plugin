using Newtonsoft.Json.Linq;

namespace SWAIPlugin.Tools
{
    /// <summary>工具参数 schema 构建辅助方法，供所有工具类通过 using static 引用。</summary>
    internal static class ToolSchemas
    {
        public static JObject Prop(string type, string desc) =>
            new JObject { ["type"] = type, ["description"] = desc };
    }
}
