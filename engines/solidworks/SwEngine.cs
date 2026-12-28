using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.CSharp;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace CadAi.SolidWorksEngine
{
    class SwEngine
    {
        private static JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private static StreamWriter _mcpOut;
        private static ISldWorks _mcpCachedSw;

        [STAThread]
        static int Main(string[] args)
        {
            var utf8 = new UTF8Encoding(false);
            Console.OutputEncoding = utf8;
            ComMessageFilter.Register();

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
            ISldWorks sw = null;
            try
            {
                string cmd = args[0].ToLowerInvariant();
                // Always attach to open foreground window first; if not open, launch visible with UserControl = true!
                sw = SwCore.ConnectOrStart(out started);

                if (cmd == "status")
                {
                    Console.WriteLine(ExecuteStatus(sw, started));
                }
                else if (cmd == "open" && args.Length >= 2)
                {
                    IModelDoc2 doc = SwCore.OpenDocument(sw, args[1], false);
                    SwCore.LiveRefresh(doc, true);
                    Console.WriteLine(_json.Serialize(new Dictionary<string, object> {
                        { "ok", true },
                        { "title", doc.GetTitle() },
                        { "path", doc.GetPathName() }
                    }));
                }
                else if (cmd == "inspect")
                {
                    IModelDoc2 doc = (IModelDoc2)sw.ActiveDoc;
                    int idx = 1;
                    if (args.Length >= 2 && (File.Exists(args[1]) || args[1].EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) || args[1].EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase)))
                    {
                        string candidate = File.Exists(args[1]) ? args[1] : SwCore.ResolveOutputPath(args[1]);
                        if (File.Exists(candidate))
                        {
                            doc = SwCore.OpenDocument(sw, candidate, false);
                            idx = 2;
                        }
                    }
                    if (doc == null) throw new InvalidOperationException("SolidWorks has no active document.");
                    string prevDir = (args.Length > idx && !args[idx].StartsWith("--")) ? Path.GetFullPath(args[idx]) : SwCore.DefaultOutputDir;
                    string baseName = (args.Length > idx + 1 && !args[idx + 1].StartsWith("--")) ? args[idx + 1] : null;
                    SwInspectionReport rep = SwCore.InspectDocument(doc, prevDir, baseName);
                    Console.WriteLine(_json.Serialize(rep));
                }
                else if (cmd == "set-dim" && args.Length >= 3)
                {
                    int idx = 1;
                    IModelDoc2 doc = (IModelDoc2)sw.ActiveDoc;
                    if (File.Exists(args[1]) || File.Exists(SwCore.ResolveOutputPath(args[1])))
                    {
                        doc = SwCore.OpenDocument(sw, args[1], false);
                        idx = 2;
                    }
                    if (doc == null) throw new InvalidOperationException("SolidWorks has no active document.");
                    string paramName = args[idx];
                    double val = double.Parse(args[idx + 1], CultureInfo.InvariantCulture);
                    bool isDeg = HasFlag(args, "--deg");
                    SwCore.ModifyParameter(doc, paramName, val, isDeg);
                    if (!string.IsNullOrEmpty(doc.GetPathName())) SwCore.SaveDocument(doc, doc.GetPathName());
                    Console.WriteLine(_json.Serialize(new Dictionary<string, object> {
                        { "ok", true },
                        { "parameter", paramName },
                        { "newValue", val },
                        { "unit", isDeg ? "deg" : "mm" }
                    }));
                }
                else if (cmd == "export" && args.Length >= 2)
                {
                    IModelDoc2 doc = (IModelDoc2)sw.ActiveDoc;
                    string target;
                    if (args.Length >= 3 && (File.Exists(args[1]) || File.Exists(SwCore.ResolveOutputPath(args[1]))))
                    {
                        doc = SwCore.OpenDocument(sw, args[1], false);
                        target = SwCore.ResolveOutputPath(args[2]);
                    }
                    else
                    {
                        target = SwCore.ResolveOutputPath(args[1]);
                    }
                    if (doc == null) throw new InvalidOperationException("SolidWorks has no active document.");
                    SwCore.ExportExchangeFile(doc, target);
                    Console.WriteLine(_json.Serialize(new Dictionary<string, object> {
                        { "ok", true },
                        { "exportedPath", target }
                    }));
                }
                else if (cmd == "project-dwg")
                {
                    string modelArg = (args.Length >= 2 && !args[1].StartsWith("--")) ? args[1] : null;
                    string dwgArg = (args.Length >= 3 && !args[2].StartsWith("--")) ? args[2] : null;
                    string drwArg = GetOptionValue(args, "--drw", 0);
                    string sheetArg = GetOptionValue(args, "--sheet", 0) ?? "A3";
                    bool insertDims = HasFlag(args, "--dims");
                    bool thirdAngle = HasFlag(args, "--third-angle");
                    SwDrawingProjectionResult proj = SwCore.Project3DToDrawingAndDwg(
                        sw, modelArg, dwgArg, drwArg, sheetArg, !thirdAngle, true, insertDims, true);
                    Console.WriteLine(_json.Serialize(proj));
                }
                else if (cmd == "exec" && args.Length >= 2)
                {
                    string scriptFile = Path.GetFullPath(args[1]);
                    if (!File.Exists(scriptFile)) throw new FileNotFoundException("C# script not found: " + scriptFile);
                    string code = File.ReadAllText(scriptFile, Encoding.UTF8);
                    string res = CompileAndExecute(sw, code);

                    if (HasFlag(args, "--inspect") && sw.ActiveDoc != null)
                    {
                        string arg0 = GetOptionValue(args, "--inspect", 0);
                        string arg1 = GetOptionValue(args, "--inspect", 1);
                        string inspectDir = SwCore.DefaultOutputDir;
                        string inspectName = null;
                        if (!string.IsNullOrEmpty(arg0))
                        {
                            if (!string.IsNullOrEmpty(arg1) || Directory.Exists(arg0) || arg0.Contains("\\") || arg0.Contains("/"))
                            {
                                inspectDir = Path.GetFullPath(arg0);
                                inspectName = arg1;
                            }
                            else
                            {
                                // Single bare argument after --inspect treated as baseName inside SwCore.DefaultOutputDir!
                                inspectName = arg0;
                            }
                        }
                        SwInspectionReport rep = SwCore.InspectDocument((IModelDoc2)sw.ActiveDoc, inspectDir, inspectName);
                        Console.WriteLine(_json.Serialize(rep));
                    }
                    else
                    {
                        if (sw.ActiveDoc != null) SwCore.LiveRefresh((IModelDoc2)sw.ActiveDoc, true);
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
                Console.Error.WriteLine("SW_ENGINE_ERROR: " + ex.Message);
                Console.Error.WriteLine(ex.ToString());
                return 2;
            }
            // Live Foreground Mode: NEVER close documents or exit SolidWorks! Keep final model open on screen for user review.
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (string a in args) if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string GetOptionValue(string[] args, string opt, int offset)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], opt, StringComparison.OrdinalIgnoreCase))
                {
                    int target = i + 1 + offset;
                    if (target < args.Length && !args[target].StartsWith("--")) return args[target];
                    return null;
                }
            }
            return null;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("SwEngine.exe - SolidWorks 3D Dual-Mode Engine (CLI + MCP)");
            Console.WriteLine("  SwEngine.exe --mcp");
            Console.WriteLine("  SwEngine.exe status");
            Console.WriteLine("  SwEngine.exe open <filePath>");
            Console.WriteLine("  SwEngine.exe inspect [previewDir] [baseName]");
            Console.WriteLine("  SwEngine.exe set-dim <D1@Sketch1> <value> [--deg]");
            Console.WriteLine("  SwEngine.exe export <output.STEP/.STL/.IGES>");
            Console.WriteLine("  SwEngine.exe project-dwg [model.SLDPRT] [out.dwg] [--drw out.SLDDRW] [--sheet A3] [--dims]");
            Console.WriteLine("  SwEngine.exe exec <script.cs>");
        }

        private static string ExecuteStatus(ISldWorks sw, bool started)
        {
            IModelDoc2 doc = (IModelDoc2)sw.ActiveDoc;
            return _json.Serialize(new Dictionary<string, object> {
                { "engine", "SolidWorks 3D Engine v4.0" },
                { "connected", true },
                { "startedNewProcess", started },
                { "revision", sw.RevisionNumber() },
                { "pid", sw.GetProcessID() },
                { "visible", sw.Visible },
                { "activeDocTitle", doc != null ? doc.GetTitle() : null },
                { "activeDocPath", doc != null ? doc.GetPathName() : null }
            });
        }

        public static string CompileAndExecute(ISldWorks sw, string csharpSource)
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
            cp.ReferencedAssemblies.Add(Path.Combine(binDir, "SolidWorks.Interop.sldworks.dll"));
            cp.ReferencedAssemblies.Add(Path.Combine(binDir, "SolidWorks.Interop.swconst.dll"));
            cp.ReferencedAssemblies.Add(Path.Combine(binDir, "SwCore.dll"));

            CompilerResults cr = provider.CompileAssemblyFromSource(cp, csharpSource);
            if (cr.Errors.HasErrors)
            {
                var sb = new StringBuilder("C# Script Compilation Errors:\n");
                foreach (CompilerError err in cr.Errors)
                {
                    if (!err.IsWarning)
                        sb.AppendLine(string.Format("  Line {0}: {1}", err.Line, err.ErrorText));
                }
                throw new InvalidOperationException(sb.ToString());
            }

            // Accept either CadAi.SwScript.Run(ISldWorks sw) or SwScript.Run(ISldWorks sw)
            Type target = cr.CompiledAssembly.GetType("CadAi.SwScript")
                       ?? cr.CompiledAssembly.GetType("SwScript");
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
            if (target == null) throw new InvalidOperationException("Script must define a public class (e.g. SwScript) with public static string Run(ISldWorks sw).");
            MethodInfo mi = target.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
            object ret = mi.Invoke(null, new object[] { sw });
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
                        { "serverInfo", new Dictionary<string, object> { { "name", "sw-3d-engine-mcp" }, { "version", "4.0.0" } } }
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
                        SendMcpToolText(id, "SW Tool Error: " + tex.Message + "\n" + tex.ToString(), true);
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
            list.Add(MakeTool("sw_status", "Connect to live SolidWorks 3D session and return version, PID, and active document.", new Dictionary<string, object>()));
            list.Add(MakeTool("sw_open", "Open an existing .SLDPRT or .SLDASM document in SolidWorks.",
                new Dictionary<string, object> { { "filePath", Prop("string", "Absolute path to .SLDPRT or .SLDASM") } },
                new string[] { "filePath" }));
            list.Add(MakeTool("sw_inspect", "Inspect active 3D part/assembly: feature tree, all dimensions, sketch fully-defined audit, interference check, mass/bounding-box, and labeled 4-view PNG sheet.",
                new Dictionary<string, object> {
                    { "previewDir", Prop("string", "Optional folder to output labeled 4-view PNG inspection image") },
                    { "baseName", Prop("string", "Optional base filename for PNG") }
                }));
            list.Add(MakeTool("sw_set_dimension", "Modify an existing driving dimension (e.g. D1@草图1) losslessly without rebuilding feature tree.",
                new Dictionary<string, object> {
                    { "paramName", Prop("string", "Full SolidWorks parameter name, e.g. D1@草图1") },
                    { "value", Prop("number", "New dimension value in mm (or degrees if isAngular=true)") },
                    { "isAngular", Prop("boolean", "True if dimension is an angle in degrees") }
                },
                new string[] { "paramName", "value" }));
            list.Add(MakeTool("sw_export", "Export active SolidWorks model to STEP, IGES, STL, or PDF.",
                new Dictionary<string, object> { { "targetPath", Prop("string", "Output file path with extension (.STEP, .STL, .IGES)") } },
                new string[] { "targetPath" }));
            list.Add(MakeTool("sw_project_to_dwg", "Project a 3D .SLDPRT/.SLDASM into exact GB First-Angle orthogonal drawing views (.SLDDRW) and export a 1:1 true-scale .DWG for AutoCAD GB detailing.",
                new Dictionary<string, object> {
                    { "modelPath", Prop("string", "Optional path to .SLDPRT/.SLDASM (defaults to active saved 3D model)") },
                    { "outDwgPath", Prop("string", "Optional output .dwg path (defaults to Desktop\\CAD\\<name>_sw_proj.dwg)") },
                    { "outSlddrwPath", Prop("string", "Optional path to also save native .SLDDRW drawing file") },
                    { "sheetSize", Prop("string", "Drawing sheet size: A4, A3 (default), A2, A1, A0") },
                    { "insertModelDims", Prop("boolean", "If true, auto-insert 3D driving model dimensions onto projected views") },
                    { "includeIso", Prop("boolean", "Include isometric view (default true)") }
                }));
            list.Add(MakeTool("sw_exec_csharp", "Compile and execute C# modeling script against live SolidWorks using SwCore helpers (public class SwScript { public static string Run(ISldWorks sw) { ... } }).",
                new Dictionary<string, object> { { "csharpCode", Prop("string", "C# source code") } },
                new string[] { "csharpCode" }));
            return list;
        }

        private static string DispatchMcpTool(string name, Dictionary<string, object> args)
        {
            bool started = false;
            if (_mcpCachedSw == null)
            {
                _mcpCachedSw = SwCore.ConnectOrStart(out started);
            }
            else
            {
                try { string rev = _mcpCachedSw.RevisionNumber(); SwCore.EnforceForegroundVisible(_mcpCachedSw); }
                catch { _mcpCachedSw = SwCore.ConnectOrStart(out started); }
            }
            ISldWorks sw = _mcpCachedSw;
            if (name == "sw_status") return ExecuteStatus(sw, started);
            if (name == "sw_open")
            {
                IModelDoc2 doc = SwCore.OpenDocument(sw, Convert.ToString(args["filePath"]), false);
                SwCore.LiveRefresh(doc, true);
                return _json.Serialize(new Dictionary<string, object> { { "ok", true }, { "title", doc.GetTitle() } });
            }
            if (name == "sw_inspect")
            {
                IModelDoc2 doc = (IModelDoc2)sw.ActiveDoc;
                if (doc == null) throw new InvalidOperationException("No active document.");
                string pDir = (args.ContainsKey("previewDir") && args["previewDir"] != null) ? Convert.ToString(args["previewDir"]) : SwCore.DefaultOutputDir;
                string bName = (args.ContainsKey("baseName") && args["baseName"] != null) ? Convert.ToString(args["baseName"]) : null;
                return _json.Serialize(SwCore.InspectDocument(doc, pDir, bName));
            }
            if (name == "sw_set_dimension")
            {
                IModelDoc2 doc = (IModelDoc2)sw.ActiveDoc;
                if (doc == null) throw new InvalidOperationException("No active document.");
                string pName = Convert.ToString(args["paramName"]);
                double val = Convert.ToDouble(args["value"], CultureInfo.InvariantCulture);
                bool isAng = args.ContainsKey("isAngular") && Convert.ToBoolean(args["isAngular"]);
                SwCore.ModifyParameter(doc, pName, val, isAng);
                return _json.Serialize(new Dictionary<string, object> { { "ok", true }, { "paramName", pName }, { "value", val } });
            }
            if (name == "sw_export")
            {
                IModelDoc2 doc = (IModelDoc2)sw.ActiveDoc;
                if (doc == null) throw new InvalidOperationException("No active document.");
                string tp = Convert.ToString(args["targetPath"]);
                SwCore.ExportExchangeFile(doc, tp);
                return _json.Serialize(new Dictionary<string, object> { { "ok", true }, { "targetPath", tp } });
            }
            if (name == "sw_project_to_dwg")
            {
                string mPath = (args.ContainsKey("modelPath") && args["modelPath"] != null) ? Convert.ToString(args["modelPath"]) : null;
                string dwgPath = (args.ContainsKey("outDwgPath") && args["outDwgPath"] != null) ? Convert.ToString(args["outDwgPath"]) : null;
                string drwPath = (args.ContainsKey("outSlddrwPath") && args["outSlddrwPath"] != null) ? Convert.ToString(args["outSlddrwPath"]) : null;
                string sheetSz = (args.ContainsKey("sheetSize") && args["sheetSize"] != null) ? Convert.ToString(args["sheetSize"]) : "A3";
                bool insDims = args.ContainsKey("insertModelDims") && args["insertModelDims"] != null && Convert.ToBoolean(args["insertModelDims"]);
                bool incIso = !args.ContainsKey("includeIso") || args["includeIso"] == null || Convert.ToBoolean(args["includeIso"]);
                SwDrawingProjectionResult proj = SwCore.Project3DToDrawingAndDwg(sw, mPath, dwgPath, drwPath, sheetSz, true, incIso, insDims, true);
                return _json.Serialize(proj);
            }
            if (name == "sw_exec_csharp")
            {
                return CompileAndExecute(sw, Convert.ToString(args["csharpCode"]));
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
