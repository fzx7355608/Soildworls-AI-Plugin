using Newtonsoft.Json.Linq;
using SWAIPlugin.Agent;
using System.Threading.Tasks;
using static SWAIPlugin.Tools.ToolSchemas;

namespace SWAIPlugin.Tools
{
    // =========================================================================
    // 草图类工具 —— 统一走 SwOperationExecutor.ExecuteSingle
    // =========================================================================

    public class SelectPlaneTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public SelectPlaneTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "select_plane";
        public string Description => "选择草图基准面。plane 取值：Front（前视/XY）、Top（上视/XZ）、Right（右视/YZ）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["plane"] = new JObject
                {
                    ["type"]        = "string",
                    ["description"] = "基准面名称：Front / Top / Right",
                    ["enum"]        = new JArray("Front", "Top", "Right")
                }
            },
            ["required"] = new JArray("plane")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string plane = args["plane"]?.ToString() ?? "Front";
            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "SelectPlane", Plane = plane });
            if (ok) _mem.SwState.ActivePlaneName = plane;
            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ 已选择 {plane} 基准面。下一步调用 insert_sketch 进入草图。")
                : ToolResult.Fail($"选择基准面失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class InsertSketchTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public InsertSketchTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "insert_sketch";
        public string Description => "在当前选中的基准面上进入草图编辑模式（必须先调用 select_plane）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object", ["properties"] = new JObject(), ["required"] = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "InsertSketch" });
            if (ok) _mem.SwState.IsSketchActive = true;
            return Task.FromResult(ok
                ? ToolResult.Ok("✅ 草图已激活，可以开始绘图。绘图完成后调用 close_sketch。")
                : ToolResult.Fail($"进入草图失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class CloseSketchTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public CloseSketchTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "close_sketch";
        public string Description => "退出草图编辑模式（拉伸/旋转/切割前必须先关闭草图）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object", ["properties"] = new JObject(), ["required"] = new JArray()
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "CloseSketch" });
            if (ok) _mem.SwState.IsSketchActive = false;
            return Task.FromResult(ok
                ? ToolResult.Ok("✅ 草图已关闭，可以进行特征操作（extrude / revolve / cut_extrude 等）。")
                : ToolResult.Fail($"关闭草图失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawCircleTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawCircleTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_circle";
        public string Description => "在激活草图中绘制圆。单位：米（50mm = 0.05）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["cx"]     = Prop("number", "圆心X坐标（米）"),
                ["cy"]     = Prop("number", "圆心Y坐标（米）"),
                ["radius"] = Prop("number", "半径（米）")
            },
            ["required"] = new JArray("cx", "cy", "radius")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double r = args["radius"]?.Value<double>() ?? 0;
            if (r <= 0)
                return Task.FromResult(ToolResult.Fail($"radius 必须大于 0，当前值：{r}。请提供正数，单位米。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type   = "DrawCircle",
                X      = args["cx"]?.Value<double>() ?? 0,
                Y      = args["cy"]?.Value<double>() ?? 0,
                Radius = r
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 圆已绘制。") : ToolResult.Fail($"绘制圆失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawLineTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawLineTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_line";
        public string Description => "在激活草图中绘制直线。单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["x1"] = Prop("number", "起点X（米）"), ["y1"] = Prop("number", "起点Y（米）"),
                ["x2"] = Prop("number", "终点X（米）"), ["y2"] = Prop("number", "终点Y（米）")
            },
            ["required"] = new JArray("x1", "y1", "x2", "y2")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double x1 = args["x1"]?.Value<double>() ?? 0, y1 = args["y1"]?.Value<double>() ?? 0;
            double x2 = args["x2"]?.Value<double>() ?? 0, y2 = args["y2"]?.Value<double>() ?? 0;
            if (x1 == x2 && y1 == y2)
                return Task.FromResult(ToolResult.Fail("直线起终点重合，无法绘制零长度线段。请检查坐标。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "DrawLine", X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 直线已绘制。") : ToolResult.Fail($"绘制直线失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawRectangleTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawRectangleTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_rectangle";
        public string Description => "在激活草图中绘制矩形（两对角点定义）。单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["x1"] = Prop("number", "角点1 X（米）"), ["y1"] = Prop("number", "角点1 Y（米）"),
                ["x2"] = Prop("number", "角点2 X（米）"), ["y2"] = Prop("number", "角点2 Y（米）")
            },
            ["required"] = new JArray("x1", "y1", "x2", "y2")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double x1 = args["x1"]?.Value<double>() ?? 0, y1 = args["y1"]?.Value<double>() ?? 0;
            double x2 = args["x2"]?.Value<double>() ?? 0, y2 = args["y2"]?.Value<double>() ?? 0;
            if (x1 == x2 || y1 == y2)
                return Task.FromResult(ToolResult.Fail("矩形宽度或高度为零，请检查坐标，x1≠x2 且 y1≠y2。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation { Type = "DrawRectangle", X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 矩形已绘制。") : ToolResult.Fail($"绘制矩形失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawCenterRectangleTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawCenterRectangleTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_center_rectangle";
        public string Description => "在激活草图中以中心点绘制矩形。单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["cx"]     = Prop("number", "中心X（米）"),
                ["cy"]     = Prop("number", "中心Y（米）"),
                ["width"]  = Prop("number", "宽度（米）"),
                ["height"] = Prop("number", "高度（米）")
            },
            ["required"] = new JArray("cx", "cy", "width", "height")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double w = args["width"]?.Value<double>()  ?? 0;
            double h = args["height"]?.Value<double>() ?? 0;
            if (w <= 0 || h <= 0)
                return Task.FromResult(ToolResult.Fail($"width ({w}) 和 height ({h}) 都必须大于 0。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type   = "DrawCenterRectangle",
                X      = args["cx"]?.Value<double>()     ?? 0,
                Y      = args["cy"]?.Value<double>()     ?? 0,
                Width  = w, Height = h
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 中心矩形已绘制。") : ToolResult.Fail($"绘制矩形失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawArcTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawArcTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_arc";
        public string Description => "在激活草图中绘制三点圆弧（起点、弧上中点、终点）。单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["x1"] = Prop("number", "起点X"),  ["y1"] = Prop("number", "起点Y"),
                ["xm"] = Prop("number", "弧中点X"), ["ym"] = Prop("number", "弧中点Y"),
                ["x2"] = Prop("number", "终点X"),  ["y2"] = Prop("number", "终点Y")
            },
            ["required"] = new JArray("x1", "y1", "xm", "ym", "x2", "y2")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type = "DrawArc",
                X1 = args["x1"]?.Value<double>() ?? 0, Y1 = args["y1"]?.Value<double>() ?? 0,
                Xm = args["xm"]?.Value<double>() ?? 0, Ym = args["ym"]?.Value<double>() ?? 0,
                X2 = args["x2"]?.Value<double>() ?? 0, Y2 = args["y2"]?.Value<double>() ?? 0
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 圆弧已绘制。") : ToolResult.Fail($"绘制圆弧失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawPolygonTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawPolygonTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_polygon";
        public string Description => "在激活草图中绘制正多边形（外接圆定义）。单位：米，edges 为边数（3~12）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["cx"]     = Prop("number", "中心X（米）"),
                ["cy"]     = Prop("number", "中心Y（米）"),
                ["radius"] = Prop("number", "外接圆半径（米）"),
                ["sides"]  = new JObject { ["type"] = "integer", ["description"] = "边数（3~12）", ["minimum"] = 3, ["maximum"] = 12 }
            },
            ["required"] = new JArray("cx", "cy", "radius", "sides")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double r = args["radius"]?.Value<double>() ?? 0;
            if (r <= 0) return Task.FromResult(ToolResult.Fail($"radius 必须大于 0，当前值：{r}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type   = "DrawPolygon",
                Cx     = args["cx"]?.Value<double>()  ?? 0,
                Cy     = args["cy"]?.Value<double>()  ?? 0,
                Radius = r,
                Sides  = args["sides"]?.Value<int>()  ?? 6
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 多边形已绘制。") : ToolResult.Fail($"绘制多边形失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawSlotTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawSlotTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_slot";
        public string Description => "在激活草图中绘制腰形槽（两中心端点 + 半径）。单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["x1"] = Prop("number", "左中心X"), ["y1"] = Prop("number", "左中心Y"),
                ["x2"] = Prop("number", "右中心X"), ["y2"] = Prop("number", "右中心Y"),
                ["radius"] = Prop("number", "端部半径（米）")
            },
            ["required"] = new JArray("x1", "y1", "x2", "y2", "radius")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            double r = args["radius"]?.Value<double>() ?? 0;
            if (r <= 0) return Task.FromResult(ToolResult.Fail($"radius 必须大于 0，当前值：{r}。"));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type   = "DrawSlot",
                X1     = args["x1"]?.Value<double>()     ?? 0, Y1 = args["y1"]?.Value<double>() ?? 0,
                X2     = args["x2"]?.Value<double>()     ?? 0.05, Y2 = args["y2"]?.Value<double>() ?? 0,
                Radius = r
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 腰形槽已绘制。") : ToolResult.Fail($"绘制腰形槽失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    public class DrawEllipseTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public DrawEllipseTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "draw_ellipse";
        public string Description => "在激活草图中绘制椭圆（中心 + 长短轴端点）。单位：米。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["cx"] = Prop("number", "中心X"),   ["cy"] = Prop("number", "中心Y"),
                ["ax"] = Prop("number", "长轴端点X"), ["ay"] = Prop("number", "长轴端点Y"),
                ["bx"] = Prop("number", "短轴端点X"), ["by"] = Prop("number", "短轴端点Y")
            },
            ["required"] = new JArray("cx", "cy", "ax", "ay", "bx", "by")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            string preErr = _mem.CheckPre(ToolPre.NeedsSketchOpen);
            if (preErr != null) return Task.FromResult(ToolResult.Fail(preErr));

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type = "DrawEllipse",
                X  = args["cx"]?.Value<double>() ?? 0, Y  = args["cy"]?.Value<double>() ?? 0,
                X1 = args["ax"]?.Value<double>() ?? 0.05, Y1 = args["ay"]?.Value<double>() ?? 0,
                X2 = args["bx"]?.Value<double>() ?? 0,    Y2 = args["by"]?.Value<double>() ?? 0.03
            });
            return Task.FromResult(ok ? ToolResult.Ok("✅ 椭圆已绘制。") : ToolResult.Fail($"绘制椭圆失败：{err}"));
        }
    }

}
