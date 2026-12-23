using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LiquidMac
{
    // ============================================================
    //  FINDER: pencarian sampai ke subfolder, menu urutan, dan tab
    // ============================================================
    internal sealed partial class FinderForm
    {
        // ---------- pencocokan nama ----------
        // Tiap kata harus ada di nama berkas (urutan bebas); huruf besar/kecil, aksen, dan pemisah (_ - . spasi) diabaikan.
        private static string Fold(string s)
        {
            bool ascii = true;
            for (int i = 0; i < s.Length; i++) if (s[i] > 127) { ascii = false; break; }
            if (ascii) return s.ToLowerInvariant();
            try
            {
                string d = s.Normalize(NormalizationForm.FormD); StringBuilder sb = new StringBuilder(d.Length);
                foreach (char c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
                return sb.ToString().ToLowerInvariant();
            }
            catch { return s.ToLowerInvariant(); }
        }

        private static string Squeeze(string s)
        {
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(c);
            return sb.ToString();
        }

        private static string[] Words(string q) { return Fold(q).Split(new char[] { ' ', '*', '\t', '"' }, StringSplitOptions.RemoveEmptyEntries); }

        private static bool NameMatch(string name, string[] words)
        {
            string f = Fold(name), sq = null;
            foreach (string w in words)
            {
                if (f.IndexOf(w, StringComparison.Ordinal) >= 0) continue;
                if (w[0] == '.') return false;   // ".pdf" = ekstensi, harus persis
                string ws = Squeeze(w);
                if (ws.Length < 4) return false;
                if (sq == null) sq = Squeeze(f);
                if (sq.IndexOf(ws, StringComparison.Ordinal) < 0) return false;
            }
            return true;
        }

        private static string LeafOf(string p) { return p.Substring(p.LastIndexOf('\\') + 1); }
        private static string ParentOf(string p) { int i = p.TrimEnd('\\').LastIndexOf('\\'); return i < 0 ? p : i == 2 ? p.Substring(0, 3) : p.Substring(0, i); }
        private static bool SamePath(string a, string b) { return a != null && b != null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }

        // ---------- pencarian di latar ----------
        private const int FindMax = 5000;
        private sealed class FindJob
        {
            public string Root; public string[] Words;
            public volatile bool Stop, Done, Capped;
            public List<FinderItem> Batch = new List<FinderItem>();
        }
        private FindJob _job; private bool _jobEnded = true; private DateTime _jobAt, _pressAt = DateTime.MinValue;
        private readonly List<FinderItem> _found = new List<FinderItem>();
        private readonly HashSet<string> _foundSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool Searching { get { return _job != null && !_jobEnded; } }

        private void StopSearch() { if (_job != null) _job.Stop = true; _job = null; _jobEnded = true; }

        private void StartSearch()
        {
            StopSearch();
            string[] w = Words(_query);
            if (w.Length == 0 || _arc != null || _path == null) { _found.Clear(); _foundSet.Clear(); return; }
            // hasil lama yang masih cocok tetap tampil supaya daftar tidak berkedip selagi mengetik
            _found.RemoveAll(delegate (FinderItem i) { return !NameMatch(LeafOf(i.Path), w); });
            _foundSet.Clear(); foreach (FinderItem i in _found) _foundSet.Add(i.Path);
            FindJob j = new FindJob(); j.Root = _path; j.Words = w;
            _job = j; _jobEnded = false; _jobAt = DateTime.Now;
            Thread t = new Thread(delegate () { try { RunFind(j); } catch (Exception ex) { Log.Write("finder cari: " + ex.Message); } j.Done = true; });
            t.IsBackground = true; t.Priority = ThreadPriority.BelowNormal; t.Start();
        }

        private static void RunFind(FindJob j)
        {
            Thread.Sleep(160);   // tunggu ketikan berhenti
            Queue<string> q = new Queue<string>(); q.Enqueue(j.Root);
            int n = 0; bool first = true;
            while (q.Count > 0 && !j.Stop)
            {
                string dir = q.Dequeue(); bool top = first; first = false;
                string b = dir.EndsWith("\\") ? dir : dir + "\\";
                WIN32_FIND_DATA d;
                IntPtr h = FindFirstFileEx((b.StartsWith("\\\\") ? "" : "\\\\?\\") + b + "*", 1, out d, 0, IntPtr.Zero, 2);
                if (h == new IntPtr(-1)) continue;   // tidak boleh dibaca
                try
                {
                    do
                    {
                        if (j.Stop) return;
                        if (d.cFileName == "." || d.cFileName == "..") continue;
                        if ((d.dwFileAttributes & (uint)(FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        bool isDir = (d.dwFileAttributes & (uint)FileAttributes.Directory) != 0;
                        string full = b + d.cFileName;
                        // symlink & junction dilewati (bisa berputar); folder OneDrive juga reparse point tetapi tetap dibaca
                        bool link = (d.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0 && (d.dwReserved0 == 0xA000000C || d.dwReserved0 == 0xA0000003);
                        if (isDir && !link) q.Enqueue(full);
                        if (top || !NameMatch(d.cFileName, j.Words)) continue;   // isi folder ini sendiri sudah ada di _items
                        FinderItem it = new FinderItem();
                        it.Name = d.cFileName; it.Path = full; it.IsDir = isDir;
                        it.Modified = ToTime(d.ftLastWriteTime); it.Created = ToTime(d.ftCreationTime);
                        if (isDir) it.Type = "Folder";
                        else
                        {
                            it.Size = ((long)d.nFileSizeHigh << 32) | d.nFileSizeLow;
                            string ext = Path.GetExtension(d.cFileName);
                            it.Type = ext.Length > 1 ? ext.Substring(1).ToUpperInvariant() + L.T(" berkas") : L.T("Berkas");
                            if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) { it.Name = Path.GetFileNameWithoutExtension(d.cFileName); it.Type = L.T("Pintasan"); }
                        }
                        lock (j.Batch) j.Batch.Add(it);
                        if (++n >= FindMax) { j.Capped = true; return; }
                    }
                    while (FindNextFile(h, out d));
                }
                finally { FindClose(h); }
            }
        }

        // Dipanggil tiap Step: pindahkan hasil baru ke daftar. Ditahan saat tombol mouse ditekan agar baris tidak bergeser di bawah kursor.
        private bool DrainSearch()
        {
            if (_job == null || _jobEnded || _down || _band || _renamePath != null || (DateTime.Now - _pressAt).TotalMilliseconds < 600 || (DateTime.Now - _jobAt).TotalMilliseconds < 250) return false;
            _jobAt = DateTime.Now;
            bool done = _job.Done; List<FinderItem> got;
            lock (_job.Batch) { got = new List<FinderItem>(_job.Batch); _job.Batch.Clear(); }
            bool add = false;
            foreach (FinderItem i in got) if (_foundSet.Add(i.Path)) { _found.Add(i); add = true; }
            if (done) _jobEnded = true;
            if (add) { ApplyView(); ClampScroll(); if (Form.ActiveForm == this) _hoverIdx = HitItem(PointToClient(MousePosition)); }
            return add || done;
        }

        private void PruneFound()
        {
            if (_found.Count == 0) return;
            _found.RemoveAll(delegate (FinderItem i) { return !(i.IsDir ? Directory.Exists(i.Path) : File.Exists(i.Path)); });
            _foundSet.Clear(); foreach (FinderItem i in _found) _foundSet.Add(i.Path);
        }

        private void FoundRenamed(string oldP, string newP)
        {
            foreach (FinderItem i in _found)
                if (string.Equals(i.Path, oldP, StringComparison.OrdinalIgnoreCase)) { i.Path = newP; i.Name = LeafOf(newP); _foundSet.Add(newP); }
            PruneFound();
        }

        // folder tempat hasil pencarian berada, relatif terhadap folder yang dicari ("" bila langsung di dalamnya)
        private string WhereOf(FinderItem it)
        {
            if (_query.Length == 0 || _path == null) return "";
            string dir = ParentOf(it.Path), root = _path.TrimEnd('\\') + "\\";
            return dir.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? dir.Substring(root.Length) : "";
        }

        // jalur untuk bilah bawah: lokasi hasil pencarian yang dipilih, selain itu folder yang dibuka
        private string BarPath()
        {
            if (_query.Length > 0 && _arc == null && _sel.Count == 1) { FinderItem it = Primary(); if (it != null) { string d = ParentOf(it.Path); if (d.Length < 240) return d; } }
            return _path;
        }

        private void RevealItem(string p) { Navigate(ParentOf(p), true); SelectOnly(IndexOfPath(p)); }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATA
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
            public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr FindFirstFileEx(string name, int level, out WIN32_FIND_DATA d, int op, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool FindNextFile(IntPtr h, out WIN32_FIND_DATA d);
        [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr h);
        private static DateTime ToTime(System.Runtime.InteropServices.ComTypes.FILETIME f)
        {
            try { return DateTime.FromFileTime(((long)f.dwHighDateTime << 32) | (uint)f.dwLowDateTime); } catch { return DateTime.MinValue; }
        }

        // ---------- urutan ----------
        private void SortItems(ContextMenuStrip m, string prefix)
        {
            string[] keys = { "name", "date", "created", "size", "type" };
            string[] names = { "Nama", "Tanggal Diubah", "Tanggal Dibuat", "Ukuran", "Jenis" };
            for (int i = 0; i < keys.Length; i++)
            {
                string k = keys[i];
                Menus.Add(m, L.T(prefix + names[i]) + (_sortKey == k ? (_sortDesc ? "  ▾" : "  ▴") : ""), delegate { SetSort(k); });
            }
        }

        private void ShowSortMenu(Point at)
        {
            ContextMenuStrip m = Menus.Create();
            SortItems(m, "");
            Menus.Sep(m);
            Menus.Add(m, L.T("Menaik") + (_sortDesc ? "" : "  ✓"), delegate { if (_sortDesc) SetSort(_sortKey); });
            Menus.Add(m, L.T("Menurun") + (_sortDesc ? "  ✓" : ""), delegate { if (!_sortDesc) SetSort(_sortKey); });
            Menus.Sep(m);
            Menus.Add(m, L.T("Pakai untuk Semua Folder"), delegate { SortEverywhere(); });
            m.Show(this, at);
        }

        // ---------- tab ----------
        private sealed class FinderTab
        {
            public string Path, Mode, ColRoot, Query = ""; public float Scroll;
            public List<string> Back = new List<string>(), Fwd = new List<string>(), Sel = new List<string>();
        }
        private readonly List<FinderTab> _tabs = new List<FinderTab> { new FinderTab() };
        private int _tab;
        private static FinderForm _lastActive;
        private int TabH { get { return _tabs.Count > 1 ? Ui.P(30) : 0; } }
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);

        // Folder yang dibuka dari luar (Dock, Spotlight, menu) masuk sebagai tab di jendela Finder yang sudah ada.
        private static bool OpenInTab(string path)
        {
            FinderForm w = PlaceInTab(path);
            if (w != null && !w.IsDisposed) Shell.Activate(w.Handle);
            return w != null;
        }

        private static FinderForm PlaceInTab(string path)
        {
            FinderForm w = null;
            foreach (FinderForm f in All)
                if (!f.IsDisposed && f.IsHandleCreated && f.Visible && !f._busy && IsWindowEnabled(f.Handle) && (w == null || w != _lastActive)) w = f;
            if (w == null) return null;
            int at = SamePath(w._path, path) ? w._tab : w._tabs.FindIndex(delegate (FinderTab t) { return SamePath(t.Path, path); });
            if (at >= 0) w.SwitchTab(at); else w.AddTab(path);
            return w;
        }

        private void SaveTab()
        {
            FinderTab t = _tabs[_tab];
            t.Path = _path; t.Mode = _mode; t.ColRoot = _colRoot; t.Query = _query; t.Scroll = _scrollT;
            t.Back = new List<string>(_back); t.Fwd = new List<string>(_fwd); t.Sel = new List<string>(_sel);
        }

        private void LeaveTab()
        {
            if (_renamePath != null) EndRename(true);
            EndBand(); _down = false; _downIdx = -1; _dirty = false;
        }

        private void RestoreTab()
        {
            FinderTab t = _tabs[_tab];
            _back.Clear(); _back.AddRange(t.Back); _fwd.Clear(); _fwd.AddRange(t.Fwd);
            _mode = t.Mode; _colRoot = t.ColRoot; _colX = _colXT = 0;
            Navigate(t.Path, false);
            if (IsDisposed) return;
            if (!SamePath(_path, t.Path)) Navigate(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false);   // foldernya sudah tidak ada
            if (t.Query.Length > 0) _search.Text = t.Query;
            _sel.UnionWith(t.Sel);
            _scrollT = t.Scroll; ClampScroll(); _scroll = _scrollT;
            Invalidate();
        }

        private void SwitchTab(int i)
        {
            if (_busy || i == _tab || i < 0 || i >= _tabs.Count) return;
            LeaveTab(); SaveTab(); _tab = i; RestoreTab();
        }

        private void AddTab(string path)
        {
            if (_busy || string.IsNullOrEmpty(path)) return;
            LeaveTab(); SaveTab();
            FinderTab t = new FinderTab(); t.Path = path; t.Mode = _mode;
            _tabs.Insert(++_tab, t);
            RestoreTab();
        }

        private void CloseTab(int i)
        {
            if (_busy || i < 0 || i >= _tabs.Count) return;
            if (_tabs.Count == 1) { Close(); return; }
            if (i == _tab) { LeaveTab(); _tabs.RemoveAt(i); _tab = Math.Min(i, _tabs.Count - 1); RestoreTab(); }
            else { _tabs.RemoveAt(i); if (i < _tab) _tab--; ClampScroll(); }
            Invalidate();
        }

        private void DrawTabs(Graphics g, int p, int W)
        {
            int n = _tabs.Count; if (n < 2) return;
            RectangleF bar = new RectangleF(p + SideW, p + TopH, W - 2 * p - SideW, TabH);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(24, 24, 28))) g.FillRectangle(b, bar);
            float w = bar.Width / n;
            using (StringFormat sf = new StringFormat()) using (Pen ln = new Pen(CLine))
            {
                sf.Alignment = sf.LineAlignment = StringAlignment.Center; sf.FormatFlags = StringFormatFlags.NoWrap;
                for (int i = 0; i < n; i++)
                {
                    RectangleF r = new RectangleF(bar.X + i * w, bar.Y, w, bar.Height);
                    bool on = i == _tab, hov = _hoverTool == "tab" + i || _hoverTool == "tabx" + i;
                    if (on || hov) using (SolidBrush b = new SolidBrush(on ? Color.FromArgb(54, 54, 62) : Color.FromArgb(38, 38, 44))) g.FillRectangle(b, r);
                    if (i > 0) g.DrawLine(ln, r.X, r.Y, r.X, r.Bottom);
                    RectangleF xr = new RectangleF(r.X + Ui.Pf(6), r.Y + (r.Height - Ui.Pf(18)) / 2f, Ui.Pf(18), Ui.Pf(18));
                    if (hov)
                    {
                        if (_hoverTool == "tabx" + i) using (GraphicsPath gp = Glass.Round(xr, Ui.Pf(4))) using (SolidBrush hb = new SolidBrush(Color.FromArgb(60, 255, 255, 255))) g.FillPath(hb, gp);
                        using (Pen xp = new Pen(CText, Ui.Pf(1.3)))
                        {
                            float cx = xr.X + xr.Width / 2f, cy = xr.Y + xr.Height / 2f, a = Ui.Pf(3.5f);
                            g.DrawLine(xp, cx - a, cy - a, cx + a, cy + a); g.DrawLine(xp, cx - a, cy + a, cx + a, cy - a);
                        }
                    }
                    RectangleF tr = new RectangleF(r.X + Ui.Pf(26), r.Y, Math.Max(Ui.Pf(10), r.Width - Ui.Pf(52)), r.Height);
                    using (SolidBrush b = new SolidBrush(on ? CText : CDim)) g.DrawString(Fit(g, Title((on ? _path : _tabs[i].Path) ?? ""), _fs, tr.Width), _fs, b, tr, sf);
                    _tools["tabx" + i] = xr; _tools["tab" + i] = r;   // tombol tutup dicek lebih dulu
                }
                g.DrawLine(ln, bar.X, bar.Bottom - 1, bar.Right, bar.Bottom - 1);
            }
        }

        private int TabAt(Point p)
        {
            string t = ToolHit(p); int i;
            if (t == null || !t.StartsWith("tab")) return -1;
            return int.TryParse(t.Substring(t.StartsWith("tabx") ? 4 : 3), out i) ? i : -1;
        }

        // Klik tengah: tutup tab, atau buka folder di tab baru.
        private void MiddleClick(Point p)
        {
            int t = TabAt(p); if (t >= 0) { CloseTab(t); return; }
            foreach (KeyValuePair<string, RectangleF> kv in _sideHits) if (kv.Value.Contains(p)) { if (Directory.Exists(kv.Key)) AddTab(kv.Key); return; }
            int i = HitItem(p); if (i >= 0 && _view[i].IsDir) AddTab(_view[i].Path);
        }

        // ---------- uji: LM_FINDERPLUS=<folder uji>, hasil di finder-plus.txt ----------
        private void TestPlus(string root, string dir, Action<string> shot)
        {
            StringBuilder log = new StringBuilder();
            Action<string> find = delegate (string q)
            {
                Stopwatch sw = Stopwatch.StartNew(); _search.Text = q;
                while (Searching && sw.ElapsedMilliseconds < 120000) { Application.DoEvents(); Thread.Sleep(5); Step(); }
                log.AppendLine("cari [" + q + "] = " + _view.Count + " (" + sw.ElapsedMilliseconds + " ms)");
                for (int i = 0; i < _view.Count && i < 8; i++) log.AppendLine("    " + _view[i].Path);
            };
            Action<string, bool> sort = delegate (string k, bool d)
            {
                _sortKey = k; _sortDesc = d; _colCache.Clear(); ApplyView();
                List<string> n = new List<string>(); foreach (FinderItem i in _view) n.Add(i.Name);
                log.AppendLine("urut " + k + (d ? " turun: " : " naik: ") + string.Join(" | ", n.ToArray()));
            };
            Action<string> tabs = delegate (string what)
            {
                List<string> n = new List<string>(); for (int i = 0; i < _tabs.Count; i++) n.Add((i == _tab ? "*" : "") + LeafOf(i == _tab ? _path : _tabs[i].Path));
                log.AppendLine("tab " + what + ": " + string.Join(", ", n.ToArray()) + " | cari=[" + _query + "] tampil=" + _view.Count + " pilih=" + Selected().Count + " mundur=" + _back.Count);
            };
            string sk = _sortKey; bool sd = _sortDesc;
            _mode = "list"; Navigate(root, false); _back.Clear();
            string home = Environment.GetEnvironmentVariable("LM_FINDERPLUSBIG");
            foreach (string q in new string[] { "laporan akhir", "AKHIR laporan", "laporanakhir", "resume", ".pdf", "*.pdf", "tidakada" }) find(q);
            find("laporan"); SelectOnly(_view.Count - 1); shot("finder-search.png");
            string del = Path.Combine(root, "dalam\\lebih\\hapus laporan.txt");
            if (File.Exists(del)) { File.Delete(del); PruneFound(); ApplyView(); log.AppendLine("setelah hapus: " + _view.Count); }
            _search.Text = "";
            foreach (string k in new string[] { "name", "date", "created", "size", "type" }) { sort(k, false); sort(k, true); }
            sort("created", true); shot("finder-sort.png"); sort("name", false);
            find("laporan"); SelectOnly(0); tabs("awal");
            AddTab(Path.Combine(root, "dalam")); tabs("tambah");
            AddTab(Path.Combine(root, "sementara")); tabs("tambah 2"); shot("finder-tabs.png");
            _mode = "icon"; shot("finder-tabs-icon.png");
            SwitchTab(0); for (int i = 0; i < 100; i++) { Step(); Thread.Sleep(5); } tabs("kembali ke 0");
            Directory.Delete(Path.Combine(root, "sementara")); SwitchTab(2); tabs("folder hilang");
            CloseTab(0); tabs("tutup 0"); CloseTab(_tab); tabs("tutup aktif");
            string deep = Path.Combine(root, "dalam\\lebih");
            PlaceInTab(deep); tabs("buka dari luar"); PlaceInTab(Path.Combine(root, "dalam")); tabs("buka yang sudah ada");
            int wins = All.Count;
            Size old = Size; _mode = "list"; Navigate(root, false); find("laporan"); SelectOnly(_view.FindIndex(delegate (FinderItem i) { return i.Path.StartsWith(deep); }));
            Size = new Size(Ui.P(1400), Ui.P(500)); shot("finder-wide.png");
            Size = new Size(Ui.P(620), Ui.P(400)); shot("finder-narrow.png"); Size = old;
            log.AppendLine("jendela=" + wins + " TabH=" + TabH + " mode=" + _mode);
            if (home != null) { Navigate(home, false); find("zzqqxx"); find("laporan"); }
            _search.Text = ""; _sortKey = sk; _sortDesc = sd;
            File.WriteAllText(Path.Combine(dir, "finder-plus.txt"), log.ToString(), Encoding.UTF8);
        }
    }
}
