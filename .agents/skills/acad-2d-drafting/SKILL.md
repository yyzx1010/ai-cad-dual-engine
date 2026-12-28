---
name: acad-2d-drafting
description: >-
  AutoCAD 二维实时制图、国标零件图/剖视图/装配图(含BOM明细表)、看图/看照片绘制二维CAD图纸以及存量 .DWG 读取修改标准作业指南。
  当用户要求画二维 CAD 图、操作 AutoCAD、出机械工程图或修改 .DWG/.DXF 文件时必须加载。
---

# AutoCAD 二维实时制图技能指南 (`AcadEngine` + `AcadCore`)

## 1. 固定默认输出目录与实时前台模式（铁律）

1. **固定默认输出目录**：
   * 除非用户明确指定其他路径，所有生成的 `.DWG` 图纸与高清审图截图（`*_cad.png`）**一律统一保存到 `%USERPROFILE%\Desktop\CAD`**（`AcadCore.DefaultOutputDir`，目录不存在会自动创建）。
2. **实时可视化前台制图**：
   * `AcadCore.ConnectOrStart` 优先使用 `Marshal.GetActiveObject` 挂载当前已打开的 AutoCAD 窗口；未打开时新建并强制 `Visible = true`、`UserControl = true`（严禁后台隐藏运行）。
   * 每绘制一组图元、剖面填充、图框或尺寸标注，`AcadCore` 自动执行 `Update` / `ZoomExtents` / `Regen` 实时刷新画面；若脚本使用自定义批量图元，每完成一组逻辑结构应主动调用 `AcadCore.LiveRefresh(doc, true, false)` 让用户肉眼实时观看作图过程。
   * 绘图与导出审图 PNG 完成后，**严禁调用 `doc.Close` 或 `app.Quit`**，必须将最终图纸保留在 AutoCAD 前台窗口中供用户直接查看。

---

## 2. 引擎调用方式（优先使用原生 MCP 工具）

**严禁通过 `run_command` 终端运行 `AcadEngine.exe`**（终端沙箱会导致窗口隔离在虚拟桌面不可见），必须直接调用已注册的 `autocad-2d-engine` MCP 工具：

* **`acad_status`**：连接并激活本机前台 **AutoCAD 2026** 窗口，返回版本与活动 `.dwg` 状态。
* **`acad_new`**：在前台窗口按规范新建图纸（参数：`profile` 可选 `"strict_gb"` | `"standard"` | `"fast_draft"`）。
* **`acad_open`**：在前台窗口打开存量 `.dwg` / `.dxf`（参数：`filePath`）。
* **`acad_exec_csharp`**：在前台 AutoCAD 窗口中动态编译并实时绘制二维图纸（参数：`csharpCode`）。
* **`acad_inspect`**：扫描当前图纸图元并导出正立高清审图 PNG 到 `%USERPROFILE%\Desktop\CAD`（参数：`previewPngPath`）。
* **`acad_save`**：保存当前图纸到 `%USERPROFILE%\Desktop\CAD`（参数：`savePath`）。
* **`acad_import_sw_dwg`**（v4.0 新增）：一键打开由 `sw_project_to_dwg` 导出的 1:1 投影 `.DWG`，自动归整为国标 8 图层线宽、套入 A3/A2 国标图框标题栏居中排版，并扫描全部视图进入防重叠障碍池。

---

## 3. 动态规范增减指南（适配 `config/spec_profiles.json`）

* **`strict_gb`（默认严苛国标档）**：启用 8 个国标图层线宽线型、A4/A3/A2 国标图框与标题栏、右上角“其余”粗糙度、堆叠尺寸公差（`AcadCore.FormatTolerance`）、形位公差框格与基准符号、表面粗糙度与“技术要求”（二维装配图含向上生长的 BOM 明细表与零件序号引线）。
* **按需增减**：当用户要求切换 `standard` / `fast_draft` 或口头增减规范（如“不要图框”、“去掉粗糙度”），直接在脚本中开关对应调用。

---

## 4. 排版防重叠黄金法则（Layout Planning）

在 **A3 横装图框（420×297，内框 X: 25..415，Y: 5..292，右下角标题栏 X: 235..415, Y: 5..53）** 中：
* 主视图中心建议落在 `(120~140, 185~195)`；左视图与主视图**严格同 Y 水平对齐**，X 间距预留 `55~75mm` 供中间尺寸标注；俯视图与主视图**严格同 X 垂直对齐**。
* 多层平行尺寸线间距保持 `8~10mm`（内小外大，严禁交叉压线）；技术要求放在左下角空白区（如 `X = 42..215, Y = 52`）。

---

## 5. `AcadCore` C# 脚本编写模板（默认保存到 `%USERPROFILE%\Desktop\CAD`）

动态脚本必须定义 `public class AcadScript { public static string Run(dynamic app) { ... } }`：

