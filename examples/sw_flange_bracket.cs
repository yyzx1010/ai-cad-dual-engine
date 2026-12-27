using System;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using CadAi.SolidWorksEngine;

/// <summary>
/// Runnable SolidWorks 3D Demo (v3.1):
/// Builds a fully-defined GB flange bracket with pure Chinese semantic feature names,
/// 45# steel material, B-Rep topological face/edge selection, and GB counterbore holes.
/// Usage: SwEngine.exe exec examples\sw_flange_bracket.cs --inspect
/// </summary>
public class SwScript
{
    public static string Run(ISldWorks sw)
    {
        bool enforceFullDefine = true;
        IModelDoc2 doc = SwCore.NewPart(sw);
        ISketchManager sk = doc.SketchManager;

        // 1. Base Flange Plate (100 x 60 x 14 mm, centered on Front Plane)
        SwCore.BeginSketchOnPlane(doc, 0, false);
        sk.CreateCenterRectangle(0, 0, 0, SwCore.MM(50), SwCore.MM(30), 0);
        SwCore.EndSketch(sw, doc, enforceFullDefine);
        SwCore.ExtrudeBoss(doc, 14.0, false, false, true, "安装底板");

        // 2. Central Cylindrical Boss (OD 40, height 28 mm)
        IFace2 topFace = SwCore.FindPlanarFace(doc, 0, 0, 1);
        SwCore.BeginSketchOnFace(doc, topFace, false);
        sk.CreateCircleByRadius(0, 0, 0, SwCore.MM(20));
        SwCore.EndSketch(sw, doc, enforceFullDefine);
        SwCore.ExtrudeBoss(doc, 28.0, false, false, true, "中心圆柱凸台");

        // 3. Central Through Bore (ID 20 mm)
        IFace2 bossTop = SwCore.FindPlanarFace(doc, 0, 0, 1);
        SwCore.BeginSketchOnFace(doc, bossTop, false);
        sk.CreateCircleByRadius(0, 0, 0, SwCore.MM(10));
        SwCore.EndSketch(sw, doc, enforceFullDefine);
        SwCore.ExtrudeCut(doc, 0, true, false, false, "中心通孔");

        // 4. Four GB Socket-Head Counterbore Holes on Base Flange (M6 through-all)
        IFace2 flangeTop = SwCore.FindPlanarFace(doc, 0, 0, 1, 14.0, 1.0);
        SwCore.AddGbCounterboreHoles(
            sw, doc, flangeTop,
            new double[,] { { 36, 18 }, { -36, 18 }, { 36, -18 }, { -36, -18 } },
            "M6", 0, true, enforceFullDefine, "底板安装沉头孔");

        // 5. Outer Corner Fillets & Bore Chamfer
        if (SwCore.SelectLinearEdgesParallelTo(doc, 0, 0, 1) > 0)
            SwCore.AddConstantFillet(doc, 8.0, "底板外圆角");
        if (SwCore.SelectCircularEdges(doc, 10.0, 0.3, 42.0) > 0)
            SwCore.AddChamfer(doc, 1.5, 45.0, "孔口倒角");

        // 6. Assign GB 45# Steel Material
        SwCore.SetMaterial(doc, "45钢");

        string outPath = SwCore.ResolveOutputPath("demo_法兰支座.SLDPRT");
        SwCore.SaveDocument(doc, outPath, sw);
        return "SAVED: " + outPath;
    }
}
