using Newtonsoft.Json.Linq;
using System.Collections.Generic;

namespace SWAIPlugin.Agent
{
    // =========================================================================
    // 前置条件枚举
    // =========================================================================

    public enum ToolPre
    {
        None,
        NeedsDoc,               // 需要打开的零件文档
        NeedsSketchOpen,        // 需要草图已激活（才能绘图）
        NeedsSketchClosed,      // 需要草图已关闭（才能拉伸/旋转/特征）
        NeedsDocAndSketchClosed // 需要文档 + 草图已关闭
    }
    /// <summary>
    /// Agent 对话记忆和 SolidWorks 状态快照。
    /// 维护多轮工具调用历史，构建每次 LLM 请求的 messages 数组。
    /// </summary>
    public class AgentMemory
    {
        // ── 参数 ──────────────────────────────────────────────────────────
        private const int MaxHistoryMessages = 40;   // 超出后裁剪最早轮
        private const int MinKeptMessages    = 4;    // 至少保留最近 N 条

        // ── 消息历史（包含 user/assistant/tool 三种角色）────────────────
        private readonly List<JObject> _messages = new List<JObject>();

        // ── 会话级状态 ────────────────────────────────────────────────────
        public string OriginalUserRequest  { get; private set; }
        public int    StepCount            { get; private set; }
        public SwStateSnapshot SwState     { get; } = new SwStateSnapshot();
        public List<string> Warnings       { get; } = new List<string>();
        public List<string> CompletedSteps { get; } = new List<string>();

        // =================================================================
        // 状态同步（从真实 SW 状态更新缓存，比追踪更可靠）
        // =================================================================

        /// <summary>
        /// 用 SwOperationExecutor.QueryActualState() 的结果更新内存缓存。
        /// 在每次 Agent 轮次开始时调用，保证状态与 SW 一致。
        /// </summary>
        public void SyncFromActualState(ActualSwState actual)
        {
            if (actual == null) return;
            SwState.HasActiveDocument = actual.HasActiveDocument;
            SwState.IsSketchActive    = actual.IsSketchActive;
        }

        // =================================================================
        // 前置条件检查（工具执行前调用，返回 null=通过，非null=错误消息）
        // =================================================================

        /// <summary>
        /// 检查前置条件。返回 null 表示通过；返回字符串表示不满足的具体原因。
        /// 工具调用此方法后，若返回非 null，直接返回 ToolResult.Fail(结果)。
        /// </summary>
        public string CheckPre(ToolPre pre)
        {
            switch (pre)
            {
                case ToolPre.NeedsDoc:
                    if (!SwState.HasActiveDocument)
                        return "没有打开的零件文档。请先调用 new_part 创建零件。";
                    break;

                case ToolPre.NeedsSketchOpen:
                    if (!SwState.HasActiveDocument)
                        return "没有打开的零件文档。请先调用 new_part → select_plane → insert_sketch。";
                    if (!SwState.IsSketchActive)
                        return "草图未激活。请先调用 select_plane 选择基准面，再调用 insert_sketch 进入草图。";
                    break;

                case ToolPre.NeedsSketchClosed:
                    if (SwState.IsSketchActive)
                        return "草图仍处于编辑状态！必须先调用 close_sketch，再执行拉伸/旋转/特征操作。" +
                               "这是导致 SolidWorks 报错的最常见原因。";
                    break;

                case ToolPre.NeedsDocAndSketchClosed:
                    if (!SwState.HasActiveDocument)
                        return "没有打开的零件文档。请先调用 new_part。";
                    if (SwState.IsSketchActive)
                        return "草图仍处于编辑状态！必须先调用 close_sketch，再执行特征操作。";
                    break;
            }
            return null; // 通过
        }

        // =================================================================
        // 消息管理
        // =================================================================

        public void Reset(string userRequest)
        {
            _messages.Clear();
            OriginalUserRequest = userRequest;
            StepCount = 0;
            Warnings.Clear();
            CompletedSteps.Clear();
            SwState.Reset();
        }

        /// <summary>追加用户消息</summary>
        public void AddUserMessage(string text)
        {
            _messages.Add(new JObject { ["role"] = "user", ["content"] = text });
        }

        /// <summary>追加 AI 的 assistant 消息（可能包含 tool_calls）</summary>
        public void AddAssistantMessage(JObject assistantMsg)
        {
            _messages.Add(assistantMsg);
            StepCount++;
            TrimIfNeeded();
        }

        /// <summary>
        /// 追加工具执行结果（tool role）。
        /// toolCallId 与 assistant message 里的 tool_call.id 对应。
        /// </summary>
        public void AddToolResult(string toolCallId, string toolName, string content)
        {
            _messages.Add(new JObject
            {
                ["role"]         = "tool",
                ["tool_call_id"] = toolCallId,
                ["name"]         = toolName,
                ["content"]      = content
            });
        }

        // =================================================================
        // 构建 LLM 请求
        // =================================================================

        /// <summary>
        /// 返回完整 messages 数组（不含 system prompt，
        /// AgentOrchestrator 会在请求时单独注入）。
        /// </summary>
        public JArray BuildMessages() => new JArray(_messages);

        // =================================================================
        // 上下文裁剪（滑动窗口，避免 context overflow）
        // =================================================================

        private void TrimIfNeeded()
        {
            if (_messages.Count <= MaxHistoryMessages) return;

            // 成对删除消息（assistant + 对应的 tool 结果），保持一致性
            // 从 index=1 开始（index=0 是第一条 user 消息，需要保留）
            int toRemove = _messages.Count - MaxHistoryMessages;
            while (toRemove > 0 && _messages.Count > MinKeptMessages + 1)
            {
                // 从 index=1 开始，找到一个 assistant 消息
                if (_messages.Count <= 1) break;

                string role = _messages[1]["role"]?.ToString() ?? "";
                _messages.RemoveAt(1);
                toRemove--;

                // 如果删掉的是 assistant（含 tool_calls），需要连续删掉后面配对的 tool 消息
                if (role == "assistant")
                {
                    while (_messages.Count > 1 && toRemove > 0)
                    {
                        string nextRole = _messages[1]["role"]?.ToString() ?? "";
                        if (nextRole != "tool") break;
                        _messages.RemoveAt(1);
                        toRemove--;
                    }
                }
                // 如果删掉的是孤立的 tool 消息，直接继续（不应发生但防御性处理）
            }
        }
    }

    // =========================================================================

    /// <summary>
    /// SolidWorks 当前状态快照，由工具执行后更新。
    /// AI 通过 get_sw_state 工具查询这些状态。
    /// </summary>
    public class SwStateSnapshot
    {
        public bool   HasActiveDocument { get; set; }
        public bool   IsSketchActive    { get; set; }
        public string ActivePlaneName   { get; set; }
        public string LastFeatureName   { get; set; }
        public List<string> FeatureNames { get; } = new List<string>();

        public void Reset()
        {
            HasActiveDocument = false;
            IsSketchActive    = false;
            ActivePlaneName   = null;
            LastFeatureName   = null;
            FeatureNames.Clear();
        }

        public override string ToString() =>
            $"文档已打开={HasActiveDocument}, " +
            $"草图激活={IsSketchActive}, " +
            $"活动基准面={ActivePlaneName ?? "无"}, " +
            $"最后特征={LastFeatureName ?? "无"}, " +
            $"特征数={FeatureNames.Count}";
    }
}
