using Newtonsoft.Json;
using System.Collections.Generic;

namespace SWAIPlugin
{
    /// <summary>AI 返回的完整建模方案</summary>
    public class ModelingPlan
    {
        [JsonProperty("description")]
        public string Description { get; set; }

        [JsonProperty("operations")]
        public List<SwOperation> Operations { get; set; }
    }

    /// <summary>单条 SolidWorks 操作，字段按需使用</summary>
    public class SwOperation
    {
        // ── 通用 ──────────────────────────────────────────────────────────
        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("appendSelection")]
        public bool AppendSelection { get; set; }

        // ── SelectPlane / Mirror ───────────────────────────────────────────
        /// <summary>基准面名称：Front / Top / Right</summary>
        [JsonProperty("plane")]
        public string Plane { get; set; }

        // ── DrawCircle / DrawPolygon ───────────────────────────────────────
        /// <summary>圆心 X（米）</summary>
        [JsonProperty("x")]
        public double X { get; set; }

        /// <summary>圆心 Y（米）</summary>
        [JsonProperty("y")]
        public double Y { get; set; }

        /// <summary>半径（米）</summary>
        [JsonProperty("radius")]
        public double Radius { get; set; }

        /// <summary>宽度（米）</summary>
        [JsonProperty("width")]
        public double Width { get; set; }

        /// <summary>高度（米）</summary>
        [JsonProperty("height")]
        public double Height { get; set; }

        // ── DrawPolygon ────────────────────────────────────────────────────
        /// <summary>多边形中心 X</summary>
        [JsonProperty("cx")]
        public double Cx { get; set; }

        /// <summary>多边形中心 Y</summary>
        [JsonProperty("cy")]
        public double Cy { get; set; }

        /// <summary>边数（3~12）</summary>
        [JsonProperty("sides")]
        public int Sides { get; set; }

        // ── DrawLine / DrawRectangle / DrawArc ──────────────────────────────
        [JsonProperty("x1")] public double X1 { get; set; }
        [JsonProperty("y1")] public double Y1 { get; set; }
        [JsonProperty("x2")] public double X2 { get; set; }
        [JsonProperty("y2")] public double Y2 { get; set; }

        // ── DrawArc（三点弧中点）─────────────────────────────────────────────
        [JsonProperty("xm")] public double Xm { get; set; }
        [JsonProperty("ym")] public double Ym { get; set; }

        // ── Extrude ────────────────────────────────────────────────────────
        /// <summary>拉伸深度（米）</summary>
        [JsonProperty("depth")]
        public double Depth { get; set; }

        [JsonProperty("flipDirection")]
        public bool FlipDirection { get; set; }

        [JsonProperty("twoDirection")]
        public bool TwoDirection { get; set; }

        /// <summary>双向拉伸时第二方向深度（米）</summary>
        [JsonProperty("depth2")]
        public double Depth2 { get; set; }

        // ── CutExtrude ────────────────────────────────────────────────────
        [JsonProperty("throughAll")]
        public bool ThroughAll { get; set; }

        // ── Revolve ────────────────────────────────────────────────────────
        /// <summary>旋转角度（度）</summary>
        [JsonProperty("angle")]
        public double Angle { get; set; }

        // ── Fillet ────────────────────────────────────────────────────────
        // radius 字段复用 Radius

        // ── Chamfer ───────────────────────────────────────────────────────
        [JsonProperty("distance")]
        public double Distance { get; set; }

        // ── Shell ─────────────────────────────────────────────────────────
        [JsonProperty("thickness")]
        public double Thickness { get; set; }

        // ── LinearPattern ─────────────────────────────────────────────────
        [JsonProperty("dx")]     public double Dx     { get; set; }
        [JsonProperty("countX")] public int    CountX { get; set; }
        [JsonProperty("dy")]     public double Dy     { get; set; }
        [JsonProperty("countY")] public int    CountY { get; set; }

        // ── Gear ──────────────────────────────────────────────────────────
        [JsonProperty("module")]
        public double Module { get; set; }

        [JsonProperty("teeth")]
        public int Teeth { get; set; }

        [JsonProperty("pressureAngle")]
        public double PressureAngle { get; set; }

        [JsonProperty("boreDiameter")]
        public double BoreDiameter { get; set; }

        [JsonProperty("backlash")]
        public double Backlash { get; set; }

        [JsonProperty("clearance")]
        public double Clearance { get; set; }
        [JsonProperty("helixAngle")]
        public double HelixAngle { get; set; }
        // ── AddDimension（保留） ──────────────────────────────────────────
        [JsonProperty("value")]
        public double Value { get; set; }

        [JsonProperty("entity")]
        public string Entity { get; set; }
    }

    /// <summary>AI 统一响应（建模 or 对话）</summary>
    public class AIResponse
    {
        /// <summary>"model" = 建模指令；"chat" = 对话回复</summary>
        [JsonProperty("mode")]
        public string Mode { get; set; }

        /// <summary>对话模式：AI 回答的文字</summary>
        [JsonProperty("text")]
        public string Text { get; set; }

        /// <summary>建模模式：方案简述</summary>
        [JsonProperty("description")]
        public string Description { get; set; }

        /// <summary>建模模式：操作序列</summary>
        [JsonProperty("operations")]
        public List<SwOperation> Operations { get; set; }
    }
}
