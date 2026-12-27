using System;
using CadAi.AutoCadEngine;

/// <summary>
/// Runnable AutoCAD 2D GB Drafting Demo (v3.1):
/// Draws an A3 GB stepped bushing part drawing with full section hatching,
/// stacked tolerances, surface roughness, datum, GD&T, and v3.1 AABB anti-overlap dimensions.
/// Usage: AcadEngine.exe exec examples\acad_stepped_bushing.cs --inspect
/// </summary>
public class AcadScript
{
    public static string Run(dynamic app)
    {
        var spec = AcadSpecOptions.FromProfile("strict_gb");
        dynamic doc = AcadCore.NewDrawing(app, spec);

        // 1. A3 GB Sheet Frame, Title Block & Top-Right General Roughness
        AcadCore.DrawGbSheetAndTitleBlock(
            doc, "A3", "阶梯衬套", "DEMO-2026-01", "45钢", "1:1",
            "AI CAD Dual Engine", "AI制图", "6.3");

        // 2. Front View (Full Section) centered at (145, 175)
        double cx = 145, cy = 175;
        AcadCore.AddCenterLine(doc, cx - 42, cy, cx + 42, cy, 5.0);

        // Upper & Lower sectioned walls (Total L=60, Flange OD=80 L=16, Body OD=56, Bore ID=30)
        dynamic upWall = AcadCore.AddPolyline(doc, true, AcadCore.LayerVisible,
            cx - 30, cy + 15, cx + 30, cy + 15, cx + 30, cy + 28,
            cx - 14, cy + 28, cx - 14, cy + 40, cx - 30, cy + 40);
        dynamic dnWall = AcadCore.AddPolyline(doc, true, AcadCore.LayerVisible,
            cx - 30, cy - 15, cx + 30, cy - 15, cx + 30, cy - 28,
            cx - 14, cy - 28, cx - 14, cy - 40, cx - 30, cy - 40);
        AcadCore.AddLine(doc, cx - 30, cy - 15, cx - 30, cy + 15, AcadCore.LayerVisible);
        AcadCore.AddLine(doc, cx + 30, cy - 15, cx + 30, cy + 15, AcadCore.LayerVisible);
        AcadCore.AddSectionHatch(doc, upWall, null, "ANSI31", 1.2, 0.0);
        AcadCore.AddSectionHatch(doc, dnWall, null, "ANSI31", 1.2, 0.0);
        AcadCore.RegisterViewBounds(cx - 30, cy - 40, cx + 30, cy + 40, "主视图");

        // 3. Left View centered at (275, 175)
        double lx = 275, ly = 175;
        AcadCore.AddCenterCross(doc, lx, ly, 40.0, 5.0);
        AcadCore.AddCircle(doc, lx, ly, 40.0, AcadCore.LayerVisible);
        AcadCore.AddCircle(doc, lx, ly, 28.0, AcadCore.LayerHidden);
        AcadCore.AddCircle(doc, lx, ly, 15.0, AcadCore.LayerVisible);
        AcadCore.RegisterViewBounds(lx - 40, ly - 40, lx + 40, ly + 40, "左视图");
        AcadCore.LiveRefresh(doc, true, false);

        // 4. Roughness, Datum & Smart Anti-Overlap Dimensions
        AcadCore.AddSurfaceRoughness(doc, cx + 6, cy + 15, 270.0, "1.6", true);
        AcadCore.AddSurfaceRoughness(doc, cx + 8, cy + 28, 90.0, "1.6", true);
        AcadCore.AddDatumSymbol(doc, cx - 30, cy - 40, 270.0, "A", 8.0);

        string boreTol = AcadCore.FormatTolerance("%%c30H7", "+0.021", " 0");
        string odTol = AcadCore.FormatTolerance("%%c56k6", "+0.021", "+0.002");
        AcadCore.AddSmartLinearDim(doc, cx - 30, cy - 15, cx - 30, cy + 15, "left", 14.0, 9.5, boreTol);
        AcadCore.AddSmartLinearDim(doc, cx - 30, cy - 40, cx - 30, cy + 40, "left", 14.0, 9.5, "%%c80");
        AcadCore.AddSmartLinearDim(doc, cx + 30, cy - 28, cx + 30, cy + 28, "right", 14.0, 9.5, odTol);
        AcadCore.AddSmartLinearDim(doc, cx - 30, cy + 40, cx - 14, cy + 40, "top", 12.0, 9.5);
        AcadCore.AddSmartLinearDim(doc, cx - 30, cy + 40, cx + 30, cy + 40, "top", 12.0, 9.5);
        AcadCore.AddSmartGeometricTolerance(doc, cx + 30, cy + 20, "TR", "⊥", "0.02", "A");

        AcadCore.AddTechnicalRequirements(doc, 38, 62, 180, new string[] {
            "1. 未注尺寸公差按 GB/T 1804-m 执行；",
            "2. 调质处理 220~250 HBW；",
            "3. 未注倒角 C1.5，锐边去毛刺。"
        });

        string outPath = AcadCore.ResolveOutputPath("demo_阶梯衬套零件图.dwg");
        AcadCore.SaveDrawing(doc, outPath);
        return "SAVED: " + outPath + " | " + AcadCore.Layout.GetSummary();
    }
}
