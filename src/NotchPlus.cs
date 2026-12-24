// LiquidMac - fitur notch tambahan: Rak File, Riwayat Clipboard, Waktu Salat, Baterai, Unduhan, Agenda, Earbuds Bluetooth.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace LiquidMac
{
    internal sealed partial class NotchForm
    {
        private static bool OnShelf { get { return Settings.Get("NotchShelf", true); } }
        private static bool OnClip { get { return Settings.Get("NotchClip", true); } }
        private static bool OnSalat { get { return Settings.Get("NotchSalat", true); } }
        private static bool OnBattery { get { return Settings.Get("NotchBattery", true); } }
        private static bool OnDownloads { get { return Settings.Get("NotchDownloads", true); } }
        private static bool OnAgenda { get { return Settings.Get("NotchAgenda", true); } }
        private static bool OnBuds { get { return Settings.Get("NotchBuds", true); } }

        private void PlusInit()
        {
            AllowDrop = true;
            DragEnter += ShelfDragEnter;
            DragOver += delegate (object s, DragEventArgs e) { e.Effect = _shelfDrag ? DragDropEffects.Copy : DragDropEffects.None; };
            DragLeave += delegate { _shelfDrag = false; Dirty = true; };
            DragDrop += ShelfDrop;
            if (Program.SnapshotDir != null) return;
            ShelfLoad();
            BudsStart();
            DlStart();
        }

        private void PlusHandle()
        {
            if (Program.SnapshotDir != null) return;
            try { AddClipboardFormatListener(Handle); } catch (Exception ex) { Log.Write("clipboard listener: " + ex.Message); }
        }

        private void PlusCard(List<string> c)
        {
            if (OnShelf) c.Add("shelf");
            if (OnClip) c.Add("clip");
            if (OnSalat) c.Add("salat");
            if (OnAgenda) c.Add("agenda");
        }

        private bool DrawPlusCard(string id, float x, float w, int alpha)
        {
            switch (id)
            {
                case "shelf": DrawShelfCard(x, w, alpha); return true;
                case "clip": DrawClipCard(x, w, alpha); return true;
                case "salat": DrawSalatCard(x, w, alpha); return true;
                case "agenda": DrawAgendaCard(x, w, alpha); return true;
            }
            return false;
        }

        private static Color[] PlusAura(string card)
        {
            switch (card)
            {
                case "shelf": return new Color[] { Color.FromArgb(60, 130, 245), Color.FromArgb(70, 200, 230), Color.FromArgb(120, 90, 235) };
                case "clip": return new Color[] { Color.FromArgb(150, 90, 235), Color.FromArgb(230, 80, 160), Color.FromArgb(70, 110, 240) };
                case "salat": return new Color[] { Color.FromArgb(30, 170, 120), Color.FromArgb(40, 140, 200), Color.FromArgb(200, 170, 60) };
                case "agenda": return new Color[] { Color.FromArgb(235, 70, 70), Color.FromArgb(60, 120, 240), Color.FromArgb(240, 150, 50) };
            }
            return null;
        }

        // ---------- HUD tambahan (antre bila island sedang menampilkan hal lain) ----------
        private sealed class PlusHud { public string Hud, Text; public float Val; public int Left; }
        private readonly Queue<PlusHud> _plusQ = new Queue<PlusHud>();
        private void ShowPlusHud(string hud, string text, float val, int left)
        {
            if (_hud == null || _hud == "vol" || _hud == "bright" || _hud == hud)
            {
                _hud = hud; _hudText = text; _hudVal = val; _hudLeft = left; _plusStart = _tick;
                if (Program.SnapshotDir == null && Settings.Get("IslandHoverSound", true)) IslandTick.Play();
                Dirty = true; return;
            }
            PlusHud p = new PlusHud(); p.Hud = hud; p.Text = text; p.Val = val; p.Left = left;
            while (_plusQ.Count >= 4) _plusQ.Dequeue();
            _plusQ.Enqueue(p);
        }
        private int _plusStart;
        private string _plusPrevHud;

        private bool PlusFrame()
        {
            bool dirty = false;
            if (_hud == "charge" && _plusPrevHud != "charge") _plusStart = _tick;
            _plusPrevHud = _hud;
            if (_hud == "charge" && OnBattery && _tick - _plusStart < 80) dirty = true;   // animasi isi daya
            if (_hud == "lowbat" || _hud == "buds" || _hud == "salat") { if (_tick % 3 == 0) dirty = true; }
            if (_hud == null && _plusQ.Count > 0 && !_expanded) { PlusHud p = _plusQ.Dequeue(); ShowPlusHud(p.Hud, p.Text, p.Val, p.Left); dirty = true; }
            if (_tick % 30 == 0) DlPoll();
            if (DlActive && _tick % 2 == 0) dirty = true;
            if (_tick % 60 == 7)
            {
                BatteryCheck();
                SalatCheck();
                if (OnAgenda) { AgendaRefresh(false); AgendaCheck(); }
                if (_expanded && (_card == "salat" || _card == "agenda" || _card == "clip")) dirty = true;
            }
            if (_clipFlash > 0) { _clipFlash = Math.Max(0, _clipFlash - 0.02f); dirty = true; }
            return dirty;
        }

        private bool PlusClick(string k)
        {
            if (k == "shelfclr") { _shelf.Clear(); ShelfSave(); SoundKit.Feedback(); Dirty = true; return true; }
            if (k.StartsWith("shelfx")) { int i; if (int.TryParse(k.Substring(6), out i) && i < _shelf.Count) { _shelf.RemoveAt(i); ShelfSave(); SoundKit.Feedback(); } Dirty = true; return true; }
            if (k.StartsWith("shelf")) { int i; if (int.TryParse(k.Substring(5), out i)) ShelfOut(i); return true; }
            if (k == "clipclr") { foreach (ClipItem c in _clips) DisposeClip(c); _clips.Clear(); SoundKit.Feedback(); Dirty = true; return true; }
            if (k.StartsWith("clip")) { int i; if (int.TryParse(k.Substring(4), out i) && i < _clips.Count) ClipUse(i); return true; }
            if (k == "dlopen") { string f = _dlDone; _hud = null; _hudLeft = 0; Dirty = true; if (f != null) Shell.Run("explorer.exe", "/select,\"" + f + "\""); return true; }
            if (k.StartsWith("agrow"))
            {
                int i; List<AgItem> l = AgendaList();
                if (int.TryParse(k.Substring(5), out i) && i < l.Count && l[i].Tag != null) ViewReminder(l[i].Tag, true);
                return true;
            }
            if (k == "salatloc") { _sTry = DateTime.MinValue; SalatLoc(true); Dirty = true; return true; }
            return false;
        }

        private void PlusText(string s, Font f, Brush b, float x, float y) { G.DrawString(s, f, b, (float)Math.Round(x), (float)Math.Round(y)); }

        private void LinkRight(string id, string text, float x, float w, int alpha)
        {
            SizeF az = G.MeasureString(text, _labelFont);
            RectangleF ar = new RectangleF(x + w - Ui.Pf(22) - az.Width, Ui.Pf(12), az.Width + Ui.Pf(4), az.Height + Ui.Pf(2));
            using (SolidBrush blue = new SolidBrush(Color.FromArgb((int)(alpha * (_btnHover == id ? 1.0 : 0.85)), 100, 175, 255)))
                G.DrawString(text, _labelFont, blue, (float)Math.Round(ar.X), Ui.P(14));
            _btn[id] = ar;
        }

        // =====================================================================
        // 1) RAK FILE: seret file ke notch untuk disimpan sementara, seret keluar kapan saja
        // =====================================================================
        private static readonly List<string> _shelf = new List<string>();
        private readonly Dictionary<string, Bitmap> _shelfIco = new Dictionary<string, Bitmap>();
        private bool _shelfDrag, _shelfOut;
        private static string ShelfFile { get { return Path.Combine(Log.Dir, "shelf.txt"); } }

        private static void ShelfLoad()
        {
            _shelf.Clear();
            try
            {
                if (File.Exists(ShelfFile))
                    foreach (string l in File.ReadAllLines(ShelfFile, Encoding.UTF8))
                        if (l.Length > 0 && !_shelf.Contains(l) && (File.Exists(l) || Directory.Exists(l))) _shelf.Add(l);
            }
            catch (Exception ex) { Log.Write("rak: " + ex.Message); }
        }
        private static void ShelfSave()
        {
            if (Program.SnapshotDir != null) return;
            try { File.WriteAllLines(ShelfFile, _shelf.ToArray(), Encoding.UTF8); } catch (Exception ex) { Log.Write("rak simpan: " + ex.Message); }
        }

        private void ShelfDragEnter(object s, DragEventArgs e)
        {
            if (!OnShelf || _shelfOut || !e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.None; return; }
            e.Effect = DragDropEffects.Copy;
            _shelfDrag = true;
            if (_expanded) { if (_card != "shelf") { _card = "shelf"; _slide = 0; } }
            else _wantCard = "shelf";
            _pinned = true;
            Dirty = true;
        }

        private void ShelfDrop(object s, DragEventArgs e)
        {
            bool was = _shelfDrag; _shelfDrag = false;
            if (!was) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            foreach (string f in files) { _shelf.Remove(f); _shelf.Insert(0, f); }
            while (_shelf.Count > 12) _shelf.RemoveAt(_shelf.Count - 1);
            ShelfSave();
            SoundKit.Feedback();
            _card = "shelf"; _slide = 0;
            Dirty = true;
        }

        // Klik = buka berkas; seret = salin ke tempat tujuan (berkas asli tidak dipindahkan).
        private void ShelfOut(int i)
        {
            if (i < 0 || i >= _shelf.Count) return;
            string f = _shelf[i];
            if (!File.Exists(f) && !Directory.Exists(f)) { _shelf.RemoveAt(i); ShelfSave(); Dirty = true; return; }
            Point p0 = Cursor.Position;
            DataObject d = new DataObject();
            StringCollection sc = new StringCollection(); sc.Add(f);
            d.SetFileDropList(sc);
            _shelfOut = true; _press = 0;
            DragDropEffects r = DragDropEffects.None;
            try { r = DoDragDrop(d, DragDropEffects.Copy | DragDropEffects.Link); }
            catch (Exception ex) { Log.Write("rak seret: " + ex.Message); }
            finally { _shelfOut = false; }
            Point p1 = Cursor.Position;
            if (r == DragDropEffects.None && Math.Abs(p1.X - p0.X) < 6 && Math.Abs(p1.Y - p0.Y) < 6) { _pinned = false; Shell.Run(f, null); }
            if (!File.Exists(f) && !Directory.Exists(f)) { _shelf.Remove(f); ShelfSave(); }
            Dirty = true;
        }

        private Bitmap ShelfIcon(string f)
        {
            Bitmap b;
            if (_shelfIco.TryGetValue(f, out b)) return b;
            b = null;
            try { b = ShellImage.Get(f, Ui.P(64), 0); } catch { }
            if (b == null) try { b = ShellImage.Get(f, Ui.P(64)); } catch { }
            if (b == null && File.Exists(f)) try { using (Icon ic = Icon.ExtractAssociatedIcon(f)) b = ic.ToBitmap(); } catch { }
            if (_shelfIco.Count > 40) { foreach (Bitmap o in _shelfIco.Values) if (o != null) o.Dispose(); _shelfIco.Clear(); }
            _shelfIco[f] = b;
            return b;
        }

        private void DrawShelfCard(float x, float w, int alpha)
        {
            CardTitle(L.T("Rak File"), x, alpha);
            if (_shelf.Count > 0) LinkRight("shelfclr", L.T("Hapus semua"), x, w, alpha);
            RectangleF area = new RectangleF(x + Ui.Pf(16), Ui.Pf(36), w - Ui.Pf(32), Ui.Pf(104));
            using (SolidBrush white = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255)))
            using (SolidBrush soft = new SolidBrush(Color.FromArgb((int)(alpha * 0.66), 215, 218, 228)))
            {
                if (_shelf.Count == 0 || _shelfDrag)
                {
                    Color bc = _shelfDrag ? Color.FromArgb(alpha, 100, 175, 255) : Color.FromArgb((int)(alpha * 0.35), 255, 255, 255);
                    using (GraphicsPath p = Glass.Round(area, Ui.Pf(14)))
                    {
                        if (_shelfDrag) using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(alpha * 0.14), 100, 175, 255))) G.FillPath(hb, p);
                        using (Pen pen = new Pen(bc, Ui.Pf(1.6f))) { pen.DashStyle = DashStyle.Dash; G.DrawPath(pen, p); }
                    }
                }
                if (_shelf.Count == 0)
                {
                    using (SolidBrush ib = new SolidBrush(_shelfDrag ? Color.FromArgb(alpha, 100, 175, 255) : Color.FromArgb((int)(alpha * 0.8), 230, 232, 240)))
                        Glyphs.Draw(G, "", _gl, ib, new RectangleF(area.X, area.Y + Ui.Pf(14), area.Width, Ui.Pf(30)));
                    string t1 = _shelfDrag ? L.T("Lepaskan untuk menyimpan di rak") : L.T("Seret file ke sini untuk disimpan sementara");
                    string t2 = L.T("Lalu seret keluar ke folder, chat, atau email kapan saja");
                    SizeF s1 = G.MeasureString(t1, _subFont), s2 = G.MeasureString(t2, _labelFont);
                    PlusText(t1, _subFont, white, area.X + (area.Width - s1.Width) / 2f, area.Y + Ui.Pf(50));
                    PlusText(t2, _labelFont, soft, area.X + (area.Width - s2.Width) / 2f, area.Y + Ui.Pf(72));
                    return;
                }
                int max = 6, n = Math.Min(max, _shelf.Count);
                float tw = Ui.Pf(64);
                float tx = x + (w - n * tw) / 2f, ty = area.Y + Ui.Pf(6);
                for (int i = 0; i < n; i++)
                {
                    RectangleF tile = new RectangleF(tx + i * tw + Ui.Pf(2), ty, tw - Ui.Pf(4), Ui.Pf(86));
                    bool more = i == max - 1 && _shelf.Count > max;
                    bool hot = _btnHover == "shelf" + i || _btnHover == "shelfx" + i;
                    if (hot) using (GraphicsPath hp = Glass.Round(tile, Ui.Pf(10))) using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(alpha * 0.16), 255, 255, 255))) G.FillPath(hb, hp);
                    string f = _shelf[i];
                    RectangleF ir = new RectangleF(tile.X + (tile.Width - Ui.Pf(42)) / 2f, tile.Y + Ui.Pf(8), Ui.Pf(42), Ui.Pf(42));
                    Bitmap ic = ShelfIcon(f);
                    if (ic != null)
                    {
                        float k = Math.Min(ir.Width / ic.Width, ir.Height / ic.Height);
                        RectangleF dr = new RectangleF(ir.X + (ir.Width - ic.Width * k) / 2f, ir.Y + (ir.Height - ic.Height * k) / 2f, ic.Width * k, ic.Height * k);
                        RoundImage(ic, dr, Ui.Pf(4), alpha);
                    }
                    else Glyphs.Draw(G, Directory.Exists(f) ? "" : "", _gl, white, ir);
                    string name = more ? "+" + (_shelf.Count - max + 1) + " " + L.T("lainnya") : Path.GetFileName(f.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(name)) name = f;
                    string nm = Trim(G, name, _labelFont, tile.Width - Ui.Pf(4));
                    SizeF ns = G.MeasureString(nm, _labelFont);
                    PlusText(nm, _labelFont, hot ? white : soft, tile.X + (tile.Width - ns.Width) / 2f, tile.Y + Ui.Pf(56));
                    _btn["shelf" + i] = tile;
                    if (hot && !more)
                    {
                        RectangleF xr = new RectangleF(tile.Right - Ui.Pf(19), tile.Y + Ui.Pf(3), Ui.Pf(16), Ui.Pf(16));
                        using (SolidBrush xb = new SolidBrush(Color.FromArgb((int)(alpha * (_btnHover == "shelfx" + i ? 0.55 : 0.3)), 255, 255, 255))) G.FillEllipse(xb, xr);
                        Glyphs.Draw(G, "", Glyphs.Font(Ui.Pf(7)), white, xr);
                        _btn["shelfx" + i] = xr;
                    }
                }
            }
        }

        // =====================================================================
        // 2) RIWAYAT CLIPBOARD: hanya di memori (tidak disimpan ke disk), isi rahasia dilewati
        // =====================================================================
        private sealed class ClipItem { public string Text; public Bitmap Img, Thumb; public string[] Files; public DateTime At; }
        private readonly List<ClipItem> _clips = new List<ClipItem>();
        private int _clipSelfUntil;
        private float _clipFlash;
        private System.Windows.Forms.Timer _clipT;
        private int _clipTry;
        [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr h);

        private void ClipChanged()
        {
            if (!OnClip) return;
            int self = _clipSelfUntil - Environment.TickCount;
            if (self > 0 && self < 5000) return;   // perubahan dari kita sendiri (batas atas: TickCount berputar tiap ~50 hari)
            if (_clipT == null)
            {
                _clipT = new System.Windows.Forms.Timer(); _clipT.Interval = 150;
                _clipT.Tick += delegate { _clipT.Stop(); ClipRead(); };
            }
            _clipTry = 0; _clipT.Stop(); _clipT.Start();
        }

        private static void DisposeClip(ClipItem c)
        {
            if (c.Img != null) { c.Img.Dispose(); c.Img = null; }
            if (c.Thumb != null) { c.Thumb.Dispose(); c.Thumb = null; }
        }

        private void ClipRead()
        {
            try
            {
                IDataObject d = Clipboard.GetDataObject();
                if (d == null) return;
                string[] fm = d.GetFormats(false);
                if (Array.IndexOf(fm, "ExcludeClipboardContentFromMonitorProcessing") >= 0 || Array.IndexOf(fm, "Clipboard Viewer Ignore") >= 0) return;   // kata sandi dari pengelola sandi
                foreach (string ck in new string[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                    if (Array.IndexOf(fm, ck) >= 0)
                    {
                        MemoryStream ms = d.GetData(ck) as MemoryStream;
                        if (ms != null && ms.Length >= 4 && BitConverter.ToInt32(ms.ToArray(), 0) == 0) return;
                    }
                ClipItem it = null;
                if (d.GetDataPresent(DataFormats.UnicodeText))
                {
                    string t = d.GetData(DataFormats.UnicodeText) as string;
                    if (!string.IsNullOrEmpty(t) && t.Trim().Length > 0) { it = new ClipItem(); it.Text = t.Length > 20000 ? t.Substring(0, 20000) : t; }
                }
                else if (d.GetDataPresent(DataFormats.FileDrop))
                {
                    string[] fs = d.GetData(DataFormats.FileDrop) as string[];
                    if (fs != null && fs.Length > 0) { it = new ClipItem(); it.Files = fs; }
                }
                else if (d.GetDataPresent(DataFormats.Bitmap))
                {
                    Image im = Clipboard.GetImage();
                    if (im != null)
                    {
                        it = new ClipItem(); it.Img = new Bitmap(im); im.Dispose();
                        int th = Ui.P(40), tw = Math.Max(1, it.Img.Width * th / Math.Max(1, it.Img.Height));
                        it.Thumb = new Bitmap(it.Img, Math.Min(tw, Ui.P(80)), th);
                    }
                }
                if (it == null) return;
                it.At = DateTime.Now;
                for (int i = _clips.Count - 1; i >= 0; i--)
                    if ((it.Text != null && _clips[i].Text == it.Text) || (it.Files != null && _clips[i].Files != null && string.Join("|", _clips[i].Files) == string.Join("|", it.Files)))
                    { DisposeClip(_clips[i]); _clips.RemoveAt(i); }
                _clips.Insert(0, it);
                int imgs = 0;
                for (int i = 0; i < _clips.Count; i++)
                    if (_clips[i].Img != null && ++imgs > 3) { DisposeClip(_clips[i]); _clips.RemoveAt(i); i--; }   // gambar memakan memori: simpan 3 terakhir
                while (_clips.Count > 12) { DisposeClip(_clips[_clips.Count - 1]); _clips.RemoveAt(_clips.Count - 1); }
                Dirty = true;
            }
            catch (ExternalException)
            {
                if (++_clipTry < 4 && _clipT != null) _clipT.Start();   // clipboard sedang dikunci aplikasi lain: coba lagi
            }
            catch (Exception ex) { Log.Write("clipboard: " + ex.Message); }
        }

        private void ClipUse(int i)
        {
            ClipItem c = _clips[i];
            _clipSelfUntil = Environment.TickCount + 700;
            try
            {
                if (c.Text != null) Clipboard.SetText(c.Text);
                else if (c.Img != null) Clipboard.SetImage(c.Img);
                else if (c.Files != null) { StringCollection sc = new StringCollection(); sc.AddRange(c.Files); Clipboard.SetFileDropList(sc); }
            }
            catch (Exception ex) { _clipSelfUntil = Environment.TickCount; Log.Write("clipboard salin: " + ex.Message); return; }
            _clips.RemoveAt(i); _clips.Insert(0, c); c.At = DateTime.Now;
            _clipFlash = 1f;
            SoundKit.Feedback();
            Dirty = true;
        }

        private static string ClipLabel(ClipItem c)
        {
            if (c.Text != null) return Regex.Replace(c.Text.Trim(), "\\s+", " ");
            if (c.Files != null) return c.Files.Length == 1 ? Path.GetFileName(c.Files[0].TrimEnd('\\')) : c.Files.Length + " " + L.T("berkas") + ": " + Path.GetFileName(c.Files[0].TrimEnd('\\'));
            if (c.Img != null) return L.T("Gambar") + " " + c.Img.Width + "×" + c.Img.Height;
            return "";
        }

        private void DrawClipCard(float x, float w, int alpha)
        {
            CardTitle(L.T("Riwayat Clipboard"), x, alpha);
            if (_clips.Count > 0) LinkRight("clipclr", L.T("Hapus semua"), x, w, alpha);
            using (SolidBrush white = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255)))
            using (SolidBrush soft = new SolidBrush(Color.FromArgb((int)(alpha * 0.66), 215, 218, 228)))
            {
                if (_clips.Count == 0)
                {
                    Glyphs.Draw(G, "", _gl, soft, new RectangleF(x, Ui.Pf(44), w, Ui.Pf(30)));
                    string t1 = L.T("Teks, gambar, dan file yang Anda salin muncul di sini");
                    string t2 = L.T("Klik salah satu untuk menyalinnya lagi");
                    SizeF s1 = G.MeasureString(t1, _subFont), s2 = G.MeasureString(t2, _labelFont);
                    PlusText(t1, _subFont, white, x + (w - s1.Width) / 2f, Ui.Pf(82));
                    PlusText(t2, _labelFont, soft, x + (w - s2.Width) / 2f, Ui.Pf(104));
                    return;
                }
                float colW = (w - Ui.Pf(36)) / 2f, rowH = Ui.Pf(34);
                for (int i = 0; i < Math.Min(6, _clips.Count); i++)
                {
                    ClipItem c = _clips[i];
                    int col = i % 2, row = i / 2;
                    RectangleF r = new RectangleF(x + Ui.Pf(14) + col * (colW + Ui.Pf(8)), Ui.Pf(34) + row * (rowH + Ui.Pf(4)), colW, rowH);
                    bool hot = _btnHover == "clip" + i;
                    float fl = i == 0 ? _clipFlash : 0f;
                    using (GraphicsPath rp = Glass.Round(r, Ui.Pf(9)))
                    using (SolidBrush rb = new SolidBrush(fl > 0 ? Color.FromArgb((int)(alpha * (0.12 + 0.3 * fl)), 48, 209, 88) : Color.FromArgb((int)(alpha * (hot ? 0.2 : 0.1)), 255, 255, 255))) G.FillPath(rb, rp);
                    RectangleF ic = new RectangleF(r.X + Ui.Pf(6), r.Y + Ui.Pf(5), Ui.Pf(24), r.Height - Ui.Pf(10));
                    if (c.Thumb != null) RoundImage(c.Thumb, ic, Ui.Pf(4), alpha);
                    else Glyphs.Draw(G, c.Files != null ? "" : "", Glyphs.Font(Ui.Pf(11)), soft, ic);
                    string ago = fl > 0.05f ? L.T("Disalin") : hot ? NotifDb.Ago(c.At) : "";   // waktu hanya saat disorot: teks lebih lega
                    SizeF az = G.MeasureString(ago, _labelFont);
                    PlusText(ago, _labelFont, fl > 0.05f ? white : soft, r.Right - Ui.Pf(8) - az.Width, r.Y + (r.Height - az.Height) / 2f);
                    string lbl = Trim(G, ClipLabel(c), _subFont, r.Width - Ui.Pf(48) - (ago.Length > 0 ? az.Width : 0));
                    PlusText(lbl, _subFont, white, r.X + Ui.Pf(36), r.Y + (r.Height - _subFont.GetHeight(G)) / 2f);
                    _btn["clip" + i] = r;
                }
            }
        }

        // =====================================================================
        // 3) WAKTU SALAT: dihitung di perangkat (metode Kemenag RI: Subuh 20°, Isya 18°, Asar Syafi'i, ihtiyat 2 menit)
        // =====================================================================
        private static double _sLat = double.NaN, _sLon;
        private static string _sPlace = "";
        private static volatile int _sLocVer; private int _sVer = -1;
        private static volatile bool _sBusy;
        private static DateTime _sTry = DateTime.MinValue;
        private DateTime[] _sTimes, _sTomorrow;
        private DateTime _sDay = DateTime.MinValue, _sLast = DateTime.MinValue;
        private static readonly string[] SalatId = { "Subuh", "Dzuhur", "Ashar", "Maghrib", "Isya" };
        private static string LocFile { get { return Path.Combine(Log.Dir, "salat-lokasi.txt"); } }

        internal static void SalatSetLocation(double lat, double lon, string place) { _sLat = lat; _sLon = lon; _sPlace = place ?? ""; _sLocVer++; }

        private static void SalatLoc(bool force)
        {
            if (_sBusy) return;
            bool stale = true;
            if (double.IsNaN(_sLat))
            {
                try
                {
                    if (File.Exists(LocFile))
                    {
                        string[] p = File.ReadAllText(LocFile, Encoding.UTF8).Split('|');
                        if (p.Length >= 3)
                        {
                            _sLat = double.Parse(p[0], CultureInfo.InvariantCulture); _sLon = double.Parse(p[1], CultureInfo.InvariantCulture); _sPlace = p[2].Trim();
                            stale = (DateTime.Now - File.GetLastWriteTime(LocFile)).TotalDays > 7;
                        }
                    }
                }
                catch { }
            }
            else stale = File.Exists(LocFile) && (DateTime.Now - File.GetLastWriteTime(LocFile)).TotalDays > 7;
            if (!force && (!stale || Program.SnapshotDir != null)) return;
            if (!force && !double.IsNaN(_sLat) && !stale) return;
            if ((DateTime.Now - _sTry).TotalMinutes < 10) return;
            _sTry = DateTime.Now; _sBusy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
                    using (WebClient wc = new WebClient())
                    {
                        wc.Encoding = Encoding.UTF8;
                        wc.Headers[HttpRequestHeader.UserAgent] = "curl/8.0 LiquidMac";
                        string s = wc.DownloadString("https://wttr.in/?format=j2");
                        Match la = Regex.Match(s, "\"latitude\"\\s*:\\s*\"(-?[0-9.]+)\""), lo = Regex.Match(s, "\"longitude\"\\s*:\\s*\"(-?[0-9.]+)\"");
                        Match ar = Regex.Match(s, "\"areaName\"\\s*:\\s*\\[\\s*\\{\\s*\"value\"\\s*:\\s*\"([^\"]*)\"");
                        if (la.Success && lo.Success)
                        {
                            double a = double.Parse(la.Groups[1].Value, CultureInfo.InvariantCulture), b = double.Parse(lo.Groups[1].Value, CultureInfo.InvariantCulture);
                            string pl = ar.Success ? ar.Groups[1].Value.Replace("|", " ") : "";
                            SalatSetLocation(a, b, pl);
                            File.WriteAllText(LocFile, a.ToString(CultureInfo.InvariantCulture) + "|" + b.ToString(CultureInfo.InvariantCulture) + "|" + pl, Encoding.UTF8);
                        }
                    }
                }
                catch (Exception ex) { Log.Write("salat lokasi: " + ex.Message); }
                _sBusy = false;
            });
        }

        private static double Dsin(double d) { return Math.Sin(d * Math.PI / 180); }
        private static double Dcos(double d) { return Math.Cos(d * Math.PI / 180); }
        private static double Dtan(double d) { return Math.Tan(d * Math.PI / 180); }
        private static double Dasin(double x) { return Math.Asin(x) * 180 / Math.PI; }
        private static double Dacos(double x) { return Math.Acos(Math.Max(-1, Math.Min(1, x))) * 180 / Math.PI; }
        private static double Datan2(double y, double x) { return Math.Atan2(y, x) * 180 / Math.PI; }
        private static double Dacot(double x) { return Math.Atan(1 / x) * 180 / Math.PI; }
        private static double FixA(double a, double b) { a = a - b * Math.Floor(a / b); return a < 0 ? a + b : a; }

        private static void SunPos(double jd, out double decl, out double eqt)
        {
            double D = jd - 2451545.0;
            double g = FixA(357.529 + 0.98560028 * D, 360), q = FixA(280.459 + 0.98564736 * D, 360);
            double L = FixA(q + 1.915 * Dsin(g) + 0.020 * Dsin(2 * g), 360);
            double e = 23.439 - 0.00000036 * D;
            double ra = Datan2(Dcos(e) * Dsin(L), Dcos(L)) / 15;
            eqt = q / 15 - FixA(ra, 24);
            decl = Dasin(Dsin(e) * Dsin(L));
        }

        // Jam lokal (desimal) untuk Subuh, Dzuhur, Ashar, Maghrib, Isya.
        internal static double[] SalatHours(DateTime day, double lat, double lon, double tz)
        {
            int y = day.Year, m = day.Month, dd = day.Day;
            if (m <= 2) { y--; m += 12; }
            double A = Math.Floor(y / 100.0), B = 2 - A + Math.Floor(A / 4);
            double jd = Math.Floor(365.25 * (y + 4716)) + Math.Floor(30.6001 * (m + 1)) + dd + B - 1524.5 - lon / (15 * 24.0);
            double decl, eqt;
            // tengah hari
            SunPos(jd + 12 / 24.0, out decl, out eqt);
            double noon = FixA(12 - eqt, 24);
            double[] r = new double[5];
            double[] port = { 5 / 24.0, 12 / 24.0, 13 / 24.0, 18 / 24.0, 18 / 24.0 };
            for (int i = 0; i < 5; i++)
            {
                SunPos(jd + port[i], out decl, out eqt);
                double mid = FixA(12 - eqt, 24);
                double t;
                if (i == 1) { r[i] = mid; continue; }
                if (i == 2)
                {
                    double ang = -Dacot(1 + Dtan(Math.Abs(lat - decl)));
                    t = Dacos((-Dsin(ang) - Dsin(decl) * Dsin(lat)) / (Dcos(decl) * Dcos(lat))) / 15;
                    r[i] = mid + t; continue;
                }
                double angle = i == 0 ? 20 : i == 3 ? 0.833 : 18;
                t = Dacos((-Dsin(angle) - Dsin(decl) * Dsin(lat)) / (Dcos(decl) * Dcos(lat))) / 15;
                r[i] = i == 0 ? mid - t : mid + t;
            }
            for (int i = 0; i < 5; i++) r[i] += tz - lon / 15 + 2 / 60.0;   // ihtiyat 2 menit
            return r;
        }

        private DateTime[] SalatFor(DateTime day)
        {
            double tz = TimeZoneInfo.Local.GetUtcOffset(day.Date.AddHours(12)).TotalHours;
            double[] h = SalatHours(day.Date, _sLat, _sLon, tz);
            DateTime[] r = new DateTime[5];
            for (int i = 0; i < 5; i++) r[i] = day.Date.AddMinutes(Math.Ceiling(h[i] * 60 - 0.0001));
            return r;
        }

        private bool SalatReady()
        {
            if (double.IsNaN(_sLat)) { SalatLoc(false); if (double.IsNaN(_sLat)) { SalatLoc(true); return false; } }
            DateTime now = DateTime.Now;
            if (_sTimes == null || _sDay != now.Date || _sVer != _sLocVer) { _sVer = _sLocVer; _sDay = now.Date; _sTimes = SalatFor(now); _sTomorrow = SalatFor(now.AddDays(1)); }
            return true;
        }

        private int SalatNext(out DateTime at)
        {
            DateTime now = DateTime.Now;
            for (int i = 0; i < 5; i++) if (_sTimes[i] > now) { at = _sTimes[i]; return i; }
            at = _sTomorrow[0]; return 0;
        }

        private void SalatCheck()
        {
            if (!OnSalat) return;
            if (!SalatReady()) return;
            DateTime now = DateTime.Now;
            if (_sLast == DateTime.MinValue) { _sLast = now; return; }
            for (int i = 0; i < 5; i++)
                if (_sTimes[i] > _sLast && _sTimes[i] <= now && (now - _sTimes[i]).TotalMinutes < 2)
                    ShowPlusHud("salat", L.T(SalatId[i]), i, 60 * 8);
            _sLast = now;
        }

        private static string Span(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return L.T("kurang dari 1 mnt");
            int hh = (int)t.TotalHours, mm = (int)Math.Ceiling(t.TotalMinutes - hh * 60);
            if (mm == 60) { hh++; mm = 0; }
            return hh > 0 ? hh + " " + L.T("j") + " " + mm + " " + L.T("mnt") : mm + " " + L.T("mnt");
        }

        private void DrawSalatCard(float x, float w, int alpha)
        {
            bool ok = SalatReady();
            CardTitle(L.T("Waktu Salat") + (ok && _sPlace.Length > 0 ? "  ·  " + _sPlace : ""), x, alpha);
            using (SolidBrush white = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255)))
            using (SolidBrush soft = new SolidBrush(Color.FromArgb((int)(alpha * 0.66), 215, 218, 228)))
            using (SolidBrush green = new SolidBrush(Color.FromArgb(alpha, 70, 215, 140)))
            {
                if (!ok)
                {
                    PlusText(L.T("Mencari lokasi untuk menghitung jadwal..."), _subFont, soft, x + Ui.Pf(22), Ui.Pf(60));
                    _btn["salatloc"] = new RectangleF(x + Ui.Pf(14), Ui.Pf(40), w - Ui.Pf(28), Ui.Pf(60));
                    return;
                }
                DateTime at; int ni = SalatNext(out at);
                Glyphs.Draw(G, "", _gl, green, new RectangleF(x + Ui.Pf(20), Ui.Pf(38), Ui.Pf(30), Ui.Pf(34)));
                string big = L.T(SalatId[ni]) + "  " + at.ToString("HH:mm");
                PlusText(big, _bigFont, white, x + Ui.Pf(54), Ui.Pf(33));
                PlusText(L.T("dalam") + " " + Span(at - DateTime.Now), _subFont, green, x + Ui.Pf(56), Ui.Pf(70));
                float cw = (w - Ui.Pf(36)) / 5f, ry = Ui.Pf(98);
                for (int i = 0; i < 5; i++)
                {
                    RectangleF c = new RectangleF(x + Ui.Pf(18) + i * cw, ry, cw - Ui.Pf(6), Ui.Pf(46));
                    bool nx = i == ni;
                    bool past = !nx && _sTimes[i] <= DateTime.Now && !(ni == 0 && at.Date > DateTime.Now.Date);
                    using (GraphicsPath cp = Glass.Round(c, Ui.Pf(10)))
                    using (SolidBrush cb = new SolidBrush(nx ? Color.FromArgb((int)(alpha * 0.28), 70, 215, 140) : Color.FromArgb((int)(alpha * 0.08), 255, 255, 255))) G.FillPath(cb, cp);
                    string nm = L.T(SalatId[i]), tm = _sTimes[i].ToString("HH:mm");
                    SizeF ns = G.MeasureString(nm, _labelFont), ts = G.MeasureString(tm, _valFont);
                    Brush nb = past ? soft : white;
                    PlusText(nm, _labelFont, past ? soft : (nx ? green : soft), c.X + (c.Width - ns.Width) / 2f, c.Y + Ui.Pf(5));
                    PlusText(tm, _valFont, nb, c.X + (c.Width - ts.Width) / 2f, c.Y + Ui.Pf(22));
                }
            }
        }

        // =====================================================================
        // 4) BATERAI: animasi saat charger dicolok, peringatan baterai lemah, baterai penuh
        // =====================================================================
        private int _lowLevel = -1;
        private int _fullState = -1;   // -1 belum diketahui, 0 belum penuh, 1 sudah diberi tahu

        private void BatteryCheck()
        {
            if (!OnBattery) return;
            PowerStatus ps = SystemInformation.PowerStatus;
            if ((ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) != 0 || ps.BatteryLifePercent > 1.01f) return;
            int pct = (int)Math.Round(ps.BatteryLifePercent * 100);
            bool ac = ps.PowerLineStatus == PowerLineStatus.Online;
            int bucket = ac ? 100 : (pct <= 10 ? 10 : pct <= 20 ? 20 : 100);
            if (_lowLevel < 0) { _lowLevel = bucket; _fullState = (ac && pct >= 100) ? 1 : 0; return; }   // awal: jangan langsung memberi tahu
            if (ac)
            {
                _lowLevel = 100;
                if (pct >= 100 && _fullState == 0) { _fullState = 1; ShowPlusHud("batfull", null, 1f, 60 * 4); }
            }
            else
            {
                _fullState = 0;
                if (bucket < _lowLevel) { _lowLevel = bucket; ShowPlusHud("lowbat", null, pct / 100f, 60 * 6); }
                else if (bucket > _lowLevel) _lowLevel = bucket;
            }
        }

        private void DrawBatteryShape(RectangleF r, float frac, Color fill, int alpha)
        {
            RectangleF body = new RectangleF(r.X, r.Y, r.Width - Ui.Pf(2.5f), r.Height);
            using (GraphicsPath bp = Glass.Round(body, Ui.Pf(3)))
            using (Pen pen = new Pen(Color.FromArgb((int)(alpha * 0.55), 255, 255, 255), Ui.Pf(1.2f))) G.DrawPath(pen, bp);
            using (SolidBrush cap = new SolidBrush(Color.FromArgb((int)(alpha * 0.55), 255, 255, 255)))
                G.FillRectangle(cap, body.Right + Ui.Pf(0.6f), r.Y + r.Height * 0.32f, Ui.Pf(1.8f), r.Height * 0.36f);
            float iw = (body.Width - Ui.Pf(3)) * Math.Max(0.06f, Math.Min(1f, frac));
            using (GraphicsPath fp = Glass.Round(new RectangleF(body.X + Ui.Pf(1.5f), body.Y + Ui.Pf(1.5f), iw, body.Height - Ui.Pf(3)), Ui.Pf(1.8f)))
            using (SolidBrush fb = new SolidBrush(Color.FromArgb(alpha, fill))) G.FillPath(fb, fp);
        }

        private void HudBar(float x0, float x1, float h, float frac, Color fill, bool sheen)
        {
            RectangleF track = new RectangleF(x0, h / 2f - Ui.Pf(3), Math.Max(Ui.Pf(10), x1 - x0), Ui.Pf(6));
            using (GraphicsPath tp = Glass.Round(track, track.Height / 2)) using (SolidBrush tb = new SolidBrush(Color.FromArgb(60, 255, 255, 255))) G.FillPath(tb, tp);
            float fw = Math.Max(track.Height, track.Width * Math.Max(0f, Math.Min(1f, frac)));
            RectangleF fr = new RectangleF(track.X, track.Y, fw, track.Height);
            using (GraphicsPath fp = Glass.Round(fr, track.Height / 2))
            {
                using (SolidBrush fb = new SolidBrush(fill)) G.FillPath(fb, fp);
                if (sheen)
                {
                    float sx = fr.X + (float)((_tick * Ui.Pf(3.2f)) % (fr.Width + Ui.Pf(60))) - Ui.Pf(30);
                    Region old = G.Clip; G.SetClip(fp, CombineMode.Intersect);
                    using (LinearGradientBrush lb = new LinearGradientBrush(new RectangleF(sx - Ui.Pf(20), fr.Y, Ui.Pf(40), fr.Height), Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f))
                    {
                        ColorBlend cb = new ColorBlend(); cb.Positions = new float[] { 0, 0.5f, 1 };
                        cb.Colors = new Color[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(150, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) };
                        lb.InterpolationColors = cb;
                        G.FillRectangle(lb, sx - Ui.Pf(20), fr.Y, Ui.Pf(40), fr.Height);
                    }
                    G.Clip = old; old.Dispose();
                }
            }
        }

        // =====================================================================
        // 5) UNDUHAN: pantau folder Unduhan (Chrome/Edge .crdownload, Firefox .part)
        // =====================================================================
        private sealed class DlItem { public long Size; public double Rate; public int Seen, Still; }
        private readonly Dictionary<string, DlItem> _dl = new Dictionary<string, DlItem>();
        private readonly Dictionary<string, long> _dlOld = new Dictionary<string, long>();   // unduhan terbengkalai (tidak bertambah 10 menit) dan ukurannya
        private FileSystemWatcher _dlW;
        private volatile bool _dlPoke;
        private string _dlDir, _dlDone;
        [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

        private static string KnownDownloads()
        {
            IntPtr p;
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
            {
                try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        private void DlStart()
        {
            try
            {
                _dlDir = KnownDownloads();
                if (string.IsNullOrEmpty(_dlDir) || !Directory.Exists(_dlDir)) { _dlDir = null; return; }
                _dlW = new FileSystemWatcher(_dlDir);
                _dlW.IncludeSubdirectories = false;
                _dlW.NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size;
                FileSystemEventHandler h = delegate { _dlPoke = true; };
                _dlW.Created += h; _dlW.Changed += h; _dlW.Deleted += h;
                _dlW.Renamed += delegate { _dlPoke = true; };
                _dlW.EnableRaisingEvents = true;
                _dlPoke = true;
            }
            catch (Exception ex) { Log.Write("unduhan: " + ex.Message); _dlDir = null; }
        }

        private static string PartialBase(string f)
        {
            string e = Path.GetExtension(f).ToLowerInvariant();
            if (e == ".crdownload" || e == ".part" || e == ".partial" || e == ".opdownload") return f.Substring(0, f.Length - e.Length);
            return null;
        }

        private bool DlActive { get { return _dl.Count > 0 && OnDownloads; } }

        private void DlPoll()
        {
            if (!OnDownloads || _dlDir == null) { _dl.Clear(); return; }
            if (!_dlPoke && _dl.Count == 0) return;
            _dlPoke = false;
            string[] files;
            try { files = Directory.GetFiles(_dlDir); } catch { return; }
            HashSet<string> now = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                if (PartialBase(f) == null) continue;
                now.Add(f);
                DlItem it;
                long sz = 0, was; try { sz = new FileInfo(f).Length; } catch { }
                if (_dlOld.TryGetValue(f, out was)) { if (was == sz) continue; _dlOld.Remove(f); }   // jalan lagi: tampilkan lagi
                if (!_dl.TryGetValue(f, out it)) { it = new DlItem(); _dl[f] = it; }
                it.Still = it.Seen > 0 && sz == it.Size ? it.Still + 1 : 0;
                if (it.Still > 1200) { _dl.Remove(f); _dlOld[f] = sz; continue; }   // dicek tiap 0,5 dtk
                double r = Math.Max(0, (sz - it.Size) * 2.0);   // dipanggil tiap 0,5 dtk
                it.Rate = it.Seen == 0 ? 0 : it.Rate * 0.6 + r * 0.4;
                it.Size = sz; it.Seen++;
            }
            foreach (string k in new List<string>(_dl.Keys))
            {
                if (now.Contains(k)) continue;
                _dl.Remove(k);
                string fin = PartialBase(k);
                try
                {
                    if (fin != null && File.Exists(fin) && new FileInfo(fin).Length > 0)
                    {
                        _dlDone = fin;
                        ShowPlusHud("dldone", Path.GetFileName(fin), 1f, 60 * 6);
                    }
                }
                catch { }
            }
            Dirty = true;
        }

        private static string Bytes(double b)
        {
            if (b < 1024 * 1024) return Math.Max(0, Math.Round(b / 1024)).ToString("0") + " KB";
            if (b < 1024.0 * 1024 * 1024) return (b / 1024 / 1024).ToString(b < 100 * 1024 * 1024 ? "0.0" : "0") + " MB";
            return (b / 1024 / 1024 / 1024).ToString("0.00") + " GB";
        }

        private void DrawDlCollapsed(float x, float w, float h)
        {
            long sz = 0; double rate = 0;
            foreach (DlItem it in _dl.Values) { sz += it.Size; rate += it.Rate; }
            Color blue = Color.FromArgb(255, 64, 156, 255);
            float s = h - Ui.Pf(8);
            using (SolidBrush bb = new SolidBrush(blue)) Glyphs.Draw(G, "", _glS, bb, new RectangleF(x + Ui.Pf(10), (h - s) / 2f, s, s));
            string t = (_dl.Count > 1 ? _dl.Count + "×  " : "") + Bytes(sz) + (rate > 1024 ? "  ·  " + Bytes(rate) + L.T("/dtk") : "");
            SizeF ts = G.MeasureString(t, _labelFont);
            float tx = x + w - _ri - Ui.Pf(14) - ts.Width;
            using (SolidBrush wb = new SolidBrush(Color.FromArgb(235, 255, 255, 255))) G.DrawString(t, _labelFont, wb, (float)Math.Round(tx), (float)Math.Round((h - ts.Height) / 2f));
            // garis berjalan (ukuran total tidak diketahui)
            float x0 = x + Ui.Pf(16) + s, x1 = tx - Ui.Pf(10);
            if (x1 - x0 > Ui.Pf(16))
            {
                RectangleF tr = new RectangleF(x0, h / 2f - Ui.Pf(1.5f), x1 - x0, Ui.Pf(3));
                using (GraphicsPath tp = Glass.Round(tr, tr.Height / 2)) using (SolidBrush tb = new SolidBrush(Color.FromArgb(50, 255, 255, 255))) G.FillPath(tb, tp);
                float seg = tr.Width * 0.35f, ph = (float)((_tick * 0.018) % 1.0);
                float sx = tr.X - seg + (tr.Width + seg) * ph;
                RectangleF sr = RectangleF.Intersect(tr, new RectangleF(sx, tr.Y, seg, tr.Height));
                if (sr.Width > 1) using (GraphicsPath sp = Glass.Round(sr, tr.Height / 2)) using (SolidBrush sb = new SolidBrush(blue)) G.FillPath(sb, sp);
            }
        }

        // =====================================================================
        // 6) AGENDA: jadwal Outlook (bila Outlook sedang terbuka) + Pengingat LiquidMac
        // =====================================================================
        private sealed class AgItem { public DateTime At; public string Title, Where; public Reminder Tag; }
        private static List<AgItem> _agOutlook = new List<AgItem>();
        private static DateTime _agLast = DateTime.MinValue;
        private static volatile bool _agBusy;
        private readonly HashSet<string> _agWarned = new HashSet<string>();
        private DateTime _agHudAt;

        private static object Com(object o, string name, BindingFlags f, params object[] a) { return o.GetType().InvokeMember(name, f, null, o, a); }

        private static void AgendaRefresh(bool force)
        {
            if (_agBusy || Program.SnapshotDir != null) return;
            if (!force && (DateTime.Now - _agLast).TotalMinutes < 5) return;
            _agLast = DateTime.Now;
            if (Process.GetProcessesByName("OUTLOOK").Length == 0) { _agOutlook = new List<AgItem>(); return; }   // tidak membuka Outlook sendiri
            _agBusy = true;
            Thread t = new Thread(delegate ()
            {
                List<AgItem> l = new List<AgItem>();
                object app = null;
                try
                {
                    app = Marshal.GetActiveObject("Outlook.Application");
                    object ns = Com(app, "GetNamespace", BindingFlags.InvokeMethod, "MAPI");
                    object fld = Com(ns, "GetDefaultFolder", BindingFlags.InvokeMethod, 9);
                    object items = Com(fld, "Items", BindingFlags.GetProperty);
                    Com(items, "Sort", BindingFlags.InvokeMethod, "[Start]");
                    Com(items, "IncludeRecurrences", BindingFlags.SetProperty, true);
                    DateTime a = DateTime.Now.AddMinutes(-5), b = DateTime.Now.AddDays(7);
                    object res = null;
                    foreach (CultureInfo ci in new CultureInfo[] { CultureInfo.CurrentCulture, new CultureInfo("en-US") })
                    {
                        try { res = Com(items, "Restrict", BindingFlags.InvokeMethod, "[Start] >= '" + a.ToString("g", ci) + "' AND [Start] <= '" + b.ToString("g", ci) + "'"); break; }
                        catch { res = null; }
                    }
                    if (res != null)
                    {
                        object it = Com(res, "GetFirst", BindingFlags.InvokeMethod);
                        int n = 0;
                        while (it != null && n++ < 30)
                        {
                            try
                            {
                                DateTime st = (DateTime)Com(it, "Start", BindingFlags.GetProperty);
                                bool allDay = (bool)Com(it, "AllDayEvent", BindingFlags.GetProperty);
                                if (!allDay && st >= a && st <= b)
                                {
                                    AgItem ag = new AgItem(); ag.At = st;
                                    ag.Title = Convert.ToString(Com(it, "Subject", BindingFlags.GetProperty));
                                    ag.Where = Convert.ToString(Com(it, "Location", BindingFlags.GetProperty));
                                    l.Add(ag);
                                }
                            }
                            catch { }
                            it = Com(res, "GetNext", BindingFlags.InvokeMethod);
                        }
                    }
                }
                catch (Exception ex) { Log.Write("agenda outlook: " + ex.Message); }
                finally { if (app != null) try { Marshal.ReleaseComObject(app); } catch { } }
                l.Sort(delegate (AgItem p, AgItem q) { return p.At.CompareTo(q.At); });
                _agOutlook = l;
                _agBusy = false;
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        private static List<AgItem> _agTest;
        private List<AgItem> AgendaList()
        {
            List<AgItem> l = new List<AgItem>();
            if (_agTest != null) l.AddRange(_agTest);
            else
            {
                DateTime now = DateTime.Now;
                foreach (AgItem a in _agOutlook) if (a.At >= now.AddMinutes(-5)) l.Add(a);
                try { foreach (Reminder r in Reminders.All()) if (r.At >= now.AddMinutes(-1) && r.At <= now.AddDays(7)) { AgItem a = new AgItem(); a.At = r.At; a.Title = r.Text; a.Tag = r; l.Add(a); } } catch { }
            }
            l.Sort(delegate (AgItem p, AgItem q) { return p.At.CompareTo(q.At); });
            return l;
        }

        // 10 menit sebelum jadwal Outlook: island mengingatkan (Pengingat LiquidMac sudah punya alarm sendiri).
        private void AgendaCheck()
        {
            DateTime now = DateTime.Now;
            foreach (AgItem a in _agOutlook)
            {
                double m = (a.At - now).TotalMinutes;
                string key = a.At.Ticks + "|" + a.Title;
                if (m > 0 && m <= 10 && !_agWarned.Contains(key))
                {
                    _agWarned.Add(key); _agHudAt = a.At;
                    ShowPlusHud("agenda", a.Title, 0, 60 * 10);
                }
            }
        }

        private static string DayLabel(DateTime t)
        {
            DateTime d = t.Date, today = DateTime.Today;
            if (d == today) return L.T("Hari ini");
            if (d == today.AddDays(1)) return L.T("Besok");
            return t.ToString("ddd d MMM", L.En ? new CultureInfo("en-US") : new CultureInfo("id-ID"));
        }

        private void DrawAgendaCard(float x, float w, int alpha)
        {
            CardTitle(L.T("Agenda"), x, alpha);
            List<AgItem> l = AgendaList();
            using (SolidBrush white = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255)))
            using (SolidBrush soft = new SolidBrush(Color.FromArgb((int)(alpha * 0.66), 215, 218, 228)))
            {
                if (l.Count == 0)
                {
                    Glyphs.Draw(G, "", _gl, soft, new RectangleF(x, Ui.Pf(44), w, Ui.Pf(30)));
                    string t1 = L.T("Tidak ada agenda dalam 7 hari ke depan");
                    string t2 = L.T("Dari Outlook (saat terbuka) dan Pengingat LiquidMac");
                    SizeF s1 = G.MeasureString(t1, _subFont), s2 = G.MeasureString(t2, _labelFont);
                    PlusText(t1, _subFont, white, x + (w - s1.Width) / 2f, Ui.Pf(82));
                    PlusText(Trim(G, t2, _labelFont, w - Ui.Pf(30)), _labelFont, soft, x + Math.Max(Ui.Pf(15), (w - s2.Width) / 2f), Ui.Pf(104));
                    return;
                }
                float ry = Ui.Pf(34), rh = Ui.Pf(34);
                for (int i = 0; i < Math.Min(3, l.Count); i++)
                {
                    AgItem a = l[i];
                    RectangleF r = new RectangleF(x + Ui.Pf(14), ry + i * (rh + Ui.Pf(4)), w - Ui.Pf(28), rh);
                    bool hot = _btnHover == "agrow" + i && a.Tag != null;
                    using (GraphicsPath rp = Glass.Round(r, Ui.Pf(9))) using (SolidBrush rb = new SolidBrush(Color.FromArgb((int)(alpha * (hot ? 0.2 : 0.1)), 255, 255, 255))) G.FillPath(rb, rp);
                    Color bar = a.Tag != null ? Color.FromArgb(alpha, 255, 159, 10) : Color.FromArgb(alpha, 64, 156, 255);
                    using (GraphicsPath bp = Glass.Round(new RectangleF(r.X + Ui.Pf(7), r.Y + Ui.Pf(7), Ui.Pf(3.5f), r.Height - Ui.Pf(14)), Ui.Pf(1.7f))) using (SolidBrush bb = new SolidBrush(bar)) G.FillPath(bb, bp);
                    string tm = a.At.ToString("HH:mm");
                    PlusText(tm, _valFont, white, r.X + Ui.Pf(18), r.Y + Ui.Pf(4));
                    PlusText(DayLabel(a.At), _labelFont, soft, r.X + Ui.Pf(18), r.Y + Ui.Pf(18));
                    string right = i == 0 && a.At > DateTime.Now && (a.At - DateTime.Now).TotalHours < 24 ? L.T("dalam") + " " + Span(a.At - DateTime.Now) : "";
                    SizeF rz = G.MeasureString(right, _labelFont);
                    if (right.Length > 0) using (SolidBrush ab = new SolidBrush(bar)) PlusText(right, _labelFont, ab, r.Right - Ui.Pf(10) - rz.Width, r.Y + (r.Height - rz.Height) / 2f);
                    float tx = r.X + Ui.Pf(100), tmax = r.Right - tx - Ui.Pf(14) - (right.Length > 0 ? rz.Width : 0);
                    string title = (a.Title ?? "").Replace("\n", " ").Replace("\u001F", " ");
                    PlusText(Trim(G, title, _subFont, tmax), _subFont, white, tx, r.Y + Ui.Pf(3));
                    if (!string.IsNullOrEmpty(a.Where)) PlusText(Trim(G, a.Where, _labelFont, tmax), _labelFont, soft, tx, r.Y + Ui.Pf(19));
                    else if (a.Tag != null) PlusText(L.T("Pengingat"), _labelFont, soft, tx, r.Y + Ui.Pf(19));
                    _btn["agrow" + i] = r;
                }
            }
        }

        // =====================================================================
        // 7) EARBUDS BLUETOOTH: animasi + baterai saat headset/earbuds tersambung
        // =====================================================================
        [StructLayout(LayoutKind.Sequential)] private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] private struct DEVPROPKEY { public Guid fmtid; public uint pid; }
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")] private static extern IntPtr SetupDiGetClassDevs(IntPtr cls, string enumerator, IntPtr hwnd, int flags);
        [DllImport("setupapi.dll")] private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint idx, ref SP_DEVINFO_DATA d);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInstanceIdW")] private static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA d, StringBuilder id, int size, out int req);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDevicePropertyW")] private static extern bool SetupDiGetDeviceProperty(IntPtr set, ref SP_DEVINFO_DATA d, ref DEVPROPKEY key, out uint type, byte[] buf, int size, out int req, uint flags);
        [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        private sealed class BudInfo { public string Name; public bool Conn, Audio; public int Bat = -1; }
        private string _budsAddr;

        private static DEVPROPKEY Key(string g, uint pid) { DEVPROPKEY k = new DEVPROPKEY(); k.fmtid = new Guid(g); k.pid = pid; return k; }
        private static readonly DEVPROPKEY KName = Key("b725f130-47ef-101a-a5f1-02608c9eebac", 10);
        private static readonly DEVPROPKEY KConn = Key("83DA6326-97A6-4088-9453-A1923F573B29", 15);
        private static readonly DEVPROPKEY KBat = Key("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);

        private static byte[] Prop(IntPtr set, ref SP_DEVINFO_DATA d, DEVPROPKEY k, out uint type)
        {
            byte[] buf = new byte[512]; int req;
            if (!SetupDiGetDeviceProperty(set, ref d, ref k, out type, buf, buf.Length, out req, 0)) return null;
            if (req < buf.Length) Array.Resize(ref buf, req);
            return buf;
        }

        internal static Dictionary<string, object[]> BudsDebug() { Dictionary<string, object[]> o = new Dictionary<string, object[]>(); foreach (KeyValuePair<string, BudInfo> kv in BudsScan()) o[kv.Key] = new object[] { kv.Value.Name, kv.Value.Conn, kv.Value.Audio, kv.Value.Bat }; return o; }

        private static Dictionary<string, BudInfo> BudsScan()
        {
            Dictionary<string, BudInfo> m = new Dictionary<string, BudInfo>();
            IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, "BTHENUM", IntPtr.Zero, 0x2 | 0x4);   // PRESENT | ALLCLASSES
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return m;
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                StringBuilder sb = new StringBuilder(512);
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref d); i++)
                {
                    int req; sb.Length = 0;
                    if (!SetupDiGetDeviceInstanceId(set, ref d, sb, sb.Capacity, out req)) continue;
                    string id = sb.ToString().ToUpperInvariant();
                    string addr;
                    bool dev = id.StartsWith("BTHENUM\\DEV_");
                    if (dev) { if (id.Length < 24) continue; addr = id.Substring(12, 12); }
                    else
                    {
                        string last = id.Substring(id.LastIndexOf('\\') + 1);
                        int amp = last.LastIndexOf('&'), us = last.IndexOf('_', Math.Max(0, amp));
                        if (amp < 0 || us < 0 || us - amp - 1 != 12) continue;
                        addr = last.Substring(amp + 1, 12);
                    }
                    BudInfo b;
                    if (!m.TryGetValue(addr, out b)) { b = new BudInfo(); m[addr] = b; }
                    uint type; byte[] v;
                    if (dev)
                    {
                        v = Prop(set, ref d, KName, out type);
                        if (v != null && type == 0x12) b.Name = Encoding.Unicode.GetString(v).TrimEnd('\0');
                        v = Prop(set, ref d, KConn, out type);
                        b.Conn = v != null && v.Length > 0 && v[0] != 0;
                    }
                    else if (id.Contains("{0000111E-") || id.Contains("{0000110B-")) b.Audio = true;
                    v = Prop(set, ref d, KBat, out type);
                    if (v != null && v.Length > 0 && type == 0x03 && v[0] <= 100) b.Bat = v[0];
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return m;
        }

        private void BudsStart()
        {
            Thread t = new Thread(delegate ()
            {
                Dictionary<string, BudInfo> prev = null;
                while (!IsDisposed)
                {
                    try
                    {
                        if (OnBuds && IsHandleCreated)
                        {
                            Dictionary<string, BudInfo> cur = BudsScan();
                            if (prev != null)
                                foreach (KeyValuePair<string, BudInfo> kv in cur)
                                {
                                    BudInfo o, b = kv.Value;
                                    if (!b.Audio || !b.Conn) continue;
                                    string ad = kv.Key, nm = string.IsNullOrEmpty(b.Name) ? "Bluetooth" : b.Name; int bt = b.Bat;
                                    if (!prev.TryGetValue(ad, out o) || !o.Conn)
                                        BeginInvoke((MethodInvoker)delegate { _budsAddr = ad; ShowPlusHud("buds", nm, bt / 100f, 60 * 5); });
                                    else if (o.Bat != bt && bt >= 0)
                                        BeginInvoke((MethodInvoker)delegate { if (_hud == "buds" && _budsAddr == ad) { _hudVal = bt / 100f; Dirty = true; } });
                                }
                            prev = cur;
                        }
                        else prev = null;
                    }
                    catch (Exception ex) { Log.Write("earbuds: " + ex.Message); Thread.Sleep(20000); }
                    Thread.Sleep(4000);
                }
            });
            t.IsBackground = true;
            t.Priority = ThreadPriority.BelowNormal;
            t.Start();
        }

        // ---------- gambar HUD tambahan ----------
        private bool DrawPlusHud(float x, float w, float h)
        {
            string hd = _hud;
            if (hd == "charge" && !OnBattery) return false;
            if (hd != "charge" && hd != "lowbat" && hd != "batfull" && hd != "dldone" && hd != "salat" && hd != "agenda" && hd != "buds") return false;
            RectangleF ic = new RectangleF(x + Ui.Pf(12), 0, Ui.Pf(24), h);
            float ty = (float)Math.Round((h - _valFont.GetHeight(G)) / 2f);
            using (SolidBrush white = new SolidBrush(Color.White))
            using (SolidBrush soft = new SolidBrush(Color.FromArgb(170, 225, 228, 240)))
            {
                if (hd == "charge" || hd == "batfull")
                {
                    Color green = Color.FromArgb(48, 209, 88);
                    float k = hd == "charge" ? EaseIO(Math.Min(1f, (_tick - _plusStart) / 55f)) : 1f;
                    float pulse = hd == "charge" ? (float)(0.75 + 0.25 * Math.Sin((_tick - _plusStart) * 0.15)) : 1f;
                    using (SolidBrush gb = new SolidBrush(Color.FromArgb((int)(255 * pulse), green))) Glyphs.Draw(G, hd == "charge" ? Glyphs.Bolt : "", _glS, gb, ic);
                    string label = hd == "batfull" ? "100%" : ((int)Math.Round(_hudVal * 100 * k)) + "%";
                    SizeF ls = G.MeasureString(label, _valFont);
                    float lx = (float)Math.Round(x + w - Ui.Pf(14) - ls.Width);
                    G.DrawString(label, _valFont, white, lx, (float)Math.Round((h - ls.Height) / 2f));
                    if (hd == "batfull")
                    {
                        PlusText(L.T("Baterai penuh"), _valFont, white, x + Ui.Pf(44), ty);
                        float bu = G.MeasureString(L.T("Baterai penuh"), _valFont).Width;
                        PlusText(Trim(G, L.T("Cabut charger agar baterai awet"), _labelFont, lx - (x + Ui.Pf(52) + bu) - Ui.Pf(8)), _labelFont, soft, x + Ui.Pf(52) + bu, (h - _labelFont.GetHeight(G)) / 2f);
                        return true;
                    }
                    HudBar(x + Ui.Pf(44), lx - Ui.Pf(10), h, _hudVal * k, green, true);
                    return true;
                }
                if (hd == "lowbat")
                {
                    Color red = Color.FromArgb(255, 69, 58);
                    float pulse = (float)(0.6 + 0.4 * Math.Sin((_tick - _plusStart) * 0.12));
                    DrawBatteryShape(new RectangleF(ic.X, h / 2f - Ui.Pf(6), Ui.Pf(24), Ui.Pf(12)), _hudVal, red, (int)(255 * Math.Max(0.4f, pulse)));
                    PlusText(L.T("Baterai lemah"), _valFont, white, x + Ui.Pf(44), ty);
                    string label = ((int)Math.Round(_hudVal * 100)) + "%";
                    SizeF ls = G.MeasureString(label, _valFont);
                    using (SolidBrush rb = new SolidBrush(red)) G.DrawString(label, _valFont, rb, (float)Math.Round(x + w - Ui.Pf(14) - ls.Width), ty);
                    float used = G.MeasureString(L.T("Baterai lemah"), _valFont).Width;
                    PlusText(Trim(G, L.T("Colokkan charger"), _labelFont, w - used - ls.Width - Ui.Pf(80)), _labelFont, soft, x + Ui.Pf(52) + used, (h - _labelFont.GetHeight(G)) / 2f);
                    return true;
                }
                if (hd == "dldone")
                {
                    using (SolidBrush gb = new SolidBrush(Color.FromArgb(48, 209, 88))) Glyphs.Draw(G, "", _glS, gb, ic);
                    string t = L.T("Unduhan selesai");
                    PlusText(t, _valFont, white, x + Ui.Pf(44), ty);
                    float used = G.MeasureString(t, _valFont).Width + Ui.Pf(56);
                    string nm = Trim(G, _hudText ?? "", _labelFont, w - used - Ui.Pf(16));
                    SizeF az = G.MeasureString(nm, _labelFont);
                    PlusText(nm, _labelFont, soft, x + w - Ui.Pf(16) - az.Width, (h - az.Height) / 2f);
                    _btn["dlopen"] = new RectangleF(x, 0, w, h);
                    return true;
                }
                if (hd == "salat")
                {
                    float pulse = (float)(0.7 + 0.3 * Math.Sin((_tick - _plusStart) * 0.08));
                    using (SolidBrush gb = new SolidBrush(Color.FromArgb((int)(255 * pulse), 70, 215, 140))) Glyphs.Draw(G, "", _glS, gb, ic);
                    string t = L.T("Waktu") + " " + (_hudText ?? "");
                    PlusText(t, _valFont, white, x + Ui.Pf(44), ty);
                    string tm = DateTime.Now.ToString("HH:mm");
                    int si = (int)_hudVal;
                    if (_sTimes != null && si >= 0 && si < 5) tm = _sTimes[si].ToString("HH:mm");
                    SizeF az = G.MeasureString(tm, _labelFont);
                    PlusText(tm, _labelFont, soft, x + w - Ui.Pf(16) - az.Width, (h - az.Height) / 2f);
                    return true;
                }
                if (hd == "agenda")
                {
                    using (SolidBrush bb = new SolidBrush(Color.FromArgb(64, 156, 255))) Glyphs.Draw(G, "", _glS, bb, ic);
                    TimeSpan left = _agHudAt - DateTime.Now;
                    string right = left.TotalMinutes > 0 ? Span(left) + " " + L.T("lagi") : L.T("Sekarang");
                    SizeF az = G.MeasureString(right, _labelFont);
                    using (SolidBrush bb = new SolidBrush(Color.FromArgb(64, 156, 255))) PlusText(right, _labelFont, bb, x + w - Ui.Pf(16) - az.Width, (h - az.Height) / 2f);
                    PlusText(Trim(G, _hudText ?? "", _valFont, w - az.Width - Ui.Pf(70)), _valFont, white, x + Ui.Pf(44), ty);
                    return true;
                }
                // buds
                float pop = EaseBack(Math.Min(1f, (_tick - _plusStart) / 24f));
                RectangleF bi = new RectangleF(ic.X + ic.Width * (1 - pop) / 2f, h / 2f - Ui.Pf(12) * pop, ic.Width * pop, Ui.Pf(24) * pop);
                if (pop > 0.05f) Glyphs.Draw(G, "", Glyphs.Font(Math.Max(1f, Ui.Pf(14) * pop)), white, bi);
                float rx = x + w - Ui.Pf(14);
                if (_hudVal >= 0)
                {
                    string pct = ((int)Math.Round(_hudVal * 100)) + "%";
                    SizeF ps = G.MeasureString(pct, _valFont);
                    G.DrawString(pct, _valFont, white, (float)Math.Round(rx - ps.Width), ty);
                    Color bc = _hudVal <= 0.2f ? Color.FromArgb(255, 69, 58) : Color.FromArgb(48, 209, 88);
                    DrawBatteryShape(new RectangleF(rx - ps.Width - Ui.Pf(30), h / 2f - Ui.Pf(5.5f), Ui.Pf(22), Ui.Pf(11)), _hudVal, bc, 255);
                    rx -= ps.Width + Ui.Pf(38);
                }
                else
                {
                    string c = L.T("Tersambung");
                    SizeF cs = G.MeasureString(c, _labelFont);
                    PlusText(c, _labelFont, soft, rx - cs.Width, (h - cs.Height) / 2f);
                    rx -= cs.Width + Ui.Pf(8);
                }
                PlusText(Trim(G, _hudText ?? "", _valFont, rx - (x + Ui.Pf(44)) - Ui.Pf(6)), _valFont, white, x + Ui.Pf(44), ty);
                return true;
            }
        }

        // ---------- uji tampilan (LM_NOTCHPLUS=1) ----------
        public void SnapshotPlus(string dir)
        {
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            _shelf.Clear();
            string[] sf = { Path.Combine(win, "notepad.exe"), Path.Combine(win, "Web\\Wallpaper\\Windows\\img0.jpg"), Path.Combine(win, "Fonts"), Path.Combine(win, "win.ini") };
            string se = Environment.GetEnvironmentVariable("LM_SHELF");   // promo: isi rak sendiri, path|path
            if (!string.IsNullOrEmpty(se)) sf = se.Split('|');
            foreach (string f in sf)
                if (File.Exists(f) || Directory.Exists(f)) _shelf.Add(f);
            _clips.Clear();
            string[] tx = { "Rapat tim besok jam 10 di ruang 3", "https://github.com/amarashaff/LiquidMac", "Terima kasih banyak ya, nanti saya kabari lagi", "0812-3456-7890" };
            for (int i = 0; i < tx.Length; i++) { ClipItem c = new ClipItem(); c.Text = tx[i]; c.At = DateTime.Now.AddMinutes(-i * 7); _clips.Add(c); }
            { ClipItem c = new ClipItem(); c.Img = new Bitmap(320, 180); using (Graphics g = Graphics.FromImage(c.Img)) g.Clear(Color.SteelBlue); c.Thumb = new Bitmap(c.Img, Ui.P(71), Ui.P(40)); c.At = DateTime.Now.AddMinutes(-40); _clips.Add(c); }
            SalatSetLocation(-7.5667, 110.8167, "Surakarta");
            _sTimes = null; SalatReady();
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 5; i++) sb.AppendLine(SalatId[i] + " " + _sTimes[i].ToString("yyyy-MM-dd HH:mm"));
            // pembanding: Jakarta 1 Januari 2026 (jadwal Kemenag: Subuh 04:20, Dzuhur 11:58, Ashar 15:24, Maghrib 18:15, Isya 19:30)
            double[] jk = SalatHours(new DateTime(2026, 1, 1), -6.2, 106.8167, 7);
            sb.Append("Jakarta 2026-01-01:");
            foreach (double hh in jk) { int mi = (int)Math.Ceiling(hh * 60 - 0.0001); sb.Append(" " + (mi / 60).ToString("00") + ":" + (mi % 60).ToString("00")); }
            sb.AppendLine();
            try { foreach (KeyValuePair<string, object[]> kv in BudsDebug()) sb.AppendLine("bt " + kv.Key + " " + string.Join(" | ", Array.ConvertAll(kv.Value, delegate (object o) { return Convert.ToString(o); }))); } catch (Exception ex) { sb.AppendLine("bt err " + ex.Message); }
            sb.AppendLine("unduhan: " + KnownDownloads());
            File.WriteAllText(Path.Combine(dir, "plus-info.txt"), sb.ToString());
            _agTest = new List<AgItem>();
            { AgItem a = new AgItem(); a.At = DateTime.Now.AddMinutes(25); a.Title = "Rapat koordinasi prodi"; a.Where = "Ruang Sidang Lt. 2"; _agTest.Add(a); }
            { AgItem a = new AgItem(); a.At = DateTime.Today.AddDays(1).AddHours(9); a.Title = "Kirim laporan bulanan"; a.Tag = new Reminder(); a.Tag.At = a.At; a.Tag.Text = a.Title; _agTest.Add(a); }
            { AgItem a = new AgItem(); a.At = DateTime.Today.AddDays(3).AddHours(13.5); a.Title = "Webinar kurikulum"; a.Where = "Zoom"; _agTest.Add(a); }
            foreach (string c in new string[] { "shelf", "clip", "salat", "agenda" })
            {
                _card = c; _slide = 0; _pinned = true; _expanded = true; _w = ExpW; _h = MediaExpH; _clipFlash = 0;
                Snapshot(Path.Combine(dir, "plus-" + c + ".png"));
            }
            _shelfDrag = true; _shelf.Clear(); _card = "shelf"; Snapshot(Path.Combine(dir, "plus-shelf-drag.png")); _shelfDrag = false;
            List<ClipItem> keep = new List<ClipItem>(_clips); _clips.Clear(); _card = "clip"; Snapshot(Path.Combine(dir, "plus-clip-empty.png")); _clips.AddRange(keep);
            _agTest = new List<AgItem>(); _card = "agenda"; Snapshot(Path.Combine(dir, "plus-agenda-empty.png")); _agTest = null;
            _pinned = false; _expanded = false;
            _w = HudW; _h = HudH;
            _plusStart = _tick - 200;
            _hud = "charge"; _hudVal = 0.64f; Snapshot(Path.Combine(dir, "plus-hud-charge.png"));
            _plusStart = _tick - 20; Snapshot(Path.Combine(dir, "plus-hud-charge-anim.png")); _plusStart = _tick - 200;
            _hud = "lowbat"; _hudVal = 0.18f; Snapshot(Path.Combine(dir, "plus-hud-lowbat.png"));
            _hud = "batfull"; _hudVal = 1f; Snapshot(Path.Combine(dir, "plus-hud-full.png"));
            _hud = "dldone"; _hudText = "LiquidMac-setup-v1.7.59.zip"; Snapshot(Path.Combine(dir, "plus-hud-dldone.png"));
            _hud = "salat"; _hudText = L.T("Ashar"); _hudVal = 2; Snapshot(Path.Combine(dir, "plus-hud-salat.png"));
            _hud = "agenda"; _hudText = "Rapat koordinasi prodi"; _agHudAt = DateTime.Now.AddMinutes(9.5); Snapshot(Path.Combine(dir, "plus-hud-agenda.png"));
            _hud = "buds"; _hudText = "Redmi Buds 6 Active"; _hudVal = 0.9f; Snapshot(Path.Combine(dir, "plus-hud-buds.png"));
            _hudVal = -1; _hudText = "realme Buds Q"; Snapshot(Path.Combine(dir, "plus-hud-buds-nobat.png"));
            _hud = null;
            _dl.Clear(); DlItem d1 = new DlItem(); d1.Size = 48L * 1024 * 1024; d1.Rate = 3.2 * 1024 * 1024; d1.Seen = 5; _dl["x.zip.crdownload"] = d1;
            bool dlOn = OnDownloads;
            _w = MediaColW; _h = ColH; Snapshot(Path.Combine(dir, "plus-dl-collapsed.png"));
            _dl.Clear();
            _w = ColW; _h = ColH; _card = "clock";
        }
    }
}
