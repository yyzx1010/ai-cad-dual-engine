# AI CAD Dual Engine (SolidWorks 3D + AutoCAD 2D) v3.1

一套**零外部运行库依赖、双引擎完全解耦、支持任意主流 AI 复现**的 Windows 本地工业级 CAD 实时建模与国标制图引擎（**MCP JSON-RPC 2.0 + CLI 双模**）。

* **SolidWorks 三维独立引擎 (`SwEngine` + `SwCore`)**：直接操控本机前台 SolidWorks 窗口实时完成 `.SLDPRT` 零件建模、`.SLDASM` 多零件装配体配合与干涉检查、存量模型无损改参（`sw_set_dimension`）、`.STEP/.STL` 导出与四视图质检单生成。
* **AutoCAD 二维独立引擎 (`AcadEngine` + `AcadCore`)**：直接操控本机前台 AutoCAD 窗口实时绘制 GB/T 8 图层机械零件图、剖视图、二维装配图（含向上生长 BOM 明细表与零件序号引线）、存量 `.DWG` 修改，内置 **v3.1 AABB 空间障碍池自动防重叠引擎** 与高清 PNG 视觉审图闭环。

---

## 核心特性 (v3.1)

### 1. SolidWorks 3D 引擎 (`engines/solidworks/`)
* **实时前台可视化**：优先挂载已打开的桌面窗口（自动过滤后台无主窗口僵尸进程且不误杀用户进程），未打开时自动以 `Visible=true`、`UserControl=true` 前台启动并置顶；每完成一个特征自动缩放重绘，建模完毕保留窗口供审阅。
* **B-Rep 拓扑几何选择器**：按法向与半径精确选取平面、圆柱面、直线边与圆弧边（无需脆弱坐标硬猜），并支持装配体无路径 B-Rep 面/基准面选择（`SelectComponentCylindricalFace` / `SelectComponentPlanarFace` / `SelectComponentDatumPlane`）。
* **100% 完全定义草图 & 零警告国标特征**：
  * 自动预选原点 `Mark=6` 全定义草图；
  * 国标异型孔向导（`AddGbTappedHoles` / `AddGbCounterboreHoles` 及三维世界坐标侧面/斜面打孔 `AddGbTappedHoles3D` / `AddGbCounterboreHoles3D`），自动补全螺距与标准底孔（零黄色警告）；
  * 螺旋线/弹簧一键建模、多截面放样、抽壳、加强筋、`ExtrudeCut` 反切空气自动兜底恢复；
  * 国标常用材料一键赋材（`SwCore.SetMaterial(doc, "45钢" / "HT200" / "Q235" / "304" / "6061" ...)`），自动解析本机材质库并输出真实重量与重心。
* **全特征 + 子草图质检闭环**：扫描全部特征及其子草图的红叉报错（`ErrorFeatureCount`）与黄叹号警告（`WarningFeatureCount`），输出带顶栏统计的四视图质检单（`*_sw_quad.png`）。

### 2. AutoCAD 2D 引擎 (`engines/autocad/`)
* **GB/T 机械制图标准开箱即用**：8 个国标图层/线宽/线型（粗实线、细实线、虚线、中心线、剖面线、尺寸标注、公差与符号、图框与文字）、TrueType 中文工程字体防 `???` 乱码、堆叠极限偏差（`FormatTolerance`）、形位公差框格、基准符号、GB/T 131 表面粗糙度、A0–A4 图框标题栏与向上生长 BOM 明细表。
* **v3.1 全注解 AABB 自动防重叠排版引擎**：
  * 自动将视图轮廓、粗糙度、基准符号、直径/半径标注、装配序号气泡、标题栏、BOM 表、技术要求全部纳入障碍池；
  * `AddSmartLinearDim` 自动按 `9.5mm` 国标层间距外弹防重叠；
  * `AddSmartLeaderNote` 结合 Liang-Barsky 线段-包围盒求交算法，自动避免斜引线穿过已有尺寸文字框。
* **高清审图闭环**：原生调用 `PublishToWeb PNG.pc3`（带白边裁剪与 `PNGOUT` 兜底）导出正立高清审图 PNG，供多模态 AI 视觉自检。

---

## 环境要求（为什么可在任意 Windows 电脑复现？）

