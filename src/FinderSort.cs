using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LiquidMac
{
    // ============================================================
    //  FINDER: urutan per folder, dan tanggal folder menurut isi terbarunya
    // ============================================================
    internal sealed partial class FinderForm
    {
        // ---------- urutan per folder (finder-sort.txt: kunci|1 atau 0|jalur) ----------
        // Folder tanpa urutan sendiri memakai bawaan: FinderSort + FinderSortDesc.
        private const int SortMax = 500;
        private static readonly string SortFile = Path.Combine(Log.Dir, "finder-sort.txt");
        private static List<string[]> _sorts;   // { jalur, kunci, "1"/"0" }, yang terakhir diubah di belakang

        private static List<string[]> Sorts()
        {
            if (_sorts != null) return _sorts;
            _sorts = new List<string[]>();
            try
            {
                if (File.Exists(SortFile))
                    foreach (string l in File.ReadAllLines(SortFile, Encoding.UTF8))
                    {
                        string[] p = l.Split(new char[] { '|' }, 3);
                        if (p.Length == 3 && p[2].Length > 0) _sorts.Add(new string[] { p[2], p[0], p[1] });
                    }
            }
            catch (Exception ex) { Log.Write("finder urutan: " + ex.Message); }
            return _sorts;
        }

        private static void SaveSorts()
        {
            if (Program.SnapshotDir != null) return;   // mode uji tidak mengubah data pengguna
            try
            {
                List<string> l = new List<string>(); foreach (string[] s in Sorts()) l.Add(s[1] + "|" + s[2] + "|" + s[0]);
                Directory.CreateDirectory(Log.Dir); File.WriteAllLines(SortFile, l.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception ex) { Log.Write("finder urutan: " + ex.Message); }
        }

        private static void SortOf(string dir, out string key, out bool desc)
        {
            string[] s = Sorts().Find(delegate (string[] x) { return SamePath(x[0], dir); });
            key = s != null ? s[1] : Settings.GetS("FinderSort", "name");
            desc = s != null ? s[2] == "1" : Settings.Get("FinderSortDesc", false);
        }

        private Comparison<FinderItem> SortCmpFor(string dir)
        {
            if (SamePath(dir, _path)) return SortCmp(_sortKey, _sortDesc);
            string k; bool d; SortOf(dir, out k, out d); return SortCmp(k, d);
        }

        private void SetSort(string key)
        {
            if (_sortKey == key) _sortDesc = !_sortDesc; else { _sortKey = key; _sortDesc = key == "date" || key == "created" || key == "size"; }
            Sorts().RemoveAll(delegate (string[] x) { return SamePath(x[0], _path); });
            Sorts().Add(new string[] { _path, _sortKey, _sortDesc ? "1" : "0" });
            if (Sorts().Count > SortMax) Sorts().RemoveAt(0);
            SaveSorts();
            Resort();
        }

        // Jadikan urutan folder ini bawaan, dan hapus urutan khusus semua folder.
        private void SortEverywhere()
        {
            Sorts().Clear(); SaveSorts();
            Settings.SetS("FinderSort", _sortKey); Settings.Set("FinderSortDesc", _sortDesc);
            Resort();
        }

        private void Resort() { _colCache.Clear(); NeedAges(_items, _sortKey); ApplyView(); Invalidate(); }

        // ---------- tanggal isi terbaru ----------
        // Windows hanya memperbarui tanggal folder bila isinya yang langsung bertambah/berkurang. Untuk urutan tanggal,
        // folder dinilai dari berkas atau subfolder terbaru di dalamnya; dihitung di latar dan disimpan di memori.
        private sealed class Age { public DateTime Newest, At; public double Cost; }
        private static readonly Dictionary<string, Age> _ages = new Dictionary<string, Age>(StringComparer.OrdinalIgnoreCase);
        private static readonly LinkedList<string> _ageQ = new LinkedList<string>();
        private static bool _ageRun; private static volatile int _ageVer;
        private int _ageSeen; private DateTime _ageAt = DateTime.MinValue;

        private static bool AgesIdle() { lock (_ages) return !_ageRun; }

        private void NeedAges(List<FinderItem> items, string key)
        {
            if (key != "date" || _arc != null) return;
            lock (_ages)
            {
                foreach (FinderItem i in items)
                {
                    Age a;
                    if (!i.IsDir || _ageQ.Contains(i.Path)) continue;
                    if (_ages.TryGetValue(i.Path, out a) && (DateTime.Now - a.At).TotalSeconds < Math.Max(30, a.Cost * 20)) continue;
                    _ageQ.AddLast(i.Path);
                }
                if (_ageQ.Count == 0 || _ageRun) return;
                _ageRun = true;
            }
            Thread t = new Thread(AgeLoop); t.IsBackground = true; t.Priority = ThreadPriority.BelowNormal; t.Start();
        }

        private static void DropAges() { lock (_ages) _ageQ.Clear(); }

        private static void AgeLoop()
        {
            while (true)
            {
                string dir;
                lock (_ages) { if (_ageQ.Count == 0) { _ageRun = false; return; } dir = _ageQ.First.Value; _ageQ.RemoveFirst(); }
                Stopwatch sw = Stopwatch.StartNew(); DateTime n = DateTime.MinValue;
                try { n = NewestIn(dir, sw); } catch (Exception ex) { Log.Write("finder tanggal: " + ex.Message); }
                lock (_ages)
                {
                    if (_ages.Count > 20000) _ages.Clear();
                    Age a = new Age(); a.Newest = n; a.At = DateTime.Now; a.Cost = sw.Elapsed.TotalSeconds; _ages[dir] = a;
                }
                _ageVer++;
            }
        }

        private static DateTime NewestIn(string root, Stopwatch sw)
        {
            DateTime best = DateTime.MinValue, max = DateTime.Now.AddDays(1);   // tanggal masa depan (jam kamera salah) diabaikan
            Queue<string> q = new Queue<string>(); q.Enqueue(root);
            while (q.Count > 0 && sw.ElapsedMilliseconds < 8000)
            {
                string b = q.Dequeue(); if (!b.EndsWith("\\")) b += "\\";
                WIN32_FIND_DATA d;
                IntPtr h = FindFirstFileEx((b.StartsWith("\\\\") ? "" : "\\\\?\\") + b + "*", 1, out d, 0, IntPtr.Zero, 2);
                if (h == new IntPtr(-1)) continue;
                try
                {
                    do
                    {
                        if (d.cFileName == "." || d.cFileName == "..") continue;
                        if ((d.dwFileAttributes & (uint)(FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        DateTime t = ToTime(d.ftLastWriteTime); if (t > best && t < max) best = t;
                        bool link = (d.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0 && (d.dwReserved0 == 0xA000000C || d.dwReserved0 == 0xA0000003);
                        if ((d.dwFileAttributes & (uint)FileAttributes.Directory) != 0 && !link) q.Enqueue(b + d.cFileName);
                    }
                    while (FindNextFile(h, out d));
                }
                finally { FindClose(h); }
            }
            return best;
        }

        // Salin tanggal ke item sebelum diurutkan (thread latar tidak boleh mengubahnya di tengah pengurutan).
        private static void FillAges(List<FinderItem> l)
        {
            lock (_ages)
                foreach (FinderItem i in l)
                {
                    Age a; i.Newest = i.Modified;
                    if (i.IsDir && _ages.TryGetValue(i.Path, out a) && a.Newest > i.Newest) i.Newest = a.Newest;
                }
        }

        // Isi folder ini berubah: folder induknya ikut dianggap baru tanpa menunggu hitungan ulang.
        private static void BumpAges(string dir)
        {
            lock (_ages)
                for (string p = dir.TrimEnd('\\'); p.Length > 3; p = ParentOf(p)) { Age a; if (_ages.TryGetValue(p, out a)) a.Newest = DateTime.Now; }
        }

        private bool DrainAges()
        {
            if (_ageSeen == _ageVer || _down || _band || _renamePath != null || (DateTime.Now - _pressAt).TotalMilliseconds < 600) return false;
            if (!AgesIdle() && (DateTime.Now - _ageAt).TotalMilliseconds < 1000) return false;   // selama menghitung, cukup sekali per detik
            _ageAt = DateTime.Now; _ageSeen = _ageVer;
            _colCache.Clear(); ApplyView();
            if (Form.ActiveForm == this) _hoverIdx = HitItem(PointToClient(MousePosition));
            return true;
        }

        // ---------- uji: LM_FINDERSORT=<folder uji>, hasil di finder-sort-test.txt ----------
        private void TestSort(string root, string dir)
        {
            StringBuilder log = new StringBuilder();
            Action wait = delegate { Stopwatch sw = Stopwatch.StartNew(); do { Application.DoEvents(); Thread.Sleep(5); Step(); } while ((!AgesIdle() || _ageSeen != _ageVer) && sw.ElapsedMilliseconds < 30000); log.Append("(" + sw.ElapsedMilliseconds + " ms) "); };
            Action<string> show = delegate (string w)
            {
                List<string> n = new List<string>(); for (int i = 0; i < _view.Count && i < 12; i++) n.Add(_view[i].Name + " " + _view[i].Newest.ToString("dd/MM HH:mm"));
                log.AppendLine(w + " [" + _sortKey + (_sortDesc ? " turun" : " naik") + "]: " + string.Join(" | ", n.ToArray()));
            };
            Settings.SetTemp("FinderSort", "date"); Settings.SetTemp("FinderSortDesc", "1"); Sorts().Clear();
            string lama = Path.Combine(root, "lama");
            _mode = "column"; _colRoot = root; Navigate(root, false); wait(); show("isi terbaru di atas");
            Navigate(lama, false); wait(); SetSort("name"); show("folder lama, urut nama");
            List<string> pn = new List<string>(); foreach (FinderItem i in ColList(root)) pn.Add(i.Name);
            log.AppendLine("kolom induk tetap: " + string.Join(" | ", pn.ToArray()));
            Navigate(root, false); wait(); show("kembali ke induk"); Navigate(lama, false); show("kembali ke lama");
            string b = Path.Combine(root, "biasa"); Navigate(b, false); File.WriteAllText(Path.Combine(b, "baru.txt"), "x");
            for (int i = 0; i < 60; i++) { Application.DoEvents(); Thread.Sleep(5); }
            Navigate(root, false); show("sesudah menambah berkas di biasa");
            Navigate(lama, false); SortEverywhere(); Navigate(root, false); show("pakai untuk semua");
            string big = Environment.GetEnvironmentVariable("LM_FINDERSORTBIG");
            if (big != null) { Settings.SetTemp("FinderSort", "date"); Settings.SetTemp("FinderSortDesc", "1"); Navigate(big, false); wait(); show("folder besar"); }
            File.WriteAllText(Path.Combine(dir, "finder-sort-test.txt"), log.ToString(), Encoding.UTF8);
        }
    }
}
