using Newtonsoft.Json.Linq;
using SWAIPlugin.Agent;
using System.Threading.Tasks;

namespace SWAIPlugin.Tools
{
    // =========================================================================
    // 高层齿轮工具 —— 一次调用完成完整建模
    // =========================================================================

    /// <summary>
    /// create_spur_gear：直齿圆柱齿轮
    /// 内部实现：齿坯拉伸 + 单齿槽切割 + 圆形阵列（专业做法）
    /// </summary>
    public class CreateSpurGearTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public CreateSpurGearTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "create_spur_gear";
        public string Description =>
            "创建完整直齿圆柱齿轮（包含新建零件）。" +
            "module=模数（米，如 m2 → 0.002），teeth=齿数，thickness=齿宽（米），" +
            "pressure_angle=压力角（度，默认20），bore_diameter=中心孔直径（米，0=无孔），" +
            "backlash=侧隙（米，默认0），clearance=根部间隙系数（默认0.25）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["module"]         = Prop("number", "模数（米）：m2=0.002, m3=0.003"),
                ["teeth"]          = new JObject { ["type"] = "integer", ["description"] = "齿数（建议 10~200）" },
                ["thickness"]      = Prop("number", "齿宽（米）"),
                ["pressure_angle"] = Prop("number", "压力角（度），默认 20"),
                ["bore_diameter"]  = Prop("number", "中心孔直径（米），0=不打孔"),
                ["backlash"]       = Prop("number", "侧隙（米），默认 0"),
                ["clearance"]      = Prop("number", "齿根间隙系数（默认 0.25）")
            },
            ["required"] = new JArray("module", "teeth", "thickness")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            double module        = args["module"]?.Value<double>()         ?? 0;
            int    teeth         = args["teeth"]?.Value<int>()             ?? 0;
            double thickness     = args["thickness"]?.Value<double>()      ?? 0;
            double pressureAngle = args["pressure_angle"]?.Value<double>() ?? 20.0;
            double bore          = args["bore_diameter"]?.Value<double>()  ?? 0;
            double backlash      = args["backlash"]?.Value<double>()       ?? 0;
            double clearance     = args["clearance"]?.Value<double>()      ?? 0.25;

            // ── 参数验证（防崩溃关键检查）────────────────────────────────
            if (module <= 0)
                return Task.FromResult(ToolResult.Fail($"module 必须大于 0，当前值：{module}。示例：m2 齿轮 → module=0.002。"));
            if (teeth < 6)
                return Task.FromResult(ToolResult.Fail($"teeth 必须 >= 6，当前値：{teeth}。齿数过少会导致严重根切。"));
            if (thickness <= 0)
                return Task.FromResult(ToolResult.Fail($"thickness 必须大于 0，当前值：{thickness}。单位：米。"));
            if (pressureAngle < 10 || pressureAngle > 40)
                return Task.FromResult(ToolResult.Fail($"pressure_angle 应在 10~40°之间，当前值：{pressureAngle}。常用值：20。"));

            // 重置状态，高层工具负责完整建模流程
            _exec.ResetState();

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type          = "CreateSpurGear",
                Module        = module,
                Teeth         = teeth,
                Depth         = thickness,
                PressureAngle = pressureAngle,
                BoreDiameter  = bore,
                Backlash      = backlash,
                Clearance     = clearance
            });

            if (ok)
            {
                _mem.SwState.HasActiveDocument = true;
                _mem.SwState.LastFeatureName   = "SpurGear";
                _mem.SwState.FeatureNames.Add("SpurGear");
            }

            // 包含执行警告
            string warnings = _exec.Warnings.Count > 0
                ? "\n" + string.Join("\n", _exec.Warnings)
                : "";

            return Task.FromResult(ok
                ? ToolResult.Ok(
                    $"✅ 直齿轮建模完成：模数={module*1000:F1}mm，齿数={teeth}，" +
                    $"齿宽={thickness*1000:F1}mm，压力角={pressureAngle}°" +
                    (bore > 0 ? $"，中心孔Ø{bore*1000:F1}mm" : "") + warnings)
                : ToolResult.Fail($"直齿轮建模失败：{err}{warnings}"));
        }

        private static JObject Prop(string type, string desc) =>
            new JObject { ["type"] = type, ["description"] = desc };
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// create_helical_gear：斜齿圆柱齿轮
    /// 实现：法向模数→端面模数换算，然后调用直齿轮近似建模
    /// </summary>
    public class CreateHelicalGearTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public CreateHelicalGearTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "create_helical_gear";
        public string Description =>
            "创建斜齿圆柱齿轮（螺旋角会进行法向模数换算，以直齿近似建模）。" +
            "参数同 create_spur_gear，额外需要 helix_angle（螺旋角，度，通常 15~30）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["module"]         = Prop("number", "法向模数（米）"),
                ["teeth"]          = new JObject { ["type"] = "integer", ["description"] = "齿数" },
                ["thickness"]      = Prop("number", "齿宽（米）"),
                ["helix_angle"]    = Prop("number", "螺旋角（度），通常 15~30"),
                ["pressure_angle"] = Prop("number", "法向压力角（度），默认 20"),
                ["bore_diameter"]  = Prop("number", "中心孔直径（米），0=不打孔"),
                ["backlash"]       = Prop("number", "侧隙（米），默认 0"),
                ["clearance"]      = Prop("number", "齿根间隙系数，默认 0.25")
            },
            ["required"] = new JArray("module", "teeth", "thickness", "helix_angle")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            double module        = args["module"]?.Value<double>()         ?? 0;
            int    teeth         = args["teeth"]?.Value<int>()             ?? 0;
            double thickness     = args["thickness"]?.Value<double>()      ?? 0;
            double helixAngle    = args["helix_angle"]?.Value<double>()    ?? 0;
            double pressureAngle = args["pressure_angle"]?.Value<double>() ?? 20.0;
            double bore          = args["bore_diameter"]?.Value<double>()  ?? 0;
            double backlash      = args["backlash"]?.Value<double>()       ?? 0;
            double clearance     = args["clearance"]?.Value<double>()      ?? 0.25;

            if (module <= 0)
                return Task.FromResult(ToolResult.Fail($"module 必须大于 0，当前值：{module}。"));
            if (teeth < 4)
                return Task.FromResult(ToolResult.Fail($"teeth 必须 >= 4，当前值：{teeth}。"));
            if (thickness <= 0)
                return Task.FromResult(ToolResult.Fail($"thickness 必须大于 0，当前值：{thickness}。"));
            if (helixAngle <= 0 || helixAngle >= 90)
                return Task.FromResult(ToolResult.Fail($"helix_angle 应在 1~89°之间，当前值：{helixAngle}。常用值：15~30。"));

            _exec.ResetState();

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type          = "CreateHelicalGear",
                Module        = module,
                Teeth         = teeth,
                Depth         = thickness,
                HelixAngle    = helixAngle,
                PressureAngle = pressureAngle,
                BoreDiameter  = bore,
                Backlash      = backlash,
                Clearance     = clearance
            });

            if (ok)
            {
                _mem.SwState.HasActiveDocument = true;
                _mem.SwState.LastFeatureName   = "HelicalGear";
            }

            string warnings = _exec.Warnings.Count > 0
                ? "\n" + string.Join("\n", _exec.Warnings)
                : "";

            return Task.FromResult(ok
                ? ToolResult.Ok(
                    $"✅ 斜齿轮建模完成：法向模数={module*1000:F1}mm，齿数={teeth}，" +
                    $"螺旋角={helixAngle}°，齿宽={thickness*1000:F1}mm" + warnings)
                : ToolResult.Fail($"斜齿轮建模失败：{err}{warnings}"));
        }

        private static JObject Prop(string type, string desc) =>
            new JObject { ["type"] = type, ["description"] = desc };
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// create_rack_gear：齿条
    /// </summary>
    public class CreateRackGearTool : ISwTool
    {
        private readonly SwOperationExecutor _exec;
        private readonly AgentMemory _mem;
        public CreateRackGearTool(SwOperationExecutor exec, AgentMemory mem) { _exec = exec; _mem = mem; }

        public string Name        => "create_rack_gear";
        public string Description => "创建齿条（直线传动，与小齿轮啮合）。module=模数（米），teeth=齿数，thickness=齿宽（米），height=齿条高度（米）。";

        public JObject ParameterSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["module"]         = Prop("number", "模数（米）"),
                ["teeth"]          = new JObject { ["type"] = "integer", ["description"] = "齿数（决定长度）" },
                ["thickness"]      = Prop("number", "齿宽（米）"),
                ["height"]         = Prop("number", "齿条总高度（米，齿根线以下实体高度）"),
                ["pressure_angle"] = Prop("number", "压力角（度），默认 20"),
                ["backlash"]       = Prop("number", "侧隙（米），默认 0"),
                ["clearance"]      = Prop("number", "齿根间隙系数，默认 0.25")
            },
            ["required"] = new JArray("module", "teeth", "thickness", "height")
        };

        public Task<ToolResult> ExecuteAsync(JObject args)
        {
            double module        = args["module"]?.Value<double>()         ?? 0.002;
            int    teeth         = args["teeth"]?.Value<int>()             ?? 20;
            double thickness     = args["thickness"]?.Value<double>()      ?? 0.02;
            double height        = args["height"]?.Value<double>()         ?? 0.02;
            double pressureAngle = args["pressure_angle"]?.Value<double>() ?? 20.0;
            double backlash      = args["backlash"]?.Value<double>()       ?? 0;
            double clearance     = args["clearance"]?.Value<double>()      ?? 0.25;

            _exec.ResetState();

            var (ok, err) = _exec.ExecuteSingle(new SwOperation
            {
                Type          = "CreateRackGear",
                Module        = module,
                Teeth         = teeth,
                Depth         = thickness,
                Height        = height,
                PressureAngle = pressureAngle,
                Backlash      = backlash,
                Clearance     = clearance
            });

            if (ok) _mem.SwState.HasActiveDocument = true;

            return Task.FromResult(ok
                ? ToolResult.Ok($"✅ 齿条建模完成：模数={module*1000:F1}mm，齿数={teeth}，齿宽={thickness*1000:F1}mm。")
                : ToolResult.Fail($"齿条建模失败：{err}"));
        }

        private static JObject Prop(string type, string desc) =>
            new JObject { ["type"] = type, ["description"] = desc };
    }
}
