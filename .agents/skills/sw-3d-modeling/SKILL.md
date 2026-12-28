---
name: sw-3d-modeling
description: >-
  SolidWorks 三维实时建模、装配体配合、照片/工程图逆向三维重建与存量 .SLDPRT/.SLDASM 无损修改标准作业指南。
  当用户要求进行 SolidWorks 三维零件建模、装配体建模、看图/看照片建三维或修改现有 SW 模型时必须加载。
---

# SolidWorks 三维实时建模技能指南 (`SwEngine` + `SwCore`)

## 1. 固定默认输出目录与实时前台模式（铁律）

1. **固定默认输出目录**：
   * 除非用户明确指定其他路径，所有生成的 `.SLDPRT` / `.SLDASM` 模型与四视图质检截图（`*_sw_quad.png`）**一律统一保存到 `%USERPROFILE%\Desktop\SW`**（`SwCore.DefaultOutputDir`，目录不存在会自动创建）。
2. **实时可视化前台建模**：
   * `SwCore.ConnectOrStart` 优先使用 `Marshal.GetActiveObject` 挂载当前已打开的 SolidWorks 窗口；未打开时新建并强制 `Visible = true`、`UserControl = true`（严禁后台隐藏运行）。
   * 全程保持 `EnableGraphicsUpdate = true`；在编写自定义草图/特征脚本时，**禁止关闭视图更新**，每步特征由 `SwCore` 自动调用 `LiveRefresh`（`ViewZoomtofit2` + `GraphicsRedraw2`）实时呈现建模过程。
   * 建模与截图完成后，**严禁调用 `CloseDoc` 或 `ExitApp`**，必须将最终三维模型留在前台窗口的等轴测视图中供用户直接查看。

---

## 2. 引擎调用方式（优先使用原生 MCP 工具）

**严禁通过 `run_command` 终端运行 `SwEngine.exe`**（终端沙箱会导致窗口隔离在虚拟桌面不可见），必须直接调用已注册的 `sw-3d-engine` MCP 工具：

* **`sw_status`**：连接并激活前台 SolidWorks 窗口，返回版本、PID 与当前活动文档。
* **`sw_open`**：在前台窗口打开 `.SLDPRT` / `.SLDASM`（参数：`filePath`）。
* **`sw_exec_csharp`**：在前台 SolidWorks 窗口中动态编译并实时执行 C# 建模脚本（参数：`csharpCode`）。
* **`sw_inspect`**：质检当前活动三维模型并在 `%USERPROFILE%\Desktop\SW` 生成带标题四视图 PNG（参数：`previewDir` 可省略默认 `Desktop\SW`，`baseName` 为输出图片前缀）。
* **`sw_set_dimension`**：无损修改存量模型驱动尺寸（参数：`paramName` 如 `"D1@草图1"`，`value`，`isAngular`）。
* **`sw_export`**：导出 `.STEP` / `.STL` / `.IGES`（参数：`targetPath`）。
* **`sw_project_to_dwg`**（v4.0 新增）：将 `.SLDPRT` / `.SLDASM` 按国标第一视角自动投影为 `.SLDDRW` 三视图/轴测图，并导出 1:1 真实比例 `.DWG` 到默认 CAD 目录，供 `acad_import_sw_dwg` 接力精修。

---

## 3. 四大输入场景建模 SOP

### A. 看二维工程图建三维（2D Drawing $\rightarrow$ 3D）
1. **尺寸链闭合核算**：提取主/俯/左/剖视图的总长、总宽、总高，核对各分段尺寸之和是否与总尺寸一致。
2. **特征规划（先加后减、先主后次）**：
   * 对称件优先以对称面为基准面并采用 `midPlane: true` 两侧对称拉伸，使原点位于对称中心。
   * 建模顺序：① 主基体（拉伸/旋转） $\rightarrow$ ② 辅凸台/筋板 $\rightarrow$ ③ 主孔槽切除 $\rightarrow$ ④ 阵列/镜像 $\rightarrow$ ⑤ 倒角与圆角（放到最后，避免破坏早期拓扑边）。

