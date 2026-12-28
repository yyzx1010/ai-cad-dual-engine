# AI 双独立引擎建模工作区规范 (SolidWorks 3D + AutoCAD 2D)

本工作区配备两套**完全独立、实时操控本地桌面前台窗口**的 C# 建模与制图引擎（同时支持 CLI 直接调用与 MCP JSON-RPC 协议）：

1. **SolidWorks 三维独立引擎 (`sw-3d-engine` MCP 工具：`sw_status` / `sw_open` / `sw_inspect` / `sw_set_dimension` / `sw_export` / `sw_project_to_dwg` / `sw_exec_csharp`)**
   * **调用铁律**：**必须优先直接调用 MCP 工具（`sw_*`）**，避免在隔离沙箱终端中启动 `SwEngine.exe`（沙箱虚拟桌面会导致前台看不见窗口）。
   * 任务范畴：三维零件（`.SLDPRT`）、多零件装配体与配合（`.SLDASM`）、存量三维模型特征读取与无损尺寸修改、导出 `.STEP`/`.STL`。
   * 执行前**必须先阅读技能文档**：`.agents/skills/sw-3d-modeling/SKILL.md`。
2. **AutoCAD 二维独立引擎 (`autocad-2d-engine` MCP 工具：`acad_status` / `acad_new` / `acad_open` / `acad_inspect` / `acad_save` / `acad_import_sw_dwg` / `acad_exec_csharp`)**
   * **调用铁律**：**必须优先直接调用 MCP 工具（`acad_*`）**，避免在隔离沙箱终端中启动 `AcadEngine.exe`。
   * 任务范畴：实时控制本机 AutoCAD 前台窗口绘制二维平面图、机械零件图、剖视图、二维装配图与 BOM 明细表、存量 `.DWG` 读取与修改。
   * 执行前**必须先阅读技能文档**：`.agents/skills/acad-2d-drafting/SKILL.md`。

## 默认输出目录（跨电脑自动解析）
* **SolidWorks 默认输出目录**：当前用户 **`桌面\SW`**（`%USERPROFILE%\Desktop\SW`，可通过 `SW_AI_OUTPUT_DIR` 覆盖，目录不存在自动创建）。
* **AutoCAD 默认输出目录**：当前用户 **`桌面\CAD`**（`%USERPROFILE%\Desktop\CAD`，可通过 `ACAD_AI_OUTPUT_DIR` 覆盖，目录不存在自动创建）。
* **例外规则**：除非用户在对话中明确指定其他保存路径，否则一律输出到这两个默认目录。

## 实时可视化建模模式（挂载前台窗口）
* **优先挂载前台窗口**：启动时优先附着到当前已打开的可见 SolidWorks / AutoCAD 窗口（自动过滤无主窗口的后台进程且不误杀用户进程）；未打开时以 `Visible = true`、`UserControl = true` 前台启动并置顶。
* **实时画面刷新**：全过程保持实时渲染刷新（`LiveRefresh`），方便用户肉眼观看每一步特征/图元生成过程。
* **完成后保留前台窗口**：建模与质检完成后，**严禁关闭当前文档或退出 SW / AutoCAD 进程**，保留最终模型或图纸在前台窗口供用户审阅。

## 动态规范配置原则 (`config/spec_profiles.json`)
* 默认遵循 `strict_gb`（严苛国标/课程设计档），支持按需切换 `standard` / `fast_draft` 或单独增减模块。
* **SW 特征树纯净命名规范**：左侧特征树名称只写清晰的结构语义名称（如 `安装底板`、`底板外圆角`、`壳体抽壳`、`底座沉头孔`、`顶面螺纹孔`），**禁止在特征名称中标注尺寸数值或规格参数**（不要写 `R8`、`4mm`、`M6` 等）。

## 强制视觉闭环自检 (Verification-First)
* **任何建模或制图动作完成后，严禁盲目宣告完成！**
* SW 三维必须调用 `sw_inspect` 并用读图工具审查四视图质检单（确认 **0 红叉报错 + 0 黄色警告**，含全部子特征草图，严苛档下 `UnderDefinedSketches == 0`）。
* AutoCAD 二维必须调用 `acad_inspect` 导出高清 PNG 并审图（确认无文字压线、无标注交叉重叠、剖面填充正确、视图居中美观）。
