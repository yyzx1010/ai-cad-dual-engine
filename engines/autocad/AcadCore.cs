using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Autodesk.AutoCAD.Interop.Common;

namespace CadAi.AutoCadEngine
{
    #region COM Retry Message Filter (Prevents RPC_E_CALL_REJECTED when AutoCAD 2026 is busy)
    [ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IOleMessageFilter
    {
        [PreserveSig]
        int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo);
        [PreserveSig]
        int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType);
        [PreserveSig]
        int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType);
    }

    public class AcadComFilter : IOleMessageFilter
    {
        [DllImport("Ole32.dll")]
        private static extern int CoRegisterMessageFilter(IOleMessageFilter newFilter, out IOleMessageFilter oldFilter);

        public static void Register()
        {
            try
            {
                IOleMessageFilter old;
                CoRegisterMessageFilter(new AcadComFilter(), out old);
            }
            catch { }
        }

        int IOleMessageFilter.HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo)
        {
            return 0;
        }

        int IOleMessageFilter.RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType)
        {
            // Retry up to 8 seconds max instead of hanging the MCP server thread forever!
            if (dwRejectType == 2 && dwTickCount < 8000) return 150;
            return -1;
        }

        int IOleMessageFilter.MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType)
        {
            return 2;
        }
    }
    #endregion

    #region Configurable Specification & Inspection Models
    public class AcadSpecOptions
    {
        public string Profile = "strict_gb"; // strict_gb | standard | fast_draft
        public bool UseGbLayers = true;
        public bool ShowLineweights = true;
        public bool IncludeFrameAndTitleBlock = true;
        public bool IncludeRoughness = true;
        public bool IncludeTolerances = true;
        public bool IncludeTechRequirements = true;
        public bool IncludeBomTable = false;
        public double TextHeight = 3.5;

        public static AcadSpecOptions FromProfile(string profile)
        {
            string p = (profile ?? "strict_gb").ToLowerInvariant();
            if (p == "fast_draft")
            {
                return new AcadSpecOptions
                {
                    Profile = "fast_draft",
                    UseGbLayers = false,
                    ShowLineweights = false,
                    IncludeFrameAndTitleBlock = false,
                    IncludeRoughness = false,
                    IncludeTolerances = false,
                    IncludeTechRequirements = false,
                    IncludeBomTable = false
                };
            }
            if (p == "standard")
            {
                return new AcadSpecOptions
                {
                    Profile = "standard",
                    UseGbLayers = true,
                    ShowLineweights = true,
                    IncludeFrameAndTitleBlock = false,
                    IncludeRoughness = false,
                    IncludeTolerances = true,
                    IncludeTechRequirements = false,
                    IncludeBomTable = false
                };
            }
            return new AcadSpecOptions { Profile = "strict_gb" };
        }
    }

    public class BomRow
    {
        public int Index;
        public string Code;
        public string Name;
        public int Qty;
        public string Material;
        public string Remark;

        public BomRow() { }
        public BomRow(int idx, string code, string name, int qty, string mat, string remark = "")
        {
            Index = idx; Code = code; Name = name; Qty = qty; Material = mat; Remark = remark;
        }
    }

    public class AcadEntitySummary
    {
        public string Handle;
        public string ObjectName;
        public string Layer;
        public string TextOrMeasurement;
        public double[] MinPt;
        public double[] MaxPt;
    }

    public class AcadInspectionReport
    {
        public string DocumentName;
        public string FullPath;
        public int TotalEntities;
        public double MinX;
        public double MinY;
        public double MaxX;
        public double MaxY;
        public double WidthMm;
        public double HeightMm;
        public List<string> Layers = new List<string>();
        public Dictionary<string, int> CountsByType = new Dictionary<string, int>();
        public Dictionary<string, int> CountsByLayer = new Dictionary<string, int>();
        public List<string> Annotations = new List<string>();
        public List<AcadEntitySummary> SampleEntities = new List<AcadEntitySummary>();
        public string PreviewPngPath;
    }

    /// <summary>
    /// 2D Axis-Aligned Bounding Box (AABB) for automatic dimension & annotation collision avoidance.
    /// </summary>
    public struct Rect2D
    {
        public double MinX, MinY, MaxX, MaxY;
        public string Tag;
        public bool IsGeometry;

        public Rect2D(double x1, double y1, double x2, double y2, string tag = "", bool isGeometry = false)
        {
            MinX = Math.Min(x1, x2);
            MinY = Math.Min(y1, y2);
            MaxX = Math.Max(x1, x2);
            MaxY = Math.Max(y1, y2);
            Tag = tag ?? "";
            IsGeometry = isGeometry;
        }

        public double Width { get { return MaxX - MinX; } }
        public double Height { get { return MaxY - MinY; } }

        public Rect2D Inflate(double pad)
        {
            return new Rect2D(MinX - pad, MinY - pad, MaxX + pad, MaxY + pad, Tag, IsGeometry);
        }

        public bool Intersects(Rect2D other)
        {
            return !(MaxX < other.MinX || MinX > other.MaxX || MaxY < other.MinY || MinY > other.MaxY);
        }

        public bool IsInside(Rect2D container)
        {
            return MinX >= container.MinX && MaxX <= container.MaxX &&
                   MinY >= container.MinY && MaxY <= container.MaxY;
        }

        /// <summary>
        /// Liang-Barsky line segment vs AABB intersection test (prevents diagonal leaders from slicing through text boxes).
        /// </summary>
        public bool IntersectsSegment(double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1, dy = y2 - y1;
            double t0 = 0.0, t1 = 1.0;
            double[] p = { -dx, dx, -dy, dy };
            double[] q = { x1 - MinX, MaxX - x1, y1 - MinY, MaxY - y1 };
            for (int i = 0; i < 4; i++)
            {
                if (Math.Abs(p[i]) < 1e-12)
                {
                    if (q[i] < 0.0) return false;
                }
                else
                {
                    double t = q[i] / p[i];
                    if (p[i] < 0.0)
                    {
                        if (t > t1) return false;
                        if (t > t0) t0 = t;
                    }
                    else
                    {
                        if (t < t0) return false;
                        if (t < t1) t1 = t;
                    }
                }
            }
            return t0 <= t1;
        }
    }

    /// <summary>
    /// v3.1 AABB Spatial Obstacle Tracker & Smart Anti-Overlap Annotation Placer.
    /// Automatically pushes crowded dimensions, leader notes (including diagonal leader-line clearance), and GD&T frames outward to clean zero-collision tiers!
    /// </summary>
    public class AcadLayoutEngine
    {
        private readonly List<Rect2D> _obstacles = new List<Rect2D>();
        private Rect2D _sheetSafeArea = new Rect2D(-1e6, -1e6, 1e6, 1e6, "Unlimited");
        public int AutoRelocatedCount { get; private set; }
        public int TotalPlacedSmartAnnotations { get; private set; }

        public void Reset()
        {
            _obstacles.Clear();
            _sheetSafeArea = new Rect2D(-1e6, -1e6, 1e6, 1e6, "Unlimited");
            AutoRelocatedCount = 0;
            TotalPlacedSmartAnnotations = 0;
        }

        public void SetSheetBounds(double innerMinX, double innerMinY, double innerMaxX, double innerMaxY, double margin = 3.0)
        {
            _sheetSafeArea = new Rect2D(innerMinX + margin, innerMinY + margin, innerMaxX - margin, innerMaxY - margin, "SheetSafeArea");
        }

        public void RegisterObstacle(double x1, double y1, double x2, double y2, string tag = "Obstacle", double pad = 1.0, bool isGeometry = false)
        {
            _obstacles.Add(new Rect2D(x1, y1, x2, y2, tag, isGeometry).Inflate(pad));
        }

        public bool HasCollision(Rect2D candidate, double clearance = 1.2)
        {
            Rect2D test = candidate.Inflate(clearance);
            if (!candidate.IsInside(_sheetSafeArea)) return true;
            for (int i = 0; i < _obstacles.Count; i++)
            {
                if (test.Intersects(_obstacles[i])) return true;
            }
            return false;
        }

        /// <summary>
        /// Checks whether a leader segment slices through any non-geometry annotation/text/titleblock obstacle.
        /// Starts slightly past (x1, y1) so features adjacent to the tip do not cause false positives.
        /// </summary>
        public bool HasLeaderSegmentCollision(double x1, double y1, double x2, double y2, double pad = 0.5)
        {
            double sx = x1 + 0.12 * (x2 - x1);
            double sy = y1 + 0.12 * (y2 - y1);
            for (int i = 0; i < _obstacles.Count; i++)
            {
                if (_obstacles[i].IsGeometry) continue;
                if (_obstacles[i].Inflate(pad).IntersectsSegment(sx, sy, x2, y2)) return true;
            }
            return false;
        }

        public void RecordSmartPlacement(Rect2D box, bool wasShifted)
        {
            _obstacles.Add(box);
            TotalPlacedSmartAnnotations++;
            if (wasShifted) AutoRelocatedCount++;
        }

        public string GetSummary()
        {
            return string.Format("SmartLayout(obstacles={0}, placed={1}, autoShifted={2})",
                _obstacles.Count, TotalPlacedSmartAnnotations, AutoRelocatedCount);
        }

        public static double EstimateTextWidth(string rawText, double textHeight = 3.5)
        {
            if (string.IsNullOrEmpty(rawText)) return textHeight * 2.5;
            // Strip AutoCAD MText stacked tolerance control codes while accounting for stacked deviation width
            string clean = rawText.Replace("%%c", "Φ").Replace("%%d", "°").Replace("%%p", "±");
            double extraStackW = 0.0;
            int stackIdx = clean.IndexOf("\\S", StringComparison.Ordinal);
            if (stackIdx >= 0)
            {
                extraStackW = textHeight * 2.8;
                int braceStart = clean.IndexOf('{');
                if (braceStart >= 0) clean = clean.Substring(0, braceStart);
            }
            double w = 0.0;
            foreach (char ch in clean)
            {
                w += (ch > 127) ? (textHeight * 1.02) : (textHeight * 0.68);
            }
            return Math.Max(textHeight * 2.0, w + extraStackW);
        }
    }
    #endregion

    /// <summary>
    /// Brand-new AutoCAD 2D Live Drafting Core Library:
    /// Connects directly to running AutoCAD (e.g. AutoCAD 2026) via dynamic COM/ActiveX,
    /// manages GB/T 4457.4 layers & lineweights, TrueType Chinese styles (zero '???' garbling),
    /// precision geometry, associative hatching, stacked dimensional tolerances, GD&T frames,
    /// GB/T 131 surface roughness symbols, A0-A4 drawing frames, title blocks, assembly BOMs,
    /// DWG reverse-engineering inspection, and high-res vector-to-PNG closed-loop visual review.
    /// </summary>
    public static class AcadCore
    {
        /// <summary>
        /// Portable default output directory: respects ACAD_AI_OUTPUT_DIR env var, otherwise defaults to current user's Desktop\CAD.
        /// </summary>
        public static string DefaultOutputDir
        {
            get
            {
                string envDir = Environment.GetEnvironmentVariable("ACAD_AI_OUTPUT_DIR");
                if (!string.IsNullOrEmpty(envDir)) return envDir;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "CAD");
            }
        }
        public static readonly AcadLayoutEngine Layout = new AcadLayoutEngine();

        // Standard GB Layer Names
        public const string LayerVisible = "01_粗实线";
        public const string LayerThin = "02_细实线";
        public const string LayerHidden = "03_虚线";
        public const string LayerCenter = "04_中心线";
        public const string LayerHatch = "05_剖面线";
        public const string LayerDim = "06_尺寸标注";
        public const string LayerSymbol = "07_公差与符号";
        public const string LayerFrame = "08_图框与文字";

        public static string EnsureDefaultOutputDir()
        {
            if (!Directory.Exists(DefaultOutputDir)) Directory.CreateDirectory(DefaultOutputDir);
            return DefaultOutputDir;
        }

        public static string ResolveOutputPath(string pathOrFileName, string defaultExt = ".dwg")
        {
            EnsureDefaultOutputDir();
            if (string.IsNullOrEmpty(pathOrFileName))
            {
                return Path.Combine(DefaultOutputDir, "Drawing_" + DateTime.Now.ToString("HHmmss") + defaultExt);
            }
            if (!Path.IsPathRooted(pathOrFileName) &&
                pathOrFileName.IndexOf('\\') < 0 && pathOrFileName.IndexOf('/') < 0)
            {
                return Path.Combine(DefaultOutputDir, pathOrFileName);
            }
            return Path.GetFullPath(pathOrFileName);
        }

        public static double[] Pt(double x, double y, double z = 0.0)
        {
            return new double[] { x, y, z };
        }

        public static double DEG(double deg)
        {
            return deg * Math.PI / 180.0;
        }

        #region Win32 Foreground Activation & Zombie Process Filtering
        private const int SW_SHOWMAXIMIZED = 3;
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private static HashSet<int> FilterWindowedAcadProcesses(out bool canSeeDesktopHandles)
        {
            var validWindowedPids = new HashSet<int>();
            canSeeDesktopHandles = false;
            try
            {
                foreach (var exp in System.Diagnostics.Process.GetProcessesByName("explorer"))
                {
                    if (exp.MainWindowHandle != IntPtr.Zero) { canSeeDesktopHandles = true; break; }
                }
                var procs = System.Diagnostics.Process.GetProcessesByName("acad");
                foreach (var p in procs)
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        canSeeDesktopHandles = true;
                        validWindowedPids.Add(p.Id);
                    }
                }
                // Safe mode: NEVER kill unrelated headless acad.exe processes; simply refuse to attach to them!
            }
            catch { }
            return validWindowedPids;
        }

        private static IntPtr ResolveAcadMainWindowHandle(dynamic app)
        {
            if (app == null) return IntPtr.Zero;
            try
            {
                long hw = Convert.ToInt64(app.HWND);
                if (hw != 0)
                {
                    IntPtr ptr = new IntPtr(hw);
                    uint pid = 0;
                    GetWindowThreadProcessId(ptr, out pid);
                    if (pid != 0)
                    {
                        var proc = System.Diagnostics.Process.GetProcessById((int)pid);
                        proc.Refresh();
                        if (proc.MainWindowHandle != IntPtr.Zero) return proc.MainWindowHandle;
                    }
                    return ptr;
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private static bool HasValidMainWindow(dynamic app)
        {
            try
            {
                long hw = Convert.ToInt64(app.HWND);
                if (hw == 0) return false;
                uint pid = 0;
                GetWindowThreadProcessId(new IntPtr(hw), out pid);
                if (pid == 0) return false;
                var proc = System.Diagnostics.Process.GetProcessById((int)pid);
                proc.Refresh();
                return proc.MainWindowHandle != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        private static void ActivateWindowToFront(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int cmd = (IsZoomed(hwnd) && !IsIconic(hwnd)) ? SW_SHOWMAXIMIZED : SW_RESTORE;
                ShowWindow(hwnd, cmd);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            catch { }
        }
        #endregion

        #region Connection, Foreground Visualization & Document Management
        public static dynamic ConnectOrStart(out bool startedNew)
        {
            AcadComFilter.Register();
            EnsureDefaultOutputDir();
            startedNew = false;

            // 1. Filter out headless background zombies (MainWindowHandle == IntPtr.Zero / Visible == false) without killing them
            bool canSeeHandles;
            HashSet<int> windowedPids = FilterWindowedAcadProcesses(out canSeeHandles);
            if (!canSeeHandles || windowedPids.Count > 0)
            {
                string[] progIds = new string[] { "AutoCAD.Application", "AutoCAD.Application.25", "AutoCAD.Application.25.1", "AutoCAD.Application.24" };
                foreach (string pid in progIds)
                {
                    try
                    {
                        object active = Marshal.GetActiveObject(pid);
                        if (active != null)
                        {
                            dynamic app = active;
                            bool isVisible = false;
                            try { isVisible = (bool)app.Visible; } catch { }
                            IntPtr hwnd = ResolveAcadMainWindowHandle(app);
                            if (isVisible && hwnd != IntPtr.Zero && (!canSeeHandles || HasValidMainWindow(app)))
                            {
                                EnforceForegroundVisible(app);
                                return app;
                            }
                            // Refuse to attach to headless zombie!
                        }
                    }
                    catch { }
                }
            }

            // 2. No valid windowed instance attached -> spawn visible foreground AutoCAD
            Type t = Type.GetTypeFromProgID("AutoCAD.Application");
            if (t == null) throw new InvalidOperationException("AutoCAD ProgID (AutoCAD.Application) is not registered on this PC.");
            dynamic newApp = Activator.CreateInstance(t);
            startedNew = true;
            EnforceForegroundVisible(newApp);
            // Wait briefly for AutoCAD document manager & visible main window readiness
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    int cnt = (int)newApp.Documents.Count;
                    if (cnt >= 0 && HasValidMainWindow(newApp)) break;
                }
                catch { }
                Thread.Sleep(250);
            }
            EnforceForegroundVisible(newApp);
            return newApp;
        }

        // Backward-compatible overload: ALWAYS enforces foreground Visible=true & UserControl=true!
        public static dynamic ConnectOrStart(bool allowStart, bool visible, out bool startedNew)
        {
            return ConnectOrStart(out startedNew);
        }

        public static void EnforceForegroundVisible(dynamic app)
        {
            if (app == null) return;
            try { app.Visible = true; } catch { }
            try { app.UserControl = true; } catch { }
            try
            {
                if ((int)app.WindowState == 2) app.WindowState = 3;
            }
            catch { }
            IntPtr hwnd = ResolveAcadMainWindowHandle(app);
            if (hwnd != IntPtr.Zero) ActivateWindowToFront(hwnd);
        }

        /// <summary>
        /// Forces immediate real-time viewport update (Update / ZoomExtents / Regen) and yields briefly (Thread.Sleep(60))
        /// so the Windows UI pump renders every drafting frame smoothly on screen!
        /// </summary>
        public static void LiveRefresh(dynamic doc, bool zoomExtents = false, bool regen = false)
        {
            if (doc == null) return;
            if (regen)
            {
                try { doc.Regen(1); } catch { } // acAllViewports = 1
            }
            if (zoomExtents)
            {
                try { doc.Application.ZoomExtents(); } catch { }
            }
            try { doc.Application.Update(); } catch { }
            Thread.Sleep(60);
        }

        public static dynamic EnsureActiveDocument(dynamic app)
        {
            try
            {
                if ((int)app.Documents.Count > 0)
                {
                    return app.ActiveDocument;
                }
            }
            catch { }
            return app.Documents.Add("acadiso.dwt");
        }

        public static dynamic NewDrawing(dynamic app, AcadSpecOptions spec = null)
        {
            Layout.Reset();
            dynamic doc = null;
            try
            {
                doc = app.Documents.Add("acadiso.dwt");
            }
            catch
            {
                doc = app.Documents.Add("");
            }
            InitDrawingEnvironment(doc, spec ?? new AcadSpecOptions());
            return doc;
        }

        public static dynamic OpenDrawing(dynamic app, string dwgPath)
        {
            EnforceForegroundVisible(app);
            string full = ResolveOutputPath(dwgPath);
            if (!File.Exists(full) && File.Exists(Path.GetFullPath(dwgPath))) full = Path.GetFullPath(dwgPath);
            if (!File.Exists(full)) throw new FileNotFoundException("DWG/DXF file not found: " + full);
            dynamic doc = app.Documents.Open(full, false);
            LiveRefresh(doc, true, true);
            return doc;
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_KEYDOWN = 0x0100;
        private const int VK_ESCAPE = 0x1B;

        private delegate bool EnumWinProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWinProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        /// <summary>
        /// Uses pure Win32 (zero COM calls!) to dismiss any modal #32770 popup or active command on AutoCAD before COM calls run.
        /// </summary>
        public static void EnsureQuiescent(dynamic app = null)
        {
            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("acad"))
                {
                    uint targetPid = (uint)p.Id;
                    EnumWindows((hWnd, lParam) => {
                        uint pid;
                        GetWindowThreadProcessId(hWnd, out pid);
                        if (pid == targetPid)
                        {
                            var cls = new System.Text.StringBuilder(128);
                            GetClassName(hWnd, cls, 128);
                            string c = cls.ToString();
                            if (c == "#32770")
                            {
                                PostMessage(hWnd, WM_KEYDOWN, new IntPtr(VK_ESCAPE), IntPtr.Zero);
                            }
                            else if (c.IndexOf("AfxMDIFrame", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                PostMessage(hWnd, WM_KEYDOWN, new IntPtr(VK_ESCAPE), IntPtr.Zero);
                            }
                        }
                        return true;
                    }, IntPtr.Zero);
                }
                Thread.Sleep(60);
            }
            catch { }
        }

        public static void ClearModelSpace(dynamic doc)
        {
            EnsureQuiescent(doc.Application);
            dynamic ms = doc.ModelSpace;
            // Pass 1: detach associative hatches first to avoid AutoCAD associative-boundary rebuild hangs
            for (int i = (int)ms.Count - 1; i >= 0; i--)
            {
                try
                {
                    dynamic ent = ms.Item(i);
                    if (Convert.ToString(ent.ObjectName).IndexOf("Hatch", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        try { ent.Associative = false; } catch { }
                        ent.Delete();
                    }
                }
                catch { }
            }
            // Pass 2: delete remaining geometry
            for (int i = (int)ms.Count - 1; i >= 0; i--)
            {
                try { ms.Item(i).Delete(); } catch { }
            }
            LiveRefresh(doc, false, true);
        }

        public static void SaveDrawing(dynamic doc, string savePath)
        {
            string full = ResolveOutputPath(savePath, ".dwg");
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            LiveRefresh(doc, true, true);

            try
            {
                string curFull = Convert.ToString(doc.FullName);
                if (!string.IsNullOrEmpty(curFull) && string.Equals(Path.GetFullPath(curFull), full, StringComparison.OrdinalIgnoreCase))
                {
                    doc.Save();
                    return;
                }
                dynamic app = doc.Application;
                for (int i = (int)app.Documents.Count - 1; i >= 0; i--)
                {
                    dynamic other = app.Documents.Item(i);
                    string ofn = Convert.ToString(other.FullName);
                    if (!string.IsNullOrEmpty(ofn) && string.Equals(Path.GetFullPath(ofn), full, StringComparison.OrdinalIgnoreCase))
                    {
                        other.Close(false);
                    }
                }
            }
            catch { }

            if (File.Exists(full))
            {
                try { File.Delete(full); } catch { }
            }
            doc.SaveAs(full);
        }
        #endregion

        #region GB/T 4457.4 Layers, Linetypes, Chinese Font Style & Mechanical DimStyle
        public static void InitDrawingEnvironment(dynamic doc, AcadSpecOptions spec = null)
        {
            if (spec == null) spec = new AcadSpecOptions();

            // 1. Metric units & visual lineweights
            SafeSetVar(doc, "MEASUREMENT", 1); // Metric (ISO)
            SafeSetVar(doc, "LTSCALE", 1.0);
            SafeSetVar(doc, "LWDISPLAY", spec.ShowLineweights ? 1 : 0);

            // 2. Load ISO dashed & center linetypes
            string centerLt = EnsureLinetype(doc, new string[] { "CENTER2", "CENTER", "ACAD_ISO08W100" });
            string hiddenLt = EnsureLinetype(doc, new string[] { "HIDDEN2", "HIDDEN", "ACAD_ISO02W100" });

            // 3. Configure GB layers (ACI Colors: 7=White/Black, 1=Red, 3=Green, 4=Cyan, 6=Magenta, 8=Gray)
            if (spec.UseGbLayers)
            {
                EnsureLayer(doc, LayerVisible, 7, "Continuous", 50); // 0.50 mm thick solid
                EnsureLayer(doc, LayerThin, 7, "Continuous", 25);    // 0.25 mm thin solid
                EnsureLayer(doc, LayerHidden, 6, hiddenLt, 25);      // 0.25 mm dashed
                EnsureLayer(doc, LayerCenter, 1, centerLt, 25);      // 0.25 mm red center-dot
                EnsureLayer(doc, LayerHatch, 8, "Continuous", 18);   // 0.18 mm gray hatch
                EnsureLayer(doc, LayerDim, 3, "Continuous", 25);     // 0.25 mm green dimensions
                EnsureLayer(doc, LayerSymbol, 4, "Continuous", 25);  // 0.25 mm cyan roughness/GD&T
                EnsureLayer(doc, LayerFrame, 7, "Continuous", 35);   // 0.35 mm frame/text
                doc.ActiveLayer = doc.Layers.Item(LayerVisible);
            }

            // 4. Configure TrueType Chinese TextStyle "GB_TEXT" (Prevents '???' missing SHX bigfont issues)
            dynamic textStyles = doc.TextStyles;
            dynamic gbStyle = null;
            try { gbStyle = textStyles.Item("GB_TEXT"); }
            catch { gbStyle = textStyles.Add("GB_TEXT"); }
            try
            {
                // PitchAndFamily 34 = Variable + Swiss, CharSet 134 = GB2312_CHARSET
                gbStyle.SetFont("Microsoft YaHei", false, false, 134, 34);
                gbStyle.Width = 0.85; // Slightly condensed like GB engineering lettering (仿工程字高宽比)
            }
            catch { }
            doc.ActiveTextStyle = gbStyle;

            // 5. Configure GB Mechanical Dimension Settings via system variables & save to DimStyle "GB_DIM"
            SafeSetVar(doc, "DIMTXT", spec.TextHeight); // 3.5 mm standard text height
            SafeSetVar(doc, "DIMASZ", 3.0);             // 3.0 mm arrow size
            SafeSetVar(doc, "DIMEXE", 1.5);             // Extension above dim line
            SafeSetVar(doc, "DIMEXO", 1.0);             // Offset from origin
            SafeSetVar(doc, "DIMGAP", 0.8);             // Text gap above dim line
            SafeSetVar(doc, "DIMTAD", 1);               // Text placed above dimension line (GB standard)
            SafeSetVar(doc, "DIMTIH", 0);               // Inside horizontal = Off (Align with dim line)
            SafeSetVar(doc, "DIMTOH", 0);               // Outside horizontal = Off (Align with dim line)
            SafeSetVar(doc, "DIMDEC", 2);               // Up to 2 decimals
            SafeSetVar(doc, "DIMZIN", 8);               // Suppress trailing zeros (e.g. 50.00 -> 50, 12.50 -> 12.5)
            SafeSetVar(doc, "DIMLFAC", 1.0);
            try { doc.SetVariable("DIMTXSTY", "GB_TEXT"); } catch { }

            dynamic dimStyles = doc.DimStyles;
            dynamic gbDim = null;
            try { gbDim = dimStyles.Item("GB_DIM"); }
            catch { gbDim = dimStyles.Add("GB_DIM"); }
            try
            {
                gbDim.CopyFrom(doc);
                doc.ActiveDimStyle = gbDim;
            }
            catch { }
        }

        public static void SafeSetVar(dynamic doc, string name, object val)
        {
            try { doc.SetVariable(name, val); } catch { }
        }

        private static string EnsureLinetype(dynamic doc, string[] candidates)
        {
            foreach (string lt in candidates)
            {
                try
                {
                    object existing = doc.Linetypes.Item(lt);
                    if (existing != null) return lt;
                }
                catch
                {
                    try
                    {
                        doc.Linetypes.Load(lt, "acadiso.lin");
                        return lt;
                    }
                    catch
                    {
                        try
                        {
                            doc.Linetypes.Load(lt, "acad.lin");
                            return lt;
                        }
                        catch { }
                    }
                }
            }
            return "Continuous";
        }

        public static dynamic EnsureLayer(dynamic doc, string name, int aciColor, string linetype, int lineweightHundredthsMm)
        {
            dynamic layer = null;
            try { layer = doc.Layers.Item(name); }
            catch { layer = doc.Layers.Add(name); }
            try { layer.color = aciColor; } catch { }
            try { layer.Linetype = linetype; } catch { }
            try { layer.Lineweight = lineweightHundredthsMm; } catch { }
            return layer;
        }

        private static void AssignLayer(dynamic entity, dynamic doc, string layerName)
        {
            if (entity == null) return;
            if (!string.IsNullOrEmpty(layerName))
            {
                try
                {
                    object lyr = doc.Layers.Item(layerName);
                    if (lyr != null) entity.Layer = layerName;
                }
                catch { }
            }
            try { entity.Update(); } catch { }
        }
        #endregion

        #region Precision 2D Geometry & Section Hatching Primitives
        public static dynamic AddLine(dynamic doc, double x1, double y1, double x2, double y2, string layer = LayerVisible)
        {
            dynamic ent = doc.ModelSpace.AddLine(Pt(x1, y1), Pt(x2, y2));
            AssignLayer(ent, doc, layer);
            return ent;
        }

        public static dynamic AddCircle(dynamic doc, double cx, double cy, double radius, string layer = LayerVisible)
        {
            dynamic ent = doc.ModelSpace.AddCircle(Pt(cx, cy), radius);
            AssignLayer(ent, doc, layer);
            return ent;
        }

        public static dynamic AddArcDeg(dynamic doc, double cx, double cy, double radius, double startAngleDeg, double endAngleDeg, string layer = LayerVisible)
        {
            dynamic ent = doc.ModelSpace.AddArc(Pt(cx, cy), radius, DEG(startAngleDeg), DEG(endAngleDeg));
            AssignLayer(ent, doc, layer);
            return ent;
        }

        /// <summary>
        /// Creates a 2D Lightweight Polyline from flat [x0, y0, x1, y1, ...] coordinate pairs.
        /// </summary>
        public static dynamic AddPolyline(dynamic doc, bool closed, string layer, params double[] xyPairs)
        {
            if (xyPairs == null || xyPairs.Length < 4 || xyPairs.Length % 2 != 0)
                throw new ArgumentException("AddPolyline requires an even number of X,Y coordinates (at least 2 points).");
            dynamic pl = doc.ModelSpace.AddLightWeightPolyline(xyPairs);
            pl.Closed = closed;
            AssignLayer(pl, doc, layer);
            return pl;
        }

        public static dynamic AddRect(dynamic doc, double x1, double y1, double x2, double y2, string layer = LayerVisible)
        {
            return AddPolyline(doc, true, layer, x1, y1, x2, y1, x2, y2, x1, y2);
        }

        public static dynamic AddRegularPolygon(dynamic doc, double cx, double cy, double circumRadius, int sides, double startAngleDeg = 90.0, string layer = LayerVisible)
        {
            double[] pts = new double[sides * 2];
            for (int i = 0; i < sides; i++)
            {
                double ang = DEG(startAngleDeg + 360.0 * i / sides);
                pts[i * 2] = cx + circumRadius * Math.Cos(ang);
                pts[i * 2 + 1] = cy + circumRadius * Math.Sin(ang);
            }
            return AddPolyline(doc, true, layer, pts);
        }

        /// <summary>
        /// Draws a GB centerline extending 'overshoot' mm past both endpoints on LayerCenter.
        /// </summary>
        public static dynamic AddCenterLine(dynamic doc, double x1, double y1, double x2, double y2, double overshoot = 4.0)
        {
            double dx = x2 - x1, dy = y2 - y1;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return null;
            double ux = dx / len, uy = dy / len;
            return AddLine(doc, x1 - ux * overshoot, y1 - uy * overshoot, x2 + ux * overshoot, y2 + uy * overshoot, LayerCenter);
        }

        /// <summary>
        /// Draws orthogonal GB center crosshairs for a circle/hole of given radius.
        /// </summary>
        public static void AddCenterCross(dynamic doc, double cx, double cy, double radius, double overshoot = 3.5)
        {
            double r = radius + overshoot;
            AddLine(doc, cx - r, cy, cx + r, cy, LayerCenter);
            AddLine(doc, cx, cy - r, cx, cy + r, LayerCenter);
        }

        /// <summary>
        /// Adds associative GB section hatching (e.g. ANSI31 45-deg metal hatch) to closed outer boundary and optional inner island holes.
        /// </summary>
        public static dynamic AddSectionHatch(dynamic doc, object outerLoopEntity, object[] innerIslandEntities = null, string patternName = "ANSI31", double scale = 1.0, double angleDeg = 0.0)
        {
            // PatternType 0 = acHatchPatternTypePreDefined; cast to AcadHatch so AcadEntity[] marshals as SAFEARRAY(IDispatch*)
            AcadHatch hatch = (AcadHatch)doc.ModelSpace.AddHatch(0, patternName, true);
            AssignLayer(hatch, doc, LayerHatch);
            hatch.PatternScale = scale;
            hatch.PatternAngle = DEG(angleDeg);
            hatch.AppendOuterLoop(new AcadEntity[] { (AcadEntity)outerLoopEntity });
            if (innerIslandEntities != null)
            {
                foreach (object inner in innerIslandEntities)
                {
                    if (inner != null) hatch.AppendInnerLoop(new AcadEntity[] { (AcadEntity)inner });
                }
            }
            hatch.Evaluate();
            try { hatch.Update(); } catch { }
            LiveRefresh(doc, false, false);
            return hatch;
        }
        #endregion

        #region Engineering Annotations: Dimensions, Stacked Tolerances, GD&T, Roughness & Tech Notes
        /// <summary>
        /// Formats GB stacked upper/lower deviations in AutoCAD MText format, e.g. FormatTolerance("%%c40H7", "+0.025", "0")
        /// </summary>
        public static string FormatTolerance(string baseText, string upperDev, string lowerDev)
        {
            return string.Format("{0}{{\\H0.65x;\\S{1}^{2};}}", baseText, upperDev, lowerDev);
        }

        public static dynamic AddLinearDim(dynamic doc, double x1, double y1, double x2, double y2, double textX, double textY, double rotationDeg = 0.0, string textOverride = null)
        {
            return AddLinearDimCore(doc, x1, y1, x2, y2, textX, textY, rotationDeg, textOverride, true);
        }

        private static dynamic AddLinearDimCore(dynamic doc, double x1, double y1, double x2, double y2, double textX, double textY, double rotationDeg, string textOverride, bool registerObstacle)
        {
            dynamic dim = doc.ModelSpace.AddDimRotated(Pt(x1, y1), Pt(x2, y2), Pt(textX, textY), DEG(rotationDeg));
            if (!string.IsNullOrEmpty(textOverride)) dim.TextOverride = textOverride;
            AssignLayer(dim, doc, LayerDim);
            if (registerObstacle)
            {
                bool isVert = Math.Abs(Math.Sin(DEG(rotationDeg))) > 0.7;
                double w = AcadLayoutEngine.EstimateTextWidth(string.IsNullOrEmpty(textOverride) ? "88.8" : textOverride, 3.5);
                if (isVert) Layout.RegisterObstacle(textX - 4.5, textY - 0.5 * w, textX + 2.0, textY + 0.5 * w, "DimLinear", 1.0, false);
                else Layout.RegisterObstacle(textX - 0.5 * w, textY - 1.5, textX + 0.5 * w, textY + 4.5, "DimLinear", 1.0, false);
            }
            LiveRefresh(doc, false, false);
            return dim;
        }

        public static dynamic AddAlignedDim(dynamic doc, double x1, double y1, double x2, double y2, double textX, double textY, string textOverride = null)
        {
            dynamic dim = doc.ModelSpace.AddDimAligned(Pt(x1, y1), Pt(x2, y2), Pt(textX, textY));
            if (!string.IsNullOrEmpty(textOverride)) dim.TextOverride = textOverride;
            AssignLayer(dim, doc, LayerDim);
            Layout.RegisterObstacle(textX - 8.0, textY - 4.0, textX + 8.0, textY + 4.0, "DimAligned", 1.0, false);
            LiveRefresh(doc, false, false);
            return dim;
        }

        public static dynamic AddDiameterDim(dynamic doc, double cx, double cy, double radius, double angleDeg, double leaderLen = 12.0, string textOverride = null)
        {
            double rad = DEG(angleDeg);
            double px = cx + radius * Math.Cos(rad);
            double py = cy + radius * Math.Sin(rad);
            double ox = cx - radius * Math.Cos(rad);
            double oy = cy - radius * Math.Sin(rad);
            dynamic dim = doc.ModelSpace.AddDimDiametric(Pt(px, py), Pt(ox, oy), leaderLen);
            if (!string.IsNullOrEmpty(textOverride)) dim.TextOverride = textOverride;
            AssignLayer(dim, doc, LayerDim);
            double lx = px + leaderLen * Math.Cos(rad);
            double ly = py + leaderLen * Math.Sin(rad);
            double tw = AcadLayoutEngine.EstimateTextWidth(string.IsNullOrEmpty(textOverride) ? ("Φ" + Math.Round(radius * 2, 1)) : textOverride, 3.5);
            Layout.RegisterObstacle(lx - 0.5 * tw, ly - 3.5, lx + 0.5 * tw, ly + 4.0, "DimDia", 1.0, false);
            LiveRefresh(doc, false, false);
            return dim;
        }

        public static dynamic AddRadiusDim(dynamic doc, double cx, double cy, double radius, double angleDeg, double leaderLen = 10.0, string textOverride = null)
        {
            double rad = DEG(angleDeg);
            double px = cx + radius * Math.Cos(rad);
            double py = cy + radius * Math.Sin(rad);
            dynamic dim = doc.ModelSpace.AddDimRadial(Pt(cx, cy), Pt(px, py), leaderLen);
            if (!string.IsNullOrEmpty(textOverride)) dim.TextOverride = textOverride;
            AssignLayer(dim, doc, LayerDim);
            double lx = px + leaderLen * Math.Cos(rad);
            double ly = py + leaderLen * Math.Sin(rad);
            double tw = AcadLayoutEngine.EstimateTextWidth(string.IsNullOrEmpty(textOverride) ? ("R" + Math.Round(radius, 1)) : textOverride, 3.5);
            Layout.RegisterObstacle(lx - 0.5 * tw, ly - 3.5, lx + 0.5 * tw, ly + 4.0, "DimRad", 1.0, false);
            LiveRefresh(doc, false, false);
            return dim;
        }

        public static dynamic AddAngularDim(dynamic doc, double vx, double vy, double p1x, double p1y, double p2x, double p2y, double textX, double textY, string textOverride = null)
        {
            dynamic dim = doc.ModelSpace.AddDimAngular(Pt(vx, vy), Pt(p1x, p1y), Pt(p2x, p2y), Pt(textX, textY));
            if (!string.IsNullOrEmpty(textOverride)) dim.TextOverride = textOverride;
            AssignLayer(dim, doc, LayerDim);
            LiveRefresh(doc, false, false);
            return dim;
        }

        /// <summary>
        /// Draws a crisp GB mechanical filled-arrow leader line (3.0 x 1.0 mm arrow at tip -> elbow -> optional horizontal landing shelf).
        /// Never fails with COM AddLeader null-annotation marshaling issues.
        /// </summary>
        public static void AddArrowLeader(dynamic doc, double tipX, double tipY, double elbowX, double elbowY, double? shelfEndX = null, string layer = LayerDim)
        {
            double dx = elbowX - tipX, dy = elbowY - tipY;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len > 1e-6)
            {
                double ux = dx / len, uy = dy / len;
                double px = -uy, py = ux;
                double arrowLen = Math.Min(3.0, len * 0.45);
                double arrowHalfW = arrowLen * 0.18;
                double bx = tipX + ux * arrowLen, by = tipY + uy * arrowLen;
                dynamic arrowTri = AddPolyline(doc, true, layer,
                    tipX, tipY,
                    bx + px * arrowHalfW, by + py * arrowHalfW,
                    bx - px * arrowHalfW, by - py * arrowHalfW);
                try { AddSectionHatch(doc, arrowTri, null, "SOLID", 1.0, 0.0); } catch { }
            }

            if (shelfEndX.HasValue)
            {
                AddPolyline(doc, false, layer, tipX, tipY, elbowX, elbowY, shelfEndX.Value, elbowY);
            }
            else
            {
                AddLine(doc, tipX, tipY, elbowX, elbowY, layer);
            }
        }

        /// <summary>
        /// Draws a leader note (e.g. chamfer "2×45°" or hole note "4-Φ10") with GB filled arrow and horizontal landing shelf.
        /// </summary>
        public static void AddLeaderNote(dynamic doc, double tipX, double tipY, double shelfStartX, double shelfY, string noteText, double shelfWidth = 14.0)
        {
            double dir = (shelfStartX >= tipX) ? 1.0 : -1.0;
            double shelfEndX = shelfStartX + dir * shelfWidth;
            AddArrowLeader(doc, tipX, tipY, shelfStartX, shelfY, shelfEndX, LayerDim);

            double tx = (dir > 0) ? shelfStartX + 1.0 : shelfEndX + 1.0;
            dynamic txt = doc.ModelSpace.AddText(noteText, Pt(tx, shelfY + 1.2), 3.5);
            AssignLayer(txt, doc, LayerDim);
        }

        /// <summary>
        /// Draws GB/T 131 Surface Roughness symbol (e.g. Ra 1.6, Ra 3.2, 6.3) attached at (x, y),
        /// pointing inward against the surface's outward normal angle (0=Right, 90=Top, 180=Left, 270=Bottom).
        /// </summary>
        public static void AddSurfaceRoughness(dynamic doc, double x, double y, double outwardNormalDeg, string raValueText, bool materialRemoval = true, double h1 = 4.5)
        {
            // In local coordinates where surface lies along X axis and outward normal points +Y (90 deg):
            // Tip at (0,0); left leg to (-h1*tan30, h1); right long leg to (2.0*h1*tan30, 2.0*h1); horizontal bar closes triangle at height h1 if materialRemoval=true
            double rotRad = DEG(outwardNormalDeg - 90.0);
            double cosA = Math.Cos(rotRad), sinA = Math.Sin(rotRad);
            Func<double, double, double[]> tf = (lx, ly) => new double[] {
                x + lx * cosA - ly * sinA,
                y + lx * sinA + ly * cosA
            };

            double s30 = 0.57735027; // tan(30 deg)
            double[] pTip = tf(0, 0);
            double[] pLeft = tf(-h1 * s30, h1);
            double[] pRightMid = tf(h1 * s30, h1);
            double[] pRightTop = tf(2.1 * h1 * s30, 2.1 * h1);

            AddPolyline(doc, false, LayerSymbol, pLeft[0], pLeft[1], pTip[0], pTip[1], pRightTop[0], pRightTop[1]);
            if (materialRemoval)
            {
                AddLine(doc, pLeft[0], pLeft[1], pRightMid[0], pRightMid[1], LayerSymbol);
            }

            // Place roughness value centered cleanly above the horizontal bar (zero collision at any rotation angle!)
            double[] pText = tf(-0.1 * h1, h1 + 2.3);
            dynamic txt = AddCenteredText(doc, raValueText, pText[0], pText[1], 2.8, LayerSymbol);
            double textAngleDeg = outwardNormalDeg - 90.0;
            while (textAngleDeg <= -180) textAngleDeg += 360;
            while (textAngleDeg > 180) textAngleDeg -= 360;
            if (textAngleDeg > 90 || textAngleDeg <= -90) textAngleDeg += 180;
            try
            {
                txt.Rotation = DEG(textAngleDeg);
                txt.TextAlignmentPoint = Pt(pText[0], pText[1]);
            }
            catch { }

            // Register full surface roughness symbol + text bounding box into v3.1 Layout obstacle pool
            double rMinX = Math.Min(Math.Min(pTip[0], pLeft[0]), Math.Min(pRightTop[0], pText[0] - 3.5));
            double rMaxX = Math.Max(Math.Max(pTip[0], pLeft[0]), Math.Max(pRightTop[0], pText[0] + 3.5));
            double rMinY = Math.Min(Math.Min(pTip[1], pLeft[1]), Math.Min(pRightTop[1], pText[1] - 2.5));
            double rMaxY = Math.Max(Math.Max(pTip[1], pLeft[1]), Math.Max(pRightTop[1], pText[1] + 2.5));
            Layout.RegisterObstacle(rMinX, rMinY, rMaxX, rMaxY, "Roughness:" + raValueText, 0.8, false);
        }

        /// <summary>
        /// Draws a clean GB Geometric Tolerance (GD&T) feature control frame with leader arrow to (attachX, attachY).
        /// Supports symbols like "⊥" (perpendicularity), "∥" (parallelism), "◎" (concentricity), "↗" (runout), "—" (straightness), "○" (roundness).
        /// </summary>
        public static void AddGeometricToleranceFrame(dynamic doc, double attachX, double attachY, double frameX, double frameY, string gdtSymbol, string tolValue, string datum = null)
        {
            double h = 7.0;
            double wSym = 7.0;
            double wTol = Math.Max(14.0, tolValue.Length * 2.8 + 4.0);
            double wDat = string.IsNullOrEmpty(datum) ? 0.0 : 7.0;
            double totalW = wSym + wTol + wDat;

            // Leader from attach point to frame side
            double connectX = (frameX >= attachX) ? frameX : (frameX + totalW);
            double connectY = frameY + 0.5 * h;
            AddArrowLeader(doc, attachX, attachY, connectX - ((frameX >= attachX) ? 4.0 : -4.0), connectY, connectX, LayerSymbol);

            // Outer frame & cell dividers
            AddRect(doc, frameX, frameY, frameX + totalW, frameY + h, LayerSymbol);
            AddLine(doc, frameX + wSym, frameY, frameX + wSym, frameY + h, LayerSymbol);
            if (wDat > 0)
            {
                AddLine(doc, frameX + wSym + wTol, frameY, frameX + wSym + wTol, frameY + h, LayerSymbol);
            }

            AddCenteredText(doc, gdtSymbol, frameX + 0.5 * wSym, frameY + 0.5 * h, 3.5, LayerSymbol);
            AddCenteredText(doc, tolValue, frameX + wSym + 0.5 * wTol, frameY + 0.5 * h, 3.2, LayerSymbol);
            if (wDat > 0)
            {
                AddCenteredText(doc, datum, frameX + wSym + wTol + 0.5 * wDat, frameY + 0.5 * h, 3.5, LayerSymbol);
            }
        }

        /// <summary>
        /// Draws a GB Datum Feature Triangle & Box [A] attached to a surface or extension line.
        /// </summary>
        public static void AddDatumSymbol(dynamic doc, double attachX, double attachY, double outwardNormalDeg, string datumLetter, double stemLen = 10.0)
        {
            double rad = DEG(outwardNormalDeg);
            double ux = Math.Cos(rad), uy = Math.Sin(rad);
            double px = -uy, py = ux;

            // Filled datum base triangle on surface
            double triHalf = 2.0, triH = 3.0;
            double bx1 = attachX + px * triHalf, by1 = attachY + py * triHalf;
            double bx2 = attachX - px * triHalf, by2 = attachY - py * triHalf;
            double tx = attachX + ux * triH, ty = attachY + uy * triH;
            dynamic tri = AddPolyline(doc, true, LayerSymbol, bx1, by1, bx2, by2, tx, ty);
            try { AddSectionHatch(doc, tri, null, "SOLID", 1.0, 0.0); } catch { }

            double boxCx = attachX + ux * (stemLen + 3.5);
            double boxCy = attachY + uy * (stemLen + 3.5);
            AddLine(doc, tx, ty, attachX + ux * stemLen, attachY + uy * stemLen, LayerSymbol);
            AddRect(doc, boxCx - 3.5, boxCy - 3.5, boxCx + 3.5, boxCy + 3.5, LayerSymbol);
            AddCenteredText(doc, datumLetter, boxCx, boxCy, 3.5, LayerSymbol);
            Layout.RegisterObstacle(
                Math.Min(attachX, boxCx - 3.5), Math.Min(attachY, boxCy - 3.5),
                Math.Max(attachX, boxCx + 3.5), Math.Max(attachY, boxCy + 3.5),
                "Datum:" + datumLetter, 1.0, false);
        }

        public static dynamic AddCenteredText(dynamic doc, string content, double cx, double cy, double height = 3.5, string layer = LayerFrame)
        {
            dynamic txt = doc.ModelSpace.AddText(content, Pt(cx, cy), height);
            AssignLayer(txt, doc, layer);
            try
            {
                txt.Alignment = 10; // acAlignmentMiddleCenter = 10
                txt.TextAlignmentPoint = Pt(cx, cy);
            }
            catch { }
            return txt;
        }

        public static void AddTechnicalRequirements(dynamic doc, double leftX, double topY, double width, string[] requirements)
        {
            if (requirements == null || requirements.Length == 0) return;
            dynamic title = doc.ModelSpace.AddText("技术要求", Pt(leftX + 4.0, topY), 5.0);
            AssignLayer(title, doc, LayerFrame);

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < requirements.Length; i++)
            {
                if (i > 0) sb.Append("\\P");
                sb.Append(requirements[i]);
            }
            dynamic mtext = doc.ModelSpace.AddMText(Pt(leftX, topY - 4.0), width, sb.ToString());
            mtext.Height = 3.5;
            AssignLayer(mtext, doc, LayerFrame);
            double estH = 8.0 + requirements.Length * 6.5;
            Layout.RegisterObstacle(leftX, topY - estH, leftX + width, topY + 6.0, "TechRequirements", 1.5);
            LiveRefresh(doc, false, false);
        }

        #region v3.0 Smart AABB Anti-Overlap Dimension & Annotation Placement
        /// <summary>
        /// Registers a drawing view's outer contour bounding box so Smart Annotations never overlap part geometry.
        /// </summary>
        public static void RegisterViewBounds(double minX, double minY, double maxX, double maxY, string viewName = "View")
        {
            Layout.RegisterObstacle(minX, minY, maxX, maxY, viewName, 2.0, true);
        }

        /// <summary>
        /// Scans all existing ModelSpace entities (useful when adding annotations to an existing .DWG) and registers their AABBs as obstacles.
        /// </summary>
        public static int ScanExistingObstacles(dynamic doc)
        {
            int count = 0;
            dynamic ms = doc.ModelSpace;
            int total = (int)ms.Count;
            for (int i = 0; i < total; i++)
            {
                try
                {
                    dynamic ent = ms.Item(i);
                    string layer = Convert.ToString(ent.Layer);
                    if (layer == LayerFrame || layer == LayerThin) continue;
                    object oMin, oMax;
                    ent.GetBoundingBox(out oMin, out oMax);
                    double[] mn = oMin as double[];
                    double[] mx = oMax as double[];
                    if (mn != null && mx != null && (mx[0] - mn[0]) < 350.0 && (mx[1] - mn[1]) < 260.0)
                    {
                        string objName = Convert.ToString(ent.ObjectName);
                        bool isGeom = (layer == LayerVisible || layer == LayerHidden || layer == LayerCenter || layer == LayerHatch);
                        Layout.RegisterObstacle(mn[0], mn[1], mx[0], mx[1], objName, 1.0, isGeom);
                        count++;
                    }
                }
                catch { }
            }
            return count;
        }

        /// <summary>
        /// Automatically places a horizontal or vertical linear dimension on the preferred side ("top", "bottom", "left", "right"),
        /// stepping outward in GB standard tiers (tierStep mm) until an AABB collision-free position is found!
        /// </summary>
        public static dynamic AddSmartLinearDim(
            dynamic doc, double x1, double y1, double x2, double y2,
            string preferDir = "top", double baseOffset = 12.0, double tierStep = 9.5, string textOverride = null)
        {
            string dir = (preferDir ?? "top").ToLowerInvariant();
            bool isVert = (dir == "left" || dir == "right");
            double rotDeg = isVert ? 90.0 : 0.0;

            double meas = isVert ? Math.Abs(y2 - y1) : Math.Abs(x2 - x1);
            string displayStr = string.IsNullOrEmpty(textOverride)
                ? Math.Round(meas, 2).ToString(CultureInfo.InvariantCulture)
                : textOverride;
            double txtW = AcadLayoutEngine.EstimateTextWidth(displayStr, 3.5);
            double txtH = displayStr.Contains("\\S") ? 6.2 : 4.5;

            double midX = 0.5 * (x1 + x2);
            double midY = 0.5 * (y1 + y2);
            double anchorTop = Math.Max(y1, y2);
            double anchorBot = Math.Min(y1, y2);
            double anchorLeft = Math.Min(x1, x2);
            double anchorRight = Math.Max(x1, x2);

            double chosenX = midX, chosenY = midY;
            Rect2D chosenBox = new Rect2D();
            bool found = false;
            bool shifted = false;

            for (int tier = 0; tier < 14; tier++)
            {
                double off = baseOffset + tier * tierStep;
                double cx = midX, cy = midY;
                Rect2D cand;

                if (dir == "top")
                {
                    cy = anchorTop + off;
                    cand = new Rect2D(
                        Math.Min(anchorLeft, cx - 0.5 * txtW), cy - 1.5,
                        Math.Max(anchorRight, cx + 0.5 * txtW), cy + txtH, "SmartDim:" + displayStr);
                }
                else if (dir == "bottom")
                {
                    cy = anchorBot - off;
                    cand = new Rect2D(
                        Math.Min(anchorLeft, cx - 0.5 * txtW), cy - 1.5,
                        Math.Max(anchorRight, cx + 0.5 * txtW), cy + txtH, "SmartDim:" + displayStr);
                }
                else if (dir == "left")
                {
                    cx = anchorLeft - off;
                    cand = new Rect2D(
                        cx - txtH, Math.Min(anchorBot, cy - 0.5 * txtW),
                        cx + 1.5, Math.Max(anchorTop, cy + 0.5 * txtW), "SmartDim:" + displayStr);
                }
                else // right
                {
                    cx = anchorRight + off;
                    cand = new Rect2D(
                        cx - txtH, Math.Min(anchorBot, cy - 0.5 * txtW),
                        cx + 1.5, Math.Max(anchorTop, cy + 0.5 * txtW), "SmartDim:" + displayStr);
                }

                if (!Layout.HasCollision(cand, 1.0))
                {
                    chosenX = cx; chosenY = cy;
                    chosenBox = cand;
                    found = true;
                    shifted = (tier > 0);
                    break;
                }
            }

            if (!found)
            {
                // Fallback to initial baseOffset if sheet is completely full
                if (dir == "top") chosenY = anchorTop + baseOffset;
                else if (dir == "bottom") chosenY = anchorBot - baseOffset;
                else if (dir == "left") chosenX = anchorLeft - baseOffset;
                else chosenX = anchorRight + baseOffset;
                chosenBox = new Rect2D(chosenX - 6, chosenY - 3, chosenX + 6, chosenY + 3, "SmartDimFallback");
            }

            dynamic dim = AddLinearDimCore(doc, x1, y1, x2, y2, chosenX, chosenY, rotDeg, textOverride, false);
            Layout.RecordSmartPlacement(chosenBox, shifted);
            return dim;
        }

        /// <summary>
        /// Automatically places a leader note (e.g. "4-%%c10", "2×筋厚 8") in the preferred quadrant ("TR", "TL", "BR", "BL"),
        /// stepping outward and checking BOTH shelf AABB obstacles AND diagonal leader-segment clearance against existing text/dimensions!
        /// </summary>
        public static void AddSmartLeaderNote(
            dynamic doc, double tipX, double tipY, string preferQuad, string noteText,
            double minDist = 18.0, double shelfWidth = 0.0)
        {
            double sw = (shelfWidth > 0.0) ? shelfWidth : (AcadLayoutEngine.EstimateTextWidth(noteText, 3.5) + 3.0);
            double txtH = 5.5;

            string[] order;
            string q = (preferQuad ?? "TR").ToUpperInvariant();
            if (q == "TL") order = new string[] { "TL", "TR", "BL", "BR" };
            else if (q == "BR") order = new string[] { "BR", "TR", "BL", "TL" };
            else if (q == "BL") order = new string[] { "BL", "BR", "TL", "TR" };
            else order = new string[] { "TR", "BR", "TL", "BL" };

            double bestShelfX = tipX + minDist, bestShelfY = tipY + minDist;
            Rect2D bestBox = new Rect2D();
            bool foundClean = false;
            bool foundFallback = false;
            bool shifted = false;

            for (int qi = 0; qi < order.Length && !foundClean; qi++)
            {
                double sx = (order[qi][1] == 'R') ? 1.0 : -1.0;
                double sy = (order[qi][0] == 'T') ? 1.0 : -1.0;
                double[] angleDegs = new double[] { 40.0, 25.0, 58.0, 15.0, 72.0 };
                for (int step = 0; step < 8 && !foundClean; step++)
                {
                    double dist = minDist + step * 9.0;
                    foreach (double a in angleDegs)
                    {
                        double rad = DEG(a);
                        double ex = tipX + sx * dist * Math.Cos(rad);
                        double ey = tipY + sy * dist * Math.Sin(rad);
                        double xMin = (sx > 0) ? ex : (ex - sw);
                        double xMax = (sx > 0) ? (ex + sw) : ex;
                        Rect2D cand = new Rect2D(xMin, ey - 1.0, xMax, ey + txtH, "SmartLeader:" + noteText);
                        if (!Layout.HasCollision(cand, 1.2))
                        {
                            if (!Layout.HasLeaderSegmentCollision(tipX, tipY, ex, ey, 0.5))
                            {
                                bestShelfX = ex; bestShelfY = ey;
                                bestBox = cand;
                                foundClean = true;
                                shifted = (qi > 0 || step > 0);
                                break;
                            }
                            else if (!foundFallback)
                            {
                                bestShelfX = ex; bestShelfY = ey;
                                bestBox = cand;
                                foundFallback = true;
                                shifted = (qi > 0 || step > 0);
                            }
                        }
                    }
                }
            }

            AddLeaderNote(doc, tipX, tipY, bestShelfX, bestShelfY, noteText, sw);
            Layout.RecordSmartPlacement(bestBox, shifted);
        }

        /// <summary>
        /// Automatically places a GB Geometric Tolerance frame ("⊥", "∥", "◎", "↗", "⌯") in a collision-free position
        /// around (attachX, attachY) along preferDir ("top", "bottom", "left", "right", "TR", "TL", "BR", "BL").
        /// </summary>
        public static void AddSmartGeometricTolerance(
            dynamic doc, double attachX, double attachY, string preferDir,
            string gdtSymbol, string tolValue, string datum = null, double minOffset = 14.0)
        {
            double h = 7.0;
            double totalW = 7.0 + Math.Max(14.0, tolValue.Length * 2.8 + 4.0) + (string.IsNullOrEmpty(datum) ? 0.0 : 7.0);
            string d = (preferDir ?? "TR").ToUpperInvariant();

            double fx = attachX + minOffset, fy = attachY + minOffset;
            Rect2D chosenBox = new Rect2D(fx, fy, fx + totalW, fy + h, "SmartGDT");
            bool shifted = false;

            for (int k = 0; k < 10; k++)
            {
                double off = minOffset + k * 9.0;
                double cx = attachX, cy = attachY;
                if (d == "TOP" || d == "TR") { cx = attachX + 8.0; cy = attachY + off; }
                else if (d == "TL") { cx = attachX - totalW - 8.0; cy = attachY + off; }
                else if (d == "BOTTOM" || d == "BR") { cx = attachX + 8.0; cy = attachY - off - h; }
                else if (d == "BL") { cx = attachX - totalW - 8.0; cy = attachY - off - h; }
                else if (d == "LEFT") { cx = attachX - off - totalW; cy = attachY - 0.5 * h; }
                else { cx = attachX + off; cy = attachY - 0.5 * h; } // RIGHT

                Rect2D cand = new Rect2D(cx, cy, cx + totalW, cy + h, "SmartGDT:" + gdtSymbol);
                if (!Layout.HasCollision(cand, 1.2))
                {
                    fx = cx; fy = cy;
                    chosenBox = cand;
                    shifted = (k > 0);
                    break;
                }
            }

            AddGeometricToleranceFrame(doc, attachX, attachY, fx, fy, gdtSymbol, tolValue, datum);
            Layout.RecordSmartPlacement(chosenBox, shifted);
        }
        #endregion
        #endregion

        #region GB/T 10609.1 Drawing Frames (A0-A4), Title Block, Assembly Balloons & BOM Table
        /// <summary>
        /// Draws standard GB drawing sheet frame (with 25mm binding margin) and 180x56 standard title block at origin (0,0).
        /// Returns [innerLeftX, innerBottomY, innerRightX, innerTopY, titleBlockLeftX, titleBlockTopY].
        /// </summary>
        public static double[] DrawGbSheetAndTitleBlock(
            dynamic doc,
            string sheetSize = "A3",
            string partName = "零件图",
            string drawingCode = "MECH-01",
            string material = "45钢",
            string scale = "1:1",
            string schoolOrUnit = "机械设计课程设计",
            string author = "设计",
            string generalRoughness = null)
        {
            string s = (sheetSize ?? "A3").ToUpperInvariant();
            double W = 420, H = 297, c = 5;
            if (s == "A4" || s == "A4P") { W = 210; H = 297; c = 5; }
            else if (s == "A4L") { W = 297; H = 210; c = 5; }
            else if (s == "A3") { W = 420; H = 297; c = 5; }
            else if (s == "A2") { W = 594; H = 420; c = 10; }
            else if (s == "A1") { W = 841; H = 594; c = 10; }
            else if (s == "A0") { W = 1189; H = 841; c = 10; }

            double a = 25.0; // GB binding edge margin
            // Outer thin paper frame
            AddRect(doc, 0, 0, W, H, LayerThin);
            // Inner thick drawing border
            double ix1 = a, iy1 = c, ix2 = W - c, iy2 = H - c;
            AddRect(doc, ix1, iy1, ix2, iy2, LayerVisible);

            // Standard GB Title Block (180 x 56 mm, or 180 x 48 mm for A4 portrait so it fits 180mm inner width cleanly!)
            double tbW = Math.Min(180.0, ix2 - ix1);
            double tbH = 48.0;
            double tx1 = ix2 - tbW;
            double ty1 = iy1;
            double tx2 = ix2;
            double ty2 = iy1 + tbH;

            AddRect(doc, tx1, ty1, tx2, ty2, LayerVisible);
            // Left metadata grid (width = 80mm, 4 rows of 12mm) + Right main zone (width = 100mm)
            double splitX = tx1 + 80.0;
            AddLine(doc, splitX, ty1, splitX, ty2, LayerThin);
            for (int r = 1; r <= 3; r++)
            {
                AddLine(doc, tx1, ty1 + r * 12.0, splitX, ty1 + r * 12.0, LayerThin);
            }
            AddLine(doc, tx1 + 22.0, ty1, tx1 + 22.0, ty2, LayerThin);
            AddLine(doc, tx1 + 54.0, ty1, tx1 + 54.0, ty2, LayerThin);

            // Right side horizontal dividers: Bottom row (Drawing Code, height 16), Middle row (Material & Scale & School, height 16), Top row (Part Name, height 16)
            AddLine(doc, splitX, ty1 + 16.0, tx2, ty1 + 16.0, LayerThin);
            AddLine(doc, splitX, ty1 + 32.0, tx2, ty1 + 32.0, LayerThin);
            AddLine(doc, splitX + 50.0, ty1 + 16.0, splitX + 50.0, ty1 + 32.0, LayerThin);

            // Labels & Values
            string today = DateTime.Now.ToString("yyyy.MM");
            AddCenteredText(doc, "审 核", tx1 + 11.0, ty1 + 6.0, 3.0, LayerFrame);
            AddCenteredText(doc, "校 对", tx1 + 11.0, ty1 + 18.0, 3.0, LayerFrame);
            AddCenteredText(doc, "设 计", tx1 + 11.0, ty1 + 30.0, 3.0, LayerFrame);
            AddCenteredText(doc, author ?? "", tx1 + 38.0, ty1 + 30.0, 3.0, LayerFrame);
            AddCenteredText(doc, today, tx1 + 67.0, ty1 + 30.0, 2.5, LayerFrame);
            AddCenteredText(doc, "比 例", tx1 + 11.0, ty1 + 42.0, 3.0, LayerFrame);
            AddCenteredText(doc, scale ?? "1:1", tx1 + 38.0, ty1 + 42.0, 3.2, LayerFrame);
            AddCenteredText(doc, "共 1 页", tx1 + 67.0, ty1 + 42.0, 2.8, LayerFrame);

            // Right main title fields
            AddCenteredText(doc, partName ?? "", splitX + 50.0, ty1 + 40.0, 5.5, LayerFrame);
            AddCenteredText(doc, string.IsNullOrEmpty(material) ? "—" : ("材料: " + material), splitX + 25.0, ty1 + 24.0, 3.2, LayerFrame);
            AddCenteredText(doc, schoolOrUnit ?? "", splitX + 75.0, ty1 + 24.0, 3.2, LayerFrame);
            AddCenteredText(doc, "图号: " + (drawingCode ?? ""), splitX + 50.0, ty1 + 8.0, 3.8, LayerFrame);

            // Optional "其余 Ra" at top-right inside drawing border per GB/T 131
            if (!string.IsNullOrEmpty(generalRoughness))
            {
                double rx = ix2 - 28.0, ry = iy2 - 14.0;
                AddCenteredText(doc, "其余", rx - 9.0, ry + 4.5, 4.5, LayerSymbol);
                AddSurfaceRoughness(doc, rx, ry, 90.0, generalRoughness, true, 5.0);
            }

            // Register safe inner area & reserved Title Block / General Roughness zones into v3.0 Layout Engine!
            Layout.SetSheetBounds(ix1, iy1, ix2, iy2, 3.0);
            Layout.RegisterObstacle(tx1, ty1, tx2, ty2, "TitleBlock", 2.0);
            if (!string.IsNullOrEmpty(generalRoughness))
            {
                Layout.RegisterObstacle(ix2 - 46.0, iy2 - 22.0, ix2, iy2, "GeneralRoughness", 2.0);
            }

            // Immediately zoom extents & refresh so user sees the drawing frame on screen!
            LiveRefresh(doc, true, true);
            return new double[] { ix1, iy1, ix2, iy2, tx1, ty2 };
        }

        /// <summary>
        /// Draws GB/T 10609.2 Assembly BOM Table growing UPWARD from the top of the Title Block (tx2 - 180 .. tx2, starting at titleBlockTopY).
        /// Columns (Total 180mm): 序号(12) | 代号(38) | 名称(48) | 数量(14) | 材料(38) | 备注(30)
        /// </summary>
        public static double DrawAssemblyBomTable(dynamic doc, double rightEdgeX, double titleBlockTopY, IList<BomRow> rows)
        {
            double totalW = 180.0;
            double x0 = rightEdgeX - totalW;
            double rowH = 8.0;
            double[] colW = new double[] { 12, 38, 48, 14, 38, 30 };
            string[] headers = new string[] { "序号", "代 号", "名 称", "数量", "材 料", "备 注" };

            // Header row is immediately above title block (per GB upward-growing BOM convention)
            double yHeaderTop = titleBlockTopY + rowH;
            AddRect(doc, x0, titleBlockTopY, rightEdgeX, yHeaderTop, LayerVisible);

            double cx = x0;
            for (int c = 0; c < colW.Length; c++)
            {
                if (c > 0) AddLine(doc, cx, titleBlockTopY, cx, titleBlockTopY + rowH * (rows.Count + 1), LayerThin);
                AddCenteredText(doc, headers[c], cx + 0.5 * colW[c], titleBlockTopY + 0.5 * rowH, 3.2, LayerFrame);
                cx += colW[c];
            }

            for (int i = 0; i < rows.Count; i++)
            {
                BomRow r = rows[i];
                double yb = yHeaderTop + i * rowH;
                double yt = yb + rowH;
                AddLine(doc, x0, yt, rightEdgeX, yt, LayerThin);

                string[] vals = new string[] {
                    r.Index.ToString(), r.Code ?? "", r.Name ?? "",
                    r.Qty.ToString(), r.Material ?? "", r.Remark ?? ""
                };
                double vx = x0;
                for (int c = 0; c < colW.Length; c++)
                {
                    AddCenteredText(doc, vals[c], vx + 0.5 * colW[c], yb + 0.5 * rowH, 3.0, LayerFrame);
                    vx += colW[c];
                }
            }

            double totalTop = titleBlockTopY + rowH * (rows.Count + 1);
            AddLine(doc, x0, titleBlockTopY, x0, totalTop, LayerVisible);
            AddLine(doc, rightEdgeX, titleBlockTopY, rightEdgeX, totalTop, LayerVisible);
            AddLine(doc, x0, totalTop, rightEdgeX, totalTop, LayerVisible);
            Layout.RegisterObstacle(x0, titleBlockTopY, rightEdgeX, totalTop, "AssemblyBOM", 2.0);
            LiveRefresh(doc, false, false);
            return totalTop;
        }

        /// <summary>
        /// Draws an assembly part number balloon leader (dot inside part -> leader line -> horizontal reference shelf with part index).
        /// </summary>
        public static void AddAssemblyBalloon(dynamic doc, double partX, double partY, double shelfStartX, double shelfY, int itemIndex)
        {
            // Small filled dot inside part
            dynamic dot = AddCircle(doc, partX, partY, 0.9, LayerDim);
            try { AddSectionHatch(doc, dot, null, "SOLID", 1.0, 0.0); } catch { }

            double dir = (shelfStartX >= partX) ? 1.0 : -1.0;
            double shelfW = 8.0;
            AddLine(doc, partX, partY, shelfStartX, shelfY, LayerThin);
            AddLine(doc, shelfStartX, shelfY, shelfStartX + dir * shelfW, shelfY, LayerThin);
            AddCenteredText(doc, itemIndex.ToString(), shelfStartX + 0.5 * dir * shelfW, shelfY + 3.2, 4.0, LayerFrame);
            double bx1 = Math.Min(shelfStartX, shelfStartX + dir * shelfW);
            double bx2 = Math.Max(shelfStartX, shelfStartX + dir * shelfW);
            Layout.RegisterObstacle(bx1, shelfY - 1.0, bx2, shelfY + 6.5, "Balloon:" + itemIndex, 1.0, false);
        }
        #endregion

        #region Reverse Engineering DWG Inspection & High-Res PNG Closed-Loop Rendering
        public static AcadInspectionReport InspectDrawing(dynamic app, dynamic doc, string previewOutPath = null, int maxSampleEntities = 200)
        {
            var rep = new AcadInspectionReport();
            rep.DocumentName = Convert.ToString(doc.Name);
            try { rep.FullPath = Convert.ToString(doc.FullName); } catch { }

            foreach (dynamic lyr in doc.Layers)
            {
                try { rep.Layers.Add(Convert.ToString(lyr.Name)); } catch { }
            }

            double gMinX = double.PositiveInfinity, gMinY = double.PositiveInfinity;
            double gMaxX = double.NegativeInfinity, gMaxY = double.NegativeInfinity;

            dynamic ms = doc.ModelSpace;
            int total = (int)ms.Count;
            rep.TotalEntities = total;

            for (int i = 0; i < total; i++)
            {
                try
                {
                    dynamic ent = ms.Item(i);
                    string objName = Convert.ToString(ent.ObjectName);
                    string layer = Convert.ToString(ent.Layer);

                    if (!rep.CountsByType.ContainsKey(objName)) rep.CountsByType[objName] = 0;
                    rep.CountsByType[objName]++;

                    if (!rep.CountsByLayer.ContainsKey(layer)) rep.CountsByLayer[layer] = 0;
                    rep.CountsByLayer[layer]++;

                    double[] minPt = null, maxPt = null;
                    try
                    {
                        object oMin, oMax;
                        ent.GetBoundingBox(out oMin, out oMax);
                        minPt = oMin as double[];
                        maxPt = oMax as double[];
                        if (minPt != null && maxPt != null)
                        {
                            if (minPt[0] < gMinX) gMinX = minPt[0];
                            if (minPt[1] < gMinY) gMinY = minPt[1];
                            if (maxPt[0] > gMaxX) gMaxX = maxPt[0];
                            if (maxPt[1] > gMaxY) gMaxY = maxPt[1];
                        }
                    }
                    catch { }

                    string textInfo = null;
                    if (objName.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        try { textInfo = Convert.ToString(ent.TextString); } catch { }
                    }
                    else if (objName.IndexOf("Dim", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        try
                        {
                            string ovr = Convert.ToString(ent.TextOverride);
                            double meas = Math.Round(Convert.ToDouble(ent.Measurement), 3);
                            textInfo = string.IsNullOrEmpty(ovr) ? meas.ToString(CultureInfo.InvariantCulture) : (ovr + " (=" + meas + ")");
                        }
                        catch { }
                    }

                    if (!string.IsNullOrEmpty(textInfo))
                    {
                        rep.Annotations.Add("[" + objName + "@" + layer + "] " + textInfo);
                    }

                    if (rep.SampleEntities.Count < maxSampleEntities)
                    {
                        rep.SampleEntities.Add(new AcadEntitySummary
                        {
                            Handle = Convert.ToString(ent.Handle),
                            ObjectName = objName,
                            Layer = layer,
                            TextOrMeasurement = textInfo,
                            MinPt = minPt != null ? new double[] { Math.Round(minPt[0], 2), Math.Round(minPt[1], 2) } : null,
                            MaxPt = maxPt != null ? new double[] { Math.Round(maxPt[0], 2), Math.Round(maxPt[1], 2) } : null
                        });
                    }
                }
                catch { }
            }

            if (!double.IsInfinity(gMinX))
            {
                rep.MinX = Math.Round(gMinX, 2);
                rep.MinY = Math.Round(gMinY, 2);
                rep.MaxX = Math.Round(gMaxX, 2);
                rep.MaxY = Math.Round(gMaxY, 2);
                rep.WidthMm = Math.Round(gMaxX - gMinX, 2);
                rep.HeightMm = Math.Round(gMaxY - gMinY, 2);
            }

            string targetPng = previewOutPath;
            if (string.IsNullOrEmpty(targetPng))
            {
                string docBase = Path.GetFileNameWithoutExtension(rep.DocumentName);
                if (string.IsNullOrEmpty(docBase)) docBase = "Drawing";
                targetPng = Path.Combine(EnsureDefaultOutputDir(), docBase + "_cad.png");
            }
            else
            {
                targetPng = ResolveOutputPath(targetPng, ".png");
            }

            if (!string.Equals(previewOutPath, "none", StringComparison.OrdinalIgnoreCase))
            {
                rep.PreviewPngPath = RenderHighResPng(app, doc, targetPng);
            }
            LiveRefresh(doc, true, true);

            return rep;
        }

        /// <summary>
        /// Renders the live AutoCAD ModelSpace extents into a crisp high-resolution PNG using AutoCAD's native vector Plot engine
        /// ("PublishToWeb PNG.pc3", localization-independent canonical media resolution), with PNGOUT fallback.
        /// </summary>
        public static string RenderHighResPng(dynamic app, dynamic doc, string outputPngPath)
        {
            string full = ResolveOutputPath(outputPngPath, ".png");
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(full)) { try { File.Delete(full); } catch { } }

            try { doc.Regen(1); } catch { }
            try { app.ZoomExtents(); } catch { }

            // Method 1: Synchronous, localization-safe COM PlotToFile with PublishToWeb PNG.pc3
            try
            {
                SafeSetVar(doc, "BACKGROUNDPLOT", 0);
                dynamic layout = doc.ModelSpace.Layout;
                layout.RefreshPlotDeviceInfo();
                layout.ConfigName = "PublishToWeb PNG.pc3";
                layout.RefreshPlotDeviceInfo();

                object mediaObj = layout.GetCanonicalMediaNames();
                string[] mediaList = mediaObj as string[];
                if (mediaList != null && mediaList.Length > 0)
                {
                    string chosen = mediaList[mediaList.Length - 1];
                    foreach (string m in mediaList)
                    {
                        if (m.IndexOf("1600", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            m.IndexOf("Hi-Res", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            chosen = m;
                            break;
                        }
                    }
                    layout.CanonicalMediaName = chosen;
                }

                layout.PlotType = 1;           // acExtents = 1
                layout.UseStandardScale = true;
                layout.StandardScale = 0;      // acScaleToFit = 0
                layout.CenterPlot = true;
                layout.PlotRotation = 0;       // Keep drawing upright!
                layout.PlotWithLineweights = true;
                layout.PlotWithPlotStyles = false;

                bool ok = doc.Plot.PlotToFile(full, "PublishToWeb PNG.pc3");
                if (ok && File.Exists(full))
                {
                    TrimPngWhitespace(full, 20);
                    return full;
                }
            }
            catch { }

            // Method 2: Fallback to PNGOUT command
            string escaped = full.Replace("\\", "/");
            doc.SendCommand("_.FILEDIA\n0\n_.ZOOM\n_E\n_.PNGOUT\n" + escaped + "\n_All\n\n_.FILEDIA\n1\n");
            for (int w = 0; w < 30; w++)
            {
                if (File.Exists(full)) break;
                Thread.Sleep(200);
            }
            return full;
        }

        private static void TrimPngWhitespace(string pngPath, int pad)
        {
            try
            {
                int minX, minY, maxX, maxY;
                using (Bitmap bmp = new Bitmap(pngPath))
                {
                    minX = bmp.Width; minY = bmp.Height; maxX = 0; maxY = 0;
                    for (int y = 0; y < bmp.Height; y += 2)
                    {
                        for (int x = 0; x < bmp.Width; x += 2)
                        {
                            Color c = bmp.GetPixel(x, y);
                            if (c.A > 10 && (c.R < 248 || c.G < 248 || c.B < 248))
                            {
                                if (x < minX) minX = x;
                                if (y < minY) minY = y;
                                if (x > maxX) maxX = x;
                                if (y > maxY) maxY = y;
                            }
                        }
                    }
                    if (maxX <= minX || maxY <= minY) return;
                    int x0 = Math.Max(0, minX - pad);
                    int y0 = Math.Max(0, minY - pad);
                    int w = Math.Min(bmp.Width - x0, (maxX - minX) + pad * 2);
                    int h = Math.Min(bmp.Height - y0, (maxY - minY) + pad * 2);
                    using (Bitmap cropped = new Bitmap(w, h))
                    using (Graphics g = Graphics.FromImage(cropped))
                    {
                        g.Clear(Color.White);
                        g.DrawImage(bmp, new Rectangle(0, 0, w, h), new Rectangle(x0, y0, w, h), GraphicsUnit.Pixel);
                        string tmp = pngPath + ".crop.png";
                        cropped.Save(tmp, ImageFormat.Png);
                    }
                }
                if (File.Exists(pngPath + ".crop.png"))
                {
                    File.Delete(pngPath);
                    File.Move(pngPath + ".crop.png", pngPath);
                }
            }
            catch { }
        }
        #endregion
    }
}