### B. 看实物照片识别建模（Photo $\rightarrow$ 3D 逆向定标）
1. **消除透视畸变**：提取实物的正交性、回转轴对称性与机械常见结构（法兰、沉头孔、卡槽、加强筋），不要把相机近大远小误判为拔模斜度。
2. **比例锚定与国标优先数系圆整**：按参考尺寸推算比例，并将估算值圆整到标准优先数系（如 `9.7mm` $\rightarrow$ `Φ10`）。

### C. 修改已有 `.SLDPRT` / `.SLDASM` 存量文件
1. 先运行 `SwEngine.exe open <file>` + `SwEngine.exe inspect`，从返回的 JSON `Features` 列表中读取完整特征树与 `Dimensions`（如 `D1@草图1`）。
2. 改尺寸直接调 `SwEngine.exe set-dim`；增特征则在活动文档上使用 `SwCore.FindPlanarFace` 或 `SwCore.SelectCircularEdges` 增量建模。

---

## 4. `SwCore` C# 脚本编写模板（默认保存到 `%USERPROFILE%\Desktop\SW`）

动态脚本必须定义 `public class SwScript { public static string Run(ISldWorks sw) { ... } }`：

```csharp
using System;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using CadAi.SolidWorksEngine;

public class SwScript
{
    public static string Run(ISldWorks sw)
    {
        bool enforceFullDefine = true; // strict_gb 模式下强制 100% 完全定义

        IModelDoc2 doc = SwCore.NewPart(sw);
        ISketchManager sk = doc.SketchManager;

        // 1. 前视基准面(0=Front, 1=Top, 2=Right)草绘基体 (addToDbFast=false 配合 EndSketch 实现完全定义)
        SwCore.BeginSketchOnPlane(doc, 0, false);
        sk.CreateCenterRectangle(0, 0, 0, SwCore.MM(50), SwCore.MM(30), 0);
        SwCore.EndSketch(sw, doc, enforceFullDefine);
        SwCore.ExtrudeBoss(doc, 16.0, true, false, true, "底板基体"); // 自动触发实时画面重绘与缩放

        // 2. B-Rep 拓扑选择器精确选中 +Z 顶面
        IFace2 topFace = SwCore.FindPlanarFace(doc, 0, 0, 1);
        SwCore.BeginSketchOnFace(doc, topFace, false);
        sk.CreateCircleByRadius(0, 0, 0, SwCore.MM(18));
        SwCore.EndSketch(sw, doc, enforceFullDefine);
        SwCore.ExtrudeBoss(doc, 24.0, false, false, true, "中心圆柱凸台");

        // 3. 贯通中心孔
        IFace2 bossTop = SwCore.FindPlanarFace(doc, 0, 0, 1);
        SwCore.BeginSketchOnFace(doc, bossTop, false);
        sk.CreateCircleByRadius(0, 0, 0, SwCore.MM(9));
        SwCore.EndSketch(sw, doc, enforceFullDefine);
        SwCore.ExtrudeCut(doc, 0, true, false, false, "中心通孔");

        // 4. 拓扑选边圆角与倒角（纯净中文命名，不带尺寸参数）
        if (SwCore.SelectLinearEdgesParallelTo(doc, 0, 0, 1) > 0)
            SwCore.AddConstantFillet(doc, 6.0, "底板外圆角");
        if (SwCore.SelectCircularEdges(doc, 9.0, 0.3, 32.0) > 0)
            SwCore.AddChamfer(doc, 1.5, 45.0, "孔口倒角");

        // 5. 指定国标常用材料（自动写入真实密度，使质量/重心质检非零）
        SwCore.SetMaterial(doc, "45钢");

        // 默认统一保存到 %USERPROFILE%\Desktop\SW (仅传文件名即可自动落入 Desktop\SW)
        string outPath = SwCore.ResolveOutputPath("示例零件.SLDPRT");
        SwCore.SaveDocument(doc, outPath);
        return "SAVED: " + outPath;
    }
}
```

