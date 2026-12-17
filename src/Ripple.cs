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
    //  RIAK AIR DI WALLPAPER (setting WallRipple, bawaan mati): setelah kursor 3 dtk di desktop, gelombang air sama besar
    //  menyebar dari kursor (saat bergerak, berulang saat diam, dan saat klik). Di atas wallpaper bergerak digambar langsung ke jendelanya.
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

        // Gaya: "riak" (gelombang air) atau "arus" (seperti tangan bergerak di dalam air). Disimpan di WallRippleStyle; dibaca thread riak lewat _style.
        public static readonly string[] Styles = new string[] { "riak", "arus" };
        private static volatile string _style;
        public static string Style { get { string v = _style; if (v == null) _style = v = Norm(Settings.GetS("WallRippleStyle", "riak")); return v; } }
        private static string Norm(string k) { return k == "cahaya" ? "arus" : k; }   // gaya lama "cahaya" diganti "arus"
        public static void SetStyle(string k) { Settings.SetS("WallRippleStyle", k); _style = k; }

        private sealed class Drop { public float X, Y, Max, Life, Amp, Age; public Drop(float x, float y, float max, float life, float amp) { X = x; Y = y; Max = max; Life = life; Amp = amp; } }

        // ---------- penggambar (tanpa jendela, dipakai juga untuk uji) ----------
        // Tiap tetes = paket gelombang (3-4 puncak kecil, panjang gelombang tetap) yang menyebar dan melemah seperti air sungguhan.
        public const float Size = 95f;                                     // jari-jari akhir semua riak (sama besar)
        private sealed unsafe class Painter
        {
            public float[] Acc = new float[0]; public uint[] Out = new uint[0];
            public Rectangle Box;
            private static readonly float[] Sin = MakeSin();
            private static float[] MakeSin() { float[] t = new float[1024]; for (int i = 0; i < 1024; i++) t[i] = (float)Math.Sin(i * Math.PI * 2 / 1024); return t; }

            public static Rectangle Bounds(Drop d)
            {
                int e = (int)(d.Max + 16);
                return new Rectangle((int)d.X - e, (int)d.Y - e, e * 2, e * 2);
            }

            // Medan tinggi air di dalam Box (koordinat layar).
            public void Field(Drop[] drops, int n)
            {
                int w = Box.Width, h = Box.Height;
                if (Acc.Length < w * h) Acc = new float[w * h];
                Array.Clear(Acc, 0, w * h);
                for (int k = 0; k < n; k++) Wave(drops[k]);
            }

            private void Wave(Drop d)
            {
                float a = d.Age / d.Life; if (a >= 1) return;
                float R = 3f + (d.Max - 3f) * a;                                  // muka gelombang bergerak dengan laju tetap
                const float lam = 17f, W = 52f;                                   // panjang gelombang, lebar paket
                float amp = 1.9f * d.Amp * (float)Math.Pow(1 - a, 1.25) * Math.Min(1f, d.Age * 6f) * (float)Math.Sqrt(28f / (R + 28f));
                if (amp < 0.004f) return;
                float cpos = R - W * 0.38f, half = W * 0.62f;
                float ro = R + lam * 0.7f, ri = Math.Max(0f, cpos - half), ro2 = ro * ro, ri2 = ri * ri;
                float kk = 1024f / lam;
                int x0 = Math.Max(Box.Left, (int)(d.X - ro)), x1 = Math.Min(Box.Right, (int)(d.X + ro) + 1);
                int y0 = Math.Max(Box.Top, (int)(d.Y - ro)), y1 = Math.Min(Box.Bottom, (int)(d.Y + ro) + 1);
                int w = Box.Width;
                fixed (float* acc = Acc) fixed (float* sn = Sin)
                {
                    for (int y = y0; y < y1; y++)
                    {
                        float dy = y + 0.5f - d.Y, dy2 = dy * dy; if (dy2 > ro2) continue;
                        float* row = acc + (y - Box.Top) * w - Box.Left;
                        for (int x = x0; x < x1; x++)
                        {
                            float dx = x + 0.5f - d.X, q = dx * dx + dy2;
                            if (q > ro2 || q < ri2) continue;
                            float dist = (float)Math.Sqrt(q);
                            float u = (dist - cpos) / half; if (u <= -1f || u >= 1f) continue;
                            float env = 1 - u * u; env *= env;                       // amplop lembut paket gelombang
                            if (dist > R) { float f = 1 - (dist - R) / (lam * 0.7f); env *= f * f; }   // muka depan menipis halus
                            int ph = (int)((dist - R) * kk) & 1023;
                            row[x] += sn[ph] * env * amp;
                        }
                    }
                }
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
                            int px0 = Box.Left + x - bx;
                            if (v == 0 && gx == 0 && gy == 0)
                            {
                                int qx = px0 < 0 ? 0 : px0 >= bw ? bw - 1 : px0, qy = sy0 < 0 ? 0 : sy0 >= bh ? bh - 1 : sy0;
                                o[x] = b0[qy * bw + qx] | 0xFF000000u; continue;
                            }
                            float fx = px0 + gx * 18f, fy = sy0 + gy * 18f;            // pembiasan, diambil bilinear agar halus
                            if (fx < 0) fx = 0; else if (fx > bw - 1.001f) fx = bw - 1.001f;
                            if (fy < 0) fy = 0; else if (fy > bh - 1.001f) fy = bh - 1.001f;
                            int ix = (int)fx, iy = (int)fy; int ax = (int)((fx - ix) * 256), ay = (int)((fy - iy) * 256);
                            int ix1 = ix + 1 < bw ? ix + 1 : ix, iy1 = iy + 1 < bh ? iy + 1 : iy;
                            uint c00 = b0[iy * bw + ix], c10 = b0[iy * bw + ix1], c01 = b0[iy1 * bw + ix], c11 = b0[iy1 * bw + ix1];
                            int r = Lerp2((int)(c00 >> 16) & 255, (int)(c10 >> 16) & 255, (int)(c01 >> 16) & 255, (int)(c11 >> 16) & 255, ax, ay);
                            int g = Lerp2((int)(c00 >> 8) & 255, (int)(c10 >> 8) & 255, (int)(c01 >> 8) & 255, (int)(c11 >> 8) & 255, ax, ay);
                            int b = Lerp2((int)c00 & 255, (int)c10 & 255, (int)c01 & 255, (int)c11 & 255, ax, ay);
                            float t = (-gx - gy) * 1.4f;                                  // kilau lembut dari kiri atas, bayangan tipis di sisi lain
                            if (t > 0) { float k = Math.Min(0.35f, t); r += (int)((255 - r) * k); g += (int)((255 - g) * k); b += (int)((255 - b) * k); }
                            else { float k = Math.Max(0.75f, 1 + t * 0.8f); r = (int)(r * k); g = (int)(g * k); b = (int)(b * k); }
                            o[x] = 0xFF000000u | (uint)r << 16 | (uint)g << 8 | (uint)b;
                        }
                    }
                }
            }

            internal static int Lerp2(int a, int b, int c, int d, int ax, int ay)
            {
                int top = a + (((b - a) * ax) >> 8), bot = c + (((d - c) * ax) >> 8);
                return top + (((bot - top) * ay) >> 8);
            }
        }


        // ---------- ARUS AIR: seperti tangan bergerak di dalam air ----------
        // Simulasi aliran sederhana (kecepatan U,V pada kisi 8 px): kursor mendorong air, aliran terbawa (adveksi), dibuat tak-mampat
        // (proyeksi tekanan -> pusaran alami di belakang gerakan), lalu meredam. Wallpaper dibiaskan menurut arus + goyangan halus.
        private sealed unsafe class Flow
        {
            const int G = 8; const float Hand = 60f, MaxV = 2200f, Shift = 0.05f;
            int gw, gh, ox, oy; public float T;
            float[] U = new float[0], V = new float[0], U0 = new float[0], V0 = new float[0], P = new float[0], Dv = new float[0], OX = new float[0], OY = new float[0], SH = new float[0];
            int x0 = 1, y0 = 1, x1 = 0, y1 = 0, cx0 = 1, cy0 = 1, cx1 = 0, cy1 = 0;

            public void Ensure(Rectangle vs)
            {
                int w = vs.Width / G + 4, h = vs.Height / G + 4;
                if (w == gw && h == gh && ox == vs.Left && oy == vs.Top) return;
                gw = w; gh = h; ox = vs.Left; oy = vs.Top; int n = w * h;
                U = new float[n]; V = new float[n]; U0 = new float[n]; V0 = new float[n]; P = new float[n]; Dv = new float[n]; OX = new float[n]; OY = new float[n]; SH = new float[n];
                x0 = y0 = 1; x1 = y1 = 0; cx0 = cy0 = 1; cx1 = cy1 = 0;
            }
            public void Clear() { if (gw == 0) return; Array.Clear(U, 0, U.Length); Array.Clear(V, 0, V.Length); Array.Clear(OX, 0, OX.Length); Array.Clear(OY, 0, OY.Length); Array.Clear(SH, 0, SH.Length); x0 = y0 = 1; x1 = y1 = 0; cx0 = cy0 = 1; cx1 = cy1 = 0; }
            public bool Empty { get { return x1 < x0; } }

            // Tangan bergerak dari (ax,ay) ke (bx,by) dalam dt detik: air di sekitarnya ikut terdorong searah gerakan.
            public void Inject(float ax, float ay, float bx, float by, float dt)
            {
                if (gw == 0 || dt <= 0) return;
                float dx = bx - ax, dy = by - ay, len = (float)Math.Sqrt(dx * dx + dy * dy); if (len < 0.5f) return;
                float vx = dx / dt, vy = dy / dt, sp = (float)Math.Sqrt(vx * vx + vy * vy);
                if (sp > MaxV) { vx *= MaxV / sp; vy *= MaxV / sp; }
                int steps = Math.Min(40, Math.Max(1, (int)Math.Ceiling(len / 10f)));
                for (int i = 1; i <= steps; i++)
                {
                    float px = ax + dx * i / steps, py = ay + dy * i / steps;
                    float cx = (px - ox) / G, cy = (py - oy) / G, r = Hand / G, r2 = r * r;
                    int a0 = Math.Max(2, (int)(cx - r)), a1 = Math.Min(gw - 3, (int)(cx + r) + 1), b0 = Math.Max(2, (int)(cy - r)), b1 = Math.Min(gh - 3, (int)(cy + r) + 1);
                    for (int y = b0; y <= b1; y++)
                        for (int x = a0; x <= a1; x++)
                        {
                            float q = ((x - cx) * (x - cx) + (y - cy) * (y - cy)) / r2; if (q >= 1) continue;
                            float wgt = (1 - q); wgt *= wgt * 0.45f;
                            int k = y * gw + x; U[k] += (vx - U[k]) * wgt; V[k] += (vy - V[k]) * wgt;
                        }
                    if (a1 >= a0 && b1 >= b0)
                    {
                        if (x1 < x0) { x0 = a0; x1 = a1; y0 = b0; y1 = b1; }
                        else { x0 = Math.Min(x0, a0); x1 = Math.Max(x1, a1); y0 = Math.Min(y0, b0); y1 = Math.Max(y1, b1); }
                    }
                }
            }

            public void Step(float dt)
            {
                T += dt;
                if (x1 < x0 || dt <= 0) return;
                int ax = Math.Max(2, x0 - 3), bx = Math.Min(gw - 3, x1 + 3), ay = Math.Max(2, y0 - 3), by = Math.Min(gh - 3, y1 + 3);
                for (int y = ay - 1; y <= by + 1; y++) for (int x = ax - 1; x <= bx + 1; x++) { int k = y * gw + x; U0[k] = U[k]; V0[k] = V[k]; P[k] = 0; }
                float s = dt / G;
                // 1) adveksi: air membawa dirinya sendiri
                for (int y = ay; y <= by; y++)
                    for (int x = ax; x <= bx; x++)
                    {
                        int k = y * gw + x;
                        float px = x - U0[k] * s, py = y - V0[k] * s;
                        if (px < ax - 1) px = ax - 1; else if (px > bx + 0.999f) px = bx + 0.999f;
                        if (py < ay - 1) py = ay - 1; else if (py > by + 0.999f) py = by + 0.999f;
                        int ix = (int)Math.Floor(px), iy = (int)Math.Floor(py); float fx = px - ix, fy = py - iy; int j = iy * gw + ix;
                        U[k] = (U0[j] * (1 - fx) + U0[j + 1] * fx) * (1 - fy) + (U0[j + gw] * (1 - fx) + U0[j + gw + 1] * fx) * fy;
                        V[k] = (V0[j] * (1 - fx) + V0[j + 1] * fx) * (1 - fy) + (V0[j + gw] * (1 - fx) + V0[j + gw + 1] * fx) * fy;
                    }
                // 2) tak-mampat: air yang terdorong harus mengalir memutar -> pusaran di samping/belakang tangan
                for (int y = ay; y <= by; y++) for (int x = ax; x <= bx; x++) { int k = y * gw + x; Dv[k] = -0.5f * (U[k + 1] - U[k - 1] + V[k + gw] - V[k - gw]); }
                for (int it = 0; it < 14; it++)
                    for (int y = ay; y <= by; y++) for (int x = ax; x <= bx; x++) { int k = y * gw + x; P[k] = (Dv[k] + P[k - 1] + P[k + 1] + P[k - gw] + P[k + gw]) * 0.25f; }
                // 2b) kekentalan ringan: ratakan arus dengan tetangga -> lengkung lebih halus
                for (int y = ay; y <= by; y++) for (int x = ax; x <= bx; x++) { int k = y * gw + x; U0[k] = U[k]; V0[k] = V[k]; }
                for (int y = ay; y <= by; y++)
                    for (int x = ax; x <= bx; x++)
                    {
                        int k = y * gw + x;
                        U[k] = U0[k] * 0.6f + (U0[k - 1] + U0[k + 1] + U0[k - gw] + U0[k + gw]) * 0.1f;
                        V[k] = V0[k] * 0.6f + (V0[k - 1] + V0[k + 1] + V0[k - gw] + V0[k + gw]) * 0.1f;
                    }
                // 3) redam (air kembali tenang) + kotak aktif baru
                float f = (float)Math.Exp(-dt * 1.5f);
                int nx0 = int.MaxValue, nx1 = -1, ny0 = int.MaxValue, ny1 = -1;
                for (int y = ay; y <= by; y++)
                    for (int x = ax; x <= bx; x++)
                    {
                        int k = y * gw + x;
                        float u = (U[k] - 0.5f * (P[k + 1] - P[k - 1])) * f, v = (V[k] - 0.5f * (P[k + gw] - P[k - gw])) * f;
                        if (u * u + v * v < 400f) { u = 0; v = 0; }          // < 20 px/dtk: air sudah tenang
                        U[k] = u; V[k] = v;
                        if (u != 0 || v != 0) { if (x < nx0) nx0 = x; if (x > nx1) nx1 = x; if (y < ny0) ny0 = y; if (y > ny1) ny1 = y; }
                    }
                if (nx1 < 0) { x0 = y0 = 1; x1 = y1 = 0; return; }
                x0 = nx0; x1 = nx1; y0 = ny0; y1 = ny1;
            }

            public Rectangle Bounds()
            {
                if (x1 < x0) return Rectangle.Empty;
                return Rectangle.FromLTRB(ox + (x0 - 2) * G, oy + (y0 - 2) * G, ox + (x1 + 3) * G, oy + (y1 + 3) * G);
            }

            // geseran tampilan per sel = arus x Shift + goyangan halus sebanding kecepatan; bayangan tipis dari mampat/regang geseran
            private void Offsets()
            {
                for (int y = cy0; y <= cy1; y++) for (int x = cx0; x <= cx1; x++) { int k = y * gw + x; OX[k] = 0; OY[k] = 0; SH[k] = 0; }
                if (x1 < x0) { cx0 = cy0 = 1; cx1 = cy1 = 0; return; }
                cx0 = Math.Max(1, x0 - 1); cx1 = Math.Min(gw - 2, x1 + 1); cy0 = Math.Max(1, y0 - 1); cy1 = Math.Min(gh - 2, y1 + 1);
                for (int y = cy0; y <= cy1; y++)
                    for (int x = cx0; x <= cx1; x++)
                    {
                        int k = y * gw + x; float u = U[k], v = V[k]; if (u == 0 && v == 0) continue;
                        float sp = (float)Math.Sqrt(u * u + v * v), e = (sp - 20f) / 140f; if (e > 1) e = 1; else if (e < 0) e = 0;
                        e = e * e * (3 - 2 * e);                                       // masuk/keluar halus, tanpa tepi
                        OX[k] = u * Shift * e; OY[k] = v * Shift * e;
                    }
                for (int y = cy0; y <= cy1; y++)
                    for (int x = cx0; x <= cx1; x++) { int k = y * gw + x; SH[k] = -(OX[k + 1] - OX[k - 1] + OY[k + gw] - OY[k - gw]) / (2f * G); }
            }

            // Per baris, per sel kisi (8 px): sel yang diam disalin utuh; sel bergerak diinterpolasi linear bertahap (tanpa floor per piksel).
            public void Compose(Painter p, uint[] bg, int bw, int bh, int bx, int by)
            {
                Offsets();
                Rectangle box = p.Box; int w = box.Width, h = box.Height;
                if (p.Out.Length < w * h) p.Out = new uint[w * h];
                const float invG = 1f / G;
                fixed (uint* o0 = p.Out) fixed (uint* b0 = bg) fixed (float* X0 = OX) fixed (float* Y0 = OY) fixed (float* S0 = SH)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int sy = box.Top + y; float fgy = (sy - oy) * invG; int cy = (int)Math.Floor(fgy); float fy = fgy - cy;
                        uint* o = o0 + y * w;
                        int py0 = sy - by; if (py0 < 0) py0 = 0; else if (py0 >= bh) py0 = bh - 1;
                        uint* brow = b0 + py0 * bw;
                        bool rowIn = cy >= 0 && cy < gh - 1;
                        int x = 0;
                        while (x < w)
                        {
                            int sx = box.Left + x, rel = sx - ox, cx = rel >= 0 ? rel / G : -1 - (-rel - 1) / G;
                            int end = Math.Min(w, x + (ox + (cx + 1) * G - sx));          // akhir sel ini
                            float l0 = 0, r0 = 0, l1 = 0, r1 = 0, ls = 0, rs = 0;
                            bool mv = false;
                            if (rowIn && cx >= 0 && cx < gw - 1)
                            {
                                int i = cy * gw + cx;
                                if (X0[i] != 0 || X0[i + 1] != 0 || X0[i + gw] != 0 || X0[i + gw + 1] != 0 || Y0[i] != 0 || Y0[i + 1] != 0 || Y0[i + gw] != 0 || Y0[i + gw + 1] != 0)
                                {
                                    mv = true;
                                    l0 = X0[i] + (X0[i + gw] - X0[i]) * fy; r0 = X0[i + 1] + (X0[i + gw + 1] - X0[i + 1]) * fy;
                                    l1 = Y0[i] + (Y0[i + gw] - Y0[i]) * fy; r1 = Y0[i + 1] + (Y0[i + gw + 1] - Y0[i + 1]) * fy;
                                    ls = S0[i] + (S0[i + gw] - S0[i]) * fy; rs = S0[i + 1] + (S0[i + gw + 1] - S0[i + 1]) * fy;
                                }
                            }
                            if (!mv)
                            {
                                for (; x < end; x++) { int px = box.Left + x - bx; if (px < 0) px = 0; else if (px >= bw) px = bw - 1; o[x] = brow[px] | 0xFF000000u; }
                                continue;
                            }
                            float t0 = (sx - (ox + cx * G)) * invG;
                            float dx = l0 + (r0 - l0) * t0, ddx = (r0 - l0) * invG, dy = l1 + (r1 - l1) * t0, ddy = (r1 - l1) * invG, sh = ls + (rs - ls) * t0, dsh = (rs - ls) * invG;
                            for (; x < end; x++, dx += ddx, dy += ddy, sh += dsh)
                            {
                                float fx = box.Left + x - bx - dx, fy2 = py0 - dy;
                                if (fx < 0) fx = 0; else if (fx > bw - 1.001f) fx = bw - 1.001f;
                                if (fy2 < 0) fy2 = 0; else if (fy2 > bh - 1.001f) fy2 = bh - 1.001f;
                                int ix = (int)fx, iy = (int)fy2; int bxa = (int)((fx - ix) * 256), bya = (int)((fy2 - iy) * 256);
                                int ix1 = ix + 1 < bw ? ix + 1 : ix, iy1 = iy + 1 < bh ? iy + 1 : iy;
                                uint c00 = b0[iy * bw + ix], c10 = b0[iy * bw + ix1], c01 = b0[iy1 * bw + ix], c11 = b0[iy1 * bw + ix1];
                                int r = Painter.Lerp2((int)(c00 >> 16) & 255, (int)(c10 >> 16) & 255, (int)(c01 >> 16) & 255, (int)(c11 >> 16) & 255, bxa, bya);
                                int g = Painter.Lerp2((int)(c00 >> 8) & 255, (int)(c10 >> 8) & 255, (int)(c01 >> 8) & 255, (int)(c11 >> 8) & 255, bxa, bya);
                                int b = Painter.Lerp2((int)c00 & 255, (int)c10 & 255, (int)c01 & 255, (int)c11 & 255, bxa, bya);
                                float t = sh * 0.5f; if (t > 0.06f) t = 0.06f; else if (t < -0.05f) t = -0.05f;   // cahaya lewat air: memampat sedikit terang
                                if (t > 0) { r += (int)((255 - r) * t); g += (int)((255 - g) * t); b += (int)((255 - b) * t); }
                                else { float k = 1 + t; r = (int)(r * k); g = (int)(g * k); b = (int)(b * k); }
                                o[x] = 0xFF000000u | (uint)r << 16 | (uint)g << 8 | (uint)b;
                            }
                        }
                    }
                }
            }

            // uji: tangan menyapu di kanvas 900x500
            public static void Snapshot(string dir, uint[] bg, uint[] plain, int W, int H)
            {
                Flow fl = new Flow(); fl.Ensure(new Rectangle(0, 0, W, H));
                float lx = 150, ly = 260, dt = 1f / 60;
                for (int i = 1; i <= 45; i++) { float nx = 150 + i * 12, ny = 260 + (float)Math.Sin(i * 0.12) * 60; fl.Inject(lx, ly, nx, ny, dt); fl.Step(dt); lx = nx; ly = ny; }
                for (int i = 0; i < 12; i++) fl.Step(dt);
                Painter p = new Painter(); p.Box = new Rectangle(0, 0, W, H);
                Stopwatch sw = Stopwatch.StartNew();
                for (int i = 0; i < 10; i++) fl.Compose(p, bg, W, H, 0, 0);
                Rectangle bb = fl.Bounds();
                Log.Write("arus: " + (sw.Elapsed.TotalMilliseconds / 10).ToString("0.00") + " ms/frame (900x500), area " + bb.Width + "x" + bb.Height);
                Save(p.Out, W, H, Path.Combine(dir, "arus.png"));
                fl.Compose(p, plain, W, H, 0, 0); Save(p.Out, W, H, Path.Combine(dir, "arus-polos.png"));
                sw = Stopwatch.StartNew(); for (int i = 0; i < 20; i++) fl.Step(dt);
                Log.Write("arus: langkah simulasi " + (sw.Elapsed.TotalMilliseconds / 20).ToString("0.00") + " ms");
            }
            private static void Save(uint[] px, int W, int H, string path)
            {
                using (Bitmap bm = new Bitmap(W, H, PixelFormat.Format32bppRgb))
                {
                    BitmapData bd = bm.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                    for (int y = 0; y < H; y++) Marshal.Copy(ToInt(px, y * W, W), 0, bd.Scan0 + y * bd.Stride, W);
                    bm.UnlockBits(bd);
                    bm.Save(path, ImageFormat.Png);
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
            Drop[] ds = new Drop[] { new Drop(150, 250, Size, Life, 0.6f), new Drop(370, 250, Size, Life, 0.6f), new Drop(600, 250, Size, Life, 0.6f), new Drop(640, 270, Size, Life, 0.6f), new Drop(800, 250, Size, Life, 0.6f) };
            ds[0].Age = 0.4f; ds[1].Age = 0.9f; ds[2].Age = 1.3f; ds[3].Age = 0.5f; ds[4].Age = 1.8f;
            Painter p = new Painter(); p.Box = new Rectangle(0, 0, W, H);
            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) { p.Field(ds, ds.Length); p.Compose(bg, W, H, 0, 0); }
            Log.Write("ripple: " + (sw.Elapsed.TotalMilliseconds / 20).ToString("0.00") + " ms/frame (900x500, 5 riak)");
            using (Bitmap bm = new Bitmap(W, H, PixelFormat.Format32bppRgb))
            {
                BitmapData bd = bm.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                for (int y = 0; y < H; y++) Marshal.Copy(ToInt(p.Out, y * W, W), 0, bd.Scan0 + y * bd.Stride, W);
                bm.UnlockBits(bd);
                bm.Save(Path.Combine(dir, "ripple.png"), ImageFormat.Png);
            }
            uint[] plain = new uint[W * H];
            for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) { float k = (x / (float)W) * 0.4f + (y / (float)H) * 0.6f; plain[y * W + x] = (uint)((int)(70 - 50 * k) << 16 | (int)(40 - 25 * k) << 8 | (int)(120 - 80 * k)); }
            Flow.Snapshot(dir, bg, plain, W, H);
        }
        private static int[] ToInt(uint[] a, int off, int n) { int[] r = new int[n]; Buffer.BlockCopy(a, off * 4, r, 0, n * 4); return r; }
        private const float Life = 2.2f;

        // ---------- latar: wallpaper bergerak, atau tangkapan wallpaper biasa ----------
        private static uint[] _cap; private static int _capW, _capH, _capX, _capY; private static long _capAt = -100000;

        private static bool Background(long ms, out uint[] px, out int w, out int h, out int x, out int y, out bool live)
        {
            Rectangle vs = SystemInformation.VirtualScreen;
            px = LiveWall.Pixels(out w, out h); live = px != null;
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
            _style = Norm(Settings.GetS("WallRippleStyle", "riak"));          // dibaca di thread UI, bukan di thread riak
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
            public void Blit() { if (Handle != IntPtr.Zero) BlitTo(Handle, 0, 0, P, W, H); }
        }

        private static void BlitTo(IntPtr hwnd, int x, int y, Painter p, int w, int h)
        {
            if (hwnd == IntPtr.Zero || p == null || w <= 0 || h <= 0 || p.Out.Length < w * h) return;
            IntPtr dc = GetDC(hwnd); if (dc == IntPtr.Zero) return;
            try
            {
                BITMAPINFOHEADER bi = new BITMAPINFOHEADER(); bi.biSize = 40; bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
                SetDIBitsToDevice(dc, x, y, (uint)w, (uint)h, 0, 0, 0, (uint)h, p.Out, ref bi, 0);
            }
            finally { ReleaseDC(hwnd, dc); }
        }

        private static void Loop()
        {
            Host w = new Host(); IntPtr parent = IntPtr.Zero, def = IntPtr.Zero;
            Drop[] drops = new Drop[16]; int n = 0;
            Painter p = new Painter(); w.P = p; Flow fl = new Flow(); bool flow = Style == "arus";
            bool shown = false; Rectangle lastBox = Rectangle.Empty; PT testPt = new PT(), testPt2 = new PT(); long testUntil = 0, deskSince = -1;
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
                        bool ng = Style == "arus"; if (ng != flow) { flow = ng; n = 0; fl.Clear(); }      // ganti gaya: bersihkan efek lama
                        string tf = Path.Combine(Log.Dir, "ripple-test");                 // uji: berkas berisi "x y [x2 y2]" -> kursor semu 4 dtk
                        if (File.Exists(tf))
                        {
                            try { string[] a = File.ReadAllText(tf).Trim().Split(' '); testPt.X = int.Parse(a[0]); testPt.Y = int.Parse(a[1]); testPt2 = testPt; if (a.Length >= 4) { testPt2.X = int.Parse(a[2]); testPt2.Y = int.Parse(a[3]); } testUntil = ms + 4000; deskSince = ms - 3000; } catch { }
                            try { File.Delete(tf); } catch { }
                            Log.Write("riak uji di " + testPt.X + "," + testPt.Y);
                        }
                    }
                    if (w.Handle == IntPtr.Zero) return;

                    // --- kursor ---
                    PT c; bool ok = GetCursorPos(out c);
                    bool down = (GetAsyncKeyState(1) & 0x8000) != 0;
                    bool desk = ok && OnDesktop(c) && !(PerfGuard.Heavy && !PerfGuard.LowMem);   // jeda hanya saat CPU berat (riak hampir tanpa RAM)
                    if (ms < testUntil) { float k = Math.Min(1f, (4000 - (testUntil - ms)) / 1500f); c.X = testPt.X + (int)((testPt2.X - testPt.X) * k); c.Y = testPt.Y + (int)((testPt2.Y - testPt.Y) * k); ok = true; desk = true; }   // "x y [x2 y2]": kursor semu bergerak 1,5 dtk
                    if (desk) { if (deskSince < 0) deskSince = ms; } else deskSince = -1;
                    bool act = desk && ms - deskSince >= 3000;                              // efek baru muncul setelah kursor 3 dtk di wallpaper
                    if (flow) { if (act) { fl.Ensure(SystemInformation.VirtualScreen); if (have && (c.X != last.X || c.Y != last.Y)) { fl.Inject(last.X, last.Y, c.X, c.Y, Math.Max(dt, 0.008f)); lastMove = ms; } } }
                    else if (act)
                    {
                        if (have)
                        {
                            float mv = (float)Math.Sqrt((c.X - last.X) * (float)(c.X - last.X) + (c.Y - last.Y) * (float)(c.Y - last.Y));
                            if (mv > 0.5f) { travel += mv; lastMove = ms; }
                        }
                        if (travel >= 45 && ms - lastSpawn >= 150) { Add(drops, ref n, new Drop(c.X, c.Y, Size, Life, 0.55f)); travel = 0; lastSpawn = ms; }
                        else if (ms - lastMove >= 500 && ms - lastSpawn >= 1200) { Add(drops, ref n, new Drop(c.X, c.Y, Size, Life, 0.6f)); travel = 0; lastSpawn = ms; }   // diam: tetes berulang
                        if (down && !wasDown) { Add(drops, ref n, new Drop(c.X, c.Y, Size, Life, 0.85f)); lastSpawn = ms; }
                    }
                    else travel = 0;
                    last = c; have = ok; wasDown = down;
                    // --- umur riak ---
                    int j = 0;
                    for (int i = 0; i < n; i++) { drops[i].Age += dt; if (drops[i].Age < drops[i].Life) drops[j++] = drops[i]; }
                    for (int i = j; i < n; i++) drops[i] = null;
                    n = j;
                    if (flow) fl.Step(dt);
                    bool alive = flow ? !fl.Empty : n > 0;
                    int iv = alive || !lastBox.IsEmpty ? (flow && ms - lastMove > 400 ? 33 : 16) : 40;
                    if (tm.Interval != iv) tm.Interval = iv;
                    if (!alive && lastBox.IsEmpty)
                    {
                        if (shown) { ShowWindow(w.Handle, 0); shown = false; }
                        return;
                    }

                    // --- gambar: kotak = riak sekarang + kotak sebelumnya (bekasnya ikut dibersihkan dalam satu gambar) ---
                    Rectangle vs = SystemInformation.VirtualScreen;
                    Rectangle nb = Rectangle.Empty;
                    if (flow) nb = fl.Bounds();
                    else for (int i = 0; i < n; i++) nb = nb.IsEmpty ? Painter.Bounds(drops[i]) : Rectangle.Union(nb, Painter.Bounds(drops[i]));
                    nb = alive ? Rectangle.Intersect(nb, vs) : Rectangle.Empty;
                    Rectangle box = lastBox.IsEmpty ? nb : nb.IsEmpty ? lastBox : Rectangle.Union(nb, lastBox);
                    if (box.Width <= 0 || box.Height <= 0) { lastBox = Rectangle.Empty; LiveWall.RippleBox(Rectangle.Empty); return; }
                    uint[] bg; int bw, bh, bx, by; bool live;
                    if (!Background(ms, out bg, out bw, out bh, out bx, out by, out live)) return;
                    p.Box = box;
                    if (flow) fl.Compose(p, bg, bw, bh, bx, by); else { p.Field(drops, n); p.Compose(bg, bw, bh, bx, by); }
                    if (live)
                    {
                        // di atas wallpaper bergerak: gambar langsung ke jendelanya, tanpa jendela sendiri -> tidak ada kotak
                        if (shown) { ShowWindow(w.Handle, 0); shown = false; }
                        IntPtr lw = LiveWall.HostHandle;
                        PT pos = new PT(); pos.X = box.X; pos.Y = box.Y; ScreenToClient(lw, ref pos);
                        LiveWall.RippleBox(alive ? new Rectangle(pos.X, pos.Y, box.Width, box.Height) : Rectangle.Empty);
                        BlitTo(lw, pos.X, pos.Y, p, box.Width, box.Height);
                    }
                    else
                    {
                        LiveWall.RippleBox(Rectangle.Empty);
                        w.W = box.Width; w.H = box.Height;
                        PT pos = new PT(); pos.X = box.X; pos.Y = box.Y; ScreenToClient(parent, ref pos);
                        SetWindowPos(w.Handle, IntPtr.Zero, pos.X, pos.Y, box.Width, box.Height, 0x0004 | 0x0010 | 0x0008);   // tanpa z, aktivasi, redraw
                        w.Blit();
                        if (!shown) { ShowWindow(w.Handle, 8); shown = true; w.Blit(); }   // SW_SHOWNA
                        if (!alive) { ShowWindow(w.Handle, 0); shown = false; }
                    }
                    lastBox = nb;
                }
                catch (Exception ex) { Log.Write("riak wallpaper: " + ex.Message); tm.Stop(); Application.ExitThread(); }
            };
            tm.Start();
            Application.Run();
            tm.Dispose();
            Hwnd = IntPtr.Zero; LiveWall.RippleBox(Rectangle.Empty);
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
