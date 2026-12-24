using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using WM = System.Windows.Media;
using WMI = System.Windows.Media.Imaging;

namespace LiquidMac
{
    // Foto > Timpa: tanggal, lokasi, data kamera, keterangan, dan profil warna berkas asli disalin ke hasil suntingan.
    // Bloknya disalin apa adanya; yang disesuaikan hanya orientasi (piksel sudah diputar), ukuran, dan gambar kecil
    // tersemat (dibuang: masih memperlihatkan foto sebelum disunting, termasuk bagian yang sudah dipotong).
    internal static class PhotoMeta
    {
        private static readonly Encoding Raw = Encoding.GetEncoding(28591);   // satu byte = satu karakter, bolak-balik tanpa berubah

        // file = hasil suntingan yang baru ditulis (belum menggantikan src).
        public static void Carry(string src, string file, string ext, Bitmap edited)
        {
            byte[] a = File.ReadAllBytes(src), r = null;
            if (a.Length > 3 && a[0] == 0xFF && a[1] == 0xD8) { if (ext == ".jpg" || ext == ".jpeg" || ext == ".jpe" || ext == ".jfif") r = Jpeg(a, File.ReadAllBytes(file), edited.Width, edited.Height); }
            else if (a.Length > 33 && a[0] == 0x89 && a[1] == 0x50) { if (ext == ".png") r = Png(a, File.ReadAllBytes(file), edited.Width, edited.Height); }
            else if (ext == ".tif" || ext == ".tiff") r = Tiff(a, edited);
            if (r != null) File.WriteAllBytes(file, r);
        }

        private static bool Is(byte[] b, int at, string s)
        {
            if (at + s.Length > b.Length) return false;
            for (int i = 0; i < s.Length; i++) if (b[at + i] != s[i]) return false;
            return true;
        }
        private static byte[] Part(byte[] b, int at, int n) { byte[] r = new byte[n]; Buffer.BlockCopy(b, at, r, 0, n); return r; }

        // ---------- JPEG: blok APP disisipkan setelah kepala JFIF ----------
        private static byte[] Jpeg(byte[] a, byte[] b, int w, int h)
        {
            List<byte[]> keep = new List<byte[]>(); bool icc = false;
            for (int i = 2; i + 4 <= a.Length && a[i] == 0xFF; )
            {
                int m = a[i + 1];
                if (m == 0xFF) { i++; continue; }
                if (m == 0xDA || m == 0xD9) break;   // mulai data gambar
                int len = (a[i + 2] << 8 | a[i + 3]) + 2; if (len < 4 || i + len > a.Length) break;
                byte[] s = Part(a, i, len); i += len;
                if (m == 0xE1 && Is(s, 4, "Exif\0\0")) { if (!Exif(s, 10, w, h)) continue; }
                else if (m == 0xE1 && Is(s, 4, "http://ns.adobe.com/xap/1.0/\0")) s = Xmp(s);
                else if (m == 0xE2 && Is(s, 4, "ICC_PROFILE\0") && len > 38) { if (s[16] == 1) icc = Is(s, 34, "RGB "); if (!icc) continue; }   // hasil selalu RGB: profil CMYK/abu-abu tidak cocok
                else if (m == 0xE2 && Is(s, 4, "ICC_PROFILE\0") && icc) { }
                else if (m == 0xED && Is(s, 4, "Photoshop 3.0\0")) { s = Iptc(s); if (s == null) continue; }
                else if (m != 0xFE) continue;        // komentar ikut; blok lain (gambar kedua, peta HDR) menunjuk data yang tidak ada lagi
                keep.Add(s);
            }
            if (keep.Count == 0) return null;
            int p = 2; while (p + 4 <= b.Length && b[p] == 0xFF && b[p + 1] == 0xE0) p += (b[p + 2] << 8 | b[p + 3]) + 2;
            using (MemoryStream o = new MemoryStream(b.Length + 65536))
            {
                o.Write(b, 0, p); foreach (byte[] s in keep) o.Write(s, 0, s.Length); o.Write(b, p, b.Length - p); return o.ToArray();
            }
        }

