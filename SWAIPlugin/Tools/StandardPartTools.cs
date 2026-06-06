using Newtonsoft.Json.Linq;
using SWAIPlugin.Agent;
using System.Threading.Tasks;
using static SWAIPlugin.Tools.ToolSchemas;

namespace SWAIPlugin.Tools
{
    // =========================================================================
    // 高层标准件工具 —— 螺栓、螺母、垫圈、圆柱
    // 每个工具都会先新建零件，然后完成全部建模，无需手动拼接低层操作。
    // =========================================================================

    /// <summary>
    /// create_bolt：六角头螺栓（GB/T 5782 风格）
    /// 头部和杆部均从 Top 平面出发，分别向上/向下拉伸，保证同轴。
    /// 对边距 ≈ 1.73d，头高 ≈ 0.65d。
    /// </summary>
    public class CreateBoltTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;

        public CreateBoltTool(SwOperationExecutor exec, AgentMemory mem)
        { _exec = exec; _mem = mem; }

        public string Name => "create_bolt";

        public string Description =>
            "创建六角头螺栓（含新建零件）。" +
            "头部与杆部自动同轴：头部向上，杆部向下。" +
            "nominal_diameter=公称直径（米，M10→0.010），length=杆部总长（米）。" +
            "头高≈0.65d，对边距≈1.73d，外接圆半径自动计算。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["nominal_diameter"] = Prop("number", "公称直径（米）：M6=0.006, M10=0.010, M16=0.016"),
                ["length"]           = Prop("number", "杆部总长（米）：50mm=0.05"),
                ["with_chamfer"]     = new JObject
                {
                    ["type"]        = "boolean",
                    ["description"] = "头部是否加顶部倒角，默认 false（暂不支持，保留参数）"
                }
            },
            ["required"] = new JArray("nominal_diameter", "length")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            double d      = args["nominal_diameter"]?.Value<double>() ?? 0;
            double length = args["length"]?.Value<double>()           ?? 0;

            if (d <= 0)
                return Task.FromResult(ToolResult.Fail("nominal_diameter 必须大于 0。示例：M10 → 0.010。"));
            if (length <= 0)
                return Task.FromResult(ToolResult.Fail("length 必须大于 0。示例：50mm → 0.05。"));

            _exec.ResetState();

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type         = "CreateBolt",
                BoreDiameter = d,
                Depth        = length
            });

            if (ok)
            {
                _mem.SwState.HasActiveDocument = true;
                _mem.SwState.IsSketchActive    = false;
                _mem.SwState.FeatureNames.Add("六角头螺栓");
            }

            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ M{d * 1000:F0} 六角头螺栓创建完成，杆长 {length * 1000:F1}mm。头部朝上，杆部朝下，同轴对齐。")
                : ToolResult.Fail($"创建螺栓失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// create_nut：六角螺母（GB/T 6170 风格）
    /// 对边距 ≈ 1.73d，螺母高度 ≈ 0.8d，中心通孔 = 公称直径。
    /// </summary>
    public class CreateNutTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;

        public CreateNutTool(SwOperationExecutor exec, AgentMemory mem)
        { _exec = exec; _mem = mem; }

        public string Name => "create_nut";

        public string Description =>
            "创建六角螺母（含新建零件）。" +
            "nominal_diameter=公称直径（米），nut_height=螺母高度（米，0=按 0.8d 自动计算）。" +
            "对边距≈1.73d，中心贯穿孔直径=公称直径。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["nominal_diameter"] = Prop("number", "公称直径（米）：M10=0.010"),
                ["nut_height"]       = Prop("number", "螺母高度（米），0=自动按 0.8d 计算")
            },
            ["required"] = new JArray("nominal_diameter")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            double d = args["nominal_diameter"]?.Value<double>() ?? 0;
            double h = args["nut_height"]?.Value<double>()       ?? 0;

            if (d <= 0)
                return Task.FromResult(ToolResult.Fail("nominal_diameter 必须大于 0。示例：M10 → 0.010。"));

            double actualH = h > 0 ? h : d * 0.8;
            _exec.ResetState();

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type         = "CreateNut",
                BoreDiameter = d,
                Depth        = h   // 0 = 自动
            });

            if (ok)
            {
                _mem.SwState.HasActiveDocument = true;
                _mem.SwState.IsSketchActive    = false;
                _mem.SwState.FeatureNames.Add("六角螺母");
            }

            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ M{d * 1000:F0} 六角螺母创建完成，高度 {actualH * 1000:F1}mm，中心孔 Ø{d * 1000:F0}mm。")
                : ToolResult.Fail($"创建螺母失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// create_washer：平垫圈（GB/T 97.1 风格）
    /// 外径 ≈ 2.5d，厚度 ≈ 0.2d，内径 = 公称直径 + 5% 间隙。
    /// </summary>
    public class CreateWasherTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;

        public CreateWasherTool(SwOperationExecutor exec, AgentMemory mem)
        { _exec = exec; _mem = mem; }

        public string Name => "create_washer";

        public string Description =>
            "创建平垫圈（含新建零件）。" +
            "nominal_diameter=公称直径（米），outer_diameter=外径（米，0=自动 2.5d），thickness=厚度（米，0=自动 0.2d）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["nominal_diameter"] = Prop("number", "公称直径（米）：M10=0.010"),
                ["outer_diameter"]   = Prop("number", "外径（米），0=自动按 2.5d 计算"),
                ["thickness"]        = Prop("number", "厚度（米），0=自动按 0.2d 计算")
            },
            ["required"] = new JArray("nominal_diameter")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            double d      = args["nominal_diameter"]?.Value<double>() ?? 0;
            double outerD = args["outer_diameter"]?.Value<double>()   ?? 0;
            double thick  = args["thickness"]?.Value<double>()        ?? 0;

            if (d <= 0)
                return Task.FromResult(ToolResult.Fail("nominal_diameter 必须大于 0。示例：M10 → 0.010。"));

            double actualOuter = outerD > 0 ? outerD : d * 2.5;
            double actualThick = thick  > 0 ? thick  : d * 0.2;

            _exec.ResetState();

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type         = "CreateWasher",
                BoreDiameter = d,
                Height       = outerD,   // 0 = 自动
                Thickness    = thick     // 0 = 自动
            });

            if (ok)
            {
                _mem.SwState.HasActiveDocument = true;
                _mem.SwState.IsSketchActive    = false;
                _mem.SwState.FeatureNames.Add("平垫圈");
            }

            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ M{d * 1000:F0} 平垫圈创建完成：外径 Ø{actualOuter * 1000:F1}mm，厚度 {actualThick * 1000:F1}mm。")
                : ToolResult.Fail($"创建垫圈失败：{err}"));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// create_cylinder：快速创建圆柱体（相当于 new_part + 画圆 + 拉伸，一步完成）
    /// </summary>
    public class CreateCylinderTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;

        public CreateCylinderTool(SwOperationExecutor exec, AgentMemory mem)
        { _exec = exec; _mem = mem; }

        public string Name => "create_cylinder";

        public string Description =>
            "快速创建圆柱体（含新建零件）。diameter=直径（米），height=高度（米）。" +
            "等同于 new_part + 画圆 + 拉伸，一步完成，不需要单独操作。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["diameter"] = Prop("number", "直径（米）：50mm=0.05"),
                ["height"]   = Prop("number", "高度（米）：100mm=0.1")
            },
            ["required"] = new JArray("diameter", "height")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            double dia = args["diameter"]?.Value<double>() ?? 0;
            double h   = args["height"]?.Value<double>()   ?? 0;

            if (dia <= 0)
                return Task.FromResult(ToolResult.Fail("diameter 必须大于 0。单位：米。"));
            if (h <= 0)
                return Task.FromResult(ToolResult.Fail("height 必须大于 0。单位：米。"));

            _exec.ResetState();

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type         = "CreateCylinder",
                BoreDiameter = dia,
                Depth        = h
            });

            if (ok)
            {
                _mem.SwState.HasActiveDocument = true;
                _mem.SwState.IsSketchActive    = false;
                _mem.SwState.FeatureNames.Add("圆柱体");
            }

            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ 圆柱体创建完成：Ø{dia * 1000:F1}mm × 高 {h * 1000:F1}mm。")
                : ToolResult.Fail($"创建圆柱体失败：{err}"));
        }
    }
}