| 项目 | 要求 |
| :--- | :--- |
| **操作系统** | Windows 10 / 11 (64-bit) |
| **编译环境** | **无需安装 Visual Studio / .NET SDK / Node.js / Python**，直接调用 Windows 自带的 `.NET Framework 4.x csc.exe` |
| **CAD 软件** | 已安装合法本地桌面版 **SolidWorks**（推荐 2018–2026）和/或 **AutoCAD**（推荐 2020–2026）；若只装了其中一款，`build_all.ps1` 会自动只编译对应引擎 |
| **AI 客户端** | 任意支持 **MCP (stdio)** 或 **命令行 CLI** 的 AI 编程代理（Antigravity、Claude Code、Cursor、Windsurf、Codex、DeepSeek Harness 等） |

---

## 1 分钟跨电脑快速部署

### 第 1 步：克隆仓库
```powershell
git clone https://github.com/yyzx1010/ai-cad-dual-engine.git
cd ai-cad-dual-engine
```

### 第 2 步：一键自动探测并编译本机双引擎
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1
```
`setup.ps1` 会自动完成以下工作：
1. 通过注册表与常见盘符自动定位本机 SolidWorks (`api\redist`) 与 AutoCAD 安装目录，复制对应版本的 Interop 程序集到 `engines\bin\`（不会将商业软件 DLL 提交到 Git）；
2. 调用 Windows 内置 `csc.exe` 零报错编译出 `SwEngine.exe`、`SwCore.dll`、`AcadEngine.exe`、`AcadCore.dll`；
3. 生成适配本机绝对路径的 `mcp_config.generated.json`。

> **若软件安装在非标准路径**，可手动指定参数：
> ```powershell
> powershell -ExecutionPolicy Bypass -File .\setup.ps1 -SwRedist "E:\MySW\SOLIDWORKS\api\redist" -AcadDir "E:\MyCAD\AutoCAD 2024"
> ```
> **若只安装了其中一款软件**：脚本会自动跳过未安装的软件，或加 `-OnlySw` / `-OnlyAcad`。

### 第 3 步：验证本机示例（可选，10 秒确认环境通畅）
```powershell
# 测试 SolidWorks 3D 实时建模并输出四视图质检单到 桌面\SW
.\engines\bin\SwEngine.exe exec .\examples\sw_flange_bracket.cs --inspect

# 测试 AutoCAD 2D 国标零件图并输出高清 PNG 到 桌面\CAD
.\engines\bin\AcadEngine.exe exec .\examples\acad_stepped_bushing.cs --inspect
```
默认输出目录自动解析为当前 Windows 用户的 **`桌面\SW`** 与 **`桌面\CAD`**，也可通过环境变量 `SW_AI_OUTPUT_DIR` / `ACAD_AI_OUTPUT_DIR` 自定义。

---

## 在不同 AI 工具中复现指南

### 方案 A：Google Antigravity（推荐，一键配置）
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1 -InstallAntigravity
```
该命令会自动将 MCP 服务写入 `%USERPROFILE%\.gemini\config\mcp_config.json`，并把两个专业建模技能同步至全局 `%USERPROFILE%\.gemini\config\skills\`。
完成后在 Antigravity 右上角点击 **`...` → `MCP Servers` → `Refresh`** 即可在任意工作区直接对话建模。

### 方案 B：Claude Code / Claude Desktop
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1 -InstallClaudeCode
```
或手动将 `mcp_config.generated.json` 中的 `mcpServers` 节点合并到 `~/.claude.json`（Claude Code）或 `%APPDATA%\Claude\claude_desktop_config.json`（Claude Desktop）。
同时将本仓库的 `AGENTS.md`（可复制为 `CLAUDE.md`）和 `.agents/skills/*/SKILL.md` 放入工作区，Claude 即可严格按国标 SOP 与视觉闭环自检执行。

### 方案 C：Cursor / Windsurf / Cline
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1 -InstallCursor
```
或在 Cursor 设置 → **MCP Servers** 中粘贴 `mcp_config.generated.json` 的内容，并将 `AGENTS.md` 作为项目规则（`.cursorrules`）。

### 方案 D：OpenAI Codex CLI
在 `~/.codex/config.toml` 中添加：
```toml
[mcp_servers.sw-3d-engine]
command = "C:\\path\\to\\ai-cad-dual-engine\\engines\\bin\\SwEngine.exe"
args = ["--mcp"]