        // Blok Photoshop: hanya bagian IPTC (keterangan, tanggal, kota) yang ikut; bagian lain bisa berisi gambar kecil lama.
        private static byte[] Iptc(byte[] s)
        {
            for (int i = 18; i + 12 <= s.Length && Is(s, i, "8BIM"); )
            {
                int name = (s[i + 6] + 2) & ~1, at = i + 6 + name; if (at + 4 > s.Length) break;
                int n = s[at] << 24 | s[at + 1] << 16 | s[at + 2] << 8 | s[at + 3], end = at + 4 + n; if (n < 0 || end > s.Length) break;
                if (s[i + 4] == 4 && s[i + 5] == 4)
                {
                    byte[] r = new byte[18 + (end - i) + (n & 1)]; Buffer.BlockCopy(s, 0, r, 0, 18); Buffer.BlockCopy(s, i, r, 18, end - i);
                    r[2] = (byte)((r.Length - 2) >> 8); r[3] = (byte)(r.Length - 2); return r;
                }
                i = end + (n & 1);
            }
            return null;
        }

        // ---------- PNG: potongan teks, EXIF, dan profil warna disisipkan setelah IHDR ----------
        private static byte[] Png(byte[] a, byte[] b, int w, int h)
        {
            List<byte[]> keep = new List<byte[]>(); bool icc = false;
            foreach (byte[] c in Chunks(a))
            {
                string t = Raw.GetString(c, 4, 4); byte[] k = c;
                if (t == "eXIf") { if (!Exif(k, 8, w, h)) continue; Crc(k); }
                else if (t == "iTXt") { k = Xmp(k); Crc(k); }
                else if (t == "iCCP") { if ((a[25] & 2) == 0) continue; icc = true; }   // profil abu-abu tidak cocok untuk hasil RGB
                else if (t != "tEXt" && t != "zTXt") continue;
                keep.Add(k);
            }
            if (keep.Count == 0) return null;
            using (MemoryStream o = new MemoryStream(b.Length + 65536))
            {
                o.Write(b, 0, 8); bool head = true;
                foreach (byte[] c in Chunks(b))
                {
                    string t = Raw.GetString(c, 4, 4);
                    if (icc && (t == "sRGB" || t == "gAMA" || t == "cHRM" || t == "iCCP")) continue;   // digantikan profil asli
                    o.Write(c, 0, c.Length);
                    if (head) { head = false; foreach (byte[] k in keep) o.Write(k, 0, k.Length); }
                }
                return o.ToArray();
            }
        }

        private static List<byte[]> Chunks(byte[] b)
        {
            List<byte[]> r = new List<byte[]>();
            for (int i = 8; i + 12 <= b.Length; )
            {
                long n = ((long)b[i] << 24 | (long)b[i + 1] << 16 | (long)b[i + 2] << 8 | b[i + 3]) + 12; if (i + n > b.Length) break;
                r.Add(Part(b, i, (int)n)); i += (int)n;
            }
            return r;
        }

        private static void Crc(byte[] c)
        {
            uint x = 0xFFFFFFFF; int n = c.Length - 4;
            for (int i = 4; i < n; i++) { x ^= c[i]; for (int k = 0; k < 8; k++) x = (x & 1) != 0 ? 0xEDB88320 ^ (x >> 1) : x >> 1; }
            x ^= 0xFFFFFFFF; c[n] = (byte)(x >> 24); c[n + 1] = (byte)(x >> 16); c[n + 2] = (byte)(x >> 8); c[n + 3] = (byte)x;
        }

        // ---------- XMP: diganti dengan teks sama panjang, jadi ukuran blok tetap ----------
        private static byte[] Xmp(byte[] s)
        {
            string x = Raw.GetString(s);
            x = Regex.Replace(x, "(tiff:Orientation(?:=[\"']|>))[2-8]", "${1}1");
            x = Regex.Replace(x, "((?:MotionPhoto|MicroVideo)(?:=[\"']|>))1", "${1}0");   // video yang menempel pada foto tidak ikut tersimpan
            x = Regex.Replace(x, "(GImg:image(?:=[\"']|>))([^<\"']+)", delegate (Match m) { return m.Groups[1].Value + new string(' ', m.Groups[2].Length); });
            return Raw.GetBytes(x);
        }

