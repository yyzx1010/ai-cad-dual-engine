# AI Dual-Engine CAD Modeling Rules (SolidWorks 3D + AutoCAD 2D)

This repository provides two independent Windows foreground CAD engines (MCP JSON-RPC 2.0 + CLI):

1. **SolidWorks 3D Engine (`sw-3d-engine` MCP tools: `sw_status`, `sw_open`, `sw_inspect`, `sw_set_dimension`, `sw_export`, `sw_project_to_dwg`, `sw_exec_csharp`)**
   * Prefer invoking MCP tools directly rather than launching `SwEngine.exe` inside a sandboxed shell (sandboxed shells may isolate GUI windows from the user's visible desktop).
   * Before generating SolidWorks 3D code, read `.agents/skills/sw-3d-modeling/SKILL.md`.
2. **AutoCAD 2D Engine (`autocad-2d-engine` MCP tools: `acad_status`, `acad_new`, `acad_open`, `acad_inspect`, `acad_save`, `acad_import_sw_dwg`, `acad_exec_csharp`)**
   * Prefer invoking MCP tools directly rather than launching `AcadEngine.exe` inside a sandboxed shell.
   * Before generating AutoCAD 2D drafting code, read `.agents/skills/acad-2d-drafting/SKILL.md`.

## Default Output Directories
* **SolidWorks 3D**: Defaults to `%USERPROFILE%\Desktop\SW` (or `SW_AI_OUTPUT_DIR` if set). Pass bare filenames to `SwCore.ResolveOutputPath("part.SLDPRT")`.
* **AutoCAD 2D**: Defaults to `%USERPROFILE%\Desktop\CAD` (or `ACAD_AI_OUTPUT_DIR` if set). Pass bare filenames to `AcadCore.ResolveOutputPath("drawing.dwg")`.

## Live Foreground Visualization Policy
* Attach to an existing visible desktop SolidWorks / AutoCAD window first (refuse headless background processes without killing them); launch with `Visible = true` and `UserControl = true` if none is open.
* Keep real-time graphics updates enabled (`LiveRefresh`) so the user can watch every feature/entity being built.
* **Never close the final document or exit SolidWorks/AutoCAD** after completion; leave the model/drawing open in the foreground window for review.

## Quality & Naming Standards (`config/spec_profiles.json`)
* Default profile is `strict_gb` (GB mechanical engineering standard), dynamically adjustable to `standard` or `fast_draft` per user request.
* **Clean SolidWorks FeatureManager Tree Naming**: Use clear structural names (e.g. `安装底板`, `底板外圆角`, `主体抽壳`, `底座沉头孔`); **do NOT include numeric dimensions or specs** (like `R8`, `4mm`, `M6`) inside feature names.

## Verification-First Visual Closed Loop
* Never declare a modeling/drafting task complete without visual inspection!
* **SolidWorks 3D**: Run `sw_inspect` and visually inspect the generated `*_sw_quad.png`. Verify `ErrorFeatureCount == 0`, `WarningFeatureCount == 0` (including all sub-feature sketches), and `UnderDefinedSketches == 0` under `strict_gb`.
* **AutoCAD 2D**: Run `acad_inspect` and visually inspect the generated `*_cad.png`. Verify zero text overlaps, clean hatching, and well-centered views inside the frame.
