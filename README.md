# ai-cad-dual-engine

自己折腾的一套小工具，用来让 AI 直接连上本机的 **SolidWorks** 和 **AutoCAD** 实时画图（支持 MCP 和命令行两种调用方式）。

起初就是嫌让 AI 写纯 Python 脚本或者盲画太费劲——看不到过程、画歪了也不知道、国标图纸文字经常叠在一起，或者 3D 和 2D 各画各的尺寸对不上。所以用 C# 分别包了两个独立的本地引擎，直接挂在 Windows 前台窗口上跑：一边画一边能看着软件动，画完自动截四视图或高清图纸给 AI 自己看一眼，有报错、黄叹号或压线就让它自己改。

---

## 目前能做什么 (v4.0)

**SolidWorks 三维 (`engines/solidworks/`)**
* 挂载前台 SolidWorks 窗口实时建模（过滤后台无界面僵尸进程，画完保留窗口供查看）。
* 支持动态 C# 脚本建模：拉伸、旋转、扫掠/螺旋弹簧、放样、抽壳、加强筋、圆角倒角、国标异型孔（2D/3D 坐标沉头孔与螺纹孔）、常用国标材料赋材（45 钢、HT200、6061 等）、无损修改存量 `.SLDPRT` 尺寸。
* **3D → 2D 工程图投影联动 (`sw_project_to_dwg`)**：直接把 `.SLDPRT` / `.SLDASM` 按国标第一视角自动投影为 `.SLDDRW` 三视图/轴测图（支持 3D 联动剖视图 `CreateSectionViewOnDrawing`），并导出 1:1 真实比例 `.DWG`，交给 AutoCAD 接力精修，避免 3D 和 2D 尺寸对不上。
* **复杂装配防错与基础钣金**：支持给关键配合面写持久化名字（`TagEntity` / `SelectComponentTaggedEntity`）、按特征名+质心多维选面、命名坐标系一步锁定 6 自由度配合（`AddCoordinateSystemMate`）、装配干涉检查，以及基础钣金折弯与一键导出 1:1 展开图 DXF。
* 质检自动扫描全部特征及子草图的红叉报错、黄色警告与草图欠定义数量，并输出四视图 PNG 到 `桌面\SW`。

**AutoCAD 二维 (`engines/autocad/`)**
* 挂载前台 AutoCAD 窗口，自带国标 8 图层/线宽/线型和微软雅黑工程字（不乱码）。
* 封装了剖面填充、堆叠极限公差、形位公差框格、基准符号、表面粗糙度、A0–A4 图框标题栏、向上生长的 BOM 明细表与零件序号引线。
* **接收 SW 投影 DWG 精修 (`acad_import_sw_dwg`)**：一键打开 SolidWorks 导出的 1:1 `.DWG`，把投影线条归整到国标 8 图层、自动居中套入 A3/A2 图框标题栏，并把视图边界注册进避让引擎。
* **两阶段延迟全局排版求解器 (`BeginSmartLayout` → `CommitSmartLayout`)**：先收集全部尺寸/引线/公差/序号气泡，再整体求解——自动按国标“内小外大”排层、同轴分段尺寸自动链式合并对齐、四向负载均衡、序号气泡按锚点单调排齐到同一条参考线（数学上杜绝交叉），并对引线与公差框做坐标下降 + 模拟退火能量优化，尽量消除引线打叉与重叠。
* 画完自动把图纸转成高清 PNG 存到 `桌面\CAD`，方便多模态 AI 自己审图。

---

## 运行前提

* **系统**：Windows 10 / 11（64 位）
* **软件**：本机装有 SolidWorks 和/或 AutoCAD（只装其中一个也能独立编译使用）
* **环境**：**不需要装 Visual Studio、Python 或 Node.js**，直接调用 Windows 自带的 `.NET Framework 4.x csc.exe`

---

## 怎么在自己电脑上跑起来

### 1. 拉取代码并编译
```powershell
git clone https://github.com/yyzx1010/ai-cad-dual-engine.git
cd ai-cad-dual-engine
powershell -ExecutionPolicy Bypass -File .\setup.ps1
```
`setup.ps1` 会自动去注册表和常见盘符找你电脑上的 SolidWorks / AutoCAD 安装目录，把官方 Interop DLL 复制到 `engines\bin\` 下完成编译（仓库本身不包含商业软件 DLL），并生成带本机路径的 `mcp_config.generated.json`。

如果软件装在非标准路径没扫到，手动指一下即可：
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1 -SwRedist "E:\SW\SOLIDWORKS\api\redist" -AcadDir "E:\CAD\AutoCAD 2024"
```

