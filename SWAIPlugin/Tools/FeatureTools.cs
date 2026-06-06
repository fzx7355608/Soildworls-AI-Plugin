using Newtonsoft.Json.Linq;
using SWAIPlugin.Agent;
using System.Threading.Tasks;
using static SWAIPlugin.Tools.ToolSchemas;

namespace SWAIPlugin.Tools
{
    // =========================================================================
    // 特征类工具 —— Extrude / Revolve / Cut / Fillet / Shell / Pattern...
    // =========================================================================

    public class ExtrudeTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public ExtrudeTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "extrude";
        public string Description => "将当前草图拉伸为实体。必须先关闭草图（close_sketch）。单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["depth"]         = Prop("number", "拉伸深度（米）"),
                ["flip_dir"]      = new JObject { ["type"] = "boolean", ["description"] = "反向拉伸，默认 false" },
                ["two_direction"] = new JObject { ["type"] = "boolean", ["description"] = "双向拉伸，默认 false" },
                ["depth2"]        = Prop("number", "双向拉伸第二方向深度（米），two_direction=true 时有效")
            },
            ["required"] = new JArray("depth")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            // ── 前置检查：拉伸前必须关闭草图 ──
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            // ── 参数验证 ──
            double depth = args["depth"]?.Value<double>() ?? 0;
            if (depth <= 0)
                return Task.FromResult(ToolResult.Fail($"depth 必须大于 0，当前值：{depth}。请提供正数，单位米（例如 50mm = 0.05）。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type           = "Extrude",
                Depth          = depth,
                FlipDirection  = args["flip_dir"]?.Value<bool>()      ?? false,
                TwoDirection   = args["two_direction"]?.Value<bool>()  ?? false,
                Depth2         = args["depth2"]?.Value<double>()       ?? 0
            });
            if (ok) UpdateFeatureState("凸台-拉伸");
            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ 拉伸完成，深度 {depth * 1000:F1}mm。")
                : ToolResult.Fail($"拉伸失败：{err}\n提示：拉伸前请确认草图已关闭、草图中有封闭轮廓。"));
        }

        private void UpdateFeatureState(string name)
        {
            _mem.SwState.LastFeatureName = name;
            _mem.SwState.FeatureNames.Add(name);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class RevolveTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public RevolveTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "revolve";
        public string Description => "将当前草图绕中心线旋转为实体。草图必须包含中心线，且已关闭草图。angle 单位：度。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["angle"] = Prop("number", "旋转角度（度），通常为 360")
            },
            ["required"] = new JArray("angle")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double angle = args["angle"]?.Value<double>() ?? 360;
            if (angle <= 0 || angle > 360)
                return Task.FromResult(ToolResult.Fail($"angle 必须在 0~360 度之间，当前值：{angle}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "Revolve", Angle = angle });
            if (ok) { _mem.SwState.LastFeatureName = "旋转"; _mem.SwState.FeatureNames.Add("旋转"); }
            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ 旋转完成，角度 {angle}°。")
                : ToolResult.Fail($"旋转失败：{err}\n提示：旋转需要草图中包含一条中心线，且辨廓必须在中心线一侧。"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class CutExtrudeTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public CutExtrudeTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "cut_extrude";
        public string Description => "切割拉伸（挖孔、开槽）。草图必须已关闭。depth 单位：米，through_all=true 时贯穿。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["depth"]      = Prop("number", "切割深度（米），through_all=true 时忽略"),
                ["through_all"] = new JObject { ["type"] = "boolean", ["description"] = "贯穿切割，默认 false" }
            },
            ["required"] = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            bool throughAll = args["through_all"]?.Value<bool>() ?? false;
            double depth    = args["depth"]?.Value<double>()     ?? 0.01;
            if (!throughAll && depth <= 0)
                return Task.FromResult(ToolResult.Fail($"depth 必须大于 0，或者设置 through_all=true。"));

            var (ok, err)   = _exec.ExecuteSingle(new SwOperation { Type = "CutExtrude", Depth = depth, ThroughAll = throughAll });
            if (ok) { _mem.SwState.LastFeatureName = "切除-拉伸"; _mem.SwState.FeatureNames.Add("切除-拉伸"); }
            return Task.FromResult(ok
                ? ToolResult.Ok("✅ 切割拉伸完成。")
                : ToolResult.Fail($"切割拉伸失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class FilletTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public FilletTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "fillet";
        public string Description => "对最后特征的边进行圆角处理。radius 单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["radius"] = Prop("number", "圆角半径（米）") },
            ["required"] = new JArray("radius")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsDocAndSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double r = args["radius"]?.Value<double>() ?? 0;
            if (r <= 0)
                return Task.FromResult(ToolResult.Fail($"radius 必须大于 0，当前值：{r}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "Fillet", Radius = r });
            return Task.FromResult(ok ? ToolResult.Ok($"✅ 圆角完成，半径 {r*1000:F1}mm。") : ToolResult.Fail($"圆角失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class ChamferTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public ChamferTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "chamfer";
        public string Description => "对最后特征的边进行倒角处理。distance 单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["distance"] = Prop("number", "倒角距离（米）") },
            ["required"] = new JArray("distance")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsDocAndSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double d = args["distance"]?.Value<double>() ?? 0;
            if (d <= 0)
                return Task.FromResult(ToolResult.Fail($"distance 必须大于 0，当前值：{d}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "Chamfer", Distance = d });
            return Task.FromResult(ok ? ToolResult.Ok($"✅ 倒角完成，距离 {d*1000:F1}mm。") : ToolResult.Fail($"倒角失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class ShellTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public ShellTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "shell";
        public string Description => "抽壳（将实体挖空保留指定壁厚）。thickness 单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["thickness"] = Prop("number", "壁厚（米）") },
            ["required"] = new JArray("thickness")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsDocAndSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double t = args["thickness"]?.Value<double>() ?? 0;
            if (t <= 0)
                return Task.FromResult(ToolResult.Fail($"thickness 必须大于 0，当前值：{t}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "Shell", Thickness = t });
            return Task.FromResult(ok ? ToolResult.Ok($"✅ 抽壳完成，壁厚 {t*1000:F1}mm。") : ToolResult.Fail($"抽壳失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class MirrorTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public MirrorTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "mirror";
        public string Description => "镜像最后一个特征。plane 取值：Front / Top / Right。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["plane"] = new JObject { ["type"] = "string", ["description"] = "镜像平面", ["enum"] = new JArray("Front", "Top", "Right") }
            },
            ["required"] = new JArray("plane")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsDocAndSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            string plane = args["plane"]?.ToString() ?? "Front";
            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "Mirror", Plane = plane });
            return Task.FromResult(ok ? ToolResult.Ok($"✅ 镜像完成（基准面：{plane}）。") : ToolResult.Fail($"镜像失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class LinearPatternTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public LinearPatternTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "linear_pattern";
        public string Description => "对最后特征做线性阵列。dx/dy 单位：米，count_x/count_y 为数量（含原始件）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["dx"]      = Prop("number", "X方向间距（米）"),
                ["count_x"] = new JObject { ["type"] = "integer", ["description"] = "X方向数量（含原件）" },
                ["dy"]      = Prop("number", "Y方向间距（米），不需要时填0"),
                ["count_y"] = new JObject { ["type"] = "integer", ["description"] = "Y方向数量（含原件），不需要时填1" }
            },
            ["required"] = new JArray("dx", "count_x")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsDocAndSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            int countX = args["count_x"]?.Value<int>() ?? 2;
            if (countX < 2)
                return Task.FromResult(ToolResult.Fail($"count_x 必须 >= 2（含原始件），当前值：{countX}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type   = "LinearPattern",
                Dx     = args["dx"]?.Value<double>()  ?? 0.02,
                CountX = countX,
                Dy     = args["dy"]?.Value<double>()  ?? 0,
                CountY = args["count_y"]?.Value<int>() ?? 1
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 线性阵列完成。") : ToolResult.Fail($"线性阵列失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class CircularPatternTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public CircularPatternTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "circular_pattern";
        public string Description => "对最后特征做圆形阵列。count 为总数量（含原件），angle 为总角度（通常360）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["count"] = new JObject { ["type"] = "integer", ["description"] = "阵列总数量（含原件）" },
                ["angle"] = Prop("number", "总跨越角度（度），通常为360")
            },
            ["required"] = new JArray("count", "angle")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsDocAndSketchClosed);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            int count = args["count"]?.Value<int>() ?? 4;
            if (count < 2)
                return Task.FromResult(ToolResult.Fail($"count 必须 >= 2，当前值：{count}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type   = "CircularPattern",
                CountX = count,
                Angle  = args["angle"]?.Value<double>() ?? 360
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 圆形阵列完成。") : ToolResult.Fail($"圆形阵列失败：{err}"));
        }
    }
}
