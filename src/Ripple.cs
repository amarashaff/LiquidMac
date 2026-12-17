using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LiquidMac
{
    // ============================================================
    //  RIAK AIR DI WALLPAPER (setting WallRipple, bawaan mati): kursor yang bergerak di atas desktop meninggalkan riak halus,
    //  kursor berhenti = satu tetes, klik kiri di desktop = riak lebih besar.
    //  Jendela anak kecil di lapisan desktop (di bawah ikon, di atas wallpaper / wallpaper bergerak), hanya seluas riak yang hidup,
    //  disembunyikan saat tidak ada riak. Thread sendiri berprioritas rendah; saat diam hanya membaca posisi kursor tiap 40 ms.
    //  Uji: --snapshot + LM_RIPPLE=1 -> ripple.png + waktu gambar per frame di log.
    // ============================================================
    internal static class WallRipple
    {
        public static bool Enabled { get { return Settings.Get("WallRipple", false); } }
        public static IntPtr Hwnd;                       // dibaca LiveWall agar tidak berebut urutan z

        private sealed class Drop { public float X, Y, Max, Life, Amp, Age; public Drop(float x, float y, float max, float life, float amp) { X = x; Y = y; Max = max; Life = life; Amp = amp; } }

        // ---------- penggambar (tanpa jendela, dipakai juga untuk uji) ----------
        private sealed unsafe class Painter
        {
            public int BW; public uint* Bits; public float[] Acc = new float[0];
            public Rectangle Box;
            public float AX, AY, AA, AT;                                   // lingkaran air di sekitar kursor: posisi, kekuatan 0..1, waktu
            public const float AR = 62f;
            public Rectangle AuraBounds() { int e = (int)(AR + 26); return new Rectangle((int)AX - e, (int)AY - e, e * 2, e * 2); }

            public static Rectangle Bounds(Drop d)
            {
                int e = (int)(d.Max + 22);
                return new Rectangle((int)d.X - e, (int)d.Y - e, e * 2, e * 2);
            }

            // Isi Bits (BW lebar per baris) dengan riak di dalam Box (koordinat layar), premultiplied ARGB.
            public void Draw(Drop[] drops, int n)
            {
                int w = Box.Width, h = Box.Height;
                if (Acc.Length < w * h) Acc = new float[w * h];
                Array.Clear(Acc, 0, w * h);
                for (int k = 0; k < n; k++)
                {
                    Drop d = drops[k];
                    float a = d.Age / d.Life; if (a >= 1) continue;
                    float ease = 1f - (float)Math.Pow(1 - a, 2.2);
                    float env = (float)Math.Pow(1 - a, 1.2) * Math.Min(1f, a * 10f) * d.Amp;
                    Ring(d, 4f + d.Max * ease, 6f + 8f * a, env);
                    float r2 = (4f + d.Max * ease) * 0.62f - 6f;
                    if (r2 > 3) Ring(d, r2, 5f + 6f * a, env * 0.7f);
                }
                if (AA > 0.01f) Aura();
                fixed (float* acc = Acc)
                {
                    for (int y = 0; y < h; y++)
                    {
                        uint* o = Bits + y * BW; float* s = acc + y * w;
                        for (int x = 0; x < w; x++)
                        {
                            float v = s[x];
                            if (v > 0.004f)
                            {
                                uint al = (uint)Math.Min(255f, v * 235f);                         // kilau terang kebiruan
                                o[x] = al << 24 | (al * 232 / 255) << 16 | (al * 242 / 255) << 8 | al;
                            }
                            else if (v < -0.004f) o[x] = (uint)Math.Min(255f, -v * 150f) << 24;      // lembah gelap tipis
                            else o[x] = 0;
                        }
                    }
                }
            }

            // Lensa air yang mengikuti kursor: cahaya lembut di tengah + tepi bergelombang (kilau di luar, bayangan di dalam).
            private void Aura()
            {
                float ro = AR + 22, ro2 = ro * ro;
                float p3c = (float)Math.Cos(AT * 2.6f), p3s = (float)Math.Sin(AT * 2.6f), p5c = (float)Math.Cos(AT * 3.4f), p5s = (float)Math.Sin(AT * 3.4f);
                int x0 = Math.Max(Box.Left, (int)(AX - ro)), x1 = Math.Min(Box.Right, (int)(AX + ro) + 1);
                int y0 = Math.Max(Box.Top, (int)(AY - ro)), y1 = Math.Min(Box.Bottom, (int)(AY + ro) + 1);
                int w = Box.Width;
                fixed (float* acc = Acc)
                {
                    for (int y = y0; y < y1; y++)
                    {
                        float dy = y + 0.5f - AY, dy2 = dy * dy; if (dy2 > ro2) continue;
                        float* row = acc + (y - Box.Top) * w - Box.Left;
                        for (int x = x0; x < x1; x++)
                        {
                            float dx = x + 0.5f - AX, q = dx * dx + dy2; if (q > ro2) continue;
                            float dist = (float)Math.Sqrt(q);
                            float inv = dist > 0.001f ? 1f / dist : 0f, cs = dx * inv, sn = dy * inv, c2 = cs * cs, s2 = sn * sn;
                            float s3 = sn * (3 - 4 * s2), c3 = cs * (4 * c2 - 3);
                            float s5 = sn * (16 * s2 * s2 - 20 * s2 + 5), c5 = cs * (16 * c2 * c2 - 20 * c2 + 5);
                            float r = AR + 4f * (s3 * p3c + c3 * p3s) + 3f * (s5 * p5c - c5 * p5s);   // tepi bergoyang: sin(3a+t1), sin(5a-t2)
                            float v = 0;
                            float k = dist / r; if (k < 1) { float m = 1 - k * k; v += 0.32f * m * m; }                         // cahaya tengah
                            float sr = (dist - r) / 7f; if (sr > -2 && sr < 2) { float hs = sr * 0.5f; v += (float)Math.Sin(sr * 1.5707963f) * (1 - hs * hs) * 1.1f; }
                            row[x] += v * AA;
                        }
                    }
                }
            }

            private void Ring(Drop d, float r, float hw, float amp)
            {
                if (amp <= 0.003f) return;
                float span = hw * 2, ro = r + span, ri = Math.Max(0, r - span), ro2 = ro * ro, ri2 = ri * ri;
                int x0 = Math.Max(Box.Left, (int)(d.X - ro)), x1 = Math.Min(Box.Right, (int)(d.X + ro) + 1);
                int y0 = Math.Max(Box.Top, (int)(d.Y - ro)), y1 = Math.Min(Box.Bottom, (int)(d.Y + ro) + 1);
                int w = Box.Width;
                fixed (float* acc = Acc)
                {
                    for (int y = y0; y < y1; y++)
                    {
                        float dy = y + 0.5f - d.Y, dy2 = dy * dy; if (dy2 > ro2) continue;
                        float* row = acc + (y - Box.Top) * w - Box.Left;
                        for (int x = x0; x < x1; x++)
                        {
                            float dx = x + 0.5f - d.X, q = dx * dx + dy2;
                            if (q > ro2 || q < ri2) continue;
                            float s = ((float)Math.Sqrt(q) - r) / hw;                // -2..2: dalam = lembah, luar = puncak
                            float hs = s * 0.5f;
                            row[x] += (float)Math.Sin(s * 1.5707963f) * (1 - hs * hs) * amp;
                        }
                    }
                }
            }
        }

        // ---------- uji tanpa jendela ----------
        public static unsafe void Snapshot(string dir)
        {
            int W = 900, H = 500;
            Drop[] ds = new Drop[] { new Drop(150, 250, 46, 0.9f, 0.8f), new Drop(330, 250, 72, 1.4f, 1f), new Drop(560, 250, 110, 1.6f, 1.2f), new Drop(780, 250, 46, 0.9f, 0.8f) };
            ds[0].Age = 0.25f; ds[1].Age = 0.5f; ds[2].Age = 0.55f; ds[3].Age = 0.6f;
            Painter p = new Painter(); p.Box = new Rectangle(0, 0, W, H); p.BW = W; p.AX = 560; p.AY = 250; p.AA = 1; p.AT = 0.7f;
            uint[] buf = new uint[W * H];
            Stopwatch sw = Stopwatch.StartNew();
            fixed (uint* b = buf) { p.Bits = b; for (int i = 0; i < 20; i++) p.Draw(ds, ds.Length); }
            Log.Write("ripple: " + (sw.Elapsed.TotalMilliseconds / 20).ToString("0.00") + " ms/frame (900x500, 4 riak)");
            using (Bitmap bm = new Bitmap(W, H, PixelFormat.Format32bppRgb))
            {
                for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
                {
                    float k = (x / (float)W) * 0.4f + (y / (float)H) * 0.6f;
                    int br = (int)(70 - 50 * k), bg = (int)(40 - 25 * k), bb = (int)(120 - 80 * k);
                    uint s = buf[y * W + x]; int a = (int)(s >> 24);
                    int r = (int)((s >> 16) & 255) + br * (255 - a) / 255, g = (int)((s >> 8) & 255) + bg * (255 - a) / 255, bl = (int)(s & 255) + bb * (255 - a) / 255;
                    bm.SetPixel(x, y, Color.FromArgb(Math.Min(255, r), Math.Min(255, g), Math.Min(255, bl)));
                }
                bm.Save(Path.Combine(dir, "ripple.png"), ImageFormat.Png);
            }
        }

        // ---------- jendela di lapisan desktop ----------
        private static Thread _th; private static volatile bool _quit;

        public static void Start()
        {
            if (Program.SnapshotDir != null || (_th != null && _th.IsAlive && !_quit)) return;
            Stop();
            _quit = false;
            _th = new Thread(Loop); _th.IsBackground = true; _th.Priority = ThreadPriority.BelowNormal; _th.Name = "WallRipple";
            _th.SetApartmentState(ApartmentState.STA); _th.Start();
        }

        public static void Stop()
        {
            Thread t = _th; _th = null;
            if (t == null) return;
            _quit = true; try { t.Join(1500); } catch { }
        }

        private sealed class Host : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; }   // WM_NCHITTEST: tembus klik
                base.WndProc(ref m);
            }
        }

        private static unsafe void Loop()
        {
            Host w = new Host(); IntPtr parent = IntPtr.Zero, def = IntPtr.Zero;
            Drop[] drops = new Drop[10]; int n = 0;
            Painter p = new Painter();
            IntPtr mem = CreateCompatibleDC(IntPtr.Zero), dib = IntPtr.Zero, oldBmp = IntPtr.Zero; int dibW = 0, dibH = 0;
            bool shown = false; Rectangle lastBox = Rectangle.Empty;
            PT last = new PT(); bool have = false; float travel = 0; long lastSpawn = 0, lastMove = 0; bool restDue = false, wasDown = false;
            System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer(); tm.Interval = 40;
            Stopwatch clock = Stopwatch.StartNew(); double prev = 0; long nextCheck = 0;
            tm.Tick += delegate
            {
                try
                {
                    if (_quit) { tm.Stop(); Application.ExitThread(); return; }
                    long ms = clock.ElapsedMilliseconds; double now = clock.Elapsed.TotalSeconds; float dt = (float)Math.Min(0.1, now - prev); prev = now;
                    if (ms >= nextCheck)
                    {
                        nextCheck = ms + 500;
                        if (w.Handle == IntPtr.Zero || !IsWindow(w.Handle) || !IsWindow(parent))
                        {
                            try { if (w.Handle != IntPtr.Zero) w.DestroyHandle(); } catch { }
                            Hwnd = IntPtr.Zero; shown = false;
                            if (!Attach(w, out parent, out def)) return;
                        }
                        KeepPlace(w.Handle, parent, def);
                    }
                    if (w.Handle == IntPtr.Zero) return;

                    // --- kursor ---
                    PT c; bool ok = GetCursorPos(out c);
                    bool down = (GetAsyncKeyState(1) & 0x8000) != 0;
                    bool desk = ok && OnDesktop(c) && !(PerfGuard.Heavy && !PerfGuard.LowMem);   // jeda hanya saat CPU berat (riak hampir tanpa RAM)
                    if (desk)
                    {
                        if (have)
                        {
                            float mv = (float)Math.Sqrt((c.X - last.X) * (float)(c.X - last.X) + (c.Y - last.Y) * (float)(c.Y - last.Y));
                            if (mv > 0.5f) { travel += mv; lastMove = ms; restDue = true; }
                        }
                        if (travel >= 22 && ms - lastSpawn >= 50) { Add(drops, ref n, new Drop(c.X, c.Y, 60, 1.0f, 1f)); travel = 0; lastSpawn = ms; }
                        else if (ms - lastMove >= 320 && ms - lastSpawn >= 1000) { Add(drops, ref n, new Drop(c.X, c.Y, 80, 1.4f, 1.1f)); travel = 0; lastSpawn = ms; }   // diam: tetes berulang
                        if (down && !wasDown) { Add(drops, ref n, new Drop(c.X, c.Y, 110, 1.6f, 1.2f)); restDue = false; lastSpawn = ms; }
                    }
                    else { travel = 0; restDue = false; }
                    last = c; have = ok; wasDown = down;
                    float tgt = desk ? 1f : 0f; p.AA += (tgt - p.AA) * Math.Min(1f, dt * 7f);
                    if (desk) { if (p.AA < 0.02f) { p.AX = c.X; p.AY = c.Y; } float f = Math.Min(1f, dt * 16f); p.AX += (c.X - p.AX) * f; p.AY += (c.Y - p.AY) * f; }
                    p.AT += dt; bool aura = p.AA > 0.01f;

                    // --- umur riak ---
                    int j = 0;
                    for (int i = 0; i < n; i++) { drops[i].Age += dt; if (drops[i].Age < drops[i].Life) drops[j++] = drops[i]; }
                    for (int i = j; i < n; i++) drops[i] = null;
                    n = j;
                    int iv = (n > 0 || aura) ? (ms - lastMove < 400 || ms - lastSpawn < 300 ? 16 : 33) : 40; if (tm.Interval != iv) tm.Interval = iv;
                    if (n == 0 && !aura)
                    {
                        if (shown) { ShowWindow(w.Handle, 0); shown = false; }
                        return;
                    }

                    // --- gambar ---
                    Rectangle box = aura ? p.AuraBounds() : Painter.Bounds(drops[0]);
                    for (int i = aura ? 0 : 1; i < n; i++) box = Rectangle.Union(box, Painter.Bounds(drops[i]));
                    box = Rectangle.Intersect(box, SystemInformation.VirtualScreen);
                    if (box.Width <= 0 || box.Height <= 0) return;
                    if (box.Width > dibW || box.Height > dibH)
                    {
                        if (dib != IntPtr.Zero) { SelectObject(mem, oldBmp); DeleteObject(dib); }
                        dibW = Math.Max(box.Width, dibW) + 64; dibH = Math.Max(box.Height, dibH) + 64;
                        BITMAPINFOHEADER bi = new BITMAPINFOHEADER(); bi.biSize = 40; bi.biWidth = dibW; bi.biHeight = -dibH; bi.biPlanes = 1; bi.biBitCount = 32;
                        IntPtr bits; dib = CreateDIBSection(mem, ref bi, 0, out bits, IntPtr.Zero, 0);
                        if (dib == IntPtr.Zero) { dibW = dibH = 0; return; }
                        oldBmp = SelectObject(mem, dib); p.Bits = (uint*)bits; p.BW = dibW;
                    }
                    p.Box = box; p.Draw(drops, n);
                    PT pos = new PT(); pos.X = box.X; pos.Y = box.Y; ScreenToClient(parent, ref pos);
                    if (box != lastBox) { SetWindowPos(w.Handle, IntPtr.Zero, pos.X, pos.Y, box.Width, box.Height, 0x0004 | 0x0010 | 0x0008 | 0x0100); lastBox = box; }
                    SZ sz = new SZ(); sz.W = box.Width; sz.H = box.Height; PT src = new PT();
                    BLEND bl = new BLEND(); bl.Op = 0; bl.Alpha = 255; bl.Format = 1;
                    UpdateLayeredWindow(w.Handle, IntPtr.Zero, IntPtr.Zero, ref sz, mem, ref src, 0, ref bl, 2);
                    if (!shown) { ShowWindow(w.Handle, 8); shown = true; }                  // SW_SHOWNA
                }
                catch (Exception ex) { Log.Write("riak wallpaper: " + ex.Message); tm.Stop(); Application.ExitThread(); }
            };
            tm.Start();
            Application.Run();
            tm.Dispose();
            Hwnd = IntPtr.Zero;
            try { if (w.Handle != IntPtr.Zero) w.DestroyHandle(); } catch { }
            if (dib != IntPtr.Zero) { SelectObject(mem, oldBmp); DeleteObject(dib); }
            DeleteDC(mem);
        }

        private static void Add(Drop[] a, ref int n, Drop d)
        {
            if (n == a.Length) { Array.Copy(a, 1, a, 0, n - 1); n--; }     // buang yang tertua
            a[n++] = d;
        }

        // Kursor tepat di atas desktop (ikon atau ruang kosong), bukan di jendela lain / Dock / widget.
        private static bool OnDesktop(PT c)
        {
            IntPtr h = WindowFromPoint(c); if (h == IntPtr.Zero) return false;
            string k = Cls(h);
            if (k == "SysListView32") return Cls(GetParent(h)) == "SHELLDLL_DefView";
            return k == "SHELLDLL_DefView" || k == "Progman" || k == "WorkerW";
        }
        private static string Cls(IntPtr h) { if (h == IntPtr.Zero) return ""; StringBuilder sb = new StringBuilder(64); GetClassName(h, sb, 64); return sb.ToString(); }

        // Induk sama dengan wallpaper bergerak: Progman (Windows 11 24H2+, tepat di bawah ikon) atau WorkerW di balik ikon.
        private static bool Attach(Host w, out IntPtr parent, out IntPtr def)
        {
            parent = IntPtr.Zero; def = IntPtr.Zero;
            IntPtr pm = FindWindow("Progman", null); if (pm == IntPtr.Zero) return false;
            IntPtr res; SendMessageTimeout(pm, 0x052C, new IntPtr(0xD), new IntPtr(1), 2, 1000, out res);
            IntPtr dv = FindWindowEx(pm, IntPtr.Zero, "SHELLDLL_DefView", null), found = IntPtr.Zero;
            if (dv != IntPtr.Zero && (GetWindowLong(pm, -20) & 0x00200000) != 0) { found = pm; def = dv; }
            else
            {
                EnumWindows(delegate (IntPtr h, IntPtr l)
                {
                    if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) { IntPtr nx = FindWindowEx(IntPtr.Zero, h, "WorkerW", null); if (nx != IntPtr.Zero) found = nx; }
                    return true;
                }, IntPtr.Zero);
            }
            if (found == IntPtr.Zero) return false;
            parent = found;
            CreateParams cp = new CreateParams(); cp.Caption = "LiquidMac Ripple"; cp.Parent = parent;
            cp.Style = unchecked((int)0x44000000);                       // WS_CHILD | WS_CLIPSIBLINGS, belum terlihat
            cp.ExStyle = 0x00080000 | 0x08000000 | 0x20 | 0x4;          // layered, tanpa aktivasi, tembus klik, tanpa WM_PARENTNOTIFY
            cp.Width = 1; cp.Height = 1;
            w.CreateHandle(cp);
            Hwnd = w.Handle;
            KeepPlace(w.Handle, parent, def);
            return true;
        }

        // Selalu paling atas di lapisan wallpaper (di atas wallpaper bergerak), tetap di bawah ikon.
        private static void KeepPlace(IntPtr h, IntPtr parent, IntPtr def)
        {
            if (def != IntPtr.Zero) { if (GetWindow(def, 2) != h) SetWindowPos(h, def, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); }
            else if (GetWindow(parent, 5) != h) SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }

        [StructLayout(LayoutKind.Sequential)] private struct PT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct SZ { public int W, H; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BLEND { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPels, biYPels, biClrUsed, biClrImportant; }
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string c, string t);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr p, IntPtr after, string c, string t);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr h, int m, IntPtr w, IntPtr l, int f, int ms, out IntPtr r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int c);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out PT p);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(PT p);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr h, ref PT p);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, IntPtr pptDst, ref SZ size, IntPtr src, ref PT pptSrc, int key, ref BLEND b, int flags);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr sec, uint off);
    }
}
