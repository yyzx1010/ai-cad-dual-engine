using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace CadAi.SolidWorksEngine
{
    #region COM Retry Message Filter (Prevents RPC_E_CALL_REJECTED during CAD UI redraws)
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

    public class ComMessageFilter : IOleMessageFilter
    {
        [DllImport("Ole32.dll")]
        private static extern int CoRegisterMessageFilter(IOleMessageFilter newFilter, out IOleMessageFilter oldFilter);

        public static void Register()
        {
            try
            {
                IOleMessageFilter oldFilter;
                CoRegisterMessageFilter(new ComMessageFilter(), out oldFilter);
            }
            catch { }
        }

        public static void Revoke()
        {
            try
            {
                IOleMessageFilter oldFilter;
                CoRegisterMessageFilter(null, out oldFilter);
            }
            catch { }
        }

        int IOleMessageFilter.HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo)
        {
            return 0; // SERVERCALL_ISHANDLED
        }

        int IOleMessageFilter.RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType)
        {
            if (dwRejectType == 2 && dwTickCount < 8000) // Retry up to 8s max, never hang infinitely
            {
                return 150;
            }
            return -1;
        }

        int IOleMessageFilter.MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType)
        {
            return 2; // PENDINGMSG_WAITDEFPROCESS
        }
    }
    #endregion

    #region Data Models for Inspection & Reverse Engineering
    public class SwDimensionRecord
    {
        public string FullName;
        public double ValueMmOrDeg;
        public bool IsAngular;
    }

    public class SwFeatureRecord
    {
        public string Name;
        public string TypeName;
        public int ErrorCode;
        public bool IsSuppressed;
        public List<SwDimensionRecord> Dimensions = new List<SwDimensionRecord>();
    }

    public class SwSketchAudit
    {
        public string Name;
        public string ParentFeature;
        public int ConstrainedStatus;
        public string StatusLabel;
        public bool IsFullyDefined;
        public int DimensionCount;
    }

    public class SwComponentRecord
    {
        public string Name;
        public string PathName;
        public bool IsFixed;
        public bool IsSuppressed;
    }

    public class SwInspectionReport
    {
        public string Title;
        public string FilePath;
        public string DocType;
        public double SizeXMm;
        public double SizeYMm;
        public double SizeZMm;
        public double VolumeMm3;
        public double MassKg;
        public double[] CenterOfMassMm;
        public int SolidBodyCount;
        public int FeatureCount;
        public int ErrorFeatureCount;
        public int WarningFeatureCount;
        public int TotalSketches;
        public int FullyDefinedSketches;
        public int UnderDefinedSketches;
        public int OverDefinedSketches;
        public int InterferenceCount;
        public string QuadViewImagePath;
        public List<string> Warnings = new List<string>();
        public List<SwFeatureRecord> Features = new List<SwFeatureRecord>();
        public List<SwSketchAudit> Sketches = new List<SwSketchAudit>();
        public List<SwComponentRecord> Components = new List<SwComponentRecord>();
    }

    public class SwDrawingProjectionResult
    {
        public string ModelPath;
        public string SlddrwPath;
        public string DwgPath;
        public string ProjectionStandard;
        public string SheetSize;
        public int ViewCount;
        public List<string> ViewNames = new List<string>();
        public string ScaleRatio;
    }
    #endregion

    /// <summary>
    /// Brand-new SolidWorks 3D Core Library:
    /// Combines topological B-Rep entity resolution (inspired by SolidPilot),
    /// automated fully-defined sketch constraints, parametric modification,
    /// multi-part assembly mates + interference checks, and labeled 4-view visual feedback.
    /// </summary>
    public static class SwCore
    {
        private static ISldWorks _lastSw;

        /// <summary>
        /// Portable default output directory: respects SW_AI_OUTPUT_DIR env var, otherwise defaults to current user's Desktop\SW.
        /// </summary>
        public static string DefaultOutputDir
        {
            get
            {
                string envDir = System.Environment.GetEnvironmentVariable("SW_AI_OUTPUT_DIR");
                if (!string.IsNullOrEmpty(envDir)) return envDir;
                return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.DesktopDirectory), "SW");
            }
        }

        private static string ResolveFallbackTemplateDir()
        {
            string baseDir = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData), "SolidWorks");
            if (Directory.Exists(baseDir))
            {
                try
                {
                    string[] dirs = Directory.GetDirectories(baseDir, "SOLIDWORKS *");
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = dirs.Length - 1; i >= 0; i--)
                    {
                        string tpl = Path.Combine(dirs[i], "templates");
                        if (Directory.Exists(tpl)) return tpl;
                    }
                }
                catch { }
            }
            return Path.Combine(baseDir, "templates");
        }

        public static string EnsureDefaultOutputDir()
        {
            if (!Directory.Exists(DefaultOutputDir)) Directory.CreateDirectory(DefaultOutputDir);
            return DefaultOutputDir;
        }

        public static string ResolveOutputPath(string pathOrFileName, string defaultExt = ".SLDPRT")
        {
            EnsureDefaultOutputDir();
            if (string.IsNullOrEmpty(pathOrFileName))
            {
                return Path.Combine(DefaultOutputDir, "Model_" + DateTime.Now.ToString("HHmmss") + defaultExt);
            }
            if (!Path.IsPathRooted(pathOrFileName) &&
                pathOrFileName.IndexOf('\\') < 0 && pathOrFileName.IndexOf('/') < 0)
            {
                return Path.Combine(DefaultOutputDir, pathOrFileName);
            }
            return Path.GetFullPath(pathOrFileName);
        }

        public static double MM(double mm) { return mm / 1000.0; }
        public static double M2MM(double m) { return m * 1000.0; }
        public static double DEG(double deg) { return deg * Math.PI / 180.0; }
        public static double RAD2DEG(double rad) { return rad * 180.0 / Math.PI; }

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

        private static HashSet<int> FilterWindowedProcesses(string procName, out bool canSeeDesktopHandles)
        {
            var validWindowedPids = new HashSet<int>();
            canSeeDesktopHandles = false;
            try
            {
                // Detect if current process station can see desktop MainWindowHandles (e.g. Explorer/Desktop WinSta0)
                foreach (var exp in System.Diagnostics.Process.GetProcessesByName("explorer"))
                {
                    if (exp.MainWindowHandle != IntPtr.Zero) { canSeeDesktopHandles = true; break; }
                }

                var procs = System.Diagnostics.Process.GetProcessesByName(procName);
                foreach (var p in procs)
                {
                    try
                    {
                        p.Refresh();
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            canSeeDesktopHandles = true;
                            validWindowedPids.Add(p.Id);
                        }
                    }
                    catch { }
                }
                // Safe policy: strictly refuse to mount headless processes without blindly killing user's own unrelated background batch jobs!
            }
            catch { }
            return validWindowedPids;
        }

        private static IntPtr ResolveSwMainWindowHandle(ISldWorks sw)
        {
            if (sw == null) return IntPtr.Zero;
            try
            {
                int pid = sw.GetProcessID();
                var proc = System.Diagnostics.Process.GetProcessById(pid);
                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero) return proc.MainWindowHandle;
            }
            catch { }
            try
            {
                IFrame frame = (IFrame)sw.Frame();
                if (frame != null)
                {
                    long hw = frame.GetHWndx64();
                    if (hw != 0) return new IntPtr(hw);
                }
            }
            catch { }
            return IntPtr.Zero;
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

        #region Connection, Foreground Visualization & Document Lifecycle
        public static ISldWorks ConnectOrStart(out bool startedNew)
        {
            ComMessageFilter.Register();
            EnsureDefaultOutputDir();
            startedNew = false;

            // 1. Filter out headless zombies (MainWindowHandle == IntPtr.Zero / Visible == false)
            bool canSeeHandles;
            HashSet<int> windowedPids = FilterWindowedProcesses("SLDWORKS", out canSeeHandles);
            if (!canSeeHandles || windowedPids.Count > 0)
            {
                string[] progIds = new string[] { "SldWorks.Application", "SldWorks.Application.30" };
                foreach (string pid in progIds)
                {
                    try
                    {
                        object active = Marshal.GetActiveObject(pid);
                        if (active != null)
                        {
                            ISldWorks existing = (ISldWorks)active;
                            int swPid = existing.GetProcessID();
                            var proc = System.Diagnostics.Process.GetProcessById(swPid);
                            proc.Refresh();
                            IntPtr hwnd = ResolveSwMainWindowHandle(existing);
                            bool hasVisibleWindow = existing.Visible && hwnd != IntPtr.Zero && (!canSeeHandles || proc.MainWindowHandle != IntPtr.Zero);
                            if (hasVisibleWindow)
                            {
                                _lastSw = existing;
                                EnforceForegroundVisible(existing);
                                return existing;
                            }
                            // Refuse to mount a headless background zombie instance!
                        }
                    }
                    catch { }
                }
            }

            // 2. No valid windowed instance attached via ROT -> create visible foreground instance
            Type t = Type.GetTypeFromProgID("SldWorks.Application");
            if (t == null) throw new InvalidOperationException("SolidWorks ProgID (SldWorks.Application) is not registered on this PC.");
            ISldWorks sw = (ISldWorks)Activator.CreateInstance(t);
            _lastSw = sw;
            try { startedNew = !windowedPids.Contains(sw.GetProcessID()); }
            catch { startedNew = true; }

            EnforceForegroundVisible(sw);
            // Wait until the visible main window handle is ready and bring to front
            for (int i = 0; i < 30; i++)
            {
                IntPtr hw = ResolveSwMainWindowHandle(sw);
                if (hw != IntPtr.Zero)
                {
                    ActivateWindowToFront(hw);
                    break;
                }
                Thread.Sleep(200);
            }
            return sw;
        }

        // Overload kept for backward-compatible signature, but ALWAYS forces foreground Visible=true & UserControl=true!
        public static ISldWorks ConnectOrStart(bool allowStart, bool visible, out bool startedNew)
        {
            return ConnectOrStart(out startedNew);
        }

        public static void EnforceForegroundVisible(ISldWorks sw)
        {
            if (sw == null) return;
            try { sw.Visible = true; } catch { }
            try { sw.UserControl = true; } catch { }
            try { sw.UserControlBackground = false; } catch { }
            IntPtr hwnd = ResolveSwMainWindowHandle(sw);
            if (hwnd != IntPtr.Zero) ActivateWindowToFront(hwnd);
        }

        /// <summary>
        /// Ensures live graphics update is enabled, immediately redraws & zooms-to-fit, and yields briefly (Thread.Sleep(60))
        /// so the Windows UI pump renders each modeling step smoothly on screen without freezing!
        /// </summary>
        public static void LiveRefresh(IModelDoc2 doc, bool switchToIsometric = false)
        {
            if (doc == null) return;
            try
            {
                IModelView mv = (IModelView)doc.ActiveView;
                if (mv != null) mv.EnableGraphicsUpdate = true;
            }
            catch { }
            try
            {
                doc.FeatureManager.EnableFeatureTree = true;
                doc.FeatureManager.EnableFeatureTreeWindow = true;
            }
            catch { }
            if (switchToIsometric)
            {
                try { doc.ShowNamedView2("", (int)swStandardViews_e.swIsometricView); } catch { }
            }
            try { doc.ViewZoomtofit2(); } catch { }
            try { doc.GraphicsRedraw2(); } catch { }
            Thread.Sleep(60);
        }

        public static string ResolveTemplate(ISldWorks sw, swDocumentTypes_e docType)
        {
            string fallbackDir = ResolveFallbackTemplateDir();
            if (docType == swDocumentTypes_e.swDocPART)
            {
                string p = sw.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                string fb = Path.Combine(fallbackDir, "gb_part.prtdot");
                if (File.Exists(fb)) return fb;
            }
            else if (docType == swDocumentTypes_e.swDocASSEMBLY)
            {
                string p = sw.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateAssembly);
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                string fb = Path.Combine(fallbackDir, "gb_assembly.asmdot");
                if (File.Exists(fb)) return fb;
            }
            else if (docType == swDocumentTypes_e.swDocDRAWING)
            {
                string p = sw.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing);
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                string fb = Path.Combine(fallbackDir, "gb_a3.drwdot");
                if (File.Exists(fb)) return fb;
            }

            if (Directory.Exists(fallbackDir))
            {
                string ext = docType == swDocumentTypes_e.swDocPART ? "*.prtdot" :
                             (docType == swDocumentTypes_e.swDocASSEMBLY ? "*.asmdot" : "*.drwdot");
                string[] files = Directory.GetFiles(fallbackDir, ext);
                if (files.Length > 0) return files[0];
            }
            throw new FileNotFoundException("Cannot locate SolidWorks template for " + docType);
        }

        public static IModelDoc2 NewPart(ISldWorks sw)
        {
            EnforceForegroundVisible(sw);
            string tpl = ResolveTemplate(sw, swDocumentTypes_e.swDocPART);
            IModelDoc2 doc = (IModelDoc2)sw.NewDocument(tpl, 0, 0, 0);
            if (doc == null) throw new InvalidOperationException("NewDocument failed for Part template: " + tpl);
            LiveRefresh(doc, true);
            return doc;
        }

        public static IModelDoc2 NewAssembly(ISldWorks sw)
        {
            EnforceForegroundVisible(sw);
            string tpl = ResolveTemplate(sw, swDocumentTypes_e.swDocASSEMBLY);
            IModelDoc2 doc = (IModelDoc2)sw.NewDocument(tpl, 0, 0, 0);
            if (doc == null) throw new InvalidOperationException("NewDocument failed for Assembly template: " + tpl);
            LiveRefresh(doc, true);
            return doc;
        }

        public static IModelDoc2 OpenDocument(ISldWorks sw, string filePath, bool silent = false)
        {
            _lastSw = sw;
            EnforceForegroundVisible(sw);
            string full = ResolveOutputPath(filePath);
            if (!File.Exists(full) && File.Exists(Path.GetFullPath(filePath))) full = Path.GetFullPath(filePath);
            if (!File.Exists(full)) throw new FileNotFoundException("CAD file not found: " + full);
            string ext = Path.GetExtension(full).ToLowerInvariant();
            int docType = (int)swDocumentTypes_e.swDocPART;
            if (ext == ".sldasm") docType = (int)swDocumentTypes_e.swDocASSEMBLY;
            else if (ext == ".slddrw") docType = (int)swDocumentTypes_e.swDocDRAWING;

            int errs = 0, warns = 0;
            int opts = silent ? (int)swOpenDocOptions_e.swOpenDocOptions_Silent : 0;
            IModelDoc2 doc = sw.OpenDoc6(full, docType, opts, "", ref errs, ref warns);
            if (doc == null) throw new InvalidOperationException("OpenDoc6 failed: " + full + " (err=" + errs + ")");
            // Reliable tab activation even when Windows hides file extensions in SolidWorks window titles
            if (sw.ActivateDoc3(full, true, (int)swRebuildOnActivation_e.swRebuildActiveDoc, ref errs) == null)
            {
                if (sw.ActivateDoc3(Path.GetFileName(full), true, (int)swRebuildOnActivation_e.swRebuildActiveDoc, ref errs) == null)
                {
                    sw.ActivateDoc3(doc.GetTitle(), true, (int)swRebuildOnActivation_e.swRebuildActiveDoc, ref errs);
                }
            }
            LiveRefresh(doc, docType != (int)swDocumentTypes_e.swDocDRAWING);
            return doc;
        }

        public static void SaveDocument(IModelDoc2 doc, string filePath, ISldWorks swOverride = null)
        {
            string full = ResolveOutputPath(filePath);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            doc.EditRebuild3();
            LiveRefresh(doc, false);

            int errs = 0, warns = 0;
            string curPath = doc.GetPathName();
            if (!string.IsNullOrEmpty(curPath) && string.Equals(Path.GetFullPath(curPath), full, StringComparison.OrdinalIgnoreCase))
            {
                doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errs, ref warns);
                return;
            }

            // Use cached live ISldWorks handle (never depends solely on ROT GetActiveObject!) to close stale conflicting tab before overwrite
            ISldWorks sw = swOverride ?? _lastSw;
            if (sw == null)
            {
                try { sw = (ISldWorks)Marshal.GetActiveObject("SldWorks.Application"); } catch { }
            }
            if (sw != null)
            {
                try
                {
                    string targetName = Path.GetFileName(full);
                    string targetNameNoExt = Path.GetFileNameWithoutExtension(full);
                    object docsObj = sw.GetDocuments();
                    if (docsObj is object[])
                    {
                        foreach (object o in (object[])docsObj)
                        {
                            IModelDoc2 other = o as IModelDoc2;
                            if (other == null || object.ReferenceEquals(other, doc)) continue;
                            string op = other.GetPathName();
                            string ot = other.GetTitle();
                            if ((!string.IsNullOrEmpty(op) && string.Equals(Path.GetFullPath(op), full, StringComparison.OrdinalIgnoreCase)) ||
                                string.Equals(ot, targetName, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(ot, targetNameNoExt, StringComparison.OrdinalIgnoreCase))
                            {
                                sw.CloseDoc(string.IsNullOrEmpty(op) ? ot : op);
                                try { sw.CloseDoc(ot); } catch { }
                            }
                        }
                    }
                    sw.ActivateDoc3(doc.GetTitle(), true, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errs);
                }
                catch { }
            }

            errs = 0; warns = 0;
            bool ok = doc.Extension.SaveAs(
                full,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, ref errs, ref warns);
            if (!ok) throw new InvalidOperationException(string.Format("SaveAs failed for {0} (err={1}, warn={2})", full, errs, warns));
        }

        public static void ExportExchangeFile(IModelDoc2 doc, string targetPath)
        {
            SaveDocument(doc, targetPath); // SaveAs automatically handles .STEP, .IGES, .STL, .PDF when extension is specified
        }
        #endregion

        #region Datum Planes, Axes & Topological B-Rep Selectors (No fragile coordinate guessing!)
        /// <summary>
        /// Language-independent standard datum selection: 0 = Front (XY), 1 = Top (XZ), 2 = Right (YZ)
        /// </summary>
        public static IFeature GetDatumPlaneFeature(IModelDoc2 doc, int planeIndex)
        {
            IFeature f = (IFeature)doc.FirstFeature();
            int idx = 0;
            while (f != null)
            {
                if (f.GetTypeName2() == "RefPlane")
                {
                    if (idx == planeIndex) return f;
                    idx++;
                }
                f = (IFeature)f.GetNextFeature();
            }
            return null;
        }

        public static bool SelectDatumPlane(IModelDoc2 doc, int planeIndex, bool append = false, int mark = 0)
        {
            if (!append) doc.ClearSelection2(true);
            IFeature f = GetDatumPlaneFeature(doc, planeIndex);
            if (f == null) return false;
            if (mark == 0) return f.Select2(append, 0);
            return doc.Extension.SelectByID2(f.Name, "PLANE", 0, 0, 0, append, mark, null, 0);
        }

        public static IFeature CreateOffsetPlane(IModelDoc2 doc, int basePlaneIndex, double offsetMm, bool flip, string planeName)
        {
            SelectDatumPlane(doc, basePlaneIndex, false, 0);
            int constraint = 8 | (flip ? 256 : 0); // Distance = 8, Flip = 256
            IFeature plane = (IFeature)doc.FeatureManager.InsertRefPlane(constraint, MM(Math.Abs(offsetMm)), 0, 0, 0, 0);
            if (plane == null) throw new InvalidOperationException("InsertRefPlane failed: " + planeName);
            if (!string.IsNullOrEmpty(planeName)) plane.Name = planeName;
            doc.ClearSelection2(true);
            return plane;
        }

        public static IFeature CreateAngledPlane(IModelDoc2 doc, int basePlaneIndex, IFeature axisFeat, double angleDeg, bool flip, string planeName)
        {
            doc.ClearSelection2(true);
            SelectDatumPlane(doc, basePlaneIndex, false, 0);
            axisFeat.Select2(true, 0);
            // swRefPlaneReferenceConstraint_Angle = 16, Coincident = 4
            int c1 = 16 | (flip ? 256 : 0);
            IFeature plane = (IFeature)doc.FeatureManager.InsertRefPlane(c1, DEG(angleDeg), 4, 0, 0, 0);
            if (plane == null) throw new InvalidOperationException("CreateAngledPlane failed: " + planeName);
            if (!string.IsNullOrEmpty(planeName)) plane.Name = planeName;
            doc.ClearSelection2(true);
            return plane;
        }

        public static IFeature CreateDatumAxis(IModelDoc2 doc, int planeIdx1, int planeIdx2, string axisName)
        {
            SelectDatumPlane(doc, planeIdx1, false, 0);
            SelectDatumPlane(doc, planeIdx2, true, 0);
            if (!doc.InsertAxis2(true)) throw new InvalidOperationException("InsertAxis2 failed: " + axisName);
            IFeature last = GetLastFeature(doc);
            if (last != null && !string.IsNullOrEmpty(axisName)) last.Name = axisName;
            doc.ClearSelection2(true);
            return last;
        }

        public static List<IBody2> GetSolidBodies(IModelDoc2 doc)
        {
            var result = new List<IBody2>();
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART) return result;
            IPartDoc part = (IPartDoc)doc;
            object bodiesObj = part.GetBodies2((int)swBodyType_e.swSolidBody, true);
            if (bodiesObj is object[])
            {
                foreach (object b in (object[])bodiesObj)
                {
                    if (b is IBody2) result.Add((IBody2)b);
                }
            }
            return result;
        }

        /// <summary>
        /// Topological planar face selector: finds the planar face whose outward normal aligns with (nx, ny, nz)
        /// and has the maximum (or closest to targetOffsetMm) projection along that normal!
        /// </summary>
        public static IFace2 FindPlanarFace(IModelDoc2 doc, double nx, double ny, double nz, double? targetOffsetMm = null, double tolMm = 1.5)
        {
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-9) return null;
            nx /= len; ny /= len; nz /= len;

            IFace2 best = null;
            double bestScore = double.NegativeInfinity;

            foreach (IBody2 body in GetSolidBodies(doc))
            {
                object[] faces = (object[])body.GetFaces();
                if (faces == null) continue;
                foreach (object fo in faces)
                {
                    IFace2 face = fo as IFace2;
                    if (face == null) continue;
                    ISurface surf = (ISurface)face.GetSurface();
                    if (surf == null || !surf.IsPlane()) continue;

                    double[] p = (double[])surf.PlaneParams; // [nx, ny, nz, rx, ry, rz]
                    if (p == null || p.Length < 6) continue;

                    double fnx = p[0], fny = p[1], fnz = p[2];
                    if (face.FaceInSurfaceSense())
                    {
                        fnx = -fnx; fny = -fny; fnz = -fnz;
                    }

                    double dot = fnx * nx + fny * ny + fnz * nz;
                    if (dot < 0.96) continue; // Within ~16 deg of target normal

                    double[] box = (double[])face.GetBox();
                    double cx = 0.5 * (box[0] + box[3]);
                    double cy = 0.5 * (box[1] + box[4]);
                    double cz = 0.5 * (box[2] + box[5]);
                    double projMm = M2MM(cx * nx + cy * ny + cz * nz);

                    if (targetOffsetMm.HasValue)
                    {
                        double diff = Math.Abs(projMm - targetOffsetMm.Value);
                        if (diff <= tolMm)
                        {
                            double areaScore = face.GetArea() - diff * 1e-6;
                            if (areaScore > bestScore)
                            {
                                bestScore = areaScore;
                                best = face;
                            }
                        }
                    }
                    else
                    {
                        if (projMm > bestScore)
                        {
                            bestScore = projMm;
                            best = face;
                        }
                    }
                }
            }
            return best;
        }

        public static bool SelectEntity(IModelDoc2 doc, object entity, bool append = false, int mark = 0)
        {
            if (entity == null) return false;
            if (!append) doc.ClearSelection2(true);
            SelectData sd = (SelectData)((ISelectionMgr)doc.SelectionManager).CreateSelectData();
            sd.Mark = mark;
            return ((IEntity)entity).Select4(append, sd);
        }

        /// <summary>
        /// Topological circular edge selector: finds all circular edges matching radiusMm (and optional center coordinate).
        /// Ideal for deterministic filleting/chamfering of holes and bosses!
        /// </summary>
        public static int SelectCircularEdges(IModelDoc2 doc, double radiusMm, double tolMm = 0.5, double? targetZMm = null, bool append = false, int mark = 0)
        {
            if (!append) doc.ClearSelection2(true);
            int count = 0;
            foreach (IBody2 body in GetSolidBodies(doc))
            {
                object[] edges = (object[])body.GetEdges();
                if (edges == null) continue;
                foreach (object eo in edges)
                {
                    IEdge edge = eo as IEdge;
                    if (edge == null) continue;
                    ICurve curve = (ICurve)edge.GetCurve();
                    if (curve == null || !curve.IsCircle()) continue;
                    double[] cp = (double[])curve.CircleParams; // [cx, cy, cz, ax, ay, az, radius]
                    if (cp == null || cp.Length < 7) continue;
                    double rMm = M2MM(cp[6]);
                    if (Math.Abs(rMm - radiusMm) > tolMm) continue;
                    if (targetZMm.HasValue && Math.Abs(M2MM(cp[2]) - targetZMm.Value) > tolMm * 2.0) continue;

                    if (SelectEntity(doc, edge, (append || count > 0), mark)) count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Selects all linear edges parallel to direction (dx, dy, dz), optionally filtered by bounding coordinates (mm).
        /// Ideal for vertical corner fillets on plates/housings!
        /// </summary>
        public static int SelectLinearEdgesParallelTo(
            IModelDoc2 doc, double dx, double dy, double dz,
            double? minXMm = null, double? maxXMm = null,
            double? minYMm = null, double? maxYMm = null,
            double? minZMm = null, double? maxZMm = null,
            bool append = false, int mark = 0)
        {
            if (!append) doc.ClearSelection2(true);
            double dlen = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (dlen < 1e-9) return 0;
            dx /= dlen; dy /= dlen; dz /= dlen;

            int count = 0;
            foreach (IBody2 body in GetSolidBodies(doc))
            {
                object[] edges = (object[])body.GetEdges();
                if (edges == null) continue;
                foreach (object eo in edges)
                {
                    IEdge edge = eo as IEdge;
                    if (edge == null) continue;
                    ICurve curve = (ICurve)edge.GetCurve();
                    if (curve == null || !curve.IsLine()) continue;
                    double[] lp = (double[])curve.LineParams; // [rx, ry, rz, vx, vy, vz]
                    if (lp == null || lp.Length < 6) continue;

                    double dot = Math.Abs(lp[3] * dx + lp[4] * dy + lp[5] * dz);
                    if (dot < 0.98) continue;

                    double[] ep = (double[])edge.GetCurveParams2();
                    if (ep != null && ep.Length >= 6)
                    {
                        double mx = M2MM(0.5 * (ep[0] + ep[3]));
                        double my = M2MM(0.5 * (ep[1] + ep[4]));
                        double mz = M2MM(0.5 * (ep[2] + ep[5]));
                        if (minXMm.HasValue && mx < minXMm.Value) continue;
                        if (maxXMm.HasValue && mx > maxXMm.Value) continue;
                        if (minYMm.HasValue && my < minYMm.Value) continue;
                        if (maxYMm.HasValue && my > maxYMm.Value) continue;
                        if (minZMm.HasValue && mz < minZMm.Value) continue;
                        if (maxZMm.HasValue && mz > maxZMm.Value) continue;
                    }

                    if (SelectEntity(doc, edge, (append || count > 0), mark)) count++;
                }
            }
            return count;
        }
        #endregion

        #region Fully-Defined Sketch System (Meets strict GB / Course-Design inspection)
        public static void BeginSketchOnPlane(IModelDoc2 doc, int datumPlaneIndex, bool addToDbFast = false)
        {
            SelectDatumPlane(doc, datumPlaneIndex, false, 0);
            doc.SketchManager.InsertSketch(true);
            doc.SketchManager.AddToDB = addToDbFast;
        }

        public static void BeginSketchOnFeature(IModelDoc2 doc, IFeature refPlaneFeat, bool addToDbFast = false)
        {
            doc.ClearSelection2(true);
            refPlaneFeat.Select2(false, 0);
            doc.SketchManager.InsertSketch(true);
            doc.SketchManager.AddToDB = addToDbFast;
        }

        public static void BeginSketchOnFace(IModelDoc2 doc, IFace2 face, bool addToDbFast = false)
        {
            if (face == null) throw new ArgumentNullException("face");
            SelectEntity(doc, face, false, 0);
            doc.SketchManager.InsertSketch(true);
            doc.SketchManager.AddToDB = addToDbFast;
        }

        /// <summary>
        /// Safely adds a driving dimension to currently selected sketch entity/points without triggering SolidWorks's modal input dialog!
        /// </summary>
        public static IDisplayDimension AddDrivingDimensionSilent(ISldWorks sw, IModelDoc2 doc, double textXMm, double textYMm, double textZMm)
        {
            bool prevPref = sw.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
            try
            {
                sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
                return (IDisplayDimension)doc.AddDimension2(MM(textXMm), MM(textYMm), MM(textZMm));
            }
            finally
            {
                sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevPref);
            }
        }

        /// <summary>
        /// Closes the active sketch. When autoFullyDefine = true (default in strict_gb profile),
        /// applies geometric relations + baseline/chain dimensions via SolidWorks's solver so the sketch is 100% Fully Defined!
        /// </summary>
        public static bool EndSketch(ISldWorks sw, IModelDoc2 doc, bool autoFullyDefine = true)
        {
            ISketchManager skMgr = doc.SketchManager;
            skMgr.AddToDB = false;
            bool isFullyDefined = false;

            ISketch activeSk = skMgr.ActiveSketch;
            if (activeSk != null && autoFullyDefine)
            {
                int status = activeSk.GetConstrainedStatus();
                if (status != (int)swConstrainedStatus_e.swFullyConstrained)
                {
                    bool prevPref = sw.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                    try
                    {
                        sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
                        doc.ClearSelection2(true);
                        // Pre-select model origin (0,0,0) with Mark = 6 as horizontal & vertical datum for blank planes and circular faces!
                        doc.Extension.SelectByID2("", "EXTSKETCHPOINT", 0, 0, 0, false, 6, null, 0);
                        skMgr.FullyDefineSketch(
                            true,  // All entities in sketch
                            true,  // Apply geometric relations
                            -1,    // All standard relations
                            true,  // Apply driving dimensions
                            1,     // Baseline horizontal scheme
                            null,  // Uses Mark=6 origin datum
                            1,     // Baseline vertical scheme
                            null,  // Uses Mark=6 origin datum
                            0,     // Above sketch
                            0      // Right of sketch
                        );

                        // Second pass fallback if center point on origin still needs explicit coincident/fixed relation
                        if (activeSk.GetConstrainedStatus() != (int)swConstrainedStatus_e.swFullyConstrained)
                        {
                            object[] pts = (object[])activeSk.GetSketchPoints2();
                            if (pts != null)
                            {
                                foreach (object po in pts)
                                {
                                    ISketchPoint sp = po as ISketchPoint;
                                    if (sp != null && Math.Abs(sp.X) < 1e-7 && Math.Abs(sp.Y) < 1e-7)
                                    {
                                        doc.ClearSelection2(true);
                                        sp.Select4(false, null);
                                        if (doc.Extension.SelectByID2("", "EXTSKETCHPOINT", 0, 0, 0, true, 0, null, 0))
                                            doc.SketchAddConstraints("sgCOINCIDENT");
                                        else
                                            doc.SketchAddConstraints("sgFIXED");
                                    }
                                }
                            }
                            if (activeSk.GetConstrainedStatus() != (int)swConstrainedStatus_e.swFullyConstrained)
                            {
                                doc.ClearSelection2(true);
                                doc.Extension.SelectByID2("", "EXTSKETCHPOINT", 0, 0, 0, false, 6, null, 0);
                                skMgr.FullyDefineSketch(true, true, -1, true, 1, null, 1, null, 0, 0);
                            }
                        }
                    }
                    finally
                    {
                        sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevPref);
                    }
                }
                isFullyDefined = (activeSk.GetConstrainedStatus() == (int)swConstrainedStatus_e.swFullyConstrained);
            }
            else if (activeSk != null)
            {
                isFullyDefined = (activeSk.GetConstrainedStatus() == (int)swConstrainedStatus_e.swFullyConstrained);
            }

            doc.ClearSelection2(true);
            skMgr.InsertSketch(true);
            LiveRefresh(doc, false);
            return isFullyDefined;
        }
        #endregion

        #region Solid Features (Extrude, Revolve, Fillet, Chamfer, Patterns, Mirror, Material)
        public static IFeature GetLastFeature(IModelDoc2 doc)
        {
            IFeature f = (IFeature)doc.FirstFeature();
            IFeature last = null;
            while (f != null)
            {
                last = f;
                f = (IFeature)f.GetNextFeature();
            }
            return last;
        }

        public static IFeature ExtrudeBoss(IModelDoc2 doc, double depthMm, bool midPlane = false, bool flipDir = false, bool merge = true, string featName = null)
        {
            int endCond = midPlane ? (int)swEndConditions_e.swEndCondMidPlane : (int)swEndConditions_e.swEndCondBlind;
            IFeature feat = doc.FeatureManager.FeatureExtrusion3(
                true, false, flipDir, endCond, 0, MM(depthMm), 0,
                false, false, false, false, 0, 0,
                false, false, false, false,
                merge, true, true, 0, 0, false);
            if (feat == null) throw new InvalidOperationException("ExtrudeBoss failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return feat;
        }

        public static IFeature ExtrudeCut(IModelDoc2 doc, double depthMm, bool throughAllBoth = false, bool throughAllOneWay = false, bool flipDir = false, string featName = null)
        {
            bool sd = !throughAllBoth;
            int t1 = throughAllBoth
                ? (int)swEndConditions_e.swEndCondThroughAllBoth
                : (throughAllOneWay ? (int)swEndConditions_e.swEndCondThroughAll : (int)swEndConditions_e.swEndCondBlind);
            int t2 = throughAllBoth ? (int)swEndConditions_e.swEndCondThroughAll : 0;

            IFeature feat = doc.FeatureManager.FeatureCut4(
                sd, false, flipDir, t1, t2, MM(depthMm), 0,
                false, false, false, false, 0, 0,
                false, false, false, false,
                false, true, true, false, true, false, 0, 0, false, false);
            if (feat == null && !throughAllBoth)
            {
                // Auto-recover from SolidWorks API Boss/Cut opposite default normal direction:
                // if cutting into empty air failed, re-select the sketch and flip cut direction automatically!
                IFeature skFeat = GetLastFeature(doc);
                if (skFeat != null && skFeat.GetTypeName2() == "ProfileFeature")
                {
                    doc.ClearSelection2(true);
                    skFeat.Select2(false, 0);
                    feat = doc.FeatureManager.FeatureCut4(
                        sd, false, !flipDir, t1, t2, MM(depthMm), 0,
                        false, false, false, false, 0, 0,
                        false, false, false, false,
                        false, true, true, false, true, false, 0, 0, false, false);
                }
            }
            if (feat == null) throw new InvalidOperationException("ExtrudeCut failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return feat;
        }

        public static IFeature RevolveBoss(IModelDoc2 doc, double angleDeg = 360.0, bool reverseDir = false, bool merge = true, string featName = null)
        {
            IFeature feat = doc.FeatureManager.FeatureRevolve2(
                true, true, false, false, reverseDir, false,
                (int)swEndConditions_e.swEndCondBlind, 0, DEG(angleDeg), 0,
                false, false, 0, 0, 0, 0, 0, merge, true, true);
            if (feat == null) throw new InvalidOperationException("RevolveBoss failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return feat;
        }

        public static IFeature RevolveCut(IModelDoc2 doc, double angleDeg = 360.0, bool reverseDir = false, string featName = null)
        {
            IFeature feat = doc.FeatureManager.FeatureRevolve2(
                true, true, false, true, reverseDir, false,
                (int)swEndConditions_e.swEndCondBlind, 0, DEG(angleDeg), 0,
                false, false, 0, 0, 0, 0, 0, true, true, true);
            if (feat == null) throw new InvalidOperationException("RevolveCut failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return feat;
        }

        /// <summary>
        /// Applies constant-radius fillet to currently selected edges/faces (Mark = 1 or 0).
        /// </summary>
        public static IFeature AddConstantFillet(IModelDoc2 doc, double radiusMm, string featName = null)
        {
            IFeature feat = (IFeature)doc.FeatureManager.FeatureFillet3(
                195, // Uniform radius + tangent propagation
                MM(radiusMm),
                0, 0, 0, 0, 0,
                null, null, null, null, null, null, null);
            if (feat == null) throw new InvalidOperationException("AddConstantFillet failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return feat;
        }

        /// <summary>
        /// Applies angle-distance chamfer (e.g. C2 = 2mm x 45 deg) to currently selected edges.
        /// </summary>
        public static IFeature AddChamfer(IModelDoc2 doc, double widthMm, double angleDeg = 45.0, string featName = null)
        {
            // options = 1 (AngleDistance), TangentProp = true
            IFeature feat = doc.FeatureManager.InsertFeatureChamfer(
                4, // Tangent propagation
                (int)swChamferType_e.swChamferAngleDistance,
                MM(widthMm), DEG(angleDeg), 0,
                0, 0, 0);
            if (feat == null) throw new InvalidOperationException("AddChamfer failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return feat;
        }

        public static IFeature CircularPattern(IModelDoc2 doc, IFeature axisFeat, IFeature[] seedFeatures, int count, double totalAngleDeg = 360.0, bool geometryPattern = false, string featName = null)
        {
            doc.ClearSelection2(true);
            doc.Extension.SelectByID2(axisFeat.Name, "AXIS", 0, 0, 0, false, 1, null, 0);
            foreach (IFeature sf in seedFeatures)
            {
                doc.Extension.SelectByID2(sf.Name, "BODYFEATURE", 0, 0, 0, true, 4, null, 0);
            }
            IFeature pat = doc.FeatureManager.FeatureCircularPattern4(
                count, DEG(totalAngleDeg), false, "NULL", geometryPattern, true, false);
            if (pat == null) throw new InvalidOperationException("CircularPattern failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) pat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return pat;
        }

        public static IFeature MirrorFeatures(IModelDoc2 doc, int mirrorDatumPlaneIndex, IFeature[] seedFeatures, string featName = null)
        {
            doc.ClearSelection2(true);
            foreach (IFeature sf in seedFeatures)
            {
                doc.Extension.SelectByID2(sf.Name, "BODYFEATURE", 0, 0, 0, true, 1, null, 0);
            }
            SelectDatumPlane(doc, mirrorDatumPlaneIndex, true, 2);
            IFeature mir = (IFeature)doc.FeatureManager.InsertMirrorFeature2(false, false, false, false, 0);
            if (mir == null) throw new InvalidOperationException("MirrorFeatures failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) mir.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return mir;
        }
        #endregion

        #region Advanced v3.0 Features: GB HoleWizard, Helix/Sweep, Loft, Shell & Rib
        /// <summary>
        /// Places 1..N standard GB (with ISO fallback) Tapped Holes (螺纹孔, e.g. "M6", "M8", "M10") on a planar face at exact local sketch (xMm, yMm) points.
        /// Automatically includes SolidWorks standard tap drill & cosmetic thread, and fully defines hole position points when autoFullyDefine=true.
        /// </summary>
        private static string NormalizeGbTapSize(string rawSize)
        {
            if (string.IsNullOrEmpty(rawSize)) return "M8x1.25";
            string s = rawSize.Trim();
            if (s.IndexOf('x') >= 0 || s.IndexOf('X') >= 0) return s.Replace('X', 'x');
            string u = s.ToUpperInvariant();
            if (u == "M3") return "M3x0.5";
            if (u == "M4") return "M4x0.7";
            if (u == "M5") return "M5x0.8";
            if (u == "M6") return "M6x1.0";
            if (u == "M8") return "M8x1.25";
            if (u == "M10") return "M10x1.5";
            if (u == "M12") return "M12x1.75";
            if (u == "M14") return "M14x2.0";
            if (u == "M16") return "M16x2.0";
            if (u == "M20") return "M20x2.5";
            if (u == "M24") return "M24x3.0";
            return s;
        }

        public static IFeature AddGbTappedHoles(
            ISldWorks sw, IModelDoc2 doc, IFace2 targetFace, double[,] holeXYMm,
            string sizeStr = "M8", double depthMm = 16.0, bool throughAll = false,
            double threadDepthMm = 0.0, bool autoFullyDefine = true, string featName = null)
        {
            if (targetFace == null) throw new ArgumentNullException("targetFace");
            if (holeXYMm == null || holeXYMm.GetLength(0) == 0) throw new ArgumentException("holeXYMm must contain at least one [x,y] row.");
            sizeStr = NormalizeGbTapSize(sizeStr);

            SelectEntity(doc, targetFace, false, 0);
            short endCond = (short)(throughAll ? swEndConditions_e.swEndCondThroughAll : swEndConditions_e.swEndCondBlind);
            double holeDepthM = throughAll ? 0.0 : MM(depthMm);
            double thdDepthM = (threadDepthMm > 0) ? MM(threadDepthMm) : (throughAll ? 0.0 : MM(Math.Max(4.0, depthMm * 0.8)));

            // Try GB Standard first; pass -1.0 for Diameter/Length so HoleWizard5 looks up exact GB tap drill diameter (e.g. 6.8mm for M8x1.25)!
            double thdEndCond = throughAll ? (double)swEndConditions_e.swEndCondThroughAll : (double)swEndConditions_e.swEndCondBlind;
            IFeature hw = doc.FeatureManager.HoleWizard5(
                (int)swWzdGeneralHoleTypes_e.swWzdTap,
                (int)swWzdHoleStandards_e.swStandardGB,
                (int)swWzdHoleStandardFastenerTypes_e.swStandardGBTappedHole,
                sizeStr, endCond, -1.0, holeDepthM, -1.0,
                thdEndCond, thdDepthM, 1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                "", false, true, true, true, true, false);

            if (hw == null)
            {
                SelectEntity(doc, targetFace, false, 0);
                hw = doc.FeatureManager.HoleWizard5(
                    (int)swWzdGeneralHoleTypes_e.swWzdTap,
                    (int)swWzdHoleStandards_e.swStandardISO,
                    (int)swWzdHoleStandardFastenerTypes_e.swStandardISOTappedHole,
                    sizeStr, endCond, -1.0, holeDepthM, -1.0,
                    thdEndCond, thdDepthM, 1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                    "", false, true, true, true, true, false);
            }
            if (hw == null) throw new InvalidOperationException("HoleWizard5 (Tapped Hole " + sizeStr + ") failed.");

            RepositionHoleWizardPoints(sw, doc, hw, holeXYMm, autoFullyDefine);
            if (!string.IsNullOrEmpty(featName)) hw.Name = featName;
            doc.EditRebuild3();
            LiveRefresh(doc, false);
            return hw;
        }

        /// <summary>
        /// Places 1..N standard GB Socket-Head Counterbore Holes (国标内六角圆柱头沉头孔, e.g. "M6", "M8") on a planar face at exact local (xMm, yMm) points.
        /// </summary>
        public static IFeature AddGbCounterboreHoles(
            ISldWorks sw, IModelDoc2 doc, IFace2 targetFace, double[,] holeXYMm,
            string sizeStr = "M6", double depthMm = 0.0, bool throughAll = true,
            bool autoFullyDefine = true, string featName = null)
        {
            if (targetFace == null) throw new ArgumentNullException("targetFace");
            if (holeXYMm == null || holeXYMm.GetLength(0) == 0) throw new ArgumentException("holeXYMm must contain at least one [x,y] row.");

            SelectEntity(doc, targetFace, false, 0);
            short endCond = (short)(throughAll ? swEndConditions_e.swEndCondThroughAll : swEndConditions_e.swEndCondBlind);
            double holeDepthM = throughAll ? 0.0 : MM(depthMm);

            // Pass -1.0 for standard lookup fields so both through-all and blind counterbores pull exact GB dimensions cleanly (0 warnings!)
            IFeature hw = doc.FeatureManager.HoleWizard5(
                (int)swWzdGeneralHoleTypes_e.swWzdCounterBore,
                (int)swWzdHoleStandards_e.swStandardGB,
                (int)swWzdHoleStandardFastenerTypes_e.swStandardGBHexagonSocketHeadCapScrews,
                sizeStr, endCond, -1.0, holeDepthM, -1.0,
                -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                "", false, true, true, true, true, false);

            if (hw == null)
            {
                SelectEntity(doc, targetFace, false, 0);
                hw = doc.FeatureManager.HoleWizard5(
                    (int)swWzdGeneralHoleTypes_e.swWzdCounterBore,
                    (int)swWzdHoleStandards_e.swStandardISO,
                    (int)swWzdHoleStandardFastenerTypes_e.swStandardISOSocketHeadCap,
                    sizeStr, endCond, -1.0, holeDepthM, -1.0,
                    -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                    "", false, true, true, true, true, false);
            }
            if (hw == null) throw new InvalidOperationException("HoleWizard5 (Counterbore " + sizeStr + ") failed.");

            RepositionHoleWizardPoints(sw, doc, hw, holeXYMm, autoFullyDefine, false);
            if (!string.IsNullOrEmpty(featName)) hw.Name = featName;
            doc.EditRebuild3();
            LiveRefresh(doc, false);
            return hw;
        }

        /// <summary>
        /// Places 1..N GB Tapped Holes on ANY planar face (including side XZ/YZ or tilted faces) using 3D world coordinates [xMm, yMm, zMm].
        /// Automatically transforms 3D coordinates via ModelToSketchTransform so side/angled holes never misalign!
        /// </summary>
        public static IFeature AddGbTappedHoles3D(
            ISldWorks sw, IModelDoc2 doc, IFace2 targetFace, double[,] holeXYZMm,
            string sizeStr = "M8", double depthMm = 16.0, bool throughAll = false,
            double threadDepthMm = 0.0, bool autoFullyDefine = true, string featName = null)
        {
            if (targetFace == null) throw new ArgumentNullException("targetFace");
            if (holeXYZMm == null || holeXYZMm.GetLength(0) == 0 || holeXYZMm.GetLength(1) < 3)
                throw new ArgumentException("holeXYZMm must be an N x 3 array of [xMm, yMm, zMm].");
            sizeStr = NormalizeGbTapSize(sizeStr);

            SelectEntity(doc, targetFace, false, 0);
            short endCond = (short)(throughAll ? swEndConditions_e.swEndCondThroughAll : swEndConditions_e.swEndCondBlind);
            double holeDepthM = throughAll ? 0.0 : MM(depthMm);
            double thdDepthM = (threadDepthMm > 0) ? MM(threadDepthMm) : (throughAll ? 0.0 : MM(Math.Max(4.0, depthMm * 0.8)));
            double thdEndCond = throughAll ? (double)swEndConditions_e.swEndCondThroughAll : (double)swEndConditions_e.swEndCondBlind;

            IFeature hw = doc.FeatureManager.HoleWizard5(
                (int)swWzdGeneralHoleTypes_e.swWzdTap,
                (int)swWzdHoleStandards_e.swStandardGB,
                (int)swWzdHoleStandardFastenerTypes_e.swStandardGBTappedHole,
                sizeStr, endCond, -1.0, holeDepthM, -1.0,
                thdEndCond, thdDepthM, 1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                "", false, true, true, true, true, false);
            if (hw == null)
            {
                SelectEntity(doc, targetFace, false, 0);
                hw = doc.FeatureManager.HoleWizard5(
                    (int)swWzdGeneralHoleTypes_e.swWzdTap,
                    (int)swWzdHoleStandards_e.swStandardISO,
                    (int)swWzdHoleStandardFastenerTypes_e.swStandardISOTappedHole,
                    sizeStr, endCond, -1.0, holeDepthM, -1.0,
                    thdEndCond, thdDepthM, 1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                    "", false, true, true, true, true, false);
            }
            if (hw == null) throw new InvalidOperationException("HoleWizard5 3D (Tapped " + sizeStr + ") failed.");

            RepositionHoleWizardPoints(sw, doc, hw, holeXYZMm, autoFullyDefine, true);
            if (!string.IsNullOrEmpty(featName)) hw.Name = featName;
            doc.EditRebuild3();
            LiveRefresh(doc, false);
            return hw;
        }

        /// <summary>
        /// Places 1..N GB Counterbore Holes on ANY planar face (including side/tilted faces) using 3D world coordinates [xMm, yMm, zMm].
        /// </summary>
        public static IFeature AddGbCounterboreHoles3D(
            ISldWorks sw, IModelDoc2 doc, IFace2 targetFace, double[,] holeXYZMm,
            string sizeStr = "M6", double depthMm = 0.0, bool throughAll = true,
            bool autoFullyDefine = true, string featName = null)
        {
            if (targetFace == null) throw new ArgumentNullException("targetFace");
            if (holeXYZMm == null || holeXYZMm.GetLength(0) == 0 || holeXYZMm.GetLength(1) < 3)
                throw new ArgumentException("holeXYZMm must be an N x 3 array of [xMm, yMm, zMm].");

            SelectEntity(doc, targetFace, false, 0);
            short endCond = (short)(throughAll ? swEndConditions_e.swEndCondThroughAll : swEndConditions_e.swEndCondBlind);
            double holeDepthM = throughAll ? 0.0 : MM(depthMm);

            IFeature hw = doc.FeatureManager.HoleWizard5(
                (int)swWzdGeneralHoleTypes_e.swWzdCounterBore,
                (int)swWzdHoleStandards_e.swStandardGB,
                (int)swWzdHoleStandardFastenerTypes_e.swStandardGBHexagonSocketHeadCapScrews,
                sizeStr, endCond, -1.0, holeDepthM, -1.0,
                -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                "", false, true, true, true, true, false);
            if (hw == null)
            {
                SelectEntity(doc, targetFace, false, 0);
                hw = doc.FeatureManager.HoleWizard5(
                    (int)swWzdGeneralHoleTypes_e.swWzdCounterBore,
                    (int)swWzdHoleStandards_e.swStandardISO,
                    (int)swWzdHoleStandardFastenerTypes_e.swStandardISOSocketHeadCap,
                    sizeStr, endCond, -1.0, holeDepthM, -1.0,
                    -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                    "", false, true, true, true, true, false);
            }
            if (hw == null) throw new InvalidOperationException("HoleWizard5 3D (Counterbore " + sizeStr + ") failed.");

            RepositionHoleWizardPoints(sw, doc, hw, holeXYZMm, autoFullyDefine, true);
            if (!string.IsNullOrEmpty(featName)) hw.Name = featName;
            doc.EditRebuild3();
            LiveRefresh(doc, false);
            return hw;
        }

        private static void RepositionHoleWizardPoints(ISldWorks sw, IModelDoc2 doc, IFeature hwFeat, double[,] holeCoordsMm, bool autoFullyDefine, bool isWorld3D = false)
        {
            // First sub-feature of HoleWizard5 is the 2D/3D point placement sketch
            IFeature posSkFeat = (IFeature)hwFeat.GetFirstSubFeature();
            if (posSkFeat == null) return;
            doc.ClearSelection2(true);
            posSkFeat.Select2(false, 0);
            doc.EditSketch();

            ISketch sk = doc.SketchManager.ActiveSketch;
            if (sk != null)
            {
                // Delete the auto-generated default point(s)
                object[] pts = (object[])sk.GetSketchPoints2();
                if (pts != null && pts.Length > 0)
                {
                    doc.ClearSelection2(true);
                    bool anySel = false;
                    foreach (object po in pts)
                    {
                        ISketchPoint sp = po as ISketchPoint;
                        if (sp != null)
                        {
                            if (sp.Select4(anySel, null)) anySel = true;
                        }
                    }
                    if (anySel) doc.EditDelete();
                }

                IMathUtility math = isWorld3D ? (IMathUtility)sw.GetMathUtility() : null;
                IMathTransform m2s = isWorld3D ? sk.ModelToSketchTransform : null;

                // Insert exact requested hole center points
                int count = holeCoordsMm.GetLength(0);
                for (int i = 0; i < count; i++)
                {
                    if (isWorld3D && math != null && m2s != null)
                    {
                        IMathPoint mp = (IMathPoint)math.CreatePoint(new double[] {
                            MM(holeCoordsMm[i, 0]), MM(holeCoordsMm[i, 1]), MM(holeCoordsMm[i, 2])
                        });
                        IMathPoint lp = (IMathPoint)mp.MultiplyTransform(m2s);
                        double[] arr = (double[])lp.ArrayData;
                        doc.SketchManager.CreatePoint(arr[0], arr[1], 0.0);
                    }
                    else
                    {
                        doc.SketchManager.CreatePoint(MM(holeCoordsMm[i, 0]), MM(holeCoordsMm[i, 1]), 0.0);
                    }
                }
            }
            EndSketch(sw, doc, autoFullyDefine);
        }

        /// <summary>
        /// Assigns a real SolidWorks material from the local SolidWorks Materials database so MassKg and FeatureManager Tree material are accurate.
        /// Supports Chinese mechanical aliases: "45钢"/"45", "HT200"/"灰铸铁", "Q235"/"碳钢", "合金钢", "304", "6061"/"铝合金", "黄铜", "ABS", "尼龙".
        /// </summary>
        public static bool SetMaterial(IModelDoc2 doc, string materialAlias = "45钢", string customDbPath = null)
        {
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART) return false;
            IPartDoc part = (IPartDoc)doc;

            string db = customDbPath;
            if (string.IsNullOrEmpty(db))
            {
                string swInstallDir = null;
                try
                {
                    if (_lastSw != null) swInstallDir = _lastSw.GetExecutablePath();
                }
                catch { }
                if (!string.IsNullOrEmpty(swInstallDir) && Directory.Exists(swInstallDir))
                {
                    string cnDb = Path.Combine(swInstallDir, @"lang\chinese-simplified\sldmaterials\solidworks materials.sldmat");
                    string enDb = Path.Combine(swInstallDir, @"lang\english\sldmaterials\solidworks materials.sldmat");
                    if (File.Exists(cnDb)) db = cnDb;
                    else if (File.Exists(enDb)) db = enDb;
                }
                if (string.IsNullOrEmpty(db)) db = "solidworks materials.sldmat";
            }

            string m = (materialAlias ?? "45钢").Trim();
            string u = m.ToUpperInvariant();
            string targetMat = m;
            if (u == "45" || m == "45钢" || u == "1045") targetMat = "AISI 1045 钢，冷拔";
            else if (u == "HT200" || u == "HT250" || m.Contains("灰铸铁") || m.Contains("铸铁")) targetMat = "灰铸铁";
            else if (u == "Q235" || u == "Q235A" || m.Contains("碳钢")) targetMat = "普通碳钢";
            else if (m.Contains("合金钢") || u == "40CR") targetMat = "合金钢";
            else if (u == "304" || m.Contains("不锈钢")) targetMat = "AISI 304";
            else if (u == "6061" || m.Contains("铝")) targetMat = "6061 合金";
            else if (m.Contains("黄铜")) targetMat = "黄铜";
            else if (u == "ABS") targetMat = "ABS";
            else if (m.Contains("尼龙")) targetMat = "尼龙 101";

            part.SetMaterialPropertyName2("", db, targetMat);
            string applied = part.GetMaterialPropertyName2("", out db);
            if (string.IsNullOrEmpty(applied))
            {
                // Fallback to English library name if running English UI
                if (u == "45" || m == "45钢") part.SetMaterialPropertyName2("", "solidworks materials.sldmat", "Plain Carbon Steel");
                else if (u == "HT200") part.SetMaterialPropertyName2("", "solidworks materials.sldmat", "Gray Cast Iron");
                else if (u == "6061") part.SetMaterialPropertyName2("", "solidworks materials.sldmat", "6061 Alloy");
                else part.SetMaterialPropertyName2("", "solidworks materials.sldmat", m);
                applied = part.GetMaterialPropertyName2("", out db);
            }
            doc.EditRebuild3();
            return !string.IsNullOrEmpty(applied);
        }

        /// <summary>
        /// Creates a constant-pitch 3D Helix curve feature on the specified datum plane (0=Front, 1=Top, 2=Right).
        /// </summary>
        public static IFeature AddHelixCurve(
            ISldWorks sw, IModelDoc2 doc, int basePlaneIndex, double pitchCircleDiaMm,
            double pitchMm, double revolutions, bool clockwise = true, bool reversed = false,
            double startAngleDeg = 0.0, bool autoFullyDefine = true, string featName = null)
        {
            BeginSketchOnPlane(doc, basePlaneIndex, false);
            doc.SketchManager.CreateCircleByRadius(0, 0, 0, MM(0.5 * pitchCircleDiaMm));
            EndSketch(sw, doc, autoFullyDefine);

            IFeature circleSk = GetLastFeature(doc);
            doc.ClearSelection2(true);
            circleSk.Select2(false, 0);

            // Helixdef = 0 -> Pitch & Revolution
            doc.InsertHelix(reversed, clockwise, false, false, 0, 0.0, MM(pitchMm), revolutions, 0.0, DEG(startAngleDeg));
            IFeature helix = GetLastFeature(doc);
            if (helix == null) throw new InvalidOperationException("InsertHelix failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) helix.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return helix;
        }

        /// <summary>
        /// Sweeps a circular cross-section (wireDiaMm) directly along any 2D/3D path sketch or Helix curve (zero profile sketch needed!).
        /// Ideal for helical springs, bent pipes, O-rings, and wireframes.
        /// </summary>
        public static IFeature SweepCircularBoss(IModelDoc2 doc, IFeature pathFeat, double wireDiaMm, bool merge = true, string featName = null)
        {
            if (pathFeat == null) throw new ArgumentNullException("pathFeat");
            doc.ClearSelection2(true);
            SelectData sd = (SelectData)((ISelectionMgr)doc.SelectionManager).CreateSelectData();
            sd.Mark = 4; // Mark 4 = Sweep Path
            pathFeat.Select2(false, 4);

            IFeature feat = doc.FeatureManager.InsertProtrusionSwept4(
                false, false, 0, false, false, 0, 0,
                false, 0, 0, 0, 0, merge, true, true, 0, true,
                true, MM(wireDiaMm), 0);
            if (feat == null) throw new InvalidOperationException("SweepCircularBoss failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return feat;
        }

        /// <summary>
        /// Sweeps a custom profile sketch (Mark=1) along a path sketch or Helix curve (Mark=4).
        /// </summary>
        public static IFeature SweepProfileBoss(IModelDoc2 doc, IFeature profileSketchFeat, IFeature pathFeat, bool merge = true, string featName = null)
        {
            if (profileSketchFeat == null || pathFeat == null) throw new ArgumentNullException("profileSketchFeat/pathFeat");
            doc.ClearSelection2(true);
            profileSketchFeat.Select2(false, 1); // Mark 1 = Profile
            pathFeat.Select2(true, 4);           // Mark 4 = Path

            IFeature feat = doc.FeatureManager.InsertProtrusionSwept4(
                false, false, 0, false, false, 0, 0,
                false, 0, 0, 0, 0, merge, true, true, 0, true,
                false, 0.0, 0);
            if (feat == null) throw new InvalidOperationException("SweepProfileBoss failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return feat;
        }

        /// <summary>
        /// One-call parametric 3D Helical Compression Spring generator (圆柱螺旋压缩弹簧一键建模).
        /// </summary>
        public static IModelDoc2 BuildHelicalSpring(
            ISldWorks sw, double meanDiaMm, double wireDiaMm, double pitchMm, double revolutions,
            string savePath = null, bool autoFullyDefine = true)
        {
            IModelDoc2 doc = NewPart(sw);
            IFeature helix = AddHelixCurve(sw, doc, 1, meanDiaMm, pitchMm, revolutions, true, false, 0.0, autoFullyDefine, "弹簧螺旋线");
            SweepCircularBoss(doc, helix, wireDiaMm, true, "弹簧丝扫描实体");
            if (!string.IsNullOrEmpty(savePath))
            {
                SaveDocument(doc, savePath);
            }
            return doc;
        }

        /// <summary>
        /// Creates a multi-section Loft Boss (放样凸台) across 2+ ordered profile sketches (and optional guide curves).
        /// </summary>
        public static IFeature LoftBoss(IModelDoc2 doc, IFeature[] profileSketches, IFeature[] guideCurves = null, bool closed = false, bool merge = true, string featName = null)
        {
            if (profileSketches == null || profileSketches.Length < 2)
                throw new ArgumentException("LoftBoss requires at least 2 profile sketches.");
            doc.ClearSelection2(true);
            for (int i = 0; i < profileSketches.Length; i++)
            {
                profileSketches[i].Select2(i > 0, 1); // Mark 1 = Loft Profiles
            }
            if (guideCurves != null)
            {
                foreach (IFeature gc in guideCurves)
                {
                    if (gc != null) gc.Select2(true, 2); // Mark 2 = Guide Curves
                }
            }
            IFeature feat = doc.FeatureManager.InsertProtrusionBlend2(
                closed, true, false, 1.0, 0, 0, 1.0, 1.0, true, true,
                false, 0, 0, 0, merge, true, true, 0);
            if (feat == null) throw new InvalidOperationException("LoftBoss failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return feat;
        }

        /// <summary>
        /// Hollows a solid body into a thin-walled shell (抽壳), removing the specified open face(s).
        /// </summary>
        public static IFeature AddShell(IModelDoc2 doc, IFace2[] facesToRemove, double wallThicknessMm, bool outward = false, string featName = null)
        {
            doc.ClearSelection2(true);
            if (facesToRemove != null)
            {
                for (int i = 0; i < facesToRemove.Length; i++)
                {
                    if (facesToRemove[i] != null) SelectEntity(doc, facesToRemove[i], i > 0, 1);
                }
            }
            doc.InsertFeatureShell(MM(wallThicknessMm), outward);
            IFeature feat = GetLastFeature(doc);
            if (feat == null) throw new InvalidOperationException("AddShell failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return feat;
        }

        /// <summary>
        /// Creates a structural stiffener Rib (加强筋) from an open contour sketch.
        /// </summary>
        public static IFeature AddRib(IModelDoc2 doc, IFeature ribSketchFeat, double thicknessMm, bool bothSides = true, bool flipMaterialDir = false, bool normalToSketch = false, string featName = null)
        {
            if (ribSketchFeat == null) throw new ArgumentNullException("ribSketchFeat");
            doc.ClearSelection2(true);
            ribSketchFeat.Select2(false, 0);
            doc.FeatureManager.InsertRib(bothSides, false, MM(thicknessMm), 1, flipMaterialDir, false, false, 0.0, normalToSketch, false);
            IFeature feat = GetLastFeature(doc);
            if (feat == null) throw new InvalidOperationException("AddRib failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return feat;
        }
        #endregion

        #region Assembly Mates & Interference Verification (.SLDASM)
        public static IComponent2 InsertComponent(IModelDoc2 asmDoc, ISldWorks sw, string partPath, double xMm, double yMm, double zMm, bool fixComponent = false)
        {
            _lastSw = sw;
            string full = ResolveOutputPath(partPath);
            if (!File.Exists(full) && File.Exists(Path.GetFullPath(partPath))) full = Path.GetFullPath(partPath);
            if (!File.Exists(full)) throw new FileNotFoundException("Component part not found: " + full);

            // Ensure component document is loaded in memory first (SolidWorks API requirement for AddComponent5)
            int errs = 0, warns = 0;
            sw.OpenDoc6(full, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errs, ref warns);
            sw.ActivateDoc3(asmDoc.GetTitle(), true, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errs);

            IAssemblyDoc asm = (IAssemblyDoc)asmDoc;
            IComponent2 comp = asm.AddComponent5(
                full,
                (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig,
                "", false, "", MM(xMm), MM(yMm), MM(zMm));
            if (comp == null) throw new InvalidOperationException("AddComponent5 failed for: " + full);

            asmDoc.ClearSelection2(true);
            comp.Select4(false, null, false);
            if (fixComponent) asm.FixComponent();
            else asm.UnfixComponent();
            asmDoc.ClearSelection2(true);
            LiveRefresh(asmDoc, true);
            return comp;
        }

        /// <summary>
        /// Selects a component's standard datum plane (0=Front, 1=Top, 2=Right) directly via IComponent2.FirstFeature (zero fragile string paths!).
        /// </summary>
        public static bool SelectComponentDatumPlane(IModelDoc2 asmDoc, IComponent2 comp, int planeIndex, bool append = false, int mark = 1)
        {
            if (comp == null) return false;
            if (!append) asmDoc.ClearSelection2(true);
            IFeature f = (IFeature)comp.FirstFeature();
            int idx = 0;
            while (f != null)
            {
                if (f.GetTypeName2() == "RefPlane")
                {
                    if (idx == planeIndex)
                    {
                        SelectData sd = (SelectData)((ISelectionMgr)asmDoc.SelectionManager).CreateSelectData();
                        sd.Mark = mark;
                        return ((IEntity)f).Select4(append, sd);
                    }
                    idx++;
                }
                f = (IFeature)f.GetNextFeature();
            }
            return false;
        }

        /// <summary>
        /// Selects a component's cylindrical face matching radiusMm (for Concentric Mates) directly via IComponent2.GetBodies3 (zero string paths!).
        /// </summary>
        public static bool SelectComponentCylindricalFace(IModelDoc2 asmDoc, IComponent2 comp, double radiusMm, double tolMm = 0.5, bool append = false, int mark = 1)
        {
            if (comp == null) return false;
            if (!append) asmDoc.ClearSelection2(true);
            object bodyInfo;
            object[] bodies = (object[])comp.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo);
            if (bodies == null) return false;
            foreach (object bo in bodies)
            {
                IBody2 body = bo as IBody2;
                if (body == null) continue;
                object[] faces = (object[])body.GetFaces();
                if (faces == null) continue;
                foreach (object fo in faces)
                {
                    IFace2 face = fo as IFace2;
                    if (face == null) continue;
                    ISurface surf = (ISurface)face.GetSurface();
                    if (surf == null || !surf.IsCylinder()) continue;
                    double[] cp = (double[])surf.CylinderParams; // [ox, oy, oz, ax, ay, az, radius]
                    if (cp != null && cp.Length >= 7 && Math.Abs(M2MM(cp[6]) - radiusMm) <= tolMm)
                    {
                        return SelectEntity(asmDoc, face, append, mark);
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Selects a component's planar face whose local outward normal aligns with (nx, ny, nz) and optional extreme/target offset (in part local mm).
        /// Ideal for Coincident / Distance Mates between parts in .SLDASM!
        /// </summary>
        public static bool SelectComponentPlanarFace(IModelDoc2 asmDoc, IComponent2 comp, double nx, double ny, double nz, double? targetLocalOffsetMm = null, double tolMm = 1.5, bool append = false, int mark = 1)
        {
            if (comp == null) return false;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-9) return false;
            nx /= len; ny /= len; nz /= len;

            IFace2 best = null;
            double bestScore = double.NegativeInfinity;
            object bodyInfo;
            object[] bodies = (object[])comp.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo);
            if (bodies == null) return false;

            foreach (object bo in bodies)
            {
                IBody2 body = bo as IBody2;
                if (body == null) continue;
                object[] faces = (object[])body.GetFaces();
                if (faces == null) continue;
                foreach (object fo in faces)
                {
                    IFace2 face = fo as IFace2;
                    if (face == null) continue;
                    ISurface surf = (ISurface)face.GetSurface();
                    if (surf == null || !surf.IsPlane()) continue;
                    double[] p = (double[])surf.PlaneParams;
                    if (p == null || p.Length < 6) continue;
                    double fnx = p[0], fny = p[1], fnz = p[2];
                    if (face.FaceInSurfaceSense()) { fnx = -fnx; fny = -fny; fnz = -fnz; }
                    if (fnx * nx + fny * ny + fnz * nz < 0.96) continue;

                    double[] box = (double[])face.GetBox();
                    double projMm = M2MM(0.5 * (box[0] + box[3]) * nx + 0.5 * (box[1] + box[4]) * ny + 0.5 * (box[2] + box[5]) * nz);
                    if (targetLocalOffsetMm.HasValue)
                    {
                        double diff = Math.Abs(projMm - targetLocalOffsetMm.Value);
                        if (diff <= tolMm)
                        {
                            double score = face.GetArea() - diff * 1e-6;
                            if (score > bestScore) { bestScore = score; best = face; }
                        }
                    }
                    else if (projMm > bestScore)
                    {
                        bestScore = projMm;
                        best = face;
                    }
                }
            }
            return best != null && SelectEntity(asmDoc, best, append, mark);
        }

        /// <summary>
        /// Adds standard assembly mate (Coincident, Concentric, Distance, Parallel, Perpendicular) to the 2 currently selected entities (Mark = 1).
        /// </summary>
        public static IMate2 AddMateOnSelected(
            IModelDoc2 asmDoc,
            swMateType_e mateType,
            swMateAlign_e align = swMateAlign_e.swMateAlignALIGNED,
            double distanceMm = 0,
            double angleDeg = 0,
            bool flipDimension = false)
        {
            IAssemblyDoc asm = (IAssemblyDoc)asmDoc;
            int mateErr = 0;
            IMate2 mate = asm.AddMate5(
                (int)mateType,
                (int)align,
                flipDimension,
                MM(distanceMm), MM(distanceMm), MM(distanceMm),
                0, 0,
                DEG(angleDeg), DEG(angleDeg), DEG(angleDeg),
                false, false, 0, out mateErr);
            asmDoc.ClearSelection2(true);
            if (mate == null || mateErr > 1)
            {
                throw new InvalidOperationException("AddMate5 failed with error code: " + mateErr);
            }
            asmDoc.EditRebuild3();
            LiveRefresh(asmDoc, false);
            return mate;
        }

        public static int CountAssemblyInterferences(IModelDoc2 asmDoc)
        {
            if (asmDoc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY) return 0;
            IAssemblyDoc asm = (IAssemblyDoc)asmDoc;
            IInterferenceDetectionMgr mgr = asm.InterferenceDetectionManager;
            if (mgr == null) return 0;
            try
            {
                mgr.TreatCoincidenceAsInterference = false;
                mgr.TreatSubAssembliesAsComponents = true;
                mgr.IncludeMultibodyPartInterferences = true;
                object[] list = (object[])mgr.GetInterferences();
                int count = (list != null) ? list.Length : 0;
                mgr.Done();
                return count;
            }
            catch
            {
                try { mgr.Done(); } catch { }
                return 0;
            }
        }
        #endregion

        #region v4.0 Persistent B-Rep Naming, Multi-Criteria Face Query, Coordinate-System Mates & Sheet Metal
        /// <summary>
        /// Writes a persistent name tag directly onto a Part B-Rep face or edge (stored inside .SLDPRT!).
        /// Eliminates fragile normal/coordinate guessing in complex multi-part assemblies.
        /// </summary>
        public static bool TagEntity(IModelDoc2 partDoc, object faceOrEdge, string tagName)
        {
            if (partDoc == null || faceOrEdge == null || string.IsNullOrEmpty(tagName)) return false;
            if (partDoc.GetType() != (int)swDocumentTypes_e.swDocPART) return false;
            return ((IPartDoc)partDoc).SetEntityName(faceOrEdge, tagName);
        }

        /// <summary>
        /// Retrieves a previously tagged face/edge inside a Part document by its persistent entity name.
        /// </summary>
        public static object FindTaggedEntity(IModelDoc2 partDoc, string tagName, swSelectType_e selType = swSelectType_e.swSelFACES)
        {
            if (partDoc == null || string.IsNullOrEmpty(tagName)) return null;
            if (partDoc.GetType() != (int)swDocumentTypes_e.swDocPART) return null;
            return ((IPartDoc)partDoc).GetEntityByName(tagName, (int)selType);
        }

        /// <summary>
        /// Deterministically selects a component's persistently tagged face/edge in an Assembly (.SLDASM) via GetCorrespondingEntity.
        /// 100% immune to face-ID shifts or multiple parallel surfaces in large assemblies!
        /// </summary>
        public static bool SelectComponentTaggedEntity(
            IModelDoc2 asmDoc, IComponent2 comp, string tagName,
            swSelectType_e selType = swSelectType_e.swSelFACES, bool append = false, int mark = 1)
        {
            if (asmDoc == null || comp == null || string.IsNullOrEmpty(tagName)) return false;
            IModelDoc2 compDoc = (IModelDoc2)comp.GetModelDoc2();
            if (compDoc == null || compDoc.GetType() != (int)swDocumentTypes_e.swDocPART) return false;
            object rawEnt = ((IPartDoc)compDoc).GetEntityByName(tagName, (int)selType);
            if (rawEnt == null) return false;
            object asmEnt = comp.GetCorrespondingEntity(rawEnt);
            if (asmEnt == null) return false;
            return SelectEntity(asmDoc, asmEnt, append, mark);
        }

        /// <summary>
        /// Multi-criteria planar face disambiguator: filters by outward normal, optional owning feature name substring,
        /// and picks the planar face whose 3D bounding-box centroid is nearest to (targetXMm, targetYMm, targetZMm).
        /// Ideal for untagged/imported parts with multiple parallel steps or pockets.
        /// </summary>
        public static IFace2 FindPlanarFaceNear(
            IModelDoc2 doc, double nx, double ny, double nz,
            double targetXMm, double targetYMm, double targetZMm,
            string ownerFeatureNameContains = null)
        {
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-9) return null;
            nx /= len; ny /= len; nz /= len;

            IFace2 best = null;
            double bestDistSq = double.PositiveInfinity;

            foreach (IBody2 body in GetSolidBodies(doc))
            {
                object[] faces = (object[])body.GetFaces();
                if (faces == null) continue;
                foreach (object fo in faces)
                {
                    IFace2 face = fo as IFace2;
                    if (face == null) continue;
                    ISurface surf = (ISurface)face.GetSurface();
                    if (surf == null || !surf.IsPlane()) continue;
                    double[] p = (double[])surf.PlaneParams;
                    if (p == null || p.Length < 6) continue;
                    double fnx = p[0], fny = p[1], fnz = p[2];
                    if (face.FaceInSurfaceSense()) { fnx = -fnx; fny = -fny; fnz = -fnz; }
                    if (fnx * nx + fny * ny + fnz * nz < 0.96) continue;

                    if (!string.IsNullOrEmpty(ownerFeatureNameContains))
                    {
                        IFeature owner = (IFeature)face.GetFeature();
                        if (owner == null || owner.Name.IndexOf(ownerFeatureNameContains, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }

                    double[] box = (double[])face.GetBox();
                    if (box == null || box.Length < 6) continue;
                    double cx = M2MM(0.5 * (box[0] + box[3]));
                    double cy = M2MM(0.5 * (box[1] + box[4]));
                    double cz = M2MM(0.5 * (box[2] + box[5]));
                    double d2 = (cx - targetXMm) * (cx - targetXMm) + (cy - targetYMm) * (cy - targetYMm) + (cz - targetZMm) * (cz - targetZMm);
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        best = face;
                    }
                }
            }
            return best;
        }

        /// <summary>
        /// Multi-criteria planar face selector inside an Assembly component (filters by local normal, optional owning feature name, and nearest 3D local centroid).
        /// </summary>
        public static bool SelectComponentFaceNear(
            IModelDoc2 asmDoc, IComponent2 comp, double nx, double ny, double nz,
            double localXMm, double localYMm, double localZMm,
            string ownerFeatureNameContains = null, bool append = false, int mark = 1)
        {
            if (asmDoc == null || comp == null) return false;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-9) return false;
            nx /= len; ny /= len; nz /= len;

            IFace2 best = null;
            double bestDistSq = double.PositiveInfinity;
            object bodyInfo;
            object[] bodies = (object[])comp.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo);
            if (bodies == null) return false;

            foreach (object bo in bodies)
            {
                IBody2 body = bo as IBody2;
                if (body == null) continue;
                object[] faces = (object[])body.GetFaces();
                if (faces == null) continue;
                foreach (object fo in faces)
                {
                    IFace2 face = fo as IFace2;
                    if (face == null) continue;
                    ISurface surf = (ISurface)face.GetSurface();
                    if (surf == null || !surf.IsPlane()) continue;
                    double[] p = (double[])surf.PlaneParams;
                    if (p == null || p.Length < 6) continue;
                    double fnx = p[0], fny = p[1], fnz = p[2];
                    if (face.FaceInSurfaceSense()) { fnx = -fnx; fny = -fny; fnz = -fnz; }
                    if (fnx * nx + fny * ny + fnz * nz < 0.96) continue;

                    if (!string.IsNullOrEmpty(ownerFeatureNameContains))
                    {
                        IFeature owner = (IFeature)face.GetFeature();
                        if (owner == null || owner.Name.IndexOf(ownerFeatureNameContains, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }

                    double[] box = (double[])face.GetBox();
                    if (box == null || box.Length < 6) continue;
                    double cx = M2MM(0.5 * (box[0] + box[3]));
                    double cy = M2MM(0.5 * (box[1] + box[4]));
                    double cz = M2MM(0.5 * (box[2] + box[5]));
                    double d2 = (cx - localXMm) * (cx - localXMm) + (cy - localYMm) * (cy - localYMm) + (cz - localZMm) * (cz - localZMm);
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        best = face;
                    }
                }
            }
            return best != null && SelectEntity(asmDoc, best, append, mark);
        }

        /// <summary>
        /// Creates a named Reference Coordinate System at exact 3D coordinates (oxMm, oyMm, ozMm) for 1-shot 6-DOF assembly mating!
        /// </summary>
        public static IFeature CreateNamedCoordinateSystem(IModelDoc2 doc, double oxMm, double oyMm, double ozMm, string csName)
        {
            doc.ClearSelection2(true);
            doc.SketchManager.Insert3DSketch(true);
            ISketchPoint pt = doc.SketchManager.CreatePoint(MM(oxMm), MM(oyMm), MM(ozMm));
            doc.SketchManager.Insert3DSketch(true); // exit 3D sketch
            IFeature skFeat = GetLastFeature(doc);
            if (skFeat != null) skFeat.Name = csName + "_原点草图";

            doc.ClearSelection2(true);
            SelectData sd = (SelectData)((ISelectionMgr)doc.SelectionManager).CreateSelectData();
            sd.Mark = 1;
            if (pt != null) pt.Select4(false, sd);

            IFeature csFeat = doc.FeatureManager.InsertCoordinateSystem(false, false, false);
            if (csFeat == null) throw new InvalidOperationException("InsertCoordinateSystem failed: " + csName);
            if (!string.IsNullOrEmpty(csName)) csFeat.Name = csName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, false);
            return csFeat;
        }

        /// <summary>
        /// Selects a named Coordinate System ("CoordSys") inside an assembly component without fragile string paths.
        /// </summary>
        public static bool SelectComponentCoordinateSystem(IModelDoc2 asmDoc, IComponent2 comp, string csName, bool append = false, int mark = 1)
        {
            if (asmDoc == null || comp == null || string.IsNullOrEmpty(csName)) return false;
            if (!append) asmDoc.ClearSelection2(true);
            IFeature f = (IFeature)comp.FirstFeature();
            while (f != null)
            {
                if (f.GetTypeName2() == "CoordSys" && string.Equals(f.Name, csName, StringComparison.OrdinalIgnoreCase))
                {
                    SelectData sd = (SelectData)((ISelectionMgr)asmDoc.SelectionManager).CreateSelectData();
                    sd.Mark = mark;
                    return ((IEntity)f).Select4(append, sd);
                }
                f = (IFeature)f.GetNextFeature();
            }
            return false;
        }

        /// <summary>
        /// Locks all 6 DOFs between two assembly components in a single deterministic Coordinate-System Mate (swMateCOORDINATE)!
        /// </summary>
        public static IMate2 AddCoordinateSystemMate(IModelDoc2 asmDoc, IComponent2 compA, string csNameA, IComponent2 compB, string csNameB)
        {
            if (!SelectComponentCoordinateSystem(asmDoc, compA, csNameA, false, 1))
                throw new InvalidOperationException("CoordinateSystem not found on compA: " + csNameA);
            if (!SelectComponentCoordinateSystem(asmDoc, compB, csNameB, true, 1))
                throw new InvalidOperationException("CoordinateSystem not found on compB: " + csNameB);
            return AddMateOnSelected(asmDoc, swMateType_e.swMateCOORDINATE, swMateAlign_e.swMateAlignALIGNED);
        }

        /// <summary>
        /// Converts the active closed sketch into a Sheet Metal Base Flange (钣金基体法兰) with K-factor bend allowance.
        /// </summary>
        public static IFeature CreateSheetMetalBaseFlange(
            IModelDoc2 doc, double thicknessMm, double bendRadiusMm = 2.0, double kFactor = 0.5,
            bool reverseDir = false, string featName = null)
        {
            CustomBendAllowance cba = doc.FeatureManager.CreateCustomBendAllowance();
            cba.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
            cba.KFactor = kFactor;

            IFeature feat = doc.FeatureManager.InsertSheetMetalBaseFlange2(
                MM(thicknessMm), reverseDir, MM(bendRadiusMm),
                0.0, 0.0, false, 0, 0, 1, cba,
                true, (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular,
                0.0, 0.0, 0.5, true, true, true, true);
            if (feat == null) throw new InvalidOperationException("CreateSheetMetalBaseFlange failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return feat;
        }

        /// <summary>
        /// Adds a Sheet Metal Edge Flange (钣金边线法兰折弯) along one or more linear sheet edges.
        /// </summary>
        public static IFeature AddSheetMetalEdgeFlange(
            IModelDoc2 doc, IEdge[] flangeEdges, double lengthMm, double angleDeg = 90.0,
            double bendRadiusMm = 2.0, bool flipDir = false, double kFactor = 0.5, string featName = null)
        {
            if (flangeEdges == null || flangeEdges.Length == 0)
                throw new ArgumentException("AddSheetMetalEdgeFlange requires at least one linear edge.");
            CustomBendAllowance cba = doc.FeatureManager.CreateCustomBendAllowance();
            cba.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
            cba.KFactor = kFactor;

            object[] edgeObjs = new object[flangeEdges.Length];
            for (int i = 0; i < flangeEdges.Length; i++) edgeObjs[i] = flangeEdges[i];

            int opts = (int)swInsertEdgeFlangeOptions_e.swInsertEdgeFlangeUseDefaultRelief;
            if (flipDir) opts |= (int)swInsertEdgeFlangeOptions_e.swInsertEdgeFlangeFlipDir;

            IFeature feat = doc.FeatureManager.InsertSheetMetalEdgeFlange2(
                edgeObjs, null, opts, DEG(angleDeg), MM(bendRadiusMm),
                (int)swFlangePositionTypes_e.swFlangePositionTypeMaterialInside,
                MM(lengthMm), (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular,
                0.5, 0.0, 0.0, 0, cba);
            if (feat == null) throw new InvalidOperationException("AddSheetMetalEdgeFlange failed: " + featName);
            if (!string.IsNullOrEmpty(featName)) feat.Name = featName;
            doc.ClearSelection2(true);
            LiveRefresh(doc, true);
            return feat;
        }

        /// <summary>
        /// Exports a 1:1 unfolded Sheet Metal Flat Pattern DXF/DWG (with optional bend lines) for laser cutting or AutoCAD detailing.
        /// </summary>
        public static string ExportSheetMetalFlatPatternDxf(IModelDoc2 doc, string outDxfPath, bool includeBendLines = true)
        {
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
                throw new InvalidOperationException("ExportSheetMetalFlatPatternDxf requires an active Part document.");
            string modelPath = doc.GetPathName();
            if (string.IsNullOrEmpty(modelPath))
                throw new InvalidOperationException("Save the sheet metal .SLDPRT before exporting its flat pattern.");

            string fullOut = ResolveOutputPath(outDxfPath, ".dxf");
            string dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(fullOut)) { try { File.Delete(fullOut); } catch { } }

            // Bit 0 (1) = Geometry, Bit 2 (4) = Bend Lines -> 5 = Geometry + Bend Lines
            int smOpts = includeBendLines ? 5 : 1;
            bool ok = ((IPartDoc)doc).ExportToDWG2(
                fullOut, modelPath,
                (int)swExportToDWG_e.swExportToDWG_ExportSheetMetal,
                true, null, false, false, smOpts, null);
            if (!ok || !File.Exists(fullOut))
                throw new InvalidOperationException("ExportToDWG2 flat pattern export failed for: " + fullOut);
            return fullOut;
        }
        #endregion

        #region v4.0 3D-to-2D Drawing Projection (.SLDDRW) & 1:1 DWG Linkage
        /// <summary>
        /// Creates a clean SolidWorks Drawing (.SLDDRW) configured to GB First-Angle (default) or Third-Angle projection
        /// with blank border (swDwgTemplateNone=12) so exported 1:1 DWGs integrate cleanly into AutoCAD GB frames.
        /// </summary>
        public static IModelDoc2 NewDrawing(ISldWorks sw, string sheetSize = "A3", bool firstAngle = true, double scaleNum = 1.0, double scaleDen = 1.0)
        {
            _lastSw = sw;
            EnforceForegroundVisible(sw);
            string tpl = ResolveTemplate(sw, swDocumentTypes_e.swDocDRAWING);

            string s = (sheetSize ?? "A3").ToUpperInvariant();
            double wMm = 420, hMm = 297;
            int paperEnum = (int)swDwgPaperSizes_e.swDwgPaperA3size;
            if (s == "A4" || s == "A4L") { wMm = 297; hMm = 210; paperEnum = (int)swDwgPaperSizes_e.swDwgPaperA4size; }
            else if (s == "A4P") { wMm = 210; hMm = 297; paperEnum = (int)swDwgPaperSizes_e.swDwgPaperA4sizeVertical; }
            else if (s == "A2") { wMm = 594; hMm = 420; paperEnum = (int)swDwgPaperSizes_e.swDwgPaperA2size; }
            else if (s == "A1") { wMm = 841; hMm = 594; paperEnum = (int)swDwgPaperSizes_e.swDwgPaperA1size; }
            else if (s == "A0") { wMm = 1189; hMm = 841; paperEnum = (int)swDwgPaperSizes_e.swDwgPaperA0size; }

            IModelDoc2 drwDoc = (IModelDoc2)sw.NewDocument(tpl, paperEnum, MM(wMm), MM(hMm));
            if (drwDoc == null) throw new InvalidOperationException("NewDocument failed for Drawing template: " + tpl);

            IDrawingDoc drw = (IDrawingDoc)drwDoc;
            ISheet sheet = (ISheet)drw.GetCurrentSheet();
            if (sheet != null)
            {
                // Template = 12 (swDwgTemplateNone) keeps sheet pure geometry with no conflicting default SW border
                sheet.SetProperties2(paperEnum, 12, scaleNum, scaleDen, firstAngle, MM(wMm), MM(hMm), false);
            }
            drwDoc.EditRebuild3();
            LiveRefresh(drwDoc, false);
            return drwDoc;
        }

        /// <summary>
        /// End-to-end 3D-to-2D Bridge: projects any .SLDPRT / .SLDASM into exact GB First-Angle orthogonal views (Front/Top/Left + optional Iso),
        /// optionally inserts 3D driving dimensions & saves .SLDDRW, and exports a 1:1 true-scale .DWG ready for AutoCAD GB detailing!
        /// </summary>
        public static SwDrawingProjectionResult Project3DToDrawingAndDwg(
            ISldWorks sw,
            string modelPath = null,
            string outDwgPath = null,
            string outSlddrwPath = null,
            string sheetSize = "A3",
            bool firstAngle = true,
            bool includeIso = true,
            bool insertModelDims = false,
            bool includeHiddenLines = true,
            double scaleNum = 1.0,
            double scaleDen = 1.0)
        {
            _lastSw = sw;
            EnforceForegroundVisible(sw);

            string fullModel = null;
            if (!string.IsNullOrEmpty(modelPath))
            {
                fullModel = ResolveOutputPath(modelPath);
                if (!File.Exists(fullModel) && File.Exists(Path.GetFullPath(modelPath))) fullModel = Path.GetFullPath(modelPath);
                if (!File.Exists(fullModel)) throw new FileNotFoundException("3D model not found for projection: " + fullModel);
                // Ensure model is loaded in memory
                OpenDocument(sw, fullModel, false);
            }
            else
            {
                IModelDoc2 active = (IModelDoc2)sw.ActiveDoc;
                if (active == null || active.GetType() == (int)swDocumentTypes_e.swDocDRAWING)
                    throw new InvalidOperationException("Specify modelPath or activate a saved .SLDPRT/.SLDASM first.");
                fullModel = active.GetPathName();
                if (string.IsNullOrEmpty(fullModel))
                    throw new InvalidOperationException("Active 3D model must be saved before projecting to drawing.");
            }

            IModelDoc2 drwDoc = NewDrawing(sw, sheetSize, firstAngle, scaleNum, scaleDen);
            IDrawingDoc drw = (IDrawingDoc)drwDoc;

            bool created = firstAngle ? drw.Create1stAngleViews2(fullModel) : drw.Create3rdAngleViews2(fullModel);
            if (!created) throw new InvalidOperationException("Failed to create standard orthogonal drawing views for: " + fullModel);

            double sheetW = 0.420, sheetH = 0.297;
            ISheet sheet = (ISheet)drw.GetCurrentSheet();
            if (sheet != null) sheet.GetSize(ref sheetW, ref sheetH);

            if (includeIso)
            {
                IView iso = drw.CreateDrawViewFromModelView3(fullModel, "*等轴测", sheetW * 0.76, sheetH * 0.74, 0.0);
                if (iso == null) drw.CreateDrawViewFromModelView3(fullModel, "*Isometric", sheetW * 0.76, sheetH * 0.74, 0.0);
            }

            // Collect views & apply display mode (Hidden Lines Visible = swHIDDEN for GB orthogonal views)
            var viewNames = new List<string>();
            object viewsObj = drw.GetViews();
            if (viewsObj is object[])
            {
                object[] sheetsArr = (object[])viewsObj;
                if (sheetsArr.Length > 0 && sheetsArr[0] is object[])
                {
                    object[] vArr = (object[])sheetsArr[0];
                    for (int i = 1; i < vArr.Length; i++) // index 0 is the sheet itself
                    {
                        IView v = vArr[i] as IView;
                        if (v == null) continue;
                        string vn = v.GetName2();
                        viewNames.Add(vn);
                        int dispMode = includeHiddenLines ? (int)swDisplayMode_e.swHIDDEN : (int)swDisplayMode_e.swHIDDEN_GREYED;
                        try { v.SetDisplayMode4(false, dispMode, false, true, true); } catch { }
                    }
                }
            }

            if (insertModelDims)
            {
                try
                {
                    drw.InsertModelAnnotations3(0, (int)swInsertAnnotation_e.swInsertDimensions, true, false, false, true);
                }
                catch { }
            }

            drwDoc.EditRebuild3();
            LiveRefresh(drwDoc, false);

            // Optional save .SLDDRW
            string savedDrw = null;
            if (!string.IsNullOrEmpty(outSlddrwPath))
            {
                savedDrw = ResolveOutputPath(outSlddrwPath, ".SLDDRW");
                SaveDocument(drwDoc, savedDrw, sw);
            }

            // Force 1:1 true-scale DWG export without popups
            sw.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfOutputNoScale, 1);
            sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDXFDontShowMap, true);
            sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDxfExportSplinesAsSplines, true);
            sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDXFHighQualityExport, true);

            string cadDefaultDir = System.Environment.GetEnvironmentVariable("ACAD_AI_OUTPUT_DIR");
            if (string.IsNullOrEmpty(cadDefaultDir))
                cadDefaultDir = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.DesktopDirectory), "CAD");
            if (!Directory.Exists(cadDefaultDir)) Directory.CreateDirectory(cadDefaultDir);

            string targetDwg;
            if (string.IsNullOrEmpty(outDwgPath))
            {
                targetDwg = Path.Combine(cadDefaultDir, Path.GetFileNameWithoutExtension(fullModel) + "_sw_proj.dwg");
            }
            else if (!Path.IsPathRooted(outDwgPath) && outDwgPath.IndexOf('\\') < 0 && outDwgPath.IndexOf('/') < 0)
            {
                targetDwg = Path.Combine(cadDefaultDir, outDwgPath);
            }
            else
            {
                targetDwg = Path.GetFullPath(outDwgPath);
            }

            string dwgDir = Path.GetDirectoryName(targetDwg);
            if (!string.IsNullOrEmpty(dwgDir) && !Directory.Exists(dwgDir)) Directory.CreateDirectory(dwgDir);
            if (File.Exists(targetDwg)) { try { File.Delete(targetDwg); } catch { } }

            int errs = 0, warns = 0;
            bool ok = drwDoc.Extension.SaveAs(
                targetDwg,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, ref errs, ref warns);
            if (!ok || !File.Exists(targetDwg))
                throw new InvalidOperationException(string.Format("Export drawing to DWG failed for {0} (err={1}, warn={2})", targetDwg, errs, warns));

            LiveRefresh(drwDoc, false);
            return new SwDrawingProjectionResult
            {
                ModelPath = fullModel,
                SlddrwPath = savedDrw,
                DwgPath = targetDwg,
                ProjectionStandard = firstAngle ? "GB_FirstAngle" : "ThirdAngle",
                SheetSize = sheetSize,
                ViewCount = viewNames.Count,
                ViewNames = viewNames,
                ScaleRatio = string.Format("{0}:{1}", scaleNum, scaleDen)
            };
        }

        /// <summary>
        /// Draws a section cutting line on an existing drawing view and creates a live 3D-linked Section View (剖视图).
        /// Coordinates are in drawing sheet millimeters (origin at bottom-left of sheet).
        /// </summary>
        public static IView CreateSectionViewOnDrawing(
            IModelDoc2 drwDoc, IView parentView,
            double x1Mm, double y1Mm, double x2Mm, double y2Mm,
            double targetXMm, double targetYMm, bool flipDir = false, string label = "A")
        {
            if (drwDoc == null || parentView == null) throw new ArgumentNullException("drwDoc/parentView");
            IDrawingDoc drw = (IDrawingDoc)drwDoc;
            drw.ActivateView(parentView.GetName2());
            ISketchSegment line = drwDoc.SketchManager.CreateLine(MM(x1Mm), MM(y1Mm), 0, MM(x2Mm), MM(y2Mm), 0);
            if (line == null) throw new InvalidOperationException("Failed to create section cutting line.");
            drwDoc.ClearSelection2(true);
            line.Select4(false, null);

            IView secView = drw.CreateSectionViewAt5(MM(targetXMm), MM(targetYMm), 0.0, label, flipDir ? 1 : 0, null, 0.0);
            if (secView == null) throw new InvalidOperationException("CreateSectionViewAt5 failed for label: " + label);
            drwDoc.EditRebuild3();
            LiveRefresh(drwDoc, false);
            return secView;
        }
        #endregion

        #region Parametric Modification & Full Inspection + 4-View Labeled Sheet
        /// <summary>
        /// Modifies an existing dimension in a .SLDPRT or .SLDASM without rebuilding from scratch (e.g. "D1@草图1").
        /// </summary>
        public static void ModifyParameter(IModelDoc2 doc, string fullParamName, double newValue, bool isAngularDeg = false)
        {
            IDimension dim = (IDimension)doc.Parameter(fullParamName);
            if (dim == null) throw new InvalidOperationException("Dimension parameter not found: " + fullParamName);
            double sysVal = isAngularDeg ? DEG(newValue) : MM(newValue);
            int res = dim.SetSystemValue3(sysVal, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            if (res != (int)swSetValueReturnStatus_e.swSetValue_Successful)
            {
                throw new InvalidOperationException("SetSystemValue3 failed for " + fullParamName + " status=" + res);
            }
            doc.EditRebuild3();
            LiveRefresh(doc, false);
        }

        public static SwInspectionReport InspectDocument(IModelDoc2 doc, string previewDir = null, string baseName = null)
        {
            doc.EditRebuild3();
            var rep = new SwInspectionReport();
            rep.Title = doc.GetTitle();
            rep.FilePath = doc.GetPathName();

            int docType = doc.GetType();
            rep.DocType = docType == (int)swDocumentTypes_e.swDocPART ? "PART" :
                          (docType == (int)swDocumentTypes_e.swDocASSEMBLY ? "ASSEMBLY" : "DRAWING");

            // 1. Feature Tree, Dimensions & Sketch Fully-Defined Audit
            HashSet<string> seenSketches = new HashSet<string>();
            HashSet<string> skipTypes = new HashSet<string>(new string[] {
                "CommentsFolder", "FavoriteFolder", "HistoryFolder", "SelectionSetFolder",
                "SensorFolder", "DesignBinder", "MaterialFolder", "AnnotationFolder",
                "SurfaceBodyFolder", "SolidBodyFolder", "EnvFolder", "OriginProfileFeature",
                "RefPlane", "DetailCabinet", "MateGroup", "DocsFolder", "InkMarkupFolder",
                "EqnFolder", "ConfigTableFolder"
            });

            IFeature f = (IFeature)doc.FirstFeature();
            while (f != null)
            {
                string tn = f.GetTypeName2();
                AuditSketchIfApplicable(f, "", seenSketches, rep);

                IFeature sub = (IFeature)f.GetFirstSubFeature();
                while (sub != null)
                {
                    AuditSketchIfApplicable(sub, f.Name, seenSketches, rep);
                    sub = (IFeature)sub.GetNextSubFeature();
                }

                if (tn != "ProfileFeature" && !skipTypes.Contains(tn))
                {
                    bool isWarn = false;
                    int err = f.GetErrorCode2(out isWarn);
                    var rec = new SwFeatureRecord
                    {
                        Name = f.Name,
                        TypeName = tn,
                        ErrorCode = err,
                        IsSuppressed = f.IsSuppressed()
                    };
                    CollectFeatureDimensions(f, rec.Dimensions);

                    IFeature subDim = (IFeature)f.GetFirstSubFeature();
                    while (subDim != null)
                    {
                        bool subWarn = false;
                        int subErr = subDim.GetErrorCode2(out subWarn);
                        if (subErr != 0)
                        {
                            if (subWarn)
                            {
                                rep.WarningFeatureCount++;
                                rep.Warnings.Add(f.Name + "/" + subDim.Name + "(warnCode=" + subErr + ")");
                            }
                            else
                            {
                                rep.ErrorFeatureCount++;
                                rep.Warnings.Add(f.Name + "/" + subDim.Name + "(errCode=" + subErr + ")");
                            }
                        }
                        CollectFeatureDimensions(subDim, rec.Dimensions);
                        subDim = (IFeature)subDim.GetNextSubFeature();
                    }

                    rep.Features.Add(rec);
                    if (err != 0)
                    {
                        if (isWarn)
                        {
                            rep.WarningFeatureCount++;
                            rep.Warnings.Add(f.Name + "(warnCode=" + err + ")");
                        }
                        else
                        {
                            rep.ErrorFeatureCount++;
                            rep.Warnings.Add(f.Name + "(errCode=" + err + ")");
                        }
                    }
                }
                f = (IFeature)f.GetNextFeature();
            }
            rep.FeatureCount = rep.Features.Count;

            // 2. Bounding Box & Solid Bodies / Assembly Components
            if (docType == (int)swDocumentTypes_e.swDocPART)
            {
                rep.SolidBodyCount = GetSolidBodies(doc).Count;
                double[] box = (double[])((IPartDoc)doc).GetPartBox(true);
                if (box != null && box.Length >= 6)
                {
                    rep.SizeXMm = Math.Round(M2MM(Math.Abs(box[3] - box[0])), 3);
                    rep.SizeYMm = Math.Round(M2MM(Math.Abs(box[4] - box[1])), 3);
                    rep.SizeZMm = Math.Round(M2MM(Math.Abs(box[5] - box[2])), 3);
                }
            }
            else if (docType == (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                IAssemblyDoc asm = (IAssemblyDoc)doc;
                double[] box = (double[])asm.GetBox(0);
                if (box != null && box.Length >= 6)
                {
                    rep.SizeXMm = Math.Round(M2MM(Math.Abs(box[3] - box[0])), 3);
                    rep.SizeYMm = Math.Round(M2MM(Math.Abs(box[4] - box[1])), 3);
                    rep.SizeZMm = Math.Round(M2MM(Math.Abs(box[5] - box[2])), 3);
                }
                object[] comps = (object[])asm.GetComponents(false);
                if (comps != null)
                {
                    foreach (object co in comps)
                    {
                        IComponent2 c = co as IComponent2;
                        if (c == null) continue;
                        rep.Components.Add(new SwComponentRecord
                        {
                            Name = c.Name2,
                            PathName = c.GetPathName(),
                            IsFixed = c.IsFixed(),
                            IsSuppressed = c.IsSuppressed()
                        });
                    }
                }
                rep.InterferenceCount = CountAssemblyInterferences(doc);
            }

            // 3. Mass Properties
            IMassProperty mp = (IMassProperty)doc.Extension.CreateMassProperty();
            if (mp != null)
            {
                rep.VolumeMm3 = Math.Round(mp.Volume * 1e9, 2);
                rep.MassKg = Math.Round(mp.Mass, 4);
                double[] com = (double[])mp.CenterOfMass;
                if (com != null && com.Length >= 3)
                {
                    rep.CenterOfMassMm = new double[] {
                        Math.Round(M2MM(com[0]), 3),
                        Math.Round(M2MM(com[1]), 3),
                        Math.Round(M2MM(com[2]), 3)
                    };
                }
            }

            // 4. Labeled 4-View Visual Sheet (defaults to DefaultOutputDir unless explicitly disabled)
            string targetDir = string.IsNullOrEmpty(previewDir) ? EnsureDefaultOutputDir() : previewDir;
            if (!string.Equals(targetDir, "none", StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                string safeBase = string.IsNullOrEmpty(baseName)
                    ? Path.GetFileNameWithoutExtension(rep.Title)
                    : baseName;
                rep.QuadViewImagePath = RenderQuadViewSheet(doc, targetDir, safeBase, rep);
            }
            LiveRefresh(doc, true);

            return rep;
        }

        private static void CollectFeatureDimensions(IFeature feat, List<SwDimensionRecord> target)
        {
            IDisplayDimension dd = (IDisplayDimension)feat.GetFirstDisplayDimension();
            while (dd != null)
            {
                IDimension d = dd.GetDimension2(0);
                if (d != null)
                {
                    int dtype = d.GetType();
                    bool isAng = (dtype == (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular);
                    double raw = d.SystemValue;
                    target.Add(new SwDimensionRecord
                    {
                        FullName = d.FullName,
                        IsAngular = isAng,
                        ValueMmOrDeg = Math.Round(isAng ? RAD2DEG(raw) : M2MM(raw), 4)
                    });
                }
                dd = (IDisplayDimension)feat.GetNextDisplayDimension(dd);
            }
        }

        private static void AuditSketchIfApplicable(IFeature feat, string parentName, HashSet<string> seen, SwInspectionReport rep)
        {
            if (feat == null || feat.GetTypeName2() != "ProfileFeature") return;
            if (seen.Contains(feat.Name)) return;
            seen.Add(feat.Name);

            ISketch sk = feat.GetSpecificFeature2() as ISketch;
            if (sk == null) return;

            int st = sk.GetConstrainedStatus();
            int dims = 0;
            IDisplayDimension dd = (IDisplayDimension)feat.GetFirstDisplayDimension();
            while (dd != null)
            {
                dims++;
                dd = (IDisplayDimension)feat.GetNextDisplayDimension(dd);
            }

            string label = "Other";
            if (st == (int)swConstrainedStatus_e.swFullyConstrained) label = "FullyDefined";
            else if (st == (int)swConstrainedStatus_e.swUnderConstrained) label = "UnderDefined";
            else if (st == (int)swConstrainedStatus_e.swOverConstrained) label = "OverDefined";

            var audit = new SwSketchAudit
            {
                Name = feat.Name,
                ParentFeature = parentName,
                ConstrainedStatus = st,
                StatusLabel = label,
                IsFullyDefined = (st == (int)swConstrainedStatus_e.swFullyConstrained),
                DimensionCount = dims
            };
            rep.Sketches.Add(audit);
            rep.TotalSketches++;
            if (audit.IsFullyDefined) rep.FullyDefinedSketches++;
            else if (st == (int)swConstrainedStatus_e.swOverConstrained) rep.OverDefinedSketches++;
            else rep.UnderDefinedSketches++;
        }

        public static string RenderQuadViewSheet(IModelDoc2 doc, string outputDir, string baseName, SwInspectionReport rep)
        {
            doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplayAxes, false);
            doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplayPlanes, false);
            doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplayOrigins, false);

            int[] views = new int[] {
                (int)swStandardViews_e.swFrontView,
                (int)swStandardViews_e.swLeftView,
                (int)swStandardViews_e.swTopView,
                (int)swStandardViews_e.swIsometricView
            };
            string[] labels = new string[] {
                "主视图 (Front / XY)",
                "左视图 (Left / ZY)",
                "俯视图 (Top / XZ)",
                "等轴测图 (Isometric 3D)"
            };

            int cellW = 800, cellH = 600, headerH = 44;
            string outPath = Path.Combine(outputDir, baseName + "_sw_quad.png");

            using (Bitmap canvas = new Bitmap(cellW * 2, cellH * 2 + headerH))
            using (Graphics g = Graphics.FromImage(canvas))
            using (Pen borderPen = new Pen(Color.FromArgb(180, 195, 210), 2))
            using (Brush headerBg = new SolidBrush(Color.FromArgb(28, 38, 52)))
            using (Brush labelBg = new SolidBrush(Color.FromArgb(215, 240, 245, 250)))
            using (Brush whiteBrush = new SolidBrush(Color.White))
            using (Brush darkBrush = new SolidBrush(Color.FromArgb(25, 35, 48)))
            using (Font headerFont = new Font("Microsoft YaHei", 11f, FontStyle.Bold))
            using (Font labelFont = new Font("Microsoft YaHei", 10f, FontStyle.Bold))
            {
                g.Clear(Color.White);
                g.FillRectangle(headerBg, 0, 0, cellW * 2, headerH);

                string summary = string.Format(
                    "SW 3D 质检 | {0} | 包络: {1}×{2}×{3} mm | 体积: {4} mm³ | 报错/警告: {5}/{6} | 完全定义草图: {7}/{8}",
                    rep != null ? rep.Title : baseName,
                    rep != null ? rep.SizeXMm : 0, rep != null ? rep.SizeYMm : 0, rep != null ? rep.SizeZMm : 0,
                    rep != null ? rep.VolumeMm3 : 0,
                    rep != null ? rep.ErrorFeatureCount : 0,
                    rep != null ? rep.WarningFeatureCount : 0,
                    rep != null ? rep.FullyDefinedSketches : 0, rep != null ? rep.TotalSketches : 0);
                g.DrawString(summary, headerFont, whiteBrush, 14, 11);

                for (int i = 0; i < 4; i++)
                {
                    int x0 = (i % 2) * cellW;
                    int y0 = headerH + (i / 2) * cellH;
                    string tmpBmp = Path.Combine(outputDir, string.Format("_swtmp_{0}_{1}.bmp", Guid.NewGuid().ToString("N").Substring(0, 6), i));

                    doc.ShowNamedView2("", views[i]);
                    doc.ViewZoomtofit2();
                    bool ok = doc.SaveBMP(tmpBmp, cellW, cellH);
                    if (ok && File.Exists(tmpBmp))
                    {
                        using (Image img = Image.FromFile(tmpBmp))
                        {
                            g.DrawImage(img, x0, y0, cellW, cellH);
                        }
                        try { File.Delete(tmpBmp); } catch { }
                    }

                    g.DrawRectangle(borderPen, x0, y0, cellW, cellH);
                    g.FillRectangle(labelBg, x0 + 8, y0 + 8, 210, 26);
                    g.DrawString(labels[i], labelFont, darkBrush, x0 + 14, y0 + 11);
                }

                doc.ShowNamedView2("", (int)swStandardViews_e.swIsometricView);
                doc.ViewZoomtofit2();
                canvas.Save(outPath, ImageFormat.Png);
            }
            return outPath;
        }
        #endregion
    }
}
