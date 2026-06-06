namespace SWAIPlugin.Agent
{
    /// <summary>
    /// 工具执行结果。AI 会读取 Output 决定下一步，
    /// Error 非空时 AI 会尝试修正或换策略。
    /// </summary>
    public class ToolResult
    {
        /// <summary>执行是否成功</summary>
        public bool Success { get; private set; }

        /// <summary>成功时给 AI 看的反馈（描述做了什么、当前状态）</summary>
        public string Output { get; private set; }

        /// <summary>失败时的错误描述（尽量具体，让 AI 能理解原因）</summary>
        public string Error { get; private set; }

        /// <summary>
        /// true = 任务已完成，Agent 应终止循环并向用户汇报。
        /// 由 finish 工具设置。
        /// </summary>
        public bool IsTerminal { get; private set; }

        /// <summary>
        /// true = 需要等待用户回复（ask_user 工具设置）。
        /// Agent 暂停并把 Output 显示给用户。
        /// </summary>
        public bool NeedsUserInput { get; private set; }

        private ToolResult() { }

        public static ToolResult Ok(string output) =>
            new ToolResult { Success = true, Output = output };

        public static ToolResult Fail(string error) =>
            new ToolResult { Success = false, Error = error,
                             Output = $"[工具执行失败] {error}" };

        public static ToolResult Terminal(string summary) =>
            new ToolResult { Success = true, Output = summary, IsTerminal = true };

        public static ToolResult AskUser(string question) =>
            new ToolResult { Success = true, Output = question, NeedsUserInput = true };

        /// <summary>给 AI 消息历史里追加的内容（tool role message 的 content）</summary>
        public string ToMessageContent() =>
            Success ? Output : Output; // 失败时 Output 已包含错误前缀
    }
}
