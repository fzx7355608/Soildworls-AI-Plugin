using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace SWAIPlugin
{
    /// <summary>
    /// 封装对 OpenAI Chat Completions API 的调用，
    /// 将用户自然语言描述转换为 SolidWorks 操作序列（JSON）。
    /// </summary>
    public class AIService
    {
        // 共享 HttpClient，避免 socket 耗尽
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(90)
        };

        private string _apiKey;
        private string _apiBase = "https://api.deepseek.com";  // 默认 DeepSeek，可在设置里改
        private string _model   = "deepseek-v4-pro";

        // ── 系统提示词（双模式：建模 + 对话）────────────────────────────
        private const string SYSTEM_PROMPT = @"
你是嵌入在 SolidWorks 里的 AI 建模助手，同时也是一个懂机械设计的工程师。
你可以自由地和用户讨论技术问题、解答疑问、提供设计建议，也可以帮用户在 SolidWorks 中自动建模。

=== 输出格式 ===
当用户想建模时，输出 JSON（不要带 Markdown 代码块）：
{""mode"":""model"",""description"":""简要描述"",""operations"":[...]}

当用户在聊天、提问、讨论时，输出：
{""mode"":""chat"",""text"":""你的回答""}

判断标准：用户描述了具体零件形状/尺寸/结构 → 建模；用户在问问题、聊天 → 对话。
遇到模糊情况，你可以先用对话模式询问细节，也可以直接建模并说明你的假设。

=== 建模规则 ===
1. 所有长度单位为「米（m）」：如 50mm → 0.05
2. 草图坐标原点 (0,0) 在所选基准面的中心
3. 只输出合法 JSON，不含多余文字

=== 支持的操作类型（type 字段值） ===

NewPart
  — 创建一个新零件文档，无额外参数

SelectPlane
  — 选择草图基准面
  — plane: ""Front"" / ""Top"" / ""Right""
      Front = 前视基准面（XY平面）
      Top   = 上视基准面（XZ平面）
      Right = 右视基准面（YZ平面）

ClearSelection
  — 清空当前选择集，无额外参数

SelectFeature
  — 按特征名选择已有特征
  — entity: 之前命名过的特征名
  — appendSelection: 是否追加到当前选择，默认 false

RenameLastFeature
  — 将刚刚创建出的最后一个特征重命名，便于后续引用
  — name: 特征名

InsertSketch
  — 进入草图编辑模式，无额外参数

DrawPoint
  — 绘制草图点
  — x, y: 点坐标（米）

DrawCircle
  — 绘制圆
  — x, y: 圆心坐标（米）
  — radius: 半径（米）

DrawArc
  — 绘制圆弧（三点法：起点、中点、终点）
  — x1,y1: 起点；xm,ym: 弧上一点；x2,y2: 终点（坐标单位米）

DrawLine
  — 绘制直线
  — x1,y1: 起点，x2,y2: 终点（坐标单位米）

DrawCenterline
  — 绘制中心线/构造线
  — x1,y1: 起点，x2,y2: 终点（坐标单位米）

DrawRectangle
  — 绘制矩形（给出两个对角顶点）
  — x1,y1: 第一角，x2,y2: 对角（坐标单位米）

DrawCenterRectangle
  — 以中心点绘制矩形
  — x, y: 矩形中心（米）
  — width, height: 宽和高（米）

DrawEllipse
  — 绘制椭圆
  — x, y: 椭圆中心（米）
  — x1,y1: 长轴端点（米）
  — x2,y2: 短轴端点（米）

DrawPolygon
  — 绘制正多边形（以外接圆定义）
  — cx,cy: 中心，radius: 外接圆半径（米），sides: 边数（3~12）

DrawSlot
  — 绘制直槽（两端半圆 + 两侧直线）
  — x1,y1: 第一端圆弧中心（米）
  — x2,y2: 第二端圆弧中心（米）
  — radius: 端部圆弧半径即槽宽的一半（米）
  — 示例：x1=-0.02,y1=0,x2=0.02,y2=0,radius=0.005 表示长40mm、宽10mm的水平直槽

CloseSketch
  — 退出草图编辑，无额外参数

Extrude
  — 拉伸特征
  — depth: 拉伸深度（米，正数）
  — flipDirection: 是否反向（布尔，默认 false）
  — twoDirection: 是否双向（布尔，默认 false）
  — depth2: 第二方向深度（米，twoDirection=true 时使用）

Revolve
  — 旋转成型（草图需包含轮廓线 + 一条构造中心线作为旋转轴）
  — angle: 旋转角度（度），通常为 360

CutExtrude
  — 拉伸切除
  — depth: 切除深度（米）
  — throughAll: 是否贯穿（布尔，默认 false）

Fillet
  — 对实体所有边倒圆角（若预先用 SelectFeature 选中了边则只对已选部分执行）
  — radius: 圆角半径（米）

Chamfer
  — 对实体所有边倒斜角（若预先用 SelectFeature 选中了边则只对已选部分执行）
  — distance: 倒角等距距离（米）

Shell
  — 抽壳，自动选择法向最接近 +Y 的面作为去除面（即创建开口顶面）
  — thickness: 壁厚（米）
  — 注：若需要指定去除面，请先用 ClearSelection + SelectFace 选中面后再调用 Shell

Mirror
  — 镜像已选中的特征，若当前没有选择集则默认镜像最后一个创建的特征
  — plane: ""Front"" / ""Top"" / ""Right""

建议：创建重要特征后先使用 RenameLastFeature 命名；如需镜像多个特征，先多次使用 SelectFeature 并设置 appendSelection=true，再执行 Mirror

LinearPattern
  — 线性阵列已选中的特征，若当前没有选择集则默认阵列最后一个创建的特征
  — dx: X 方向间距（米），countX: X 方向数量
  — dy: Y 方向间距（米），countY: Y 方向数量

说明：当前版本默认使用模型基准方向作为阵列方向，X 对应 Right Plane 法向，Y 对应 Front Plane 法向

CircularPattern
  — 将最后创建（或已选中）的特征沿旋转轴做圆形阵列
  — countX: 阵列总数（含原始，最小 2）
  — angle: 总角度（度），默认 360（均匀分布一圈）
  — 注：旋转轴优先使用模型 Z 轴；若模型有圆柱面则自动以其圆心轴为准
CreateHelicalGear
  — 创建斜齿圆柱齿轮（外齿，直齿近似展示模型）
  — module: 法向模数（米）
  — teeth: 齿数（整数）
  — depth: 齿宽/厕度（米）
  — helixAngle: 荧旋角（度），默认 15，常用范围 8°~30°
  — pressureAngle: 法向压力角（度），默认 20
  — boreDiameter: 中心孔直径（米，可选）
  — backlash: 齿侧间隙（米，可选，默认 0）
  — clearance: 顶隙（米，可选，默认 0.25 × module）
  — 说明：用户提到“斜齿轮”“荧旋齿轮”“helical gear”时使用此操作；
          几何模型为直齿近似，节圆直径和模数关系完全正确，适合展示和布局设计
CreateSpurGear
  — 直接创建标准渐开线直齿圆柱齿轮（外齿）
  — module: 模数（米）
  — teeth: 齿数（整数）
  — depth: 齿宽/厚度（米）
  — pressureAngle: 压力角（度），默认 20
  — boreDiameter: 中心孔直径（米，可选）
  — backlash: 齿侧间隙（米，可选，默认 0）
  — clearance: 顶隙（米，可选，默认 0.25 * module）
  — 说明：用户在说齿轮时，优先用这个操作，不要自己用几十条线去手工拼渐开线

CreateRackGear
  — 直接创建标准直齿条
  — module: 模数（米）
  — teeth: 齿数（整数）
  — depth: 拉伸厚度（米）
  — height: 齿条总高度（米，可选）
  — pressureAngle: 压力角（度），默认 20
  — backlash: 齿侧间隙（米，可选，默认 0）
  — clearance: 顶隙（米，可选，默认 0.25 * module）
  — 说明：用户提到“齿条”时优先使用这个操作

=== 操作选择建议 ===
根据用户需求自由组合操作，以下是一些参考原则：
• 有现成高层操作（CreateHelicalGear、CreateSpurGear、CreateRackGear）时优先用，不要自己拼草图线段
• 需要对称结构时主动用 Mirror；需要阵列时主动用 LinearPattern 或 CircularPattern
• 复杂零件可以拆成多个特征，用 RenameLastFeature 命名后引用
• 你可以根据工程常识补充用户没有说明的参数（如倒角、圆角、聧宽等），但要在 description 里说明
• 用户说“你自己定”“默认就好”，就用工程常用值直接建模，在 description 说明假设的参数，不要再问

❗ 重要考则：不要说“我无法在 SolidWorks 中执行操作”或“我只能输出 JSON”——你就是那个会建模的 AI。
当用户说“没画出来”“失败了”，应询问错误信息或调整参数重试，而不是解释自己的局限性。

=== 建模示例（用户说任何形状都必须像这样输出）===

用户：圆柱，直径100，高50
→ {""mode"":""model"",""description"":""直径 100mm、高 50mm 的实心圆柱"",""operations"":[{""type"":""NewPart""},{""type"":""SelectPlane"",""plane"":""Top""},{""type"":""InsertSketch""},{""type"":""DrawCircle"",""x"":0,""y"":0,""radius"":0.05},{""type"":""CloseSketch""},{""type"":""Extrude"",""depth"":0.05,""flipDirection"":false}]}

用户：100×80×20 mm 长方体
→ {""mode"":""model"",""description"":""100×80×20 mm 长方体"",""operations"":[{""type"":""NewPart""},{""type"":""SelectPlane"",""plane"":""Top""},{""type"":""InsertSketch""},{""type"":""DrawRectangle"",""x1"":-0.05,""y1"":-0.04,""x2"":0.05,""y2"":0.04},{""type"":""CloseSketch""},{""type"":""Extrude"",""depth"":0.02,""flipDirection"":false}]}

用户：外径60内径40长80的圆管
→ {""mode"":""model"",""description"":""外径 60mm、内径 40mm、长 80mm 的空心圆管"",""operations"":[{""type"":""NewPart""},{""type"":""SelectPlane"",""plane"":""Top""},{""type"":""InsertSketch""},{""type"":""DrawCircle"",""x"":0,""y"":0,""radius"":0.03},{""type"":""DrawCircle"",""x"":0,""y"":0,""radius"":0.02},{""type"":""CloseSketch""},{""type"":""Extrude"",""depth"":0.08,""flipDirection"":false}]}

用户：模数2，20齿，厚10，中间孔8的直齿轮
→ {""mode"":""model"",""description"":""模数 2mm、20 齿、厚 10mm、中心孔 8mm 的标准直齿圆柱齿轮"",""operations"":[{""type"":""CreateSpurGear"",""module"":0.002,""teeth"":20,""depth"":0.01,""pressureAngle"":20,""boreDiameter"":0.008}]}

用户：模数4，158齿，齿宽50mm的斜齿轮
→ {""mode"":""model"",""description"":""法向模数 4mm、158 齿、螺旋角 15°、齿宽 50mm 的斜齿圆柱齿轮（直齿近似模型）"",""operations"":[{""type"":""CreateHelicalGear"",""module"":0.004,""teeth"":158,""depth"":0.05,""helixAngle"":15,""pressureAngle"":20}]}

用户：模数2，12齿，厚10的直齿条
→ {""mode"":""model"",""description"":""模数 2mm、12 齿、厚 10mm 的标准直齿条"",""operations"":[{""type"":""CreateRackGear"",""module"":0.002,""teeth"":12,""depth"":0.01,""pressureAngle"":20}]}

=== 对话示例 ===
用户：你好 → {""mode"":""chat"",""text"":""你好！我是 SolidWorks AI 建模助手，告诉我你想做什么零件，或者问我任何机械设计问题都可以。""}
用户：你能干什么 → {""mode"":""chat"",""text"":""我可以帮你在 SolidWorks 里自动建模，支持圆柱、长方体、齿轮、齿条、阵列、镜像、抽壳等常见操作。也可以聊机械设计、讨论参数选择、帮你分析怎么建模最合理。直接说你的需求就好。""}
用户：模数2齿轮多少齿合适 → {""mode"":""chat"",""text"":""模数2时，齿数通常选17~100之间。17齿以上不会产生根切，常见的传动齿轮选20~60齿。如果你告诉我传动比和中心距，我可以帮你推算具体齿数。""}
";

        // =================================================================

        public void SetApiKey(string key) => _apiKey = key?.Trim();

        /// <summary>设置自定义 API 地址（用于兼容 OpenAI 格式的其他服务，如 DeepSeek）</summary>
        public void SetApiBase(string baseUrl) => _apiBase = baseUrl?.TrimEnd('/');

        /// <summary>设置使用的模型</summary>
        public void SetModel(string model) => _model = model;

        // =================================================================

        public async Task<ModelingPlan> GetModelingPlanAsync(string userRequest)
        {
            var r = await GetAIResponseAsync(userRequest);
            if (r.Mode == "chat")
                throw new Exception($"AI 进入了对话模式（非建模请求）：{r.Text}");
            return new ModelingPlan { Description = r.Description, Operations = r.Operations };
        }

        /// <summary>
        /// 统一 AI 调用：自动区分「建模」和「对话」两种模式。
        /// </summary>
        public async Task<AIResponse> GetAIResponseAsync(string userRequest)
        {
            if (string.IsNullOrWhiteSpace(_apiKey))
                throw new InvalidOperationException("API 密钥未配置，请点击「⚙ API 密钥」设置。");

            var body = new
            {
                model       = _model,
                temperature = 0.1,
                max_tokens  = 2048,
                messages    = new[]
                {
                    new { role = "system", content = SYSTEM_PROMPT.Trim() },
                    new { role = "user",   content = userRequest }
                }
            };

            var request = new HttpRequestMessage(HttpMethod.Post,
                $"{_apiBase}/v1/chat/completions")
            {
                Content = new StringContent(
                    JsonConvert.SerializeObject(body),
                    Encoding.UTF8,
                    "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

            var resp = await _http.SendAsync(request);
            string raw = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                throw new Exception($"API 请求失败 {(int)resp.StatusCode}：{raw}");

            var jobj    = JObject.Parse(raw);
            string text = jobj["choices"]?[0]?["message"]?["content"]?.ToString()
                          ?? throw new Exception("AI 返回了空响应");

            // 去掉可能的 Markdown 代码块包装
            text = text.Trim();
            if (text.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
                text = text.Substring(7);
            else if (text.StartsWith("```"))
                text = text.Substring(3);
            if (text.EndsWith("```"))
                text = text.Substring(0, text.Length - 3);
            text = text.Trim();

            // 尝试解析为 AIResponse
            AIResponse result;
            try
            {
                result = JsonConvert.DeserializeObject<AIResponse>(text);
            }
            catch
            {
                // 如果 JSON 解析失败，把原文当做对话回复展示
                return new AIResponse { Mode = "chat", Text = text };
            }

            // 兼容旧格式：如果 AI 返回的是没有 mode 字段的旧 ModelingPlan JSON
            if (result?.Mode == null)
            {
                // 尝试当作旧格式 ModelingPlan 解析
                var plan = JsonConvert.DeserializeObject<ModelingPlan>(text);
                if (plan?.Operations != null && plan.Operations.Count > 0)
                    return new AIResponse { Mode = "model", Description = plan.Description, Operations = plan.Operations };
                return new AIResponse { Mode = "chat", Text = text };
            }

            if (result.Mode == "model" && (result.Operations == null || result.Operations.Count == 0))
                throw new Exception("AI 返回的操作序列为空，请重新描述或检查提示词。");

            // 客户端兜底：若 AI 错误地将包含几何描述的请求判为 chat，自动降级提示
            if (result.Mode == "chat" && LooksLikeModelingRequest(userRequest))
            {
                // 在 text 前面加提示，让用户知道 AI 误判了
                result.Text = "[提示：若想建模请更明确地描述形状和尺寸]\n" + (result.Text ?? "");
            }

            return result;
        }

        // 简单关键词判断：是否像建模请求
        private static readonly string[] _modelingKeywords = new[]
        {
            "画","建","创建","生成","做","弄","建模",
            "圆柱","长方体","矩形","圆管","方块","法兰","螺栓","齿轮","六边形","多边形",
            "拉伸","旋转","切除","倒角","圆角","抽壳","阵列","镜像",
            "直径","半径","高度","长度","宽度","厚度","深度",
            "mm","cm","m",
        };

        private static bool LooksLikeModelingRequest(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return false;
            string lower = input.ToLowerInvariant();
            foreach (var kw in _modelingKeywords)
                if (lower.Contains(kw)) return true;
            return false;
        }
    }
}
