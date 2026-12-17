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
    //  RIAK AIR DI WALLPAPER (setting WallRipple, bawaan mati): lensa air bergoyang mengikuti kursor di desktop,
    //  riak saat kursor bergerak, tetes berulang saat diam, riak besar saat klik.
    //  Jendela anak kecil di lapisan desktop (di bawah ikon) yang menggambar sendiri potongan wallpaper + riak
    //  dengan pembiasan seperti air: latar dari wallpaper bergerak (LiveWall.Pixels) atau tangkapan wallpaper (PrintWindow WorkerW).
    //  Catatan: UpdateLayeredWindow pada anak Progman tidak tampil (diuji v1.7.64-67), jadi dipakai cara yang sama dengan LiveWall
    //  (layered alpha 255 + SetDIBitsToDevice). Disembunyikan saat tidak ada riak; thread sendiri berprioritas rendah.
    //  Uji: --snapshot + LM_RIPPLE=1 -> ripple.png; instance jalan: berkas %LOCALAPPDATA%\LiquidMac\ripple-test berisi "x y".
    // ============================================================
    internal static class WallRipple
    {
        public static bool Enabled { get { return Settings.Get("WallRipple", false); } }
        public static IntPtr Hwnd;                       // dibaca LiveWall agar tidak berebut urutan z

        private sealed class Drop { public float X, Y, Max, Life, Amp, Age; public Drop(float x, float y, float max, float life, float amp) { X = x; Y = y; Max = max; Life = life; Amp = amp; } }

        // ---------- penggambar (tanpa jendela, dipakai juga untuk uji) ----------
        private sealed unsafe class Painter
        {
            public float[] Acc = new float[0]; public uint[] Out = new uint[0];
            public Rectangle Box;
            public float AX, AY, AA, AT;                                   // lensa air di sekitar kursor: posisi, kekuatan 0..1, waktu
            public const float AR = 62f;
            public Rectangle AuraBounds() { int e = (int)(AR + 26); return new Rectangle((int)AX - e, (int)AY - e, e * 2, e * 2); }

            public static Rectangle Bounds(Drop d)
            {
                int e = (int)(d.Max + 22);
                return new Rectangle((int)d.X - e, (int)d.Y - e, e * 2, e * 2);
            }

            // Medan tinggi air di dalam Box (koordinat layar).
            public void Field(Drop[] drops, int n)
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
            }

            // Gabungkan: latar dibiaskan menurut kemiringan air + kilau/bayangan. bg = piksel layar (bw x bh) berawal di (bx, by).
            public void Compose(uint[] bg, int bw, int bh, int bx, int by)
            {
                int w = Box.Width, h = Box.Height;
                if (Out.Length < w * h) Out = new uint[w * h];
                fixed (float* acc = Acc) fixed (uint* o0 = Out) fixed (uint* b0 = bg)
                {
                    for (int y = 0; y < h; y++)
                    {
                        float* row = acc + y * w; float* up = y > 0 ? row - w : row; float* dn = y < h - 1 ? row + w : row;
                        uint* o = o0 + y * w;
                        int sy0 = Box.Top + y - by;
                        for (int x = 0; x < w; x++)
                        {
                            float v = row[x];
                            float gx = (x < w - 1 ? row[x + 1] : v) - (x > 0 ? row[x - 1] : v), gy = dn[x] - up[x];
                            int sx = Box.Left + x - bx + (int)(gx * 22f), sy = sy0 + (int)(gy * 22f);
                            if (sx < 0) sx = 0; else if (sx >= bw) sx = bw - 1;
                            if (sy < 0) sy = 0; else if (sy >= bh) sy = bh - 1;
                            uint c = b0[sy * bw + sx];
                            if (v == 0 && gx == 0 && gy == 0) { o[x] = c | 0xFF000000u; continue; }
                            int r = (int)((c >> 16) & 255), g = (int)((c >> 8) & 255), b = (int)(c & 255);
                            float t = (-gx - gy) * 2.2f + v * 0.35f;                   // cahaya dari kiri atas + puncak riak
                            if (t > 0) { float k = Math.Min(0.85f, t); r += (int)((255 - r) * k); g += (int)((255 - g) * k); b += (int)((255 - b) * k); }
                            else { float k = Math.Max(0.35f, 1 + t * 0.9f); r = (int)(r * k); g = (int)(g * k); b = (int)(b * k); }
                            o[x] = 0xFF000000u | (uint)r << 16 | (uint)g << 8 | (uint)b;
                        }
                    }
                }
            }

            // Lensa air yang mengikuti kursor: cahaya lembut di tengah + tepi bergelombang.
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
                            float k = dist / r; if (k < 1) { float m = 1 - k * k; v += 0.45f * m * m; }                         // kubah lensa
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
        public static void Snapshot(string dir)
        {
            int W = 900, H = 500;
            uint[] bg = new uint[W * H];
            for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
            {
                float k = (x / (float)W) * 0.4f + (y / (float)H) * 0.6f;
                int r = (int)(70 - 50 * k), g = (int)(40 - 25 * k), b = (int)(120 - 80 * k);
                if (((x + y) / 24) % 2 == 0) { r += 18; g += 14; b += 26; }               // pola garis agar pembiasan terlihat
                bg[y * W + x] = (uint)(r << 16 | g << 8 | b);
            }
            Drop[] ds = new Drop[] { new Drop(150, 250, 60, 1.0f, 1f), new Drop(330, 250, 80, 1.4f, 1.1f), new Drop(560, 250, 110, 1.6f, 1.2f), new Drop(780, 250, 60, 1.0f, 1f) };
            ds[0].Age = 0.25f; ds[1].Age = 0.5f; ds[2].Age = 0.55f; ds[3].Age = 0.6f;
            Painter p = new Painter(); p.Box = new Rectangle(0, 0, W, H); p.AX = 560; p.AY = 250; p.AA = 1; p.AT = 0.7f;
            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) { p.Field(ds, ds.Length); p.Compose(bg, W, H, 0, 0); }
            Log.Write("ripple: " + (sw.Elapsed.TotalMilliseconds / 20).ToString("0.00") + " ms/frame (900x500, 4 riak + lensa)");
            using (Bitmap bm = new Bitmap(W, H, PixelFormat.Format32bppRgb))
            {
                BitmapData bd = bm.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                for (int y = 0; y < H; y++) Marshal.Copy(ToInt(p.Out, y * W, W), 0, bd.Scan0 + y * bd.Stride, W);
                bm.UnlockBits(bd);
                bm.Save(Path.Combine(dir, "ripple.png"), ImageFormat.Png);
            }
        }
        private static int[] ToInt(uint[] a, int off, int n) { int[] r = new int[n]; Buffer.BlockCopy(a, off * 4, r, 0, n * 4); return r; }

        // ---------- latar: wallpaper bergerak, atau tangkapan wallpaper biasa ----------
        private static uint[] _cap; private static int _capW, _capH, _capX, _capY; private static long _capAt = -100000;

        private static bool Background(long ms, out uint[] px, out int w, out int h, out int x, out int y)
        {
            Rectangle vs = SystemInformation.VirtualScreen;
            px = LiveWall.Pixels(out w, out h);
            if (px != null) { x = vs.Left; y = vs.Top; return true; }
            if (_cap == null || ms - _capAt > 15000) { _capAt = ms; Capture(); }
            px = _cap; w = _capW; h = _capH; x = _capX; y = _capY;
            return px != null;
        }

        private static void Capture()
        {
            IntPtr wall = IntPtr.Zero;
            IntPtr pm = FindWindow("Progman", null);
            if (pm != IntPtr.Zero) wall = FindWindowEx(pm, IntPtr.Zero, "WorkerW", null);
            if (wall == IntPtr.Zero)
                EnumWindows(delegate (IntPtr hw, IntPtr l)
                {
                    if (Cls(hw) == "WorkerW" && FindWindowEx(hw, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero && IsWindowVisible(hw)) { wall = hw; return false; }
                    return true;
                }, IntPtr.Zero);
            if (wall == IntPtr.Zero) wall = pm;
            Native.RECT r; if (wall == IntPtr.Zero || !GetWindowRect(wall, out r)) return;
            int w = r.Right - r.Left, h = r.Bottom - r.Top; if (w < 64 || h < 64) return;
            try
            {
                using (Bitmap b = new Bitmap(w, h, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(b)) { IntPtr dc = g.GetHdc(); PrintWindow(wall, dc, 2); g.ReleaseHdc(dc); }
                    BitmapData bd = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                    int[] tmp = new int[w * h];
                    for (int y = 0; y < h; y++) Marshal.Copy(bd.Scan0 + y * bd.Stride, tmp, y * w, w);
                    b.UnlockBits(bd);
                    uint[] px = new uint[w * h]; Buffer.BlockCopy(tmp, 0, px, 0, w * h * 4);
                    _cap = px; _capW = w; _capH = h; _capX = r.Left; _capY = r.Top;
                }
            }
            catch (Exception ex) { Log.Write("riak: tangkap wallpaper " + ex.Message); }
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
            public Painter P; public int W, H;
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; }                  // WM_NCHITTEST: tembus klik
                if (m.Msg == 0x0014) { m.Result = new IntPtr(1); return; }                  // WM_ERASEBKGND
                if (m.Msg == 0x000F) { base.WndProc(ref m); Blit(); return; }             // WM_PAINT: BeginPaint/EndPaint bawaan (ValidateRect saja = WM_PAINT tanpa henti)
                base.WndProc(ref m);
            }
            public void Blit()
            {
                if (Handle == IntPtr.Zero || P == null || W <= 0 || H <= 0 || P.Out.Length < W * H) return;
                IntPtr dc = GetDC(Handle); if (dc == IntPtr.Zero) return;
                try
                {
                    BITMAPINFOHEADER bi = new BITMAPINFOHEADER(); bi.biSize = 40; bi.biWidth = W; bi.biHeight = -H; bi.biPlanes = 1; bi.biBitCount = 32;
                    SetDIBitsToDevice(dc, 0, 0, (uint)W, (uint)H, 0, 0, 0, (uint)H, P.Out, ref bi, 0);
                }
                finally { ReleaseDC(Handle, dc); }
            }
        }

        private static void Loop()
        {
            Host w = new Host(); IntPtr parent = IntPtr.Zero, def = IntPtr.Zero;
            Drop[] drops = new Drop[10]; int n = 0;
            Painter p = new Painter(); w.P = p;
            bool shown = false; Rectangle lastBox = Rectangle.Empty; PT testPt = new PT(); long testUntil = 0;
            PT last = new PT(); bool have = false; float travel = 0; long lastSpawn = 0, lastMove = 0; bool wasDown = false;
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
                            Hwnd = IntPtr.Zero; shown = false; lastBox = Rectangle.Empty;
                            if (!Attach(w, out parent, out def)) return;
                        }
                        KeepPlace(w.Handle, parent, def);
                        string tf = Path.Combine(Log.Dir, "ripple-test");                 // uji: berkas berisi "x y" -> kursor semu di titik itu 4 dtk
                        if (File.Exists(tf))
                        {
                            try { string[] a = File.ReadAllText(tf).Trim().Split(' '); testPt.X = int.Parse(a[0]); testPt.Y = int.Parse(a[1]); testUntil = ms + 4000; } catch { }
                            try { File.Delete(tf); } catch { }
                            Log.Write("riak uji di " + testPt.X + "," + testPt.Y);
                        }
                    }
                    if (w.Handle == IntPtr.Zero) return;

                    // --- kursor ---
                    PT c; bool ok = GetCursorPos(out c);
                    bool down = (GetAsyncKeyState(1) & 0x8000) != 0;
                    bool desk = ok && OnDesktop(c) && !(PerfGuard.Heavy && !PerfGuard.LowMem);   // jeda hanya saat CPU berat (riak hampir tanpa RAM)
                    if (ms < testUntil) { c = testPt; ok = true; desk = true; }
                    if (desk)
                    {
                        if (have)
                        {
                            float mv = (float)Math.Sqrt((c.X - last.X) * (float)(c.X - last.X) + (c.Y - last.Y) * (float)(c.Y - last.Y));
                            if (mv > 0.5f) { travel += mv; lastMove = ms; }
                        }
                        if (travel >= 22 && ms - lastSpawn >= 50) { Add(drops, ref n, new Drop(c.X, c.Y, 60, 1.0f, 1f)); travel = 0; lastSpawn = ms; }
                        else if (ms - lastMove >= 320 && ms - lastSpawn >= 1000) { Add(drops, ref n, new Drop(c.X, c.Y, 80, 1.4f, 1.1f)); travel = 0; lastSpawn = ms; }   // diam: tetes berulang
                        if (down && !wasDown) { Add(drops, ref n, new Drop(c.X, c.Y, 110, 1.6f, 1.2f)); lastSpawn = ms; }
                    }
                    else travel = 0;
                    last = c; have = ok; wasDown = down;
                    float tgt = desk ? 1f : 0f; p.AA += (tgt - p.AA) * Math.Min(1f, dt * 7f);
                    if (desk) { if (p.AA < 0.02f) { p.AX = c.X; p.AY = c.Y; } float f = Math.Min(1f, dt * 16f); p.AX += (c.X - p.AX) * f; p.AY += (c.Y - p.AY) * f; }
                    p.AT += dt; bool aura = p.AA > 0.01f;

                    // --- umur riak ---
                    int j = 0;
                    for (int i = 0; i < n; i++) { drops[i].Age += dt; if (drops[i].Age < drops[i].Life) drops[j++] = drops[i]; }
                    for (int i = j; i < n; i++) drops[i] = null;
                    n = j;
                    int iv = (n > 0 || aura) ? (ms - lastMove < 400 || ms - lastSpawn < 300 ? 16 : 33) : 40;
                    if (tm.Interval != iv) tm.Interval = iv;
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
                    uint[] bg; int bw, bh, bx, by;
                    if (!Background(ms, out bg, out bw, out bh, out bx, out by)) return;
                    p.Box = box; p.Field(drops, n); p.Compose(bg, bw, bh, bx, by);
                    w.W = box.Width; w.H = box.Height;
                    if (box != lastBox)
                    {
                        PT pos = new PT(); pos.X = box.X; pos.Y = box.Y; ScreenToClient(parent, ref pos);
                        SetWindowPos(w.Handle, IntPtr.Zero, pos.X, pos.Y, box.Width, box.Height, 0x0004 | 0x0010 | 0x0008);   // tanpa z, aktivasi, redraw
                        lastBox = box;
                    }
                    w.Blit();
                    if (!shown) { ShowWindow(w.Handle, 8); shown = true; w.Blit(); }       // SW_SHOWNA
                }
                catch (Exception ex) { Log.Write("riak wallpaper: " + ex.Message); tm.Stop(); Application.ExitThread(); }
            };
            tm.Start();
            Application.Run();
            tm.Dispose();
            Hwnd = IntPtr.Zero;
            try { if (w.Handle != IntPtr.Zero) w.DestroyHandle(); } catch { }
            _cap = null;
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
            if (k == "SHELLDLL_DefView" || k == "Progman" || k == "WorkerW") return true;
            string root = Cls(GetAncestor(h, 2));                                  // jendela LiquidMac di lapisan desktop (wallpaper bergerak / riak)
            return (root == "Progman" || root == "WorkerW") && (h == LiveWall.HostHandle || h == Hwnd);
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
            SetLayeredWindowAttributes(w.Handle, 0, 255, 2);             // sama dengan LiveWall: tampil lewat GDI biasa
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
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, int f);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out PT p);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(PT p);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr h, ref PT p);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Native.RECT r);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
        [DllImport("user32.dll")] private static extern bool ValidateRect(IntPtr h, IntPtr r);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int SetDIBitsToDevice(IntPtr dc, int x, int y, uint w, uint h, int sx, int sy, uint start, uint lines, uint[] bits, ref BITMAPINFOHEADER bi, uint use);
    }
}
