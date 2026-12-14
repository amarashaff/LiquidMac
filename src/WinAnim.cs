// Animasi jendela LiquidMac (minimize ke Dock, buka dari Dock, zoom) pengganti animasi Windows,
// supaya traffic light ikut beranimasi dan tombol bawaan tidak sempat terlihat.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace LiquidMac
{
    internal static class WinAnim
    {
        [StructLayout(LayoutKind.Sequential)] private struct ANIMATIONINFO { public int cbSize, iMinAnimate; }
        [DllImport("user32.dll")] private static extern bool SystemParametersInfo(int act, int p, ref ANIMATIONINFO ai, int win);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Native.RECT r, int size);

        public static bool Enabled { get { return Settings.Get("MacWindowAnim", true); } }

        // Diisi Dock: kotak ikon (koordinat layar) untuk jendela tertentu.
        public static Func<IntPtr, Rectangle> DockTarget;
        public static IntPtr DockHwnd;
        public static IntPtr[] KeepAbove = new IntPtr[0];   // notch & bilah atas tetap di atas jendela animasi
        public static string ForceStyle;   // untuk render promo
        // Gaya minimize (setting MinimizeStyle): genie (bawaan) | jeli | lipat.
        public static string MinStyle { get { if (ForceStyle == "jeli" || ForceStyle == "lipat" || ForceStyle == "matrix") return ForceStyle; if (ForceStyle != null) return "genie"; string s = Settings.GetS("MinimizeStyle", "genie"); return s == "jeli" || s == "lipat" || s == "matrix" ? s : "genie"; } }
        // "genie" (bawaan) atau "pocket" (Kantong Ajaib: kantong terbuka, jendela berputar masuk/keluar)
        // Kantong Ajaib dinonaktifkan (v1.7.9): selalu genie, kecuali render promo yang memaksa lewat ForceStyle.
        public static bool PocketStyle { get { return ForceStyle == "pocket"; } }   // jendela animasi ditaruh tepat di bawah Dock: tersedot ke BELAKANG ikon
        // Diisi TrafficLights: gambar traffic light di atas tangkapan jendela.
        public static Action<IntPtr, Graphics, Rectangle, float> PaintOverlay;

        private sealed class Snap { public Bitmap Img; public Rectangle Frame; }
        private static readonly Dictionary<IntPtr, Snap> _snaps = new Dictionary<IntPtr, Snap>();
        private static readonly List<IntPtr> _order = new List<IntPtr>();

        // ---------- animasi sistem ----------
        private static int GetSys()
        {
            ANIMATIONINFO ai = new ANIMATIONINFO(); ai.cbSize = Marshal.SizeOf(typeof(ANIMATIONINFO));
            return SystemParametersInfo(0x0048, ai.cbSize, ref ai, 0) ? ai.iMinAnimate : 1;
        }

        private static void SetSys(int v)
        {
            ANIMATIONINFO ai = new ANIMATIONINFO(); ai.cbSize = Marshal.SizeOf(typeof(ANIMATIONINFO)); ai.iMinAnimate = v;
            SystemParametersInfo(0x0049 /* SPI_SETANIMATION */, ai.cbSize, ref ai, 0x3 /* UPDATEINIFILE|SENDCHANGE */);
        }

        // Saat aktif: animasi minimize/maximize Windows dimatikan (nilai asli disimpan & dikembalikan saat keluar).
        public static void SyncSystem()
        {
            try
            {
                if (Enabled)
                {
                    if (Settings.GetS("OrigMinAnimate", "") == "") Settings.SetS("OrigMinAnimate", GetSys().ToString());
                    if (GetSys() != 0) SetSys(0);
                }
                else RestoreSystem();
            }
            catch (Exception ex) { Log.Write("winanim sys: " + ex.Message); }
        }

        // Animasi minimize/maximize Windows bisa menyala lagi (dinyalakan aplikasi lain, setelan Windows, atau proses uji).
        // Kalau menyala bersamaan dengan genie, kedua animasi bertumpuk: jendela tampak kedip/"refresh".
        public static void EnsureSystemOff()
        {
            try
            {
                if (!Enabled || GetSys() == 0) return;
                SetSys(0);
                Log.Write("animasi Windows menyala lagi, dimatikan (genie aktif)");
            }
            catch { }
        }

        public static void RestoreSystem()
        {
            if (Program.SnapshotDir != null) return;   // proses uji/snapshot tidak boleh menyalakan animasi Windows milik instance utama
            ReleaseTaskbar();
            try
            {
                string o = Settings.GetS("OrigMinAnimate", "");
                if (o == "") return;
                int v; if (int.TryParse(o, out v) && GetSys() != v) SetSys(v);
                Settings.SetS("OrigMinAnimate", "");
            }
            catch { }
        }

        // ---------- bantuan ----------
        public static Rectangle Frame(IntPtr h)
        {
            Native.RECT r;
            if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(Native.RECT))) != 0) Native.GetWindowRect(h, out r);
            Rectangle f = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            Rectangle wa = Screen.FromHandle(h).Bounds;
            return Rectangle.Intersect(f, wa);
        }

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr p);

        private static Bitmap Capture(IntPtr h, Rectangle f, float scale)
        {
            if (f.Width < 20 || f.Height < 20) return null;
            try
            {
                int w = Math.Max(1, (int)(f.Width * scale)), hh = Math.Max(1, (int)(f.Height * scale));
                Bitmap small = new Bitmap(w, hh, PixelFormat.Format32bppRgb);
                // Ambil gambar langsung dari jendelanya (PrintWindow), BUKAN tangkapan layar: tangkapan layar memaksa DWM
                // menyusun ulang tanpa jendela WDA_EXCLUDEFROMCAPTURE (notch) dan membuat notch berkedip.
                Bitmap direct = PrintCapture(h, f);
                using (Graphics g = Graphics.FromImage(small))
                {
                    if (direct != null)
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(direct, new Rectangle(0, 0, w, hh));
                        direct.Dispose();
                    }
                    else
                    {
                        IntPtr dst = g.GetHdc(), scr = GetDC(IntPtr.Zero);
                        try
                        {
                            SetStretchBltMode(dst, 4 /* HALFTONE */); SetBrushOrgEx(dst, 0, 0, IntPtr.Zero);
                            StretchBlt(dst, 0, 0, w, hh, scr, f.Left, f.Top, f.Width, f.Height, 0x00CC0020 /* SRCCOPY */);
                        }
                        finally { ReleaseDC(IntPtr.Zero, scr); g.ReleaseHdc(dst); }
                    }
                    // traffic light (tidak ikut tertangkap layar) digambar di atasnya
                    Action<IntPtr, Graphics, Rectangle, float> po = PaintOverlay;
                    if (po != null) { g.ScaleTransform(scale, scale); g.InterpolationMode = InterpolationMode.HighQualityBilinear; po(h, g, f, scale); }
                }
                return small;
            }
            catch (Exception ex) { Log.Write("winanim capture: " + ex.Message); return null; }
        }

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        // uji: LM_ANIMFPS=1, FPS animasi di luar layar dengan timer lama dan pacu layar (anim-fps.txt)
        public static void TestFps(string dir)
        {
            Settings.SetTemp("WindowAnimSound", "0");
            System.Text.StringBuilder log = new System.Text.StringBuilder();
            foreach (bool vs in new bool[] { false, true, false, true })
            {
                AnimForm.UseVsync = vs;
                bool done = false;
                AnimForm a = new AnimForm(new Bitmap(1040, 640, PixelFormat.Format32bppRgb), new Rectangle(-5000, 100, 1040, 640), new Rectangle(-4600, 900, 48, 48), 430, AnimForm.Mode.Minimize, delegate { done = true; });
                Stopwatch sw = Stopwatch.StartNew();
                a.Start();
                while (!done && sw.ElapsedMilliseconds < 4000) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(1); }
                long ms = sw.ElapsedMilliseconds;
                log.AppendLine((vs ? "pacu layar" : "timer lama") + ": " + a.Frames + " frame dalam " + ms + " ms = " + (a.Frames * 1000 / Math.Max(1, ms)) + " fps, selesai=" + done);
                for (int i = 0; i < 40; i++) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(10); }
            }
            AnimForm.UseVsync = true;
            // lapisan animasi saat Dock tenggelam di bawah jendela aplikasi
            foreach (bool raise in new bool[] { false, true })
            {
                AnimForm.RaiseDock = raise;
                SetWindowPos(DockHwnd, new IntPtr(1) /* HWND_BOTTOM */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                bool dn = false;
                AnimForm a = new AnimForm(new Bitmap(1040, 640, PixelFormat.Format32bppRgb), new Rectangle(-5000, 100, 1040, 640), new Rectangle(-4600, 900, 48, 48), 300, AnimForm.Mode.Minimize, delegate { dn = true; });
                a.Start();
                int covering = 0;
                for (IntPtr w = GetWindow(a.Handle, 3 /* GW_HWNDPREV */); w != IntPtr.Zero; w = GetWindow(w, 3))
                    if (Native.IsWindowVisible(w) && (Native.GetWindowLong(w, Native.GWL_EXSTYLE) & 8) == 0) covering++;
                log.AppendLine((raise ? "dengan perbaikan" : "tanpa perbaikan") + ": jendela biasa di atas animasi = " + covering);
                Stopwatch s4 = Stopwatch.StartNew();
                while (!dn && s4.ElapsedMilliseconds < 2000) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(1); }
            }
            AnimForm.RaiseDock = true;
            SetWindowPos(DockHwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            // alih tampilan saat dibuka: selesai animasi -> ditahan -> memudar -> hilang
            for (int run = 0; run < 2; run++)
            {
                long doneAt = -1;
                Stopwatch sw2 = Stopwatch.StartNew();
                AnimForm r = new AnimForm(new Bitmap(1040, 640, PixelFormat.Format32bppRgb), new Rectangle(-4600, 900, 48, 48), new Rectangle(-5000, 100, 1040, 640), 440, AnimForm.Mode.Restore, delegate { doneAt = sw2.ElapsedMilliseconds; });
                r.Start();
                while (!r.IsDisposed && sw2.ElapsedMilliseconds < 4000) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(1); }
                log.AppendLine("buka: animasi selesai " + doneAt + " ms, jendela animasi hilang " + sw2.ElapsedMilliseconds + " ms, alih " + (sw2.ElapsedMilliseconds - doneAt) + " ms, dibuang=" + r.IsDisposed);
            }
            // buka dengan jendela asli (jendela uji "lm-tltest", tidak diaktifkan): jendela tak pernah di depan -> batas 700 ms;
            // posisi jendela beda dari gambar -> langsung hilang tanpa memudar
            using (Form tf = new Form())
            {
                tf.Text = "lm-tltest"; tf.ShowInTaskbar = false; tf.FormBorderStyle = FormBorderStyle.None; tf.StartPosition = FormStartPosition.Manual;
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                tf.Bounds = new Rectangle(wa.Right - 220, wa.Bottom - 170, 200, 150);
                Native.ShowWindow(tf.Handle, 4 /* SW_SHOWNOACTIVATE */);
                foreach (bool same in new bool[] { true, false })
                {
                    Rectangle to = same ? Frame(tf.Handle) : new Rectangle(wa.Right - 260, wa.Bottom - 200, 180, 130);
                    long doneAt = -1;
                    Stopwatch sw3 = Stopwatch.StartNew();
                    AnimForm r = new AnimForm(new Bitmap(to.Width, to.Height, PixelFormat.Format32bppRgb), new Rectangle(wa.Right - 120, wa.Bottom - 40, 40, 40), to, 300, AnimForm.Mode.Restore, delegate { doneAt = sw3.ElapsedMilliseconds; });
                    r.Target = tf.Handle;
                    r.Start();
                    while (!r.IsDisposed && sw3.ElapsedMilliseconds < 4000) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(1); }
                    log.AppendLine("buka jendela uji (" + (same ? "posisi sama" : "posisi beda") + "): selesai " + doneAt + " ms, hilang " + sw3.ElapsedMilliseconds + " ms, alih " + (sw3.ElapsedMilliseconds - doneAt) + " ms");
                }
            }
            // animasi baru saat yang lama masih memudar
            {
                bool d1 = false; Stopwatch sw3 = Stopwatch.StartNew();
                AnimForm r1 = new AnimForm(new Bitmap(1040, 640, PixelFormat.Format32bppRgb), new Rectangle(-4600, 900, 48, 48), new Rectangle(-5000, 100, 1040, 640), 120, AnimForm.Mode.Restore, delegate { d1 = true; });
                r1.Start();
                while (!d1 && sw3.ElapsedMilliseconds < 2000) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(1); }
                bool done2 = false;
                AnimForm m2 = new AnimForm(new Bitmap(1040, 640, PixelFormat.Format32bppRgb), new Rectangle(-5000, 100, 1040, 640), new Rectangle(-4600, 900, 48, 48), 120, AnimForm.Mode.Minimize, delegate { done2 = true; });
                m2.Start();
                log.AppendLine("animasi lama dihentikan seketika=" + r1.IsDisposed);
                while (!done2 && sw3.ElapsedMilliseconds < 3000) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(1); }
                log.AppendLine("animasi baru selesai=" + done2);
            }
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "anim-fps.txt"), log.ToString());
        }

        // uji: LM_ANIMBIG=1, genie minimize & restore dengan gambar seukuran layar (di luar layar), hasil di log
        public static void TestBig(string dir)
        {
            foreach (AnimForm.Mode m in new AnimForm.Mode[] { AnimForm.Mode.Minimize, AnimForm.Mode.Restore })
            {
                Bitmap img = new Bitmap(1904, 965, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(img)) { g.Clear(Color.FromArgb(30, 30, 34)); for (int i = 0; i < 1904; i += 80) g.FillRectangle(Brushes.OrangeRed, i, 0, 40, 965); }
                int ox = Environment.GetEnvironmentVariable("LM_ANIMBIG") == "2" ? 0 : -5000;   // 2 = tampil di layar (untuk direkam)
                Rectangle win = new Rectangle(ox + 7, 28, 1904, 965), icon = new Rectangle(ox + 900, 1010, 48, 48);
                bool done = false;
                AnimForm a = m == AnimForm.Mode.Minimize ? new AnimForm(img, win, icon, 480, m, delegate { done = true; }) : new AnimForm(img, icon, win, 440, m, delegate { done = true; });
                a.Start();
                Stopwatch sw = Stopwatch.StartNew();
                while (!a.IsDisposed && sw.ElapsedMilliseconds < 2500) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(1); }
            }
        }

        // uji: LM_SHADOW=1, frame genie minimize dengan bayangan (shadow_XXXX.png)
        public static void TestShadow(string dir)
        {
            Bitmap img = new Bitmap(800, 500, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(img)) using (LinearGradientBrush lg = new LinearGradientBrush(new Rectangle(0, 0, 800, 500), Color.FromArgb(240, 240, 245), Color.FromArgb(200, 210, 230), 90f)) g.FillRectangle(lg, 0, 0, 800, 500);
            AnimForm a = new AnimForm(img, new Rectangle(200, 100, 800, 500), new Rectangle(560, 900, 48, 48), 480, AnimForm.Mode.Minimize, null);
            a.PromoRender(dir, "shadow", 20);
            using (Bitmap pi = PhotosIcon.Render(256)) pi.Save(System.IO.Path.Combine(dir, "photos-icon.png"));
        }

        // uji: LM_MINSTYLE=1, frame gaya jeli (jm_/jr_) dan lipat kertas (fm_/fr_)
        // uji: LM_MATRIXPERF=1, waktu per frame Kode Matriks untuk jendela layar penuh (matrix-perf.txt)
        public static void TestMatrixPerf(string dir)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            Rectangle scr = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            Bitmap img = new Bitmap(scr.Width, scr.Height, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(img))
            using (LinearGradientBrush lg = new LinearGradientBrush(new Rectangle(0, 0, scr.Width, scr.Height), Color.FromArgb(240, 240, 245), Color.FromArgb(60, 90, 160), 30f))
            { g.FillRectangle(lg, 0, 0, scr.Width, scr.Height); for (int i = 0; i < 60; i++) g.DrawString("Lorem ipsum dolor sit amet " + i, System.Drawing.SystemFonts.DefaultFont, Brushes.Black, 20 + (i % 3) * 600, 20 + (i / 3) * 40); }
            foreach (string st in new string[] { "genie", "matrix", "matrix" })
            {
                ForceStyle = st == "matrix" ? "matrix" : "genie";
                Rectangle icon = new Rectangle(scr.Left + scr.Width / 2 - 24, scr.Bottom - 60, 48, 48);
                AnimForm a = new AnimForm(new Bitmap(img), scr, icon, 480, AnimForm.Mode.Minimize, null);
                a.PerfOnly = true;
                double tot = 0, mx = 0;
                a.PerfRun(40, delegate (int i, double ms) { tot += ms; if (ms > mx) mx = ms; sb.AppendLine(st + " f" + i + " total " + ms.ToString("0.0") + " fade " + AnimForm.PerfFade.ToString("0.0") + " part " + AnimForm.PerfPart.ToString("0.0")); });
                sb.AppendLine(st + " RATA " + (tot / 41).ToString("0.0") + " ms, MAKS " + mx.ToString("0.0") + " ms, setup " + AnimForm.PerfSetup.ToString("0.0") + " ms [" + AnimForm.PerfSeg + "], layar " + scr.Width + "x" + scr.Height);
            }
            // pembanding kebenaran: jalur tampil (bersih hemat) vs jalur promo (bersih penuh), frame sama
            {
                ForceStyle = "matrix";
                Rectangle icon = new Rectangle(scr.Left + scr.Width / 2 - 24, scr.Bottom - 60, 48, 48);
                AnimForm d1 = new AnimForm(new Bitmap(img), scr, icon, 480, AnimForm.Mode.Minimize, null);
                d1.PerfOnly = true; d1.PerfDump = dir;
                d1.PerfRun(41, delegate (int i, double ms) { });
                new AnimForm(new Bitmap(img), scr, icon, 480, AnimForm.Mode.Minimize, null).PromoRender(dir, "pr", 60);
            }
            ForceStyle = null;
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "matrix-perf.txt"), sb.ToString());
        }

        public static void TestMinStyles(string dir)
        {
            try
            {
                Bitmap img = new Bitmap(800, 500, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(img))
                {
                    using (LinearGradientBrush lg = new LinearGradientBrush(new Rectangle(0, 0, 800, 500), Color.FromArgb(240, 240, 245), Color.FromArgb(120, 150, 220), 0f)) g.FillRectangle(lg, 0, 0, 800, 500);
                    g.FillRectangle(Brushes.DarkSlateGray, 0, 0, 800, 36);
                    g.FillEllipse(Brushes.OrangeRed, 40, 120, 180, 180);
                }
                string[] st = { "jeli", "lipat", "matrix" }, pf = { "j", "f", "m" };
                Rectangle wr = new Rectangle(200, 100, 800, 500), ir = new Rectangle(560, 900, 48, 48);
                // promo: LM_MINIMG=<png jendela>|wx,wy|ix,iy,iw,ih (jendela & ikon sama dengan aset genie promo)
                string mi = Environment.GetEnvironmentVariable("LM_MINIMG");
                if (!string.IsNullOrEmpty(mi))
                {
                    string[] q = mi.Split('|'); img.Dispose(); img = new Bitmap(q[0]);
                    string[] w = q[1].Split(','), c = q[2].Split(',');
                    wr = new Rectangle(int.Parse(w[0]), int.Parse(w[1]), img.Width, img.Height);
                    ir = new Rectangle(int.Parse(c[0]), int.Parse(c[1]), int.Parse(c[2]), int.Parse(c[3]));
                }
                for (int i = 0; i < 3; i++)
                {
                    ForceStyle = st[i];
                    new AnimForm(new Bitmap(img), wr, ir, 480, AnimForm.Mode.Minimize, null).PromoRender(dir, pf[i] + "m", 60);
                    new AnimForm(new Bitmap(img), ir, wr, 440, AnimForm.Mode.Restore, null).PromoRender(dir, pf[i] + "r", 60);
                }
            }
            finally { ForceStyle = null; }
        }

        public static void TestCapture(string dir)
        {
            foreach (KeyValuePair<string, List<IntPtr>> kv in Windows.AppWindows())
            {
                IntPtr h = kv.Value[0]; Rectangle f = Frame(h);
                Stopwatch sw = Stopwatch.StartNew(); Bitmap b = PrintCapture(h, f); long ms = sw.ElapsedMilliseconds;
                Log.Write("captest " + System.IO.Path.GetFileName(kv.Key.Split('|')[0]) + " print=" + (b != null) + " " + ms + "ms frame=" + f);
                if (b != null) { b.Save(System.IO.Path.Combine(dir, "cap-" + System.IO.Path.GetFileNameWithoutExtension(kv.Key.Split('|')[0]) + ".png")); b.Dispose(); }
            }
        }

        // Render jendela ke bitmap (PW_RENDERFULLCONTENT), dipotong ke bingkai terlihat f. null bila gagal / hitam total.
        private static Bitmap PrintCapture(IntPtr h, Rectangle f)
        {
            try
            {
                Native.RECT wr;
                if (!Native.GetWindowRect(h, out wr)) return null;
                int ww = wr.Right - wr.Left, wh = wr.Bottom - wr.Top;
                if (ww < 20 || wh < 20 || ww > 8000 || wh > 8000) return null;
                Bitmap full = new Bitmap(ww, wh, PixelFormat.Format32bppRgb);
                bool ok;
                using (Graphics g = Graphics.FromImage(full)) { IntPtr dc = g.GetHdc(); try { ok = PrintWindow(h, dc, 2); } finally { g.ReleaseHdc(dc); } }
                if (!ok) { full.Dispose(); return null; }
                Rectangle src = new Rectangle(f.Left - wr.Left, f.Top - wr.Top, f.Width, f.Height);
                src.Intersect(new Rectangle(0, 0, ww, wh));
                if (src.Width < 20 || src.Height < 20) { full.Dispose(); return null; }
                // hitam total = aplikasi tidak mendukung PrintWindow (mis. game): pakai cara lama
                bool any = false;
                for (int y = 0; y < 8 && !any; y++) for (int x = 0; x < 8 && !any; x++)
                { Color c = full.GetPixel(src.X + src.Width * (2 * x + 1) / 16, src.Y + src.Height * (2 * y + 1) / 16); if (c.R + c.G + c.B > 0) any = true; }
                if (!any) { full.Dispose(); return null; }
                Bitmap cut = full.Clone(src, PixelFormat.Format32bppRgb);
                full.Dispose();
                return cut;
            }
            catch { return null; }
        }

        private static Rectangle TargetFor(IntPtr h, Rectangle frame)
        {
            Func<IntPtr, Rectangle> dt = DockTarget;
            Rectangle r = dt != null ? dt(h) : Rectangle.Empty;
            if (r.IsEmpty)
            {
                Rectangle s = Screen.FromHandle(h).Bounds;
                r = new Rectangle(s.Left + s.Width / 2 - 24, s.Bottom - 60, 48, 48);
            }
            return r;
        }

        private static void Keep(IntPtr h, Snap s)
        {
            Forget(h);
            _snaps[h] = s; _order.Add(h);
            while (_order.Count > 10) Forget(_order[0]);   // banyak jendela diminimalkan: yang tanpa tangkapan terbuka tanpa animasi
        }

        // Buang tangkapan milik jendela yang sudah ditutup.
        public static void Prune()
        {
            for (int i = _order.Count - 1; i >= 0; i--) if (!Native.IsWindow(_order[i])) Forget(_order[i]);
        }

        public static void Forget(IntPtr h)
        {
            Snap s;
            if (_snaps.TryGetValue(h, out s)) { if (s.Img != null) s.Img.Dispose(); _snaps.Remove(h); }
            _order.Remove(h);
        }

        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);

        // Minimize tanpa membiarkan Windows memilih jendela aktif berikutnya (sering taskbar,
        // yang membuat taskbar sembunyi-otomatis ikut muncul). Kita pilih sendiri jendela aplikasi berikutnya.
        public static void MinimizeQuiet(IntPtr h)
        {
            IntPtr next = NextAppWindow(h);
            HoldTaskbar();
            ShowWindowAsync(h, 7 /* SW_SHOWMINNOACTIVE */);
            SetForegroundWindow(next != IntPtr.Zero ? next : GetShellWindow());
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        private static System.Windows.Forms.Timer _tbTimer;
        private static readonly List<IntPtr> _tbHidden = new List<IntPtr>();

        // Windows memunculkan taskbar sembunyi-otomatis setiap kali jendela di-minimize.
        // Bila taskbar memang sembunyi otomatis, sembunyikan sebentar lalu kembalikan.
        private static void HoldTaskbar()
        {
            try
            {
                if (!AppBar.TaskbarAutoHide) return;
                foreach (string cls in new string[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
                    for (IntPtr w = FindWindowEx(IntPtr.Zero, IntPtr.Zero, cls, null); w != IntPtr.Zero; w = FindWindowEx(IntPtr.Zero, w, cls, null))
                        if (Native.IsWindowVisible(w)) { Native.ShowWindow(w, 0 /* SW_HIDE */); _tbHidden.Add(w); }
                if (_tbTimer == null)
                {
                    _tbTimer = new System.Windows.Forms.Timer();
                    _tbTimer.Interval = 700;
                    _tbTimer.Tick += delegate { _tbTimer.Stop(); ReleaseTaskbar(); };
                }
                _tbTimer.Stop(); _tbTimer.Start();
            }
            catch (Exception ex) { Log.Write("taskbar hold: " + ex.Message); }
        }

        public static void ReleaseTaskbar()
        {
            foreach (IntPtr w in _tbHidden) if (Native.IsWindow(w)) Native.ShowWindow(w, 4 /* SW_SHOWNOACTIVATE */);
            _tbHidden.Clear();
        }

        private static IntPtr NextAppWindow(IntPtr h)
        {
            uint me = (uint)Process.GetCurrentProcess().Id;
            int guard = 0;
            for (IntPtr w = GetWindow(h, 2 /* GW_HWNDNEXT */); w != IntPtr.Zero && guard < 500; w = GetWindow(w, 2), guard++)
            {
                if (!Native.IsWindowVisible(w) || Native.IsIconic(w)) continue;
                if (Native.GetWindow(w, Native.GW_OWNER) != IntPtr.Zero) continue;
                int ex = Native.GetWindowLong(w, Native.GWL_EXSTYLE);
                if ((ex & Native.WS_EX_TOOLWINDOW) != 0 || (ex & Native.WS_EX_NOACTIVATE) != 0) continue;
                int cl; if (Native.DwmGetWindowAttribute(w, 14, out cl, 4) == 0 && cl != 0) continue;
                uint pid; Native.GetWindowThreadProcessId(w, out pid);
                if (pid == me) continue;
                string c = Native.ClassOf(w);
                if (c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "Progman" || c == "WorkerW") continue;
                Native.RECT r; if (!Native.GetWindowRect(w, out r) || r.Right - r.Left < 50 || r.Bottom - r.Top < 50) continue;
                return w;
            }
            return IntPtr.Zero;
        }

        // ---------- aksi ----------
        public static void Minimize(IntPtr h)
        {
            if (!Enabled || !Native.IsWindow(h)) { MinimizeQuiet(h); return; }
            Rectangle f = Frame(h);
            Stopwatch dsw = Stopwatch.StartNew();
            Bitmap img = Capture(h, f, 1f);
            if (Environment.GetEnvironmentVariable("LIQUIDMAC_DEBUG") == "1" || System.IO.File.Exists(System.IO.Path.Combine(Log.Dir, "debug"))) Log.Write("anim min frame=" + f + " img=" + (img != null) + " enabled=" + Enabled + " capture_ms=" + dsw.ElapsedMilliseconds);
            if (img == null) { MinimizeQuiet(h); return; }
            Rectangle to = TargetFor(h, f);
            Keep(h, new Snap { Img = img, Frame = f });
            AnimForm a = new AnimForm(img, f, to, PocketStyle ? 660 : 480, AnimForm.Mode.Minimize, null);
            a.Start();
            MinimizeQuiet(h);
        }

        public static void Restore(IntPtr h, Rectangle from)
        {
            Snap s;
            if (!Enabled || !Native.IsIconic(h) || !_snaps.TryGetValue(h, out s)) { Shell.Activate(h); return; }
            _snaps.Remove(h); _order.Remove(h);
            if (from.IsEmpty) from = TargetFor(h, s.Frame);
            Bitmap img = s.Img;
            AnimForm a = new AnimForm(img, from, s.Frame, PocketStyle ? 580 : 440, AnimForm.Mode.Restore, delegate
            {
                Shell.Activate(h);
            });
            a.Target = h;
            a.Start();
        }

        public static void Zoom(IntPtr h)
        {
            bool toMax = !Native.IsZoomed(h);
            if (!Enabled) { ShowWindowAsync(h, toMax ? 3 : 9); return; }
            Rectangle f = Frame(h);
            Bitmap img = Capture(h, f, 1f);
            if (img == null) { ShowWindowAsync(h, toMax ? 3 : 9); return; }
            // Ukuran akhir dihitung dulu. Jendela asli baru diubah setelah animasi selesai membesar/mengecil:
            // kalau diubah di awal, jendela besar langsung tampak di balik animasi lalu gambar lama memudar
            // di atas isi baru (teks dobel), terlihat seperti "refresh".
            Rectangle to = ZoomTarget(h, f, toMax);
            if (to.IsEmpty)
            {
                AnimForm old = new AnimForm(img, f, Rectangle.Empty, 280, AnimForm.Mode.Zoom, null);
                old.Follow = h;
                old.Start();
                ShowWindowAsync(h, toMax ? 3 : 9);
                return;
            }
            AnimForm a = new AnimForm(img, f, to, 280, AnimForm.Mode.Zoom, delegate { ShowWindowAsync(h, toMax ? 3 : 9); });
            a.Target = h;
            a.Start();
        }

        [StructLayout(LayoutKind.Sequential)] private struct WINDOWPLACEMENT { public int length, flags, showCmd; public Native.POINT min, max; public Native.RECT normal; }
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);

        // Bingkai terlihat jendela setelah maximize / restore (Empty bila tidak bisa diperkirakan).
        public static Rectangle ZoomTarget(IntPtr h, Rectangle frame, bool toMax)
        {
            try
            {
                Screen scr = Screen.FromHandle(h);
                Rectangle wa = scr.WorkingArea;
                if (toMax) return Rectangle.Intersect(wa, scr.Bounds);
                WINDOWPLACEMENT wp = new WINDOWPLACEMENT(); wp.length = Marshal.SizeOf(typeof(WINDOWPLACEMENT));
                if (!GetWindowPlacement(h, ref wp)) return Rectangle.Empty;
                Native.RECT wr; if (!Native.GetWindowRect(h, out wr)) return Rectangle.Empty;
                // posisi normal memakai koordinat area kerja; border tak terlihat diukur dari jendela yang sedang maximize
                int bl = Math.Max(0, frame.Left - wr.Left), br = Math.Max(0, wr.Right - frame.Right), bb = Math.Max(0, wr.Bottom - frame.Bottom);
                Rectangle n = Rectangle.FromLTRB(wp.normal.Left + wa.Left - scr.Bounds.Left + scr.Bounds.Left, wp.normal.Top + wa.Top - scr.Bounds.Top + scr.Bounds.Top, wp.normal.Right + wa.Left, wp.normal.Bottom + wa.Top);
                n = Rectangle.FromLTRB(n.Left + bl, n.Top, n.Right - br, n.Bottom - bb);
                n.Intersect(scr.Bounds);
                return n.Width > 100 && n.Height > 60 ? n : Rectangle.Empty;
            }
            catch { return Rectangle.Empty; }
        }
    }

    // Jendela berlapis untuk animasi. Digambar per baris ke DIB 32-bit dengan alfa per piksel,
    // tepi kiri/kanan corong diberi alfa pecahan (anti-alias) agar lengkungannya halus.
    internal sealed class AnimForm : Form
    {
        public enum Mode { Minimize, Restore, Zoom }
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
        private readonly Bitmap _img;
        private Rectangle _from, _to;
        private readonly int _ms;
        private readonly Mode _mode;
        private readonly Action _done;
        private readonly Stopwatch _sw = new Stopwatch();
        private readonly System.Windows.Forms.Timer _t = new System.Windows.Forms.Timer();
        private bool _finished; private int _frames;
        public IntPtr Follow;
        public IntPtr Target;   // Restore: jendela asli yang dibuka
        private long _readyAt = -1;
        private long _pfLast; private double _pfSum, _pfMax, _pfGap;
        public static readonly bool PerfLog = System.IO.File.Exists(System.IO.Path.Combine(Log.Dir, "perf"));
        private bool _mismatch;

        private Rectangle _win, _icon, _union;
        private IntPtr _srcDc, _srcBmp, _srcOld, _workDc, _workBmp, _workOld, _bits;
        private int _stride, _imgW, _imgH;

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, int usage, out IntPtr bits, IntPtr sec, int off);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("ntdll.dll")] private static extern IntPtr memset(IntPtr dst, int c, UIntPtr n);

        private bool Genie { get { return _mode != Mode.Zoom; } }
        private readonly bool _pocket;
        private readonly bool _jelly, _fold, _matrix;
        private Bitmap _small, _gbmp;
        private Graphics _g;
        private string _promoDir, _promoPrefix;
        private int _promoFrame;
        private System.Text.StringBuilder _promoMeta;
        private IntPtr _prev;            // frame sebelumnya untuk motion blur
        private readonly bool _blur = false;   // motion blur dimatikan: memperlambat frame & membuat traffic light glitch

        // Motion blur: frame baru ditumpuk di atas jejak frame sebelumnya yang memudar 50%.
        private unsafe void MotionBlur()
        {
            if (!_blur) return;
            int n = _union.Width * _union.Height;
            if (_prev == IntPtr.Zero) { _prev = Marshal.AllocHGlobal(n * 4); memset(_prev, 0, (UIntPtr)(uint)(n * 4)); }
            uint* c = (uint*)_bits, p = (uint*)_prev;
            // Jejak (piksel bayangan frame lalu) bisa jatuh di luar area yang digambar frame ini. Area itu harus ikut
            // dibersihkan & dikirim frame berikutnya; kalau tidak, sisa jejak membeku di layar (garis/lengkung sisa di akhir animasi).
            int W = _union.Width, gx0 = int.MaxValue, gy0 = int.MaxValue, gx1 = -1, gy1 = -1;
            for (int i = 0, gy = 0, gx = 0; i < n; i++, gx++)
            {
                if (gx == W) { gx = 0; gy++; }
                uint a = c[i], b = p[i];
                if ((a | b) != 0) { if (gx < gx0) gx0 = gx; if (gx > gx1) gx1 = gx; if (gy < gy0) gy0 = gy; gy1 = gy; }
                if (b != 0)
                {
                    uint inv = 255 - (a >> 24);
                    if (inv != 0)
                    {
                        uint f = inv * 118;   // ~0.46 x sisa transparansi
                        uint A = (a >> 24) + (((b >> 24) * f) >> 16), R = ((a >> 16) & 0xFF) + ((((b >> 16) & 0xFF) * f) >> 16);
                        uint G = ((a >> 8) & 0xFF) + ((((b >> 8) & 0xFF) * f) >> 16), B = (a & 0xFF) + (((b & 0xFF) * f) >> 16);
                        a = (Math.Min(255u, A) << 24) | (Math.Min(255u, R) << 16) | (Math.Min(255u, G) << 8) | Math.Min(255u, B);
                        c[i] = a;
                    }
                }
                p[i] = a;
            }
            if (gx1 >= 0) Grow(gx0, gy0, gx1 + 1, gy1 + 1);
        }

        public AnimForm(Bitmap img, Rectangle from, Rectangle to, int ms, Mode mode, Action done)
        {
            _img = img; _from = from; _to = to; _ms = ms; _mode = mode; _done = done;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Rectangle scr = Screen.FromRectangle(from).Bounds;
            if (mode == Mode.Minimize) { _win = from; _icon = to; }
            else if (mode == Mode.Restore) { _win = to; _icon = from; }
            _pocket = Genie && WinAnim.PocketStyle;
            _union = Genie ? Rectangle.Union(_win, _icon) : scr;
            if (Genie && !_pocket) { Rectangle sw = _win; sw.Inflate(ShadowR, ShadowR); sw.Offset(0, ShadowDy); _union = Rectangle.Union(_union, sw); }
            if (Genie && !_pocket) { string mst = WinAnim.MinStyle; _jelly = mst == "jeli"; _fold = mst == "lipat"; _matrix = mst == "matrix"; }
            if (_matrix) _ms = (int)(_ms * 1.4);   // Kode Matriks diperlambat agar terurai lebih halus
            if (_jelly)
            {
                Rectangle ir = _icon; ir.Inflate(_icon.Width / 2 + 4, _icon.Height / 2 + 4); _union = Rectangle.Union(_union, ir);   // pantulan
                Rectangle up = _win; up.Inflate(_win.Width / 8, 0); up.Y -= (int)(_win.Height * 0.15); _union = Rectangle.Union(_union, up);   // lengkung lompatan
            }
            _union.Inflate(2, 2);
            if (_pocket)
            {
                _union = scr;   // jendela berputar bebas di seluruh layar
            }
            _t.Interval = UseVsync ? 40 : 10;   // dengan pacu layar, timer hanya penjaga bila DWM tidak memberi sinyal
            _t.Tick += delegate { Step(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | 0x20 /* TRANSPARENT */;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        private const double HoldMs = 90, FadeMs = 140;
        private long _doneAt;
        private static AnimForm _holding;   // animasi buka yang sedang memudar; dihentikan bila animasi baru mulai

        public static bool RaiseDock = true;

        // Saat laptop sibuk (mis. render video), thread UI biasa kalah giliran dan frame genie tersendat.
        // Selama animasi berjalan prioritasnya dinaikkan, lalu dikembalikan.
        private static ThreadPriority _prioOld; private static bool _boosted;
        private static void Boost(bool on)
        {
            if (NoBoost) return;
            try
            {
                if (on && !_boosted) { _prioOld = Thread.CurrentThread.Priority; Thread.CurrentThread.Priority = ThreadPriority.Highest; _boosted = true; }
                else if (!on && _boosted) { Thread.CurrentThread.Priority = _prioOld; _boosted = false; }
            }
            catch { }
        }
        // Selama animasi berjalan, tangkapan layar di area jendela berisi gambar animasi, bukan jendela aslinya.
        private static int _active;
        private bool _counted;
        public static bool TestBusy;
        public static bool Busy { get { return _active > 0 || TestBusy; } }

        public void Start()
        {
            if (_holding != null && _holding != this) { AnimForm old = _holding; _holding = null; if (!old.IsDisposed) old.Finish(); }
            _active++; _counted = true;
            Boost(true);
            Setup();
            Bounds = _union;
            if (Settings.Get("WindowAnimSound", true)) AnimSound.Play(_mode == Mode.Minimize ? AnimSound.Suck : _mode == Mode.Restore ? AnimSound.Pop : null);
            // Urutan lapisan diatur SEBELUM jendela tampil: tidak ada satu frame pun jendela animasi menutupi notch/bilah atas.
            // genie: tepat di bawah Dock (tersedot ke belakang ikon); lainnya: puncak topmost, lalu notch & bilah dinaikkan di atasnya.
            // 1) tampil dulu dalam keadaan KOSONG (jendela berlapis tanpa isi = tak terlihat)
            ShowWindow(Handle, 8 /* SW_SHOWNA */);
            // 2) atur lapisan: genie tepat di bawah Dock (tersedot ke balik ikon); lainnya di bawah bilah & notch
            IntPtr after = (Genie && !_pocket && WinAnim.DockHwnd != IntPtr.Zero) ? WinAnim.DockHwnd : new IntPtr(-1);
            // Dock bisa tenggelam di bawah jendela aplikasi; naikkan dulu supaya animasi yang menempel di bawahnya tidak tertutup aplikasi.
            if (after == WinAnim.DockHwnd && RaiseDock) SetWindowPos(WinAnim.DockHwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            SetWindowPos(Handle, after, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            // bilah dulu, notch TERAKHIR: notch selalu di lapisan paling atas
            foreach (IntPtr k in WinAnim.KeepAbove) if (k != IntPtr.Zero) SetWindowPos(k, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            // 3) baru gambar frame pertama
            _sw.Start();
            Step();
            _t.Start();
            if (UseVsync) StartPacer();
        }

        // Pacu frame mengikuti refresh layar (DwmFlush di thread sendiri), jadi tidak tertahan resolusi timer Windows.
        // Animasi berbasis waktu, jadi durasinya tetap sama berapa pun FPS-nya.
        public static bool UseVsync = true;
        public int Frames { get { return _frames; } }
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
        private volatile bool _pacing;
        private int _queued;

        private void StartPacer()
        {
            _pacing = true;
            Thread th = new Thread(delegate ()
            {
                Stopwatch s = new Stopwatch();
                while (_pacing)
                {
                    s.Restart();
                    int hr = DwmFlush();
                    if (!_pacing) break;
                    if (hr != 0 || s.ElapsedMilliseconds < 2) Thread.Sleep(4);   // DWM sedang tidak menyusun frame
                    if (Interlocked.CompareExchange(ref _queued, 1, 0) != 0) continue;   // frame sebelumnya belum selesai
                    try { BeginInvoke((MethodInvoker)delegate { _queued = 0; Step(); }); }
                    catch { break; }
                }
            });
            th.IsBackground = true; th.Priority = ThreadPriority.AboveNormal;
            th.Start();
        }

        internal static double PerfSetup; internal static string PerfSeg = "";
        internal string PerfDump;   // uji: simpan frame tertentu dari jalur tampil sungguhan (tanpa Clear penuh)
        internal void PerfRun(int n, Action<int, double> report)
        {
            Stopwatch ss = Stopwatch.StartNew();
            Setup();
            PerfSetup = ss.Elapsed.TotalMilliseconds;
            for (int i = 0; i <= n; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                Draw(Math.Min(1.0, i / (double)n));
                report(i, sw.Elapsed.TotalMilliseconds);
                if (PerfDump != null && i % 5 == 0)
                    using (Bitmap fb = new Bitmap(_union.Width, _union.Height, _stride, PixelFormat.Format32bppPArgb, _bits))
                        fb.Save(System.IO.Path.Combine(PerfDump, "pd_" + i.ToString("0000") + ".png"), ImageFormat.Png);
            }
            Finish();
        }

        // Render offline untuk video promo: frame disimpan sebagai PNG (alfa premultiplied).
        public void PromoRender(string dir, string prefix, int fps)
        {
            _promoDir = dir; _promoPrefix = prefix; _promoMeta = new System.Text.StringBuilder();
            _promoMeta.AppendLine("union " + _union.X + " " + _union.Y + " " + _union.Width + " " + _union.Height);
            Setup();
            int n = Math.Max(2, (int)Math.Ceiling(_ms / 1000.0 * fps));
            for (int i = 0; i <= n; i++) Draw(Math.Min(1.0, i / (double)n));
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, prefix + ".txt"), _promoMeta.ToString());
            Finish();
        }

        private void Setup()
        {
            if (Genie && !_pocket && _shadow == null) BuildShadow();
            Stopwatch tsw = Stopwatch.StartNew(); PerfSeg = "";
            if (_matrix && _winBuf == IntPtr.Zero) { try { MatrixBufferFromImage(); } catch (Exception ex) { Log.Write("matrix salin: " + ex.Message); } }
            PerfSeg += " salin " + tsw.ElapsedMilliseconds; tsw.Restart();
            if (_matrix && _atlas == null) MatrixSetup();   // sebelum jam animasi berjalan
            PerfSeg += " msetup " + tsw.ElapsedMilliseconds; tsw.Restart();
            IntPtr scr = GetDC(IntPtr.Zero);
            _imgW = _img.Width; _imgH = _img.Height;   // setelah ini gambar asli tidak dipakai lagi (aman bila dibuang)
            if (!(_matrix && _winBuf != IntPtr.Zero))   // Kode Matriks dengan buffer langsung tidak butuh bitmap GDI
            {
                _srcDc = CreateCompatibleDC(scr);
                _srcBmp = _img.GetHbitmap(Color.Black);
                _srcOld = SelectObject(_srcDc, _srcBmp);
            }
            PerfSeg += " hbitmap " + tsw.ElapsedMilliseconds; tsw.Restart();
            BITMAPINFOHEADER bi = new BITMAPINFOHEADER();
            bi.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)); bi.biWidth = _union.Width; bi.biHeight = -_union.Height;   // top-down
            bi.biPlanes = 1; bi.biBitCount = 32;
            _workDc = CreateCompatibleDC(scr);
            _workBmp = CreateDIBSection(scr, ref bi, 0, out _bits, IntPtr.Zero, 0);
            _workOld = SelectObject(_workDc, _workBmp);
            _stride = _union.Width * 4;
            SetStretchBltMode(_workDc, 3 /* COLORONCOLOR */);
            ReleaseDC(IntPtr.Zero, scr);
            if (_pocket || _promoDir != null)
            {
                _gbmp = new Bitmap(_union.Width, _union.Height, _stride, PixelFormat.Format32bppPArgb, _bits);
                _g = Graphics.FromImage(_gbmp);
            }
            if (_pocket)
            {
                double sc = Math.Min(1.0, 1100.0 / Math.Max(_imgW, _imgH));
                _small = new Bitmap(Math.Max(1, (int)(_imgW * sc)), Math.Max(1, (int)(_imgH * sc)), PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(_small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(_img, 0, 0, _small.Width, _small.Height); }
            }
            PerfSeg += " dib " + tsw.ElapsedMilliseconds; tsw.Restart();
            if (_matrix && _winBuf == IntPtr.Zero) { try { MatrixBuildBuffer(); } catch (Exception ex) { Log.Write("matrix buffer: " + ex.Message); } }
        }

        private static double Clamp01(double v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }
        private static double Smooth(double v) { v = Clamp01(v); return v * v * (3 - 2 * v); }
        private static double Smoother(double v) { v = Clamp01(v); return v * v * v * (v * (v * 6 - 15) + 10); }
        private static double Lerp(double a, double b, double k) { return a + (b - a) * k; }

        private void Step()
        {
            if (IsDisposed) return;
            if (_finished)
            {
                // Jendela asli sudah muncul di bawah: tahan gambar terakhir sampai aplikasi selesai menggambar, lalu pudarkan.
                long now = _sw.ElapsedMilliseconds;
                if (_mode == Mode.Restore && Target != IntPtr.Zero && _readyAt < 0)
                {
                    // Tunggu jendela asli benar-benar terbuka dan di depan. Memudar lebih awal memperlihatkan jendela lain
                    // di baliknya sehingga aplikasi tampak "refresh".
                    bool up = !Native.IsWindow(Target) || (!Native.IsIconic(Target) && Native.GetForegroundWindow() == Target);
                    if (!up && now - _doneAt < 700) return;
                    _readyAt = now;
                    Rectangle rf = Native.IsWindow(Target) ? WinAnim.Frame(Target) : _to;
                    _mismatch = Math.Abs(rf.Left - _to.Left) > 3 || Math.Abs(rf.Top - _to.Top) > 3 || Math.Abs(rf.Width - _to.Width) > 3 || Math.Abs(rf.Height - _to.Height) > 3;
                    if (System.IO.File.Exists(System.IO.Path.Combine(Log.Dir, "debug"))) Log.Write("anim restore siap: " + (now - _doneAt) + " ms, up=" + up + ", gambar=" + _to + ", jendela=" + rf);
                }
                // maximize/restore: tahan gambar akhir sampai jendela asli mencapai ukuran barunya dan selesai menggambar,
                // lalu lepas sekaligus (tanpa pudar)
                if (_mode == Mode.Zoom && Target != IntPtr.Zero)
                {
                    if (_readyAt < 0)
                    {
                        Rectangle rz = Native.IsWindow(Target) ? WinAnim.Frame(Target) : _to;
                        bool there = Math.Abs(rz.Left - _to.Left) <= 8 && Math.Abs(rz.Top - _to.Top) <= 8 && Math.Abs(rz.Right - _to.Right) <= 8 && Math.Abs(rz.Bottom - _to.Bottom) <= 8;
                        if (!there && now - _doneAt < 450) return;
                        _readyAt = now;
                        if (System.IO.File.Exists(System.IO.Path.Combine(Log.Dir, "debug")) || PerfLog) Log.Write("anim zoom siap: " + (now - _doneAt) + " ms, cocok=" + there + ", gambar=" + _to + ", jendela=" + rz);
                    }
                    if (now - _readyAt < HoldMs) return;
                    Finish(); return;
                }
                // jendela kini berbeda posisi/ukuran dari gambar lama: langsung hilangkan, jangan dipudarkan (bayangan ganda)
                if (_mismatch) { Finish(); return; }
                double e = now - (_readyAt >= 0 ? _readyAt : _doneAt);
                if (e < HoldMs) return;
                // Buka jendela asli: gambar lama dilepas seketika, TIDAK dipudarkan. Isi jendela hampir selalu sedikit beda
                // (bergeser beberapa px / halaman sudah berubah), sehingga crossfade tampak teks dobel = efek "refresh".
                if (_mode == Mode.Restore && Target != IntPtr.Zero) { Finish(); return; }
                double fade = (e - HoldMs) / FadeMs;
                if (fade >= 1) { Finish(); return; }
                Present(1 - Smooth(fade));
                return;
            }
            if (_mode == Mode.Zoom && Follow != IntPtr.Zero)
            {
                Rectangle f = WinAnim.Frame(Follow);
                if (f != _from && f.Width > 0) _to = f;
            }
            _frames++;
            double t = Math.Min(1.0, _sw.ElapsedMilliseconds / (double)_ms);
            long pf0 = _sw.ElapsedTicks;
            if (_pfLast > 0) _pfGap = Math.Max(_pfGap, (pf0 - _pfLast) * 1000.0 / Stopwatch.Frequency);
            _pfLast = pf0;
            try { Draw(t); } catch (Exception ex) { Log.Write("anim draw: " + ex.Message); t = 1; }
            double pfMs = (_sw.ElapsedTicks - pf0) * 1000.0 / Stopwatch.Frequency; _pfSum += pfMs; _pfMax = Math.Max(_pfMax, pfMs);
            if (t >= 1)
            {
                if (System.IO.File.Exists(System.IO.Path.Combine(Log.Dir, "debug")) || PerfLog) Log.Write("anim " + _mode + " selesai: " + _frames + " frame, draw rata " + (_pfSum / Math.Max(1, _frames)).ToString("0.0") + " ms, maks " + _pfMax.ToString("0.0") + " ms, jeda maks " + _pfGap.ToString("0") + " ms, union " + _union.Width + "x" + _union.Height);
                _finished = true; _doneAt = _sw.ElapsedMilliseconds;
                bool zoomHold = _mode == Mode.Zoom && Target != IntPtr.Zero;
                if (_mode == Mode.Restore || zoomHold) _holding = this;
                if (_done != null) _done();
                if (_mode != Mode.Restore && !zoomHold) Finish();
            }
        }

        // Baris yang digambar frame ini (alfa diisi setelah semua baris disalin, cukup satu GdiFlush).
        private int _nRows;
        private int[] _ry = new int[4096];
        private double[] _rl = new double[4096], _rr = new double[4096];

        // Satu baris tujuan: salin baris sumber ke [l, r).
        private void Row(int y, double l, double r, int sy)
        {
            int yy = y - _union.Top;
            if (yy < 0 || yy >= _union.Height || r - l < 0.5 || _nRows >= _ry.Length) return;
            int x0 = (int)Math.Floor(l), x1 = (int)Math.Ceiling(r);
            if (Math.Min(_union.Width, x1 - _union.Left) <= Math.Max(0, x0 - _union.Left)) return;
            StretchBlt(_workDc, x0 - _union.Left, yy, x1 - x0, 1, _srcDc, 0, sy, _imgW, 1, 0x00CC0020);
            _ry[_nRows] = yy; _rl[_nRows] = l; _rr[_nRows] = r; _nRows++;
            Grow(Math.Max(0, x0 - _union.Left), yy, Math.Min(_union.Width, x1 - _union.Left), yy + 1);
        }

        // Isi alfa semua baris; tepi diberi alfa pecahan (anti-alias).
        private unsafe void FillAlpha()
        {
            GdiFlush();
            for (int i = 0; i < _nRows; i++) AlphaRow(_ry[i], _rl[i], _rr[i]);
            _nRows = 0;
        }

        private unsafe void AlphaRow(int yy, double l, double r)
        {
            int x0 = (int)Math.Floor(l), x1 = (int)Math.Ceiling(r);
            int dx0 = Math.Max(0, x0 - _union.Left), dx1 = Math.Min(_union.Width, x1 - _union.Left);
            uint* p = (uint*)((byte*)_bits + yy * _stride);
            for (int x = dx0; x < dx1; x++) p[x] |= 0xFF000000;
            double covL = 1 - (l - x0), covR = 1 - (x1 - r);
            int ix0 = x0 - _union.Left, ix1 = x1 - 1 - _union.Left;
            if (ix0 >= 0 && ix0 < _union.Width) Scale(p + ix0, ix0 == ix1 ? covL * covR : covL);
            if (ix1 != ix0 && ix1 >= 0 && ix1 < _union.Width) Scale(p + ix1, covR);
        }

        private static unsafe void Scale(uint* px, double a)
        {
            if (a >= 0.999) return;
            uint c = *px; double k = Math.Max(0, a);
            uint A = (uint)((c >> 24) * k), R = (uint)(((c >> 16) & 0xFF) * k), G = (uint)(((c >> 8) & 0xFF) * k), B = (uint)((c & 0xFF) * k);
            *px = (A << 24) | (R << 16) | (G << 8) | B;
        }

        // Hanya area yang digambar frame sebelumnya yang dibersihkan, dan hanya area yang berubah yang dikirim ke DWM
        // (dulu seluruh kanvas seukuran layar, ~8 MB per frame, membuat frame tersendat).
        private Rectangle _box, _prevBox;   // koordinat lokal kanvas
        private bool _ulwInit, _fullDirty = true;
        private static readonly bool NoDirty = Environment.GetEnvironmentVariable("LM_NODIRTY") != null, NoBoost = Environment.GetEnvironmentVariable("LM_NOBOOST") != null;
        private void Grow(int l, int t, int r, int bt)
        {
            Rectangle a = Rectangle.FromLTRB(l, t, r, bt);
            _box = _box.IsEmpty ? a : Rectangle.Union(_box, a);
        }
        private void Clear()
        {
            if (_fullDirty || _pocket || _promoDir != null || NoDirty) { memset(_bits, 0, (UIntPtr)(uint)(_stride * _union.Height)); _prevBox = new Rectangle(0, 0, _union.Width, _union.Height); }
            else
            {
                Rectangle c = Rectangle.Intersect(_box, new Rectangle(0, 0, _union.Width, _union.Height));
                for (int y = c.Top; y < c.Bottom; y++) memset((IntPtr)((long)_bits + (long)y * _stride + c.Left * 4), 0, (UIntPtr)(uint)(c.Width * 4));
                _prevBox = c;
            }
            _fullDirty = false;
            _box = Rectangle.Empty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ULWINFO { public int cbSize; public IntPtr hdcDst; public IntPtr pptDst; public IntPtr psize; public IntPtr hdcSrc; public IntPtr pptSrc; public int crKey; public IntPtr pblend; public int dwFlags; public IntPtr prcDirty; }
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindowIndirect(IntPtr h, ref ULWINFO info);

        // ---------- bayangan jendela ----------
        private static int ShadowR { get { return Ui.P(22); } }
        private static int ShadowDy { get { return Ui.P(5); } }
        private byte[] _shadow; private int _shW, _shH;

        // Alfa bayangan hitam di luar persegi jendela: jatuh lembut dari tepi, sedikit turun ke bawah. 0 di dalam jendela.
        private void BuildShadow()
        {
            int R = ShadowR, dy = ShadowDy;
            _shW = _win.Width + 2 * R; _shH = _win.Height + 2 * R + dy;
            _shadow = new byte[_shW * _shH];
            double sig = R * 0.45;
            for (int y = 0; y < _shH; y++)
            {
                double py = y - R + 0.5;                                  // relatif ke tepi atas jendela
                double qy = Math.Max(Math.Max(dy - py, py - (_win.Height + dy)), 0);   // jarak ke persegi bayangan (bergeser dy)
                bool inRows = py >= 0 && py < _win.Height;
                for (int x = 0; x < _shW; x++)
                {
                    double px = x - R + 0.5;
                    if (inRows && px >= 0 && px < _win.Width) { x = R + _win.Width - 1; continue; }   // di dalam jendela: tertutup gambar
                    double qx = Math.Max(Math.Max(-px, px - _win.Width), 0);
                    double d = Math.Sqrt(qx * qx + qy * qy);
                    if (d > R) continue;
                    double a = 0.30 * Math.Exp(-(d * d) / (2 * sig * sig)) + 0.10 * Math.Exp(-d / 2.0);
                    _shadow[y * _shW + x] = (byte)Math.Min(255, a * 255);
                }
            }
        }

        private unsafe void DrawShadow(double k)
        {
            if (_shadow == null) BuildShadow();
            int ox = _win.Left - ShadowR - _union.Left, oy = _win.Top - ShadowR - _union.Top;
            Grow(Math.Max(0, ox), Math.Max(0, oy), Math.Min(_union.Width, ox + _shW), Math.Min(_union.Height, oy + _shH));
            int ka = (int)(k * 256);
            for (int y = 0; y < _shH; y++)
            {
                int yy = oy + y;
                if (yy < 0 || yy >= _union.Height) continue;
                uint* row = (uint*)((byte*)_bits + yy * _stride);
                int baseI = y * _shW;
                for (int x = 0; x < _shW; x++)
                {
                    int a = _shadow[baseI + x];
                    if (a == 0) continue;
                    int xx = ox + x;
                    if (xx < 0 || xx >= _union.Width) continue;
                    row[xx] = (uint)((a * ka) >> 8) << 24;   // hitam premultiplied
                }
            }
        }

        // ---------- Kantong Ajaib ----------
        private void DrawPocket(double t)
        {
            double p = _mode == Mode.Minimize ? t : 1 - t;
            Rectangle S = _win, T = _icon;
            float ox = _union.Left, oy = _union.Top;
            float ix = T.X + T.Width / 2f - ox, iy = T.Y + T.Height * 0.30f - oy;
            double open = p < 0.16 ? Smooth(p / 0.16) : p > 0.88 ? 1 - Smooth((p - 0.88) / 0.12) : 1;
            float pop = (float)(open < 1 ? open * (1 + 0.25 * Math.Sin(open * Math.PI)) : 1);   // muncul sedikit memantul
            float pw = T.Width * 1.18f * (0.75f + 0.25f * pop), mh = T.Height * 0.34f * pop, bh = T.Height * 0.66f * (0.75f + 0.25f * pop);   // kecil, menempel di ikon
            Graphics g = _g;
            g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.Bilinear; g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
            g.ResetTransform(); g.ResetClip();
            int pa = (int)(255 * Math.Min(1, open * 1.4));
            RectangleF mouth = new RectangleF(ix - pw * 0.43f, iy - mh / 2f, pw * 0.86f, Math.Max(1, mh));
            if (open > 0.01)
            {
                // bayangan & mulut kantong (bagian dalam gelap)
                using (GraphicsPath mp = new GraphicsPath())
                {
                    mp.AddEllipse(mouth);
                    using (PathGradientBrush mb = new PathGradientBrush(mp)) { mb.CenterColor = Color.FromArgb(pa, 6, 4, 14); mb.SurroundColors = new Color[] { Color.FromArgb(pa, 46, 38, 70) }; g.FillPath(mb, mp); }
                }
            }
            // jendela berputar spiral masuk ke mulut kantong
            double q = Smoother(Clamp01((p - 0.06) / 0.84));
            float sc = (float)Lerp(1, 0.03, Math.Pow(q, 0.55));
            float sx = S.X + S.Width / 2f - ox, sy = S.Y + S.Height / 2f - oy;
            double vx = sx - ix, vy = sy - iy, ang = q * Math.PI * 0.85, rad = Math.Pow(1 - q, 1.5);
            float px = ix + (float)((vx * Math.Cos(ang) - vy * Math.Sin(ang)) * rad);
            float py = iy + (float)((vx * Math.Sin(ang) + vy * Math.Cos(ang)) * rad);
            py -= (float)(Math.Sin(q * Math.PI) * T.Height * 1.2);   // melengkung naik sebelum jatuh ke kantong
            float rot = (float)(q * q * 540);
            float wa = q > 0.9 ? (float)(1 - (q - 0.9) / 0.1) : 1f;
            if (sc > 0.002 && wa > 0.01)
            {
                if (sc < 0.3f)
                {
                    using (Region clip = new Region(new RectangleF(0, 0, _union.Width, _union.Height)))
                    {
                        clip.Exclude(new RectangleF(ix - pw * 0.45f, iy, pw * 0.9f, _union.Height));   // masuk ke dalam kantong: bagian di bawah bibir tersembunyi
                        g.Clip = clip;
                    }
                }
                g.TranslateTransform(px, py); g.RotateTransform(rot); g.ScaleTransform(sc, sc);
                RectangleF dst = new RectangleF(-S.Width / 2f, -S.Height / 2f, S.Width, S.Height);
                if (wa >= 0.99f) g.DrawImage(_small, dst);
                else using (ImageAttributes ia = new ImageAttributes())
                    {
                        ColorMatrix cm = new ColorMatrix(); cm.Matrix33 = wa; ia.SetColorMatrix(cm);
                        g.DrawImage(_small, new PointF[] { new PointF(dst.Left, dst.Top), new PointF(dst.Right, dst.Top), new PointF(dst.Left, dst.Bottom) }, new RectangleF(0, 0, _small.Width, _small.Height), GraphicsUnit.Pixel, ia);
                    }
                g.ResetTransform(); g.ResetClip();
            }
            if (open > 0.01)
            {
                // badan kantong putih di depan (setengah elips), bibir = setengah bawah mulut
                using (GraphicsPath body = new GraphicsPath())
                {
                    body.AddArc(mouth, 180, -180);
                    body.AddArc(new RectangleF(ix - pw / 2f, iy - bh, pw, bh * 2), 0, 180);
                    body.CloseFigure();
                    using (LinearGradientBrush bb = new LinearGradientBrush(new RectangleF(ix - pw / 2f, iy - 1, pw, bh + 2), Color.FromArgb(pa * 235 / 255, 255, 255, 255), Color.FromArgb(pa * 215 / 255, 220, 224, 236), 90f)) g.FillPath(bb, body);
                    using (Pen bp = new Pen(Color.FromArgb(pa * 70 / 255, 30, 30, 50), 1f)) g.DrawPath(bp, body);
                    // jahitan kantong
                    using (Pen st = new Pen(Color.FromArgb(pa * 110 / 255, 120, 125, 145), Math.Max(1f, T.Width / 45f)))
                    {
                        st.DashPattern = new float[] { 3f, 2.2f };
                        RectangleF inner = new RectangleF(ix - pw * 0.40f, iy - bh * 0.80f, pw * 0.80f, bh * 1.60f);
                        g.DrawArc(st, inner, 20, 140);
                    }
                }
                using (Pen lip = new Pen(Color.FromArgb(pa * 120 / 255, 255, 255, 255), Math.Max(1f, T.Width / 50f))) g.DrawArc(lip, mouth, 200, 140);
            }
            g.Flush();
        }

        // ---------- gaya Jeli & Lipat Kertas ----------
        private void RoundRows(double cx, double cy, double w, double h, double rc, double lean, double wob, double wph)
        {
            double top = cy - h / 2, bottom = cy + h / 2;
            rc = Math.Min(rc, Math.Min(w, h) / 2);
            int y0 = (int)Math.Floor(top), y1 = (int)Math.Ceiling(bottom);
            for (int y = y0; y < y1; y++)
            {
                double ym = y + 0.5, u = (ym - top) / Math.Max(1.0, h);
                double d = Math.Min(ym - top, bottom - ym), hw = w / 2;
                if (d < rc) { double q = rc - d; hw = w / 2 - rc + Math.Sqrt(Math.Max(0, rc * rc - q * q)); }
                hw *= 1 + wob * Math.Sin(u * Math.PI * 2.6 - wph);
                double c = cx + lean * (0.5 - u) * w;
                int sy = (int)Math.Min(_imgH - 1, Math.Max(0, u * _imgH));
                Row(y, c - hw, c + hw, sy);
            }
        }

        // Jeli: melompat melengkung ke ikon sambil bergoyang kenyal, lalu memantul saat mendarat.
        private void DrawJelly(double p)
        {
            Rectangle S = _win, T = _icon;
            double scx = S.Left + S.Width / 2.0, scy = S.Top + S.Height / 2.0, icx = T.Left + T.Width / 2.0, icy = T.Top + T.Height / 2.0;
            double m = Clamp01(p / 0.8), t = m * m * (3 - 2 * m);
            double ccx = Lerp(scx, icx, 0.35), ccy = Math.Min(scy, icy) - S.Height * 0.2;
            double cx = (1 - t) * (1 - t) * scx + 2 * (1 - t) * t * ccx + t * t * icx;
            double cy = (1 - t) * (1 - t) * scy + 2 * (1 - t) * t * ccy + t * t * icy;
            double sm = Math.Pow(Smooth(p / 0.8), 1.3);
            double iw = T.Width * 0.95, ih = T.Height * 0.95;
            double w = Lerp(S.Width, iw, sm), h = Lerp(S.Height, ih, sm);
            double sp = Math.Sin(Math.PI * m);
            h *= 1 + 0.22 * sp; w *= 1 - 0.10 * sp;                      // meregang saat melaju
            double wob = 0.07 * sp, lean = 0.3 * sp * Math.Max(-1, Math.Min(1, (icx - scx) / Math.Max(1.0, S.Width)));
            if (p > 0.8)
            {
                double q = (p - 0.8) / 0.2;
                double sq = Math.Sin(q * Math.PI * 2.5) * Math.Exp(-q * 3) * 0.35;   // pantulan kenyal
                w *= 1 + sq; h *= 1 - sq;
                cy = icy + (ih - h) / 2;                                   // menapak di dasar ikon
                wob = 0.05 * (1 - q);
            }
            double rc = Lerp(Ui.P(8), Math.Min(w, h) * 0.42, sm);
            RoundRows(cx, cy, w, h, rc, lean, wob, p * 14);
        }

        // Lipat Kertas: terlipat seperti akordeon (panel bergantian miring, bayangan lipatan), lalu meluncur ke ikon.
        private int _fN;
        private int[] _fy = new int[4096]; private double[] _fl = new double[4096], _fr = new double[4096], _fs = new double[4096];
        private void DrawFold(double p)
        {
            Rectangle S = _win, T = _icon;
            double scx = S.Left + S.Width / 2.0, scy = S.Top + S.Height / 2.0, icx = T.Left + T.Width / 2.0, icy = T.Top + T.Height / 2.0;
            const int N = 6;
            double a = Smooth(p / 0.5), th = a * 1.35, ct = Math.Cos(th), st = Math.Sin(th);
            double b = Smooth((p - 0.45) / 0.55), bm = Math.Pow(b, 1.6);
            double W = Lerp(S.Width, T.Width * 0.9, b), H = Lerp(S.Height * ct, T.Height * 0.3, b);
            double cx = Lerp(scx, icx, bm), cy = Lerp(scy, icy, bm);
            double hp = H / N, top = cy - H / 2;
            _fN = 0;
            for (int i = 0; i < N; i++)
            {
                double py0 = top + i * hp;
                int y0 = (int)Math.Floor(py0), y1 = (int)Math.Ceiling(py0 + hp);
                for (int y = y0; y < y1; y++)
                {
                    double v = Clamp01((y + 0.5 - py0) / Math.Max(0.5, hp));
                    double z = (i % 2 == 0 ? v : 1 - v) * st;               // kedalaman: 0 di lipatan dekat, 1 di lipatan jauh
                    double hw = W / 2 * (1 - 0.16 * z);
                    double shade = 1 - a * (0.12 + 0.38 * z) - (i % 2 == 1 ? 0.10 * a : 0);
                    int sy = (int)Math.Min(_imgH - 1, Math.Max(0, (i + v) / N * _imgH));
                    Row(y, cx - hw, cx + hw, sy);
                    if (_fN < _fy.Length) { _fy[_fN] = y - _union.Top; _fl[_fN] = cx - hw; _fr[_fN] = cx + hw; _fs[_fN] = shade; _fN++; }
                }
            }
        }

        private unsafe void FoldShade()
        {
            for (int i = 0; i < _fN; i++)
            {
                int yy = _fy[i]; double s = _fs[i];
                if (yy < 0 || yy >= _union.Height || s >= 0.999) continue;
                int x0 = Math.Max(0, (int)Math.Floor(_fl[i]) - _union.Left), x1 = Math.Min(_union.Width, (int)Math.Ceiling(_fr[i]) - _union.Left);
                uint* row = (uint*)((byte*)_bits + (long)yy * _stride);
                uint k = (uint)(Math.Max(0, s) * 256);
                for (int x = x0; x < x1; x++)
                {
                    uint c = row[x];
                    row[x] = (c & 0xFF000000) | ((((c >> 16) & 0xFF) * k >> 8) << 16) | ((((c >> 8) & 0xFF) * k >> 8) << 8) | ((c & 0xFF) * k >> 8);
                }
            }
            _fN = 0;
        }

        // ---------- Kode Matriks ----------
        // Jendela terurai per sel: gambar memudar lembut, sel berubah jadi karakter kode hijau yang berganti-ganti,
        // lalu melayang ke ikon Dock sambil memudar. Sel terjauh dari Dock terurai lebih dulu.
        private const double MDur = 0.45;
        private double _mp;
        private const string MChars = "0123456789ABCDEFXZ$#@%&*+=<>/\\|:;{}[]?!~^";
        private int _mcs, _mcols, _mrows;
        private double[] _mdel, _mdmin, _mdmax, _rmin, _rmax; private int[] _mhash;
        private int _gN;   // baris genie yang digambar frame ini (untuk pudar di ruang gambar sumber)
        private int[] _gy = new int[8192]; private double[] _gl = new double[8192], _gr = new double[8192], _gv = new double[8192];
        private byte[] _mmap; private int _mmw, _mmh;   // peta tunda per 2x2 piksel (0..255), dihitung sekali
        private readonly int[] _mlut = new int[256];
        private IntPtr _winBuf;                        // gambar jendela premultiplied, disalin per baris tiap frame
        private byte[] _mcr, _mcg, _mcb;   // warna rata-rata tiap sel (untuk partikel piksel gambar aplikasi)
        private byte[][] _atlas;
        private byte[][] _gdx, _gdy, _gal;
        private static int _cCs; private static byte[][] _cAtlas, _cGdx, _cGdy, _cGal;   // cache antar animasi   // per karakter x 4 fase setengah piksel: hanya piksel tidak kosong (cepat)

        private void MatrixSetup()
        {
            Rectangle S = _win;
            _mcs = Math.Max(Ui.P(14), Math.Min(Ui.P(22), (int)Math.Sqrt(S.Width * (double)S.Height / 2500.0)));
            _mcols = Math.Max(1, (S.Width + _mcs - 1) / _mcs); _mrows = Math.Max(1, (S.Height + _mcs - 1) / _mcs);
            int n = _mcols * _mrows;
            _mdel = new double[n]; _mhash = new int[n];
            double icx = _icon.Left + _icon.Width / 2.0, icy = _icon.Top + _icon.Height / 2.0, maxD = 1;
            double[] dist = new double[n];
            for (int j = 0; j < _mrows; j++)
                for (int i = 0; i < _mcols; i++)
                {
                    double cx = S.Left + (i + 0.5) * _mcs, cy = S.Top + (j + 0.5) * _mcs;
                    double d = Math.Sqrt((cx - icx) * (cx - icx) + (cy - icy) * (cy - icy));
                    dist[j * _mcols + i] = d; if (d > maxD) maxD = d;
                }
            double minD = maxD; for (int k = 0; k < n; k++) if (dist[k] < minD) minD = dist[k];
            Random rnd = new Random(S.Width * 31 + S.Height);
            for (int k = 0; k < n; k++)
            {
                double dn = (dist[k] - minD) / Math.Max(1.0, maxD - minD);
                double uu = Math.Min(1.0, ((k % _mcols) + 0.5) * _mcs / (double)S.Width), side = Math.Abs(uu - 0.5) * 2;   // 1 = tepi kiri/kanan
                _mdel[k] = Math.Max(0, Math.Min(1 - MDur, 0.06 + 0.42 * (1 - side) + 0.06 * rnd.NextDouble()));   // terurai dari samping ke tengah; buka = kebalikannya
                _mhash[k] = rnd.Next(1000);
            }
            // batas tunda tetangga 3x3: untuk melewati sel yang belum/sudah selesai memudar
            _rmin = new double[_mrows]; _rmax = new double[_mrows];
            for (int j = 0; j < _mrows; j++)
            {
                double lo = 9, hi = -9;
                for (int i = 0; i < _mcols; i++) { double d = _mdel[j * _mcols + i]; if (d < lo) lo = d; if (d > hi) hi = d; }
                _rmin[j] = lo; _rmax[j] = hi;
            }
            _mmw = Math.Max(1, (S.Width + 3) / 4); _mmh = Math.Max(1, (S.Height + 3) / 4);
            _mmap = new byte[_mmw * _mmh];
            {
                double ics0 = 1.0 / _mcs, rng = 255.0 / (1 - MDur);
                int[] ci0 = new int[_mmw], ci1 = new int[_mmw]; double[] ctx = new double[_mmw];
                for (int mx = 0; mx < _mmw; mx++)
                {
                    double gx = (mx * 4 + 2) * ics0 - 0.5;
                    int i0 = (int)Math.Floor(gx); double tx = gx - i0;
                    if (i0 < 0) { i0 = 0; tx = 0; } if (i0 >= _mcols - 1) { i0 = Math.Max(0, _mcols - 1); tx = 0; }
                    ci0[mx] = i0; ci1[mx] = Math.Min(_mcols - 1, i0 + 1); ctx[mx] = tx;
                }
                for (int my = 0; my < _mmh; my++)
                {
                    double gy = (my * 4 + 2) * ics0 - 0.5;
                    int j0 = (int)Math.Floor(gy); double ty = gy - j0;
                    if (j0 < 0) { j0 = 0; ty = 0; } if (j0 >= _mrows - 1) { j0 = Math.Max(0, _mrows - 1); ty = 0; }
                    int j1 = Math.Min(_mrows - 1, j0 + 1);
                    for (int mx = 0; mx < _mmw; mx++)
                    {
                        int i0 = ci0[mx], i1 = ci1[mx]; double tx = ctx[mx];
                        double d = (_mdel[j0 * _mcols + i0] * (1 - tx) + _mdel[j0 * _mcols + i1] * tx) * (1 - ty)
                                 + (_mdel[j1 * _mcols + i0] * (1 - tx) + _mdel[j1 * _mcols + i1] * tx) * ty;
                        _mmap[my * _mmw + mx] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(d * rng)));
                    }
                }
            }
            _mdmin = new double[n]; _mdmax = new double[n];
            for (int j = 0; j < _mrows; j++)
                for (int i = 0; i < _mcols; i++)
                {
                    double lo = 9, hi = -9;
                    for (int jj = Math.Max(0, j - 1); jj <= Math.Min(_mrows - 1, j + 1); jj++)
                        for (int ii = Math.Max(0, i - 1); ii <= Math.Min(_mcols - 1, i + 1); ii++)
                        { double d = _mdel[jj * _mcols + ii]; if (d < lo) lo = d; if (d > hi) hi = d; }
                    _mdmin[j * _mcols + i] = lo; _mdmax[j * _mcols + i] = hi;
                }
            Stopwatch msw = Stopwatch.StartNew();
            _mcr = new byte[n]; _mcg = new byte[n]; _mcb = new byte[n];
            try
            {
                if (_winBuf != IntPtr.Zero)
                {
                    unsafe
                    {
                        uint* wb = (uint*)_winBuf;
                        for (int j = 0; j < _mrows; j++)
                            for (int i = 0; i < _mcols; i++)
                            {
                                int sr = 0, sg = 0, sb = 0;
                                for (int v = 0; v < 3; v++)
                                    for (int u = 0; u < 3; u++)
                                    {
                                        int x = Math.Min(S.Width - 1, (int)((i + (u + 0.5) / 3.0) * _mcs)), y = Math.Min(S.Height - 1, (int)((j + (v + 0.5) / 3.0) * _mcs));
                                        uint c = wb[(long)y * S.Width + x];
                                        sb += (int)(c & 0xFF); sg += (int)((c >> 8) & 0xFF); sr += (int)((c >> 16) & 0xFF);
                                    }
                                int k = j * _mcols + i;
                                byte lum = (byte)((sr * 77 + sg * 150 + sb * 29) / (256 * 9));   // monokrom
                                _mcr[k] = lum; _mcg[k] = lum; _mcb[k] = lum;
                            }
                    }
                }
                else
                {
                    using (Bitmap src = new Bitmap(_img))
                    {
                        int iw = src.Width, ih = src.Height;
                        BitmapData sd = src.LockBits(new Rectangle(0, 0, iw, ih), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        unsafe
                        {
                            for (int j = 0; j < _mrows; j++)
                                for (int i = 0; i < _mcols; i++)
                                {
                                    int sr = 0, sg = 0, sb = 0, cnt = 0;
                                    for (int v = 0; v < 3; v++)
                                        for (int u = 0; u < 3; u++)
                                        {
                                            int x = (int)(((i + (u + 0.5) / 3.0) * _mcs) / S.Width * iw), y = (int)(((j + (v + 0.5) / 3.0) * _mcs) / S.Height * ih);
                                            x = Math.Max(0, Math.Min(iw - 1, x)); y = Math.Max(0, Math.Min(ih - 1, y));
                                            byte* px = (byte*)sd.Scan0 + y * sd.Stride + x * 4;
                                            sb += px[0]; sg += px[1]; sr += px[2]; cnt++;
                                        }
                                    int k = j * _mcols + i;
                                    int lum = (sr * 77 + sg * 150 + sb * 29) / (256 * cnt);
                                    _mcr[k] = (byte)lum; _mcg[k] = (byte)lum; _mcb[k] = (byte)lum;
                                }
                        }
                        src.UnlockBits(sd);
                    }
                }
            }
            catch (Exception ex) { Log.Write("matrix warna: " + ex.Message); }
            PerfSeg += " warna " + msw.ElapsedMilliseconds; msw.Restart();
            // atlas karakter: alfa 0..255 per sel
            int cs = _mcs;
            if (_cCs == cs && _cAtlas != null) { _atlas = _cAtlas; _gdx = _cGdx; _gdy = _cGdy; _gal = _cGal; return; }
            _atlas = new byte[MChars.Length][];
            using (Bitmap bm = new Bitmap(cs, cs, PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(bm))
            using (Font f = new Font("Consolas", Math.Max(6f, cs * 0.78f), FontStyle.Bold, GraphicsUnit.Pixel))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                for (int c = 0; c < MChars.Length; c++)
                {
                    g.Clear(Color.Black);
                    g.DrawString(MChars[c].ToString(), f, Brushes.White, new RectangleF(0, 0, cs, cs), sf);
                    byte[] a = new byte[cs * cs];
                    BitmapData bd = bm.LockBits(new Rectangle(0, 0, cs, cs), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    unsafe
                    {
                        for (int y = 0; y < cs; y++)
                        {
                            byte* row = (byte*)bd.Scan0 + y * bd.Stride;
                            for (int x = 0; x < cs; x++) a[y * cs + x] = row[x * 4 + 1];
                        }
                    }
                    bm.UnlockBits(bd);
                    _atlas[c] = a;
                }
            }
            PerfSeg += " atlas " + msw.ElapsedMilliseconds; msw.Restart();
            int cs1 = cs + 1, nc = MChars.Length;
            _gdx = new byte[nc * 4][]; _gdy = new byte[nc * 4][]; _gal = new byte[nc * 4][];
            List<byte> lx = new List<byte>(), ly = new List<byte>(), la = new List<byte>();
            for (int c = 0; c < nc; c++)
            {
                byte[] a = _atlas[c];
                for (int ph = 0; ph < 4; ph++)
                {
                    int wx = (ph & 1) * 128, wy = (ph >> 1) * 128;
                    lx.Clear(); ly.Clear(); la.Clear();
                    for (int y = 0; y < cs1; y++)
                        for (int x = 0; x < cs1; x++)
                        {
                            int m00 = (x < cs && y < cs) ? a[y * cs + x] : 0, m10 = (x > 0 && y < cs) ? a[y * cs + x - 1] : 0;
                            int m01 = (x < cs && y > 0) ? a[(y - 1) * cs + x] : 0, m11 = (x > 0 && y > 0) ? a[(y - 1) * cs + x - 1] : 0;
                            int m = ((m00 * (256 - wx) + m10 * wx) * (256 - wy) + (m01 * (256 - wx) + m11 * wx) * wy) >> 16;
                            if (m < 3) continue;
                            lx.Add((byte)x); ly.Add((byte)y); la.Add((byte)Math.Min(255, m));
                        }
                    _gdx[c * 4 + ph] = lx.ToArray(); _gdy[c * 4 + ph] = ly.ToArray(); _gal[c * 4 + ph] = la.ToArray();
                }
            }
            _cCs = cs; _cAtlas = _atlas; _cGdx = _gdx; _cGdy = _gdy; _cGal = _gal;
        }

        // Posisi layar titik sumber (u, v) jendela pada kemajuan genie p (rumus sama dengan baris genie di Draw).
        private void GenieMap(double p, double u, double v, out double x, out double y)
        {
            Rectangle S = _win, T = _icon;
            double A = Smooth(p / 0.55), B = Smooth((p - 0.28) / 0.72);
            double top = Lerp(S.Top, T.Top, B), bottom = Lerp(S.Bottom, T.Bottom, Smooth(p / 0.62));
            double span = Math.Max(1.0, bottom - top);
            double cs = Lerp(S.Bottom, S.Top - S.Height * 0.25, A), ce = Math.Max(cs + 1, T.Top);
            double taper = Math.Max(2, S.Height * 0.32 * A + T.Height * 0.6);
            double ym = top + v * span;
            double k = ym <= cs ? 0 : Smooth((ym - cs) / (ce - cs));
            double l = Lerp(S.Left, T.Left, k), r = Lerp(S.Right, T.Right, k);
            double c = (l + r) / 2, hw = (r - l) / 2;
            hw *= 1 - 0.9 * Smooth((ym - T.Top) / Math.Max(1.0, T.Height));
            double lead = Smooth((bottom - ym) / taper);
            hw *= Lerp(1, 0.05 + 0.95 * Math.Sqrt(lead), Math.Min(1, A * 1.6));
            x = c - hw + u * 2 * hw; y = ym;
        }

        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] private static extern void CopyMem(IntPtr dst, IntPtr src, UIntPtr n);

        // Cepat: salin gambar tangkapan langsung ke buffer bila ukurannya sama dengan jendela (kasus biasa).
        private unsafe bool MatrixBufferFromImage()
        {
            Rectangle S = _win;
            if (_img == null || _img.Width != S.Width || _img.Height != S.Height || S.Width <= 0 || S.Height <= 0) return false;
            PixelFormat pf = _img.PixelFormat;
            bool pre = pf == PixelFormat.Format32bppPArgb, argb = pf == PixelFormat.Format32bppArgb;
            if (!pre && !argb && pf != PixelFormat.Format32bppRgb) return false;
            BitmapData bd = _img.LockBits(new Rectangle(0, 0, S.Width, S.Height), ImageLockMode.ReadOnly, pf);
            try
            {
                _winBuf = Marshal.AllocHGlobal(S.Width * S.Height * 4);
                for (int y = 0; y < S.Height; y++)
                {
                    uint* src = (uint*)((byte*)bd.Scan0 + (long)y * bd.Stride), dst = (uint*)_winBuf + (long)y * S.Width;
                    if (!argb) { for (int x = 0; x < S.Width; x++) dst[x] = src[x] | 0xFF000000; continue; }   // di atas hitam, buram
                    for (int x = 0; x < S.Width; x++)
                    {
                        uint c = src[x], a = c >> 24;
                        if (a == 255) { dst[x] = c; continue; }
                        dst[x] = 0xFF000000 | ((((c >> 16) & 0xFF) * a / 255) << 16) | ((((c >> 8) & 0xFF) * a / 255) << 8) | ((c & 0xFF) * a / 255);
                    }
                }
            }
            finally { _img.UnlockBits(bd); }
            return true;
        }

        // Gambar jendela sekali ke buffer (dipanggil di Setup setelah kanvas dibuat).
        private unsafe void MatrixBuildBuffer()
        {
            Rectangle S = _win;
            int ox = S.Left - _union.Left, oy = S.Top - _union.Top;
            MatrixRows(); FillAlpha();
            _winBuf = Marshal.AllocHGlobal(S.Width * S.Height * 4);
            memset(_winBuf, 0, (UIntPtr)(uint)(S.Width * S.Height * 4));
            for (int y = 0; y < S.Height; y++)
            {
                int yy = oy + y; if (yy < 0 || yy >= _union.Height) continue;
                int x0 = Math.Max(0, ox), x1 = Math.Min(_union.Width, ox + S.Width);
                if (x1 <= x0) continue;
                CopyMem((IntPtr)((long)_winBuf + ((long)y * S.Width + (x0 - ox)) * 4), (IntPtr)((long)_bits + (long)yy * _stride + x0 * 4), (UIntPtr)(uint)((x1 - x0) * 4));
            }
            memset(_bits, 0, (UIntPtr)(uint)(_stride * _union.Height));
            _box = Rectangle.Empty; _fullDirty = true;
        }

        private int[] _cpL, _cpR;   // rentang sel jendela yang disalin frame ini, per baris sel (-1 = tidak ada)

        private void MatrixSpans(double p)
        {
            if (_cpL == null || _cpL.Length != _mrows) { _cpL = new int[_mrows]; _cpR = new int[_mrows]; }
            for (int j = 0; j < _mrows; j++)
            {
                int iL = -1, iR = -1;
                for (int i = 0; i < _mcols; i++)
                {
                    if ((p - _mdmax[j * _mcols + i]) / MDur >= 0.55) continue;   // sel (dan tetangganya) sudah habis
                    if (iL < 0) iL = i; iR = i;
                }
                _cpL[j] = iL; _cpR[j] = iR;
            }
        }

        // Bersihkan sisa frame lalu, kecuali bagian jendela yang akan langsung ditimpa salinan (hemat tulis memori).
        private void MatrixClear()
        {
            if (_fullDirty || _promoDir != null || NoDirty || _cpL == null) { Clear(); return; }
            Rectangle S = _win;
            int cs = _mcs, ox = S.Left - _union.Left, oy = S.Top - _union.Top;
            Rectangle c = Rectangle.Intersect(_box, new Rectangle(0, 0, _union.Width, _union.Height));
            for (int y = c.Top; y < c.Bottom; y++)
            {
                int sL = int.MaxValue, sR = int.MinValue;
                int j = (y - oy) / Math.Max(1, cs);
                if (y >= oy && y < oy + S.Height && j >= 0 && j < _mrows && _cpL[j] >= 0)
                { sL = Math.Max(c.Left, ox + _cpL[j] * cs); sR = Math.Min(c.Right, Math.Min(ox + S.Width, ox + (_cpR[j] + 1) * cs)); }
                long rb = (long)_bits + (long)y * _stride;
                if (sL >= sR) { memset((IntPtr)(rb + c.Left * 4), 0, (UIntPtr)(uint)(c.Width * 4)); continue; }
                if (sL > c.Left) memset((IntPtr)(rb + c.Left * 4), 0, (UIntPtr)(uint)((sL - c.Left) * 4));
                if (c.Right > sR) memset((IntPtr)(rb + sR * 4), 0, (UIntPtr)(uint)((c.Right - sR) * 4));
            }
            _prevBox = c;
            _box = Rectangle.Empty;
        }

        // Tiap frame: salin baris jendela dari buffer, hanya rentang sel yang belum habis terurai.
        private void MatrixCopy(double p)
        {
            Rectangle S = _win;
            int cs = _mcs, ox = S.Left - _union.Left, oy = S.Top - _union.Top;
            if (_cpL == null) MatrixSpans(p);
            for (int j = 0; j < _mrows; j++)
            {
                int iL = _cpL[j], iR = _cpR[j];
                if (iL < 0) continue;
                int x0 = Math.Max(0, ox + iL * cs), x1 = Math.Min(Math.Min(_union.Width, ox + S.Width), ox + (iR + 1) * cs);
                int y0 = Math.Max(0, oy + j * cs), y1 = Math.Min(Math.Min(_union.Height, oy + S.Height), oy + (j + 1) * cs);
                if (x1 <= x0 || y1 <= y0) continue;
                for (int y = y0; y < y1; y++)
                    CopyMem((IntPtr)((long)_bits + (long)y * _stride + x0 * 4), (IntPtr)((long)_winBuf + ((long)(y - oy) * S.Width + (x0 - ox)) * 4), (UIntPtr)(uint)((x1 - x0) * 4));
                Grow(x0, y0, x1, y1);
            }
        }

        private void MatrixRows()
        {
            Rectangle S = _win;
            for (int y = S.Top; y < S.Bottom; y++)
            {
                int sy = (int)Math.Min(_imgH - 1, Math.Max(0, (y + 0.5 - S.Top) / S.Height * _imgH));
                Row(y, S.Left, S.Right, sy);
            }
        }

        private unsafe void MatrixFx(double p)
        {
            if (_atlas == null) MatrixSetup();
            Rectangle S = _win;
            int W = _union.Width, H = _union.Height, cs = _mcs;
            int ox = S.Left - _union.Left, oy = S.Top - _union.Top;
            Stopwatch psw = PerfOnly ? Stopwatch.StartNew() : null;
            // 1) jendela (diam) memudar halus: tunda tiap piksel dibaca dari peta, alfa dari tabel per frame
            for (int bq = 0; bq < 256; bq++)
            {
                double sp = (p - bq / 255.0 * (1 - MDur)) / MDur;
                _mlut[bq] = sp <= 0 ? 256 : (int)((1 - Smooth(sp / 0.55)) * 256);
            }
            for (int j = 0; j < _mrows; j++)
                for (int i = 0; i < _mcols; i++)
                {
                    int ci = j * _mcols + i;
                    double sHi = (p - _mdmin[ci]) / MDur, sLo = (p - _mdmax[ci]) / MDur;
                    if (sHi <= 0) continue;
                    int x0 = Math.Max(0, ox + i * cs), x1 = Math.Min(Math.Min(W, ox + S.Width), ox + (i + 1) * cs);
                    int y0 = Math.Max(0, oy + j * cs), y1 = Math.Min(Math.Min(H, oy + S.Height), oy + (j + 1) * cs);
                    if (x1 <= x0 || y1 <= y0) continue;
                    bool gone = sLo >= 0.55;
                    if (gone && _cpL != null && _winBuf != IntPtr.Zero && (_cpL[j] < 0 || i < _cpL[j] || i > _cpR[j])) continue;   // tidak disalin: sudah kosong
                    for (int y = y0; y < y1; y++)
                    {
                        uint* row = (uint*)((byte*)_bits + (long)y * _stride);
                        if (gone) { for (int x = x0; x < x1; x++) row[x] = 0; continue; }
                        int mb = Math.Min(_mmh - 1, (y - oy) >> 2) * _mmw;
                        for (int x = x0; x < x1; x++)
                        {
                            int k = _mlut[_mmap[mb + Math.Min(_mmw - 1, (x - ox) >> 2)]];
                            if (k >= 256) continue;
                            if (k <= 0) { row[x] = 0; continue; }
                            uint c = row[x], kk = (uint)k;
                            row[x] = ((((c >> 24) * kk) >> 8) << 24) | (((((c >> 16) & 0xFF) * kk) >> 8) << 16) | (((((c >> 8) & 0xFF) * kk) >> 8) << 8) | (((c & 0xFF) * kk) >> 8);
                        }
                    }
                }
            _gN = 0;
            if (psw != null) { PerfFade = psw.Elapsed.TotalMilliseconds; psw.Restart(); }
            // 2) partikel kode & piksel tersedot ke ikon. Tiap sel melepas beberapa partikel (posisi, tunda, dan ukuran sedikit acak).
            //    Lahir tepat di titik gambar yang memudar (warna = kecerahan gambar di situ), lalu ditarik ke ikon dengan
            //    mekanisme genie (makin cepat, menyempit), menyebar lembut di tengah jalan, dan habis tepat di ikon.
            int Sub = Math.Max(1, Math.Min(3, (PerfGuard.Heavy ? 3500 : 6000) / Math.Max(1, _mcols * _mrows)));   // jendela besar / CPU berat: partikel per sel dikurangi agar tetap lancar
            int tick = (int)(p * 18);
            int gx0 = int.MaxValue, gy0 = int.MaxValue, gx1 = -1, gy1 = -1;
            for (int j = 0; j < _mrows; j++)
                for (int i = 0; i < _mcols; i++)
                {
                    int idx = j * _mcols + i;
                    if (p <= _mdel[idx]) continue;
                    for (int sub = 0; sub < Sub; sub++)
                    {
                        int h = unchecked(_mhash[idx] * 7919 + sub * 104729 + idx * 31);
                        h = (h ^ (h >> 7) ^ (h << 3)) & 0x7FFFFFFF;
                        double r1 = (h % 1000) / 1000.0, r2 = ((h / 1000) % 1000) / 1000.0, r3 = ((h >> 11) % 1000) / 1000.0, r4 = ((h >> 17) % 1000) / 1000.0;
                        double de = Math.Min(0.7, _mdel[idx] + r3 * 0.06);
                        double dur = Math.Min(MDur, 1 - de);                  // selalu habis tepat di akhir animasi
                        double s = Clamp01((p - de) / dur);
                        if (s <= 0 || s >= 1) continue;
                        double g = Smooth(s / 0.22) * (1 - Smooth((s - 0.84) / 0.16));   // memudar setelah berada di dalam ikon
                        if (g < 0.02) continue;
                        double q = Math.Pow(Math.Min(1.0, s / 0.84), 1.8);                 // tiba di ikon pada 84% umur partikel
                        double x0p = S.Left + Math.Min(S.Width, (i + r1) * cs), y0p = S.Top + Math.Min(S.Height, (j + r2) * cs);
                        double tx = _icon.Left + _icon.Width * (0.5 + (r4 - 0.5) * 0.36), ty = _icon.Top + _icon.Height * (0.5 + (r1 - 0.5) * 0.3);
                        double ex = Smooth(q / 0.6);                          // bergeser dari samping ke tengah lebih dulu
                        double ey = Math.Pow(Clamp01((q - 0.18) / 0.82), 1.6); // baru tersedot turun, makin cepat, masuk ikon dari atas
                        double px = Lerp(x0p, tx, ex), py = Lerp(y0p, ty, ey);
                        double sp = Math.Sin(Math.PI * q) * (1 - ex * 0.7);   // goyang kecil, hilang saat aliran memipih
                        px += sp * cs * 1.6 * (r4 - 0.5) * 2;
                        int lum = _mcr != null ? _mcr[idx] : 200;
                        lum = Math.Max(0, Math.Min(255, lum + (int)((r2 - 0.5) * 36)));
                        bool glyph = sub == 0 && (_mhash[idx] % 5) >= 2;
                        if (!glyph)
                        {
                            double sz = cs * (sub == 0 ? 0.5 : 0.24 + 0.2 * r3) * (1 - 0.6 * q) * (1 - 0.5 * Smooth((s - 0.84) / 0.16));
                            sz = Math.Max(1.0, sz);
                            double fx0 = px - sz / 2 - _union.Left, fy0 = py - sz / 2 - _union.Top, fx1 = fx0 + sz, fy1 = fy0 + sz;
                            int qx0 = (int)Math.Floor(fx0), qy0 = (int)Math.Floor(fy0), qx1 = (int)Math.Ceiling(fx1), qy1 = (int)Math.Ceiling(fy1);
                            int cvL = (int)((Math.Min(qx0 + 1, fx1) - fx0) * 256), cvR = (int)((fx1 - Math.Max(qx1 - 1, fx0)) * 256);
                            int g255 = (int)(g * 255);
                            for (int y = Math.Max(0, qy0); y < Math.Min(H, qy1); y++)
                            {
                                int gyv = (int)(g255 * (Math.Min(y + 1, fy1) - Math.Max(y, fy0)));
                                uint* row = (uint*)((byte*)_bits + (long)y * _stride);
                                for (int x = Math.Max(0, qx0); x < Math.Min(W, qx1); x++)
                                {
                                    int ga = x == qx0 ? (gyv * cvL) >> 8 : x == qx1 - 1 ? (gyv * cvR) >> 8 : gyv;
                                    if (ga <= 0) continue;
                                    int inv2 = 256 - ga; uint pc = (uint)((lum * ga) >> 8);
                                    uint c = row[x];
                                    uint A = (uint)((((int)(c >> 24) * inv2) >> 8) + ga);
                                    uint Rr = (uint)((((int)((c >> 16) & 0xFF) * inv2) >> 8)) + pc, G2 = (uint)((((int)((c >> 8) & 0xFF) * inv2) >> 8)) + pc, B2 = (uint)((((int)(c & 0xFF) * inv2) >> 8)) + pc;
                                    if (A > 255) A = 255; if (Rr > A) Rr = A; if (G2 > A) G2 = A; if (B2 > A) B2 = A;
                                    row[x] = (A << 24) | (Rr << 16) | (G2 << 8) | B2;
                                }
                            }
                            if (qx0 < gx0) gx0 = qx0; if (qy0 < gy0) gy0 = qy0; if (qx1 > gx1) gx1 = qx1; if (qy1 > gy1) gy1 = qy1;
                            continue;
                        }
                        double gfx = px - cs / 2.0 - _union.Left, gfy = py - cs / 2.0 - _union.Top;
                        int gx = (int)Math.Floor(gfx), gy = (int)Math.Floor(gfy);
                        int hx = (int)((gfx - gx) * 4 + 1) >> 1, hy = (int)((gfy - gy) * 4 + 1) >> 1;   // fase setengah piksel terdekat (0, 1, 2)
                        if (hx == 2) { gx++; hx = 0; } if (hy == 2) { gy++; hy = 0; }
                        if (gx >= W || gy >= H || gx + cs + 1 <= 0 || gy + cs + 1 <= 0) continue;
                        int gch = ((_mhash[idx] + tick + (_mhash[idx] & 7) * (tick / 3)) % _atlas.Length) * 4 + hx + hy * 2;
                        byte[] gdx = _gdx[gch], gdy = _gdy[gch], gal = _gal[gch];
                        double hc = Smooth(s / 0.5);                      // monokrom: mulai dari kecerahan gambar -> abu-abu terang
                        int cri = (int)Lerp(lum, 205, hc), cgi = (int)Lerp(lum, 208, hc), cbi = (int)Lerp(lum, 212, hc);
                        int gi = (int)(g * 256);
                        bool inside = gx >= 0 && gy >= 0 && gx + cs + 1 <= W && gy + cs + 1 <= H;
                        for (int e = 0; e < gal.Length; e++)
                        {
                            int xx = gx + gdx[e], yy = gy + gdy[e];
                            if (!inside && (xx < 0 || xx >= W || yy < 0 || yy >= H)) continue;
                            int al = (gal[e] * gi) >> 8; if (al <= 0) continue;
                            uint* pp = (uint*)((byte*)_bits + (long)yy * _stride) + xx;
                            uint c = *pp; int inv = 256 - al;
                            uint A = (uint)((((int)(c >> 24) * inv) >> 8) + al);
                            uint Rr = (uint)((((int)((c >> 16) & 0xFF) * inv) >> 8) + ((cri * al) >> 8));
                            uint G = (uint)((((int)((c >> 8) & 0xFF) * inv) >> 8) + ((cgi * al) >> 8));
                            uint B = (uint)((((int)(c & 0xFF) * inv) >> 8) + ((cbi * al) >> 8));
                            if (A > 255) A = 255; if (Rr > A) Rr = A; if (G > A) G = A; if (B > A) B = A;
                            *pp = (A << 24) | (Rr << 16) | (G << 8) | B;
                        }
                        if (gx < gx0) gx0 = gx; if (gy < gy0) gy0 = gy; if (gx + cs + 1 > gx1) gx1 = gx + cs + 1; if (gy + cs + 1 > gy1) gy1 = gy + cs + 1;
                    }
                }
            if (gx1 >= 0) Grow(Math.Max(0, gx0), Math.Max(0, gy0), Math.Min(W, gx1), Math.Min(H, gy1));
            if (psw != null) PerfPart = psw.Elapsed.TotalMilliseconds;
        }

        private void Draw(double t)
        {
            if (_matrix && _winBuf != IntPtr.Zero && Genie)
            {
                double pm = _mode == Mode.Minimize ? t : 1 - t;
                MatrixSpans(Smoother(pm) * 0.7 + pm * 0.3);
                MatrixClear();
            }
            else Clear();
            double alpha = 1;
            if (_pocket) { DrawPocket(t); GdiFlush(); MotionBlur(); Present(1); return; }
            if (Genie)
            {
                double p = _mode == Mode.Minimize ? t : 1 - t;
                p = Smoother(p) * 0.7 + p * 0.3;
                // bayangan jendela (seperti bayangan DWM): penuh saat genie = jendela utuh, hilang di 25% awal.
                // Tanpa ini bayangan asli Windows hilang/muncul seketika di awal minimize / akhir buka (tampak berkedip).
                double sk = _matrix ? 1 - Smooth(p / 0.45) : 1 - Smooth(p / 0.18);
                if (sk > 0.01) DrawShadow(sk);
                if (_jelly) DrawJelly(p); else if (_fold) DrawFold(p); else if (_matrix) { if (_winBuf != IntPtr.Zero) MatrixCopy(p); else MatrixRows(); }
                _mp = p;
                Rectangle S = _win, T = _icon;
                double A = Smooth(p / 0.55);                       // corong terbentuk
                double B = Smooth((p - 0.28) / 0.72);              // jendela meluncur masuk
                double top = Lerp(S.Top, T.Top, B);
                double bottom = Lerp(S.Bottom, T.Bottom, Smooth(p / 0.62));
                if (!_jelly && !_fold && !_matrix && bottom - top >= 1)
                {
                    double cs = Lerp(S.Bottom, S.Top - S.Height * 0.25, A);
                    double ce = Math.Max(cs + 1, T.Top);
                    double taper = Math.Max(2, S.Height * 0.32 * A + T.Height * 0.6);   // panjang ujung yang meruncing
                    int y0 = (int)Math.Floor(top), y1 = (int)Math.Ceiling(bottom);
                    double span = bottom - top;
                    for (int y = y0; y < y1; y++)
                    {
                        double ym = y + 0.5;
                        double k = ym <= cs ? 0 : Smooth((ym - cs) / (ce - cs));
                        double l = Lerp(S.Left, T.Left, k), r = Lerp(S.Right, T.Right, k);
                        double c = (l + r) / 2, hw = (r - l) / 2;
                        hw *= 1 - 0.9 * Smooth((ym - T.Top) / Math.Max(1.0, T.Height));                 // makin sempit di dalam ikon
                        double lead = Smooth((bottom - ym) / taper);
                        hw *= Lerp(1, 0.05 + 0.95 * Math.Sqrt(lead), Math.Min(1, A * 1.6));               // ujung depan meruncing (bukan datar)
                        int sy = (int)Math.Min(_imgH - 1, Math.Max(0, (ym - top) / span * _imgH));
                        Row(y, c - hw, c + hw, sy);
                        if (_matrix && _gN < _gy.Length) { _gy[_gN] = y - _union.Top; _gl[_gN] = c - hw; _gr[_gN] = c + hw; _gv[_gN] = (ym - top) / span; _gN++; }
                    }
                }
                alpha = _matrix ? 1 : _jelly ? (p > 0.9 ? 1 - 0.95 * Smooth((p - 0.9) / 0.1) : 1)
                      : _fold ? (p > 0.82 ? 1 - 0.95 * Smooth((p - 0.82) / 0.18) : 1)
                      : p > 0.72 ? 1 - 0.92 * Smooth((p - 0.72) / 0.28) : 1;
            }
            else
            {
                Rectangle to = _to.IsEmpty ? _from : _to;
                double k = 1 - Math.Pow(1 - t, 3);
                alpha = Target != IntPtr.Zero ? 1 : 1 - Smooth((t - 0.45) / 0.55);   // cara baru: tetap utuh, dilepas setelah jendela siap
                double x = Lerp(_from.X, to.X, k), y = Lerp(_from.Y, to.Y, k), w = Lerp(_from.Width, to.Width, k), h = Lerp(_from.Height, to.Height, k);
                int ya = (int)Math.Floor(y), yb = (int)Math.Ceiling(y + h);
                for (int yy = ya; yy < yb; yy++)
                {
                    int sy = (int)Math.Min(_imgH - 1, Math.Max(0, (yy + 0.5 - y) / h * _imgH));
                    Row(yy, x, x + w, sy);
                }
            }
            FillAlpha();
            if (_fold) FoldShade();
            if (_matrix && Genie) MatrixFx(_mp);
            if (Genie && t < 1) MotionBlur();   // frame akhir (yang ditahan) harus bersih tanpa jejak
            Present(alpha);
        }

        internal bool PerfOnly;   // uji LM_MATRIXPERF: hitung waktu gambar tanpa menampilkan
        internal static double PerfFade, PerfPart;
        private void Present(double alpha)
        {
            if (PerfOnly) return;
            if (_promoDir != null)
            {
                GdiFlush();
                string fn = _promoPrefix + "_" + _promoFrame.ToString("0000") + ".png";
                _gbmp.Save(System.IO.Path.Combine(_promoDir, fn), ImageFormat.Png);
                _promoMeta.AppendLine("f " + _promoFrame + " " + alpha.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
                _promoFrame++;
                return;
            }
            IntPtr scr = GetDC(IntPtr.Zero);
            try
            {
                Native.SIZE size = new Native.SIZE(_union.Width, _union.Height);
                Native.POINT src = new Native.POINT(0, 0);
                Native.POINT dst = new Native.POINT(_union.Left, _union.Top);
                Native.BLENDFUNCTION bf = new Native.BLENDFUNCTION();
                bf.SourceConstantAlpha = (byte)Math.Max(0, Math.Min(255, (int)(alpha * 255)));
                bf.AlphaFormat = 1;   // AC_SRC_ALPHA: alfa per piksel (premultiplied)
                Rectangle dirty = _prevBox.IsEmpty ? _box : _box.IsEmpty ? _prevBox : Rectangle.Union(_prevBox, _box);
                if (!_ulwInit || _pocket || dirty.IsEmpty || NoDirty)
                {
                    Native.UpdateLayeredWindow(Handle, scr, ref dst, ref size, _workDc, ref src, 0, ref bf, Native.ULW_ALPHA);
                    _ulwInit = true;
                }
                else
                {
                    unsafe
                    {
                        Native.RECT rc = new Native.RECT(); rc.Left = dirty.Left; rc.Top = dirty.Top; rc.Right = dirty.Right; rc.Bottom = dirty.Bottom;
                        ULWINFO u = new ULWINFO();
                        u.cbSize = Marshal.SizeOf(typeof(ULWINFO)); u.hdcDst = scr; u.pptDst = (IntPtr)(&dst); u.psize = (IntPtr)(&size);
                        u.hdcSrc = _workDc; u.pptSrc = (IntPtr)(&src); u.pblend = (IntPtr)(&bf); u.dwFlags = Native.ULW_ALPHA; u.prcDirty = (IntPtr)(&rc);
                        if (!UpdateLayeredWindowIndirect(Handle, ref u)) Native.UpdateLayeredWindow(Handle, scr, ref dst, ref size, _workDc, ref src, 0, ref bf, Native.ULW_ALPHA);
                    }
                }
            }
            finally { ReleaseDC(IntPtr.Zero, scr); }
        }

        private void Finish()
        {
            if (IsDisposed) return;
            if (_holding == this) _holding = null;
            if (_counted) { _counted = false; _active--; }
            if (_active == 0) Boost(false);
            _pacing = false;
            _t.Stop();
            if (IsHandleCreated) ShowWindow(Handle, 0 /* SW_HIDE */);
            if (_g != null) { _g.Dispose(); _g = null; }
            if (_gbmp != null) { _gbmp.Dispose(); _gbmp = null; }
            if (_prev != IntPtr.Zero) { Marshal.FreeHGlobal(_prev); _prev = IntPtr.Zero; }
            if (_winBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_winBuf); _winBuf = IntPtr.Zero; }
            if (_workDc != IntPtr.Zero) { SelectObject(_workDc, _workOld); DeleteObject(_workBmp); DeleteDC(_workDc); _workDc = IntPtr.Zero; }
            if (_srcDc != IntPtr.Zero) { SelectObject(_srcDc, _srcOld); DeleteObject(_srcBmp); DeleteDC(_srcDc); _srcDc = IntPtr.Zero; }
            if (_mode != Mode.Minimize && _img != null) _img.Dispose();
            if (_g != null) { _g.Dispose(); _g = null; }
            if (_gbmp != null) { _gbmp.Dispose(); _gbmp = null; }
            if (_small != null) { _small.Dispose(); _small = null; }
            Close(); Dispose();
            MemoryTrim.Soon();
        }
    }

    // Suara "tersedot" (minimize) dan "keluar" (buka dari Dock): disintesis, diputar dari memori.
    internal static class AnimSound
    {
        [DllImport("winmm.dll")] private static extern bool PlaySound(byte[] data, IntPtr mod, uint flags);
        private static byte[] _suck, _pop;
        public static byte[] Suck { get { if (_suck == null) _suck = Make(true); return _suck; } }
        public static byte[] Pop { get { if (_pop == null) _pop = Make(false); return _pop; } }

        public static void Play(byte[] wav)
        {
            if (wav == null) return;
            try { PlaySound(wav, IntPtr.Zero, 0x1 | 0x2 | 0x4 /* ASYNC|NODEFAULT|MEMORY */); } catch { }
        }

        // Bunyi "gelembung" lembut seperti di Dynamic Island: masuk = nada meluncur turun, keluar = naik.
        private static byte[] Make(bool suck)
        {
            const int rate = 44100;
            double dur = 0.24;
            int n = (int)(rate * dur);
            short[] smp = new short[n];
            double ph = 0;
            for (int i = 0; i < n; i++)
            {
                double t = i / (double)rate;
                double g = 1 - Math.Exp(-t / 0.045);
                double f = suck ? 560 - 260 * g : 300 + 260 * g;   // lebih rendah dari bunyi island
                ph += 2 * Math.PI * f / rate;
                double env = Math.Min(1, t / 0.012) * Math.Exp(-t / 0.065);
                double v = Math.Sin(ph) * 0.92 + Math.Sin(ph * 1.5) * 0.06;
                smp[i] = (short)(v * env * 0.055 * 32767);
            }
            using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
            using (System.IO.BinaryWriter bw = new System.IO.BinaryWriter(ms))
            {
                int bytes = n * 2;
                bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); bw.Write(36 + bytes); bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt ")); bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(rate); bw.Write(rate * 2); bw.Write((short)2); bw.Write((short)16);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("data")); bw.Write(bytes);
                foreach (short v in smp) bw.Write(v);
                bw.Flush();
                return ms.ToArray();
            }
        }

        private static double L(double a, double b, double k) { return a + (b - a) * Math.Max(0, Math.Min(1, k)); }
    }
}
