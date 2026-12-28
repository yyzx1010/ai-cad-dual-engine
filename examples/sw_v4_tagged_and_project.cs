using System;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using CadAi.SolidWorksEngine;

/// <summary>
/// v4.0 SolidWorks Persistent B-Rep Tagging + Named Coordinate System + 3D-to-2D DWG Projection Demo:
/// Builds a flange hub, tags its mating faces persistently via TagEntity, adds a named Coordinate System
/// for 1-shot 6-DOF assembly mating, then projects GB First-Angle views straight to a 1:1 .DWG!
/// Usage: SwEngine.exe exec examples\sw_v4_tagged_and_project.cs
/// </summary>
public class SwScript
{
    public static string Run(ISldWorks sw)
    {
        IModelDoc2 doc = SwCore.NewPart(sw);
        ISketchManager sk = doc.SketchManager;

        // 1. Base Flange
        SwCore.BeginSketchOnPlane(doc, 0, false);
        sk.CreateCircleByRadius(0, 0, 0, SwCore.MM(40));
        SwCore.EndSketch(sw, doc, true);
        SwCore.ExtrudeBoss(doc, 12.0, false, false, true, "法兰底盘");

        // 2. Hub Boss
        IFace2 topFace = SwCore.FindPlanarFace(doc, 0, 0, 1);
        SwCore.BeginSketchOnFace(doc, topFace, false);
        sk.CreateCircleByRadius(0, 0, 0, SwCore.MM(22));
        SwCore.EndSketch(sw, doc, true);
        SwCore.ExtrudeBoss(doc, 26.0, false, false, true, "中心轴套");

        // 3. Through Bore
        IFace2 hubTop = SwCore.FindPlanarFace(doc, 0, 0, 1);
        SwCore.BeginSketchOnFace(doc, hubTop, false);
        sk.CreateCircleByRadius(0, 0, 0, SwCore.MM(12));
        SwCore.EndSketch(sw, doc, true);
        SwCore.ExtrudeCut(doc, 0, true, false, false, "中心通孔");

        // 4. v4.0 Persistent B-Rep Entity Tags & Named Coordinate System (for deterministic large assemblies)
        IFace2 bottomFace = SwCore.FindPlanarFace(doc, 0, 0, -1);
        SwCore.TagEntity(doc, bottomFace, "MATING_BOTTOM_FACE");
        SwCore.CreateNamedCoordinateSystem(doc, 0, 0, 0, "CS_MOUNT_ORIGIN");
        SwCore.SetMaterial(doc, "45钢");

        string partPath = SwCore.ResolveOutputPath("demo_v4_法兰轴套.SLDPRT");
        SwCore.SaveDocument(doc, partPath, sw);

        // 5. v4.0 3D -> 2D GB First-Angle Projection -> 1:1 DWG for AutoCAD detailing
        SwDrawingProjectionResult proj = SwCore.Project3DToDrawingAndDwg(
            sw, partPath, "demo_v4_法兰轴套_proj.dwg", null, "A3", true, true, false, true);

        return "SAVED_3D: " + partPath + " | PROJECTED_DWG: " + proj.DwgPath + " (views=" + proj.ViewCount + ")";
    }
}