### v3.1 高阶一键特征库与装配体接口（直接调用，无需手写底层 COM 参数）
* **国标材质一键赋材**：
  * `SwCore.SetMaterial(doc, "45钢")` —— 内置中文别名映射（支持 `"45钢"`、`"HT200"`、`"Q235"`、`"合金钢"`、`"304"`、`"6061"`、`"黄铜"`、`"ABS"`、`"尼龙"`），自动解析本机中文材质库并更新真实质量与质心。
* **国标异型孔向导（自动螺距标准化、内置标准底孔、零黄色警告、完全定义草图）**：
  * 平面局部坐标：`SwCore.AddGbTappedHoles(sw, doc, face, new double[,]{{30,20},{-30,20}}, "M8", 16.0, throughAll: false, threadDepthMm: 12.0, autoFullyDefine: true, featName: "底面螺纹孔")`
  * 平面局部坐标：`SwCore.AddGbCounterboreHoles(sw, doc, face, new double[,]{{30,-20},{-30,-20}}, "M6", 0, throughAll: true, autoFullyDefine: true, featName: "安装沉头孔")`
  * **三维世界坐标（侧面 `XZ`/`YZ` 或任意斜面上打孔首选，内部自动 `ModelToSketchTransform`）**：
    * `SwCore.AddGbTappedHoles3D(sw, doc, sideFace, new double[,]{{x,y,z}}, "M8", 16.0, false, 12.0, true, "侧面螺纹孔")`
    * `SwCore.AddGbCounterboreHoles3D(sw, doc, sideFace, new double[,]{{x,y,z}}, "M6", 0, true, true, "侧面沉头孔")`
* **螺旋线、扫掠与压缩弹簧**：
  * `SwCore.AddHelixCurve(sw, doc, basePlaneIndex: 1, pitchCircleDiaMm: 30, pitchMm: 8, revolutions: 6)`
  * `SwCore.SweepCircularBoss(doc, pathOrHelixFeat, wireDiaMm: 3.5, merge: true, featName: "弹簧丝扫掠")`（无需画截面草图！）
  * `SwCore.SweepProfileBoss(doc, profileSketchFeat, pathFeat, merge: true, featName: "自定义扫掠")`
  * `SwCore.BuildHelicalSpring(sw, meanDiaMm: 30, wireDiaMm: 3.5, pitchMm: 8, revolutions: 6, savePath: SwCore.ResolveOutputPath("压缩弹簧.SLDPRT"))`
* **多截面放样、抽壳与加强筋**：
  * `SwCore.LoftBoss(doc, new IFeature[]{ sk1, sk2, sk3 }, guideCurves: null, closed: false, merge: true, featName: "过渡放样")`
  * `SwCore.AddShell(doc, new IFace2[]{ topFace }, wallThicknessMm: 3.0, outward: false, featName: "主体抽壳")`
  * `SwCore.AddRib(doc, ribSketchFeat, thicknessMm: 6.0, bothSides: true, flipMaterialDir: false, normalToSketch: false, featName: "加强筋")`
* **装配体 B-Rep 无路径选择器与配合（`.SLDASM` 零字符串硬编码）**：
  * `SwCore.InsertComponent(asmDoc, sw, partPath, xMm, yMm, zMm, fixComponent)`
  * `SwCore.SelectComponentDatumPlane(asmDoc, comp, planeIndex, append, mark: 1)`
  * `SwCore.SelectComponentCylindricalFace(asmDoc, comp, radiusMm, tolMm: 0.5, append, mark: 1)`
  * `SwCore.SelectComponentPlanarFace(asmDoc, comp, nx, ny, nz, targetLocalOffsetMm, tolMm: 1.5, append, mark: 1)`
  * `SwCore.AddMateOnSelected(asmDoc, swMateType_e.swMateCONCENTRIC / swMateCOORDINATE / swMateCOINCIDENT, align, distanceMm)`
  * `SwCore.CountAssemblyInterferences(asmDoc)`（装配体干涉检查，必须为 `0`）
