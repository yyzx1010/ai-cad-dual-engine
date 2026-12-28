# ai-cad-dual-engine

用来让 AI 直接连上本机的 **SolidWorks** 和 **AutoCAD** 实时画图（支持 MCP 和命令行两种调用方式）。

---

## 能力

**SolidWorks 三维 (`engines/solidworks/`)**
* 直接附着到已经打开的 SolidWorks 窗口（没开就前台拉起来，画完不会给关掉）。
* 通过写 C# 脚本动态编译执行，支持拉伸、旋转、扫掠/螺旋弹簧、放样、抽壳、加强筋、圆角倒角、国标异型孔（2D/3D 坐标沉头孔与螺纹孔）、常用国标材料赋材（45 钢、HT200、6061 等），以及无损修改已有 `.SLDPRT` 的驱动尺寸。
* **3D → 2D 工程图投影联动 (`sw_project_to_dwg`)**：可将 `.SLDPRT` / `.SLDASM` 按国标第一视角自动投影为 `.SLDDRW` 三视图/轴测图（支持 3D 联动剖视图），并导出 1:1 真实比例 `.DWG` 给 AutoCAD 接力精修。
* **复杂装配防错与基础钣金**：支持给关键配合面写持久化名字（`TagEntity` / `SelectComponentTaggedEntity`）、按特征名+质心多维选面、命名坐标系一步 6 自由度配合、装配干涉检查，以及基础钣金折弯与一键导出 1:1 展开图 DXF。
* 质检自动扫描全部特征及子草图的红叉报错、黄色警告与草图欠定义数量，并拼一张四视图 PNG 放到 `桌面\SW`。

**AutoCAD 二维 (`engines/autocad/`)**
* 同样挂载前台 AutoCAD 窗口，自带国标 8 图层、线宽、线型和微软雅黑工程字（避免中文变 `???`）。
* 封装了剖面填充、堆叠极限公差、形位公差框格、基准符号、表面粗糙度、A0–A4 图框标题栏、向上生长的 BOM 明细表和零件序号引线。
* **接收 SW 投影 DWG (`acad_import_sw_dwg`)**：一键打开 SolidWorks 导出的 1:1 `.DWG`，自动归整为国标 8 图层、套入图框标题栏居中排版，并注册视图障碍边界。
* **两阶段全局排版求解器 (`BeginSmartLayout` → `CommitSmartLayout`)**：先收集全部尺寸/引线/公差/序号气泡再统一求解——自动按国标“内小外大”排层、同轴分段尺寸链式合并对齐、四向负载均衡、序号气泡单调排齐到同一参考线（避免引线交叉），并对引线与公差框做全局能量优化防打叉、防压文字。
* 画完自动把图纸转成高清 PNG 存到 `桌面\CAD`，方便多模态 AI 自己审图。

---

## 运行前提

* **系统**：Windows 10 / 11（64 位）
* **软件**：本机装有 SolidWorks 和/或 AutoCAD（只装其中一个也能用，编译脚本会自动跳过没装的那个）
* **环境**：**不需要装 Visual Studio、Python 或 Node.js**，直接用 Windows 自带的 `.NET Framework 4.x csc.exe` 编译

---

## 方法

### 1. 拉取代码并编译
```powershell
git clone https://github.com/yyzx1010/ai-cad-dual-engine.git
cd ai-cad-dual-engine
powershell -ExecutionPolicy Bypass -File .\setup.ps1
```
`setup.ps1` 会自动去注册表和常见盘符找你电脑上的 SolidWorks / AutoCAD 安装目录，把官方 Interop DLL 复制到 `engines\bin\` 下完成编译（仓库本身不包含商业软件 DLL），并生成带本机路径的 `mcp_config.generated.json`。

如果软件装在比较偏的路径里没扫到，手动指一下就行：
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1 -SwRedist "E:\SW\SOLIDWORKS\api\redist" -AcadDir "E:\CAD\AutoCAD 2024"
```

