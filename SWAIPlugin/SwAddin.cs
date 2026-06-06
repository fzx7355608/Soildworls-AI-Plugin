using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swpublished;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SWAIPlugin
{
    /// <summary>
    /// SolidWorks AI 建模助手插件主类。
    /// GUID 须与 register.bat / AssemblyInfo.cs 里的保持一致。
    /// </summary>
    [Guid("3D9CE4F1-7A2B-48C6-A0D5-B1E843947561")]
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [ProgId("SWAIPlugin.SwAddin")]
    public class SwAddin : ISwAddin
    {
        // 仅程序集内使用，避免暴露到 COM 类型库
        internal static ISldWorks SwApp { get; private set; }

        /// <summary>
        /// 静态构造：注册 AssemblyResolve，确保 SolidWorks interop 程序集
        /// 在 SW 进程中只加载一份。当 Private=true 把 interop DLL 复制到
        /// 输出目录时，如果 SW 已经在自己目录加载了同一个程序集，两份程序
        /// 集类型身份不同会导致 InvalidCastException（即"找不到指定的转换"）。
        /// 此处 AssemblyResolve 拦截重复加载，优先返回已加载的版本。
        /// </summary>
        static SwAddin()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string reqName = new AssemblyName(args.Name).Name;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (string.Equals(asm.GetName().Name, reqName,
                                      StringComparison.OrdinalIgnoreCase))
                        return asm;
                }
                return null;
            };
        }

        private int            _addinCookie;
        private ITaskpaneView  _taskPaneView;
        private ChatTaskPane   _chatControl;

        // ----------------------------------------------------------------
        // ISwAddin
        // ----------------------------------------------------------------

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            try
            {
                SwApp        = (ISldWorks)ThisSW;
                _addinCookie = Cookie;
                // SetAddinCallbackInfo 仅用于注册工具栏/菜单回调，
                // 纯任务面板插件不需要，且会因 interop 类型身份冲突导致 InvalidCastException
                // SwApp.SetAddinCallbackInfo(0, this, Cookie);

                try
                {
                    CreateTaskPane();
                }
                catch (Exception paneEx)
                {
                    LogError("CreateTaskPane", paneEx);
                    SwApp.SendMsgToUser2(
                        "SWAIPlugin 已加载，但任务面板初始化失败。\n" +
                        "请查看日志: %TEMP%\\SWAIPlugin.log",
                        0,
                        0);
                }

                // 记录成功加载（确认当前 DLL 版本已生效）
                try
                {
                    string log = Path.Combine(Path.GetTempPath(), "SWAIPlugin.log");
                    string ver = System.Reflection.Assembly.GetExecutingAssembly()
                                     .GetName().Version?.ToString() ?? "unknown";
                    File.AppendAllText(log,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 插件加载成功 v{ver}\r\n\r\n");
                }
                catch { }

                return true;
            }
            catch (Exception ex)
            {
                LogError("ConnectToSW", ex);
                string logPath = Path.Combine(Path.GetTempPath(), "SWAIPlugin.log");
                MessageBox.Show(
                    $"[SWAIPlugin] 加载失败：\n{ex.GetType().Name}: {ex.Message}\n\n详细日志：{logPath}",
                    "SWAIPlugin 错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            try
            {
                RemoveTaskPane();

                if (SwApp != null)
                {
                    Marshal.ReleaseComObject(SwApp);
                    SwApp = null;
                }
            }
            catch { /* 卸载时不抛出异常 */ }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            return true;
        }

        // ----------------------------------------------------------------
        // 任务面板
        // ----------------------------------------------------------------

        private void CreateTaskPane()
        {
            _taskPaneView = SwApp.CreateTaskpaneView2("", "AI 建模助手");
            _chatControl  = new ChatTaskPane(SwApp);
            _chatControl.CreateControl();

            // ── 安装 SynchronizationContext ──────────────────────────────
            // SolidWorks 插件不调用 Application.Run()，SynchronizationContext.Current
            // 默认为 null，导致 async/await 的后续代码在线程池（MTA）线程上执行。
            // 对 SolidWorks COM 对象的调用必须在 STA 线程上，所以需要手动安装。
            // ControlSynchronizationContext 用 Control.BeginInvoke/Invoke 把
            // 后续代码调度回 STA 线程，彻底解决 MTA 公寓违规崩溃。
            if (SynchronizationContext.Current == null)
                SynchronizationContext.SetSynchronizationContext(
                    new ControlSynchronizationContext(_chatControl));

            // Handle.ToInt32() 在 64 位系统若句柄超过 32 位范围会抛 OverflowException
            // 改用 unchecked 转换，SolidWorks API 接受低 32 位（实际 HWND 通常在低 32 位范围内）
            _taskPaneView.DisplayWindowFromHandle(
                unchecked((int)_chatControl.Handle.ToInt64()));
            _chatControl.Show();
        }

        private void RemoveTaskPane()
        {
            if (_taskPaneView != null)
            {
                _taskPaneView.DeleteView();
                Marshal.ReleaseComObject(_taskPaneView);
                _taskPaneView = null;
            }

            if (_chatControl != null)
            {
                _chatControl.Dispose();
                _chatControl = null;
            }
        }

        private static void LogError(string stage, Exception ex)
        {
            try
            {
                string log = Path.Combine(Path.GetTempPath(), "SWAIPlugin.log");
                File.AppendAllText(log,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {stage}\r\n{ex}\r\n\r\n");
            }
            catch
            {
                // 记录日志失败时不影响插件执行
            }
        }
    }

    // =========================================================================
    /// <summary>
    /// 基于 WinForms Control 的 SynchronizationContext。
    ///
    /// 在 SolidWorks 插件中，SolidWorks 不调用 Application.Run()，因此
    /// SynchronizationContext.Current 默认为 null。这会导致 async/await 的
    /// 后续代码在线程池（MTA）线程上运行，与 SolidWorks COM 对象（STA）
    /// 产生公寓线程冲突，触发 mscorlib 崩溃。
    ///
    /// 此上下文使用 Control.BeginInvoke/Invoke 把后续代码调度回 STA 线程，
    /// 确保所有 async/await 代码都运行在正确的线程上。
    /// </summary>
    internal sealed class ControlSynchronizationContext : SynchronizationContext
    {
        private readonly Control _control;

        public ControlSynchronizationContext(Control control)
        {
            _control = control;
        }

        /// <summary>异步投递（async/await 后续代码使用此方法）</summary>
        public override void Post(SendOrPostCallback d, object state)
        {
            if (_control.IsHandleCreated && !_control.IsDisposed)
                _control.BeginInvoke(d, state);
            else
                // 控件已销毁（插件被卸载），降级到线程池执行
                System.Threading.ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        /// <summary>同步投递（少数场景使用）</summary>
        public override void Send(SendOrPostCallback d, object state)
        {
            if (_control.IsHandleCreated && !_control.IsDisposed)
            {
                if (_control.InvokeRequired)
                    _control.Invoke(d, new object[] { state });
                else
                    d(state);
            }
            else
            {
                d(state);
            }
        }

        public override SynchronizationContext CreateCopy() =>
            new ControlSynchronizationContext(_control);
    }
}