* **v4.0 复杂装配防错、钣金折弯展开与 3D→2D 联动**：
  * **持久化实体标签（彻底解决多台阶面撞面）**：零件建模时调用 `SwCore.TagEntity(doc, face, "MATING_BASE")`，装配体中用 `SwCore.SelectComponentTaggedEntity(asmDoc, comp, "MATING_BASE")` 100% 精准取面。
  * **多维条件选面**：`SwCore.FindPlanarFaceNear(doc, nx, ny, nz, x, y, z, ownerFeatureNameContains)` 与 `SwCore.SelectComponentFaceNear(...)`（适合外部导入存量模型）。
  * **坐标系一步 6 自由度配合**：零件建命名坐标系 `SwCore.CreateNamedCoordinateSystem(doc, x, y, z, "CS_MOUNT")`，装配体一行锁定 `SwCore.AddCoordinateSystemMate(asmDoc, compA, "CS_A", compB, "CS_B")`。
  * **基础钣金与一键展开 DXF**：`SwCore.CreateSheetMetalBaseFlange`、`SwCore.AddSheetMetalEdgeFlange`、`SwCore.ExportSheetMetalFlatPatternDxf(doc, "flat.dxf", includeBendLines: true)`。
  * **3D → 2D 工程图投影联动**：`SwCore.Project3DToDrawingAndDwg(sw, modelPath, outDwgPath, outSlddrwPath, sheetSize: "A3", firstAngle: true)` 与 `SwCore.CreateSectionViewOnDrawing(...)`（真实 3D 联动剖视图）。

## 5. 闭环质检与特征树命名硬性标准
* **纯净中文特征树**：特征树名称仅写部件/结构名称（如 `安装底板`、`外侧圆角`、`主体抽壳`、`安装沉头孔`、`底面螺纹孔`），**禁止在特征名称中附带参数数值**（如 `R8`、`4mm`、`M6`）。
* **实机避坑经验（永久牢记）**：
  1. **Boss 与 Cut 默认法向相反**：SolidWorks API 中 `FeatureExtrusion3`（拉伸凸台）的 `flipDir=false` 默认沿草图面**正法向（向外）**，而 `FeatureCut4`（拉伸切除）的 `flipDir=false` 默认沿草图面**负法向（向实体内部）**！严禁把同一基准面上凸台的 `flipDir` 直接照抄传给切除（否则会反向切向空气报错）。
  2. **国标攻丝螺纹孔 `HoleWizard5` 参数坑**：攻丝孔规格必须带螺距（如 `"M8x1.25"`、`"M6x1.0"`），且 `Diameter` 必须传 `-1.0`（调用内置标准底孔直径），绝不能传 `0.0`（否则导致截面草图 `底孔直径=0` 引发黄色感叹号警告 `⚠️`）。
* 脚本执行后必须用 `read_file` 审查 `%USERPROFILE%\Desktop\SW\<part_name>_sw_quad.png`：
  1. **零报错且零警告**：不仅 `ErrorFeatureCount == 0`，所有特征及子特征草图（包括异型孔向导的截面草图与定位草图）严禁出现任何黄色感叹号警告（`WarningFeatureCount == 0`）！
  2. 在 `strict_gb` 规范下，`UnderDefinedSketches` 和 `OverDefinedSketches` 必须为 `0`（全部 `FullyDefined`）。
  3. 最终模型必须保留在 SolidWorks 前台窗口中，不得关闭。
