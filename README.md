# ai-cad-dual-engine

自己折腾的一套小工具，用来让 AI 直接连上本机的 **SolidWorks** 和 **AutoCAD** 实时画图（支持 MCP 和命令行两种调用方式）。

起初就是嫌让 AI 写纯 Python 脚本或者盲画太费劲——看不到过程、画歪了也不知道、国标图纸文字经常叠在一起。所以干脆用 C# 分别包了两个独立的本地引擎，直接挂在 Windows 前台窗口上跑：一边画一边能亲眼看着软件动，画完自动截四视图或高清图纸给 AI 自己看一眼，有报错、黄叹号或者文字压线就让它自己改。

---

## 大概能做什么

**SolidWorks 三维 (`engines/solidworks/`)**
* 直接附着到已经打开的 SolidWorks 窗口（没开就前台拉起来，画完不会给你偷偷关掉）。
* 通过写 C# 脚本动态编译执行，支持拉伸、旋转、扫掠/螺旋弹簧、放样、抽壳、加强筋、圆角倒角、国标异型孔（沉头孔/螺纹孔）、简单装配体配合与干涉检查。
* 尽量按面的法向、半径去选几何体，少靠盲猜坐标；支持给零件赋常用国标材料（如 45 钢、HT200、6061 等），也支持直接改已有 `.SLDPRT` 的驱动尺寸而不重画。
* 质检时会把特征树（含子草图）的红叉报错、黄色警告、草图欠定义数量扫一遍，再拼一张四视图 PNG 放到 `桌面\SW`。

**AutoCAD 二维 (`engines/autocad/`)**
* 同样挂载前台 AutoCAD 窗口，自带常用的国标图层、线宽、线型和微软雅黑工程字（避免中文变 `???`）。
* 封装了剖面填充、堆叠极限公差、形位公差框格、基准符号、表面粗糙度、A0–A4 图框标题栏、向上生长的 BOM 明细表和零件序号引线。
* 写了一套简单的包围盒避让逻辑（AABB），标注密的时候会自动往外排一排，斜引线也会尽量绕开已有的尺寸文字。
* 画完自动把图纸转成高清 PNG 存到 `桌面\CAD`，方便多模态 AI 自己审图。

---

## 运行前提

* **系统**：Windows 10 / 11（64 位）
* **软件**：本机装有 SolidWorks 和/或 AutoCAD（只装了其中一个也能用，编译脚本会自动跳过没装的那个）
* **环境**：**不需要装 Visual Studio、Python 或 Node.js**，直接用 Windows 自带的 `.NET Framework 4.x csc.exe` 编译

---

## 怎么在自己电脑上跑起来

### 1. 拉取代码并编译
```powershell
git clone https://github.com/yyzx1010/ai-cad-dual-engine.git
cd ai-cad-dual-engine
powershell -ExecutionPolicy Bypass -File .\setup.ps1
```
`setup.ps1` 会自动去注册表和常见盘符里找你电脑上的 SolidWorks / AutoCAD 安装目录，把官方 Interop DLL 复制到 `engines\bin\` 下完成编译（仓库本身不包含商业软件 DLL），并生成一份带本机路径的 `mcp_config.generated.json`。

如果软件装在比较偏的路径里没扫到，手动指一下就行：
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1 -SwRedist "E:\SW\SOLIDWORKS\api\redist" -AcadDir "E:\CAD\AutoCAD 2024"
```

### 2. 先跑个自带小例子试试（可选）
确认环境通不通，不接 AI 也能直接敲命令行测试，生成的文件和截图默认落在 `桌面\SW` 和 `桌面\CAD`（想改路径可以设环境变量 `SW_AI_OUTPUT_DIR` / `ACAD_AI_OUTPUT_DIR`）：
```powershell
.\engines\bin\SwEngine.exe exec .\examples\sw_flange_bracket.cs --inspect
.\engines\bin\AcadEngine.exe exec .\examples\acad_stepped_bushing.cs --inspect
```

---

## 接到不同的 AI 工具里

因为底层走的是标准 MCP (stdio) + CLI，所以换什么 AI 客户端基本都能配：

* **Antigravity**：直接跑一键参数，会自动写好 MCP 配置并同步两个 skill，然后在软件里点右上角 `...` → `MCP Servers` → `Refresh`：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\setup.ps1 -InstallAntigravity
  ```
* **Claude Code / Claude Desktop**：跑 `.\setup.ps1 -InstallClaudeCode`（或把 `mcp_config.generated.json` 贴到配置文件里），把仓库里的 `AGENTS.md` 复制一份改名 `CLAUDE.md` 给它看规范。
* **Cursor / Windsurf**：跑 `.\setup.ps1 -InstallCursor`，或者在 MCP 设置里粘贴 `mcp_config.generated.json`，把 `AGENTS.md` 当成规则文件。
* **Codex CLI**：在 `~/.codex/config.toml` 里照着 `mcp_config.generated.json` 填上 `SwEngine.exe --mcp` 和 `AcadEngine.exe --mcp`。
* **DeepSeek Harness 或其他自研 Agent**：如果支持 MCP 就直接按 stdio 拉起两个 exe；如果只支持跑命令，直接在真实桌面终端里调 `SwEngine.exe` / `AcadEngine.exe` 的 CLI 命令，同时把 `AGENTS.md` 和 `.agents/skills/*/SKILL.md` 塞进提示词就行。

---

## 目录一览

```text
├── setup.ps1                  # 一键探测编译 + 生成 MCP 配置
├── AGENTS.md / GEMINI.md      # 给 AI 看的操作规范（输出路径、命名习惯、强制看图自检）
├── config/                    # 国标三档配置 (strict_gb / standard / fast_draft) 与 MCP 示例
├── .agents/skills/            # SolidWorks 和 AutoCAD 各自的建模/制图 SOP 与避坑提示
├── examples/                  # 两个可直接跑通的 C# 测试样例
└── engines/
    ├── build_all.ps1          # 自动找 Interop 并编译双引擎
    ├── solidworks/            # SwCore.cs + SwEngine.cs
    └── autocad/               # AcadCore.cs + AcadEngine.cs
```

---

## 踩过的几个坑（顺手记一下）

1. **尽量走 MCP，别在沙箱终端里硬跑 exe**：有些 AI IDE 的内置终端跑在隔离的虚拟桌面上，在里面启动 SolidWorks / AutoCAD 你前台根本看不见窗口；而 MCP 是由主程序直接拉起的，能正常显示在桌面上。
2. **SolidWorks 拉伸凸台和切除默认方向是反的**：同一个面上 `FeatureExtrusion3` 默认往外拉，`FeatureCut4` 默认往里切，写脚本容易顺手写反切到空气里（`SwCore.ExtrudeCut` 里加了自动反切兜底，但最好心里有数）。
3. **版本适配**：目前只在 **SolidWorks 2022 + AutoCAD 2026（中文版）** 上实机跑过，其他年份版本或者英文版界面下，个别 API 枚举、材质名或孔向导参数可能需要小改。

---

## 最后说一句

**这个项目目前依旧在持续更新中，当前方案其实还有很大的缺陷**——比如复杂曲面/多零件深层装配还很容易翻车，AutoCAD 图纸元素一多的时候自动避让也还是会出现挤在一起或不好看的情况，遇到奇怪的 COM 弹窗、不同软件版本兼容问题也还没彻底填完坑。

目前更适合拿来当辅助工具、做常规机械零件/课设图纸或者在此基础上继续二次改造，离“全自动稳定出图”还差得远。欢迎提 Issue、PR 或者一起交流怎么把这套东西改得更好用。