        // ---------- EXIF (susunan TIFF mulai di t), diubah di tempat ----------
        private static int U(byte[] b, int at, int n, bool le)
        {
            int v = 0; for (int i = 0; i < n; i++) v = v << 8 | b[le ? at + n - 1 - i : at + i]; return v;
        }
        private static void Set(byte[] b, int at, int n, bool le, int v) { for (int i = 0; i < n; i++) b[le ? at + i : at + n - 1 - i] = (byte)(v >> (8 * i)); }
        private static void SetTag(byte[] b, int e, bool le, int v)
        {
            int type = U(b, e + 2, 2, le); if (type == 4) Set(b, e + 8, 4, le, v); else if (type == 3 && v < 65536) Set(b, e + 8, 2, le, v);
        }

        private static bool Exif(byte[] b, int t, int w, int h)
        {
            if (!Is(b, t, "II*\0") && !Is(b, t, "MM\0*")) return false;
            bool le = b[t] == 'I'; int sub = 0, next = Dir(b, t, U(b, t + 4, 4, le), le, delegate (int tag, int e)
            {
                if (tag == 0x0112) SetTag(b, e, le, 1); else if (tag == 0x0100) SetTag(b, e, le, w); else if (tag == 0x0101) SetTag(b, e, le, h); else if (tag == 0x8769) sub = U(b, e + 8, 4, le);
            });
            if (next < 0) return false;
            Dir(b, t, sub, le, delegate (int tag, int e) { if (tag == 0xA002) SetTag(b, e, le, w); else if (tag == 0xA003) SetTag(b, e, le, h); });
            int thumb = U(b, next, 4, le); Set(b, next, 4, le, 0); int from = 0, size = 0;
            Dir(b, t, thumb, le, delegate (int tag, int e) { if (tag == 0x0201 || tag == 0x0111) from = U(b, e + 8, 4, le); else if (tag == 0x0202 || tag == 0x0117) size = U(b, e + 8, U(b, e + 2, 2, le) == 3 ? 2 : 4, le); });
            if (from > 8 && size > 0 && size <= b.Length && t + from <= b.Length - size) Array.Clear(b, t + from, size);
            return true;
        }

        // Baca satu daftar tag; hasilnya letak penunjuk daftar berikutnya, atau -1 bila tidak terbaca.
        private static int Dir(byte[] b, int t, int off, bool le, Action<int, int> tag)
        {
            if (off < 8 || off > b.Length - t - 2) return -1;
            int d = t + off, n = U(b, d, 2, le), end = d + 2 + n * 12; if (end + 4 > b.Length) return -1;
            for (int e = d + 2; e < end; e += 12) tag(U(b, e, 2, le), e);
            return end;
        }

        // ---------- TIFF: ditulis lewat WIC dengan tag asli; halaman lain ikut ----------
        private static byte[] Tiff(byte[] a, Bitmap o)
        {
            WMI.BitmapDecoder dec = WMI.BitmapDecoder.Create(new MemoryStream(a), WMI.BitmapCreateOptions.PreservePixelFormat | WMI.BitmapCreateOptions.IgnoreColorProfile, WMI.BitmapCacheOption.OnLoad);
            WMI.BitmapFrame f = dec.Frames[0]; WMI.BitmapSource bs;
            BitmapData bd = o.LockBits(new Rectangle(0, 0, o.Width, o.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { bs = WMI.BitmapSource.Create(o.Width, o.Height, f.DpiX, f.DpiY, WM.PixelFormats.Bgra32, null, bd.Scan0, bd.Stride * o.Height, bd.Stride); } finally { o.UnlockBits(bd); }
            WMI.BitmapMetadata md = f.Metadata == null ? null : (WMI.BitmapMetadata)f.Metadata.Clone();
            if (md != null && md.ContainsQuery("/ifd/{ushort=274}")) md.SetQuery("/ifd/{ushort=274}", (ushort)1);
            bool rgb = f.Format != WM.PixelFormats.Cmyk32 && f.Format != WM.PixelFormats.Gray8 && f.Format != WM.PixelFormats.Gray16 && f.Format != WM.PixelFormats.BlackWhite;
            WMI.TiffBitmapEncoder enc = new WMI.TiffBitmapEncoder(); enc.Frames.Add(WMI.BitmapFrame.Create(bs, null, md, rgb ? f.ColorContexts : null));
            for (int i = 1; i < dec.Frames.Count; i++) enc.Frames.Add(dec.Frames[i]);
            using (MemoryStream r = new MemoryStream()) { enc.Save(r); return r.ToArray(); }
        }
    }
}