[mcp_servers.autocad-2d-engine]
command = "C:\\path\\to\\ai-cad-dual-engine\\engines\\bin\\AcadEngine.exe"
args = ["--mcp"]
```

### 方案 E：DeepSeek Harness / 任意自研 Agent / 纯 CLI 模式
本引擎原生支持 **MCP stdio** 与 **CLI 命令行** 两种接入方式：
1. **如果 Agent 框架支持 MCP**（如 MCP Client / DeepSeek Tool Harness）：直接以 stdio 子进程方式拉起 `SwEngine.exe --mcp` 与 `AcadEngine.exe --mcp`，并把 `AGENTS.md` + `SKILL.md` 注入系统提示词；
2. **如果 Agent 仅支持 Shell/Terminal 工具**：直接调用 CLI 命令（注意必须在**真实桌面会话**中运行终端，不可在无界面沙箱/服务 Session 0 中运行）：
   ```powershell
   # SolidWorks 3D
   SwEngine.exe status
   SwEngine.exe exec script.cs --inspect
   SwEngine.exe set-dim "D1@草图1" 60
   SwEngine.exe export "part.STEP"

   # AutoCAD 2D
   AcadEngine.exe status
   AcadEngine.exe new strict_gb
   AcadEngine.exe exec script.cs --inspect
   AcadEngine.exe save "drawing.dwg"
   ```

---

## 目录结构

```text
ai-cad-dual-engine/
├── README.md                              # 本文档
├── setup.ps1                              # 一键编译 + MCP 配置生成 + 多 AI 客户端自动注册
├── AGENTS.md                              # 通用 AI Agent 行为规范（Claude/Codex/Cursor/DeepSeek 通用）
├── GEMINI.md                              # Antigravity / Gemini 工作区规范
├── config/
│   ├── spec_profiles.json                 # 三档国标规范配置（strict_gb / standard / fast_draft）
│   └── mcp_servers.sample.json            # MCP 服务端配置示例
├── .agents/skills/
│   ├── sw-3d-modeling/SKILL.md            # SolidWorks 3D 建模 SOP 与 v3.1 API 手册
│   └── acad-2d-drafting/SKILL.md          # AutoCAD 2D 制图 SOP 与 v3.1 智能排版手册
├── examples/
│   ├── sw_flange_bracket.cs               # SolidWorks 3D 零警告全定义法兰支座示例
│   └── acad_stepped_bushing.cs            # AutoCAD 2D 国标全剖阶梯衬套示例
└── engines/
    ├── build_all.ps1                      # 跨版本自动探测 SW/CAD Interop 并编译
    ├── solidworks/
    │   ├── SwCore.cs                      # SolidWorks 3D 核心封装库 (v3.1)
    │   └── SwEngine.cs                    # SolidWorks MCP + CLI 主程序
    └── autocad/
        ├── AcadCore.cs                    # AutoCAD 2D 核心封装库 + AABB 防重叠引擎 (v3.1)
        └── AcadEngine.cs                  # AutoCAD MCP + CLI 主程序
```

---

## 常见避坑与排查

1. **为什么通过某些 IDE 的终端运行 `SwEngine.exe` 时看不到窗口，而通过 MCP 调用能实时看见？**
   部分 AI IDE（如 Antigravity）的命令行终端运行在隔离的虚拟桌面（非 `WinSta0\Default`），在该沙箱内启动的桌面软件窗口用户肉眼不可见；而 **MCP 服务端由 IDE 主进程直接拉起**，处于真实前台桌面会话中，因此推荐**始终优先走 MCP 工具调用**。
2. **SolidWorks API 中凸台（Boss）与切除（Cut）默认方向相反**
   同一草图面上，`FeatureExtrusion3` 默认沿正法向拉伸，而 `FeatureCut4` 默认沿负法向切入实体。`SwCore.ExtrudeCut` 已内置反切空气自动翻转兜底机制。
3. **无商业软件版权文件**
   仓库严格遵守开源合规，**不包含**任何 SolidWorks / AutoCAD 官方 Interop DLL；所有 Interop 均在目标电脑上通过 `build_all.ps1` 从用户本地正版安装目录动态引用编译。

## License
MIT License
