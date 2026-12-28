using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.CSharp;

namespace CadAi.AutoCadEngine
{
    class AcadEngine
    {
        private static JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private static StreamWriter _mcpOut;
        private static dynamic _mcpCachedApp;

        [STAThread]
        static int Main(string[] args)
        {
            var utf8 = new UTF8Encoding(false);
            Console.OutputEncoding = utf8;
            AcadComFilter.Register();

            if (args.Length > 0 && args[0] == "--mcp")
            {
                RunMcpLoop(utf8);
                return 0;
            }

            if (args.Length == 0)
            {
                PrintUsage();
                return 0;
            }

            bool started = false;
            dynamic app = null;
            try
            {
                string cmd = args[0].ToLowerInvariant();
                // Always attach to open foreground AutoCAD window first; if not open, launch visible with UserControl = true!
                app = AcadCore.ConnectOrStart(out started);

                if (cmd == "status")
                {
                    Console.WriteLine(ExecuteStatus(app, started));
                }
                else if (cmd == "new")
                {
                    string profile = (args.Length >= 2 && !args[1].StartsWith("--")) ? args[1] : "strict_gb";
                    dynamic doc = AcadCore.NewDrawing(app, AcadSpecOptions.FromProfile(profile));
                    AcadCore.LiveRefresh(doc, true, true);
                    Console.WriteLine(_json.Serialize(new Dictionary<string, object> {
                        { "ok", true },
                        { "document", Convert.ToString(doc.Name) },
                        { "profile", profile }
                    }));
                }
                else if (cmd == "open" && args.Length >= 2)
                {
                    dynamic doc = AcadCore.OpenDrawing(app, args[1]);
                    Console.WriteLine(_json.Serialize(new Dictionary<string, object> {
                        { "ok", true },
                        { "document", Convert.ToString(doc.Name) },
                        { "fullPath", Convert.ToString(doc.FullName) }
                    }));
                }
                else if (cmd == "inspect")
                {
                    dynamic doc = null;
                    int idx = 1;
                    if (args.Length >= 2 &&
                        (args[1].EndsWith(".dwg", StringComparison.OrdinalIgnoreCase) || args[1].EndsWith(".dxf", StringComparison.OrdinalIgnoreCase)))
                    {
                        string candidate = File.Exists(args[1]) ? args[1] : AcadCore.ResolveOutputPath(args[1]);
                        if (File.Exists(candidate))
                        {
                            doc = AcadCore.OpenDrawing(app, candidate);
                            idx = 2;
                        }
                    }
                    if (doc == null) doc = AcadCore.EnsureActiveDocument(app);

                    string pngPath = (args.Length > idx && !args[idx].StartsWith("--")) ? AcadCore.ResolveOutputPath(args[idx], ".png") : null;
                    AcadInspectionReport rep = AcadCore.InspectDrawing(app, doc, pngPath);
                    Console.WriteLine(_json.Serialize(rep));
                }
                else if (cmd == "render")
                {
                    dynamic doc = AcadCore.EnsureActiveDocument(app);
                    string target = (args.Length >= 2 && !args[1].StartsWith("--"))
                        ? AcadCore.ResolveOutputPath(args[1], ".png")
                        : AcadCore.ResolveOutputPath(Path.GetFileNameWithoutExtension(Convert.ToString(doc.Name)) + "_cad.png", ".png");
                    string outPng = AcadCore.RenderHighResPng(app, doc, target);
                    AcadCore.LiveRefresh(doc, true, true);
                    Console.WriteLine(_json.Serialize(new Dictionary<string, object> {
                        { "ok", File.Exists(outPng) },
                        { "previewPngPath", outPng }
                    }));
                }
                else if (cmd == "save" && args.Length >= 2)
                {
                    dynamic doc = AcadCore.EnsureActiveDocument(app);
                    string target = AcadCore.ResolveOutputPath(args[1], ".dwg");
                    AcadCore.SaveDrawing(doc, target);
                    Console.WriteLine(_json.Serialize(new Dictionary<string, object> {
                        { "ok", true },
                        { "savedPath", target }
                    }));
                }
                else if (cmd == "import-sw-dwg" && args.Length >= 2)
                {
                    string srcDwg = args[1];
                    string sheet = (args.Length >= 3 && !args[2].StartsWith("--")) ? args[2] : "A3";
                    string pName = (args.Length >= 4 && !args[3].StartsWith("--")) ? args[3] : Path.GetFileNameWithoutExtension(srcDwg);
                    var res = AcadCore.ImportSwProjectedDwg(app, srcDwg, sheet, pName);
                    Console.WriteLine(_json.Serialize(res));
                }
                else if (cmd == "exec" && args.Length >= 2)
                {
                    string scriptPath = Path.GetFullPath(args[1]);
                    if (!File.Exists(scriptPath)) throw new FileNotFoundException("C# script not found: " + scriptPath);
                    string source = File.ReadAllText(scriptPath, Encoding.UTF8);
                    string res = CompileAndExecute(app, source);

                    dynamic doc = AcadCore.EnsureActiveDocument(app);
                    AcadCore.LiveRefresh(doc, true, true);

                    if (HasFlag(args, "--inspect"))
                    {
                        string optPng = GetOptionValue(args, "--inspect");
                        string targetPng = string.IsNullOrEmpty(optPng) ? null : AcadCore.ResolveOutputPath(optPng, ".png");
                        AcadInspectionReport rep = AcadCore.InspectDrawing(app, doc, targetPng);
                        Console.WriteLine(_json.Serialize(rep));
                    }
                    else
                    {
                        Console.WriteLine(res);
                    }
                }
                else
                {
                    PrintUsage();
                    return 1;
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("ACAD_ENGINE_ERROR: " + ex.Message);
                Console.Error.WriteLine(ex.ToString());
                return 2;
            }
            // Live Foreground Mode: NEVER close documents or exit AutoCAD! Keep final drawing open in foreground window.
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (string a in args) if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string GetOptionValue(string[] args, string opt)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], opt, StringComparison.OrdinalIgnoreCase) && !args[i + 1].StartsWith("--"))
                    return args[i + 1];
            }
            return null;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("AcadEngine.exe - AutoCAD 2D Live Drafting Engine (CLI + MCP)");
            Console.WriteLine("  AcadEngine.exe --mcp");
            Console.WriteLine("  AcadEngine.exe status");
            Console.WriteLine("  AcadEngine.exe new [strict_gb|standard|fast_draft]");
            Console.WriteLine("  AcadEngine.exe open <file.dwg>");
            Console.WriteLine("  AcadEngine.exe inspect [preview.png]");
            Console.WriteLine("  AcadEngine.exe render <preview.png>");
            Console.WriteLine("  AcadEngine.exe save <output.dwg>");
            Console.WriteLine("  AcadEngine.exe import-sw-dwg <projected.dwg> [A3|A2] [partName]");
            Console.WriteLine("  AcadEngine.exe exec <script.cs>");
        }

        private static string ExecuteStatus(dynamic app, bool started)
        {
            string docName = null, docPath = null;
            int docCount = 0;
            try
            {
                docCount = (int)app.Documents.Count;
                if (docCount > 0)
                {
                    docName = Convert.ToString(app.ActiveDocument.Name);
                    docPath = Convert.ToString(app.ActiveDocument.FullName);
                }
            }
            catch { }

            return _json.Serialize(new Dictionary<string, object> {
                { "engine", "AutoCAD 2D Live Engine v4.0" },
                { "connected", true },
                { "startedNewProcess", started },
                { "version", Convert.ToString(app.Version) },
                { "caption", Convert.ToString(app.Caption) },
                { "visible", (bool)app.Visible },
                { "openDocumentCount", docCount },
                { "activeDocName", docName },
                { "activeDocPath", docPath }
            });
        }

        public static string CompileAndExecute(dynamic app, string csharpSource)
        {
            string binDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var provider = new CSharpCodeProvider();
            var cp = new CompilerParameters
            {
                GenerateInMemory = true,
                GenerateExecutable = false
            };
            cp.ReferencedAssemblies.Add("System.dll");
            cp.ReferencedAssemblies.Add("System.Core.dll");
            cp.ReferencedAssemblies.Add("System.Drawing.dll");
            cp.ReferencedAssemblies.Add("System.Web.Extensions.dll");
            cp.ReferencedAssemblies.Add("Microsoft.CSharp.dll");
            cp.ReferencedAssemblies.Add(Path.Combine(binDir, "Autodesk.AutoCAD.Interop.dll"));
            cp.ReferencedAssemblies.Add(Path.Combine(binDir, "Autodesk.AutoCAD.Interop.Common.dll"));
            cp.ReferencedAssemblies.Add(Path.Combine(binDir, "AcadCore.dll"));

            CompilerResults cr = provider.CompileAssemblyFromSource(cp, csharpSource);
            if (cr.Errors.HasErrors)
            {
                var sb = new StringBuilder("AutoCAD C# Script Compilation Errors:\n");
                foreach (CompilerError err in cr.Errors)
                {
                    if (!err.IsWarning)
                        sb.AppendLine(string.Format("  Line {0}: {1}", err.Line, err.ErrorText));
                }
                throw new InvalidOperationException(sb.ToString());
            }

            Type target = cr.CompiledAssembly.GetType("CadAi.AcadScript")
                       ?? cr.CompiledAssembly.GetType("AcadScript");
            if (target == null)
            {
                foreach (Type t in cr.CompiledAssembly.GetExportedTypes())
                {
                    if (t.GetMethod("Run", BindingFlags.Public | BindingFlags.Static) != null)
                    {
                        target = t;
                        break;
                    }
                }
            }
            if (target == null) throw new InvalidOperationException("Script must define a public class (e.g. AcadScript) with public static string Run(dynamic app).");
            MethodInfo mi = target.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
            object ret = mi.Invoke(null, new object[] { (object)app });
            return ret != null ? ret.ToString() : "OK";
        }

        #region MCP JSON-RPC 2.0 Server Loop
        private static void RunMcpLoop(Encoding utf8)
        {
            _mcpOut = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
            using (var reader = new StreamReader(Console.OpenStandardInput(), utf8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;
                    HandleMcpLine(line);
                }
            }
        }

        private static void HandleMcpLine(string line)
        {
            object id = null;
            try
            {
                var req = _json.Deserialize<Dictionary<string, object>>(line);
                if (req == null) return;
                if (req.ContainsKey("id")) id = req["id"];
                string method = req.ContainsKey("method") ? Convert.ToString(req["method"]) : "";

                if (method == "initialize")
                {
                    SendMcpResult(id, new Dictionary<string, object> {
                        { "protocolVersion", "2024-11-05" },
                        { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object>() } } },
                        { "serverInfo", new Dictionary<string, object> { { "name", "autocad-2d-engine-mcp" }, { "version", "4.0.0" } } }
                    });
                }
                else if (method == "notifications/initialized" || id == null)
                {
                }
                else if (method == "ping")
                {
                    SendMcpResult(id, new Dictionary<string, object>());
                }
                else if (method == "tools/list")
                {
                    SendMcpResult(id, new Dictionary<string, object> { { "tools", BuildMcpTools() } });
                }
                else if (method == "tools/call")
                {
                    var p = req.ContainsKey("params") ? req["params"] as Dictionary<string, object> : null;
                    string tName = (p != null && p.ContainsKey("name")) ? Convert.ToString(p["name"]) : "";
                    var tArgs = (p != null && p.ContainsKey("arguments") && p["arguments"] is Dictionary<string, object>)
                        ? (Dictionary<string, object>)p["arguments"]
                        : new Dictionary<string, object>();

                    try
                    {
                        string text = DispatchMcpTool(tName, tArgs);
                        SendMcpToolText(id, text, false);
                    }
                    catch (Exception tex)
                    {
                        SendMcpToolText(id, "AutoCAD Tool Error: " + tex.Message + "\n" + tex.ToString(), true);
                    }
                }
                else
                {
                    SendMcpError(id, -32601, "Method not found: " + method);
                }
            }
            catch (Exception ex)
            {
                if (id != null) SendMcpError(id, -32603, ex.Message);
            }
        }

        private static List<object> BuildMcpTools()
        {
            var list = new List<object>();
            list.Add(MakeTool("acad_status", "Connect to live AutoCAD window and return version, caption, and active .dwg document.", new Dictionary<string, object>()));
            list.Add(MakeTool("acad_new", "Create a new metric .dwg drawing in AutoCAD initialized with the selected GB specification profile.",
                new Dictionary<string, object> {
                    { "profile", Prop("string", "Specification profile: strict_gb (default), standard, or fast_draft") }
                }));
            list.Add(MakeTool("acad_open", "Open an existing .dwg or .dxf file inside the live AutoCAD window.",
                new Dictionary<string, object> { { "filePath", Prop("string", "Absolute path to .dwg or .dxf") } },
                new string[] { "filePath" }));
            list.Add(MakeTool("acad_inspect", "Inspect active AutoCAD drawing: layers, entity counts, bounding box, all dimension/text annotations, and optional high-res PNG export for visual review.",
                new Dictionary<string, object> {
                    { "previewPngPath", Prop("string", "Optional file path to export high-resolution PNG snapshot of ModelSpace") }
                }));
            list.Add(MakeTool("acad_save", "Save active AutoCAD drawing to a .dwg file.",
                new Dictionary<string, object> { { "savePath", Prop("string", "Output .dwg file path") } },
                new string[] { "savePath" }));
            list.Add(MakeTool("acad_import_sw_dwg", "Open a 1:1 .DWG projected from SolidWorks (sw_project_to_dwg), normalize its views onto GB 8 layers, center them inside a GB sheet frame & title block, and register all view bounds into the v4.0 Global Layout Solver.",
                new Dictionary<string, object> {
                    { "projectedDwgPath", Prop("string", "Path to 1:1 .dwg exported from SolidWorks") },
                    { "sheetSize", Prop("string", "GB sheet size: A4, A3 (default), A2, A1, A0") },
                    { "partName", Prop("string", "Part or assembly name for title block") },
                    { "drawingCode", Prop("string", "Drawing number/code for title block") },
                    { "material", Prop("string", "Material name (default 45钢)") },
                    { "scale", Prop("string", "Scale label (default 1:1)") }
                },
                new string[] { "projectedDwgPath" }));
            list.Add(MakeTool("acad_exec_csharp", "Compile and execute C# 2D drafting code against live AutoCAD using AcadCore helpers (public class AcadScript { public static string Run(dynamic app) { ... } }).",
                new Dictionary<string, object> { { "csharpCode", Prop("string", "C# source code") } },
                new string[] { "csharpCode" }));
            return list;
        }

        private static string DispatchMcpTool(string name, Dictionary<string, object> args)
        {
            bool started = false;
            if (_mcpCachedApp == null)
            {
                _mcpCachedApp = AcadCore.ConnectOrStart(out started);
            }
            else
            {
                try { string v = Convert.ToString(_mcpCachedApp.Version); AcadCore.EnforceForegroundVisible(_mcpCachedApp); }
                catch { _mcpCachedApp = AcadCore.ConnectOrStart(out started); }
            }
            dynamic app = _mcpCachedApp;
            if (name == "acad_status") return ExecuteStatus(app, started);
            if (name == "acad_new")
            {
                string prof = args.ContainsKey("profile") ? Convert.ToString(args["profile"]) : "strict_gb";
                dynamic doc = AcadCore.NewDrawing(app, AcadSpecOptions.FromProfile(prof));
                return _json.Serialize(new Dictionary<string, object> { { "ok", true }, { "document", Convert.ToString(doc.Name) }, { "profile", prof } });
            }
            if (name == "acad_open")
            {
                dynamic doc = AcadCore.OpenDrawing(app, Convert.ToString(args["filePath"]));
                return _json.Serialize(new Dictionary<string, object> { { "ok", true }, { "document", Convert.ToString(doc.Name) } });
            }
            if (name == "acad_inspect")
            {
                dynamic doc = AcadCore.EnsureActiveDocument(app);
                string png = args.ContainsKey("previewPngPath") ? Convert.ToString(args["previewPngPath"]) : null;
                return _json.Serialize(AcadCore.InspectDrawing(app, doc, png));
            }
            if (name == "acad_save")
            {
                dynamic doc = AcadCore.EnsureActiveDocument(app);
                string sp = Convert.ToString(args["savePath"]);
                AcadCore.SaveDrawing(doc, sp);
                return _json.Serialize(new Dictionary<string, object> { { "ok", true }, { "savedPath", sp } });
            }
            if (name == "acad_import_sw_dwg")
            {
                string src = Convert.ToString(args["projectedDwgPath"]);
                string sheet = (args.ContainsKey("sheetSize") && args["sheetSize"] != null) ? Convert.ToString(args["sheetSize"]) : "A3";
                string pName = (args.ContainsKey("partName") && args["partName"] != null) ? Convert.ToString(args["partName"]) : Path.GetFileNameWithoutExtension(src);
                string dCode = (args.ContainsKey("drawingCode") && args["drawingCode"] != null) ? Convert.ToString(args["drawingCode"]) : "SW-01";
                string mat = (args.ContainsKey("material") && args["material"] != null) ? Convert.ToString(args["material"]) : "45钢";
                string sc = (args.ContainsKey("scale") && args["scale"] != null) ? Convert.ToString(args["scale"]) : "1:1";
                var res = AcadCore.ImportSwProjectedDwg(app, src, sheet, pName, dCode, mat, sc);
                return _json.Serialize(res);
            }
            if (name == "acad_exec_csharp")
            {
                return CompileAndExecute(app, Convert.ToString(args["csharpCode"]));
            }
            throw new InvalidOperationException("Unknown MCP tool: " + name);
        }

        private static Dictionary<string, object> Prop(string type, string desc)
        {
            return new Dictionary<string, object> { { "type", type }, { "description", desc } };
        }

        private static Dictionary<string, object> MakeTool(string name, string desc, Dictionary<string, object> props, string[] req = null)
        {
            var schema = new Dictionary<string, object> { { "type", "object" }, { "properties", props } };
            if (req != null && req.Length > 0) schema["required"] = req;
            return new Dictionary<string, object> { { "name", name }, { "description", desc }, { "inputSchema", schema } };
        }

        private static void SendMcpToolText(object id, string text, bool isError)
        {
            SendMcpResult(id, new Dictionary<string, object> {
                { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", text } } } },
                { "isError", isError }
            });
        }

        private static void SendMcpResult(object id, object result)
        {
            _mcpOut.WriteLine(_json.Serialize(new Dictionary<string, object> {
                { "jsonrpc", "2.0" }, { "id", id }, { "result", result }
            }));
            _mcpOut.Flush();
        }

        private static void SendMcpError(object id, int code, string msg)
        {
            _mcpOut.WriteLine(_json.Serialize(new Dictionary<string, object> {
                { "jsonrpc", "2.0" }, { "id", id },
                { "error", new Dictionary<string, object> { { "code", code }, { "message", msg } } }
            }));
            _mcpOut.Flush();
        }
        #endregion
    }
}