### 2. 测试
确认环境通不通，不接 AI 也能直接敲命令行测试，生成的文件和截图默认落在 `桌面\SW` 和 `桌面\CAD`（想改路径可以设环境变量 `SW_AI_OUTPUT_DIR` / `ACAD_AI_OUTPUT_DIR`）：
```powershell
# SolidWorks 3D 建模 + 四视图质检
.\engines\bin\SwEngine.exe exec .\examples\sw_flange_bracket.cs --inspect

# 3D -> 2D 投影联动（SW 导出 1:1 DWG -> AutoCAD 归整国标图层与图框）
.\engines\bin\SwEngine.exe project-dwg "demo_法兰支座.SLDPRT"
.\engines\bin\AcadEngine.exe import-sw-dwg "demo_法兰支座_sw_proj.dwg" A3 "法兰支座"

# AutoCAD v4.0 全局排版求解器演示
.\engines\bin\AcadEngine.exe exec .\examples\acad_global_layout_demo.cs --inspect
```

---

## 接到不同的 AI 工具里

因为底层走的是标准 MCP (stdio) + CLI，换什么 AI 客户端基本都能配：

* **Antigravity**：直接跑一键参数，会自动写好 MCP 配置并同步两个 skill，然后在软件里点右上角 `...` → `MCP Servers` → `Refresh`：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\setup.ps1 -InstallAntigravity
  ```
* **Claude Code / Claude Desktop**：跑 `.\setup.ps1 -InstallClaudeCode`（或把 `mcp_config.generated.json` 贴到配置文件里），把仓库里的 `AGENTS.md` 复制一份改名 `CLAUDE.md`。
* **Cursor / Windsurf**：跑 `.\setup.ps1 -InstallCursor`，或者在 MCP 设置里粘贴 `mcp_config.generated.json`，把 `AGENTS.md` 当成规则文件。
* **Codex CLI**：在 `~/.codex/config.toml` 里照着 `mcp_config.generated.json` 填上 `SwEngine.exe --mcp` 和 `AcadEngine.exe --mcp`。
* **DeepSeek Harness 或其他自研 Agent**：支持 MCP 就按 stdio 拉起两个 exe；只支持命令行的直接在真实桌面终端里调 CLI，同时把 `AGENTS.md` 和 `.agents/skills/*/SKILL.md` 塞进提示词就行。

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

## 坑

1. **尽量走 MCP，别在沙箱终端里硬跑 exe**：有些 AI IDE 的内置终端跑在隔离的虚拟桌面上，在里面启动 SolidWorks / AutoCAD 前台根本看不见窗口；而 MCP 是由主程序直接拉起的，能正常显示在桌面上。
2. **SolidWorks 拉伸凸台和切除默认方向是反的**：同一个面上 `FeatureExtrusion3` 默认往外拉，`FeatureCut4` 默认往里切（`SwCore.ExtrudeCut` 已内置反切空气自动翻转兜底，但写脚本时最好心里有数）。
3. **版本适配**：目前只在 **SolidWorks 2022 + AutoCAD 2026（中文版）** 上实机跑过，其他年份版本或者英文版界面下，个别 API 枚举、材质名或孔向导参数可能需要小改。

---

## 开发留言

**这个项目目前依旧在持续更新中，当前方案其实还有很大的缺陷**——比如复杂 A 级自由曲面还是很难靠纯代码画顺，上百个零件的超大型装配体和极密集的减速器总装图自动排版依然容易翻车，3D 投影转 DWG 后的细化剖切与不同软件版本的 COM 兼容坑也还没彻底填完。

目前更适合拿来当辅助工具、做常规机械零件/课设图纸或者在此基础上继续二次改造，离“全自动稳定出图”还差得远。欢迎提 Issue、PR 或者一起交流怎么把这套东西改得更好用。
