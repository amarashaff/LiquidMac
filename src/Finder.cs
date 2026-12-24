using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LiquidMac
{
    // ============================================================
    //  FINDER gaya macOS (pengganti tampilan Explorer, bisa dimatikan)
    // ============================================================
    internal sealed class FinderItem
    {
        public string Name, Path, Type;
        public bool IsDir;
        public long Size;
        public DateTime Modified, Created, Newest;   // Newest: untuk folder, tanggal isi terbarunya
    }

    internal sealed partial class FinderForm : Form
    {
        // ---------- daftar jendela Finder terbuka ----------
        public static readonly List<FinderForm> All = new List<FinderForm>();
        public static bool Enabled { get { return Settings.Get("LiquidFinder", true); } }

        public static void OpenAt(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!OpenInTab(path)) OpenWindow(path);
        }

        public static void OpenWindow(string path)
        {
            FinderForm f = new FinderForm(path);
            f.Show(); f.Activate();
        }

        public static List<IntPtr> Handles
        {
            get { List<IntPtr> r = new List<IntPtr>(); foreach (FinderForm f in All) if (!f.IsDisposed && f.IsHandleCreated && f.Visible) r.Add(f.Handle); return r; }
        }

        // Finder yang baru saja kehilangan status aktif karena klik pada Dock (keduanya satu thread).
        public static IntPtr JustActive()
        {
            foreach (FinderForm f in All)
                if (!f.IsDisposed && f.IsHandleCreated && f.Visible && f.WindowState != FormWindowState.Minimized && (DateTime.Now - f._deactAt).TotalMilliseconds < 350) return f.Handle;
            return IntPtr.Zero;
        }

        // shell:Downloads dll. -> jalur folder sebenarnya (null bila bukan folder biasa)
        public static string Resolve(string target)
        {
            if (string.IsNullOrEmpty(target)) return null;
            if (Directory.Exists(target)) return target;
            string t = target.ToLowerInvariant();
            if (t == "shell:downloads") return Known("{374DE290-123F-4565-9164-39C4925E467B}");
            if (t == "shell:mycomputerfolder" || t.StartsWith("shell:recyclebin") || t.StartsWith("shell:network") || t.StartsWith("shell:appsfolder")) return null;
            return null;
        }

        [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(ref Guid id, int flags, IntPtr token, out IntPtr path);
        private static string Known(string guid)
        {
            Guid g = new Guid(guid); IntPtr p;
            if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out p) != 0) return null;
            string s = Marshal.PtrToStringUni(p); Marshal.FreeCoTaskMem(p); return s;
        }

        // ---------- keadaan ----------
        private string _path;
        private readonly List<string> _back = new List<string>(), _fwd = new List<string>();
        private List<FinderItem> _items = new List<FinderItem>(), _view = new List<FinderItem>();
        private readonly HashSet<string> _sel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int _anchor = -1, _hoverIdx = -1;
        private string _mode = Settings.GetS("FinderView", "icon");      // icon | list
        private string _sortKey = Settings.GetS("FinderSort", "name"); private bool _sortDesc = Settings.Get("FinderSortDesc", false);
        private float _scroll, _scrollT; private float _contentH;
        private string _query = "";
        private FileSystemWatcher _fw;
        private readonly System.Windows.Forms.Timer _tick = new System.Windows.Forms.Timer();
        private bool _dirty;
        private string _hoverSide, _hoverTool;
        private int _hoverLight = -1;
        private TextBox _search, _rename;
        private string _renamePath;
        private string _qlPath; private Image _qlImg; private string _qlText;   // Quick Look
        private Point _downPt; private bool _down; private int _downIdx = -1;
        private bool _downWasSel;
        private bool _band; private Point _bandPt; private PointF _bandStart; private HashSet<string> _bandBase;   // seleksi blok (seret kotak)
        private ArcListing _arc; private string _arcInner = "";   // sedang melihat isi arsip
        private bool _busy; private string _busyMsg;
        // pratinjau isi dokumen (opsional, setelan FinderDocPreview)
        private Panel _docPanel; private DocPreviewHost _doc; private string _docPath, _docFail, _docPend, _qlReal;
        private DateTime _docOpenAt, _deactAt = DateTime.MinValue; private string _docFailText;
        private DateTime _docPendAt; private Rectangle _colPv; private bool _colPvOk; private volatile bool _docReady;

        // --- efek ---
        private DateTime _navAt = DateTime.MinValue, _qlAt = DateTime.MinValue, _lastThumbAt = DateTime.MinValue;
        private float _hoverA; private int _hoverShown = -1;
        private readonly Dictionary<string, DateTime> _thumbAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static float EaseOut(double t) { t = Math.Max(0, Math.Min(1, t)); return (float)(1 - Math.Pow(1 - t, 3)); }
        private float NavT { get { return EaseOut((DateTime.Now - _navAt).TotalMilliseconds / 240.0); } }
        private float QlT { get { return EaseOut((DateTime.Now - _qlAt).TotalMilliseconds / 190.0); } }

        // --- tampilan kolom ---
        private string _colRoot;
        private readonly Dictionary<string, List<FinderItem>> _colCache = new Dictionary<string, List<FinderItem>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, float> _colScroll = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private readonly List<KeyValuePair<string, RectangleF>> _colHits = new List<KeyValuePair<string, RectangleF>>();
        private readonly List<KeyValuePair<string, RectangleF>> _colAreas = new List<KeyValuePair<string, RectangleF>>();
        private float _colX, _colXT;
        private int ColW { get { return Ui.P(236); } }

        // tata letak
        private readonly int SideW = Ui.P(208), TopH = Ui.P(52), BarH = Ui.P(28);
        private int Pad { get { return WindowState == FormWindowState.Maximized ? Ui.P(8) : 0; } }
        private Rectangle ContentRect { get { int p = Pad; return new Rectangle(p + SideW, p + TopH + TabH, ClientSize.Width - 2 * p - SideW, ClientSize.Height - 2 * p - TopH - TabH - BarH); } }

        private static readonly Color CSide = Color.FromArgb(38, 38, 44), CMain = Color.FromArgb(28, 28, 32), CTool = Color.FromArgb(34, 34, 40), CLine = Color.FromArgb(58, 58, 66);
        private static readonly Color CText = Color.FromArgb(236, 236, 242), CDim = Color.FromArgb(150, 152, 162), CAccent = Color.FromArgb(10, 132, 255);
        private readonly Font _f = Ui.F(9.5f, FontStyle.Regular), _fb = Ui.F(9.5f, FontStyle.Bold), _fs = Ui.F(8.5f, FontStyle.Regular), _fsb = Ui.F(8f, FontStyle.Bold), _ft = Ui.F(11f, FontStyle.Bold);
        private readonly Font _gl = Glyphs.Font(Ui.Pf(14)), _glS = Glyphs.Font(Ui.Pf(11));

        // thumbnail
        private readonly Dictionary<string, Bitmap> _thumbs = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _thumbQ = new Queue<string>();
        private readonly HashSet<string> _thumbPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Thread _thumbT; private volatile bool _closed;
        private readonly AutoResetEvent _thumbWake = new AutoResetEvent(false);

        public FinderForm(string path)
        {
            All.Add(this);
            Text = "Finder";
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(Ui.P(1040), Ui.P(640));
            MinimumSize = new Size(Ui.P(620), Ui.P(380));
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int n = All.Count - 1;
            Location = new Point(wa.Left + (wa.Width - Width) / 2 + n * Ui.P(28), wa.Top + Math.Max(Ui.P(20), (wa.Height - Height) / 2) + n * Ui.P(28));
            BackColor = CMain;
            KeyPreview = true;
            AllowDrop = true;
            Icon = TrayApp.MakeIcon();
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            _search = new TextBox();
            _search.BorderStyle = BorderStyle.None; _search.BackColor = Color.FromArgb(54, 54, 62); _search.ForeColor = CText; _search.Font = _f;
            _search.TextChanged += delegate { _query = _search.Text; StartSearch(); ApplyView(); _scroll = _scrollT = 0; Invalidate(); };
            _search.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { _search.Text = ""; Unfocus(); e.Handled = e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Enter || e.KeyCode == Keys.Tab) { Unfocus(); if (_view.Count > 0) SelectOnly(0); e.Handled = e.SuppressKeyPress = true; }
            };
            Controls.Add(_search);

            _tick.Interval = 16;
            _tick.Tick += delegate { Step(); };
            _tick.Start();

            _thumbT = new Thread(ThumbLoop); _thumbT.IsBackground = true; _thumbT.SetApartmentState(ApartmentState.MTA); _thumbT.Start();
            Navigate(path, true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int v = 1; try { DwmSetWindowAttribute(Handle, 20, ref v, 4); } catch { }      // mode gelap
            v = 2; try { DwmSetWindowAttribute(Handle, 33, ref v, 4); } catch { }          // sudut membulat
            MARGINS m = new MARGINS(); m.cyTopHeight = 1;
            try { DwmExtendFrameIntoClientArea(Handle, ref m); } catch { }
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0027 /* NOMOVE|NOSIZE|NOZORDER|FRAMECHANGED */);
        }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int s);
        [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);
        [StructLayout(LayoutKind.Sequential)] private struct MARGINS { public int cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight; }
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        // WM_NCCALCSIZE membuat area isi sama dengan ukuran jendela, tetapi saat memulihkan ukuran WinForms tetap
        // menambahkan bingkai, sehingga jendela membesar setiap kali diminimalkan lalu dibuka. Selisih itu dibuang di sini.
        private Size _normalSize; private bool _leftNormal;
        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            if (_leftNormal && (specified & BoundsSpecified.Size) != 0)
            {
                Size frame = SizeFromClientSize(Size.Empty);
                if (width == _normalSize.Width + frame.Width && height == _normalSize.Height + frame.Height) { width = _normalSize.Width; height = _normalSize.Height; _leftNormal = false; }
            }
            base.SetBoundsCore(x, y, width, height, specified);
        }

        // Baris judul bawaan dihilangkan, bingkai (resize, snap, bayangan) tetap dari Windows.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0005 /* WM_SIZE */)
            {
                long kind = m.WParam.ToInt64(), lp = m.LParam.ToInt64();
                if (kind == 1 || kind == 2) _leftNormal = true;   // diminimalkan / dimaksimalkan
                else if (kind == 0) _normalSize = new Size((int)(lp & 0xFFFF), (int)((lp >> 16) & 0xFFFF));
            }
            if (m.Msg == 0x0083 /* WM_NCCALCSIZE */ && m.WParam != IntPtr.Zero) { m.Result = IntPtr.Zero; return; }
            if (m.Msg == 0x0084 /* WM_NCHITTEST */)
            {
                Point p = PointToClient(new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
                int b = Ui.P(6), W = ClientSize.Width, H = ClientSize.Height;
                if (WindowState != FormWindowState.Maximized)
                {
                    bool l = p.X < b, r = p.X >= W - b, t = p.Y < b, bt = p.Y >= H - b;
                    if (t && l) { m.Result = (IntPtr)13; return; }
                    if (t && r) { m.Result = (IntPtr)14; return; }
                    if (bt && l) { m.Result = (IntPtr)16; return; }
                    if (bt && r) { m.Result = (IntPtr)17; return; }
                    if (l) { m.Result = (IntPtr)10; return; }
                    if (r) { m.Result = (IntPtr)11; return; }
                    if (t) { m.Result = (IntPtr)12; return; }
                    if (bt) { m.Result = (IntPtr)15; return; }
                }
                if (p.Y < Pad + TopH && ToolHit(p) == null && LightHit(p) < 0 && !SearchRect.Contains(p)) { m.Result = (IntPtr)2; return; }   // HTCAPTION: seret / snap
                m.Result = (IntPtr)1; return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _closed = true; _thumbWake.Set(); StopSearch();
            if (_lastActive == this) _lastActive = null;
            All.Remove(this);
            if (_fw != null) { _fw.Dispose(); _fw = null; }
            CloseDoc(true);
            _tick.Stop();
            lock (_thumbs) { foreach (Bitmap b in _thumbs.Values) if (b != null) b.Dispose(); _thumbs.Clear(); }
            if (_qlImg != null) _qlImg.Dispose();
            Settings.SetS("FinderView", _mode);
            base.OnFormClosed(e);
            MemoryTrim.Soon();
        }

        // ---------- navigasi ----------
        private void Navigate(string path, bool record)
        {
            try { path = Path.GetFullPath(path); } catch { return; }
            ArcListing arc = null; string inner = "";
            if (!Directory.Exists(path))
            {
                string af;
                if (!ArchiveFs.Locate(path, out af, out inner)) return;
                if (!Work(L.T("Membuka arsip…"), delegate { arc = ArchiveFs.Open(af); }, false) || arc == null || !arc.HasDir(inner) || IsDisposed) return;
            }
            // tampilan kolom: kolom yang baru diklik tetap di posisi gulirnya
            if (_mode == "column" && _path != null && string.Equals(Path.GetDirectoryName(path.TrimEnd('\\')), _path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) _colScroll[_path] = _scrollT;
            if (record && _path != null && !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase)) { _back.Add(_path); _fwd.Clear(); }
            _path = path; _arc = arc; _arcInner = inner;
            _sel.Clear(); _anchor = -1; _scroll = _scrollT = 0;
            _navAt = DateTime.Now; _colCache.Clear();
            if (_colRoot == null || !Under(_path, _colRoot)) _colRoot = _path;
            if (_search != null && _search.Text.Length > 0) _search.Text = "";
            CloseQuickLook();
            SortOf(_path, out _sortKey, out _sortDesc);   // tiap folder punya urutan sendiri
            DropAges();
            Load();
            Watch();
            Text = Title(_path) + " — Finder";
            Invalidate();
        }

        private static bool Under(string p, string root)
        {
            string a = p.TrimEnd('\\') + "\\", b = root.TrimEnd('\\') + "\\";
            return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
        }

        private List<string> Chain()
        {
            List<string> l = new List<string>();
            if (_path == null) return l;
            for (DirectoryInfo d = new DirectoryInfo(_path); d != null; d = d.Parent)
            {
                l.Insert(0, d.FullName);
                if (string.Equals(d.FullName.TrimEnd('\\'), (_colRoot ?? _path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
            }
            return l;
        }

        private List<FinderItem> ColList(string dir)
        {
            List<FinderItem> l;
            if (_colCache.TryGetValue(dir, out l)) return l;
            l = new List<FinderItem>();
            if (_arc != null && Under(dir, _arc.File)) { l = ArcItems(dir.Substring(_arc.File.Length).Trim('\\')); FillAges(l); l.Sort(SortCmpFor(dir)); _colCache[dir] = l; return l; }
            try
            {
                foreach (FileSystemInfo fi in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    try
                    {
                        if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        FinderItem it = new FinderItem(); it.Name = fi.Name; it.Path = fi.FullName; it.Modified = fi.LastWriteTime; it.Created = fi.CreationTime;
                        it.IsDir = (fi.Attributes & FileAttributes.Directory) != 0;
                        if (!it.IsDir) { it.Size = ((FileInfo)fi).Length; string ext = Path.GetExtension(fi.Name); it.Type = ext.Length > 1 ? ext.Substring(1).ToUpperInvariant() + L.T(" berkas") : L.T("Berkas"); } else it.Type = "Folder";
                        l.Add(it);
                    }
                    catch { }
                }
            }
            catch { }
            { string ck; bool cd; SortOf(dir, out ck, out cd); NeedAges(l, ck); }
            FillAges(l); l.Sort(SortCmpFor(dir));
            _colCache[dir] = l;
            return l;
        }

        private static string Title(string p)
        {
            string n = Path.GetFileName(p.TrimEnd('\\'));
            if (string.IsNullOrEmpty(n)) { try { DriveInfo d = new DriveInfo(p); return (d.IsReady && d.VolumeLabel.Length > 0 ? d.VolumeLabel : L.T("Disk Lokal")) + " (" + p.TrimEnd('\\') + ")"; } catch { return p; } }
            return n;
        }

        private void GoBack() { if (_back.Count == 0) return; string p = _back[_back.Count - 1]; _back.RemoveAt(_back.Count - 1); _fwd.Add(_path); Navigate(p, false); }
        private void GoFwd() { if (_fwd.Count == 0) return; string p = _fwd[_fwd.Count - 1]; _fwd.RemoveAt(_fwd.Count - 1); _back.Add(_path); Navigate(p, false); }
        private void GoUp() { if (_path.TrimEnd('\\').EndsWith(":")) return; DirectoryInfo d = Directory.GetParent(_path.TrimEnd('\\')); if (d != null) Navigate(d.FullName, true); }

        private List<FinderItem> ArcItems(string inner)
        {
            List<FinderItem> l = new List<FinderItem>();
            foreach (ArcEntry e in _arc.Children(inner))
            {
                FinderItem it = new FinderItem();
                it.Name = Path.GetFileName(e.Inner); it.Path = _arc.File + "\\" + e.Inner; it.Modified = it.Created = e.Modified; it.IsDir = e.IsDir; it.Size = e.Size;
                string ext = Path.GetExtension(it.Name);
                it.Type = e.IsDir ? "Folder" : ext.Length > 1 ? ext.Substring(1).ToUpperInvariant() + L.T(" berkas") : L.T("Berkas");
                l.Add(it);
            }
            return l;
        }

        // Pekerjaan arsip berjalan di latar agar jendela tidak membeku.
        private bool Work(string msg, ThreadStart job, bool showError)
        {
            if (_busy) return false;
            _busy = true; _busyMsg = msg; Cursor old = Cursor; Cursor = Cursors.WaitCursor; Invalidate();
            Exception err = null;
            Thread t = new Thread(delegate () { try { job(); } catch (Exception ex) { err = ex; } });
            t.IsBackground = true; t.Start();
            while (t.IsAlive) { Application.DoEvents(); Thread.Sleep(15); }
            _busy = false; _busyMsg = null;
            if (IsDisposed) return false;
            Cursor = old; Invalidate();
            if (err == null) return true;
            Log.Write("finder arsip: " + err.Message);
            if (showError) MessageBox.Show(this, L.T("Arsip tidak bisa diproses: ") + err.Message, "Finder");
            return false;
        }

        private List<string> ArcReal(List<string> paths)
        {
            ArcListing a = _arc; List<string> inners = new List<string>(), r = null;
            foreach (string p in paths) inners.Add(p.Substring(a.File.Length).Trim('\\'));
            Work(L.T("Mengekstrak…"), delegate { r = ArchiveFs.ExtractToTemp(a, inners); }, true);
            return r ?? new List<string>();
        }

        private void ExtractHere(string file)
        {
            ArcListing a = null; string dest = null;
            if (!Work(L.T("Membuka arsip…"), delegate { a = ArchiveFs.Open(file); }, true) || a == null) return;
            dest = ArchiveFs.UniqueDest(file);
            if (!Work(L.T("Mengekstrak…"), delegate { Directory.CreateDirectory(dest); ArchiveFs.Extract(a, null, dest); }, true)) return;
            _dirty = true;
            Toast(L.T("Diekstrak ke ") + Path.GetFileName(dest));
        }

        private void ExtractTo(List<string> paths)
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.SelectedPath = ArchiveFs.HomeDir(_arc.File);
                if (d.ShowDialog(this) != DialogResult.OK) return;
                List<string> real = ArcReal(paths);
                if (real.Count > 0) FileOp(FO_COPY, real, d.SelectedPath);
            }
        }

        private void Toast(string msg)
        {
            _toast = msg; _toastAt = DateTime.Now; Invalidate();
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer(); t.Interval = 1700;
            t.Tick += delegate { t.Stop(); t.Dispose(); if (!IsDisposed) Invalidate(); };
            t.Start();
        }

        private void Load()
        {
            if (_arc != null) { _items = ArcItems(_arcInner); ApplyView(); return; }
            List<FinderItem> l = new List<FinderItem>();
            try
            {
                DirectoryInfo di = new DirectoryInfo(_path);
                foreach (FileSystemInfo fi in di.EnumerateFileSystemInfos())
                {
                    try
                    {
                        if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        FinderItem it = new FinderItem();
                        it.Name = fi.Name; it.Path = fi.FullName; it.Modified = fi.LastWriteTime; it.Created = fi.CreationTime;
                        it.IsDir = (fi.Attributes & FileAttributes.Directory) != 0;
                        if (!it.IsDir) { it.Size = ((FileInfo)fi).Length; string ext = Path.GetExtension(fi.Name); it.Type = ext.Length > 1 ? ext.Substring(1).ToUpperInvariant() + L.T(" berkas") : L.T("Berkas"); }
                        else it.Type = "Folder";
                        if (fi.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) { it.Name = Path.GetFileNameWithoutExtension(fi.Name); it.Type = L.T("Pintasan"); }
                        l.Add(it);
                    }
                    catch { }
                }
            }
            catch (Exception ex) { Log.Write("finder load: " + ex.Message); }
            _items = l;
            NeedAges(l, _sortKey);
            ApplyView();
        }

        private void ApplyView()
        {
            string[] words = Words(_query);
            List<FinderItem> v = words.Length == 0 ? new List<FinderItem>(_items) : _items.FindAll(delegate (FinderItem i) { return NameMatch(LeafOf(i.Path), words); });
            if (words.Length > 0) v.AddRange(_found);   // hasil dari subfolder
            FillAges(v);
            v.Sort(SortCmp(_sortKey, _sortDesc));
            string anchor = _anchor >= 0 && _anchor < _view.Count ? _view[_anchor].Path : null;
            _view = v;
            _anchor = anchor == null ? -1 : IndexOfPath(anchor);   // jangkar Shift+klik mengikuti berkasnya, bukan nomor barisnya
            _hoverIdx = -1;
        }

        private Comparison<FinderItem> SortCmp(string key, bool desc)
        {
            Comparison<FinderItem> cmp;
            switch (key)
            {
                case "date": cmp = delegate (FinderItem a, FinderItem b) { return a.Newest.CompareTo(b.Newest); }; break;
                case "created": cmp = delegate (FinderItem a, FinderItem b) { return a.Created.CompareTo(b.Created); }; break;
                case "size": cmp = delegate (FinderItem a, FinderItem b) { return a.Size.CompareTo(b.Size); }; break;
                case "type": cmp = delegate (FinderItem a, FinderItem b) { return string.Compare(a.Type, b.Type, StringComparison.CurrentCultureIgnoreCase); }; break;
                default: cmp = delegate (FinderItem a, FinderItem b) { return NaturalCompare(a.Name, b.Name); }; break;
            }
            return delegate (FinderItem a, FinderItem b)
            {
                if (a.IsDir != b.IsDir && key == "name") return a.IsDir ? -1 : 1;
                int c = cmp(a, b); if (c == 0) c = NaturalCompare(a.Name, b.Name);
                return desc ? -c : c;
            };
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int StrCmpLogicalW(string a, string b);
        private static int NaturalCompare(string a, string b) { return StrCmpLogicalW(a ?? "", b ?? ""); }

        private void Watch()
        {
            if (_fw != null) { _fw.Dispose(); _fw = null; }
            if (_arc != null) return;
            try
            {
                _fw = new FileSystemWatcher(_path); _fw.IncludeSubdirectories = false;
                _fw.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite;
                string wp = _path;
                FileSystemEventHandler h = delegate { _dirty = true; BumpAges(wp); };
                _fw.Created += h; _fw.Deleted += h; _fw.Changed += h; _fw.Renamed += delegate { _dirty = true; BumpAges(wp); };
                _fw.EnableRaisingEvents = true;
            }
            catch { }
        }

        private int _dirtyWait;
        private void Step()
        {
            bool inv = false;
            if (_dirty) { if (++_dirtyWait > 15) { _dirty = false; _dirtyWait = 0; HashSet<string> keep = new HashSet<string>(_sel, StringComparer.OrdinalIgnoreCase); Load(); foreach (string s in keep) if (_items.Exists(delegate (FinderItem i) { return string.Equals(i.Path, s, StringComparison.OrdinalIgnoreCase); })) _sel.Add(s); inv = true; } }
            if (_band)
            {
                Rectangle bc = ContentRect; int top = _mode == "list" ? ListTop : bc.Top, edge = Ui.P(28); float v = 0;
                if (_bandPt.Y < top + edge) v = _bandPt.Y - (top + edge); else if (_bandPt.Y > bc.Bottom - edge) v = _bandPt.Y - (bc.Bottom - edge);
                if (v != 0) { _scrollT += Math.Max(-Ui.P(40), Math.Min(Ui.P(40), v * 0.35f)); ClampScroll(); }
                UpdateBand(); inv = true;
            }
            if (Math.Abs(_scroll - _scrollT) > 0.5f) { _scroll += (_scrollT - _scroll) * 0.28f; inv = true; } else if (_scroll != _scrollT) { _scroll = _scrollT; inv = true; }
            if (_thumbsReady) { _thumbsReady = false; inv = true; }
            if ((DateTime.Now - _lastThumbAt).TotalMilliseconds < 260) inv = true;          // thumbnail memudar masuk
            if ((DateTime.Now - _navAt).TotalMilliseconds < 280) inv = true;               // transisi pindah folder
            if (_qlPath != null && (DateTime.Now - _qlAt).TotalMilliseconds < 230) inv = true;
            if (_hoverShown != _hoverIdx) { _hoverShown = _hoverIdx; _hoverA = 0; }
            if (_hoverIdx >= 0 && _hoverA < 1) { _hoverA = Math.Min(1, _hoverA + 0.18f); inv = true; }
            if (Math.Abs(_colX - _colXT) > 0.5f) { _colX += (_colXT - _colX) * 0.22f; inv = true; } else _colX = _colXT;
            if (DrainSearch()) inv = true;
            if (DrainAges()) inv = true;
            SyncDoc();
            if (inv) Invalidate();
        }

        // ---------- pratinjau isi dokumen ----------
        private bool DocOn(string path) { return DocPreviewHost.Enabled && DocPreviewHost.IsDoc(path) && !string.Equals(path, _docFail, StringComparison.OrdinalIgnoreCase); }

        private void SyncDoc()
        {
            string want = null; Rectangle rc = Rectangle.Empty;
            if (_docFail != null)
            {
                FinderItem cur = _qlPath == null && _sel.Count == 1 ? Primary() : null;
                string now = _qlPath != null ? _qlReal : cur != null ? cur.Path : null;
                if (!string.Equals(now, _docFail, StringComparison.OrdinalIgnoreCase)) { _docFail = null; _docFailText = null; Invalidate(); }   // pindah pilihan: boleh dicoba lagi nanti
            }
            if (!_band && !_busy && WindowState != FormWindowState.Minimized)
            {
                if (_qlPath != null) { if (_qlReal != null && DocOn(_qlReal)) { want = _qlReal; rc = Rectangle.Round(QlArea()); } }
                else if (_mode == "column" && _arc == null && _sel.Count == 1 && _colPvOk)
                {
                    FinderItem one = Primary();
                    if (one != null && !one.IsDir && DocOn(one.Path)) { want = one.Path; rc = _colPv; }
                }
            }
            if (want == null || rc.Width < Ui.P(100) || rc.Height < Ui.P(80)) { _docPend = null; if (_doc != null) { CloseDoc(false); Invalidate(); } return; }
            if (_doc != null && string.Equals(want, _docPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!_docReady && (DateTime.Now - _docOpenAt).TotalSeconds > 20) { Log.Write("pratinjau dokumen: batas waktu " + Path.GetExtension(want)); DocFailed(want); return; }
                if (_docPanel.Bounds != rc) { _docPanel.Bounds = rc; _doc.Resize(rc.Width, rc.Height); }
                return;
            }
            if (!string.Equals(want, _docPend, StringComparison.OrdinalIgnoreCase)) { _docPend = want; _docPendAt = DateTime.Now; if (_doc != null) CloseDoc(false); return; }
            if ((DateTime.Now - _docPendAt).TotalMilliseconds < 300) return;   // tunggu pilihan berhenti agar menelusuri berkas tetap ringan
            OpenDoc(want, rc);
        }

        private void OpenDoc(string path, Rectangle rc)
        {
            Panel p = new Panel(); p.BackColor = CMain; p.Bounds = rc;
            p.Paint += delegate (object s, PaintEventArgs e)
            {
                using (SolidBrush b = new SolidBrush(CDim)) using (StringFormat sf = new StringFormat())
                { sf.Alignment = sf.LineAlignment = StringAlignment.Center; e.Graphics.DrawString(L.T("Memuat pratinjau\u2026"), _f, b, p.ClientRectangle, sf); }
            };
            Controls.Add(p); p.BringToFront();
            _docPanel = p; _docPath = path; _docPend = null; _docReady = false; _docOpenAt = DateTime.Now;
            DocPreviewHost host = null;
            host = new DocPreviewHost(p.Handle, path, rc.Width, rc.Height, delegate (bool ok)
            {
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (IsDisposed || _doc != host) return;
                        if (!ok) { DocFailed(path); return; }
                        _docReady = true;
                        if (Form.ActiveForm == this && !_search.ContainsFocus) SetFocus(Handle);   // keyboard tetap di daftar berkas
                    });
                }
                catch { }
            });
            _doc = host;
        }

        // Handler menolak atau macet: tampilkan teks dokumen yang dibaca langsung bila bisa.
        private void DocFailed(string path)
        {
            _docFail = path; _docFailText = null;
            CloseDoc(false); Invalidate();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string t = null;
                try { t = DocText.Extract(path); } catch (Exception ex) { Log.Write("teks dokumen: " + ex.Message); }
                try
                {
                    if (!IsDisposed && IsHandleCreated) BeginInvoke((MethodInvoker)delegate { if (string.Equals(path, _docFail, StringComparison.OrdinalIgnoreCase)) { _docFailText = t; Invalidate(); } });
                }
                catch { }
            });
        }

        private void DrawDocText(Graphics g, RectangleF r)
        {
            using (GraphicsPath gp = Glass.Round(r, Ui.Pf(8))) using (SolidBrush b = new SolidBrush(CTool)) g.FillPath(b, gp);
            using (SolidBrush db = new SolidBrush(CDim)) g.DrawString(L.T("Tampilan teks saja"), _fs, db, r.X + Ui.Pf(12), r.Y + Ui.Pf(8));
            RectangleF t = new RectangleF(r.X + Ui.Pf(12), r.Y + Ui.Pf(30), r.Width - Ui.Pf(24), r.Height - Ui.Pf(38));
            Region old = g.Clip; g.SetClip(t, CombineMode.Intersect);
            using (SolidBrush tb = new SolidBrush(CText)) g.DrawString(_docFailText, _f, tb, t);
            g.Clip = old;
        }

        // Panel dibuang setelah handler selesai agar jendela di proses lain tidak ikut menahan thread UI.
        private void CloseDoc(bool wait)
        {
            if (_doc == null) return;
            DocPreviewHost host = _doc; Panel p = _docPanel;
            _doc = null; _docPanel = null; _docPath = null; _docReady = false;
            host.Stop();
            p.Visible = false;
            if (wait) { host.Done.WaitOne(800); return; }
            ThreadPool.RegisterWaitForSingleObject(host.Done, delegate
            {
                try { if (!IsDisposed && IsHandleCreated) BeginInvoke((MethodInvoker)delegate { p.Dispose(); }); } catch { }
            }, null, -1, true);
        }

        // ---------- thumbnail (thread STA terpisah) ----------
        private volatile bool _thumbsReady;
        private int ThumbSize { get { return _mode == "icon" ? Ui.P(64) : Ui.P(20); } }

        private Bitmap Thumb(FinderItem it) { return ThumbOf(it, ThumbSize); }

        private Bitmap ThumbOf(FinderItem it, int size)
        {
            if (it.IsDir) return null;   // folder digambar sendiri (biru gaya macOS)
            string key = it.Path + "|" + size;
            lock (_thumbs)
            {
                Bitmap b;
                if (_thumbs.TryGetValue(key, out b)) return b;
                if (_thumbPending.Add(key)) { _thumbQ.Enqueue(key); _thumbWake.Set(); }
            }
            return null;
        }

        private void ThumbLoop()
        {
            while (!_closed)
            {
                string key = null;
                lock (_thumbs) if (_thumbQ.Count > 0) key = _thumbQ.Dequeue();
                if (key == null) { _thumbWake.WaitOne(500); continue; }
                int bar = key.LastIndexOf('|'); string path = key.Substring(0, bar); int sz = int.Parse(key.Substring(bar + 1));
                Bitmap b = null;
                try { b = ShellImage.Get(File.Exists(path) || Directory.Exists(path) ? path : ArchiveFs.IconProxy(path), sz * 2, 0); } catch { }
                if (b != null && (b.Width > sz || b.Height > sz))
                {
                    float k = Math.Min((float)sz / b.Width, (float)sz / b.Height);
                    Bitmap s = new Bitmap(Math.Max(1, (int)(b.Width * k)), Math.Max(1, (int)(b.Height * k)), PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(s)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.DrawImage(b, 0, 0, s.Width, s.Height); }
                    b.Dispose(); b = s;
                }
                lock (_thumbs) { _thumbs[key] = b; _thumbPending.Remove(key); _thumbAt[key] = DateTime.Now; }
                _lastThumbAt = DateTime.Now;
                _thumbsReady = true;
            }
        }

        // ---------- geometri ----------
        private int Cols { get { return Math.Max(1, (ContentRect.Width - Ui.P(16)) / Ui.P(112)); } }
        private int CellW { get { return (ContentRect.Width - Ui.P(16)) / Cols; } }
        private int CellH { get { return Ui.P(112); } }
        private int RowH { get { return Ui.P(26); } }
        private int ListTop { get { return _mode == "column" ? ContentRect.Top : ContentRect.Top + Ui.P(26); } }
        private float LastColX;   // diperbarui saat kolom digambar

        private RectangleF ItemRect(int i)
        {
            Rectangle c = ContentRect;
            if (_mode == "icon")
            {
                int col = i % Cols, row = i / Cols;
                return new RectangleF(c.Left + Ui.P(8) + col * CellW, c.Top + Ui.P(10) + row * CellH - _scroll, CellW, CellH);
            }
            if (_mode == "column") return new RectangleF(LastColX + Ui.P(4), c.Top + Ui.P(6) + i * RowH - _scroll, ColW - Ui.P(8), RowH);
            return new RectangleF(c.Left, ListTop + i * RowH - _scroll, c.Width, RowH);
        }

        private float ContentHeight { get { return _mode == "icon" ? Ui.P(20) + ((_view.Count + Cols - 1) / Cols) * CellH : _mode == "column" ? Ui.P(12) + _view.Count * RowH : Ui.P(30) + _view.Count * RowH; } }

        private int HitItem(Point p)
        {
            Rectangle c = ContentRect;
            if (!c.Contains(p)) return -1;
            if (_mode == "list" && p.Y < ListTop) return -1;
            if (_mode == "column") { float lx = LastColX; if (p.X < lx || p.X > lx + ColW) return -1; }
            for (int i = 0; i < _view.Count; i++)
            {
                RectangleF r = ItemRect(i);
                if (r.Bottom < c.Top || r.Top > c.Bottom) continue;
                if (_mode == "icon") { RectangleF hit = new RectangleF(r.X + Ui.P(10), r.Y + Ui.P(2), r.Width - Ui.P(20), r.Height - Ui.P(6)); if (hit.Contains(p)) return i; }
                else if (r.Contains(p)) return i;
            }
            return -1;
        }

        private void DrawThumb(Graphics g, FinderItem it, int size, Bitmap t, float x, float y)
        {
            DateTime at; double ms = 999;
            lock (_thumbs) if (_thumbAt.TryGetValue(it.Path + "|" + size, out at)) ms = (DateTime.Now - at).TotalMilliseconds;
            float a = (float)Math.Min(1, ms / 200.0);
            if (a >= 0.999f) { g.DrawImage(t, x, y, t.Width, t.Height); return; }
            using (ImageAttributes ia = new ImageAttributes())
            {
                ColorMatrix cm = new ColorMatrix(); cm.Matrix33 = a; ia.SetColorMatrix(cm);
                g.DrawImage(t, new Rectangle((int)x, (int)y, t.Width, t.Height), 0, 0, t.Width, t.Height, GraphicsUnit.Pixel, ia);
            }
        }

        private Rectangle SearchRect { get { int p = Pad; return new Rectangle(ClientSize.Width - p - Ui.P(232), p + Ui.P(13), Ui.P(216), Ui.P(26)); } }

        private RectangleF LightRect(int i) { int p = Pad; float d = Ui.Pf(13); return new RectangleF(p + Ui.P(18) + i * Ui.Pf(21), p + (TopH - d) / 2f, d, d); }
        private int LightHit(Point p) { for (int i = 0; i < 3; i++) { RectangleF r = LightRect(i); r.Inflate(Ui.Pf(3), Ui.Pf(3)); if (r.Contains(p)) return i; } return -1; }

        private readonly Dictionary<string, RectangleF> _tools = new Dictionary<string, RectangleF>();
        private string ToolHit(Point p) { foreach (KeyValuePair<string, RectangleF> kv in _tools) if (kv.Value.Contains(p)) return kv.Key; return null; }

        private readonly List<KeyValuePair<string, RectangleF>> _sideHits = new List<KeyValuePair<string, RectangleF>>();
        private readonly List<KeyValuePair<string, RectangleF>> _crumbs = new List<KeyValuePair<string, RectangleF>>();
        private readonly Dictionary<string, RectangleF> _heads = new Dictionary<string, RectangleF>();

        // ---------- menggambar ----------
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            int p = Pad, W = ClientSize.Width, H = ClientSize.Height;
            using (SolidBrush b = new SolidBrush(CMain)) g.FillRectangle(b, 0, 0, W, H);
            DrawSidebar(g, p, H);
            DrawToolbar(g, p, W);
            DrawTabs(g, p, W);
            DrawContent(g);
            DrawPathBar(g, p, W, H);
            if (_qlPath != null) DrawQuickLook(g, W, H);
        }

        private static readonly string[,] Favs = {
            { L.T("Rumah"), "", "home" }, { "Desktop", "", "desktop" }, { L.T("Dokumen"), "", "docs" },
            { L.T("Unduhan"), "", "dl" }, { L.T("Gambar"), "", "pics" }, { L.T("Musik"), "", "music" }, { "Video", "", "video" } };

        private string FavPath(string id)
        {
            switch (id)
            {
                case "home": return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                case "desktop": return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                case "docs": return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                case "dl": return Known("{374DE290-123F-4565-9164-39C4925E467B}");
                case "pics": return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                case "music": return Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
                case "video": return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            }
            return id;
        }

        private void DrawSidebar(Graphics g, int p, int H)
        {
            _sideHits.Clear();
            using (SolidBrush b = new SolidBrush(CSide)) g.FillRectangle(b, p, p, SideW, H - 2 * p);
            using (Pen ln = new Pen(CLine)) g.DrawLine(ln, p + SideW - 1, p, p + SideW - 1, H - p);
            // traffic light
            Color[] on = { Color.FromArgb(255, 95, 87), Color.FromArgb(254, 188, 46), Color.FromArgb(40, 200, 64) };
            string[] gly = { "", "", WindowState == FormWindowState.Maximized ? "" : "" };
            bool act = Form.ActiveForm == this || _hoverLight >= 0;
            for (int i = 0; i < 3; i++)
            {
                RectangleF r = LightRect(i);
                using (SolidBrush lb = new SolidBrush(act ? on[i] : Color.FromArgb(80, 80, 88))) g.FillEllipse(lb, r);
                if (_hoverLight >= 0) using (Font f = Glyphs.Font(Ui.Pf(8))) using (SolidBrush gb = new SolidBrush(Color.FromArgb(190, 60, 20, 10))) Glyphs.Draw(g, gly[i], f, gb, r);
            }
            float y = p + TopH + Ui.Pf(4);
            Section(g, L.T("Favorit"), p, ref y);
            for (int i = 0; i < Favs.GetLength(0); i++) SideItem(g, Favs[i, 0], Favs[i, 1], FavPath(Favs[i, 2]), p, ref y);
            y += Ui.Pf(8);
            Section(g, L.T("Lokasi"), p, ref y);
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable && d.DriveType != DriveType.Network)) continue;
                    string label = (d.VolumeLabel.Length > 0 ? d.VolumeLabel : L.T("Disk Lokal")) + " (" + d.Name.TrimEnd('\\') + ")";
                    SideItem(g, label, d.DriveType == DriveType.Removable ? "" : "", d.RootDirectory.FullName, p, ref y);
                }
                catch { }
            }
            SideItem(g, L.T("Tong Sampah"), "", "shell:RecycleBinFolder", p, ref y);
        }

        private void Section(Graphics g, string t, int p, ref float y)
        {
            using (SolidBrush b = new SolidBrush(CDim)) g.DrawString(t, _fsb, b, p + Ui.Pf(16), y);
            y += Ui.Pf(22);
        }

        private void SideItem(Graphics g, string name, string glyph, string target, int p, ref float y)
        {
            RectangleF r = new RectangleF(p + Ui.Pf(8), y, SideW - Ui.Pf(16), Ui.Pf(26));
            bool cur = target != null && _path != null && string.Equals(target.TrimEnd('\\'), _path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            if (cur || _hoverSide == target)
                using (GraphicsPath gp = Glass.Round(r, Ui.Pf(6))) using (SolidBrush b = new SolidBrush(cur ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(30, 255, 255, 255))) g.FillPath(b, gp);
            using (SolidBrush ib = new SolidBrush(CAccent)) Glyphs.Draw(g, glyph, _glS, ib, new RectangleF(r.X + Ui.Pf(6), r.Y, Ui.Pf(20), r.Height));
            using (SolidBrush tb = new SolidBrush(CText)) g.DrawString(Fit(g, name, _f, r.Width - Ui.Pf(36)), _f, tb, r.X + Ui.Pf(32), r.Y + (r.Height - _f.GetHeight(g)) / 2f);
            _sideHits.Add(new KeyValuePair<string, RectangleF>(target, r));
            y += Ui.Pf(28);
        }

        private void DrawToolbar(Graphics g, int p, int W)
        {
            _tools.Clear();
            Rectangle t = new Rectangle(p + SideW, p, W - 2 * p - SideW, TopH);
            using (SolidBrush b = new SolidBrush(CTool)) g.FillRectangle(b, t);
            using (Pen ln = new Pen(CLine)) g.DrawLine(ln, t.Left, t.Bottom - 1, t.Right, t.Bottom - 1);
            float x = t.Left + Ui.Pf(12), cy = t.Top + TopH / 2f;
            ToolBtn(g, "back", "", ref x, cy, _back.Count > 0);
            ToolBtn(g, "fwd", "", ref x, cy, _fwd.Count > 0);
            x += Ui.Pf(8);
            // mode tampilan (segmen)
            Rectangle s = SearchRect;
            float segW = Ui.Pf(96), segH = Ui.Pf(26);
            RectangleF seg = new RectangleF(s.Left - Ui.Pf(16) - segW, cy - segH / 2f, segW, segH);
            // tab baru & urutan (disembunyikan bila jendela terlalu sempit)
            float right = seg.X - Ui.Pf(8), bx = right - Ui.Pf(64);
            if (bx > x + Ui.Pf(60)) { right = bx; ToolBtn(g, "newtab", "\uE710", ref bx, cy, true); ToolBtn(g, "sort", "\uE8CB", ref bx, cy, true); }
            float titleW = right - x - Ui.Pf(8) - (_arc != null ? Ui.Pf(84) : 0);
            if (titleW > Ui.Pf(24)) using (SolidBrush tb = new SolidBrush(CText)) g.DrawString(Fit(g, Title(_path ?? ""), _ft, Math.Min(Ui.Pf(320), titleW)), _ft, tb, x, cy - _ft.GetHeight(g) / 2f);
            if (_arc != null)
            {
                RectangleF eb = new RectangleF(right - Ui.Pf(84), cy - segH / 2f, Ui.Pf(80), segH);
                using (GraphicsPath ep = Glass.Round(eb, Ui.Pf(6))) using (SolidBrush ebb = new SolidBrush(_hoverTool == "extract" ? CAccent : Color.FromArgb(54, 54, 62))) g.FillPath(ebb, ep);
                using (SolidBrush tb2 = new SolidBrush(CText)) using (StringFormat esf = new StringFormat()) { esf.Alignment = esf.LineAlignment = StringAlignment.Center; g.DrawString(L.T("Ekstrak"), _fs, tb2, eb, esf); }
                _tools["extract"] = eb;
            }
            using (GraphicsPath sp = Glass.Round(seg, Ui.Pf(6))) using (SolidBrush sb = new SolidBrush(Color.FromArgb(54, 54, 62))) g.FillPath(sb, sp);
            string[] modes = { "icon", "list", "column" }; string[] mg = { "\uF0E2", "\uE8FD", null };
            for (int i = 0; i < 3; i++)
            {
                RectangleF r = new RectangleF(seg.X + i * segW / 3f, seg.Y, segW / 3f, segH);
                if (_mode == modes[i]) { RectangleF rr = r; rr.Inflate(-Ui.Pf(2), -Ui.Pf(2)); using (GraphicsPath sp = Glass.Round(rr, Ui.Pf(5))) using (SolidBrush ab = new SolidBrush(Color.FromArgb(96, 96, 108))) g.FillPath(ab, sp); }
                else if (_hoverTool == "mode_" + modes[i]) { RectangleF rr = r; rr.Inflate(-Ui.Pf(2), -Ui.Pf(2)); using (GraphicsPath sp = Glass.Round(rr, Ui.Pf(5))) using (SolidBrush ab = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillPath(ab, sp); }
                if (mg[i] != null) using (SolidBrush ib = new SolidBrush(CText)) Glyphs.Draw(g, mg[i], _glS, ib, r);
                else using (Pen pn = new Pen(CText, Ui.Pf(1.3)))   // ikon kolom: tiga kolom
                {
                    float w = Ui.Pf(14), h = Ui.Pf(11), x0 = r.X + (r.Width - w) / 2f, y0 = r.Y + (r.Height - h) / 2f;
                    g.DrawRectangle(pn, x0, y0, w, h); g.DrawLine(pn, x0 + w / 3f, y0, x0 + w / 3f, y0 + h); g.DrawLine(pn, x0 + 2 * w / 3f, y0, x0 + 2 * w / 3f, y0 + h);
                }
                _tools["mode_" + modes[i]] = r;
            }
            // kolom cari
            RectangleF sr = s;
            using (GraphicsPath sp = Glass.Round(sr, Ui.Pf(7))) using (SolidBrush sb = new SolidBrush(Color.FromArgb(54, 54, 62))) g.FillPath(sb, sp);
            using (SolidBrush ib = new SolidBrush(CDim)) Glyphs.Draw(g, Glyphs.Search, _glS, ib, new RectangleF(sr.X + Ui.Pf(4), sr.Y, Ui.Pf(22), sr.Height));
            int th = _search.PreferredHeight;
            Rectangle tr = new Rectangle(s.Left + Ui.P(28), s.Top + (s.Height - th) / 2 + 1, s.Width - Ui.P(36), th);
            if (_search.Bounds != tr) _search.Bounds = tr;
            if (_search.Text.Length == 0 && !_search.Focused)
                using (SolidBrush pb = new SolidBrush(CDim)) g.DrawString(L.T("Cari"), _f, pb, tr.X, tr.Y);
        }

        private void ToolBtn(Graphics g, string id, string glyph, ref float x, float cy, bool enabled)
        {
            RectangleF r = new RectangleF(x, cy - Ui.Pf(14), Ui.Pf(30), Ui.Pf(28));
            if (_hoverTool == id && enabled) using (GraphicsPath gp = Glass.Round(r, Ui.Pf(6))) using (SolidBrush hb = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillPath(hb, gp);
            using (SolidBrush b = new SolidBrush(enabled ? CText : Color.FromArgb(90, 90, 98))) Glyphs.Draw(g, glyph, _gl, b, r);
            _tools[id] = r;
            x += r.Width + Ui.Pf(2);
        }

        private void DrawContent(Graphics g)
        {
            Rectangle c = ContentRect;
            Region old = g.Clip; g.SetClip(c);
            _contentH = ContentHeight;
            float nt = NavT;
            GraphicsState gs = g.Save();
            if (nt < 1) g.TranslateTransform(_mode == "column" ? 0 : 0, (1 - nt) * Ui.Pf(12));
            if (_mode == "list") DrawList(g, c); else if (_mode == "column") DrawColumns(g, c); else DrawIcons(g, c);
            g.Restore(gs);
            if (nt < 1) using (SolidBrush fade = new SolidBrush(Color.FromArgb((int)(220 * (1 - nt)), CMain))) g.FillRectangle(fade, c);   // memudar masuk
            if (_view.Count == 0)
                using (SolidBrush b = new SolidBrush(CDim)) using (StringFormat sf = new StringFormat())
                { sf.Alignment = sf.LineAlignment = StringAlignment.Center; g.DrawString(Searching ? L.T("Mencari…") : _query.Length > 0 ? L.T("Tidak ada yang cocok dengan “") + _query + "”" : L.T("Folder ini kosong"), _f, b, c, sf); }
            if (_band)
            {
                RectangleF br = BandRect();
                using (SolidBrush bb = new SolidBrush(Color.FromArgb(50, CAccent))) g.FillRectangle(bb, br);
                using (Pen bp = new Pen(Color.FromArgb(190, CAccent))) g.DrawRectangle(bp, br.X, br.Y, br.Width, br.Height);
            }
            g.Clip = old;
            // bilah gulir tipis
            float viewH = _mode == "list" ? c.Height - Ui.P(26) : c.Height;
            if (_contentH > viewH + 1 && _mode != "column")
            {
                float k = viewH / _contentH, bh = Math.Max(Ui.Pf(30), viewH * k), by = (_mode == "list" ? ListTop : c.Top) + (viewH - bh) * (_scroll / Math.Max(1, _contentH - viewH));
                using (GraphicsPath sp = Glass.Round(new RectangleF(c.Right - Ui.Pf(7), by, Ui.Pf(4), bh), Ui.Pf(2))) using (SolidBrush sb = new SolidBrush(Color.FromArgb(90, 255, 255, 255))) g.FillPath(sb, sp);
            }
        }

        private void DrawIcons(Graphics g, Rectangle c)
        {
            using (StringFormat sf = new StringFormat())
            using (SolidBrush tb = new SolidBrush(CText)) using (SolidBrush selTb = new SolidBrush(Color.White))
            {
                sf.Alignment = StringAlignment.Center; sf.Trimming = StringTrimming.EllipsisCharacter;
                for (int i = 0; i < _view.Count; i++)
                {
                    RectangleF r = ItemRect(i);
                    if (r.Bottom < c.Top || r.Top > c.Bottom) continue;
                    FinderItem it = _view[i];
                    bool sel = _sel.Contains(it.Path);
                    float isz = Ui.Pf(64);
                    RectangleF ir = new RectangleF(r.X + (r.Width - isz) / 2f, r.Y + Ui.Pf(6), isz, isz);
                    if (sel || i == _hoverIdx)
                        using (GraphicsPath gp = Glass.Round(new RectangleF(ir.X - Ui.Pf(6), ir.Y - Ui.Pf(4), isz + Ui.Pf(12), isz + Ui.Pf(8)), Ui.Pf(8)))
                        using (SolidBrush hb = new SolidBrush(sel ? Color.FromArgb(60, 255, 255, 255) : Color.FromArgb((int)(26 * _hoverA), 255, 255, 255))) g.FillPath(hb, gp);
                    Bitmap t = Thumb(it);
                    if (t != null) DrawThumb(g, it, ThumbSize, t, ir.X + (isz - t.Width) / 2f, ir.Y + (isz - t.Height) / 2f);
                    else DrawFallbackIcon(g, it, ir);
                    RectangleF lr = new RectangleF(r.X + Ui.Pf(6), ir.Bottom + Ui.Pf(8), r.Width - Ui.Pf(12), _f.GetHeight(g) * 2 + 2);
                    string nm = it.Name;
                    if (sel)
                    {
                        SizeF ns = g.MeasureString(nm, _f, (int)lr.Width, sf);
                        RectangleF pill = new RectangleF(r.X + (r.Width - Math.Min(lr.Width, ns.Width + Ui.Pf(10))) / 2f, lr.Y - Ui.Pf(1), Math.Min(lr.Width, ns.Width + Ui.Pf(10)), Math.Min(lr.Height, ns.Height) + Ui.Pf(2));
                        using (GraphicsPath gp = Glass.Round(pill, Ui.Pf(4))) using (SolidBrush ab = new SolidBrush(CAccent)) g.FillPath(ab, gp);
                    }
                    if (_renamePath != it.Path) g.DrawString(nm, _f, sel ? selTb : tb, lr, sf);
                }
            }
        }

        // ---------- tampilan kolom ----------
        private void DrawColumns(Graphics g, Rectangle c)
        {
            _colHits.Clear(); _colAreas.Clear();
            List<string> chain = Chain();
            LastColX = c.Left + (chain.Count - 1) * ColW - _colX;
            FinderItem one = _sel.Count == 1 ? Primary() : null;
            bool preview = one != null && !one.IsDir;
            int cols = chain.Count + (preview ? 1 : 0);
            bool docPv = preview && _arc == null && DocOn(one.Path);
            bool docTxt = preview && _arc == null && DocPreviewHost.Enabled && _docFailText != null && string.Equals(one.Path, _docFail, StringComparison.OrdinalIgnoreCase);
            _colPvOk = false;
            _colXT = Math.Max(0, cols * ColW + (docPv || docTxt ? Ui.P(300) : preview ? Ui.P(60) : 0) - c.Width);
            for (int k = 0; k < chain.Count; k++)
            {
                string dir = chain[k];
                float x = c.Left + k * ColW - _colX;
                if (x + ColW < c.Left || x > c.Right) continue;
                RectangleF col = new RectangleF(x, c.Top, ColW, c.Height);
                _colAreas.Add(new KeyValuePair<string, RectangleF>(dir, col));
                using (Pen ln = new Pen(CLine)) g.DrawLine(ln, col.Right - 1, c.Top, col.Right - 1, c.Bottom);
                bool last = k == chain.Count - 1;
                List<FinderItem> items = last ? _view : ColList(dir);
                string next = last ? null : chain[k + 1];
                float sy = last ? _scroll : ColScrollFor(dir, items, next, c.Height);
                for (int i = 0; i < items.Count; i++)
                {
                    RectangleF r = new RectangleF(x + Ui.Pf(4), c.Top + Ui.Pf(6) + i * RowH - sy, ColW - Ui.Pf(8), RowH);
                    if (r.Bottom < c.Top || r.Top > c.Bottom) continue;
                    FinderItem it = items[i];
                    bool onPath = next != null && string.Equals(it.Path, next, StringComparison.OrdinalIgnoreCase);
                    bool sel = last && _sel.Contains(it.Path);
                    if (sel || onPath)
                        using (GraphicsPath gp = Glass.Round(r, Ui.Pf(5))) using (SolidBrush sb = new SolidBrush(sel ? CAccent : Color.FromArgb(70, 255, 255, 255))) g.FillPath(sb, gp);
                    else if (last && i == _hoverIdx)
                        using (GraphicsPath gp = Glass.Round(r, Ui.Pf(5))) using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(24 * _hoverA), 255, 255, 255))) g.FillPath(hb, gp);
                    RectangleF ir = new RectangleF(r.X + Ui.Pf(6), r.Y + (r.Height - Ui.Pf(18)) / 2f, Ui.Pf(18), Ui.Pf(18));
                    Bitmap t = ThumbOf(it, Ui.P(20));
                    if (t != null) DrawThumb(g, it, Ui.P(20), t, ir.X + (ir.Width - t.Width) / 2f, ir.Y + (ir.Height - t.Height) / 2f); else DrawFallbackIcon(g, it, ir);
                    using (SolidBrush tb = new SolidBrush(sel ? Color.White : CText))
                        if (!(last && _renamePath == it.Path)) g.DrawString(Fit(g, it.Name, _f, r.Width - Ui.Pf(48)), _f, tb, r.X + Ui.Pf(30), r.Y + (r.Height - _f.GetHeight(g)) / 2f);
                    if (it.IsDir) using (SolidBrush cb = new SolidBrush(sel || onPath ? Color.White : CDim)) Glyphs.Draw(g, "\uE76C", Glyphs.Font(Ui.Pf(9)), cb, new RectangleF(r.Right - Ui.Pf(18), r.Y, Ui.Pf(14), r.Height));
                    if (!last) _colHits.Add(new KeyValuePair<string, RectangleF>(it.Path, r));
                }
                if (items.Count == 0)
                    using (SolidBrush db = new SolidBrush(CDim)) using (StringFormat sf = new StringFormat()) { sf.Alignment = StringAlignment.Center; g.DrawString(L.T("Kosong"), _fs, db, new RectangleF(x, c.Top + Ui.Pf(20), ColW, Ui.Pf(20)), sf); }
            }
            if (preview)
            {
                float x = c.Left + chain.Count * ColW - _colX;
                RectangleF pv = new RectangleF(x, c.Top, Math.Max(ColW, c.Right - x), c.Height);
                float sz = Math.Min(pv.Width - Ui.Pf(40), Ui.Pf(200));
                Bitmap big = docPv || docTxt ? null : ThumbOf(one, Ui.P(200));   // thumbnail dokumen bisa lama dan menahan antrean
                RectangleF ir = new RectangleF(pv.X + (pv.Width - sz) / 2f, pv.Y + Ui.Pf(26), sz, sz);
                if (docTxt) { ir = new RectangleF(pv.X + Ui.Pf(10), pv.Y + Ui.Pf(10), pv.Width - Ui.Pf(20), Math.Max(Ui.Pf(120), pv.Height - Ui.Pf(112))); DrawDocText(g, ir); }
                else if (docPv) { ir = new RectangleF(pv.X + Ui.Pf(10), pv.Y + Ui.Pf(10), pv.Width - Ui.Pf(20), Math.Max(Ui.Pf(120), pv.Height - Ui.Pf(112))); _colPv = Rectangle.Round(ir); _colPvOk = true; }
                else if (big != null) { float k2 = Math.Min(sz / big.Width, sz / big.Height); float w = big.Width * k2, h = big.Height * k2; g.DrawImage(big, ir.X + (sz - w) / 2f, ir.Y + (sz - h) / 2f, w, h); }
                else DrawFallbackIcon(g, one, ir);
                using (StringFormat sf = new StringFormat()) using (SolidBrush tb = new SolidBrush(CText)) using (SolidBrush db = new SolidBrush(CDim))
                {
                    sf.Alignment = StringAlignment.Center;
                    float ty = ir.Bottom + Ui.Pf(14);
                    g.DrawString(one.Name, _fb, tb, new RectangleF(pv.X + Ui.Pf(10), ty, pv.Width - Ui.Pf(20), Ui.Pf(40)), sf);
                    string info = one.Type + " \u00B7 " + Human(one.Size) + L.T("\nDiubah ") + one.Modified.ToString("d MMMM yyyy HH.mm", L.Culture);
                    g.DrawString(info, _fs, db, new RectangleF(pv.X + Ui.Pf(10), ty + Ui.Pf(42), pv.Width - Ui.Pf(20), Ui.Pf(40)), sf);
                }
            }
        }

        // Kolom induk menggulir otomatis agar folder yang sedang dibuka terlihat (kecuali digulir manual).
        private float ColScrollFor(string dir, List<FinderItem> items, string next, float h)
        {
            float v;
            if (_colScroll.TryGetValue(dir, out v)) return v;
            int idx = next == null ? -1 : items.FindIndex(delegate (FinderItem i) { return string.Equals(i.Path, next, StringComparison.OrdinalIgnoreCase); });
            float want = idx < 0 ? 0 : Math.Max(0, idx * RowH - h / 2f + RowH);
            return Math.Max(0, Math.Min(want, Math.Max(0, items.Count * RowH + Ui.P(12) - h)));
        }

        private void DrawFallbackIcon(Graphics g, FinderItem it, RectangleF r)
        {
            if (it.IsDir)
            {
                RectangleF f = new RectangleF(r.X + r.Width * 0.1f, r.Y + r.Height * 0.22f, r.Width * 0.8f, r.Height * 0.6f);
                using (GraphicsPath tab = Glass.Round(new RectangleF(f.X, f.Y - r.Height * 0.08f, f.Width * 0.4f, r.Height * 0.2f), Ui.Pf(3))) using (SolidBrush b = new SolidBrush(Color.FromArgb(80, 160, 245))) g.FillPath(b, tab);
                using (GraphicsPath fp = Glass.Round(f, Ui.Pf(5))) using (LinearGradientBrush lb = new LinearGradientBrush(f, Color.FromArgb(120, 190, 255), Color.FromArgb(60, 145, 240), 90f)) g.FillPath(lb, fp);
            }
            else
                using (GraphicsPath fp = Glass.Round(new RectangleF(r.X + r.Width * 0.2f, r.Y + r.Height * 0.1f, r.Width * 0.6f, r.Height * 0.8f), Ui.Pf(4))) using (SolidBrush b = new SolidBrush(Color.FromArgb(70, 255, 255, 255))) g.FillPath(b, fp);
        }

        private void DrawList(Graphics g, Rectangle c)
        {
            _heads.Clear();
            // kolom
            // Tanggal Dibuat punya kolom sendiri di jendela lebar; di jendela sempit ia menggantikan Tanggal Diubah saat dipakai mengurutkan
            bool wide = c.Width >= Ui.P(1000), byMade = !wide && _sortKey == "created";
            float ex = wide ? Ui.Pf(170) : 0, nameW = c.Width - Ui.Pf(420) - ex;
            string[] heads = { L.T("Nama"), byMade ? L.T("Tanggal Dibuat") : L.T("Tanggal Diubah"), L.T("Ukuran"), L.T("Jenis"), L.T("Tanggal Dibuat") };
            string[] keys = { "name", byMade ? "created" : "date", "size", "type", "created" };
            float[] xs = { c.Left + Ui.Pf(14), c.Left + nameW, c.Left + nameW + ex + Ui.Pf(170), c.Left + nameW + ex + Ui.Pf(270), c.Left + nameW + Ui.Pf(170) };
            float[] ws = { nameW - Ui.Pf(20), Ui.Pf(160), Ui.Pf(90), Ui.Pf(140), Ui.Pf(160) };
            for (int i = 0; i < _view.Count; i++)
            {
                RectangleF r = ItemRect(i);
                if (r.Bottom < ListTop || r.Top > c.Bottom) continue;
                FinderItem it = _view[i];
                bool sel = _sel.Contains(it.Path);
                if (sel) using (SolidBrush sb = new SolidBrush(CAccent)) g.FillRectangle(sb, r.X + Ui.Pf(6), r.Y + 1, r.Width - Ui.Pf(12), r.Height - 2);
                else if (i % 2 == 1) using (SolidBrush zb = new SolidBrush(Color.FromArgb(10, 255, 255, 255))) g.FillRectangle(zb, r.X + Ui.Pf(6), r.Y + 1, r.Width - Ui.Pf(12), r.Height - 2);
                if (!sel && i == _hoverIdx) using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(22 * _hoverA), 255, 255, 255))) g.FillRectangle(hb, r.X + Ui.Pf(6), r.Y + 1, r.Width - Ui.Pf(12), r.Height - 2);
                float ty = r.Y + (r.Height - _f.GetHeight(g)) / 2f;
                Bitmap t = Thumb(it);
                RectangleF ir = new RectangleF(xs[0], r.Y + (r.Height - Ui.Pf(20)) / 2f, Ui.Pf(20), Ui.Pf(20));
                if (t != null) DrawThumb(g, it, ThumbSize, t, ir.X + (ir.Width - t.Width) / 2f, ir.Y + (ir.Height - t.Height) / 2f); else DrawFallbackIcon(g, it, ir);
                using (SolidBrush tb = new SolidBrush(sel ? Color.White : CText)) using (SolidBrush db = new SolidBrush(sel ? Color.FromArgb(225, 235, 255) : CDim))
                {
                    if (_renamePath != it.Path)
                    {
                        string nm = Fit(g, it.Name, _f, ws[0] - Ui.Pf(30)), wh = WhereOf(it);
                        g.DrawString(nm, _f, tb, xs[0] + Ui.Pf(28), ty);
                        if (wh.Length > 0)   // hasil pencarian: tampilkan subfoldernya
                        {
                            float nw = g.MeasureString(nm, _f).Width + Ui.Pf(6), room = ws[0] - Ui.Pf(30) - nw;
                            if (room > Ui.Pf(50)) g.DrawString(Fit(g, wh, _fs, room), _fs, db, xs[0] + Ui.Pf(28) + nw, r.Y + (r.Height - _fs.GetHeight(g)) / 2f);
                        }
                    }
                    if (wide) g.DrawString(it.Created.ToString("d MMM yyyy HH.mm", L.Culture), _f, db, xs[4], ty);
                    g.DrawString((byMade ? it.Created : _sortKey == "date" ? it.Newest : it.Modified).ToString("d MMM yyyy HH.mm", L.Culture), _f, db, xs[1], ty);
                    g.DrawString(it.IsDir ? "--" : Human(it.Size), _f, db, xs[2], ty);
                    g.DrawString(Fit(g, it.Type, _f, ws[3]), _f, db, xs[3], ty);
                }
            }
            // kepala kolom (di atas baris yang tergulir)
            RectangleF hr = new RectangleF(c.Left, c.Top, c.Width, Ui.Pf(26));
            using (SolidBrush hb = new SolidBrush(CMain)) g.FillRectangle(hb, hr);
            using (Pen ln = new Pen(CLine)) g.DrawLine(ln, hr.Left, hr.Bottom - 1, hr.Right, hr.Bottom - 1);
            for (int k = 0; k < (wide ? 5 : 4); k++)
            {
                bool on = _sortKey == keys[k];
                using (SolidBrush b = new SolidBrush(on ? CText : CDim)) g.DrawString(heads[k] + (on ? (_sortDesc ? "  ▾" : "  ▴") : ""), on ? _fsb : _fs, b, xs[k], hr.Y + Ui.Pf(6));
                _heads[keys[k]] = new RectangleF(xs[k] - Ui.Pf(6), hr.Y, ws[k], hr.Height);
            }
        }

        private void DrawPathBar(Graphics g, int p, int W, int H)
        {
            _crumbs.Clear();
            Rectangle b = new Rectangle(p + SideW, H - p - BarH, W - 2 * p - SideW, BarH);
            using (SolidBrush bb = new SolidBrush(CTool)) g.FillRectangle(bb, b);
            using (Pen ln = new Pen(CLine)) g.DrawLine(ln, b.Left, b.Top, b.Right, b.Top);
            if (_path == null) return;
            List<string> parts = new List<string>();
            for (DirectoryInfo d = new DirectoryInfo(BarPath()); d != null; d = d.Parent) parts.Insert(0, d.FullName);
            // jalur panjang: buang bagian depan agar tidak menimpa status di kanan
            float need = 0; List<float> pw = new List<float>();
            foreach (string pt in parts) { float w1 = g.MeasureString(Title(pt), _fs).Width + Ui.Pf(16); pw.Add(w1); need += w1; }
            while (parts.Count > 1 && need > b.Width - Ui.Pf(250)) { need -= pw[0]; pw.RemoveAt(0); parts.RemoveAt(0); }
            float x = b.Left + Ui.Pf(12), ty = b.Top + (BarH - _fs.GetHeight(g)) / 2f;
            using (SolidBrush tb = new SolidBrush(CText)) using (SolidBrush db = new SolidBrush(CDim))
                for (int i = 0; i < parts.Count; i++)
                {
                    string nm = Title(parts[i]);
                    SizeF s = g.MeasureString(nm, _fs);
                    RectangleF r = new RectangleF(x - Ui.Pf(3), b.Top + Ui.Pf(3), s.Width + Ui.Pf(6), BarH - Ui.Pf(6));
                    if (_hoverTool == "crumb" + i) using (GraphicsPath gp = Glass.Round(r, Ui.Pf(4))) using (SolidBrush hb = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillPath(hb, gp);
                    g.DrawString(nm, _fs, i == parts.Count - 1 ? tb : db, x, ty);
                    _crumbs.Add(new KeyValuePair<string, RectangleF>(parts[i], r));
                    x += s.Width + Ui.Pf(4);
                    if (i < parts.Count - 1) { g.DrawString("›", _fs, db, x, ty); x += Ui.Pf(12); }
                }
            // status: jumlah item & ruang kosong
            string st = (_sel.Count > 0 ? _sel.Count + L.T(" dari ") : "") + _view.Count + L.T(" item");
            bool toast = _toast != null && (DateTime.Now - _toastAt).TotalMilliseconds < 1600;
            try { DriveInfo d = new DriveInfo(Path.GetPathRoot(_path)); if (d.IsReady) st += ", " + Human(d.AvailableFreeSpace) + L.T(" tersedia"); } catch { }
            if (_query.Length > 0 && _job != null) { if (Searching) st = L.T("Mencari…") + " " + _view.Count + L.T(" item"); else if (_job.Capped) st = _view.Count + "+" + L.T(" item"); }
            if (toast) st = _toast + " ✓";
            if (_busyMsg != null) st = _busyMsg;
            SizeF ss = g.MeasureString(st, _fs);
            using (SolidBrush db = new SolidBrush(toast ? Color.FromArgb(120, 220, 150) : CDim)) g.DrawString(st, _fs, db, b.Right - ss.Width - Ui.Pf(12), ty);
        }

        private static string Human(long b)
        {
            string[] u = { "byte", "KB", "MB", "GB", "TB" }; double v = b; int i = 0;
            while (v >= 1000 && i < u.Length - 1) { v /= 1000; i++; }
            return i == 0 ? b + L.T(" byte") : v.ToString(v >= 100 ? "0" : "0.#") + " " + u[i];
        }

        private static string Fit(Graphics g, string s, Font f, float w)
        {
            if (string.IsNullOrEmpty(s) || g.MeasureString(s, f).Width <= w) return s ?? "";
            while (s.Length > 1 && g.MeasureString(s + "…", f).Width > w) s = s.Substring(0, s.Length - 1);
            return s + "…";
        }

        // ---------- Quick Look ----------
        private static readonly string[] TextExt = { ".txt", ".md", ".log", ".json", ".xml", ".csv", ".ini", ".cs", ".js", ".ts", ".py", ".html", ".css", ".bat", ".ps1", ".yml", ".yaml", ".srt", ".c", ".cpp", ".h", ".java" };
        private static readonly string[] ImgExt = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".ico" };

        private void ToggleQuickLook()
        {
            if (_qlPath != null) { CloseQuickLook(); return; }
            FinderItem it = Primary(); if (it == null) return;
            _qlAt = DateTime.Now;
            OpenQuickLook(it);
        }

        private void OpenQuickLook(FinderItem it)
        {
            CloseQuickLook();
            if (_qlPath == null) _qlAt = DateTime.Now;
            _qlPath = it.Path; _qlReal = null;
            string ext = Path.GetExtension(it.Path).ToLowerInvariant();
            try
            {
                string real = it.Path;
                if (_arc != null && !it.IsDir) { List<string> rp = ArcReal(new List<string> { it.Path }); if (rp.Count > 0) real = rp[0]; }
                if (!it.IsDir) _qlReal = real;
                string arcText = null;
                if (_arc == null && !it.IsDir && ArchiveFs.IsArchive(real)) Work(L.T("Membuka arsip…"), delegate { arcText = ArchiveFs.Summary(real); }, false);
                if (arcText != null) _qlText = arcText;
                else if (!it.IsDir && Array.IndexOf(ImgExt, ext) >= 0 && it.Size < 80L * 1024 * 1024)
                    using (FileStream fs = new FileStream(real, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (Image src = Image.FromStream(fs)) _qlImg = new Bitmap(src);
                else if (!it.IsDir && Array.IndexOf(TextExt, ext) >= 0)
                {
                    using (StreamReader sr = new StreamReader(real, Encoding.UTF8, true))
                    { char[] buf = new char[12000]; int n = sr.Read(buf, 0, buf.Length); _qlText = new string(buf, 0, n); }
                }
                else if (!DocOn(real)) _qlImg = ShellImage.Get(real, Ui.P(256), 0);   // dokumen ditangani pratinjau; thumbnail-nya bisa membekukan jendela
            }
            catch { }
            Invalidate();
        }

        private RectangleF QlArea()
        {
            float W = ClientSize.Width, H = ClientSize.Height, pw = Math.Min(W - Ui.Pf(80), Ui.Pf(820)), ph = Math.Min(H - Ui.Pf(80), Ui.Pf(560));
            return new RectangleF((W - pw) / 2f + Ui.Pf(16), (H - ph) / 2f + Ui.Pf(42), pw - Ui.Pf(32), ph - Ui.Pf(80));
        }

        private void CloseQuickLook() { if (_qlPath == null) return; _qlPath = null; _qlReal = null; _qlText = null; if (_qlImg != null) { _qlImg.Dispose(); _qlImg = null; } Invalidate(); }

        private void DrawQuickLook(Graphics g, int W, int H)
        {
            float qt = QlT;
            using (SolidBrush dim = new SolidBrush(Color.FromArgb((int)(150 * qt), 0, 0, 0))) g.FillRectangle(dim, 0, 0, W, H);
            float pw = Math.Min(W - Ui.Pf(80), Ui.Pf(820)), ph = Math.Min(H - Ui.Pf(80), Ui.Pf(560));
            float sc = 0.92f + 0.08f * qt;
            g.TranslateTransform(W / 2f, H / 2f); g.ScaleTransform(sc, sc); g.TranslateTransform(-W / 2f, -H / 2f);
            RectangleF pr = new RectangleF((W - pw) / 2f, (H - ph) / 2f, pw, ph);
            using (GraphicsPath gp = Glass.Round(pr, Ui.Pf(14)))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(245, 40, 40, 46))) g.FillPath(b, gp);
                using (Pen pn = new Pen(CLine)) g.DrawPath(pn, gp);
            }
            FinderItem it = _items.Find(delegate (FinderItem i) { return i.Path == _qlPath; });
            string title = it != null ? it.Name : Path.GetFileName(_qlPath);
            using (SolidBrush tb = new SolidBrush(CText)) g.DrawString(Fit(g, title, _fb, pw - Ui.Pf(40)), _fb, tb, pr.X + Ui.Pf(18), pr.Y + Ui.Pf(12));
            RectangleF area = new RectangleF(pr.X + Ui.Pf(16), pr.Y + Ui.Pf(42), pw - Ui.Pf(32), ph - Ui.Pf(80));
            bool qlFailed = _qlReal != null && string.Equals(_qlReal, _docFail, StringComparison.OrdinalIgnoreCase);
            if (qlFailed && _docFailText != null) DrawDocText(g, area);
            else if (qlFailed && _qlImg == null && _qlText == null)
                using (SolidBrush mb = new SolidBrush(CDim)) using (StringFormat msf = new StringFormat()) { msf.Alignment = msf.LineAlignment = StringAlignment.Center; g.DrawString(L.T("Pratinjau tidak tersedia untuk berkas ini"), _f, mb, area, msf); }
            else if (_qlText != null)
                using (Font mono = new Font("Consolas", Ui.Pf(11), GraphicsUnit.Pixel)) using (SolidBrush tb = new SolidBrush(Color.FromArgb(220, 224, 236)))
                { Region old = g.Clip; g.SetClip(area); g.DrawString(_qlText, mono, tb, area); g.Clip = old; }
            else if (_qlImg != null)
            {
                float k = Math.Min(1f, Math.Min(area.Width / _qlImg.Width, area.Height / _qlImg.Height));
                if (_qlImg.Width < area.Width / 3 && it != null && !it.IsDir && Array.IndexOf(ImgExt, Path.GetExtension(it.Path).ToLowerInvariant()) < 0) k = Math.Min(area.Width, area.Height) * 0.5f / _qlImg.Width;
                float w = _qlImg.Width * k, h = _qlImg.Height * k;
                g.DrawImage(_qlImg, area.X + (area.Width - w) / 2f, area.Y + (area.Height - h) / 2f, w, h);
            }
            if (it != null)
            {
                string info = (it.IsDir ? "Folder" : it.Type + " · " + Human(it.Size)) + L.T(" · diubah ") + it.Modified.ToString("d MMM yyyy HH.mm", L.Culture);
                using (SolidBrush db = new SolidBrush(CDim)) using (StringFormat sf = new StringFormat()) { sf.Alignment = StringAlignment.Center; g.DrawString(info, _fs, db, new RectangleF(pr.X, pr.Bottom - Ui.Pf(30), pw, Ui.Pf(20)), sf); }
            }
        }

        // ---------- seleksi ----------
        private FinderItem Primary()
        {
            foreach (FinderItem it in _view) if (_sel.Contains(it.Path)) return it;
            return null;
        }
        private int IndexOfPath(string p) { for (int i = 0; i < _view.Count; i++) if (string.Equals(_view[i].Path, p, StringComparison.OrdinalIgnoreCase)) return i; return -1; }
        private void SelectOnly(int i) { _sel.Clear(); if (i >= 0 && i < _view.Count) { _sel.Add(_view[i].Path); _anchor = i; EnsureVisible(i); } Invalidate(); }
        private List<string> Selected() { List<string> r = new List<string>(); foreach (FinderItem it in _view) if (_sel.Contains(it.Path)) r.Add(it.Path); return r; }

        private void BeginBand(Point p, bool keep)
        {
            _band = true; _bandPt = p; _bandStart = new PointF(p.X, p.Y + _scroll);
            _bandBase = keep ? new HashSet<string>(_sel, StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _hoverIdx = -1; Capture = true;
        }

        private RectangleF BandRect()
        {
            float y0 = _bandStart.Y - _scroll, x0 = _bandStart.X;
            return RectangleF.FromLTRB(Math.Min(x0, _bandPt.X), Math.Min(y0, _bandPt.Y), Math.Max(x0, _bandPt.X), Math.Max(y0, _bandPt.Y));
        }

        private void UpdateBand()
        {
            RectangleF band = BandRect();
            _sel.Clear(); _sel.UnionWith(_bandBase); _anchor = -1;
            for (int i = 0; i < _view.Count; i++)
            {
                RectangleF r = ItemRect(i);
                if (_mode == "icon") r = new RectangleF(r.X + Ui.P(10), r.Y + Ui.P(2), r.Width - Ui.P(20), r.Height - Ui.P(6));
                if (!r.IntersectsWith(band)) continue;
                _sel.Add(_view[i].Path);
                if (_anchor < 0) _anchor = i;
            }
            Invalidate();
        }

        private void EndBand() { if (!_band) return; _band = false; _bandBase = null; Capture = false; Invalidate(); }

        protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (_band && !Capture) EndBand(); }

        private void EnsureVisible(int i)
        {
            Rectangle c = ContentRect;
            float top = _mode == "icon" ? Ui.P(10) + (i / Cols) * CellH : i * RowH, h = _mode == "icon" ? CellH : RowH;
            float viewH = _mode == "list" ? c.Height - Ui.P(26) : c.Height;
            if (top < _scrollT) _scrollT = top;
            else if (top + h > _scrollT + viewH) _scrollT = top + h - viewH;
            ClampScroll();
        }

        private void ClampScroll()
        {
            Rectangle c = ContentRect;
            float viewH = _mode == "list" ? c.Height - Ui.P(26) : c.Height;
            _scrollT = Math.Max(0, Math.Min(Math.Max(0, ContentHeight - viewH), _scrollT));
        }

        // ---------- membuka ----------
        private void OpenItem(FinderItem it)
        {
            if (it.IsDir) { Navigate(it.Path, true); return; }
            if (_arc != null)
            {
                List<string> rp = ArcReal(new List<string> { it.Path });
                if (rp.Count == 0) return;
                if (ArchiveFs.IsArchive(rp[0])) Navigate(rp[0], true); else Shell.Run(rp[0], null);
                return;
            }
            if (ArchiveFs.IsArchive(it.Path))
            {
                Navigate(it.Path, true);
                if (_arc == null || !string.Equals(_arc.File, it.Path, StringComparison.OrdinalIgnoreCase)) Shell.Run(it.Path, null);   // rusak / berkata sandi: serahkan ke aplikasi bawaan
                return;
            }
            // foto & video dibuka di aplikasi Foto LiquidMac (setting FinderPhotos)
            if (Settings.Get("FinderPhotos", true) && PhotosLauncher.IsMedia(it.Path)) { PhotosLauncher.Open(it.Path); return; }
            if (it.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string tgt = null;
                try { Type t = Type.GetTypeFromProgID("WScript.Shell"); object sh = Activator.CreateInstance(t); object sc = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { it.Path }); tgt = sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, sc, null) as string; } catch { }
                if (!string.IsNullOrEmpty(tgt) && Directory.Exists(tgt)) { Navigate(tgt, true); return; }
            }
            Shell.Run(it.Path, null);
        }

        // ---------- operasi berkas (SHFileOperation: ada progres & bisa di-undo) ----------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT { public IntPtr hwnd; public uint wFunc; public string pFrom; public string pTo; public ushort fFlags; public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string lpszProgressTitle; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);
        private const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3;

        private void FileOp(uint func, List<string> src, string dest)
        {
            if (src.Count == 0) return;
            if (_arc != null && func == FO_DELETE) return;   // isi arsip baca-saja
            CloseDoc(true);   // lepaskan berkas yang sedang dipratinjau
            SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
            op.hwnd = Handle; op.wFunc = func;
            op.pFrom = string.Join("\0", src.ToArray()) + "\0\0";
            op.pTo = dest == null ? null : dest + "\0\0";
            op.fFlags = (ushort)(func == FO_DELETE ? 0x0040 /* ALLOWUNDO */ : 0x0040 | 0x0008 /* RENAMEONCOLLISION */);
            SHFileOperation(ref op);
            PruneFound();
            _dirty = true;
        }

        private void CopySel(bool cut)
        {
            List<string> s = Selected(); if (s.Count == 0) return;
            if (_arc != null) { s = ArcReal(s); cut = false; if (s.Count == 0) return; }
            StringCollection sc = new StringCollection(); sc.AddRange(s.ToArray());
            DataObject d = new DataObject(); d.SetFileDropList(sc);
            d.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 5)));
            Clipboard.SetDataObject(d, true);
        }

        private void Paste()
        {
            if (_arc != null) return;
            try
            {
                if (!Clipboard.ContainsFileDropList()) return;
                List<string> files = new List<string>(); foreach (string f in Clipboard.GetFileDropList()) files.Add(f);
                bool cut = false;
                IDataObject d = Clipboard.GetDataObject();
                if (d != null && d.GetDataPresent("Preferred DropEffect")) { MemoryStream ms = d.GetData("Preferred DropEffect") as MemoryStream; if (ms != null) { byte[] b = new byte[4]; ms.Read(b, 0, 4); cut = (BitConverter.ToInt32(b, 0) & 2) != 0; } }
                FileOp(cut ? FO_MOVE : FO_COPY, files, _path);
                if (cut) Clipboard.Clear();
            }
            catch (Exception ex) { Log.Write("finder paste: " + ex.Message); }
        }

        private void NewFolder()
        {
            if (_arc != null) return;
            string baseName = L.T("Folder tanpa judul"), p = Path.Combine(_path, baseName); int n = 2;
            while (Directory.Exists(p) || File.Exists(p)) p = Path.Combine(_path, baseName + " " + n++);
            try { Directory.CreateDirectory(p); Load(); int i = IndexOfPath(p); SelectOnly(i); BeginRename(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Finder"); }
        }

        // Salin jalur lengkap berkas/folder terpilih (tanpa pilihan: folder yang sedang dibuka) sebagai teks.
        private DateTime _toastAt = DateTime.MinValue; private string _toast;
        private void CopyPath(List<string> paths)
        {
            if (paths == null || paths.Count == 0) { if (_path == null) return; paths = new List<string> { _path }; }
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, paths.ToArray()));
                _toast = paths.Count > 1 ? paths.Count + L.T(" jalur disalin") : L.T("Jalur disalin"); _toastAt = DateTime.Now; Invalidate();
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer(); t.Interval = 1700;
                t.Tick += delegate { t.Stop(); t.Dispose(); if (!IsDisposed) Invalidate(); };
                t.Start();
            }
            catch (Exception ex) { Log.Write("finder copy path: " + ex.Message); }
        }

        // Jendela "Lihat Info" ala macOS (maksimal 4 sekaligus)
        private void ShowInfo(List<string> paths)
        {
            if (_arc != null) return;
            if (paths == null || paths.Count == 0) { if (_path != null) FinderInfoForm.ShowFor(this, _path); return; }
            for (int i = 0; i < paths.Count && i < 4; i++) FinderInfoForm.ShowFor(this, paths[i]);
        }

        private void BeginRename()
        {
            if (_arc != null) return;
            FinderItem it = Primary(); if (it == null) return;
            int i = IndexOfPath(it.Path); EnsureVisible(i); _scroll = _scrollT;
            RectangleF r = ItemRect(i);
            if (_rename == null)
            {
                _rename = new TextBox(); _rename.BorderStyle = BorderStyle.FixedSingle; _rename.Font = _f; _rename.BackColor = Color.FromArgb(54, 54, 62); _rename.ForeColor = CText;
                _rename.KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { EndRename(true); e.Handled = e.SuppressKeyPress = true; } else if (e.KeyCode == Keys.Escape) { EndRename(false); e.Handled = e.SuppressKeyPress = true; } };
                _rename.LostFocus += delegate { EndRename(true); };
                Controls.Add(_rename);
            }
            _renamePath = it.Path;
            _rename.Text = Path.GetFileName(it.Path);
            if (_mode == "icon") _rename.Bounds = new Rectangle((int)(r.X + Ui.P(4)), (int)(r.Y + Ui.P(78)), (int)r.Width - Ui.P(8), _rename.PreferredHeight);
            else _rename.Bounds = new Rectangle((int)(r.X + Ui.P(40)), (int)(r.Y + 2), Math.Max(Ui.P(200), (int)(r.Width * 0.4f)), _rename.PreferredHeight);
            _rename.Visible = true; _rename.BringToFront(); _rename.Focus();
            string nm = _rename.Text; int dot = it.IsDir ? -1 : nm.LastIndexOf('.');
            _rename.Select(0, dot > 0 ? dot : nm.Length);
            Invalidate();
        }

        private void EndRename(bool commit)
        {
            if (_renamePath == null || _rename == null) return;
            string oldP = _renamePath; _renamePath = null;
            CloseDoc(true);
            string nn = _rename.Text.Trim(); _rename.Visible = false; Unfocus();
            if (commit && nn.Length > 0 && nn != Path.GetFileName(oldP))
            {
                try
                {
                    if (nn.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException(L.T("nama tidak boleh berisi ") + "\\ / : * ? \" < > |");   // termasuk garis miring, yang tadinya memindahkan berkas
                    string np = Path.Combine(Path.GetDirectoryName(oldP), nn);
                    if (!Directory.Exists(oldP)) File.Move(oldP, np);
                    else if (!string.Equals(oldP, np, StringComparison.OrdinalIgnoreCase)) Directory.Move(oldP, np);
                    else
                    {
                        // hanya beda huruf besar/kecil: Directory.Move menolaknya, jadi lewat nama sementara
                        string t = oldP + "." + Guid.NewGuid().ToString("N").Substring(0, 8);
                        Directory.Move(oldP, t);
                        try { Directory.Move(t, np); } catch { Directory.Move(t, oldP); throw; }
                    }
                    FoundRenamed(oldP, np); Load(); SelectOnly(IndexOfPath(np));
                }
                catch (Exception ex) { MessageBox.Show(this, L.T("Tidak bisa mengganti nama: ") + ex.Message, "Finder"); }
            }
            Invalidate();
        }

        // ---------- menu klik kanan ----------
        private void ShowMenu(Point at, bool onItem)
        {
            ContextMenuStrip m = Menus.Create();
            List<string> sel = Selected();
            if (_arc != null)
            {
                if (onItem && sel.Count > 0)
                {
                    FinderItem ai = Primary();
                    Menus.Add(m, L.T("Buka"), delegate { OpenItem(ai); });
                    Menus.Add(m, L.T("Lihat Sekilas (Spasi)"), delegate { OpenQuickLook(ai); });
                    Menus.Add(m, L.T("Salin"), delegate { CopySel(false); });
                    Menus.Add(m, L.T("Ekstrak ke…"), delegate { ExtractTo(sel); });
                    Menus.Sep(m);
                }
                string arcFile = _arc.File;
                Menus.Add(m, L.T("Ekstrak Semua"), delegate { ExtractHere(arcFile); });
                Menus.Add(m, L.T("Tutup Arsip"), delegate { Navigate(ArchiveFs.HomeDir(arcFile), true); });
                m.Show(this, at);
                return;
            }
            if (onItem && sel.Count > 0)
            {
                FinderItem it = Primary();
                Menus.Add(m, L.T("Buka"), delegate { foreach (FinderItem x in _view) if (_sel.Contains(x.Path)) { OpenItem(x); break; } });
                if (!it.IsDir && PhotosLauncher.IsMedia(it.Path)) Menus.Add(m, L.T("Buka dengan Foto"), delegate { PhotosLauncher.Open(it.Path); });
                if (!it.IsDir) Menus.Add(m, L.T("Buka Dengan…"), delegate { Shell.Run("rundll32.exe", "shell32.dll,OpenAs_RunDLL " + it.Path); });
                if (it.IsDir) { Menus.Add(m, L.T("Buka di Tab Baru"), delegate { AddTab(it.Path); }); Menus.Add(m, L.T("Buka di Jendela Baru"), delegate { OpenWindow(it.Path); }); }
                if (WhereOf(it).Length > 0) Menus.Add(m, L.T("Tampilkan di Foldernya"), delegate { RevealItem(it.Path); });
                if (!it.IsDir && ArchiveFs.IsArchive(it.Path)) Menus.Add(m, L.T("Ekstrak di Sini"), delegate { ExtractHere(it.Path); });
                Menus.Add(m, L.T("Lihat Sekilas (Spasi)"), delegate { OpenQuickLook(it); });
                Menus.Sep(m);
                Menus.Add(m, L.T("Salin"), delegate { CopySel(false); });
                Menus.Add(m, L.T("Potong"), delegate { CopySel(true); });
                Menus.Add(m, L.T("Ganti Nama"), delegate { BeginRename(); });
                Menus.Add(m, sel.Count > 1 ? L.T("Salin Jalur (") + sel.Count + L.T(" item)") : L.T("Salin Jalur"), delegate { CopyPath(sel); });
                Menus.Sep(m);
                Menus.Add(m, L.T("Pindahkan ke Tong Sampah"), delegate { FileOp(FO_DELETE, sel, null); });
                Menus.Sep(m);
                Menus.Add(m, L.T("Tampilkan di Explorer"), delegate { Shell.Run("explorer.exe", "/select,\"" + it.Path + "\""); });
                Menus.Add(m, L.T("Lihat Info"), delegate { ShowInfo(sel); });
                AddDocToggle(m);
            }
            else
            {
                Menus.Add(m, L.T("Folder Baru"), delegate { NewFolder(); });
                Menus.Add(m, L.T("Tab Baru"), delegate { AddTab(_path); });
                ToolStripMenuItem paste = Menus.Add(m, L.T("Tempel"), delegate { Paste(); });
                try { paste.Enabled = Clipboard.ContainsFileDropList(); } catch { }
                Menus.Sep(m);
                Menus.Add(m, L.T("Tampilan Ikon"), delegate { SetMode("icon"); });
                Menus.Add(m, L.T("Tampilan Daftar"), delegate { SetMode("list"); });
                Menus.Add(m, L.T("Tampilan Kolom"), delegate { SetMode("column"); });
                Menus.Sep(m);
                SortItems(m, "Urutkan: ");
                Menus.Sep(m);
                Menus.Add(m, L.T("Buka di Terminal"), delegate { try { ProcessStartInfo si = new ProcessStartInfo("wt.exe", "-d \"" + _path + "\""); si.UseShellExecute = true; Process.Start(si); } catch { Shell.Run("cmd.exe", "/k cd /d \"" + _path + "\""); } });
                Menus.Add(m, L.T("Buka di Explorer"), delegate { Shell.Run("explorer.exe", "\"" + _path + "\""); });
                Menus.Add(m, L.T("Salin Jalur Folder"), delegate { CopyPath(new List<string> { _path }); });
                Menus.Add(m, L.T("Lihat Info Folder"), delegate { FinderInfoForm.ShowFor(this, _path); });
                AddDocToggle(m);
            }
            m.Show(this, at);
        }

        private void AddDocToggle(ContextMenuStrip m)
        {
            bool on = DocPreviewHost.Enabled;
            Menus.Sep(m);
            Menus.Add(m, on ? L.T("Matikan Pratinjau Dokumen") : L.T("Nyalakan Pratinjau Dokumen"), delegate { Settings.Set("FinderDocPreview", !on); _docFail = null; Invalidate(); });
        }

        private void SetMode(string mode) { if (_mode == mode) return; _mode = mode; _scroll = _scrollT = 0; _navAt = DateTime.Now; _colRoot = _path; _colX = _colXT = 0; Settings.SetS("FinderView", mode); Invalidate(); }

        // ---------- mouse ----------
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_busy || _qlPath != null) return;
            if (_band) { _bandPt = e.Location; UpdateBand(); return; }
            if (_down && _downIdx >= 0 && (Math.Abs(e.X - _downPt.X) > 6 || Math.Abs(e.Y - _downPt.Y) > 6))
            {
                _down = false;
                // daftar/kolom: seret vertikal dari baris yang belum terpilih = blok; seret mendatar atau dari baris terpilih = pindahkan
                if (_mode != "icon" && !_downWasSel && (ModifierKeys & (Keys.Control | Keys.Shift)) == 0 && Math.Abs(e.Y - _downPt.Y) >= Math.Abs(e.X - _downPt.X))
                {
                    _sel.Clear(); BeginBand(_downPt, false); _bandPt = e.Location; UpdateBand();
                    return;
                }
                List<string> s = Selected();
                if (_arc != null) s = ArcReal(s);
                if (s.Count > 0) { StringCollection sc = new StringCollection(); sc.AddRange(s.ToArray()); DataObject d = new DataObject(); d.SetFileDropList(sc); _dragOwn = true; try { DoDragDrop(d, _arc != null ? DragDropEffects.Copy : DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link); } finally { _dragOwn = false; } _dirty = true; }
                return;
            }
            string side = null; foreach (KeyValuePair<string, RectangleF> kv in _sideHits) if (kv.Value.Contains(e.Location)) side = kv.Key;
            string tool = ToolHit(e.Location);
            if (tool == null) for (int i = 0; i < _crumbs.Count; i++) if (_crumbs[i].Value.Contains(e.Location)) tool = "crumb" + i;
            int li = -1; { RectangleF all = RectangleF.Union(LightRect(0), LightRect(2)); all.Inflate(Ui.Pf(6), Ui.Pf(6)); if (all.Contains(e.Location)) li = LightHit(e.Location) >= 0 ? LightHit(e.Location) : 9; }
            int hi = HitItem(e.Location);
            if (side != _hoverSide || tool != _hoverTool || li != _hoverLight || hi != _hoverIdx) { _hoverSide = side; _hoverTool = tool; _hoverLight = li; _hoverIdx = hi; Invalidate(); }
            Cursor = (side != null || tool != null || li >= 0) ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hoverSide = _hoverTool = null; _hoverLight = -1; _hoverIdx = -1; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_busy) return;
            _pressAt = DateTime.Now;
            if (_renamePath != null) EndRename(true);
            if (_qlPath != null) { CloseQuickLook(); return; }
            if (!_search.Bounds.Contains(e.Location) && _search.ContainsFocus) Unfocus();
            if (e.Button == MouseButtons.XButton1) { GoBack(); return; }
            if (e.Button == MouseButtons.XButton2) { GoFwd(); return; }
            if (e.Button == MouseButtons.Middle) { MiddleClick(e.Location); return; }
            int lh = LightHit(e.Location);
            if (lh >= 0 && e.Button == MouseButtons.Left)
            {
                if (lh == 0) Close();
                else if (lh == 1) WinAnim.Minimize(Handle);
                else WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                return;
            }
            string tool = ToolHit(e.Location);
            if (tool != null && e.Button == MouseButtons.Left)
            {
                if (tool == "back") GoBack(); else if (tool == "fwd") GoFwd();
                else if (tool == "extract") { if (_arc != null) ExtractHere(_arc.File); }
                else if (tool.StartsWith("mode_")) SetMode(tool.Substring(5));
                else if (tool == "newtab") AddTab(_path);
                else if (tool == "sort") { RectangleF sb = _tools["sort"]; ShowSortMenu(new Point((int)sb.Left, (int)sb.Bottom + Ui.P(4))); }
                else if (tool.StartsWith("tabx")) CloseTab(TabAt(e.Location));
                else if (tool.StartsWith("tab")) SwitchTab(TabAt(e.Location));
                return;
            }
            foreach (KeyValuePair<string, RectangleF> kv in _crumbs) if (kv.Value.Contains(e.Location)) { Navigate(kv.Key, true); return; }
            foreach (KeyValuePair<string, RectangleF> kv in _heads) if (kv.Value.Contains(e.Location) && _mode == "list") { SetSort(kv.Key); return; }
            foreach (KeyValuePair<string, RectangleF> kv in _sideHits)
                if (kv.Value.Contains(e.Location))
                {
                    if (kv.Key.StartsWith("shell:")) Shell.Run("explorer.exe", kv.Key);
                    else if (e.Button == MouseButtons.Right) { ContextMenuStrip m = Menus.Create(); string t = kv.Key; Menus.Add(m, L.T("Buka di Tab Baru"), delegate { AddTab(t); }); Menus.Add(m, L.T("Buka di Jendela Baru"), delegate { OpenWindow(t); }); Menus.Add(m, L.T("Buka di Explorer"), delegate { Shell.Run("explorer.exe", "\"" + t + "\""); }); m.Show(this, e.Location); }
                    else { _colRoot = kv.Key; Navigate(kv.Key, true); }
                    return;
                }
            if (_mode == "column" && e.Button == MouseButtons.Left)
                foreach (KeyValuePair<string, RectangleF> kv in _colHits)
                    if (kv.Value.Contains(e.Location))
                    {
                        string caf, cin; ArcListing cal = _arc;
                        if (Directory.Exists(kv.Key) || (cal != null && ArchiveFs.Locate(kv.Key, out caf, out cin) && cal.HasDir(cin))) Navigate(kv.Key, true);
                        else { string sel = kv.Key; Navigate(Path.GetDirectoryName(sel), true); SelectOnly(IndexOfPath(sel)); }
                        return;
                    }
            int i = HitItem(e.Location);
            if (!ContentRect.Contains(e.Location)) return;
            Unfocus();
            if (i >= 0)
            {
                string p = _view[i].Path;
                _downWasSel = _sel.Contains(p);
                if ((ModifierKeys & Keys.Control) != 0) { if (!_sel.Remove(p)) _sel.Add(p); _anchor = i; }
                else if ((ModifierKeys & Keys.Shift) != 0 && _anchor >= 0) { _sel.Clear(); for (int k = Math.Min(_anchor, i); k <= Math.Max(_anchor, i); k++) _sel.Add(_view[k].Path); }
                else if (!_sel.Contains(p) || e.Button == MouseButtons.Left && e.Clicks == 1 && _sel.Count == 1) { _sel.Clear(); _sel.Add(p); _anchor = i; }
                if (e.Button == MouseButtons.Left && e.Clicks >= 2) { OpenItem(_view[i]); return; }
                if (e.Button == MouseButtons.Left) { _down = true; _downPt = e.Location; _downIdx = i; }
                if (e.Button == MouseButtons.Right) { Invalidate(); ShowMenu(e.Location, true); return; }
            }
            else
            {
                bool ctrlHeld = (ModifierKeys & Keys.Control) != 0;
                if (!(e.Button == MouseButtons.Left && ctrlHeld)) _sel.Clear();
                if (e.Button == MouseButtons.Right) { Invalidate(); ShowMenu(e.Location, false); return; }
                bool inCol = _mode != "column" || (e.X >= LastColX && e.X <= LastColX + ColW), inRows = _mode != "list" || e.Y >= ListTop;
                if (e.Button == MouseButtons.Left && e.Clicks == 1 && inCol && inRows) BeginBand(e.Location, ctrlHeld);
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_band) { EndBand(); _down = false; _downIdx = -1; return; }
            int i = _downIdx; bool pressed = _down;
            _down = false; _downIdx = -1;
            if (!pressed || i < 0 || i >= _view.Count || e.Button != MouseButtons.Left || (ModifierKeys & (Keys.Control | Keys.Shift)) != 0) return;
            if (_mode == "column" && _view[i].IsDir) { Navigate(_view[i].Path, true); return; }
            if (_sel.Count > 1) { _sel.Clear(); _sel.Add(_view[i].Path); _anchor = i; Invalidate(); }   // klik tanpa seret pada blok: pilih satu ini saja
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_qlPath != null) return;
            if (_mode == "column")
            {
                foreach (KeyValuePair<string, RectangleF> kv in _colAreas)
                    if (kv.Value.Contains(e.Location) && !string.Equals(kv.Key, _path, StringComparison.OrdinalIgnoreCase))
                    {
                        List<FinderItem> items = ColList(kv.Key);
                        List<string> ch = Chain(); int k = ch.IndexOf(kv.Key);
                        float cur = ColScrollFor(kv.Key, items, k >= 0 && k + 1 < ch.Count ? ch[k + 1] : null, ContentRect.Height);
                        _colScroll[kv.Key] = Math.Max(0, Math.Min(Math.Max(0, items.Count * RowH + Ui.P(12) - ContentRect.Height), cur - e.Delta * Ui.Pf(0.9)));
                        Invalidate(); return;
                    }
            }
            _scrollT -= e.Delta * Ui.Pf(0.9);
            ClampScroll();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); ClampScroll(); Invalidate(); }

        // ---------- seret & lepas masuk ----------
        protected override void OnDragEnter(DragEventArgs e) { base.OnDragEnter(e); e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; }
        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.None; return; }
            string[] f = (string[])e.Data.GetData(DataFormats.FileDrop);
            string dest = DropTarget(PointToClient(new Point(e.X, e.Y)));
            if (!Directory.Exists(dest)) { e.Effect = DragDropEffects.None; return; }   // isi arsip baca-saja
            bool same = f.Length > 0 && string.Equals(Path.GetPathRoot(f[0]), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase);
            e.Effect = (e.KeyState & 8) != 0 ? DragDropEffects.Copy : (e.KeyState & 4) != 0 ? DragDropEffects.Move : same ? DragDropEffects.Move : DragDropEffects.Copy;
            if ((e.AllowedEffect & e.Effect) == 0 && (e.AllowedEffect & DragDropEffects.Copy) != 0) e.Effect = DragDropEffects.Copy;   // sumber hanya mengizinkan salin (mis. isi arsip)
        }
        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] f = (string[])e.Data.GetData(DataFormats.FileDrop);
            string dest = DropTarget(PointToClient(new Point(e.X, e.Y)));
            if (!Directory.Exists(dest)) return;
            List<string> src = new List<string>();
            foreach (string s in f) if (!string.Equals(Path.GetDirectoryName(s), dest, StringComparison.OrdinalIgnoreCase) && !string.Equals(s, dest, StringComparison.OrdinalIgnoreCase)) src.Add(s);
            if (src.Count > 0) FileOp(e.Effect == DragDropEffects.Move ? FO_MOVE : FO_COPY, src, dest);
        }
        private bool _dragOwn;   // sedang menyeret berkas dari jendela ini
        // Folder tujuan di bawah kursor; null = tidak bisa dijatuhkan di sini.
        private string DropTarget(Point p)
        {
            int i = HitItem(p);
            if (i >= 0 && _view[i].IsDir) return _view[i].Path;
            int tb = TabAt(p); if (tb >= 0 && tb != _tab) return _tabs[tb].Path;   // jatuhkan di tab lain = pindah ke folder tab itu
            foreach (KeyValuePair<string, RectangleF> kv in _sideHits) if (kv.Value.Contains(p)) return Directory.Exists(kv.Key) ? kv.Key : null;   // baris yang bukan folder (Tong Sampah) bukan tujuan
            if (_mode == "column")   // kolom induk: folder di bawah kursor, atau folder kolom itu sendiri
            {
                foreach (KeyValuePair<string, RectangleF> kv in _colHits) if (kv.Value.Contains(p) && Directory.Exists(kv.Key)) return kv.Key;
                foreach (KeyValuePair<string, RectangleF> kv in _colAreas) if (kv.Value.Contains(p) && !string.Equals(kv.Key.TrimEnd('\\'), _path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return kv.Key;
            }
            if (_dragOwn && _query.Length > 0) return null;   // hasil pencarian berasal dari macam-macam subfolder: dilepas di tempat kosong tidak boleh memindahkannya
            return _path;
        }

        // ---------- keyboard ----------
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (_busy) return true;
            if ((_rename == null || !_rename.ContainsFocus) && (keyData & Keys.Control) != 0 && (keyData & Keys.Alt) == 0)
            {
                Keys tk = keyData & Keys.KeyCode;
                if (tk == Keys.T && (keyData & Keys.Shift) == 0) { Unfocus(); AddTab(_path); return true; }
                if (tk == Keys.Tab && _tabs.Count > 1) { Unfocus(); SwitchTab((_tab + ((keyData & Keys.Shift) != 0 ? _tabs.Count - 1 : 1)) % _tabs.Count); return true; }
            }
            if (_search.ContainsFocus || (_rename != null && _rename.ContainsFocus)) return base.ProcessCmdKey(ref msg, keyData);
            Keys k = keyData & Keys.KeyCode; bool ctrl = (keyData & Keys.Control) != 0, shift = (keyData & Keys.Shift) != 0, alt = (keyData & Keys.Alt) != 0;
            if (_qlPath != null && (k == Keys.Space || k == Keys.Escape)) { CloseQuickLook(); return true; }
            if (k == Keys.Escape && _query.Length > 0) { _search.Text = ""; return true; }   // Esc di daftar: hapus pencarian
            if (alt && k == Keys.Left) { GoBack(); return true; }
            if (alt && k == Keys.Right) { GoFwd(); return true; }
            if (alt && k == Keys.Up || k == Keys.Back) { GoUp(); return true; }
            if (ctrl && k == Keys.F) { _search.Focus(); _search.SelectAll(); return true; }
            if (ctrl && k == Keys.A) { _sel.Clear(); foreach (FinderItem it in _view) _sel.Add(it.Path); Invalidate(); return true; }
            if (ctrl && shift && k == Keys.C) { CopyPath(Selected()); return true; }   // salin jalur
            if (ctrl && k == Keys.I || alt && k == Keys.Enter) { ShowInfo(Selected()); return true; }   // Lihat Info
            if (ctrl && k == Keys.C) { CopySel(false); return true; }
            if (ctrl && k == Keys.X) { CopySel(true); return true; }
            if (ctrl && k == Keys.V) { Paste(); return true; }
            if (ctrl && shift && k == Keys.N) { NewFolder(); return true; }
            if (ctrl && k == Keys.N) { OpenWindow(_path); return true; }
            if (ctrl && k == Keys.W) { CloseTab(_tab); return true; }
            if (ctrl && k == Keys.D1) { SetMode("icon"); return true; }
            if (ctrl && k == Keys.D2) { SetMode("list"); return true; }
            if (ctrl && k == Keys.D3) { SetMode("column"); return true; }
            if (k == Keys.F5) { Load(); Invalidate(); return true; }
            if (k == Keys.F2) { BeginRename(); return true; }
            if (k == Keys.Delete)
            {
                List<string> del = Selected();
                // Tampilan Kolom: klik folder langsung membukanya, jadi yang "terpilih" adalah folder yang sedang dibuka itu sendiri.
                // Naik ke induknya dulu (pemantau folder dilepas), pilih folder itu, lalu hapus.
                // _sel masih berisi berkas yang baru saja dihapus: Delete kedua tidak boleh ikut membuang folder yang sedang dibuka.
                if (del.Count == 0 && _sel.Count == 0 && _mode == "column" && _arc == null && _path != null && !string.Equals(_path.TrimEnd('\\'), (_colRoot ?? _path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    string cur = _path.TrimEnd('\\'); string up = Path.GetDirectoryName(cur);
                    if (!string.IsNullOrEmpty(up)) { Navigate(up, true); SelectOnly(IndexOfPath(cur)); del = Selected(); }
                }
                FileOp(FO_DELETE, del, null); return true;
            }
            if (k == Keys.Space) { ToggleQuickLook(); return true; }
            if (k == Keys.Enter) { FinderItem it = Primary(); if (it != null) OpenItem(it); return true; }
            if (_mode == "column" && (k == Keys.Left || k == Keys.Right))
            {
                if (k == Keys.Left)
                {
                    if (!string.Equals(_path.TrimEnd('\\'), (_colRoot ?? _path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    { string cur = _path; Navigate(Path.GetDirectoryName(cur.TrimEnd('\\')), true); SelectOnly(IndexOfPath(cur)); }
                }
                else { FinderItem it = Primary(); if (it != null && it.IsDir) { Navigate(it.Path, true); if (_view.Count > 0) SelectOnly(0); } }
                return true;
            }
            if (k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || k == Keys.Home || k == Keys.End)
            {
                if (_view.Count == 0) return true;
                FinderItem cur = Primary(); int i = cur == null ? -1 : IndexOfPath(cur.Path);
                int step = _mode == "icon" ? Cols : 1;
                int n = i < 0 ? 0 : k == Keys.Left ? i - (_mode == "icon" ? 1 : 0) : k == Keys.Right ? i + (_mode == "icon" ? 1 : 0) : k == Keys.Up ? i - step : k == Keys.Down ? i + step : k == Keys.Home ? 0 : _view.Count - 1;
                n = Math.Max(0, Math.Min(_view.Count - 1, n));
                SelectOnly(n);
                if (_qlPath != null) OpenQuickLook(_view[n]);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ketik nama untuk melompat ke item
        private string _typed = ""; private DateTime _typedAt;
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (_search.Focused || char.IsControl(e.KeyChar) || e.KeyChar == ' ') return;
            if ((DateTime.Now - _typedAt).TotalMilliseconds > 900) _typed = "";
            _typed += e.KeyChar; _typedAt = DateTime.Now;
            int i = _view.FindIndex(delegate (FinderItem it) { return it.Name.StartsWith(_typed, StringComparison.CurrentCultureIgnoreCase); });
            if (i >= 0) SelectOnly(i);
        }

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
        public static void Snapshot(string dir)
        {
            string demo = Environment.GetEnvironmentVariable("LM_FINDERDIR");
            string home = !string.IsNullOrEmpty(demo) && Directory.Exists(demo) ? demo : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            FinderForm f = new FinderForm(home);
            f.Size = new Size(Ui.P(1040), Ui.P(640));
            f.ShowInTaskbar = false; f.Location = new Point(-5000, 100); f.Show();
            Action<string> shot = delegate (string n)
            {
                for (int i = 0; i < 160; i++) { Application.DoEvents(); Thread.Sleep(30); f.Step(); if (i % 20 == 0) f.Refresh(); }
                f.Refresh();
                Native.RECT wr; Native.GetWindowRect(f.Handle, out wr);
                using (Bitmap b = new Bitmap(wr.Right - wr.Left, wr.Bottom - wr.Top))
                {
                    using (Graphics g = Graphics.FromImage(b)) { IntPtr dc = g.GetHdc(); PrintWindow(f.Handle, dc, 2); g.ReleaseHdc(dc); }
                    b.Save(Path.Combine(dir, n));
                }
            };
            string plus = Environment.GetEnvironmentVariable("LM_FINDERPLUS");
            string st = Environment.GetEnvironmentVariable("LM_FINDERSORT");
            if (st != null) f.TestSort(st, dir);
            if (st != null && plus == null) { f.Close(); return; }
            if (plus != null) { f.TestPlus(plus, dir, shot); f.Close(); return; }
            string foto = Path.Combine(home, "Foto"), dok = Path.Combine(home, "Dokumen");
            if (!Directory.Exists(foto)) foto = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            f.SetMode("icon"); f.Navigate(foto, true); f.SelectOnly(1); shot("finder-icon.png");
            f.SetMode("column"); f._colRoot = home; f.Navigate(foto, true); f.SelectOnly(2); shot("finder-col.png");
            if (Directory.Exists(dok)) { f.SetMode("list"); f.Navigate(dok, true); f.SelectOnly(0); shot("finder-list.png"); }
            f.SetMode("icon"); f.Navigate(foto, true); f.SelectOnly(3); f.OpenQuickLook(f._view[3]); f._qlAt = DateTime.Now.AddSeconds(-1); shot("finder-ql.png");
            f.CloseQuickLook();
            if (Environment.GetEnvironmentVariable("LM_FINDERMIN") != null) f.TestMinimize(dir);
            string docTest = Environment.GetEnvironmentVariable("LM_DOC");
            if (docTest != null) f.TestDocs(docTest, dir, shot);
            string arcTest = Environment.GetEnvironmentVariable("LM_ARC");
            if (arcTest != null) f.TestArchives(arcTest, dir, shot);
            f.Close();
        }

        // uji: LM_FINDERMIN=1, ukuran jendela setelah minimize dan pulih berulang (finder-min.txt)
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
        private void TestMinimize(string dir)
        {
            StringBuilder log = new StringBuilder();
            Action pump = delegate { for (int i = 0; i < 25; i++) { Application.DoEvents(); Thread.Sleep(20); } };
            Native.RECT r; Native.GetWindowRect(Handle, out r);
            log.AppendLine("awal bounds=" + Bounds + " client=" + ClientSize + " rect=" + (r.Right - r.Left) + "x" + (r.Bottom - r.Top));
            for (int c = 1; c <= 4; c++)
            {
                ShowWindow(Handle, 7 /* SW_SHOWMINNOACTIVE */); pump();
                ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */); pump();
                Native.GetWindowRect(Handle, out r);
                log.AppendLine("siklus " + c + " state=" + WindowState + " bounds=" + Bounds + " client=" + ClientSize + " rect=" + (r.Right - r.Left) + "x" + (r.Bottom - r.Top));
            }
            File.WriteAllText(Path.Combine(dir, "finder-min.txt"), log.ToString(), Encoding.UTF8);
        }

        // uji: LM_DOC=<dokumen|dokumen|...>; hasilnya di doc-test.txt dalam folder snapshot
        private void TestDocs(string list, string dir, Action<string> shot)
        {
            StringBuilder log = new StringBuilder();
            string[] watch = { "WINWORD", "EXCEL", "POWERPNT", "FoxitPreviewhost", "prevhost" };
            Func<string> mem = delegate
            {
                StringBuilder b = new StringBuilder();
                foreach (string n in watch) foreach (Process p in Process.GetProcessesByName(n)) { b.Append(n + "=" + p.WorkingSet64 / 1048576 + "MB "); p.Dispose(); }
                using (Process me = Process.GetCurrentProcess()) b.Append("self=" + me.WorkingSet64 / 1048576 + "MB");
                return b.ToString();
            };
            log.AppendLine("before: " + mem());
            string textOnly = Environment.GetEnvironmentVariable("LM_DOCTEXT");
            if (textOnly != null)
                foreach (string t in textOnly.Split('|'))
                {
                    string x = DocText.Extract(t);
                    log.AppendLine("text " + Path.GetFileName(t) + ": " + (x == null ? "null" : x.Replace("\r\n", " / ").Replace("\t", " | ")));
                }
            Settings.SetTemp("FinderDocPreview", "1");
            int n2 = 0;
            foreach (string doc in list.Split('|'))
            {
                n2++;
                _mode = "column"; _colRoot = Path.GetDirectoryName(doc); Navigate(_colRoot, true); SelectOnly(IndexOfPath(doc)); Refresh();
                DateTime t0 = DateTime.Now; string state = "timeout";
                while ((DateTime.Now - t0).TotalSeconds < 40)
                {
                    Application.DoEvents(); Thread.Sleep(30); using (Bitmap pb = new Bitmap(ClientSize.Width, ClientSize.Height)) using (Graphics pg = Graphics.FromImage(pb)) OnPaint(new PaintEventArgs(pg, ClientRectangle)); Step();
                    if (_docReady) { state = "ready"; break; }
                    if (string.Equals(_docFail, doc, StringComparison.OrdinalIgnoreCase)) { state = "failed"; break; }
                }
                if (state == "failed")
                {
                    for (int i = 0; i < 100 && _docFailText == null; i++) { Application.DoEvents(); Thread.Sleep(30); }
                    log.AppendLine("  fallback text=" + (_docFailText != null ? _docFailText.Length + " chars" : "none"));
                    if (_docFailText != null) shot("doc-" + n2 + "-text.png");
                }
                log.AppendLine(Path.GetFileName(doc) + " isDoc=" + DocPreviewHost.IsDoc(doc) + " " + state + " in " + (int)(DateTime.Now - t0).TotalMilliseconds + "ms panel=" + (_docPanel != null ? _docPanel.Bounds.ToString() : "-"));
                if (state == "ready") { shot("doc-" + n2 + "-col.png"); log.AppendLine("  during: " + mem()); ToggleQuickLook(); shot("doc-" + n2 + "-ql.png"); log.AppendLine("  ql bounds=" + (_docPanel != null ? _docPanel.Bounds.ToString() : "-")); CloseQuickLook(); }
                _sel.Clear(); for (int i = 0; i < 40; i++) { Application.DoEvents(); Thread.Sleep(30); Step(); }
                log.AppendLine("  closed doc=" + (_doc == null));
            }
            for (int i = 0; i < 1200; i++) { Application.DoEvents(); Thread.Sleep(30); Step(); }
            log.AppendLine("36s after close: " + mem());
            File.WriteAllText(Path.Combine(dir, "doc-test.txt"), log.ToString(), Encoding.UTF8);
            Settings.SetTemp("FinderDocPreview", "0");
        }

        // uji: LM_ARC=<arsip|arsip|...>; hasilnya di arc-test.txt dalam folder snapshot
        private void TestArchives(string list, string dir, Action<string> shot)
        {
            StringBuilder log = new StringBuilder();
            int n = 0;
            foreach (string a in list.Split('|'))
            {
                n++;
                Navigate(a, true);
                log.AppendLine("== " + a + " arc=" + (_arc != null) + " engine=" + (_arc != null ? _arc.Engine : "-") + " items=" + _view.Count);
                if (_arc == null) continue;
                foreach (ArcEntry e in new List<ArcEntry>(_arc.All.Values)) log.AppendLine((e.IsDir ? "D " : "F ") + e.Inner + " " + e.Size + " " + e.Modified.ToString("yyyy-MM-dd"));
                List<ArcEntry> files = new List<ArcEntry>(_arc.All.Values).FindAll(delegate (ArcEntry e) { return !e.IsDir; });
                List<string> inners = new List<string>(); foreach (ArcEntry e in files) inners.Add(e.Inner);
                List<string> real = ArchiveFs.ExtractToTemp(_arc, inners);
                log.AppendLine("extracted " + real.Count + "/" + files.Count);
                foreach (string r in real) log.AppendLine("  " + new FileInfo(r).Length + " " + r.Substring(_arc.Temp.Length));
                string dest = Path.Combine(dir, "arc-out-" + n);
                ArchiveFs.Extract(_arc, null, dest);
                log.AppendLine("all files on disk: " + Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Length);
                if (n == 1) { _mode = "icon"; _scroll = _scrollT = 0; shot("finder-arc-icon.png"); _mode = "column"; _colRoot = Path.GetDirectoryName(a); shot("finder-arc-col.png"); }
            }
            // seleksi blok, tanpa kursor sungguhan
            _mode = "icon"; string home = Environment.GetEnvironmentVariable("LM_FINDERDIR"); Navigate(home, true); Refresh();
            Rectangle c = ContentRect;
            Point p0 = new Point(c.Right - Ui.P(4), c.Top + Ui.P(6));
            OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, p0.X, p0.Y, 0));
            log.AppendLine("band begins on empty=" + _band);
            Point p1 = new Point(c.Left + Ui.P(12), c.Top + Ui.P(100));
            OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, p1.X, p1.Y, 0));
            log.AppendLine("icon band selected=" + _sel.Count + " of " + _view.Count);
            shot("finder-band.png");
            OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, p1.X, p1.Y, 0));
            log.AppendLine("band ended=" + !_band + " kept=" + _sel.Count);
            _sel.Clear();
            _mode = "list"; _scroll = _scrollT = 0; Refresh();
            Point q0 = new Point(c.Left + Ui.P(200), ListTop + RowH / 2), q1 = new Point(q0.X + Ui.P(4), ListTop + RowH * 3 + RowH / 2);
            OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, q0.X, q0.Y, 0));
            OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, q1.X, q1.Y, 0));
            log.AppendLine("list row band=" + _band + " selected=" + _sel.Count);
            OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, q1.X, q1.Y, 0));
            // urutan kolom induk mengikuti pilihan
            _mode = "column"; _sortKey = "date"; _sortDesc = true; Settings.SetTemp("FinderSort", "date"); Settings.SetTemp("FinderSortDesc", "1"); _colCache.Clear(); _colRoot = home;
            string sub = null; foreach (string d in Directory.GetDirectories(home)) { sub = d; break; }
            if (sub != null)
            {
                List<FinderItem> col = ColList(home); List<FinderItem> sorted = new List<FinderItem>(col); sorted.Sort(SortCmpFor(home));
                bool same = true; for (int i = 0; i < col.Count; i++) if (col[i].Path != sorted[i].Path) same = false;
                bool byDate = true; for (int i = 1; i < col.Count; i++) if (col[i - 1].Newest < col[i].Newest) byDate = false;
                log.AppendLine("parent column sorted by date=" + (same && byDate));
            }
            File.WriteAllText(Path.Combine(dir, "arc-test.txt"), log.ToString(), Encoding.UTF8);
        }

        [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr h);

        // Lepas fokus dari kolom cari / ganti nama: keyboard kembali ke daftar berkas (panah, Enter, Spasi).
        private void Unfocus()
        {
            ActiveControl = null;
            if (IsHandleCreated) SetFocus(Handle);
            Invalidate();
        }

        protected override void OnActivated(EventArgs e) { base.OnActivated(e); _lastActive = this; NeedAges(_items, _sortKey); Invalidate(); }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); _deactAt = DateTime.Now; Invalidate(); }
    }
}