### 2. 跑自带小例子测试（可选）
默认输出目录是当前用户的 `桌面\SW` 和 `桌面\CAD`（可通过 `SW_AI_OUTPUT_DIR` / `ACAD_AI_OUTPUT_DIR` 修改）：
```powershell
# SolidWorks 3D 零件建模 + 四视图质检
.\engines\bin\SwEngine.exe exec .\examples\sw_flange_bracket.cs --inspect

# SolidWorks 3D 投影出 1:1 DWG -> AutoCAD 套国标图框
.\engines\bin\SwEngine.exe project-dwg "demo_法兰支座.SLDPRT"
.\engines\bin\AcadEngine.exe import-sw-dwg "demo_法兰支座_sw_proj.dwg" A3 "法兰支座"

# AutoCAD 两阶段全局排版求解器演示（链式合并 + 内小外大 + 序号对齐）
.\engines\bin\AcadEngine.exe exec .\examples\acad_global_layout_demo.cs --inspect
```

---

## 接到不同的 AI 工具里

底层是标准 MCP (stdio) + CLI，换什么 AI 客户端都能配：

* **Antigravity**：直接跑一键参数，自动写 MCP 配置并同步两个 skill，然后在软件里点右上角 `...` → `MCP Servers` → `Refresh`：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\setup.ps1 -InstallAntigravity
  ```
* **Claude Code / Claude Desktop**：跑 `.\setup.ps1 -InstallClaudeCode`（或把 `mcp_config.generated.json` 贴到配置文件），把仓库里的 `AGENTS.md` 复制改名 `CLAUDE.md`。
* **Cursor / Windsurf**：跑 `.\setup.ps1 -InstallCursor`，或在 MCP 设置里粘贴 `mcp_config.generated.json`，把 `AGENTS.md` 当作规则文件。
* **Codex CLI**：在 `~/.codex/config.toml` 里照着 `mcp_config.generated.json` 填上 `SwEngine.exe --mcp` 和 `AcadEngine.exe --mcp`。
* **DeepSeek Harness 或其他自研 Agent**：支持 MCP 就直接 stdio 拉起两个 exe；只支持命令行的就在真实桌面终端里调 CLI，并把 `AGENTS.md` + `.agents/skills/*/SKILL.md` 放进提示词。

---

## 目录一览

```text
├── setup.ps1                  # 一键探测编译 + 生成 MCP 配置
├── AGENTS.md / GEMINI.md      # 给 AI 看的操作规范（输出路径、命名习惯、强制看图自检）
├── config/                    # 国标三档配置 (strict_gb / standard / fast_draft) 与 MCP 示例
├── .agents/skills/            # SolidWorks 和 AutoCAD 各自的建模/制图 SOP 与 API 速查
├── examples/                  # 可直接跑通的 C# 测试样例（含 v4.0 全局排版与 3D 联动演示）
└── engines/
    ├── build_all.ps1          # 自动找 Interop 并编译双引擎
    ├── solidworks/            # SwCore.cs + SwEngine.cs (v4.0)
    └── autocad/               # AcadCore.cs + AcadEngine.cs (v4.0)
```

---

## 踩过的几个坑

1. **尽量走 MCP，别在沙箱终端里硬跑 exe**：部分 AI IDE 的内置终端跑在隔离虚拟桌面上，里面启动 SW/CAD 前台看不见窗口；走 MCP 由主进程拉起就能正常显示。
2. **SolidWorks 拉伸凸台和切除默认方向是反的**：同一个草图面上 `FeatureExtrusion3` 默认往外拉，`FeatureCut4` 默认往里切（`SwCore.ExtrudeCut` 已内置反切空气自动翻转兜底）。
3. **版本适配**：目前主要在 **SolidWorks 2022 中文版 + AutoCAD 2026 中文版** 上验证，其他年份或英文界面下，个别枚举、材质名或孔向导规格可能还需要按需微调。

---

## 最后说一句

**这个项目目前依旧在持续更新中，当前方案其实还有很大的缺陷**——比如复杂 A 级自由曲面还是很难靠纯代码画顺，上百个零件的超大装配体和极高密度的减速器总装图自动排版依然可能翻车，3D 投影转 DWG 后的局部剖切和细化标注也还在摸索更稳的办法，不同版本软件的 COM 兼容坑也还没彻底填完。

目前更适合拿来当日常机械零件/课设辅助工具，或者拿源码继续魔改，离“全自动无脑出图”还差得远。欢迎提 Issue、PR 或者一起交流折腾。
