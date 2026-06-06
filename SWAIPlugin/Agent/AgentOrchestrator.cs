using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SWAIPlugin.Agent
{
    // =========================================================================
    // 结果类型
    // =========================================================================

    public enum AgentResultKind { Done, Chat, AskUser, Error, MaxStepsReached, Cancelled }

    public class AgentResult
    {
        public AgentResultKind Kind    { get; private set; }
        public string          Message { get; private set; }

        public static AgentResult Done(string msg)           => new AgentResult { Kind = AgentResultKind.Done,          Message = msg };
        public static AgentResult Chat(string msg)           => new AgentResult { Kind = AgentResultKind.Chat,          Message = msg };
        public static AgentResult AskUser(string question)   => new AgentResult { Kind = AgentResultKind.AskUser,       Message = question };
        public static AgentResult Err(string msg)            => new AgentResult { Kind = AgentResultKind.Error,         Message = msg };
        public static AgentResult MaxSteps(string msg)       => new AgentResult { Kind = AgentResultKind.MaxStepsReached, Message = msg };
        public static AgentResult Cancelled(string msg)      => new AgentResult { Kind = AgentResultKind.Cancelled,     Message = msg };
    }

    // =========================================================================
    // 步骤进度回调（供 UI 显示"正在...第N步"）
    // =========================================================================

    public delegate void AgentStepCallback(int step, string toolName, string toolResult);

    // =========================================================================
    // AgentOrchestrator：ReAct 主循环
    // =========================================================================

    /// <summary>
    /// 核心 Agent 控制器。
    ///
    /// 工作模式（ReAct）：
    ///   用户消息 → 构建 messages + tools → LLM 调用
    ///   → AI 返回 tool_call → 执行工具 → 把结果追加进 messages
    ///   → 再次调用 LLM → 循环，直到 AI 调用 finish 或直接回复文字
    ///
    /// 不写死任何建模流程，AI 自主决定调用哪些工具、调用几次。
    /// </summary>
    public class AgentOrchestrator
    {
        // ── 依赖 ──────────────────────────────────────────────────────────
        private readonly ToolRegistry  _tools;
        private readonly AgentMemory   _memory;
        private readonly AgentConfig   _config;
        private readonly SwOperationExecutor _executor;  // 用于每轮同步真实 SW 状态

        // ── HTTP 客户端 ───────────────────────────────────────────────────
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(120)
        };

        // ── 步骤回调（可选，供 UI 实时更新）─────────────────────────────
        public AgentStepCallback OnStep { get; set; }

        // =================================================================
        // 构造
        // =================================================================

        public AgentOrchestrator(ToolRegistry tools, AgentMemory memory, AgentConfig config,
                                 SwOperationExecutor executor)
        {
            _tools    = tools;
            _memory   = memory;
            _config   = config;
            _executor = executor;
        }

        // =================================================================
        // 主入口
        // =================================================================

        /// <summary>
        /// 处理一条用户消息，运行 ReAct 循环直至完成。
        /// 传入 CancellationToken 可以让用户随时中止 Agent。
        /// </summary>
        public async Task<AgentResult> RunAsync(string userMessage,
                                                CancellationToken ct = default)
        {
            _memory.AddUserMessage(userMessage);

            for (int step = 0; step < _config.MaxSteps; step++)
            {
                // ── -1. 检查取消信号 ──────────────────────────────────────
                if (ct.IsCancellationRequested)
                    return AgentResult.Cancelled("任务已被用户终止。");

                // ── 0. 同步真实 SW 状态（防止缓存与实际不符）────────────
                try
                {
                    var actual = _executor.QueryActualState();
                    _memory.SyncFromActualState(actual);
                }
                catch { /* 同步失败不影响流程，使用上次缓存值 */ }

                // ── 1. 构建请求 ───────────────────────────────────────────
                var request = BuildRequest();

                // ── 2. 调用 LLM ───────────────────────────────────────────
                JObject response;
                try
                {
                    response = await CallLlmAsync(request, ct);
                }
                catch (OperationCanceledException)
                {
                    return AgentResult.Cancelled("任务已被用户终止。");
                }
                catch (Exception ex)
                {
                    return AgentResult.Err($"LLM 调用失败：{ex.Message}");
                }

                var choice  = response["choices"]?[0];
                var message = choice?["message"] as JObject;
                if (message == null)
                    return AgentResult.Err("LLM 返回格式异常。");

                var finishReason = choice["finish_reason"]?.ToString();

                // ── 3a. AI 直接回复文字（聊天模式或任务说明）────────────
                if (finishReason == "stop" || message["tool_calls"] == null)
                {
                    string text = message["content"]?.ToString() ?? "";
                    _memory.AddAssistantMessage(message);
                    return AgentResult.Chat(text);
                }

                // ── 3b. AI 返回工具调用 ───────────────────────────────────
                if (finishReason == "tool_calls" || message["tool_calls"] != null)
                {
                    _memory.AddAssistantMessage(message);

                    var toolCalls = message["tool_calls"] as JArray;
                    if (toolCalls == null || toolCalls.Count == 0)
                        return AgentResult.Err("AI 返回了 tool_calls 但数组为空。");

                    // 按顺序执行所有 tool_calls（SolidWorks 操作必须串行）
                    ToolResult lastResult = null;
                    for (int ci = 0; ci < toolCalls.Count; ci++)
                    {
                        var call     = toolCalls[ci] as JObject;
                        var callId   = call?["id"]?.ToString()       ?? $"call_{ci}";
                        var funcObj  = call?["function"] as JObject;
                        var toolName = funcObj?["name"]?.ToString()  ?? "";
                        var argsStr  = funcObj?["arguments"]?.ToString() ?? "{}";

                        // ── 4. 执行工具 ───────────────────────────────────
                        lastResult = await ExecuteToolAsync(toolName, argsStr);

                        // ── 5. 把结果写入消息历史 ─────────────────────────
                        _memory.AddToolResult(callId, toolName, lastResult.ToMessageContent());

                        // 回调 UI
                        OnStep?.Invoke(step + 1, toolName, lastResult.ToMessageContent());

                        // ── 6. 检查终止条件 ───────────────────────────────
                        if (lastResult.IsTerminal)
                            return AgentResult.Done(lastResult.Output);

                        if (lastResult.NeedsUserInput)
                            return AgentResult.AskUser(lastResult.Output);

                        // 单个工具失败时中断本轮剩余调用，让 AI 观察错误
                        if (!lastResult.Success && ci < toolCalls.Count - 1)
                            break;
                    }

                    // 继续下一轮
                }
            }

            return AgentResult.MaxSteps(
                $"已执行 {_config.MaxSteps} 步，任务可能未完成。请检查 SolidWorks 当前状态。");
        }

        // =================================================================
        // 工具执行（含错误恢复）
        // =================================================================

        private async Task<ToolResult> ExecuteToolAsync(string toolName, string argsJson)
        {
            var tool = _tools.Find(toolName);
            if (tool == null)
                return ToolResult.Fail($"未知工具「{toolName}」。可用工具：{string.Join(", ", GetToolNames())}");

            JObject args;
            try   { args = JObject.Parse(argsJson); }
            catch { args = new JObject(); }

            try
            {
                return await tool.ExecuteAsync(args);
            }
            catch (Exception ex)
            {
                // 工具层抛出的异常不能让 agent 崩溃，
                // 转为 Fail 让 AI 有机会分析和重试
                return ToolResult.Fail($"{toolName} 执行异常：{ex.Message}");
            }
        }

        private string GetToolNames() =>
            string.Join(", ", _tools.All.Select(t => t.Name));

        // =================================================================
        // LLM API 调用
        // =================================================================

        private JObject BuildRequest()
        {
            var req = new JObject
            {
                ["model"]       = _config.Model,
                ["temperature"] = _config.Temperature,
                ["messages"]    = BuildMessagesArray(),
                ["tools"]       = _tools.ToApiDefinitions(),
                ["tool_choice"] = "auto"
            };
            return req;
        }

        private JArray BuildMessagesArray()
        {
            var arr = new JArray();

            // system prompt 始终放在最前
            arr.Add(new JObject
            {
                ["role"]    = "system",
                ["content"] = AgentSystemPrompt.Build(_tools)
            });

            // 历史消息（用户/助手/工具）
            foreach (var msg in _memory.BuildMessages())
                arr.Add(msg);

            return arr;
        }

        private async Task<JObject> CallLlmAsync(JObject request,
                                                  CancellationToken ct = default)
        {
            var body    = new StringContent(request.ToString(Formatting.None), Encoding.UTF8, "application/json");
            var reqMsg  = new HttpRequestMessage(HttpMethod.Post, $"{_config.ApiBase}/chat/completions")
            {
                Content = body
            };
            reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);

            var resp = await _http.SendAsync(reqMsg, ct);
            var json = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                throw new Exception($"HTTP {(int)resp.StatusCode}: {json}");

            return JObject.Parse(json);
        }
    }

    // =========================================================================
    // Agent 配置
    // =========================================================================

    public class AgentConfig
    {
        public string ApiKey   { get; set; }
        public string ApiBase  { get; set; } = "https://api.deepseek.com";
        public string Model    { get; set; } = "deepseek-v4-pro";
        public double Temperature { get; set; } = 0.0;  // 建模任务用 0，减少随机性
        public int    MaxSteps { get; set; } = 50;
    }
}
