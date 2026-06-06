using SWAIPlugin.Agent;
using SWAIPlugin.Tools;

namespace SWAIPlugin
{
    /// <summary>
    /// 工具工厂：集中注册所有工具，是唯一需要修改的地方（新增工具时在此添加一行）。
    /// AgentOrchestrator、ChatTaskPane 不感知具体工具类型。
    /// </summary>
    public static class ToolFactory
    {
        /// <summary>
        /// 创建已填充所有工具的 ToolRegistry 实例。
        /// </summary>
        public static ToolRegistry CreateRegistry(SwOperationExecutor executor, AgentMemory memory)
        {
            var reg = new ToolRegistry();

            // ── 控制类（必须注册，Agent 通过它们终止循环）────────────────
            reg.Register(new FinishTool());
            reg.Register(new AskUserTool());

            // ── 文档 + 查询 ───────────────────────────────────────────────
            reg.Register(new NewPartTool(executor));
            reg.Register(new GetSwStateTool(memory));
            reg.Register(new ListFeaturesTool(executor));
            reg.Register(new InspectModelTool(executor));

            // ── 草图 ──────────────────────────────────────────────────────
            reg.Register(new SelectPlaneTool(executor, memory));
            reg.Register(new InsertSketchTool(executor, memory));
            reg.Register(new CloseSketchTool(executor, memory));
            reg.Register(new DrawCircleTool(executor, memory));
            reg.Register(new DrawLineTool(executor, memory));
            reg.Register(new DrawRectangleTool(executor, memory));
            reg.Register(new DrawCenterRectangleTool(executor, memory));
            reg.Register(new DrawArcTool(executor, memory));
            reg.Register(new DrawPolygonTool(executor, memory));
            reg.Register(new DrawSlotTool(executor, memory));
            reg.Register(new DrawEllipseTool(executor, memory));

            // ── 特征 ──────────────────────────────────────────────────────
            reg.Register(new ExtrudeTool(executor, memory));
            reg.Register(new RevolveTool(executor, memory));
            reg.Register(new CutExtrudeTool(executor, memory));
            reg.Register(new FilletTool(executor, memory));
            reg.Register(new ChamferTool(executor, memory));
            reg.Register(new ShellTool(executor, memory));
            reg.Register(new MirrorTool(executor, memory));
            reg.Register(new LinearPatternTool(executor, memory));
            reg.Register(new CircularPatternTool(executor, memory));

            // ── 高层齿轮（一键建模）──────────────────────────────────────
            reg.Register(new CreateSpurGearTool(executor, memory));
            reg.Register(new CreateHelicalGearTool(executor, memory));
            reg.Register(new CreateRackGearTool(executor, memory));

            // ── 高层标准件（一键建模）────────────────────────────────────
            reg.Register(new CreateBoltTool(executor, memory));
            reg.Register(new CreateNutTool(executor, memory));
            reg.Register(new CreateWasherTool(executor, memory));
            reg.Register(new CreateCylinderTool(executor, memory));

            // ── 恢复类（错误急救）────────────────────────────────────────
            reg.Register(new UndoTool(executor, memory));
            reg.Register(new RecoverSketchTool(executor, memory));
            reg.Register(new ReadSwLogTool());

            // ── 扩展：只需在此处添加新工具 ───────────────────────────────
            // reg.Register(new MyNewTool(executor));

            return reg;
        }
    }
}