```csharp
using System;
using CadAi.AutoCadEngine;

public class AcadScript
{
    public static string Run(dynamic app)
    {
        var spec = AcadSpecOptions.FromProfile("strict_gb");
        dynamic doc = AcadCore.NewDrawing(app, spec);

        // 1. 绘制 A3 国标图框、标题栏与右上角其余粗糙度 6.3（自动 ZoomExtents 实时显示图框）
        AcadCore.DrawGbSheetAndTitleBlock(
            doc, "A3", "阶梯衬套", "MECH-2026-01", "45钢", "1:1",
            "机械设计课程设计", "AI制图", "6.3");

        // 2. 绘制主视图结构并实时刷新视口
        double cx = 120, cy = 185;
        AcadCore.AddCenterLine(doc, cx - 35, cy, cx + 35, cy, 5.0);
        dynamic upperSec = AcadCore.AddPolyline(doc, true, AcadCore.LayerVisible,
            cx - 20, cy + 15, cx + 20, cy + 15, cx + 20, cy + 30,
            cx - 5, cy + 30, cx - 5, cy + 45, cx - 20, cy + 45);
        AcadCore.AddSectionHatch(doc, upperSec, null, "ANSI31", 1.0, 0.0);
        AcadCore.LiveRefresh(doc, true, false); // 分组实时刷新

        // 3. 堆叠公差、粗糙度、形位公差与技术要求
        string boreTol = AcadCore.FormatTolerance("%%c30H7", "+0.021", " 0");
        AcadCore.AddLinearDim(doc, cx - 20, cy - 15, cx - 20, cy + 15, cx - 34, cy, 90.0, boreTol);
        AcadCore.AddSurfaceRoughness(doc, cx - 5, cy + 15, 270.0, "1.6", true);
        AcadCore.AddDatumSymbol(doc, cx - 20, cy - 15, 270.0, "A", 8.0);
        AcadCore.AddGeometricToleranceFrame(doc, cx + 20, cy + 25, cx + 32, cy + 36, "⊥", "0.02", "A");
        AcadCore.AddTechnicalRequirements(doc, 42, 52, 175, new string[] {
            "1. 未注尺寸公差按 GB/T 1804-m 执行；",
            "2. 未注倒角均为 C1.5，锐边去毛刺。"
        });

        // 默认统一保存到 %USERPROFILE%\Desktop\CAD (仅传文件名即可自动落入 Desktop\CAD)
        string outPath = AcadCore.ResolveOutputPath("阶梯衬套_零件图.dwg");
        AcadCore.SaveDrawing(doc, outPath);
        return "SAVED: " + outPath;
    }
}
```

### v4.0 两阶段延迟全局排版求解器（复杂密集图纸首选）
在尺寸密集、多引线或带装配序号气泡的图纸上，优先使用 **v4.0 两阶段全局求解 API**（先收集全部标注意图，再一次性全局求解后落笔）：
1. `AcadCore.BeginSmartLayout();` —— 清空队列，开始收集。
2. 排队提交所有标注（调用顺序任意，不再受先标总长后标分段影响）：
   * `AcadCore.QueueSmartLinearDim(x1, y1, x2, y2, "top"|"bottom"|"left"|"right"|"auto"|"auto_h"|"auto_v", baseOffset: 12.0, tierStep: 9.5, textOverride)` —— 自动执行 **GB 内小外大排层**、**同轴分段链式合并对齐**、**四向负载均衡**，并将整条尺寸线跨度注册入障碍池。
   * `AcadCore.QueueSmartBalloon(partX, partY, itemIndex, "top"|"bottom"|"left"|"right")` —— 自动按锚点排序并单调对齐到公共参考排线，从数学上保证序号引线零打叉且位于外层尺寸线之外。
   * `AcadCore.QueueSmartLeaderNote(tipX, tipY, "TR"|"TL"|"BR"|"BL", noteText)` 与 `AcadCore.QueueSmartGeometricTolerance(ax, ay, preferDir, symbol, tol, datum)` —— 使用坐标下降 + 模拟退火全局能量优化，同时消除框体碰撞、斜引线互相打叉与引线穿文字框。
3. `GlobalLayoutReport rep = AcadCore.CommitSmartLayout(doc);` —— 毫秒级全局求解并绘制到模型空间，返回残余重叠/交叉与链式合并统计。

### v3.1 即时智能防重叠 API（简单图纸可继续直接调用）
在绘制密集零件图、二维装配图或修改存量图纸追加标注时，**优先使用 v3.1 智能标注 API**（底层自动将粗糙度、基准符号、直径/半径标注、装配序号气泡、标题栏、BOM表、技术要求及已标注文字全部注册入障碍池，并在斜引线路径上做线段-包围盒求交避让）：
1. **注册视图障碍物边界**：画完主/左/俯视图轮廓后，调用 `AcadCore.RegisterViewBounds(minX, minY, maxX, maxY, "主视图");`（或修改存量 `.dwg` 时直接调用 `AcadCore.ScanExistingObstacles(doc);`）。
2. **智能分层线性标注**：`AcadCore.AddSmartLinearDim(doc, x1, y1, x2, y2, "top"|"bottom"|"left"|"right", baseOffset: 12.0, tierStep: 9.5, textOverride: null)` —— 同一侧连续标注 4~6 个尺寸时自动按 `9.5mm` 国标层间距逐层外弹，永不打架！
3. **智能象限引线注释**：`AcadCore.AddSmartLeaderNote(doc, tipX, tipY, "TR"|"TL"|"BR"|"BL", "4-%%c10 均布")` —— 自动计算引线横台宽度、避开已有注解，并检测斜引线本身不穿越已有尺寸文字框。
4. **智能形位公差框格**：`AcadCore.AddSmartGeometricTolerance(doc, attachX, attachY, "TR"|"top"|"right"..., "⊥", "%%c0.02", "A")`
5. **查看避让统计**：`AcadCore.Layout.GetSummary()` 返回已注册障碍物数、智能标注数及自动避让移位次数。

## 6. 存量 `.DWG` 修改与强制视觉闭环
* **修改存量图纸**：若要在当前已打开的图纸上修改，直接调用 `dynamic doc = AcadCore.EnsureActiveDocument(app);`（不要调 `NewDrawing`），增量增删改图元后调用 `AcadCore.LiveRefresh(doc, true, true)`。
* **高清 PNG 审图闭环**：绘图完成后必须用 `read_file` 审阅 `%USERPROFILE%\Desktop\CAD\<name>_cad.png`，确认无文字重叠压线、无标注交叉、剖面填充正确，且最终图纸保留在 AutoCAD 前台窗口中。
