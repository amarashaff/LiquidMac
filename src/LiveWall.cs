using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LiquidMac
{
    // ============================================================
    //  WALLPAPER BERGERAK: gradasi Liquid Glass yang mengalir pelan (setting LiveWall = nama palet, kosong = mati).
    //  Digambar di jendela anak desktop (di balik ikon), jadi wallpaper asli tidak ditimpa dan kembali saat dimatikan.
    //  Warna dihitung di kisi kecil (1 titik per 8x8 piksel) lalu dihaluskan + dither ke layar penuh; CPU saja, thread sendiri
    //  berprioritas rendah agar notch/Dock tidak tersendat. Jeda saat desktop tertutup, terkunci, atau mode ringan (PerfGuard).
    //  Uji: --snapshot + LM_LIVEWALL=1 -> livewall-<palet>-<detik>.png + waktu per frame di log.
    // ============================================================
    internal static class LiveWall
    {
        private sealed class Blob { public float X, Y, R, A; public Color C; public Blob(float x, float y, float r, int a, int cr, int cg, int cb) { X = x; Y = y; R = r; A = a / 255f; C = Color.FromArgb(cr, cg, cb); } }
        private sealed class Palette
        {
            public string Key; public Color Top, Bottom; public float Vig; public Blob[] B;
            public Palette(string k, Color t, Color b, float v, params Blob[] bl) { Key = k; Top = t; Bottom = b; Vig = v; B = bl; }
        }
        private static Color Rgb(int r, int g, int b) { return Color.FromArgb(r, g, b); }

        private static readonly Palette[] Pal = new Palette[] {
            // warna & letak sama dengan Wallpaper.Generate (asli) dan GenerateSamudra
            new Palette("ungu", Rgb(22, 14, 42), Rgb(6, 6, 16), 0.50f,
                new Blob(0.20f, 0.30f, 0.55f, 210, 120, 70, 235), new Blob(0.78f, 0.24f, 0.50f, 200, 60, 140, 255), new Blob(0.55f, 0.78f, 0.60f, 200, 255, 110, 90),
                new Blob(0.88f, 0.82f, 0.45f, 175, 255, 70, 160), new Blob(0.30f, 0.88f, 0.42f, 150, 60, 230, 200)),
            new Palette("samudra", Rgb(6, 28, 52), Rgb(2, 8, 20), 0.55f,
                new Blob(0.16f, 0.22f, 0.55f, 200, 20, 110, 230), new Blob(0.72f, 0.18f, 0.48f, 190, 30, 200, 210), new Blob(0.42f, 0.70f, 0.58f, 185, 40, 90, 200),
                new Blob(0.86f, 0.84f, 0.42f, 170, 255, 180, 80), new Blob(0.12f, 0.90f, 0.40f, 150, 40, 220, 170)),
            new Palette("zamrud", Rgb(8, 34, 28), Rgb(3, 12, 12), 0.50f,
                new Blob(0.18f, 0.26f, 0.55f, 200, 18, 122, 92), new Blob(0.76f, 0.20f, 0.50f, 185, 88, 178, 128), new Blob(0.48f, 0.74f, 0.58f, 190, 16, 96, 104),
                new Blob(0.88f, 0.84f, 0.42f, 150, 196, 214, 130), new Blob(0.20f, 0.90f, 0.42f, 150, 40, 170, 150)),
            new Palette("senja", Rgb(44, 16, 40), Rgb(16, 6, 20), 0.48f,
                new Blob(0.20f, 0.24f, 0.55f, 195, 116, 48, 140), new Blob(0.78f, 0.22f, 0.50f, 190, 226, 78, 110), new Blob(0.52f, 0.78f, 0.60f, 205, 255, 134, 70),
                new Blob(0.90f, 0.82f, 0.44f, 180, 255, 190, 104), new Blob(0.14f, 0.88f, 0.42f, 165, 206, 60, 130)),
            new Palette("aurora", Rgb(6, 14, 36), Rgb(3, 6, 18), 0.50f,
                new Blob(0.22f, 0.30f, 0.50f, 185, 40, 220, 160), new Blob(0.70f, 0.20f, 0.50f, 185, 36, 160, 220), new Blob(0.50f, 0.72f, 0.56f, 185, 70, 60, 190),
                new Blob(0.88f, 0.78f, 0.42f, 165, 170, 80, 230), new Blob(0.12f, 0.88f, 0.42f, 140, 30, 120, 170)),
            new Palette("grafit", Rgb(26, 29, 36), Rgb(9, 10, 14), 0.48f,
                new Blob(0.20f, 0.26f, 0.55f, 175, 84, 94, 114), new Blob(0.78f, 0.22f, 0.50f, 165, 122, 134, 154), new Blob(0.52f, 0.76f, 0.58f, 175, 54, 62, 80),
                new Blob(0.88f, 0.84f, 0.42f, 140, 160, 160, 172), new Blob(0.16f, 0.90f, 0.42f, 140, 64, 80, 100)),
        };
        // "" = mati; urutan sama dengan tombol di Pengaturan
        public static readonly string[] Keys = new string[] { "", "ungu", "samudra", "zamrud", "senja", "aurora", "grafit" };

        public static string Current { get { return Settings.GetS("LiveWall", ""); } }
        public static bool Enabled { get { return Find(Current) != null; } }
        private static Palette Find(string k) { foreach (Palette p in Pal) if (p.Key == k) return p; return null; }

        public static void Set(string key)
        {
            Settings.SetS("LiveWall", key ?? "");
            if (Enabled) Start(); else Stop();
        }

        // ---------- penghitung gambar (tanpa jendela, dipakai juga untuk uji & layar kunci) ----------
        private sealed unsafe class Painter
        {
            public int W, H; public uint[] Px;
            private int _gw, _gh; private int[] _g;                       // kisi: 3 kanal, presisi 1/256
            private static readonly int[] Bayer = MakeBayer();

            private static int[] MakeBayer()
            {
                int[] m = new int[64];
                for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++)
                {
                    int v = 0, a = x ^ y, b = y;
                    for (int i = 0; i < 3; i++) v = (v << 2) | (((a >> i) & 1) << 1) | ((b >> i) & 1);
                    m[y * 8 + x] = v * 4;                                  // 0..252
                }
                return m;
            }

            public void Size(int w, int h)
            {
                if (w == W && h == H) return;
                W = w; H = h; _gw = (w + 7) / 8 + 1; _gh = (h + 7) / 8 + 1;
                Px = new uint[w * h]; _g = new int[_gw * _gh * 3];
            }

            public void Draw(Palette p, double t)
            {
                int n = p.B.Length;
                float asp = H / (float)W;
                float* bx = stackalloc float[n]; float* by = stackalloc float[n]; float* br = stackalloc float[n];
                for (int i = 0; i < n; i++)
                {
                    double ph = i * 1.9, s1 = 0.23 + i * 0.027, s2 = 0.19 + ((i * 3) % 5) * 0.026;   // putaran ~18-33 dtk, tidak pernah serempak
                    bx[i] = p.B[i].X + (float)((Math.Sin(t * s1 + ph) - Math.Sin(ph)) * 0.13);       // t = 0 persis sama dengan versi diam
                    by[i] = (p.B[i].Y + (float)((Math.Cos(t * s2 + ph * 1.3) - Math.Cos(ph * 1.3)) * 0.15)) * asp;
                    br[i] = 1f / (p.B[i].R * (1f + 0.10f * (float)Math.Sin(t * 0.21 + ph * 0.7)));
                }
                float warp = 0.035f * (float)Math.Min(1.0, t / 4.0);
                fixed (int* g0 = _g)
                {
                    int* g = g0;
                    for (int y = 0; y < _gh; y++)
                    {
                        float v = y * 8f / W, vn = y * 8f / H;
                        float wx = warp * (float)Math.Sin(v * 9.0 + t * 0.31);
                        for (int x = 0; x < _gw; x++)
                        {
                            float u = x * 8f / W;
                            float k = u * 0.30f + vn * 0.70f; if (k > 1) k = 1;
                            float r = p.Top.R + (p.Bottom.R - p.Top.R) * k, gg = p.Top.G + (p.Bottom.G - p.Top.G) * k, b = p.Top.B + (p.Bottom.B - p.Top.B) * k;
                            float wu = u + wx, wv = v + warp * _sin[(int)((u * 7.0 + t * 0.27) * 40.7437) & 255];
                            for (int i = 0; i < n; i++)
                            {
                                float dx = wu - bx[i], dy = wv - by[i];
                                float q = 1f - (float)Math.Sqrt(dx * dx + dy * dy) * br[i];
                                if (q <= 0) continue;
                                q = q * (0.55f + q * (1.35f - 0.90f * q));     // lereng lembut tanpa puncak runcing
                                float a = q * p.B[i].A; Color c = p.B[i].C;
                                r += (c.R - r) * a; gg += (c.G - gg) * a; b += (c.B - b) * a;
                            }
                            float ex = (u - 0.5f) * 1.43f, ey = (vn - 0.5f) * 1.43f, e = (ex * ex + ey * ey);
                            float vg = 256f * (1f - p.Vig * Math.Min(1f, e));
                            *g++ = (int)(b * vg); *g++ = (int)(gg * vg); *g++ = (int)(r * vg);
                        }
                    }
                    // perbesar 8x (bilinear bilangan bulat) + dither terurut: gradasi gelap tanpa garis pita
                    fixed (uint* px = Px) fixed (int* dz = Bayer)
                    {
                        int stride = _gw * 3;
                        int* row = stackalloc int[stride];
                        for (int y = 0; y < H; y++)
                        {
                            int gy = y >> 3, fy = y & 7; int* a = g0 + gy * stride; int* c = a + stride;
                            for (int i = 0; i < stride; i++) row[i] = a[i] * 8 + (c[i] - a[i]) * fy;      // x8
                            uint* o = px + y * W; int* d = dz + fy * 8; int left = W;
                            for (int* q = row; left > 0; q += 3, left -= 8)
                            {
                                int b = q[0] * 8, gg = q[1] * 8, r = q[2] * 8;                            // x64
                                int db = q[3] - q[0], dg = q[4] - q[1], dr = q[5] - q[2];
                                int m = left < 8 ? left : 8;
                                for (int i = 0; i < m; i++)
                                {
                                    int z = d[i] << 6;
                                    *o++ = 0xFF000000u | (uint)((r + z) >> 14) << 16 | (uint)((gg + z) >> 14) << 8 | (uint)((b + z) >> 14);
                                    b += db; gg += dg; r += dr;
                                }
                            }
                        }
                    }
                }
            }
            private static readonly float[] _sin = MakeSin();
            private static float[] MakeSin() { float[] s = new float[256]; for (int i = 0; i < 256; i++) s[i] = (float)Math.Sin(i * Math.PI * 2 / 256); return s; }

            public Bitmap ToBitmap()
            {
                Bitmap bm = new Bitmap(W, H, PixelFormat.Format32bppRgb);
                BitmapData bd = bm.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try { fixed (uint* s = Px) for (int y = 0; y < H; y++) { uint* o = (uint*)((byte*)bd.Scan0 + y * bd.Stride); for (int x = 0; x < W; x++) o[x] = s[y * W + x]; } }
                finally { bm.UnlockBits(bd); }
                return bm;
            }
        }

        // Gambar saat ini untuk layar kunci; null bila wallpaper bergerak mati.
        public static Bitmap Still()
        {
            Palette p = Find(Current); if (p == null) return null;
            Rectangle s = Screen.PrimaryScreen.Bounds;
            Painter a = new Painter(); a.Size(s.Width, s.Height); a.Draw(p, _time);
            return a.ToBitmap();
        }

        public static void Snapshot(string dir)
        {
            foreach (Palette p in Pal)
            {
                Painter a = new Painter(); a.Size(1920, 1080); a.Draw(p, 0);
                foreach (int t in new int[] { 0, 8, 16 }) { a.Draw(p, t); using (Bitmap b = a.ToBitmap()) b.Save(Path.Combine(dir, "livewall-" + p.Key + "-" + t + ".png"), ImageFormat.Png); }
                Stopwatch sw = Stopwatch.StartNew(); for (int i = 0; i < 40; i++) a.Draw(p, 20 + i * 0.05);
                Log.Write("livewall " + p.Key + ": " + (sw.Elapsed.TotalMilliseconds / 40).ToString("0.0") + " ms/frame");
            }
        }

        // ---------- jendela di balik ikon desktop ----------
        private static Thread _th; private static volatile bool _quit; private static double _time; private static volatile bool _locked;
        private static bool _hooked;

        public static void Start()
        {
            if (Program.SnapshotDir != null || (_th != null && _th.IsAlive && !_quit)) return;
            Stop();
            if (!_hooked) { _hooked = true; SystemEvents.SessionSwitch += OnSession; }
            _quit = false;
            _th = new Thread(Loop); _th.IsBackground = true; _th.Priority = ThreadPriority.BelowNormal; _th.Name = "LiveWall";
            _th.SetApartmentState(ApartmentState.STA); _th.Start();
        }

        public static void Stop()
        {
            Thread t = _th; _th = null;
            if (_hooked) { _hooked = false; SystemEvents.SessionSwitch -= OnSession; }
            if (t == null) return;
            _quit = true; try { t.Join(1500); } catch { }
        }

        private static void OnSession(object s, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _locked = true; else if (e.Reason == SessionSwitchReason.SessionUnlock) _locked = false;
        }

        private sealed class Host : NativeWindow
        {
            public Painter P = new Painter();
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0014) { m.Result = new IntPtr(1); return; }                  // WM_ERASEBKGND
                if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; }                 // WM_NCHITTEST: tembus klik
                if (m.Msg == 0x000F) { Native.RECT u; bool any = GetUpdateRect(Handle, out u, false); ValidateRect(Handle, IntPtr.Zero); if (any) Blit(u); return; } // WM_PAINT: hanya bagian yang rusak
                base.WndProc(ref m);
            }
            public void Blit()
            {
                Native.RECT all = new Native.RECT(); all.Right = P.W; all.Bottom = P.H; Blit(all);
            }
            public void Blit(Native.RECT clip)
            {
                if (Handle == IntPtr.Zero || P.Px == null) return;
                IntPtr dc = GetDC(Handle); if (dc == IntPtr.Zero) return;
                try
                {
                    if (clip.Left > 0 || clip.Top > 0 || clip.Right < P.W || clip.Bottom < P.H) IntersectClipRect(dc, clip.Left, clip.Top, clip.Right, clip.Bottom);
                    Rectangle rb = RippleArea; if (!rb.IsEmpty) ExcludeClipRect(dc, rb.Left, rb.Top, rb.Right, rb.Bottom);   // area itu digambar WallRipple
                    BITMAPINFOHEADER bi = new BITMAPINFOHEADER(); bi.biSize = 40; bi.biWidth = P.W; bi.biHeight = -P.H; bi.biPlanes = 1; bi.biBitCount = 32;
                    SetDIBitsToDevice(dc, 0, 0, (uint)P.W, (uint)P.H, 0, 0, 0, (uint)P.H, P.Px, ref bi, 0);
                }
                finally { ReleaseDC(Handle, dc); }
            }
        }

        private static void Loop()
        {
            Host w = new Host(); int tries = 0; _host = w;
            System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer(); tm.Interval = 62;
            Stopwatch clock = Stopwatch.StartNew(), cost = new Stopwatch(); double last = 0, avg = 0; long nextCheck = 0; bool pause = false; string shown = null;
            tm.Tick += delegate
            {
                try
                {
                    if (_quit) { tm.Stop(); Application.ExitThread(); return; }
                    double now = clock.Elapsed.TotalSeconds, dt = Math.Min(0.15, now - last); last = now;
                    if (clock.ElapsedMilliseconds >= nextCheck)
                    {
                        nextCheck = clock.ElapsedMilliseconds + 500;
                        if (w.Handle == IntPtr.Zero || !IsWindow(w.Handle))          // pertama kali, atau Explorer dimuat ulang
                        {
                            shown = null;
                            if (!Attach(w)) { if (++tries == 20) Log.Write("wallpaper bergerak: desktop belum siap"); return; }
                            tries = 0;
                        }
                        KeepPlace(w);
                        pause = !ForceRun && (_locked || PerfGuard.Heavy || Covered());
                        bool bat = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
                        int iv = bat || avg > 22 ? 110 : 62;                           // baterai / layar sangat besar: ~10 fps
                        if (tm.Interval != iv) tm.Interval = iv;
                    }
                    Palette p = Find(Current); if (p == null || w.Handle == IntPtr.Zero) return;
                    string sig = p.Key + w.P.W + "x" + w.P.H;
                    if (sig == shown && (pause || AnimForm.Busy)) return;             // gambar terakhir tetap tampil
                    if (!pause) _time += dt;
                    cost.Reset(); cost.Start();
                    w.P.Draw(p, _time); w.Blit(); shown = sig;
                    avg = avg * 0.9 + cost.Elapsed.TotalMilliseconds * 0.1;
                }
                catch (Exception ex) { Log.Write("wallpaper bergerak: " + ex.Message); tm.Stop(); Application.ExitThread(); }
            };
            tm.Start();
            Application.Run();
            tm.Dispose();
            _host = null;
            try { if (w.Handle != IntPtr.Zero) w.DestroyHandle(); } catch { }
        }

        private static IntPtr _def;      // SHELLDLL_DefView (ikon) bila satu induk dengan kita

        // Frame terakhir untuk riak wallpaper (WallRipple): piksel layar penuh berawal di VirtualScreen; null bila mati.
        private static volatile Host _host;
        public static IntPtr HostHandle { get { Host h = _host; return h != null ? h.Handle : IntPtr.Zero; } }
        private static readonly object _rbLock = new object(); private static Rectangle _rb;
        public static void RippleBox(Rectangle r) { lock (_rbLock) _rb = r; }
        private static Rectangle RippleArea { get { lock (_rbLock) return _rb; } }
        public static uint[] Pixels(out int w, out int h)
        {
            w = h = 0; Host c = _host; if (c == null || !Enabled || c.Handle == IntPtr.Zero) return null;
            uint[] px = c.P.Px; int pw = c.P.W, ph = c.P.H;
            if (px == null || pw <= 0 || px.Length != pw * ph) return null;
            w = pw; h = ph; return px;
        }

        private static bool Attach(Host w)
        {
            IntPtr pm = FindWindow("Progman", null); if (pm == IntPtr.Zero) return false;
            IntPtr res; SendMessageTimeout(pm, 0x052C, new IntPtr(0xD), new IntPtr(1), 2, 1000, out res);   // minta Explorer memisahkan lapisan ikon dari wallpaper
            IntPtr parent = IntPtr.Zero; _def = FindWindowEx(pm, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (_def != IntPtr.Zero && (GetWindowLong(pm, -20) & 0x00200000) != 0) parent = pm;              // Windows 11 24H2+: anak Progman, di bawah ikon
            else
            {
                _def = IntPtr.Zero;
                EnumWindows(delegate (IntPtr h, IntPtr l)
                {
                    if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) { IntPtr n = FindWindowEx(IntPtr.Zero, h, "WorkerW", null); if (n != IntPtr.Zero) parent = n; }
                    return true;
                }, IntPtr.Zero);
            }
            if (parent == IntPtr.Zero) return false;
            Rectangle v = SystemInformation.VirtualScreen;
            CreateParams cp = new CreateParams(); cp.Caption = "LiquidMac Wallpaper"; cp.Parent = parent;
            cp.Style = unchecked((int)0x44000000);                                                           // WS_CHILD | WS_CLIPSIBLINGS, belum terlihat
            cp.ExStyle = 0x00080000 | 0x08000000 | 0x4;                                                      // layered, tanpa aktivasi, tanpa WM_PARENTNOTIFY
            cp.Width = v.Width; cp.Height = v.Height;
            w.CreateHandle(cp);
            SetLayeredWindowAttributes(w.Handle, 0, 255, 2);
            w.P.Size(v.Width, v.Height);
            Palette p = Find(Current); if (p != null) w.P.Draw(p, _time);
            SetWindowPos(w.Handle, _def, 0, 0, v.Width, v.Height, 0x0050);                                    // tampil tanpa aktivasi
            w.Blit();
            return true;
        }

        // Ukuran layar berubah, atau jendela lain (mis. Wallpaper Engine) menyelip: kembalikan tepat di bawah ikon.
        private static void KeepPlace(Host w)
        {
            Rectangle v = SystemInformation.VirtualScreen;
            bool size = v.Width != w.P.W || v.Height != w.P.H;
            IntPtr nx = _def != IntPtr.Zero ? GetWindow(_def, 2) : IntPtr.Zero;
            bool order = _def != IntPtr.Zero && nx != w.Handle && !(nx != IntPtr.Zero && nx == WallRipple.Hwnd && GetWindow(nx, 2) == w.Handle);   // riak wallpaper boleh di atas kita
            if (!size && !order) return;
            if (size) w.P.Size(v.Width, v.Height);
            SetWindowPos(w.Handle, _def, 0, 0, v.Width, v.Height, 0x0010 | (_def == IntPtr.Zero ? 0x0004u : 0u));
        }

        // Semua layar tertutup jendela maximize / layar penuh: tidak ada yang melihat wallpaper.
        private static readonly bool ForceRun = Environment.GetEnvironmentVariable("LM_LWRUN") != null;   // uji: jangan pernah jeda
        private static bool Covered()
        {
            Screen[] all = Screen.AllScreens; bool[] hid = new bool[all.Length]; IntPtr fg = GetForegroundWindow();
            EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                bool zoom = Native.IsZoomed(h);
                if (!zoom && h != fg) return true;
                int cl = 0; DwmGetWindowAttribute(h, 14, out cl, 4); if (cl != 0) return true;              // desktop virtual lain
                Native.RECT r; if (!GetWindowRect(h, out r)) return true;
                if (!zoom) { StringBuilder sb = new StringBuilder(64); GetClassName(h, sb, 64); string c = sb.ToString(); if (c == "Progman" || c == "WorkerW") return true; }
                Rectangle rr = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                for (int i = 0; i < all.Length; i++) if (zoom ? all[i].Bounds.Contains(rr.Left + rr.Width / 2, rr.Top + rr.Height / 2) : rr.Contains(all[i].Bounds)) hid[i] = true;
                return true;
            }, IntPtr.Zero);
            foreach (bool b in hid) if (!b) return false;
            return true;
        }

        [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPels, biYPels, biClrUsed, biClrImportant; }
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string c, string t);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr p, IntPtr after, string c, string t);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr h, int m, IntPtr w, IntPtr l, int f, int ms, out IntPtr r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, int key, byte a, int f);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int c);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Native.RECT r);
        [DllImport("user32.dll")] private static extern bool ValidateRect(IntPtr h, IntPtr r);
        [DllImport("user32.dll")] private static extern bool GetUpdateRect(IntPtr h, out Native.RECT r, bool erase);
        [DllImport("gdi32.dll")] private static extern int IntersectClipRect(IntPtr dc, int l, int t, int r, int b);
        [DllImport("gdi32.dll")] private static extern int ExcludeClipRect(IntPtr dc, int l, int t, int r, int b);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int SetDIBitsToDevice(IntPtr dc, int x, int y, uint w, uint h, int sx, int sy, uint start, uint lines, uint[] bits, ref BITMAPINFOHEADER bi, uint use);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int n);
    }
}
