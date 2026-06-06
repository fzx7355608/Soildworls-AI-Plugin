using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace SWAIPlugin
{
    /// <summary>从 SolidWorks 实际读取的状态（不依赖 AgentMemory 缓存）</summary>
    public class ActualSwState
    {
        public bool HasActiveDocument { get; set; }
        public bool IsSketchActive    { get; set; }
        public int  DocumentType      { get; set; }   // 1=Part, 2=Assembly, 3=Drawing
        public int  FeatureCount      { get; set; }
    }
    /// <summary>
    /// 将 AI 生成的操作序列（ModelingPlan）逐条调用 SolidWorks API 执行。
    /// </summary>
    public class SwOperationExecutor
    {
        private struct Point2D
        {
            public double X;
            public double Y;

            public Point2D(double x, double y)
            {
                X = x;
                Y = y;
            }
        }

        private readonly ISldWorks _swApp;
        private IModelDoc2 _doc;
        private IFeature _lastFeature;
        private IFeature _lastClosedSketch;  // 缓存最近关闭的草图，避免反复遍历特征树

        public string LastError { get; private set; }

        /// <summary>执行过程中跳过但不致命的操作警告列表</summary>
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>逐步执行日志（每条操作的执行结果）</summary>
        public List<string> Log { get; } = new List<string>();

        private int _stepTotal;
        private int _stepCurrent;

        // UI 控件引用，用于将 COM 调用强制编排回 STA 线程
        private readonly Control _uiControl;

        /// <summary>供工具层在 RunOnSta 内直接调用 COM 属性时使用</summary>
        public ISldWorks SwApp => _swApp;

        public SwOperationExecutor(ISldWorks swApp, Control uiControl = null)
        {
            _swApp     = swApp;
            _uiControl = uiControl;
        }

        /// <summary>
        /// 将操作强制在 STA（UI）线程上执行。
        /// SolidWorks COM 对象属于 STA，async/await 可能让后续代码运行在
        /// 线程池（MTA）线程上，导致 mscorlib 崩溃。
        /// 当检测到当前线程需要跨公寓调用时，通过 Control.Invoke 切回正确线程。
        /// </summary>
        public T RunOnSta<T>(Func<T> func)
        {
            if (_uiControl != null && _uiControl.IsHandleCreated && _uiControl.InvokeRequired)
            {
                try
                {
                    return (T)_uiControl.Invoke(func);
                }
                catch (System.Reflection.TargetInvocationException tie)
                {
                    // Control.Invoke 将内部异常包装为 TargetInvocationException
                    // 解包后重新抛出，保留原始堆栈信息
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo
                        .Capture(tie.InnerException ?? tie).Throw();
                    throw; // 不可达，编译器要求
                }
            }
            return func();
        }

        public void RunOnSta(Action action)
        {
            if (_uiControl != null && _uiControl.IsHandleCreated && _uiControl.InvokeRequired)
            {
                try
                {
                    _uiControl.Invoke(action);
                }
                catch (System.Reflection.TargetInvocationException tie)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo
                        .Capture(tie.InnerException ?? tie).Throw();
                    throw;
                }
            }
            else
            {
                action();
            }
        }

        // =================================================================
        // 公共入口
        // =================================================================

        /// <summary>
        /// Agent 工具层调用：执行单条操作，保留 _doc/_lastFeature 状态。
        /// 返回 (true, null) 表示成功；(false, errorMsg) 表示失败。
        /// 失败时自动追加插件日志末尾，帮助 AI 理解真实原因。
        /// </summary>
        public (bool ok, string error) ExecuteSingle(SwOperation op)
        {
            return RunOnSta(() =>
            {
                LastError = null;
                try
                {
                    bool ok = Dispatch(op);
                    if (ok) return (true, (string)null);

                    string err = LastError ?? $"{op.Type} 失败（原因未知）";
                    return (false, AppendRecentLog(err));
                }
                catch (Exception ex)
                {
                    string err = $"{op.Type} 异常：{ex.Message}";
                    return (false, AppendRecentLog(err));
                }
            });
        }

        /// <summary>
        /// 执行返回文本信息的查询操作（只读，不修改文档）。
        /// 返回 (true, 数据文本) 表示成功；(false, 错误消息) 表示失败。
        /// </summary>
        public (bool ok, string result) ExecuteQuery(string queryType)
        {
            return RunOnSta(() =>
            {
                try
                {
                    switch (queryType?.ToLowerInvariant())
                    {
                        case "listfeatures":  return (true, DoListFeatures());
                        case "inspectmodel":  return (true, DoGetModelInfo());
                        default: return (false, $"未知查询类型：{queryType}");
                    }
                }
                catch (Exception ex)
                {
                    return (false, $"查询操作异常：{ex.Message}");
                }
            });
        }

        /// <summary>
        /// 读取插件日志文件末尾最多 N 行，追加到错误消息里。
        /// 让 AI 能看到 SolidWorks 的真实报错原因。
        /// </summary>
        private string AppendRecentLog(string baseError, int tailLines = 8)
        {
            // 优先从内存 Log 取，避免读文件 I/O
            if (Log.Count > 0)
            {
                int start = Math.Max(0, Log.Count - tailLines);
                string logTail = string.Join("\n", Log.GetRange(start, Log.Count - start));
                return $"{baseError}\n── 执行日志 ──\n{logTail}";
            }
            return baseError;
        }

        /// <summary>
        /// 重置文档状态（Agent 开始新任务时调用）
        /// </summary>
        public void ResetState()
        {
            RunOnSta(() =>
            {
                _doc              = null;
                _lastFeature      = null;
                _lastClosedSketch = null;
                LastError         = null;
                Warnings.Clear();
                Log.Clear();
            });
        }

        /// <summary>
        /// 从 SolidWorks 实际状态中读取当前情况（比 AgentMemory 缓存更可靠）。
        /// 调用 COM 属性，保证失败也不抛出。
        /// </summary>
        public ActualSwState QueryActualState()
        {
            return RunOnSta(() =>
            {
            var st = new ActualSwState();
            try
            {
                // 获取 active doc（可能是 null）
                IModelDoc2 active = null;
                try { active = (IModelDoc2)_swApp.ActiveDoc; } catch { }

                st.HasActiveDocument = (active != null);
                if (active == null) return st;

                // 文档类型：1=Part, 2=Assembly, 3=Drawing
                try { st.DocumentType = active.GetType(); } catch { }

                // 草图是否激活
                try
                {
                    var skMgr = active.SketchManager;
                    st.IsSketchActive = (skMgr?.ActiveSketch != null);
                }
                catch { }

                // 特征数量
                try
                {
                    var fmgr = active.FeatureManager;
                    int n = fmgr.GetFeatureCount(true);
                    st.FeatureCount = n;
                }
                catch { }
            }
            catch { }
            return st;
            }); // RunOnSta
        }

        public bool Execute(ModelingPlan plan)
        {
            LastError = null;
            Warnings.Clear();
            Log.Clear();
            _doc         = null;
            _lastFeature = null;
            _stepTotal   = plan.Operations.Count;
            _stepCurrent = 0;

            foreach (var op in plan.Operations)
            {
                _stepCurrent++;
                try
                {
                    bool ok = Dispatch(op);
                    if (!ok)
                    {
                        Log.Add($"[{_stepCurrent}/{_stepTotal}] ❌ {op.Type} → {LastError}");
                        return false;
                    }
                    // 不记录纯草图等高频零散步骤以免日志爆炸
                    if (ShouldLogOp(op.Type))
                        Log.Add($"[{_stepCurrent}/{_stepTotal}] ✓ {op.Type}");
                }
                catch (Exception ex)
                {
                    LastError = $"操作 [{op.Type}] 异常：{ex.Message}";
                    Log.Add($"[{_stepCurrent}/{_stepTotal}] ❌ {op.Type} → 异常：{ex.Message}");
                    return false;
                }
            }
            return true;
        }

        private static bool ShouldLogOp(string type)
        {
            switch ((type ?? string.Empty).ToLowerInvariant())
            {
                case "newpart":
                case "extrude":
                case "revolve":
                case "cutextrude":
                case "fillet":
                case "chamfer":
                case "shell":
                case "mirror":
                case "linearpattern":
                case "circularpattern":
                case "createspurgear":
                case "createrackgear":
                case "renamelastfeature":
                case "createbolt":
                case "createnut":
                case "createwasher":
                case "createcylinder":
                    return true;
                default:
                    return false;
            }
        }

        // =================================================================
        // 调度
        // =================================================================

        private bool Dispatch(SwOperation op)
        {
            switch (op.Type?.ToLowerInvariant())
            {
                case "newpart":         return DoNewPart();
                case "selectplane":     return DoSelectPlane(op.Plane);
                case "clearselection":  return DoClearSelection();
                case "selectfeature":   return DoSelectFeature(op.Entity, op.AppendSelection);
                case "renamelastfeature": return DoRenameLastFeature(op.Name);
                case "insertsketch":    return DoInsertSketch();
                case "drawpoint":       return DoDrawPoint(op.X, op.Y);
                case "drawcircle":      return DoDrawCircle(op.X, op.Y, op.Radius);
                case "drawarc":         return DoDrawArc(op.X1, op.Y1, op.Xm, op.Ym, op.X2, op.Y2);
                case "drawline":        return DoDrawLine(op.X1, op.Y1, op.X2, op.Y2);
                case "drawcenterline":  return DoDrawCenterline(op.X1, op.Y1, op.X2, op.Y2);
                case "drawrectangle":   return DoDrawRectangle(op.X1, op.Y1, op.X2, op.Y2);
                case "drawcenterrectangle": return DoDrawCenterRectangle(op.X, op.Y, op.Width, op.Height);
                case "drawellipse":     return DoDrawEllipse(op.X, op.Y, op.X1, op.Y1, op.X2, op.Y2);
                case "drawpolygon":     return DoDrawPolygon(op.Cx, op.Cy, op.Radius, op.Sides);
                case "drawslot":        return DoDrawSlot(op.X1, op.Y1, op.X2, op.Y2, op.Radius);
                case "closesketch":     return DoCloseSketch();
                case "extrude":         return DoExtrude(op.Depth, op.FlipDirection, op.TwoDirection, op.Depth2);
                case "revolve":         return DoRevolve(op.Angle);
                case "cutextrude":      return DoCutExtrude(op.Depth, op.ThroughAll);
                case "fillet":          return DoFillet(op.Radius);
                case "chamfer":         return DoChamfer(op.Distance);
                case "shell":           return DoShell(op.Thickness);
                case "mirror":          return DoMirror(op.Plane);
                case "linearpattern":   return DoLinearPattern(op.Dx, op.CountX, op.Dy, op.CountY);
                case "circularpattern": return DoCircularPattern(op.CountX, op.Angle);
                case "createspurgear":    return DoCreateSpurGear(op.Module, op.Teeth, op.Depth, op.PressureAngle, op.BoreDiameter, op.Backlash, op.Clearance);
                case "createhelicalgear": return DoCreateHelicalGear(op.Module, op.Teeth, op.Depth, op.HelixAngle, op.PressureAngle, op.BoreDiameter, op.Backlash, op.Clearance);
                case "createrackgear":    return DoCreateRackGear(op.Module, op.Teeth, op.Depth, op.Height, op.PressureAngle, op.Backlash, op.Clearance);
                // ── 标准件（高层一键建模）────────────────────────────────
                case "createbolt":     return DoCreateBolt(op.BoreDiameter, op.Depth);
                case "createnut":      return DoCreateNut(op.BoreDiameter, op.Depth);
                case "createwasher":   return DoCreateWasher(op.BoreDiameter, op.Height, op.Thickness);
                case "createcylinder": return DoCreateCylinder(op.BoreDiameter, op.Depth);
                case "adddimension":    return true;   // 草图约束由 AI 尺寸隐含，暂跳过
                default:
                    LastError = $"未知操作类型：{op.Type}";
                    return false;
            }
        }

        // =================================================================
        // 各操作实现
        // =================================================================

        #region 新建零件

        private bool DoNewPart()
        {
            string tpl = FindPartTemplate();
            if (tpl == null)
            {
                LastError = "找不到零件模板（.prtdot）。\n" +
                            "请在 SolidWorks「选项 › 文件位置 › 文件模板」中确认路径。";
                return false;
            }

            _doc = (IModelDoc2)_swApp.NewDocument(tpl, 0, 0, 0);
            if (_doc == null)
            {
                LastError = "NewDocument 失败，请检查 SolidWorks 是否正常运行。";
                return false;
            }
            return true;
        }

        private string FindPartTemplate()
        {
            // 1. 优先读取 SW 用户首选项里配置的默认零件模板
            try
            {
                string pref = _swApp.GetUserPreferenceStringValue(
                    (int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
                if (!string.IsNullOrEmpty(pref) && File.Exists(pref))
                    return pref;
            }
            catch { }

            // 2. 动态扫描 ProgramData 下所有 SolidWorks 版本的 templates 目录
            //    匹配所有 .prtdot 文件，优先选 gb_ 开头（中国标准模板）
            string[] dataBases = new[]
            {
                @"C:\ProgramData\SolidWorks",
                @"D:\ProgramData\SolidWorks",
            };
            string bestMatch = null;
            foreach (var dataBase in dataBases)
            {
                if (!Directory.Exists(dataBase)) continue;
                foreach (var verDir in Directory.GetDirectories(dataBase, "SOLIDWORKS*"))
                {
                    string tplDir = Path.Combine(verDir, "templates");
                    if (!Directory.Exists(tplDir)) continue;
                    foreach (var f in Directory.GetFiles(tplDir, "*.prtdot"))
                    {
                        // gb_ 开头的中国标准模板优先返回
                        if (Path.GetFileName(f).StartsWith("gb_",
                                StringComparison.OrdinalIgnoreCase))
                            return f;
                        bestMatch = bestMatch ?? f;
                    }
                }
            }
            if (bestMatch != null) return bestMatch;

            // 3. 兜底：SW 安装目录 lang 下的文件（包含 Tutorial 子目录中的模板）
            string[] installBases = new[]
            {
                @"D:\Program Files\SOLIDWORKS Corp20\SOLIDWORKS\lang\chinese-simplified",
                @"D:\Program Files\SOLIDWORKS Corp20\SOLIDWORKS\lang\english",
                @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\lang\chinese-simplified",
                @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\lang\english",
            };
            foreach (var lb in installBases)
            {
                // 先找非 Tutorial 目录
                if (Directory.Exists(lb))
                {
                    foreach (var f in Directory.GetFiles(lb, "*.prtdot"))
                        return f;
                    // 再找 Tutorial 子目录
                    string tut = Path.Combine(lb, "Tutorial");
                    if (Directory.Exists(tut))
                        foreach (var f in Directory.GetFiles(tut, "*.prtdot"))
                            return f;
                }
            }

            return null;
        }

        #endregion

        #region 基准面 / 草图

        private bool DoSelectPlane(string plane)
        {
            EnsureDoc();

            // 中英文映射
            string[] namesToTry = MapPlaneName(plane);

            foreach (var n in namesToTry)
            {
                bool ok = _doc.Extension.SelectByID2(n, "PLANE", 0, 0, 0, false, 0, null, 0);
                if (ok) return true;
            }

            LastError = $"无法选择基准面「{plane}」，请确认 SolidWorks 界面语言与操作名称匹配。";
            return false;
        }

        private bool DoClearSelection()
        {
            EnsureDoc();
            _doc.ClearSelection2(true);
            return true;
        }

        private bool DoSelectFeature(string featureName, bool appendSelection)
        {
            EnsureDoc();
            if (string.IsNullOrWhiteSpace(featureName))
            {
                LastError = "SelectFeature 缺少 entity/特征名";
                return false;
            }

            var feature = FindFeatureByName(featureName);
            if (feature == null)
            {
                LastError = $"找不到特征：{featureName}";
                return false;
            }

            bool ok = feature.Select2(appendSelection, -1);
            if (!ok)
            {
                LastError = $"无法选择特征：{featureName}";
                return false;
            }

            _lastFeature = feature;
            return true;
        }

        private bool DoRenameLastFeature(string name)
        {
            EnsureDoc();
            if (_lastFeature == null)
            {
                LastError = "当前没有可命名的最后一个特征。请先创建拉伸、旋转或切除等特征。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                LastError = "RenameLastFeature 缺少 name";
                return false;
            }

            try
            {
                _lastFeature.Name = name.Trim();
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"重命名特征失败：{ex.Message}";
                return false;
            }
        }

        private static string[] MapPlaneName(string plane)
        {
            string p = (plane ?? string.Empty).Trim().ToLowerInvariant();
            switch (p)
            {
                case "front":
                case "前":
                case "前视":
                case "前视基准面":
                    return new[] { "前视基准面", "Front Plane" };
                case "top":
                case "上":
                case "俯视":
                case "上视":
                case "上视基准面":
                    return new[] { "上视基准面", "Top Plane" };
                case "right":
                case "右":
                case "右视":
                case "右视基准面":
                    return new[] { "右视基准面", "Right Plane" };
                default:
                    return new[] { plane };
            }
        }

        private bool DoInsertSketch()
        {
            EnsureDoc();
            // 若已在草图编辑模式则不重复进入
            if (_doc.SketchManager.ActiveSketch != null) return true;
            _doc.SketchManager.InsertSketch(true);
            return true;
        }

        private bool DoCloseSketch()
        {
            EnsureDoc();
            // 仅当实际处于草图编辑状态时才退出，避免状态紊乱
            if (_doc.SketchManager.ActiveSketch == null) return true;
            _doc.SketchManager.InsertSketch(true); // 再次调用 = 退出草图
            // 验证草图是否成功退出
            if (_doc.SketchManager.ActiveSketch != null)
            {
                LastError = "关闭草图失败：草图仍处于编辑状态，可能含有开放轮廓或无效几何体。";
                return false;
            }
            // 缓存刚关闭的草图特征，供后续 EnsureLastSketchSelected 直接使用
            // InsertSketch(true) 关闭后 SW 通常会选中该草图，获取选中对象即可
            try
            {
                var selMgr = _doc.ISelectionManager;
                if (selMgr != null && selMgr.GetSelectedObjectCount2(-1) > 0)
                {
                    _lastClosedSketch = selMgr.GetSelectedObject6(1, -1) as IFeature;
                }
            }
            catch { }
            return true;
        }

        /// <summary>
        /// 确保最后一个草图特征处于选中状态。
        /// FeatureExtrusion2 / FeatureCut3 等特征操作要求草图已被选中，
        /// 否则会静默返回 null。InsertSketch(true) 退出草图后通常会自动选中，
        /// 但在某些 SolidWorks 版本或多操作流程中，选区可能丢失。
        /// 此方法作为兜底保证。
        /// </summary>
        private void EnsureLastSketchSelected()
        {
            try
            {
                // 如果当前已有选中对象，假定是刚关闭的草图，不干扰
                if (_doc.ISelectionManager != null &&
                    _doc.ISelectionManager.GetSelectedObjectCount2(-1) > 0)
                    return;

                // 优先用缓存的草图特征（DoCloseSketch 中保存的）
                if (_lastClosedSketch != null)
                {
                    try
                    {
                        _lastClosedSketch.Select2(false, 0);
                        Log.Add($"[选区修复] 使用缓存草图: {_lastClosedSketch.Name}");
                        return;
                    }
                    catch { _lastClosedSketch = null; }
                }

                // 兜底：遍历特征树找到最后一个草图特征
                IFeature feat = (IFeature)_doc.FirstFeature();
                IFeature lastSketch = null;
                while (feat != null)
                {
                    string tn = feat.GetTypeName2();
                    if (tn == "ProfileFeature" || tn == "3DProfileFeature")
                        lastSketch = feat;
                    feat = (IFeature)feat.GetNextFeature();
                }

                if (lastSketch != null)
                {
                    lastSketch.Select2(false, 0);
                    Log.Add($"[选区修复] 遍历找到草图: {lastSketch.Name}");
                }
            }
            catch { }
        }

        /// <summary>
        /// 拉伸 / 切除前置检查：确保已退出草图编辑模式。
        /// SolidWorks 在草图未关闭时调用 FeatureExtrusion2 / FeatureCut3 会直接返回 null。
        /// </summary>
        private bool CheckNotInSketchMode(string operationName)
        {
            EnsureDoc();
            if (_doc.SketchManager.ActiveSketch == null) return true;
            LastError = $"{operationName} 失败前置检查：当前仍在草图编辑模式中。" +
                        "请先关闭草图（CloseSketch）再执行特征操作。";
            return false;
        }

        /// <summary>
        /// 检查最近关闭的草图是否包含可拉伸的轮廓（实体数量 > 0）。
        /// 若草图为空则直接报错，避免 SolidWorks 创建空特征后崩溃。
        /// </summary>
        private bool CheckLastSketchHasEntities(string operationName)
        {
            try
            {
                // 优先用缓存，避免重复遍历特征树
                IFeature lastSketchFeat = _lastClosedSketch;
                if (lastSketchFeat == null)
                {
                    IFeature feat = (IFeature)_doc.FirstFeature();
                    while (feat != null)
                    {
                        string typeName = feat.GetTypeName2();
                        if (typeName == "ProfileFeature" || typeName == "3DProfileFeature")
                            lastSketchFeat = feat;
                        feat = (IFeature)feat.GetNextFeature();
                    }
                }
                if (lastSketchFeat == null) return true;

                ISketch sk = lastSketchFeat.GetSpecificFeature2() as ISketch;
                if (sk == null) return true;

                object[] segs = sk.GetSketchSegments() as object[];
                int segCount = segs?.Length ?? 0;
                Log.Add($"[草图检查] {operationName}：草图实体数量 = {segCount}");
                if (segCount == 0)
                {
                    LastError = $"{operationName} 失败前置检查：草图为空（0 个实体），无法创建特征。";
                    return false;
                }
            }
            catch { /* 检查失败不拦截主流程 */ }
            return true;
        }

        #endregion

        #region 草图图元

        private bool DoDrawPoint(double x, double y)
        {
            EnsureDoc();
            var point = _doc.SketchManager.CreatePoint(x, y, 0);
            if (point == null) { LastError = "CreatePoint 失败"; return false; }
            return true;
        }

        private bool DoDrawCircle(double cx, double cy, double r)
        {
            EnsureDoc();
            if (r <= 0) { LastError = "圆半径必须大于 0"; return false; }
            var seg = _doc.SketchManager.CreateCircle(cx, cy, 0, cx + r, cy, 0);
            if (seg == null) { LastError = "CreateCircle 失败"; return false; }
            return true;
        }

        private bool DoDrawArc(double x1, double y1, double xm, double ym, double x2, double y2)
        {
            EnsureDoc();
            // CreateArc: centerX,Y,Z, startX,Y,Z, endX,Y,Z, dir
            // 用三点弧辅助计算圆心较复杂，这里用 CreateArc2 three-point 版本
            _doc.SketchManager.Create3PointArc(x1, y1, 0, x2, y2, 0, xm, ym, 0);
            return true;
        }

        private bool DoDrawLine(double x1, double y1, double x2, double y2)
        {
            EnsureDoc();
            var seg = _doc.SketchManager.CreateLine(x1, y1, 0, x2, y2, 0);
            if (seg == null) { LastError = "CreateLine 失败"; return false; }
            return true;
        }

        private bool DoDrawCenterline(double x1, double y1, double x2, double y2)
        {
            EnsureDoc();
            var seg = _doc.SketchManager.CreateLine(x1, y1, 0, x2, y2, 0);
            if (seg == null) { LastError = "CreateCenterline 失败"; return false; }

            try
            {
                ((SketchSegment)seg).ConstructionGeometry = true;
            }
            catch
            {
                Warnings.Add("⚠ 中心线已按普通线段创建，未能切换为构造线。若后续旋转失败，请在 SW 中手动设为中心线。");
            }
            return true;
        }

        private bool DoDrawRectangle(double x1, double y1, double x2, double y2)
        {
            EnsureDoc();
            // 用 CornerRectangle API（比4条线更可靠，SW 自动添加几何约束）
            var segs = _doc.SketchManager.CreateCornerRectangle(x1, y1, 0, x2, y2, 0) as object[];
            if (segs != null && segs.Length > 0) return true;
            // 兜底：手动4条线
            _doc.SketchManager.CreateLine(x1, y1, 0, x2, y1, 0);
            _doc.SketchManager.CreateLine(x2, y1, 0, x2, y2, 0);
            _doc.SketchManager.CreateLine(x2, y2, 0, x1, y2, 0);
            _doc.SketchManager.CreateLine(x1, y2, 0, x1, y1, 0);
            return true;
        }

        private bool DoDrawCenterRectangle(double cx, double cy, double width, double height)
        {
            EnsureDoc();
            if (width <= 0 || height <= 0)
            {
                LastError = "中心矩形的 width 和 height 必须大于 0";
                return false;
            }

            double halfW = width / 2.0;
            double halfH = height / 2.0;
            return DoDrawRectangle(cx - halfW, cy - halfH, cx + halfW, cy + halfH);
        }

        private bool DoDrawEllipse(double cx, double cy, double majorX, double majorY, double minorX, double minorY)
        {
            EnsureDoc();
            var seg = _doc.SketchManager.CreateEllipse(
                cx, cy, 0,
                majorX, majorY, 0,
                minorX, minorY, 0);
            if (seg == null) { LastError = "CreateEllipse 失败"; return false; }
            return true;
        }

        private bool DoDrawPolygon(double cx, double cy, double r, int sides)
        {
            EnsureDoc();
            if (sides < 3 || sides > 12) sides = 6;
            if (r <= 0) r = 0.025;

            double step = 2 * Math.PI / sides;
            for (int i = 0; i < sides; i++)
            {
                double a1 = i * step, a2 = (i + 1) * step;
                double px1 = cx + r * Math.Cos(a1), py1 = cy + r * Math.Sin(a1);
                double px2 = cx + r * Math.Cos(a2), py2 = cy + r * Math.Sin(a2);
                _doc.SketchManager.CreateLine(px1, py1, 0, px2, py2, 0);
            }
            return true;
        }

        private bool DoDrawSlot(double x1, double y1, double x2, double y2, double radius)
        {
            EnsureDoc();
            if (radius <= 0) { LastError = "槽形圆弧半径必须大于 0"; return false; }

            // 手动绘制直槽（两条直线 + 两段半圆弧）
            double dx = x2 - x1, dy = y2 - y1;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-10)
                return DoDrawCircle(x1, y1, radius);

            double nx = -dy / len, ny = dx / len; // 法向
            double ux = dx / len, uy = dy / len;  // 方向

            double ax = x1 + nx * radius, ay = y1 + ny * radius;
            double bx = x2 + nx * radius, by_ = y2 + ny * radius;
            double cx2 = x2 - nx * radius, cy2 = y2 - ny * radius;
            double dx2 = x1 - nx * radius, dy2 = y1 - ny * radius;

            _doc.SketchManager.CreateLine(ax, ay, 0, bx, by_, 0);
            _doc.SketchManager.CreateLine(cx2, cy2, 0, dx2, dy2, 0);
            // 端部半圆弧（三点弧）
            _doc.SketchManager.Create3PointArc(bx, by_, 0, cx2, cy2, 0, x2 + ux * radius, y2 + uy * radius, 0);
            _doc.SketchManager.Create3PointArc(dx2, dy2, 0, ax, ay, 0, x1 - ux * radius, y1 - uy * radius, 0);
            return true;
        }

        #endregion

        #region 特征

        private bool DoExtrude(double depth, bool flip, bool twoDir, double depth2)
        {
            EnsureDoc();

            // ── 拉伸前置检查 ────────────────────────────────────────────────────
            if (!CheckNotInSketchMode("Extrude")) return false;
            if (!CheckLastSketchHasEntities("Extrude")) return false;
            EnsureLastSketchSelected();

            if (depth <= 0) depth = 0.01;
            if (twoDir && depth2 <= 0) depth2 = depth;

            // FeatureExtrusion2 参数顺序（SolidWorks 2012+）：
            //   Sd, Flip, Dir, T1, T2, D1, D2,
            //   Dchk1, Dchk2, Ddir1, Ddir2, Dds1, Dds2,
            //   OffsetReverse1, OffsetReverse2,
            //   TranslateSurface1, TranslateSurface2,
            //   Merge, UseFeatScope, UseAutoSelect,
            //   T0, StartDs, FlipStartDs
            object result = _doc.FeatureManager.FeatureExtrusion2(
                !twoDir,    // Sd: 单向
                flip,       // Flip: 反向
                false,      // Dir: 沿草图法线方向拉伸（不翻转）
                (short)swEndConditions_e.swEndCondBlind,  // T1
                (short)swEndConditions_e.swEndCondBlind,  // T2
                depth,      // D1
                twoDir ? depth2 : 0.0,  // D2
                false, false, false, false,
                0.0, 0.0,
                false, false, false, false,
                true,   // Merge
                false,  // UseFeatScope
                true,   // UseAutoSelect
                (short)swStartConditions_e.swStartSketchPlane,
                0.0,
                false);

            // 若第一次失败，自动翻转方向重试一次
            if (result == null)
            {
                Log.Add("[Extrude] 首次拉伸失败（Dir=false），翻转方向后重试（Dir=true）...");
                EnsureLastSketchSelected();
                result = _doc.FeatureManager.FeatureExtrusion2(
                    !twoDir, flip, true,   // Dir=true: 翻转方向
                    (short)swEndConditions_e.swEndCondBlind,
                    (short)swEndConditions_e.swEndCondBlind,
                    depth, twoDir ? depth2 : 0.0,
                    false, false, false, false,
                    0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (short)swStartConditions_e.swStartSketchPlane,
                    0.0, false);
            }

            if (result == null)
            {
                LastError = "拉伸失败：正向与反向均无法创建特征。" +
                            "请检查草图是否为完全闭合轮廓，且轮廓内有实体可拉伸。";
                return false;
            }
            _lastFeature = result as IFeature;
            _doc.ClearSelection2(true);
            return true;
        }

        private bool DoRevolve(double angleDeg)
        {
            EnsureDoc();

            // ── 旋转前置检查 ────────────────────────────────────────────────────
            if (!CheckNotInSketchMode("Revolve")) return false;
            if (!CheckLastSketchHasEntities("Revolve")) return false;
            EnsureLastSketchSelected();

            if (angleDeg <= 0) angleDeg = 360;
            double rad = angleDeg * Math.PI / 180.0;

            // FeatureRevolve2 需要草图中包含构造中心线作为旋转轴
            object result = _doc.FeatureManager.FeatureRevolve2(
                true,   // Sd: 单向
                false,  // Flip
                false,  // Dir
                true,   // Atype: 以角度定义端部条件
                false,  // Dtype
                true,   // Merge
                (int)swEndConditions_e.swEndCondBlind,
                (int)swEndConditions_e.swEndCondBlind,
                rad,    // Ang1
                0.0,    // Ang2
                false,  // Thin
                false,  // Revdir
                0.0, 0.0,
                (short)swThinWallType_e.swThinWallOneDirection,
                0.0, 0.0,
                false, false, true);

            if (result == null)
            {
                LastError = "旋转失败：草图需包含一条「构造线（中心线）」作为旋转轴。";
                return false;
            }
            _lastFeature = result as IFeature;
            _doc.ClearSelection2(true);
            return true;
        }

        private bool DoCutExtrude(double depth, bool throughAll)
        {
            EnsureDoc();

            // ── 切除前置检查 ────────────────────────────────────────────────────
            if (!CheckNotInSketchMode("CutExtrude")) return false;
            if (!CheckLastSketchHasEntities("CutExtrude")) return false;
            EnsureLastSketchSelected();

            if (depth <= 0 && !throughAll) depth = 0.01;
            if (depth <= 0 && throughAll) depth = 1.0; // Through All 理论上忽略 D1，但部分版本不接受 0。

            short t1 = throughAll
                ? (short)swEndConditions_e.swEndCondThroughAll
                : (short)swEndConditions_e.swEndCondBlind;

            try
            {
                object result = null;
                var attempts = new[]
                {
                    new { Flip = false, Dir = false },
                    new { Flip = true,  Dir = false },
                    new { Flip = false, Dir = true  },
                    new { Flip = true,  Dir = true  },
                };

                foreach (var attempt in attempts)
                {
                    EnsureLastSketchSelected();
                    result = _doc.FeatureManager.FeatureCut3(
                        true,          // Sd: 单向
                        attempt.Flip,
                        attempt.Dir,
                        t1,
                        (short)swEndConditions_e.swEndCondBlind,
                        depth, 0.0,
                        false, false, false, false,
                        0.0, 0.0,
                        false, false, false, false,
                        false, false, true,
                        false, false, false,
                        (short)swStartConditions_e.swStartSketchPlane,
                        0.0, false);

                    if (result != null)
                    {
                        Log.Add($"[CutExtrude] 切除成功：Flip={attempt.Flip}, Dir={attempt.Dir}, ThroughAll={throughAll}");
                        break;
                    }

                    Log.Add($"[CutExtrude] 切除失败，继续重试：Flip={attempt.Flip}, Dir={attempt.Dir}");
                }

                if (result == null)
                {
                    LastError = "CutExtrude 失败：正向与反向均无法创建切除特征。" +
                                "请检查草图轮廓是否闭合，且切除位置有实体存在。";
                    return false;
                }
                _lastFeature = result as IFeature;
                _doc.ClearSelection2(true);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"CutExtrude 异常：{ex.Message}";
                return false;
            }
        }

        private bool DoFillet(double r)
        {
            EnsureDoc();
            if (r <= 0) { LastError = "圆角半径必须大于 0"; return false; }

            // 若当前无选择集则自动选择实体所有边
            if (!EnsureEdgesSelected())
            {
                Warnings.Add($"⚠ 圆角（r={r * 1000:F1}mm）：找不到可选的实体边，请手动选边后重试。");
                return true;
            }

            try
            {
                var fd = _doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmFillet)
                    as ISimpleFilletFeatureData;
                if (fd == null) { LastError = "无法创建 FilletFeatureData。"; return false; }

                fd.DefaultRadius = r;
                fd.PropagateToTangentFaces = true;
                fd.RoundCorners = false;
                fd.OverflowType = (int)swFilletOverFlowType_e.swFilletOverFlowType_Default;

                object result = _doc.FeatureManager.CreateFeature(fd);
                if (result == null) { LastError = $"圆角失败：请确认所选边是否有效（r={r * 1000:F1}mm）。"; return false; }

                _lastFeature = result as IFeature;
                _doc.ClearSelection2(true);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"圆角失败：{ex.Message}";
                return false;
            }
        }

        private bool DoChamfer(double dist)
        {
            EnsureDoc();
            if (dist <= 0) { LastError = "倒角距离必须大于 0"; return false; }

            if (!EnsureEdgesSelected())
            {
                Warnings.Add($"⚠ 倒斜角（d={dist * 1000:F1}mm）：找不到可选的实体边，请手动选边后重试。");
                return true;
            }

            try
            {
                var fd = _doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmChamfer)
                    as IChamferFeatureData2;
                if (fd == null) { LastError = "无法创建 ChamferFeatureData2。"; return false; }

                fd.Type     = (int)swChamferType_e.swChamferEqualDistance;
                fd.EdgeChamferAngle = dist;  // SW API: swChamferEqualDistance 类型用此字段存放等距倒角距离（API 命名特殊，勿改）
                fd.TangentPropagation = true;

                object result = _doc.FeatureManager.CreateFeature(fd);
                if (result == null) { LastError = $"倒斜角失败：请确认所选边是否有效（d={dist * 1000:F1}mm）。"; return false; }

                _lastFeature = result as IFeature;
                _doc.ClearSelection2(true);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"倒斜角失败：{ex.Message}";
                return false;
            }
        }

        private bool DoShell(double thickness)
        {
            EnsureDoc();
            if (thickness <= 0) { LastError = "抽壳厚度必须大于 0"; return false; }

            // 若当前无选择集则自动选顶面（法向与重心点积最大的面 = 拉伸方向的最末端面）
            if (_doc.ISelectionManager?.GetSelectedObjectCount2(-1) == 0)
            {
                if (!AutoSelectTopFace())
                    Warnings.Add("⚠ 抽壳：无法自动识别顶面，已尝试无选面抽壳（可能失败）。");
            }

            try
            {
                var fd = _doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmShell)
                    as IShellFeatureData;
                if (fd == null) { LastError = "无法创建 ShellFeatureData。"; return false; }

                fd.Thickness = thickness;
                fd.Direction = 0;  // 0 = 内收（对应所选面内侧）

                object result = _doc.FeatureManager.CreateFeature(fd);
                if (result == null) { LastError = $"抽壳失败：请确认所选面有效（t={thickness * 1000:F1}mm）。"; return false; }

                _lastFeature = result as IFeature;
                _doc.ClearSelection2(true);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"抽壳失败：{ex.Message}";
                return false;
            }
        }

        private bool DoMirror(string plane)
        {
            EnsureDoc();
            var planeFeature = FindPlaneByName(plane);
            if (planeFeature == null)
            {
                LastError = $"镜像失败：找不到基准面 {plane}";
                return false;
            }

            var sourceFeatures = GetSelectedOrLastFeatures();
            if (sourceFeatures.Count == 0)
            {
                LastError = "镜像失败：没有可镜像的特征。请先创建特征，或使用 SelectFeature 选中要镜像的特征。";
                return false;
            }

            try
            {
                var featureData = _doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmMirrorPattern)
                    as IMirrorPatternFeatureData;
                if (featureData == null)
                {
                    LastError = "镜像失败：无法创建 MirrorPattern 特征定义。";
                    return false;
                }

                featureData.Plane = planeFeature;
                featureData.PatternFeatureArray = sourceFeatures.Cast<object>().ToArray();
                featureData.GeometryPattern = false;
                featureData.PropagateVisualProperty = true;

                object result = _doc.FeatureManager.CreateFeature(featureData);
                if (result == null)
                {
                    LastError = "镜像失败：CreateFeature 返回空。请确认镜像对象和基准面有效。";
                    return false;
                }

                _lastFeature = result as IFeature;
                _doc.ClearSelection2(true);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"镜像失败：{ex.Message}";
                return false;
            }
        }

        private bool DoLinearPattern(double dx, int countX, double dy, int countY)
        {
            EnsureDoc();
            var sourceFeatures = GetSelectedOrLastFeatures();
            if (sourceFeatures.Count == 0)
            {
                LastError = "线性阵列失败：没有可阵列的特征。请先创建特征，或使用 SelectFeature 选中要阵列的特征。";
                return false;
            }

            if (countX <= 1 && countY <= 1)
            {
                LastError = "线性阵列失败：countX 或 countY 至少有一个必须大于 1。";
                return false;
            }

            try
            {
                var featureData = _doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmLPattern)
                    as ILinearPatternFeatureData;
                if (featureData == null)
                {
                    LastError = "线性阵列失败：无法创建 LinearPattern 特征定义。";
                    return false;
                }

                featureData.PatternFeatureArray = sourceFeatures.Cast<object>().ToArray();
                featureData.GeometryPattern = false;
                featureData.PropagateVisualProperty = true;
                featureData.BodyPattern = false;

                if (countX > 1)
                {
                    var d1Axis = FindPlaneByName("Right");
                    if (d1Axis == null)
                    {
                        LastError = "线性阵列失败：找不到 X 方向参考基准面（Right Plane）。";
                        return false;
                    }
                    featureData.D1Axis = d1Axis;
                    featureData.D1Spacing = dx > 0 ? dx : 0.01;
                    featureData.D1TotalInstances = countX;
                    featureData.D1ReverseDirection = false;
                    featureData.D1EndUseSpacing = true;
                }

                if (countY > 1)
                {
                    // 注意：Front 平面法向是 Z，不是 Y！
                    // Y 方向阵列应该使用 Top 平面（上视基准面，法向 = +Y）
                    var d2Axis = FindPlaneByName("Top");
                    if (d2Axis == null)
                    {
                        LastError = "线性阵列失败：找不到 Y 方向参考基准面（Top Plane）。";
                        return false;
                    }
                    featureData.D2Axis = d2Axis;
                    featureData.D2Spacing = dy > 0 ? dy : 0.01;
                    featureData.D2TotalInstances = countY;
                    featureData.D2ReverseDirection = false;
                    featureData.D2EndUseSpacing = true;
                }

                object result = _doc.FeatureManager.CreateFeature(featureData);
                if (result == null)
                {
                    LastError = "线性阵列失败：CreateFeature 返回空。请确认被阵列特征与默认方向有效。";
                    return false;
                }

                _lastFeature = result as IFeature;
                _doc.ClearSelection2(true);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"线性阵列失败：{ex.Message}";
                return false;
            }
        }

        private bool DoCircularPattern(int totalInstances, double totalAngleDeg)
        {
            EnsureDoc();
            if (totalInstances < 2) totalInstances = 2;
            if (totalAngleDeg <= 0) totalAngleDeg = 360.0;

            // ── 获取要阵列的特征名称 ─────────────────────────────────────
            var sourceFeatures = GetSelectedOrLastFeatures();
            if (sourceFeatures.Count == 0)
            {
                LastError = "圆形阵列失败：没有可阵列的特征。";
                return false;
            }

            string featureName = null;
            try { featureName = sourceFeatures[0].Name; } catch { }
            if (string.IsNullOrEmpty(featureName))
            {
                LastError = "圆形阵列失败：无法获取特征名称。";
                return false;
            }

            // ── 关键修复：先用 SelectByID2 建立选区，不通过 fd.Axis 传 COM 对象 ──
            // 原来的做法：GetSelectedObject6 → ClearSelection → 赋给 fd.Axis
            // 当 SW 清掉选区时 COM 指针可能变成悬空引用，导致 CreateFeature 时 mscorlib AV 崩溃。
            // 正确做法：保持选区活跃，让 CreateFeature 从当前选区读取特征和轴信息。
            _doc.ClearSelection2(true);

            // 选中要阵列的特征（mark=4 表示"要阵列的特征"）
            bool featSel = false;
            try { featSel = _doc.Extension.SelectByID2(featureName, "BODYFEATURE", 0, 0, 0, false, 4, null, 0); }
            catch { }
            if (!featSel)
            {
                LastError = $"圆形阵列失败：无法选中特征 \"{featureName}\"，请确认特征名称有效。";
                return false;
            }

            // 选中旋转轴（append=true，mark=1 = 轴标记）
            // 注意：mark=1 是 ICircularPatternFeatureData 期望的轴选择标记
            bool axisSel = false;
            string[] zNames = { "Z轴", "Z Axis", "Z軸", "Z-Axis" };
            foreach (var n in zNames)
            {
                try { axisSel = _doc.Extension.SelectByID2(n, "AXIS", 0, 0, 0, true, 1, null, 0); }
                catch { }
                if (axisSel) break;
            }

            if (!axisSel)
            {
                // 备用：尝试通过圆柱面找轴（在选区中追加，mark=1）
                axisSel = TrySelectCylinderFaceForAxisMark1(append: true);
            }

            if (!axisSel)
            {
                _doc.ClearSelection2(true);
                Warnings.Add("⚠ 圆形阵列：找不到旋转轴（Z 轴），已跳过。请手动在 SolidWorks 中补充圆形阵列。");
                return true; // 非致命
            }

            try
            {
                var fd = _doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmCirPattern)
                    as ICircularPatternFeatureData;
                if (fd == null) { LastError = "无法创建圆形阵列定义。"; return false; }

                bool equal = Math.Abs(totalAngleDeg - 360.0) < 0.001;
                double totalRad = totalAngleDeg * Math.PI / 180.0;
                fd.EqualSpacing    = equal;
                fd.TotalInstances  = totalInstances;
                fd.Spacing         = equal
                    ? (2 * Math.PI / totalInstances)
                    : (totalRad / Math.Max(totalInstances - 1, 1));
                fd.GeometryPattern        = false;
                fd.PropagateVisualProperty = true;
                // 不设 fd.Axis / fd.PatternFeatureArray —— 由选区自动填充

                var result = _doc.FeatureManager.CreateFeature(fd);
                if (result == null)
                {
                    LastError = "圆形阵列失败：请确认旋转轴和被阵列特征有效。";
                    return false;
                }

                _lastFeature = result as IFeature;
                _doc.ClearSelection2(true);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"圆形阵列失败：{ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 尝试选中圆柱面（作为圆形阵列的轴参考）。
        /// append=true 时追加到现有选区；mark 决定选区中的角色（0=无标记，1=轴）。
        /// </summary>
        private bool TrySelectCylinderFaceForAxis(bool append, int mark = 0)
        {
            try
            {
                var body = GetFirstSolidBody();
                if (body == null) return false;

                var faces = body.GetFaces() as object[];
                if (faces == null) return false;

                foreach (var faceObj in faces)
                {
                    var face = faceObj as IFace2;
                    if (face == null) continue;
                    var surf = face.GetSurface() as ISurface;
                    if (surf == null || !surf.IsCylinder()) continue;

                    double[] box = face.GetBox() as double[];
                    if (box == null || box.Length < 6) continue;

                    double cx = (box[0] + box[3]) / 2;
                    double cy = (box[1] + box[4]) / 2;
                    double cz = (box[2] + box[5]) / 2;

                    bool sel = _doc.Extension.SelectByID2("", "FACE", cx, cy, cz, append, mark, null, 0);
                    if (sel) return true;
                }
            }
            catch { }
            return false;
        }

        // ─────────────────────────────────────────────────────────────────────
        // SolidWorks Toolbox 直齿轮（优先路径）
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// 从注册表或常见路径获取 SolidWorks Toolbox 数据目录。
        /// </summary>
        private string GetToolboxPath()
        {
            // 方法1：SW API 用户偏好（swHoleWizardToolBoxFolder = 52）
            try
            {
                string p = _swApp.GetUserPreferenceStringValue(
                    (int)swUserPreferenceStringValue_e.swHoleWizardToolBoxFolder);
                if (!string.IsNullOrEmpty(p) && Directory.Exists(p))
                    return p.TrimEnd('\\', '/');
            }
            catch { }

            // 方法2：注册表（SolidWorks 2018–2023）
            string[] regKeys =
            {
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2025\General",
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2024\General",
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2023\General",
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2022\General",
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2021\General",
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2020\General",
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2019\General",
                @"HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2018\General",
            };
            foreach (var rk in regKeys)
            {
                try
                {
                    string val = Microsoft.Win32.Registry.GetValue(
                        rk, "Toolbox Data Location", null) as string;
                    if (!string.IsNullOrEmpty(val) && Directory.Exists(val))
                        return val.TrimEnd('\\', '/');
                }
                catch { }
            }

            // 方法3：常见默认安装路径
            string[] defaults =
            {
                @"C:\SolidWorks Data",
                @"C:\SOLIDWORKS Data",
                @"D:\SolidWorks Data",
                @"D:\SOLIDWORKS Data",
            };
            return defaults.FirstOrDefault(Directory.Exists);
        }

        /// <summary>
        /// 使用 SolidWorks Toolbox 模板创建直齿轮。<br/>
        /// 工作流：打开模板 → 读取设计表/方程式（含诊断日志）→ 激活最匹配配置
        /// → 修改齿宽/中心孔 → 重建。失败时返回 false（由调用方回退到自定义代码）。
        /// </summary>
        private bool DoCreateSpurGearToolbox(double module, int teeth, double thickness,
                                             double pressureAngleDeg, double boreDiameter,
                                             double clearance)
        {
            string tbxPath = GetToolboxPath();
            if (tbxPath == null)
            {
                Log.Add("[Toolbox] 未找到 Toolbox 数据目录，跳过 Toolbox 路径。");
                return false;
            }

            // 模板路径候选（按优先级：GB → DIN → Ansi Metric，大小写变体均尝试）
            string[] candidates =
            {
                // GB 路径变体
                Path.Combine(tbxPath, @"browser\GB\power transmission\gears\spur gear_gb.sldprt"),
                Path.Combine(tbxPath, @"browser\GB\Power Transmission\Gears\Spur Gear GB.SLDPRT"),
                Path.Combine(tbxPath, @"browser\GB\动力传动\齿轮\直齿圆柱齿轮_GB.SLDPRT"),
                // DIN 路径变体
                Path.Combine(tbxPath, @"browser\DIN\power transmission\gears\spur gear_din.sldprt"),
                Path.Combine(tbxPath, @"browser\DIN\Power Transmission\Gears\Spur Gear DIN.SLDPRT"),
                // Ansi Metric 路径变体
                Path.Combine(tbxPath, @"browser\Ansi Metric\power transmission\gears\spur gear_am.sldprt"),
                Path.Combine(tbxPath, @"browser\Ansi Metric\Power Transmission\Gears\Spur Gear AM.SLDPRT"),
            };
            string templatePath = candidates.FirstOrDefault(File.Exists);

            // 固定路径全部失败时，递归扫描 browser 目录中所有含 "spur" 的 SLDPRT
            if (templatePath == null)
            {
                string browserDir = Path.Combine(tbxPath, "browser");
                if (Directory.Exists(browserDir))
                {
                    // 优先找包含 GB 的路径
                    var allSpur = Directory.GetFiles(browserDir, "*spur*gear*.sldprt",
                                                     SearchOption.AllDirectories)
                                           .Concat(Directory.GetFiles(browserDir, "*spur*gear*.SLDPRT",
                                                                       SearchOption.AllDirectories))
                                           .Concat(Directory.GetFiles(browserDir, "*直齿*.sldprt",
                                                                       SearchOption.AllDirectories))
                                           .Concat(Directory.GetFiles(browserDir, "*直齿*.SLDPRT",
                                                                       SearchOption.AllDirectories))
                                           .Distinct(StringComparer.OrdinalIgnoreCase)
                                           .ToArray();

                    templatePath = allSpur.FirstOrDefault(f =>
                                       f.IndexOf("GB", StringComparison.OrdinalIgnoreCase) >= 0)
                                ?? allSpur.FirstOrDefault();

                    if (templatePath != null)
                        Log.Add($"[Toolbox] 递归搜索找到模板: {templatePath}");
                }
            }

            if (templatePath == null)
            {
                // 检查是否存在现代版 .sldedb 数据库（SW 2019+），提示用户原因
                string sldedb = Path.Combine(tbxPath, "SWBrowser.sldedb");
                if (File.Exists(sldedb))
                    Log.Add("[Toolbox] 检测到 SWBrowser.sldedb（现代数据库格式）。" +
                            "Toolbox 零件按需生成，无预存 SLDPRT 文件，跳过文件模板方式。");
                else
                    Log.Add("[Toolbox] 找不到直齿轮模板文件（GB/DIN/Ansi Metric 均未命中）。");
                return false;
            }

            // 把模板复制到临时目录，避免污染原始文件
            string workFile = Path.Combine(
                Path.GetTempPath(),
                $"SW_Gear_M{module * 1000:F0}_Z{teeth}_{Guid.NewGuid():N}.SLDPRT");
            try { File.Copy(templatePath, workFile, overwrite: true); }
            catch (Exception ex)
            {
                Log.Add($"[Toolbox] 复制模板失败: {ex.Message}，改用原始路径。");
                workFile = templatePath;
            }

            // 打开工作副本（silent）
            int errors = 0, warnings = 0;
            IModelDoc2 gearDoc = (IModelDoc2)_swApp.OpenDoc6(
                workFile,
                (int)swDocumentTypes_e.swDocPART,
                (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                "",
                ref errors,
                ref warnings);

            if (gearDoc == null)
            {
                Log.Add($"[Toolbox] 无法打开模板 '{Path.GetFileName(workFile)}'，错误: {errors}。");
                return false;
            }

            // ── 诊断：记录所有方程式 ────────────────────────────────────────────
            IEquationMgr eqMgr = (IEquationMgr)gearDoc.GetEquationMgr();
            int eqCount = eqMgr.GetCount();
            Log.Add($"[Toolbox] 模板: {Path.GetFileName(templatePath)}  方程式: {eqCount}");

            var eqIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < eqCount; i++)
            {
                string eq = eqMgr.Equation[i];
                Log.Add($"  EQ[{i}]: {eq}");
                var m = Regex.Match(eq, @"^\s*""([^""]+)""\s*=");
                if (m.Success) eqIndex[m.Groups[1].Value.Trim()] = i;
            }

            // ── 诊断：记录自定义属性 ─────────────────────────────────────────────
            ICustomPropertyManager propMgr = gearDoc.Extension.get_CustomPropertyManager("");
            object propNamesObj = propMgr.GetNames();
            if (propNamesObj is string[] propNames)
            {
                foreach (var pn in propNames)
                {
                    string pval = "", presolved = "";
                    propMgr.Get4(pn, false, out pval, out presolved);
                    Log.Add($"  PROP: {pn} = {pval}");
                }
            }

            // ── 诊断：记录设计表结构 ─────────────────────────────────────────────
            IDesignTable dt = (IDesignTable)gearDoc.GetDesignTable();
            int dtModuleCol = -1, dtTeethCol = -1, dtWidthCol = -1;

            if (dt != null)
            {
                int nCols = dt.GetColumnCount();
                int nRows = dt.GetRowCount();
                Log.Add($"[Toolbox] 设计表: {nRows} 行 × {nCols} 列");

                // 读取列标题
                var colHeaders = new string[nCols + 1];
                for (int c = 1; c <= nCols; c++)
                {
                    string hdr = dt.GetHeaderText(c) as string ?? "";
                    colHeaders[c] = hdr;
                    Log.Add($"  DT 列[{c}]: {hdr}");
                    string hLower = hdr.ToLowerInvariant();
                    if (hLower.Contains("模数") || hLower == "m" || hLower == "module" || hLower == "modul")
                        dtModuleCol = c;
                    else if (hLower.Contains("齿数") || hLower == "z" || hLower.Contains("teeth") || hLower.Contains("tooth"))
                        dtTeethCol = c;
                    else if (hLower.Contains("齿宽") || hLower == "b" || hLower.Contains("face width") || hLower.Contains("width"))
                        dtWidthCol = c;
                }

                // 记录前几行内容
                for (int r = 1; r <= Math.Min(nRows, 5); r++)
                {
                    string cfgName = dt.GetEntryText(r, 0) as string ?? "";
                    string row0 = cfgName;
                    for (int c = 1; c <= Math.Min(nCols, 6); c++)
                        row0 += $" | {dt.GetEntryValue(r, c)}";
                    Log.Add($"  DT 行[{r}]: {row0}");
                }
            }
            else
            {
                Log.Add("[Toolbox] 未找到设计表（该模板可能使用方程式驱动）。");
            }

            // ── 策略1：通过设计表激活最匹配的配置 ──────────────────────────────
            bool configured = false;
            if (dt != null && dtModuleCol > 0 && dtTeethCol > 0)
            {
                configured = TryActivateByDesignTable(gearDoc, dt, module, teeth, thickness,
                                                       dtModuleCol, dtTeethCol, dtWidthCol);
            }

            // ── 策略2：通过配置名模式匹配 ────────────────────────────────────────
            if (!configured)
            {
                object cfgNamesObj = gearDoc.GetConfigurationNames();
                if (cfgNamesObj is string[] cfgNames)
                {
                    Log.Add($"[Toolbox] 配置数量: {cfgNames.Length}");
                    foreach (var cn in cfgNames.Take(8)) Log.Add($"  CFG: {cn}");
                    configured = TryActivateByConfigName(gearDoc, cfgNames, module, teeth);
                }
            }

            // ── 策略3：通过全局变量方程式设置 ───────────────────────────────────
            if (!configured)
            {
                configured = TrySetGearByEquations(eqMgr, eqIndex, module, teeth,
                                                   thickness, pressureAngleDeg);
            }

            if (!configured)
            {
                Log.Add("[Toolbox] 所有配置策略均失败，回退到自定义渐开线方法。详见上方诊断日志。");
                _swApp.CloseDoc(workFile);
                return false;
            }

            // ── 重建 ────────────────────────────────────────────────────────────
            gearDoc.ForceRebuild3(false);
            _doc = gearDoc;

            // ── 可选：中心孔 ─────────────────────────────────────────────────────
            double outerRadius = module * teeth / 2.0 + module;
            if (boreDiameter > 1e-6 && boreDiameter < 2.0 * outerRadius - 1e-6)
            {
                if (DoSelectPlane("Front") &&
                    DoInsertSketch() &&
                    DoDrawCircle(0, 0, boreDiameter / 2.0) &&
                    DoCloseSketch())
                {
                    DoCutExtrude(0, true);
                }
            }

            Log.Add($"[Toolbox] 直齿轮创建完成：模数 {module * 1000:F2}mm，齿数 {teeth}，齿宽 {thickness * 1000:F1}mm。");
            return true;
        }

        private bool TryActivateByDesignTable(IModelDoc2 gearDoc, IDesignTable dt,
                                               double module, int teeth, double thickness,
                                               int moduleCol, int teethCol, int widthCol)
        {
            double moduleMm   = module * 1000.0;
            double thicknessMm = thickness * 1000.0;
            int    nRows      = dt.GetRowCount();
            int    bestRow    = -1;
            double bestScore  = double.MaxValue;

            for (int r = 1; r <= nRows; r++)
            {
                double mVal = Convert.ToDouble(dt.GetEntryValue(r, moduleCol));
                double zVal = Convert.ToDouble(dt.GetEntryValue(r, teethCol));
                if (Math.Abs(mVal - moduleMm) < 1e-6 && (int)Math.Round(zVal) == teeth)
                {
                    // Module and teeth match — pick the one with closest face width
                    double wVal  = widthCol > 0 ? Convert.ToDouble(dt.GetEntryValue(r, widthCol)) : 0;
                    double score = widthCol > 0 ? Math.Abs(wVal - thicknessMm) : 0;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestRow   = r;
                    }
                }
            }

            if (bestRow < 0)
            {
                Log.Add($"[Toolbox] 设计表中未找到 M{moduleMm:G} Z{teeth} 的精确匹配。");
                return false;
            }

            string cfgName = dt.GetEntryText(bestRow, 0) as string;
            Log.Add($"[Toolbox] 激活设计表配置: 行[{bestRow}] = '{cfgName}'");
            gearDoc.ShowConfiguration2(cfgName);
            return true;
        }

        private bool TryActivateByConfigName(IModelDoc2 gearDoc, string[] cfgNames,
                                              double module, int teeth)
        {
            double moduleMm = module * 1000.0;
            // 配置名常见格式示例：
            //   "GB M2 Z20 B20 α20"  "M2.0_Z020"  "2_20_20_20"  "DIN M2 Z20"
            string mStr = moduleMm.ToString("G");
            string mInt = ((int)Math.Round(moduleMm)).ToString();

            foreach (var cn in cfgNames)
            {
                bool mOk = cn.IndexOf($"M{mStr}",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                            cn.IndexOf($"M{mInt}",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                            cn.IndexOf($"m{mStr}",  StringComparison.OrdinalIgnoreCase) >= 0;
                bool zOk = cn.IndexOf($"Z{teeth}", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            cn.IndexOf($"N{teeth}", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            cn.IndexOf($"z{teeth}", StringComparison.OrdinalIgnoreCase) >= 0;
                if (mOk && zOk)
                {
                    Log.Add($"[Toolbox] 按名称激活配置: '{cn}'");
                    gearDoc.ShowConfiguration2(cn);
                    return true;
                }
            }
            return false;
        }

        private bool TrySetGearByEquations(IEquationMgr eqMgr,
                                            Dictionary<string, int> eqIndex,
                                            double module, int teeth,
                                            double thickness, double pressureAngleDeg)
        {
            // 各参数的候选名（中英文 + 缩写）
            string[] moduleNames = { "模数", "模数 m", "Module", "Modul", "m", "mn" };
            string[] teethNames  = { "齿数", "齿数 z", "Number of Teeth", "Teeth", "z", "ZaehneAnzahl", "N" };
            string[] widthNames  = { "齿宽", "齿宽 b", "Face Width", "FaceWidth", "b", "Breite", "Width" };
            string[] paNames     = { "压力角", "Pressure Angle", "PressureAngle", "alpha", "α", "pa" };

            bool setM  = SetEquationValue(eqMgr, eqIndex, module  * 1000.0, moduleNames); // mm
            bool setZ  = SetEquationValue(eqMgr, eqIndex, (double)teeth,    teethNames);
            bool setB  = SetEquationValue(eqMgr, eqIndex, thickness * 1000.0, widthNames);
            bool setPa = SetEquationValue(eqMgr, eqIndex, pressureAngleDeg, paNames);

            Log.Add($"[Toolbox] 方程式设置: M={setM} Z={setZ} B={setB} α={setPa}");
            return setM && setZ;
        }

        private bool SetEquationValue(IEquationMgr eqMgr, Dictionary<string, int> eqIndex,
                                       double value, string[] candidateNames)
        {
            foreach (var name in candidateNames)
            {
                if (eqIndex.TryGetValue(name, out int idx))
                {
                    eqMgr.set_Equation(idx, $"\"{name}\" = {value:G10}");
                    Log.Add($"  → 已设置: \"{name}\" = {value}");
                    return true;
                }
            }
            return false;
        }

        // ─────────────────────────────────────────────────────────────────────

        private bool DoCreateSpurGear(double module, int teeth, double thickness,
                                      double pressureAngleDeg, double boreDiameter,
                                      double backlash, double clearance)
        {
            if (module <= 0)
            {
                LastError = "CreateSpurGear 失败：module 必须大于 0。";
                return false;
            }

            if (teeth < 6)
            {
                LastError = "CreateSpurGear 失败：teeth 至少为 6。";
                return false;
            }

            if (thickness <= 0)
                thickness = Math.Max(module * 8.0, 0.008);

            if (pressureAngleDeg <= 0)
                pressureAngleDeg = 20.0;

            if (clearance <= 0 || clearance > 2.0) clearance = 0.25;

            // ── 优先尝试 SolidWorks Toolbox（精确标准件几何）────────────────────
            try
            {
                bool tbxOk = DoCreateSpurGearToolbox(module, teeth, thickness,
                                                     pressureAngleDeg, boreDiameter, clearance);
                if (tbxOk)
                {
                    // 根切检查
                    double paRad2 = pressureAngleDeg * Math.PI / 180.0;
                    int minTeeth2 = (int)Math.Ceiling(2.0 / (Math.Sin(paRad2) * Math.Sin(paRad2)));
                    if (teeth < minTeeth2)
                        Warnings.Add($"⚠ 齿数 {teeth} < 最小不根切齿数 {minTeeth2}（压力角 {pressureAngleDeg}°），将发生根切。");
                    return true;
                }
                Warnings.Add("⚠ Toolbox 创建失败（详见日志），尝试宏方式...");
            }
            catch (Exception ex)
            {
                Log.Add($"[Toolbox] 异常: {ex.Message}，尝试宏方式。");
                Warnings.Add("⚠ Toolbox 创建异常，尝试宏方式...");
            }

            // ── 策略2：通过 SolidWorks 宏（.swb 文件）创建齿轮 ───────────────────
            try
            {
                bool macroOk = DoCreateSpurGearByMacro(module, teeth, thickness,
                                                       pressureAngleDeg, boreDiameter,
                                                       backlash, clearance);
                if (macroOk)
                {
                    double paRad3 = pressureAngleDeg * Math.PI / 180.0;
                    int minTeeth3 = (int)Math.Ceiling(2.0 / (Math.Sin(paRad3) * Math.Sin(paRad3)));
                    if (teeth < minTeeth3)
                        Warnings.Add($"⚠ 齿数 {teeth} < 最小不根切齿数 {minTeeth3}（压力角 {pressureAngleDeg}°），将发生根切。");
                    return true;
                }
                Log.Add("[宏] 宏方式创建齿轮失败，回退到自定义渐开线方法。");
            }
            catch (Exception ex)
            {
                Log.Add($"[宏] 宏方式异常: {ex.Message}，回退到自定义方法。");
            }

            // ── 策略3回退：自定义渐开线几何 ─────────────────────────────────────
            Warnings.Add("⚠ Toolbox 与宏方式均失败，已回退到自定义渐开线方法。");

            try
            {
                if (DoCreateSpurGearSingleSketch(module, teeth, thickness,
                                                 pressureAngleDeg, boreDiameter,
                                                 backlash, clearance))
                {
                    double paRad4 = pressureAngleDeg * Math.PI / 180.0;
                    int minTeeth4 = (int)Math.Ceiling(2.0 / (Math.Sin(paRad4) * Math.Sin(paRad4)));
                    if (teeth < minTeeth4)
                        Warnings.Add($"⚠ 齿数 {teeth} 小于标准不根切最少齿数 {minTeeth4}（压力角 {pressureAngleDeg}°），将发生根切。");
                    return true;
                }

                Log.Add("[齿轮] 单草图轮廓法失败，回退到齿槽切除法。");
            }
            catch (Exception ex)
            {
                Log.Add($"[齿轮] 单草图轮廓法异常: {ex.Message}，回退到齿槽切除法。");
            }

            if (!DoNewPart())
                return false;

            EnsureDoc();
            _doc.ClearSelection2(true);

            double outerRadius = module * teeth / 2.0 + module;

            // 检查中心孔直径合理性（防止 AI 传入毫米值而非米值）
            if (boreDiameter >= 2.0 * outerRadius)
            {
                Warnings.Add($"⚠ bore_diameter({boreDiameter*1000:F1}mm) 超过齿轮外径({outerRadius*2000:F1}mm)，已忽略中心孔。请确认单位为米（如 10mm→0.010）。");
                boreDiameter = 0;
            }

            // ── 步骤1：齿坯圆柱（Front 平面，向 +Z 拉伸）─────────────────────
            // 使用 Front 平面：齿面在 XY 平面，齿轮轴线 = Z 轴，默认视图正立显示。
            Log.Add($"[齿轮] 步骤1：绘制齿坯圆柱，外径 = {outerRadius * 1000:F3}mm，齿宽 = {thickness * 1000:F3}mm");
            if (!DoSelectPlane("Front")) return false;
            if (!DoInsertSketch())
            {
                LastError = "齿坯草图失败：无法进入前视基准面草图模式。";
                return false;
            }
            if (!DoDrawCircle(0, 0, outerRadius))
            {
                _doc.SketchManager.InsertSketch(true); // 强制退出草图避免状态残留
                LastError = $"齿坯草图失败：无法绘制外径圆（r = {outerRadius * 1000:F3}mm）。";
                return false;
            }
            if (!DoCloseSketch())        return false;
            Log.Add($"[齿轮] 步骤1 草图已关闭，开始拉伸齿坯...");
            if (!DoExtrude(thickness, false, false, 0)) return false;
            Log.Add($"[齿轮] 步骤1 齿坯拉伸成功。");

            try
            {
                // ── 步骤2：在同一 Front 平面一次性画出全部 N 个齿槽，再一刀切 ────
                // 优势：不依赖圆形阵列 API 和轴线选择，可靠性最高。
                Log.Add($"[齿轮] 步骤2：开始绘制 {teeth} 个齿槽草图（压力角 {pressureAngleDeg}°）...");
                _doc.ClearSelection2(true);
                if (!DoSelectPlane("Front")) return false;
                if (!DoInsertSketch())
                {
                    LastError = "齿槽草图失败：无法进入前视基准面草图模式（步骤2）。";
                    return false;
                }

                double pitchAngle = 2.0 * Math.PI / teeth;
                int drawnSlots = 0;
                for (int toothIdx = 0; toothIdx < teeth; toothIdx++)
                {
                    if (!DrawOneToothSlot(module, teeth, pressureAngleDeg,
                                          backlash, clearance, toothIdx * pitchAngle))
                    {
                        // 强制退出草图，避免后续状态残留
                        try { _doc.SketchManager.InsertSketch(true); } catch { }
                        LastError = $"齿槽草图失败：第 {toothIdx + 1}/{teeth} 个齿槽绘制失败。{LastError}";
                        return false;
                    }
                    drawnSlots++;
                }
                Log.Add($"[齿轮] 步骤2：{drawnSlots} 个齿槽草图绘制完成，关闭草图...");

                if (!DoCloseSketch()) return false;
                Log.Add("[齿轮] 步骤2 草图已关闭，开始切除齿槽（贯穿）...");
                if (!DoCutExtrude(0, true)) return false;  // 贯穿切除所有齿槽
                Log.Add("[齿轮] 步骤2 齿槽切除成功。");

                // ── 步骤3：可选中心孔 ─────────────────────────────────────────────
                if (boreDiameter > 1e-6)
                {
                    _doc.ClearSelection2(true);
                    if (!DoSelectPlane("Front")) return false;
                    if (!DoInsertSketch())        return false;
                    if (!DoDrawCircle(0, 0, boreDiameter / 2.0)) return false;
                    if (!DoCloseSketch())         return false;
                    if (!DoCutExtrude(0, true))   return false;
                }

                // 根切检查：GB/T 1356 不根切最少齿数 N_min = 2/sin²(α)
                // 标准 20°压力角时 N_min ≈ 17（齿数 < 17 会发生根切）
                double paRad = pressureAngleDeg * Math.PI / 180.0;
                int minTeeth = (int)Math.Ceiling(2.0 / (Math.Sin(paRad) * Math.Sin(paRad)));
                if (teeth < minTeeth)
                    Warnings.Add($"⚠ 齿数 {teeth} 小于标准不根切最少齿数 {minTeeth}（压力角 {pressureAngleDeg}°），" +
                                  "将发生根切，影响齿根强度。如有强度要求，建议采用正变位设计。");

                return true;
            }
            catch (Exception ex)
            {
                LastError = $"CreateSpurGear 失败：{ex.Message}";
                try { _doc.SketchManager.InsertSketch(true); } catch { }
                return false;
            }
        }

        /// <summary>
        /// 自定义齿轮的稳健 fallback：一次性绘制完整齿轮外轮廓并拉伸。
        /// 中心孔与外轮廓放在同一个草图中，避免依赖 CutExtrude 切齿槽。
        /// </summary>
        private bool DoCreateSpurGearSingleSketch(double module, int teeth, double thickness,
                                                  double pressureAngleDeg, double boreDiameter,
                                                  double backlash, double clearance)
        {
            double outerRadius = module * teeth / 2.0 + module;
            if (boreDiameter >= 2.0 * outerRadius)
            {
                Warnings.Add($"⚠ bore_diameter({boreDiameter * 1000:F1}mm) 超过齿轮外径({outerRadius * 2000:F1}mm)，已忽略中心孔。请确认单位为米（如 10mm→0.010）。");
                boreDiameter = 0;
            }

            List<Point2D> outline = BuildSpurGearOuterOutline(module, teeth, pressureAngleDeg,
                                                               backlash, clearance);
            if (outline == null || outline.Count < teeth * 6)
            {
                LastError = "齿轮轮廓生成失败：有效轮廓点不足。";
                return false;
            }

            if (!DoNewPart()) return false;
            EnsureDoc();
            _doc.ClearSelection2(true);

            Log.Add($"[齿轮] 单草图轮廓法：外径={outerRadius * 2000:F3}mm，点数={outline.Count}，齿宽={thickness * 1000:F3}mm。");

            if (!DoSelectPlane("Front")) return false;
            if (!DoInsertSketch()) return false;
            if (!CreateClosedPolyline(outline))
            {
                try { _doc.SketchManager.InsertSketch(true); } catch { }
                return false;
            }

            if (boreDiameter > 1e-6)
            {
                if (!DoDrawCircle(0, 0, boreDiameter / 2.0))
                {
                    try { _doc.SketchManager.InsertSketch(true); } catch { }
                    LastError = $"中心孔草图失败：无法绘制直径 {boreDiameter * 1000:F3}mm 的圆。";
                    return false;
                }
            }

            if (!DoCloseSketch()) return false;
            if (!DoExtrude(thickness, false, false, 0)) return false;

            Log.Add("[齿轮] 单草图轮廓法建模成功。");
            return true;
        }

        private List<Point2D> BuildSpurGearOuterOutline(double module, int teeth,
                                                        double pressureAngleDeg,
                                                        double backlash,
                                                        double clearance)
        {
            double pressureAngle = pressureAngleDeg * Math.PI / 180.0;
            double pitchRadius   = module * teeth / 2.0;
            double outerRadius   = pitchRadius + module;
            double rootRadius    = Math.Max(module * 0.1, pitchRadius - module * (1.0 + clearance));
            double baseRadius    = pitchRadius * Math.Cos(pressureAngle);
            double pitchAngle    = 2.0 * Math.PI / teeth;

            if (pitchRadius <= 0 || outerRadius <= rootRadius || baseRadius <= 0)
                return null;

            double halfToothAngle = Math.PI / (2.0 * teeth);
            if (backlash > 0 && pitchRadius > 1e-9)
                halfToothAngle -= backlash / (2.0 * pitchRadius);
            halfToothAngle = Math.Max(halfToothAngle, Math.PI / (8.0 * teeth));

            double involuteAtPitch = Math.Tan(pressureAngle) - pressureAngle;
            double rotateAngle     = halfToothAngle - involuteAtPitch;
            double startRadius     = Math.Max(rootRadius, baseRadius);
            double tStart          = startRadius <= baseRadius
                ? 0.0
                : Math.Sqrt(startRadius * startRadius / (baseRadius * baseRadius) - 1.0);
            double tEnd = Math.Sqrt(outerRadius * outerRadius / (baseRadius * baseRadius) - 1.0);

            int flankSamples = Math.Max(6, Math.Min(12, 360 / Math.Max(teeth, 1)));
            int arcSamples   = Math.Max(2, Math.Min(6, 180 / Math.Max(teeth, 1)));

            var rightBase = new List<Point2D>(flankSamples + 1);
            var leftBase  = new List<Point2D>(flankSamples + 1);
            for (int i = 0; i <= flankSamples; i++)
            {
                double t = tStart + (tEnd - tStart) * i / flankSamples;
                Point2D right = RotatePoint(InvolutePoint(baseRadius, t), rotateAngle);
                rightBase.Add(right);
                leftBase.Add(new Point2D(right.X, -right.Y));
            }

            var outline = new List<Point2D>(teeth * (flankSamples * 2 + arcSamples * 2 + 6));
            for (int tooth = 0; tooth < teeth; tooth++)
            {
                double center = tooth * pitchAngle;
                List<Point2D> leftFlank  = RotatePoints(leftBase, center);
                List<Point2D> rightFlank = RotatePoints(rightBase, center);

                double leftRootAngle  = Math.Atan2(leftFlank[0].Y, leftFlank[0].X);
                double rightRootAngle = Math.Atan2(rightFlank[0].Y, rightFlank[0].X);
                double leftTipAngle   = Math.Atan2(leftFlank[flankSamples].Y, leftFlank[flankSamples].X);
                double rightTipAngle  = Math.Atan2(rightFlank[flankSamples].Y, rightFlank[flankSamples].X);

                AppendPoint(outline, PolarPoint(rootRadius, leftRootAngle));
                for (int i = 0; i <= flankSamples; i++)
                    AppendPoint(outline, leftFlank[i]);

                AddArcPoints(outline, outerRadius, leftTipAngle,
                             ForwardAngle(leftTipAngle, rightTipAngle), arcSamples);

                for (int i = flankSamples; i >= 0; i--)
                    AppendPoint(outline, rightFlank[i]);
                AppendPoint(outline, PolarPoint(rootRadius, rightRootAngle));

                Point2D nextLeft = RotatePoint(leftBase[0], (tooth + 1) * pitchAngle);
                double nextLeftRootAngle = Math.Atan2(nextLeft.Y, nextLeft.X);
                AddArcPoints(outline, rootRadius, rightRootAngle,
                             ForwardAngle(rightRootAngle, nextLeftRootAngle), arcSamples);
            }

            return outline;
        }

        private static double ForwardAngle(double startAngle, double endAngle)
        {
            while (endAngle <= startAngle)
                endAngle += 2.0 * Math.PI;
            return endAngle;
        }

        // ─────────────────────────────────────────────────────────────────────
        // 宏方式创建齿轮
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// 通过生成 SolidWorks Basic 宏文件（.swb）并调用 ISldWorks.RunMacro2 创建齿轮。
        /// 宏内部使用纯 VBA 代码完成：新建零件 → 画齿坯 → 渐开线齿槽 → 圆形阵列 → 中心孔。
        /// 这是 SolidWorks 标准的自动化方式，比 C# 端直接调 API 更可靠。
        /// </summary>
        private bool DoCreateSpurGearByMacro(double module, int teeth, double thickness,
                                              double pressureAngleDeg, double boreDiameter,
                                              double backlash, double clearance)
        {
            // 齿轮基本参数（全部转为 mm，宏内部用 mm 做计算，API 用 m）
            double moduleMm       = module * 1000.0;
            double thicknessMm    = thickness * 1000.0;
            double boreMm         = boreDiameter * 1000.0;
            double pitchRadius    = module * teeth / 2.0;          // 米
            double outerRadius    = pitchRadius + module;           // 米
            double rootRadius     = Math.Max(module * 0.1, pitchRadius - module * (1.0 + clearance)); // 米
            double baseRadius     = pitchRadius * Math.Cos(pressureAngleDeg * Math.PI / 180.0);       // 米

            // 检查孔合理性
            if (boreMm >= outerRadius * 2000.0) boreMm = 0;

            // 渐开线采样点数
            int samples = 20;

            // 查找零件模板路径
            string tpl = FindPartTemplate();
            if (tpl == null)
            {
                Log.Add("[宏] 找不到零件模板，无法生成宏。");
                return false;
            }

            // ── 生成 VBA 宏代码 ───────────────────────────────────────────────
            var sb = new System.Text.StringBuilder(8192);
            sb.AppendLine("' SWAIPlugin 自动生成的直齿轮宏");
            sb.AppendLine("' 参数：模数=" + moduleMm + "mm 齿数=" + teeth +
                          " 齿宽=" + thicknessMm + "mm 压力角=" + pressureAngleDeg + "°");
            sb.AppendLine("Const PI As Double = 3.14159265358979");
            sb.AppendLine("Dim swApp As Object");
            sb.AppendLine("Dim swDoc As Object");
            sb.AppendLine("Dim swSketchMgr As Object");
            sb.AppendLine("Dim swFeatMgr As Object");
            sb.AppendLine("");
            sb.AppendLine("Sub main()");
            sb.AppendLine("    Set swApp = Application.SldWorks");
            sb.AppendLine("");

            // 新建零件（VBA 中路径用原始反斜杠即可）
            sb.AppendLine("    ' 新建零件");
            sb.AppendLine($"    Set swDoc = swApp.NewDocument(\"{tpl.Replace("\\", "\\")}\", 0, 0, 0)");
            sb.AppendLine("    If swDoc Is Nothing Then Exit Sub");
            sb.AppendLine("    Set swSketchMgr = swDoc.SketchManager");
            sb.AppendLine("    Set swFeatMgr = swDoc.FeatureManager");
            sb.AppendLine("");

            // ── 步骤1：齿坯 ──────────────────────────────────────────────────
            sb.AppendLine("    ' === 步骤1：齿坯拉伸 ===");
            sb.AppendLine("    swDoc.Extension.SelectByID2 \"前视基准面\", \"PLANE\", 0, 0, 0, False, 0, Nothing, 0");
            sb.AppendLine("    If swDoc.ISelectionManager.GetSelectedObjectCount2(-1) = 0 Then");
            sb.AppendLine("        swDoc.Extension.SelectByID2 \"Front Plane\", \"PLANE\", 0, 0, 0, False, 0, Nothing, 0");
            sb.AppendLine("    End If");
            sb.AppendLine("    swSketchMgr.InsertSketch True");
            sb.AppendLine($"    swSketchMgr.CreateCircle 0, 0, 0, {Fmt(outerRadius)}, 0, 0");
            sb.AppendLine("    swSketchMgr.InsertSketch True");
            // 先正向拉伸（Dir=False），失败则翻转方向（Dir=True）
            sb.AppendLine("    Dim extResult As Object");
            sb.AppendLine($"    Set extResult = swFeatMgr.FeatureExtrusion2(True, False, False, 0, 0, {Fmt(thickness)}, 0, " +
                          "False, False, False, False, 0, 0, False, False, False, False, True, False, True, 0, 0, False)");
            sb.AppendLine("    If extResult Is Nothing Then");
            sb.AppendLine($"        Set extResult = swFeatMgr.FeatureExtrusion2(True, False, True, 0, 0, {Fmt(thickness)}, 0, " +
                          "False, False, False, False, 0, 0, False, False, False, False, True, False, True, 0, 0, False)");
            sb.AppendLine("    End If");
            sb.AppendLine("");

            // ── 步骤2：全部齿槽草图（画 N 个齿槽，一次性切除）──────────────
            sb.AppendLine("    ' === 步骤2：全部齿槽草图 ===");
            sb.AppendLine("    swDoc.ClearSelection2 True");
            sb.AppendLine("    swDoc.Extension.SelectByID2 \"前视基准面\", \"PLANE\", 0, 0, 0, False, 0, Nothing, 0");
            // 如果中文基准面选不中，自动尝试英文
            sb.AppendLine("    If swDoc.ISelectionManager.GetSelectedObjectCount2(-1) = 0 Then");
            sb.AppendLine("        swDoc.Extension.SelectByID2 \"Front Plane\", \"PLANE\", 0, 0, 0, False, 0, Nothing, 0");
            sb.AppendLine("    End If");
            sb.AppendLine("    swSketchMgr.InsertSketch True");
            sb.AppendLine("");

            // 计算渐开线点并生成VBA代码（全部 N 个齿槽）
            double pressureAngleRad = pressureAngleDeg * Math.PI / 180.0;
            double halfToothAngle   = Math.PI / (2.0 * teeth);
            if (backlash > 0 && pitchRadius > 1e-9)
                halfToothAngle -= backlash / (2.0 * pitchRadius);
            halfToothAngle = Math.Max(halfToothAngle, Math.PI / (8.0 * teeth));

            double invAtPitch   = Math.Tan(pressureAngleRad) - pressureAngleRad;
            double rotAngle     = halfToothAngle - invAtPitch;
            double startRadius  = Math.Max(rootRadius, baseRadius);
            double tStart       = startRadius <= baseRadius
                                    ? 0.0
                                    : Math.Sqrt(startRadius * startRadius / (baseRadius * baseRadius) - 1.0);
            double tEnd         = Math.Sqrt(outerRadius * outerRadius / (baseRadius * baseRadius) - 1.0);
            double pitchAngle   = 2.0 * Math.PI / teeth;

            // 基础渐开线点（未旋转）
            var rightBase = new List<Point2D>(samples + 1);
            for (int i = 0; i <= samples; i++)
            {
                double t = tStart + (tEnd - tStart) * i / samples;
                Point2D p = InvolutePoint(baseRadius, t);
                rightBase.Add(RotatePoint(p, rotAngle));
            }
            var leftBase = new List<Point2D>(samples + 1);
            for (int i = 0; i <= samples; i++)
                leftBase.Add(new Point2D(rightBase[i].X, -rightBase[i].Y));

            // 为每个齿槽生成线段
            for (int slot = 0; slot < teeth; slot++)
            {
                double slotAngle = slot * pitchAngle;
                var rightFlank = RotatePoints(rightBase, slotAngle);
                var leftFlank  = RotatePoints(leftBase,  pitchAngle + slotAngle);

                sb.AppendLine($"    ' --- 齿槽 {slot + 1}/{teeth} ---");

                // 右侧渐开线折线
                for (int i = 0; i < samples; i++)
                    sb.AppendLine($"    swSketchMgr.CreateLine {Fmt(rightFlank[i].X)}, {Fmt(rightFlank[i].Y)}, 0, " +
                                  $"{Fmt(rightFlank[i + 1].X)}, {Fmt(rightFlank[i + 1].Y)}, 0");

                // 齿顶弧
                Point2D rTip = rightFlank[samples];
                Point2D lTip = leftFlank[samples];
                double a1 = Math.Atan2(rTip.Y, rTip.X);
                double a2 = Math.Atan2(lTip.Y, lTip.X);
                if (a2 <= a1) a2 += 2.0 * Math.PI;
                Point2D tipMid = PolarPoint(outerRadius, (a1 + a2) * 0.5);
                sb.AppendLine($"    swSketchMgr.Create3PointArc {Fmt(rTip.X)}, {Fmt(rTip.Y)}, 0, " +
                              $"{Fmt(lTip.X)}, {Fmt(lTip.Y)}, 0, " +
                              $"{Fmt(tipMid.X)}, {Fmt(tipMid.Y)}, 0");

                // 左侧渐开线折线
                for (int i = samples; i > 0; i--)
                    sb.AppendLine($"    swSketchMgr.CreateLine {Fmt(leftFlank[i].X)}, {Fmt(leftFlank[i].Y)}, 0, " +
                                  $"{Fmt(leftFlank[i - 1].X)}, {Fmt(leftFlank[i - 1].Y)}, 0");

                // 齿根弧
                Point2D rRoot = rightFlank[0];
                Point2D lRoot = leftFlank[0];
                double b1 = Math.Atan2(lRoot.Y, lRoot.X);
                double b2 = Math.Atan2(rRoot.Y, rRoot.X);
                if (b1 <= b2) b1 += 2.0 * Math.PI;
                Point2D rootMid = PolarPoint(rootRadius, (b1 + b2) * 0.5);
                sb.AppendLine($"    swSketchMgr.Create3PointArc {Fmt(lRoot.X)}, {Fmt(lRoot.Y)}, 0, " +
                              $"{Fmt(rRoot.X)}, {Fmt(rRoot.Y)}, 0, " +
                              $"{Fmt(rootMid.X)}, {Fmt(rootMid.Y)}, 0");
            }

            // 关闭草图
            sb.AppendLine("    swSketchMgr.InsertSketch True");
            sb.AppendLine("");

            // ── 步骤3：切除拉伸（贯穿，一次性切除全部齿槽）──────────────
            sb.AppendLine("    ' === 步骤3：切除全部齿槽（贯穿）===");
            sb.AppendLine("    Dim cutResult As Object");
            sb.AppendLine("    Set cutResult = swFeatMgr.FeatureCut3(True, False, False, 1, 0, " +
                          Fmt(thickness) + ", 0, " +
                          "False, False, False, False, 0, 0, " +
                          "False, False, False, False, False, False, True, False, False, False, 0, 0, False)");
            // 第一次方向失败时翻转重试
            sb.AppendLine("    If cutResult Is Nothing Then");
            sb.AppendLine("        Set cutResult = swFeatMgr.FeatureCut3(True, True, False, 1, 0, " +
                          Fmt(thickness) + ", 0, " +
                          "False, False, False, False, 0, 0, " +
                          "False, False, False, False, False, False, True, False, False, False, 0, 0, False)");
            sb.AppendLine("    End If");
            sb.AppendLine("");

            sb.AppendLine("");

            // ── 步骤4：中心孔 ────────────────────────────────────────────────
            if (boreMm > 0.01)
            {
                sb.AppendLine("    ' === 步骤5：中心孔 ===");
                sb.AppendLine("    swDoc.ClearSelection2 True");
                sb.AppendLine("    swDoc.Extension.SelectByID2 \"前视基准面\", \"PLANE\", 0, 0, 0, False, 0, Nothing, 0");
                sb.AppendLine("    If swDoc.ISelectionManager.GetSelectedObjectCount2(-1) = 0 Then");
                sb.AppendLine("        swDoc.Extension.SelectByID2 \"Front Plane\", \"PLANE\", 0, 0, 0, False, 0, Nothing, 0");
                sb.AppendLine("    End If");
                sb.AppendLine("    swSketchMgr.InsertSketch True");
                sb.AppendLine($"    swSketchMgr.CreateCircle 0, 0, 0, {Fmt(boreDiameter / 2.0)}, 0, 0");
                sb.AppendLine("    swSketchMgr.InsertSketch True");
                sb.AppendLine("    swFeatMgr.FeatureCut3 True, False, False, 1, 0, " +
                              Fmt(thickness) + ", 0, " +
                              "False, False, False, False, 0, 0, " +
                              "False, False, False, False, False, False, True, False, False, False, 0, 0, False");
            }

            sb.AppendLine("");
            sb.AppendLine("    swDoc.ForceRebuild3 False");
            sb.AppendLine("    swDoc.ViewZoomtofit2");
            sb.AppendLine("End Sub");

            // ── 写入宏文件 ────────────────────────────────────────────────────
            string macroPath = Path.Combine(
                Path.GetTempPath(),
                $"SWAIPlugin_Gear_M{moduleMm:F0}_Z{teeth}.swb");

            try
            {
                File.WriteAllText(macroPath, sb.ToString(), System.Text.Encoding.Default);
                Log.Add($"[宏] 已生成宏文件: {macroPath}");
            }
            catch (Exception ex)
            {
                Log.Add($"[宏] 写入宏文件失败: {ex.Message}");
                return false;
            }

            // ── 执行宏 ────────────────────────────────────────────────────────
            try
            {
                int macroErr = 0;
                bool macroResult = _swApp.RunMacro2(macroPath, "", "main", 0, out macroErr);

                if (!macroResult || macroErr != 0)
                {
                    Log.Add($"[宏] RunMacro2 失败: macroResult={macroResult}, error={macroErr}");
                    return false;
                }

                // 宏执行成功，获取活动文档
                _doc = (IModelDoc2)_swApp.ActiveDoc;
                if (_doc == null)
                {
                    Log.Add("[宏] 宏执行后没有活动文档。");
                    return false;
                }

                Log.Add($"[宏] 直齿轮宏执行成功：模数 {moduleMm:F1}mm，齿数 {teeth}，齿宽 {thicknessMm:F1}mm。");
                return true;
            }
            catch (Exception ex)
            {
                Log.Add($"[宏] RunMacro2 异常: {ex.Message}");
                return false;
            }
            finally
            {
                // 清理临时宏文件
                try { File.Delete(macroPath); } catch { }
            }
        }

        /// <summary>格式化 double 为宏用字符串（精度足够，用点号小数分隔符）</summary>
        private static string Fmt(double v)
        {
            return v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 画一个齿槽（闭合截面），供 CutExtrude 切割。<br/>
        /// offsetAngle：该槽相对于初始位置的旋转角（弧度），用于在单一草图中批量绘制全部 N 个齿槽。<br/>
        /// 渐开线用折线（CreateLine）逼近，比 CreateSpline2 更可靠稳定。<br/>
        /// 草图需已处于激活状态。
        /// </summary>
        private bool DrawOneToothSlot(double module, int teeth, double pressureAngleDeg,
                                      double backlash, double clearance, double offsetAngle = 0.0)
        {
            double pressureAngle = pressureAngleDeg * Math.PI / 180.0;
            double pitchRadius   = module * teeth / 2.0;
            double outerRadius   = pitchRadius + module;
            // clearance 是无量纲系数（0.25 = 25%），齿根深度 = module*(1+clearance)
            double rootRadius    = Math.Max(module * 0.1, pitchRadius - module * (1.0 + clearance));
            double baseRadius    = pitchRadius * Math.Cos(pressureAngle);
            double pitchAngle    = 2.0 * Math.PI / teeth;

            if (baseRadius <= 1e-9 || outerRadius <= rootRadius)
            {
                LastError = "齿轮参数错误：基圆或齿顶圆无效。";
                return false;
            }

            double halfToothAngle = Math.PI / (2.0 * teeth);
            if (backlash > 0 && pitchRadius > 1e-9)
                halfToothAngle -= backlash / (2.0 * pitchRadius);
            halfToothAngle = Math.Max(halfToothAngle, Math.PI / (8.0 * teeth));

            double involuteAtPitch = Math.Tan(pressureAngle) - pressureAngle;
            double rotateAngle     = halfToothAngle - involuteAtPitch;
            double startRadius     = Math.Max(rootRadius, baseRadius);
            double tStart          = startRadius <= baseRadius
                ? 0.0
                : Math.Sqrt(startRadius * startRadius / (baseRadius * baseRadius) - 1.0);
            double tEnd    = Math.Sqrt(outerRadius * outerRadius / (baseRadius * baseRadius) - 1.0);
            // 折线段数：多齿轮适当减少，保证草图总实体数可控（约 200/teeth，至少 4）
            int samples    = Math.Max(4, Math.Min(8, 200 / Math.Max(teeth, 1)));

            // ── 计算渐开线基础点（坐标系原点为齿轮中心）─────────────────────────
            var rightBase = new List<Point2D>(samples + 1);
            var leftBase  = new List<Point2D>(samples + 1);
            for (int i = 0; i <= samples; i++)
            {
                double t      = tStart + (tEnd - tStart) * i / samples;
                Point2D p     = InvolutePoint(baseRadius, t);
                Point2D right = RotatePoint(p, rotateAngle);
                rightBase.Add(right);
                leftBase.Add(new Point2D(right.X, -right.Y));  // 关于 X 轴镜像
            }

            // ── 应用 offsetAngle，同时决定左侧翼 pitchAngle 旋转 ─────────────────
            // 右侧翼属于当前齿，左侧翼属于下一个齿（偏移 pitchAngle）
            List<Point2D> rightFlank = RotatePoints(rightBase, offsetAngle);
            List<Point2D> leftFlank  = RotatePoints(leftBase,  pitchAngle + offsetAngle);

            Point2D rightRoot = rightFlank[0];
            Point2D rightTip  = rightFlank[samples];
            Point2D leftRoot  = leftFlank[0];
            Point2D leftTip   = leftFlank[samples];

            // ── 段1：右侧渐开线（root→tip）折线 ──────────────────────────────────
            for (int i = 0; i < samples; i++)
                _doc.SketchManager.CreateLine(
                    rightFlank[i].X,   rightFlank[i].Y,   0,
                    rightFlank[i+1].X, rightFlank[i+1].Y, 0);

            // ── 段2：齿顶圆弧（rightTip → leftTip，逆时针跨过槽顶）────────────────
            {
                double a1 = Math.Atan2(rightTip.Y, rightTip.X);
                double a2 = Math.Atan2(leftTip.Y,  leftTip.X);
                if (a2 <= a1) a2 += 2.0 * Math.PI;  // 确保 a2 > a1（逆时针方向）
                Point2D tipMid = PolarPoint(outerRadius, (a1 + a2) * 0.5);
                _doc.SketchManager.Create3PointArc(
                    rightTip.X, rightTip.Y, 0,
                    leftTip.X,  leftTip.Y,  0,
                    tipMid.X,   tipMid.Y,   0);
            }

            // ── 段3：左侧渐开线（tip→root）折线（反向）──────────────────────────
            for (int i = samples; i > 0; i--)
                _doc.SketchManager.CreateLine(
                    leftFlank[i].X,   leftFlank[i].Y,   0,
                    leftFlank[i-1].X, leftFlank[i-1].Y, 0);

            // ── 段4：齿根圆弧（leftRoot → rightRoot，顺时针跨过槽底）────────────
            {
                double b1 = Math.Atan2(leftRoot.Y,  leftRoot.X);
                double b2 = Math.Atan2(rightRoot.Y, rightRoot.X);
                // 根弧：leftRoot 在 rightRoot 顺时针之前，即 b1 > b2
                if (b1 <= b2) b1 += 2.0 * Math.PI;
                Point2D rootMid = PolarPoint(rootRadius, (b1 + b2) * 0.5);
                _doc.SketchManager.Create3PointArc(
                    leftRoot.X,  leftRoot.Y,  0,
                    rightRoot.X, rightRoot.Y, 0,
                    rootMid.X,   rootMid.Y,   0);
            }

            return true;
        }

        /// <summary>
        /// 斜齿轮：用法向模数换算端面模数后调用直齿轮逻辑建模（外形正确的展示模型），
        /// 并输出警告说明几何上仍是直齿近似。
        /// </summary>
        private bool DoCreateHelicalGear(double module, int teeth, double thickness,
                                         double helixAngleDeg, double pressureAngleDeg,
                                         double boreDiameter, double backlash, double clearance)
        {
            if (module <= 0)
            {
                LastError = "CreateHelicalGear 失败：module 必须大于 0。";
                return false;
            }
            if (teeth < 6)
            {
                LastError = "CreateHelicalGear 失败：teeth 至少为 6。";
                return false;
            }

            if (helixAngleDeg <= 0 || helixAngleDeg >= 90)
                helixAngleDeg = 15.0;
            if (pressureAngleDeg <= 0)
                pressureAngleDeg = 20.0;
            if (clearance <= 0 || clearance > 2.0) clearance = 0.25;
            if (thickness <= 0)
                thickness = Math.Max(module * 8.0, 0.008);

            // 法向模数 mn → 端面模数 mt = mn / cos(β)
            // 斜齿轮外圆直径按端面模数计算，齿廓按法向参数
            double helixRad       = helixAngleDeg * Math.PI / 180.0;
            double transModule    = module / Math.Cos(helixRad);

            Warnings.Add($"⚠ 斜齿轮（螺旋角 {helixAngleDeg:F1}°）已创建为直齿近似模型。" +
                         $"法向模数 {module * 1000:F2}mm → 端面模数 {transModule * 1000:F2}mm，" +
                         $"节圆直径 {transModule * teeth * 1000:F1}mm。" +
                         "如需精确制造用模型，建议在 SolidWorks Toolbox 中生成斜齿轮。");

            // 用端面模数驱动几何，保持外圆直径与节圆直径正确
            return DoCreateSpurGear(transModule, teeth, thickness, pressureAngleDeg,
                                    boreDiameter, backlash, clearance);
        }

        private bool DoCreateRackGear(double module, int teeth, double thickness,
                                      double height, double pressureAngleDeg,
                                      double backlash, double clearance)
        {
            if (module <= 0)
            {
                LastError = "CreateRackGear 失败：module 必须大于 0。";
                return false;
            }

            if (teeth < 2)
            {
                LastError = "CreateRackGear 失败：teeth 至少为 2。";
                return false;
            }

            if (thickness <= 0)
                thickness = Math.Max(module * 8.0, 0.008);

            if (pressureAngleDeg <= 0)
                pressureAngleDeg = 20.0;

            if (clearance <= 0 || clearance > 2.0) clearance = 0.25;

            if (_doc == null && _swApp.ActiveDoc == null && !DoNewPart())
                return false;

            EnsureDoc();
            _doc.ClearSelection2(true);

            // 齿条使用 Front 平面，与齿轮保持一致（齿面在 XY 平面，Z 方向拉伸）
            if (!DoSelectPlane("Front"))
                return false;

            if (!DoInsertSketch())
                return false;

            try
            {
                List<Point2D> outline = BuildRackGearOutline(
                    module,
                    teeth,
                    height,
                    pressureAngleDeg,
                    backlash,
                    clearance);

                if (outline.Count < 6)
                {
                    LastError = "CreateRackGear 失败：齿条轮廓点数量不足。";
                    return false;
                }

                if (!CreateClosedPolyline(outline))
                    return false;

                if (!DoCloseSketch())
                    return false;

                if (!DoExtrude(thickness, false, false, 0))
                    return false;

                return true;
            }
            catch (Exception ex)
            {
                LastError = $"CreateRackGear 失败：{ex.Message}";
                try { _doc.SketchManager.InsertSketch(true); } catch { }
                return false;
            }
        }

        private bool TrySelectCylinderFaceForAxisMark1(bool append)
            => TrySelectCylinderFaceForAxis(append, mark: 1);

        #endregion

        // =================================================================
        // 辅助
        // =================================================================

        private void EnsureDoc()
        {
            if (_doc == null)
                _doc = (IModelDoc2)_swApp.ActiveDoc
                       ?? throw new InvalidOperationException("没有活动零件文档。请先执行 NewPart。");
        }

        /// <summary>获取文档中第一个实体，若无则返回 null</summary>
        private IBody2 GetFirstSolidBody()
        {
            try
            {
                var partDoc = _doc as IPartDoc;
                if (partDoc == null) return null;
                var bodies = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                if (bodies == null || bodies.Length == 0) return null;
                return bodies[0] as IBody2;
            }
            catch { return null; }
        }

        /// <summary>若当前无边选择，则尝试自动选中实体所有边；返回是否有边可用</summary>
        private bool EnsureEdgesSelected()
        {
            var selMgr = _doc.ISelectionManager;
            if (selMgr != null && selMgr.GetSelectedObjectCount2(-1) > 0)
                return true;  // 用户已手动选择，直接使用

            var body = GetFirstSolidBody();
            if (body == null) return false;

            try
            {
                var edges = body.GetEdges() as object[];
                if (edges == null || edges.Length == 0) return false;

                bool first = true;
                foreach (var edgeObj in edges)
                {
                    var edge = edgeObj as IEdge;
                    if (edge == null) continue;
                    // IEdge 没有 Select方法，用获取中点坐标并调用 SelectByID2
                    double[] pt = edge.Evaluate(0.5) as double[];
                    if (pt == null || pt.Length < 3) continue;
                    _doc.Extension.SelectByID2("", "EDGE", pt[0], pt[1], pt[2], !first, 0, null, 0);
                    first = false;
                }
                return (_doc.ISelectionManager?.GetSelectedObjectCount2(-1) ?? 0) > 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// 自动选择“顶面”用于抽壳。
        /// 选取“法向向外且距原点最远”的面，即实体最末端的拉伸面。
        /// 此方法耗用 normal 与重心的点积，对 Front 和 Top 平面建模均适用。
        /// </summary>
        private bool AutoSelectTopFace()
        {
            var body = GetFirstSolidBody();
            if (body == null) return false;

            try
            {
                var faces = body.GetFaces() as object[];
                if (faces == null || faces.Length == 0) return false;

                IFace2 bestFace = null;
                double bestScore = double.MinValue;

                foreach (var faceObj in faces)
                {
                    var face = faceObj as IFace2;
                    if (face == null) continue;

                    var normal = face.Normal as double[];
                    if (normal == null || normal.Length < 3) continue;

                    double[] box = face.GetBox() as double[];
                    if (box == null || box.Length < 6) continue;

                    // 重心坐标
                    double cx = (box[0] + box[3]) / 2;
                    double cy = (box[1] + box[4]) / 2;
                    double cz = (box[2] + box[5]) / 2;

                    // 评分：法向与重心向量的点积——表示该面“法向指向同側且距原点远”，
                    // 对所有拉伸方向均有效（Front 平面 +Z、Top 平面 +Y 均包含）。
                    double score = normal[0] * cx + normal[1] * cy + normal[2] * cz;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestFace  = face;
                    }
                }

                if (bestFace == null) return false;

                double[] bestBox = bestFace.GetBox() as double[];
                if (bestBox == null || bestBox.Length < 6) return false;
                double bcx = (bestBox[0] + bestBox[3]) / 2;
                double bcy = (bestBox[1] + bestBox[4]) / 2;
                double bcz = (bestBox[2] + bestBox[5]) / 2;
                return _doc.Extension.SelectByID2("", "FACE", bcx, bcy, bcz, false, 0, null, 0);
            }
            catch { return false; }
        }

        private IFeature FindFeatureByName(string name)
        {
            if (_doc == null || string.IsNullOrWhiteSpace(name)) return null;

            var feature = _doc.FirstFeature() as IFeature;
            while (feature != null)
            {
                if (string.Equals(feature.Name, name, StringComparison.OrdinalIgnoreCase))
                    return feature;
                feature = feature.GetNextFeature() as IFeature;
            }
            return null;
        }

        private IFeature FindPlaneByName(string plane)
        {
            foreach (var alias in MapPlaneName(plane))
            {
                var feature = FindFeatureByName(alias);
                if (feature != null)
                    return feature;
            }
            return null;
        }

        private List<IFeature> GetSelectedOrLastFeatures()
        {
            var features = new List<IFeature>();
            var selectionMgr = _doc.ISelectionManager;
            if (selectionMgr != null)
            {
                int count = selectionMgr.GetSelectedObjectCount2(-1);
                for (int i = 1; i <= count; i++)
                {
                    var selected = selectionMgr.GetSelectedObject6(i, -1) as IFeature;
                    if (selected != null)
                        features.Add(selected);
                }
            }

            if (features.Count == 0 && _lastFeature != null)
                features.Add(_lastFeature);

            return features;
        }

        private List<Point2D> BuildRackGearOutline(double module, int teeth,
                                                   double height,
                                                   double pressureAngleDeg,
                                                   double backlash,
                                                   double clearance)
        {
            double pressureAngle = pressureAngleDeg * Math.PI / 180.0;
            double pitch = Math.PI * module;
            double addendum = module;
            double dedendum = module * (1.0 + clearance);   // clearance 是系数
            double rootY = -dedendum;
            double tipY = addendum;
            double totalHeight = height > 0 ? height : addendum + dedendum + module;
            double bottomY = tipY - totalHeight;
            if (bottomY >= rootY)
                bottomY = rootY - module;

            double toothThickness = pitch / 2.0 - backlash;
            toothThickness = Math.Max(toothThickness, pitch * 0.2);
            double halfTooth = toothThickness / 2.0;
            double tipInset = addendum * Math.Tan(pressureAngle);
            double tipHalf = Math.Max(module * 0.1, halfTooth - tipInset);
            double length = teeth * pitch;
            double leftEdge = -length / 2.0;
            double rightEdge = length / 2.0;

            List<Point2D> outline = new List<Point2D>
            {
                new Point2D(leftEdge, bottomY),
                new Point2D(leftEdge, rootY)
            };

            for (int i = 0; i < teeth; i++)
            {
                double center = leftEdge + pitch * (i + 0.5);
                double leftRoot = center - halfTooth;
                double rightRoot = center + halfTooth;
                double leftTip = center - tipHalf;
                double rightTip = center + tipHalf;

                AppendPoint(outline, new Point2D(leftRoot, rootY));
                AppendPoint(outline, new Point2D(leftTip, tipY));
                AppendPoint(outline, new Point2D(rightTip, tipY));
                AppendPoint(outline, new Point2D(rightRoot, rootY));
            }

            AppendPoint(outline, new Point2D(rightEdge, rootY));
            AppendPoint(outline, new Point2D(rightEdge, bottomY));
            return outline;
        }

        private static Point2D InvolutePoint(double baseRadius, double t)
        {
            double x = baseRadius * (Math.Cos(t) + t * Math.Sin(t));
            double y = baseRadius * (Math.Sin(t) - t * Math.Cos(t));
            return new Point2D(x, y);
        }

        private static Point2D RotatePoint(Point2D point, double angle)
        {
            double cos = Math.Cos(angle);
            double sin = Math.Sin(angle);
            return new Point2D(
                point.X * cos - point.Y * sin,
                point.X * sin + point.Y * cos);
        }

        private static Point2D PolarPoint(double radius, double angle)
        {
            return new Point2D(radius * Math.Cos(angle), radius * Math.Sin(angle));
        }

        private static List<Point2D> RotatePoints(List<Point2D> points, double angle)
        {
            List<Point2D> result = new List<Point2D>(points.Count);
            foreach (Point2D point in points)
                result.Add(RotatePoint(point, angle));
            return result;
        }

        private static void AddArcPoints(List<Point2D> outline, double radius,
                                         double startAngle, double endAngle,
                                         int segments)
        {
            double span = endAngle - startAngle;
            int count = Math.Max(segments, (int)Math.Ceiling(Math.Abs(span) / (Math.PI / 18.0)));
            for (int i = 1; i <= count; i++)
            {
                double angle = startAngle + span * i / count;
                AppendPoint(outline, PolarPoint(radius, angle));
            }
        }

        private static void AppendPoint(List<Point2D> outline, Point2D point)
        {
            if (outline.Count == 0)
            {
                outline.Add(point);
                return;
            }

            Point2D last = outline[outline.Count - 1];
            if (Distance(last, point) < 1e-7)
                return;

            outline.Add(point);
        }

        private bool CreateClosedPolyline(List<Point2D> points)
        {
            if (points == null || points.Count < 3)
            {
                LastError = "轮廓点不足，无法创建闭合草图。";
                return false;
            }

            for (int i = 0; i < points.Count; i++)
            {
                Point2D a = points[i];
                Point2D b = points[(i + 1) % points.Count];
                if (Distance(a, b) < 1e-7)
                    continue;

                var seg = _doc.SketchManager.CreateLine(a.X, a.Y, 0, b.X, b.Y, 0);
                if (seg == null)
                {
                    LastError = "创建齿轮轮廓线段失败。";
                    return false;
                }
            }

            return true;
        }

        private static double Distance(Point2D a, Point2D b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        // =================================================================
        // 标准件一键创建
        // =================================================================

        #region 标准件

        /// <summary>
        /// 六角头螺栓：头部（六边形）在 Top 平面向上拉伸，杆部（圆柱）向下拉伸，保证同轴。
        /// 对边距 s ≈ 1.73d，头高 k ≈ 0.65d，六边形外接圆半径 = s/√3。
        /// </summary>
        private bool DoCreateBolt(double nomDiameter, double totalLength)
        {
            if (nomDiameter <= 0) { LastError = "nominal_diameter 必须大于 0"; return false; }
            if (totalLength <= 0) { LastError = "length 必须大于 0";            return false; }

            double d    = nomDiameter;
            double s    = d * 1.73;               // 对边距 s ≈ 1.73d
            double k    = d * 0.65;               // 头高 k ≈ 0.65d
            double hexR = s / Math.Sqrt(3.0);     // 六边形外接圆半径

            if (!DoNewPart()) return false;
            _doc.ClearSelection2(true);

            // === 1. 六角头：Top 平面，向上（默认方向）拉伸 k ===
            if (!DoSelectPlane("Top"))        return false;
            if (!DoInsertSketch())            return false;
            if (!DoDrawPolygon(0, 0, hexR, 6)) return false;
            if (!DoCloseSketch())             return false;
            if (!DoExtrude(k, false, false, 0)) return false;

            // === 2. 杆部：Top 平面，向下（flipDir=true）拉伸 totalLength ===
            _doc.ClearSelection2(true);
            if (!DoSelectPlane("Top"))           return false;
            if (!DoInsertSketch())               return false;
            if (!DoDrawCircle(0, 0, d / 2.0))   return false;
            if (!DoCloseSketch())                return false;
            if (!DoExtrude(totalLength, true, false, 0)) return false;  // true = 向下

            return true;
        }

        /// <summary>
        /// 六角螺母：六边形体 + 贯穿中心孔。
        /// 对边距 s ≈ 1.73d，螺母高度 m ≈ 0.8d（nutHeight=0 时自动）。
        /// </summary>
        private bool DoCreateNut(double nomDiameter, double nutHeight)
        {
            if (nomDiameter <= 0) { LastError = "nominal_diameter 必须大于 0"; return false; }

            double d    = nomDiameter;
            double s    = d * 1.73;
            double m    = nutHeight > 0 ? nutHeight : d * 0.8;
            double hexR = s / Math.Sqrt(3.0);

            if (!DoNewPart()) return false;
            _doc.ClearSelection2(true);

            // === 1. 六角体：Top 平面，向上拉伸 m ===
            if (!DoSelectPlane("Top"))         return false;
            if (!DoInsertSketch())             return false;
            if (!DoDrawPolygon(0, 0, hexR, 6)) return false;
            if (!DoCloseSketch())              return false;
            if (!DoExtrude(m, false, false, 0)) return false;

            // === 2. 穿孔：Top 平面，贯穿切除 ===
            _doc.ClearSelection2(true);
            if (!DoSelectPlane("Top"))          return false;
            if (!DoInsertSketch())              return false;
            if (!DoDrawCircle(0, 0, d / 2.0))  return false;
            if (!DoCloseSketch())               return false;
            if (!DoCutExtrude(0, true)) return false;  // throughAll = true

            return true;
        }

        /// <summary>
        /// 平垫圈：外圆 + 内圆同草图 → 环形截面拉伸。
        /// 内径 = 公称直径 × 1.05（含间隙），外径 ≈ 2.5d，厚度 ≈ 0.2d。
        /// </summary>
        private bool DoCreateWasher(double nomDiameter, double outerDiam, double thickness)
        {
            if (nomDiameter <= 0) { LastError = "nominal_diameter 必须大于 0"; return false; }

            double d = nomDiameter;
            if (outerDiam <= 0) outerDiam = d * 2.5;
            if (thickness <= 0) thickness = d * 0.2;
            if (thickness < 0.0005) thickness = 0.0005;   // 最小 0.5 mm

            double innerR = d / 2.0 * 1.05;
            double outerR = outerDiam / 2.0;

            if (innerR >= outerR)
            {
                LastError = $"外径 ({outerDiam * 1000:F1}mm) 必须大于公称直径 ({d * 1000:F1}mm)。";
                return false;
            }

            if (!DoNewPart()) return false;
            _doc.ClearSelection2(true);

            // 外圆 + 内圆在同一草图 = 环形截面
            if (!DoSelectPlane("Top"))          return false;
            if (!DoInsertSketch())              return false;
            if (!DoDrawCircle(0, 0, outerR))   return false;
            if (!DoDrawCircle(0, 0, innerR))   return false;   // 内圆挖孔
            if (!DoCloseSketch())               return false;
            if (!DoExtrude(thickness, false, false, 0)) return false;

            return true;
        }

        /// <summary>
        /// 圆柱体快捷创建（Top 平面画圆 → 拉伸）。
        /// </summary>
        private bool DoCreateCylinder(double diameter, double height)
        {
            if (diameter <= 0) { LastError = "diameter 必须大于 0"; return false; }
            if (height   <= 0) { LastError = "height 必须大于 0";   return false; }

            if (!DoNewPart()) return false;
            _doc.ClearSelection2(true);

            if (!DoSelectPlane("Top"))              return false;
            if (!DoInsertSketch())                  return false;
            if (!DoDrawCircle(0, 0, diameter / 2.0)) return false;
            if (!DoCloseSketch())                   return false;
            if (!DoExtrude(height, false, false, 0)) return false;

            return true;
        }

        #endregion

        // =================================================================
        // 文档查询（只读，不修改文档）
        // =================================================================

        #region 文档查询

        /// <summary>列出当前文档的用户特征（跳过系统平面/原点等）</summary>
        private string DoListFeatures()
        {
            EnsureDoc();
            try
            {
                var featuresArr = _doc.FeatureManager.GetFeatures(true) as object[];
                if (featuresArr == null || featuresArr.Length == 0)
                    return "当前文档无特征。";

                var sb = new System.Text.StringBuilder();
                int count = 0;

                // SolidWorks 系统特征类型名称（跳过，只展示用户建模特征）
                var skipTypes = new System.Collections.Generic.HashSet<string>
                {
                    "OriginProfileFeature", "3DProfileFeature", "RefPlane",
                    "RefAxis", "RefPoint", "SketchBlockDefinition"
                };

                foreach (var obj in featuresArr)
                {
                    var feat = obj as IFeature;
                    if (feat == null) continue;
                    string typeName = feat.GetTypeName2() ?? "Unknown";
                    if (skipTypes.Contains(typeName)) continue;
                    count++;
                    if (count <= 50)
                        sb.AppendLine($"  [{count}] {feat.Name}  ({typeName})");
                }

                if (count > 50)
                    sb.AppendLine($"  ...（已省略 {count - 50} 个，共 {count} 个）");

                if (count == 0)
                    return "文档只含系统特征（基准面/原点），尚无用户建模特征。";

                return $"共 {count} 个用户特征：\n{sb}";
            }
            catch (Exception ex)
            {
                return $"列出特征失败：{ex.Message}";
            }
        }

        /// <summary>获取当前文档综合信息：文档类型 + 特征列表</summary>
        private string DoGetModelInfo()
        {
            EnsureDoc();
            var sb = new System.Text.StringBuilder();

            int docType = _doc.GetType();
            string docTypeName = docType == 1 ? "零件 (Part)" :
                                 docType == 2 ? "装配体 (Assembly)" : "工程图 (Drawing)";
            sb.AppendLine($"文档类型：{docTypeName}");

            // 特征列表
            sb.AppendLine();
            sb.Append(DoListFeatures());

            return sb.ToString();
        }

        #endregion
    }
}
