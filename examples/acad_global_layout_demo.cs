using System;
using CadAi.AutoCadEngine;

/// <summary>
/// v4.0 AutoCAD Two-Stage Global Layout Solver Demo:
/// Demonstrates GB Inner-Small/Outer-Large sorting (even when overall dim is queued FIRST!),
/// collinear chain merging, 4-side load balancing, zero-crossing rail-aligned balloons,
/// and global coordinate-descent + simulated-annealing untangling of crowded leaders & GD&T.
/// Usage: AcadEngine.exe exec examples\acad_global_layout_demo.cs --inspect
/// </summary>
public class AcadScript
{
    public static string Run(dynamic app)
    {
        var spec = AcadSpecOptions.FromProfile("strict_gb");
        dynamic doc = AcadCore.NewDrawing(app, spec);

        AcadCore.DrawGbSheetAndTitleBlock(
            doc, "A3", "阶梯传动轴", "V4-DEMO-01", "45钢", "1:1",
            "ai-cad-dual-engine", "设计", "3.2");

        // Draw a 5-step shaft centered at Y=170, X=80..260 (segments: 30, 40, 50, 35, 25; total = 180)
        double y0 = 170.0;
        AcadCore.AddCenterLine(doc, 72, y0, 268, y0, 4.0);
        double[] xs = { 80, 110, 150, 200, 235, 260 };
        double[] rs = { 16, 22, 30, 24, 15 };
        for (int i = 0; i < rs.Length; i++)
        {
            AcadCore.AddRect(doc, xs[i], y0 - rs[i], xs[i + 1], y0 + rs[i], AcadCore.LayerVisible);
        }
        AcadCore.RegisterViewBounds(80, y0 - 30, 260, y0 + 30, "主视图");
        AcadCore.LiveRefresh(doc, true, false);

        // Two-stage deferred global layout: queue everything first, then CommitSmartLayout solves globally!
        AcadCore.BeginSmartLayout();

        // Intentionally queue OVERALL 180 FIRST -> solver automatically pushes it outside the 5 chain-merged segments!
        AcadCore.QueueSmartLinearDim(80, y0 + 30, 260, y0 + 30, "top", 12.0, 9.5, "180");
        for (int i = 0; i < rs.Length; i++)
        {
            AcadCore.QueueSmartLinearDim(xs[i], y0 + rs[i], xs[i + 1], y0 + rs[i], "top", 12.0, 9.5);
        }

        // Diameters with 4-side auto balancing
        AcadCore.QueueSmartLinearDim(80, y0 - 16, 80, y0 + 16, "left", 14.0, 9.5, AcadCore.FormatTolerance("%%c32k6", "+0.018", "+0.002"));
        AcadCore.QueueSmartLinearDim(150, y0 - 30, 150, y0 + 30, "bottom", 14.0, 9.5, "%%c60");
        AcadCore.QueueSmartLinearDim(260, y0 - 15, 260, y0 + 15, "right", 14.0, 9.5, AcadCore.FormatTolerance("%%c30h6", " 0", "-0.013"));

        // Scrambled balloons -> automatically sorted & aligned onto a clean horizontal rail above the outer dim line!
        AcadCore.QueueSmartBalloon(215, y0 + 14, 4, "top");
        AcadCore.QueueSmartBalloon(95, y0 + 10, 1, "top");
        AcadCore.QueueSmartBalloon(175, y0 + 18, 3, "top");
        AcadCore.QueueSmartBalloon(130, y0 + 12, 2, "top");
        AcadCore.QueueSmartBalloon(248, y0 + 8, 5, "top");

        // Crowded leaders + GD&T frames -> globally untangled (0 crossings, 0 overlaps)
        AcadCore.QueueSmartLeaderNote(80, y0 - 16, "BL", "2×C1.5");
        AcadCore.QueueSmartLeaderNote(110, y0 - 22, "BL", "退刀槽 3×1");
        AcadCore.QueueSmartLeaderNote(200, y0 - 24, "BR", "圆角 R2");
        AcadCore.QueueSmartLeaderNote(260, y0 - 15, "BR", "倒角 C1.5");
        AcadCore.QueueSmartGeometricTolerance(150, y0 - 30, "BR", "◎", "%%c0.015", "A");
        AcadCore.QueueSmartGeometricTolerance(235, y0 - 24, "BR", "↗", "0.02", "A");

        GlobalLayoutReport rep = AcadCore.CommitSmartLayout(doc);

        AcadCore.AddTechnicalRequirements(doc, 38, 58, 175, new string[] {
            "1. 调质处理 220~250 HBW；",
            "2. 未注倒角 C1.5，未注圆角 R2。"
        });

        string outPath = AcadCore.ResolveOutputPath("demo_v4_全局排版阶梯轴.dwg");
        AcadCore.SaveDrawing(doc, outPath);
        return "SAVED: " + outPath + " | " + rep.ToString();
    }
}
