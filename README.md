# SWAIPlugin — SolidWorks AI 建模助手

用自然语言描述零件，AI 自动在 SolidWorks 中生成三维模型。

---

## 工作原理

```
你：「画一个外径50mm内径35mm长100mm的圆管」
  ↓
ChatTaskPane 将请求发送给 AgentOrchestrator
  ↓
AgentOrchestrator 通过 ReAct 循环调用 DeepSeek LLM
  ↓
LLM 返回 tool_calls → ToolRegistry 路由到对应 ISwTool
  ↓
ISwTool → SwOperationExecutor → SolidWorks COM API
  ↓
零件在 SolidWorks 中自动生成
```

### 架构概览

```
┌─────────────┐    ┌──────────────────┐    ┌─────────────┐
│ ChatTaskPane │───▶│ AgentOrchestrator │───▶│ DeepSeek API│
│   (WinForms) │    │   (ReAct Loop)    │    │ (LLM)       │
└─────────────┘    └────────┬─────────┘    └─────────────┘
                            │ tool_calls
                   ┌────────▼─────────┐
                   │   ToolRegistry   │
                   │  ┌─────────────┐ │
                   │  │ SketchTools │ │
                   │  │FeatureTools │ │
                   │  │ GearTools   │ │
                   │  │DocumentTools│ │
                   │  │ControlTools │ │
                   │  │RecoveryTools│ │
                   │  │StandardPart │ │
                   │  └─────────────┘ │
                   └────────┬─────────┘
                   ┌────────▼─────────┐
                   │SwOperationExecutor│──▶ SolidWorks COM
                   └──────────────────┘
```

---

## 功能特性

- **自然语言建模**：中文描述 → 自动生成 3D 零件
- **Agent 智能体**：ReAct 循环，最多 50 步自主规划与执行
- **齿轮建模**（实验性）：支持直齿轮（Toolbox / VBA 宏 / 手动绘制三级策略）、斜齿轮、齿条
- **草图**：圆、直线、矩形、圆弧、椭圆、正多边形、中心线、样条曲线
- **特征**：拉伸（双向）、旋转、拉伸切除（4 方向重试）、圆角、倒角、抽壳、镜像、线性阵列、圆周阵列
- **标准件**：螺栓、螺母、垫圈、法兰、轴承
- **错误恢复**：草图修复、撤销、重建、关闭文档
- **对话记忆**：上下文管理，智能消息裁剪

---

## 环境要求

| 项目 | 要求 |
|------|------|
| SolidWorks | 2018 或更新版本（需已安装） |
| .NET Framework | 4.8（Windows 自带） |
| .NET SDK | 6.0 或更新（用于编译） |
| API 密钥 | DeepSeek 或其他 OpenAI 兼容 API |
| 操作系统 | Windows 10/11 x64 |

---

## 安装步骤

### 1. 设置 SolidWorks 安装路径

打开 `SWAIPlugin/SWAIPlugin.csproj`，将 `<SWDir>` 改为你的实际安装路径：

```xml
<SWDir>C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS</SWDir>
```

> 确认目录下存在 `api\redist\SolidWorks.Interop.sldworks.dll`

### 2. 编译插件

```powershell
dotnet build SWAIPlugin\SWAIPlugin.csproj -c Release
```

编译产物：`SWAIPlugin\bin\Release\net48\SWAIPlugin.dll`

### 3. 注册插件（需管理员权限）

右键 `register.bat` → **以管理员身份运行**

### 4. 在 SolidWorks 中启用

1. 启动 SolidWorks
2. **工具 → 插件** → 勾选「**AI 建模助手**」
3. 任务面板出现「AI 建模助手」选项卡

---

## 配置 API

插件右下角点击 **「⚙ API 密钥」** 按钮，粘贴你的 API Key。

密钥加密保存到：`%APPDATA%\SWAIPlugin\config.json`

> 默认使用 DeepSeek API（`https://api.deepseek.com`，模型 `deepseek-v4-pro`）。  
> 如需更换为其他 OpenAI 兼容 API，修改 `AgentOrchestrator.cs` 中的 `AgentConfig`。

---

## 使用示例

在任务面板输入框中用中文描述零件，按 **Ctrl+Enter** 发送。

| 输入 | 结果 |
|------|------|
| 一个直径80mm、高60mm的圆柱 | 实心圆柱体 |
| 100mm×60mm×30mm 的长方体 | 直角长方体 |
| 外径50mm内径35mm长100mm的圆管 | 空心圆管（拉伸+切除） |
| 边长40mm的正六边形棱柱，高20mm | 六棱柱 |
| 直径30mm的球体 | 旋转体球 |
| L型支架，底板100×50×10mm，竖板50×80×10mm | 两步拉伸组合体 |

---

## 目录结构

```
SWAIPlugin/
├── SWAIPlugin.csproj          # 项目文件（配置 SW 路径）
├── SwAddin.cs                 # COM 插件入口（ISwAddin）
├── ChatTaskPane.cs            # 聊天 UI（WinForms 任务面板）
├── AIService.cs               # LLM API 通信
├── SwOperationExecutor.cs     # SolidWorks COM API 执行器
├── ToolFactory.cs             # 工具工厂
├── Models.cs                  # 数据模型
├── Agent/
│   ├── AgentOrchestrator.cs   # ReAct 循环编排器
│   ├── AgentMemory.cs         # 对话记忆 + 状态管理
│   ├── AgentSystemPrompt.cs   # 动态系统提示词
│   ├── ISwTool.cs             # 工具接口
│   ├── ToolRegistry.cs        # 工具注册表
│   └── ToolResult.cs          # 工具执行结果
├── Tools/
│   ├── SketchTools.cs         # 草图工具（圆、线、矩形…）
│   ├── FeatureTools.cs        # 特征工具（拉伸、旋转、切除…）
│   ├── GearTools.cs           # 齿轮工具（直齿/斜齿/齿条）
│   ├── DocumentTools.cs       # 文档工具（新建、保存、查询）
│   ├── ControlTools.cs        # 控制工具（结束、询问用户）
│   ├── StandardPartTools.cs   # 标准件工具
│   ├── RecoveryTools.cs       # 错误恢复工具
│   └── ToolHelpers.cs         # 工具辅助方法
└── Properties/
    └── AssemblyInfo.cs
register.bat                   # 注册插件（管理员运行）
unregister.bat                 # 卸载插件
rebuild_and_register.bat       # 编译 + 注册一键脚本
```

---

## 卸载

以管理员身份运行 `unregister.bat`，然后在 SolidWorks 插件列表中取消勾选。

---

## 常见问题

**Q：编译时找不到 SolidWorks.Interop.*.dll？**  
A：检查 `.csproj` 里的 `<SWDir>` 路径，确认 DLL 在 `api\redist\` 子目录中存在。

**Q：插件加载后任务面板没出现？**  
A：重启 SolidWorks，并确认在「工具 → 插件」中已勾选。

**Q：AI 建模失败？**  
A：
- 确认 API 密钥正确，网络可访问 API 端点
- 尝试更简单的描述（如「圆柱」「长方体」）
- 查看任务面板中的错误提示和执行日志

**Q：如何更换 LLM 提供商？**  
A：修改 `AgentOrchestrator.cs` 中 `AgentConfig` 的 `ApiBase` 和 `Model`，支持任何 OpenAI 兼容 API。

---

## 许可证

MIT License — 自由使用、修改、分发。
