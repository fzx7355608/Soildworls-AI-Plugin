using Newtonsoft.Json.Linq;
using SWAIPlugin.Agent;
using System;
using System.Threading.Tasks;

namespace SWAIPlugin.Tools
{
    // =========================================================================
    // 恢复类工具 —— Undo、草图急救
    // =========================================================================

    /// <summary>
    /// undo：撤销最近一次 SolidWorks 操作。
    /// AI 如果意识到操作有误，可以调用此工具撤销后重试。
    /// </summary>
    public class UndoTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory         _mem;

        public UndoTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "undo";
        public string Description => "撤销最近一次 SolidWorks 操作（等同于 Ctrl+Z）。操作有误时调用，然后重试正确参数。";

        public JObject ParameterSchema => new JObject
        {
            ["type"]       = "object",
            ["properties"] = new JObject(),
            ["required"]   = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            // 必须在 STA 线程执行 COM 调用，用 RunOnSta 确保线程正确
            var result = _exec.RunOnSta<ToolResult>(() =>
            {
                try
                {
                    SolidWorks.Interop.sldworks.IModelDoc2 doc = null;
                    try { doc = (SolidWorks.Interop.sldworks.IModelDoc2)_exec.SwApp.ActiveDoc; }
                    catch { }

                    if (doc == null)
                        return ToolResult.Fail("没有活动文档，无法撤销。");

                    doc.EditUndo2(1);

                    // 撤销可能改变草图状态，重新同步
                    try
                    {
                        _mem.SwState.IsSketchActive =
                            (doc.SketchManager?.ActiveSketch != null);
                    }
                    catch { }

                    return ToolResult.Ok("已撤销最近一步操作。请检查当前状态后重新尝试。");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("撤销失败：" + ex.Message);
                }
            });
            return Task.FromResult(result);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// recover_sketch：草图急救。
    /// 当草图处于意外激活/错误状态时，强制退出草图并刷新状态。
    /// AI 遇到"草图状态不一致"类错误时调用。
    /// </summary>
    public class RecoverSketchTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory         _mem;

        public RecoverSketchTool(SwOperationExecutor exec, AgentMemory mem)
        {
            _exec = exec;
            _mem  = mem;
        }

        public string Name        => "recover_sketch";
        public string Description =>
            "草图急救：强制退出当前草图编辑状态（无论是否有活动草图）。" +
            "遇到草图状态不一致或操作提示需要关闭草图时调用。";

        public JObject ParameterSchema => new JObject
        {
            ["type"]       = "object",
            ["properties"] = new JObject(),
            ["required"]   = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            var result = _exec.RunOnSta<ToolResult>(() =>
            {
                try
                {
                    SolidWorks.Interop.sldworks.IModelDoc2 doc = null;
                    try { doc = (SolidWorks.Interop.sldworks.IModelDoc2)_exec.SwApp.ActiveDoc; }
                    catch { }

                    if (doc == null)
                    {
                        _mem.SwState.IsSketchActive = false;
                        return ToolResult.Ok("没有活动文档，状态已重置为初始。");
                    }

                    bool wasActive = false;
                    try { wasActive = (doc.SketchManager?.ActiveSketch != null); } catch { }

                    if (wasActive)
                        try { doc.SketchManager.InsertSketch(true); } catch { }

                    bool nowActive = false;
                    try { nowActive = (doc.SketchManager?.ActiveSketch != null); } catch { }
                    _mem.SwState.IsSketchActive = nowActive;

                    if (nowActive)
                        return ToolResult.Ok("尝试退出草图，但草图仍处于激活状态。请尝试调用 close_sketch。");

                    string prevState = wasActive ? "处于激活" : "未激活";
                    return ToolResult.Ok("草图急救完成。草图已关闭（之前" + prevState + "状态）。现在可以继续操作。");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("草图急救失败：" + ex.Message);
                }
            });
            return Task.FromResult(result);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// read_sw_log：读取插件日志最后 N 行。
    /// AI 可以主动调用此工具查看 SolidWorks 的详细错误信息。
    /// </summary>
    public class ReadSwLogTool : ISwTool
    {
        public string Name        => "read_sw_log";
        public string Description =>
            "读取 SolidWorks 插件日志的最后几行，用于诊断错误原因。" +
            "当工具执行失败且错误原因不明时调用。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["lines"] = new JObject
                {
                    ["type"]        = "integer",
                    ["description"] = "读取末尾行数（默认 20）",
                    ["minimum"]     = 1,
                    ["maximum"]     = 100
                }
            },
            ["required"] = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            int n = args["lines"]?.Value<int>() ?? 20;
            string logPath = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "SWAIPlugin.log");

            try
            {
                if (!System.IO.File.Exists(logPath))
                    return Task.FromResult(ToolResult.Ok("日志文件不存在或尚未生成。"));

                var queue = new System.Collections.Generic.Queue<string>(n + 1);
                using (var fs = new System.IO.FileStream(
                    logPath, System.IO.FileMode.Open,
                    System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
                using (var sr = new System.IO.StreamReader(fs))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        queue.Enqueue(line);
                        if (queue.Count > n) queue.Dequeue();
                    }
                }

                if (queue.Count == 0)
                    return Task.FromResult(ToolResult.Ok("日志文件为空。"));

                return Task.FromResult(ToolResult.Ok(
                    "SW 插件日志末尾 " + queue.Count + " 行：\n" +
                    string.Join("\n", queue)));
            }
            catch (Exception ex)
            {
                return Task.FromResult(ToolResult.Fail("读取日志失败：" + ex.Message));
            }
        }
    }
}
