using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SWAIPlugin.Agent;
using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SWAIPlugin
{
    /// <summary>
    /// 任务面板：聊天式 AI 建模助手 UI
    /// </summary>
    public class ChatTaskPane : UserControl
    {
        // ── 控件 ──────────────────────────────────────────────────────────
        private RichTextBox _chatHistory;
        private TextBox     _inputBox;
        private Button      _sendButton;
        private Button      _stopButton;    // 终止当前任务
        private Label       _statusLabel;
        private Button      _settingsButton;

        // ── 服务 ──────────────────────────────────────────────────
        private readonly ISldWorks            _swApp;
        private readonly AIService            _aiService;   // 保留：设置对话框仍使用它
        private readonly SwOperationExecutor  _executor;
        private readonly AgentMemory          _agentMemory;
        private          AgentOrchestrator    _agent;       // 按需重建（API key 变更后）
        private          CancellationTokenSource _cts;      // 控制当前 ReAct 循环
        private string _apiKey  = "";
        private string _apiBase = "https://api.deepseek.com";
        private string _model   = "deepseek-v4-pro";

        // ── 配置文件路径 ──────────────────────────────────────────────────
        private static string ConfigPath => Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
            "SWAIPlugin", "config.json");

        // =================================================================
        public ChatTaskPane(ISldWorks swApp)
        {
            _swApp       = swApp;
            _aiService   = new AIService();
            _executor    = new SwOperationExecutor(swApp, this);
            _agentMemory = new AgentMemory();

            Build();
            LoadConfig();

            // 旧 AIService（备用）
            _aiService.SetApiKey(_apiKey);
            _aiService.SetApiBase(_apiBase);
            _aiService.SetModel(_model);

            // 新 Agent
            RebuildAgent();

            AppendSystem("你好！我是 SolidWorks AI 建模 Agent（ReAct 模式）。\n" +
                         "请描述你想要创建的零件，例如：\n" +
                         "  • 一个直径 100mm、高 50mm 的圆柱\n" +
                         "  • 长 100mm 宽 80mm 高 20mm 的长方体\n" +
                         "  • 模数 2 齿数 24 的直齿轮\n\n" +
                         "按 Ctrl+Enter 或点击「发送」开始建模。");
        }

        /// <summary>API 配置变更后重建 Agent 实例</summary>
        private void RebuildAgent()
        {
            var config = new AgentConfig
            {
                ApiKey  = _apiKey,
                ApiBase = _apiBase,
                Model   = _model
            };
            var registry = ToolFactory.CreateRegistry(_executor, _agentMemory);
            _agent = new AgentOrchestrator(registry, _agentMemory, config, _executor);

            // 每步执行时在 UI 上显示进度
            _agent.OnStep = (step, toolName, result) =>
                SafeInvoke(() => SetStatus($"第{step}步：{toolName} → {TruncateForStatus(result)}"));
        }

        // ── 构建 UI ────────────────────────────────────────────────────────
        private void Build()
        {
            this.Dock      = DockStyle.Fill;
            this.BackColor = Color.White;
            this.Font      = new Font("微软雅黑", 9f);

            // 聊天记录区
            _chatHistory = new RichTextBox
            {
                Dock        = DockStyle.Fill,
                ReadOnly    = true,
                BackColor   = Color.FromArgb(247, 248, 250),
                BorderStyle = BorderStyle.None,
                Font        = new Font("微软雅黑", 9f),
                ScrollBars  = RichTextBoxScrollBars.Vertical,
            };

            // 底部输入区容器
            var inputPanel = new Panel
            {
                Dock      = DockStyle.Bottom,
                Height    = 76,
                BackColor = Color.White,
                Padding   = new Padding(6),
            };

            _inputBox = new TextBox
            {
                Multiline   = true,
                Dock        = DockStyle.Fill,
                Font        = new Font("微软雅黑", 9f),
                AcceptsReturn = true,
            };
            _inputBox.Text = "";
            _inputBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Return && e.Control)
                {
                    e.SuppressKeyPress = true;
                    _ = SendAsync();
                }
            };

            _sendButton = new Button
            {
                Text      = "发送",
                Dock      = DockStyle.Right,
                Width     = 64,
                BackColor = Color.FromArgb(0, 120, 212),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font      = new Font("微软雅黑", 9f, FontStyle.Bold),
                Cursor    = Cursors.Hand,
            };
            _sendButton.FlatAppearance.BorderSize = 0;
            _sendButton.Click += (s, e) => _ = SendAsync();

            _stopButton = new Button
            {
                Text      = "✖ 终止",
                Dock      = DockStyle.Right,
                Width     = 60,
                BackColor = Color.FromArgb(200, 50, 50),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font      = new Font("微软雅黑", 9f, FontStyle.Bold),
                Cursor    = Cursors.Hand,
                Enabled   = false,    // 就绪时禁用，运行时才开展
            };
            _stopButton.FlatAppearance.BorderSize = 0;
            _stopButton.Click += (s, e) =>
            {
                _cts?.Cancel();
                _stopButton.Enabled = false;
                SetStatus("正在终止任务…");
            };

            inputPanel.Controls.Add(_inputBox);
            inputPanel.Controls.Add(_stopButton);
            inputPanel.Controls.Add(_sendButton);

            // 状态栏
            var statusPanel = new Panel
            {
                Dock      = DockStyle.Bottom,
                Height    = 28,
                BackColor = Color.FromArgb(240, 240, 240),
            };

            _statusLabel = new Label
            {
                Text      = "就绪",
                Dock      = DockStyle.Fill,
                Font      = new Font("微软雅黑", 8f),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding   = new Padding(6, 0, 0, 0),
            };

            _settingsButton = new Button
            {
                Text      = "⚙ API 密钥",
                Dock      = DockStyle.Right,
                Width     = 80,
                FlatStyle = FlatStyle.Flat,
                Font      = new Font("微软雅黑", 8f),
                Cursor    = Cursors.Hand,
            };
            _settingsButton.FlatAppearance.BorderSize = 0;
            _settingsButton.Click += OnSettings;

            statusPanel.Controls.Add(_statusLabel);
            statusPanel.Controls.Add(_settingsButton);

            // 分隔线
            var sep = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Color.FromArgb(210, 210, 210) };

            this.Controls.Add(_chatHistory);
            this.Controls.Add(inputPanel);
            this.Controls.Add(sep);
            this.Controls.Add(statusPanel);
        }

        // ── 发送消息 ───────────────────────────────────────────────────────
        private async Task SendAsync()
        {
            string msg = _inputBox.Text.Trim();
            if (string.IsNullOrEmpty(msg)) return;

            if (string.IsNullOrEmpty(_apiKey))
            {
                MessageBox.Show("请先配置 API 密钥。\n点击右下角「⚙ API 密钥」按钮进行设置。",
                                "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _inputBox.Clear();
            AppendUser(msg);
            SetUiEnabled(false);
            SetStatus("Agent 思考中…");

            // 创建本轮任务的取消令牌
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            SafeInvoke(() => _stopButton.Enabled = true);

            try
            {
                // ── Agent ReAct 循环 ──────────────────────────────────────
                var result = await _agent.RunAsync(msg, _cts.Token);

                switch (result.Kind)
                {
                    case AgentResultKind.Done:
                        AppendAssistant(result.Message);
                        SetStatus("✅ 建模完成");
                        _agentMemory.Reset(null);
                        break;

                    case AgentResultKind.Chat:
                        AppendAssistant(result.Message);
                        SetStatus("就绪");
                        break;

                    case AgentResultKind.AskUser:
                        // AI 需要用户提供信息，保持 memory 以便继续
                        AppendAssistant(result.Message);
                        SetStatus("等待用户输入…");
                        break;

                    case AgentResultKind.Cancelled:
                        AppendSystem("⏹ 任务已终止。已建的特征保留在 SolidWorks 中。");
                        SetStatus("已终止");
                        _agentMemory.Reset(null);
                        break;

                    case AgentResultKind.MaxStepsReached:
                        AppendSystem($"⚠ {result.Message}");
                        SetStatus("已达最大步骤数");
                        break;

                    case AgentResultKind.Error:
                    default:
                        AppendSystem($"❌ {result.Message}");
                        SetStatus("发生错误");
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                AppendSystem("⏹ 任务已终止。");
                SetStatus("已终止");
                _agentMemory.Reset(null);
            }
            catch (Exception ex)
            {
                AppendSystem($"❌ 错误：{ex.Message}");
                SetStatus("发生错误");
            }
            finally
            {
                SafeInvoke(() => _stopButton.Enabled = false);
                SetUiEnabled(true);
            }
        }

        private static string TruncateForStatus(string s, int max = 40) =>
            s == null ? "" : (s.Length <= max ? s : s.Substring(0, max) + "…");

        // ── 消息追加 ────────────────────────────────────────────────────────
        private void AppendUser(string text)      => AppendColored("你", text, Color.FromArgb(0, 100, 200));
        private void AppendAssistant(string text) => AppendColored("AI 助手", text, Color.FromArgb(0, 128, 0));
        private void AppendSystem(string text)    => AppendColored("系统", text, Color.Gray);

        private void AppendColored(string sender, string body, Color nameColor)
        {
            SafeInvoke(() =>
            {
                _chatHistory.SelectionStart  = _chatHistory.TextLength;
                _chatHistory.SelectionLength = 0;

                // 发送者名（彩色）
                _chatHistory.SelectionColor = nameColor;
                _chatHistory.SelectionFont  = new Font("微软雅黑", 9f, FontStyle.Bold);
                _chatHistory.AppendText($"\n【{sender}】\n");

                // 消息体
                _chatHistory.SelectionColor = Color.FromArgb(30, 30, 30);
                _chatHistory.SelectionFont  = new Font("微软雅黑", 9f);
                _chatHistory.AppendText(body + "\n");

                _chatHistory.ScrollToCaret();
            });
        }

        // ── 状态栏 / UI 控制 ────────────────────────────────────────────────
        private void SetStatus(string s) =>
            SafeInvoke(() => _statusLabel.Text = s);

        private void SetUiEnabled(bool v) =>
            SafeInvoke(() => { _inputBox.Enabled = v; _sendButton.Enabled = v; });

        private void SafeInvoke(Action a)
        {
            if (IsHandleCreated && InvokeRequired) Invoke(a);
            else a();
        }

        // ── 设置对话框 ─────────────────────────────────────────────────────
        private void OnSettings(object sender, EventArgs e)
        {
            var dlg = new SettingsDialog(_apiKey, _apiBase, _model);
            try
            {
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    _apiKey  = dlg.ApiKey.Trim();
                    _apiBase = dlg.ApiBase.Trim();
                    _model   = dlg.Model.Trim();
                    _aiService.SetApiKey(_apiKey);
                    _aiService.SetApiBase(_apiBase);
                    _aiService.SetModel(_model);
                    RebuildAgent();   // API 配置变更后重建 Agent
                    SaveConfig();
                    AppendSystem("✅ 配置已保存，Agent 已重新初始化。");
                }
            }
            finally
            {
                dlg.Dispose();
            }
        }

        // ── 配置持久化 ─────────────────────────────────────────────────────
        private void LoadConfig()
        {
            // 环境变量优先
            string env = System.Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";
            if (!string.IsNullOrEmpty(env)) _apiKey = env;

            if (File.Exists(ConfigPath))
            {
                try
                {
                    var obj = JObject.Parse(File.ReadAllText(ConfigPath));
                    if (string.IsNullOrEmpty(_apiKey))
                        _apiKey  = obj["ApiKey"]?.ToString()  ?? "";
                    _apiBase = obj["ApiBase"]?.ToString() ?? _apiBase;
                    _model   = obj["Model"]?.ToString()   ?? _model;
                }
                catch { }
            }
        }

        private void SaveConfig()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                File.WriteAllText(ConfigPath, JsonConvert.SerializeObject(
                    new { ApiKey = _apiKey, ApiBase = _apiBase, Model = _model }));
            }
            catch { }
        }
    }

    // =========================================================================
    /// <summary>API 配置设置对话框（支持 DeepSeek / OpenAI / 其他兼容服务）</summary>
    // =========================================================================
    public class SettingsDialog : Form
    {
        private readonly TextBox _keyBox;
        private readonly TextBox _baseBox;
        private readonly TextBox _modelBox;
        public string ApiKey  => _keyBox.Text;
        public string ApiBase => _baseBox.Text;
        public string Model   => _modelBox.Text;

        public SettingsDialog(string currentKey, string currentBase, string currentModel)
        {
            Text            = "AI 建模助手 — API 配置";
            Size            = new Size(480, 310);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox     = MinimizeBox = false;
            StartPosition   = FormStartPosition.CenterParent;
            Font            = new Font("微软雅黑", 9f);

            // ── API 密钥 ──────────────────────────────────────
            Controls.Add(new Label { Text = "API 密钥：", Location = new Point(12, 16), Size = new Size(80, 20) });
            _keyBox = new TextBox { Location = new Point(100, 14), Size = new Size(350, 24), Text = currentKey, PasswordChar = '*' };
            Controls.Add(_keyBox);

            var chkShow = new CheckBox { Text = "显示", Location = new Point(100, 42), Size = new Size(60, 20) };
            chkShow.CheckedChanged += (s, e) => _keyBox.PasswordChar = chkShow.Checked ? '\0' : '*';
            Controls.Add(chkShow);

            // ── 服务地址 ──────────────────────────────────────
            Controls.Add(new Label { Text = "API 地址：", Location = new Point(12, 76), Size = new Size(80, 20) });
            _baseBox = new TextBox { Location = new Point(100, 74), Size = new Size(350, 24), Text = currentBase };
            Controls.Add(_baseBox);

            // 快速选择按钮
            var btnDS = new Button { Text = "DeepSeek", Location = new Point(100, 102), Size = new Size(90, 24), FlatStyle = FlatStyle.Flat };
            btnDS.Click += (s, e) => { _baseBox.Text = "https://api.deepseek.com"; _modelBox.Text = "deepseek-v4-pro"; };
            Controls.Add(btnDS);

            var btnOA = new Button { Text = "OpenAI", Location = new Point(198, 102), Size = new Size(80, 24), FlatStyle = FlatStyle.Flat };
            btnOA.Click += (s, e) => { _baseBox.Text = "https://api.openai.com"; _modelBox.Text = "gpt-4o"; };
            Controls.Add(btnOA);

            var btnKimi = new Button { Text = "Kimi", Location = new Point(286, 102), Size = new Size(70, 24), FlatStyle = FlatStyle.Flat };
            btnKimi.Click += (s, e) => { _baseBox.Text = "https://api.moonshot.cn"; _modelBox.Text = "moonshot-v1-8k"; };
            Controls.Add(btnKimi);

            // ── 模型名称 ──────────────────────────────────────
            Controls.Add(new Label { Text = "模型：", Location = new Point(12, 140), Size = new Size(80, 20) });
            _modelBox = new TextBox { Location = new Point(100, 138), Size = new Size(350, 24), Text = currentModel };
            Controls.Add(_modelBox);

            // ── 提示 ─────────────────────────────────────────
            var tip = new Label
            {
                Text      = "DeepSeek 密钥：https://platform.deepseek.com/api_keys\n" +
                            "服务在中国大陆可直接访问。",
                Location  = new Point(12, 172),
                Size      = new Size(448, 36),
                ForeColor = Color.Gray,
                Font      = new Font("微软雅黑", 7.5f),
            };
            Controls.Add(tip);

            // ── 按钮 ─────────────────────────────────────────
            var ok = new Button
            {
                Text = "确定", Location = new Point(290, 218), Size = new Size(80, 30),
                DialogResult = DialogResult.OK,
                BackColor = Color.FromArgb(0, 120, 212), ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
            };
            ok.FlatAppearance.BorderSize = 0;
            Controls.Add(ok);

            var cancel = new Button
            {
                Text = "取消", Location = new Point(382, 218), Size = new Size(74, 30),
                DialogResult = DialogResult.Cancel,
            };
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }
    }
}
