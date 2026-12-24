using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace LiquidMac
{
    // ============================================================
    //  CATATAN TEMPEL (StickyNote, bawaan mati): kartu catatan bergaya Stickies di desktop,
    //  di bawah semua jendela. Baris berawalan "[ ]" menjadi to-do (centang langsung di kartu), "[x]" = selesai.
    //  Isi disimpan di sticky.txt. Kartu bisa digeser; posisi di StickyX/StickyY, warna di StickyColor.
    // ============================================================
    internal sealed class StickyLine
    {
        public bool Todo, Done;
        public string Text = "";
    }

    internal static class StickyNotes
    {
        public static string FilePath { get { return Path.Combine(Log.Dir, "sticky.txt"); } }

        public static string Raw()
        {
            try { return File.Exists(FilePath) ? File.ReadAllText(FilePath, Encoding.UTF8) : ""; }
            catch { return ""; }
        }

        public static void SaveRaw(string text)
        {
            try
            {
                List<string> lines = new List<string>((text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'));
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    string t = lines[i].Trim();
                    if (t == "[ ]" || t == "[x]" || t == "[X]") lines.RemoveAt(i);   // to-do kosong dibuang
                }
                while (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
                Directory.CreateDirectory(Log.Dir);
                File.WriteAllText(FilePath, string.Join("\r\n", lines.ToArray()), new UTF8Encoding(false));
            }
            catch (Exception ex) { Log.Write("sticky save: " + ex.Message); }
        }

        public static List<StickyLine> Parse(string raw)
        {
            List<StickyLine> o = new List<StickyLine>();
            foreach (string l0 in (raw ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                string l = l0.TrimEnd();
                string t = l.TrimStart();
                if (t.StartsWith("- [")) t = t.Substring(2);
                StickyLine sl = new StickyLine();
                if (t.StartsWith("[ ]") || t.StartsWith("[]")) { sl.Todo = true; sl.Text = t.Substring(t.IndexOf(']') + 1).Trim(); }
                else if (t.StartsWith("[x]") || t.StartsWith("[X]")) { sl.Todo = true; sl.Done = true; sl.Text = t.Substring(3).Trim(); }
                else sl.Text = l;
                o.Add(sl);
            }
            while (o.Count > 0 && !o[o.Count - 1].Todo && o[o.Count - 1].Text.Trim().Length == 0) o.RemoveAt(o.Count - 1);
            return o;
        }

        public static string Join(List<StickyLine> lines)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                if (i > 0) sb.Append("\r\n");
                StickyLine l = lines[i];
                if (l.Todo) sb.Append(l.Done ? "[x] " : "[ ] ");
                sb.Append(l.Text);
            }
            return sb.ToString();
        }

        public static void Toggle(int index)
        {
            List<StickyLine> ls = Parse(Raw());
            if (index < 0 || index >= ls.Count || !ls[index].Todo) return;
            ls[index].Done = !ls[index].Done;
            SaveRaw(Join(ls));
        }

        public static void ClearDone()
        {
            List<StickyLine> ls = Parse(Raw());
            if (ls.Count == 0) return;   // kosong atau berkas sedang tidak bisa dibaca: jangan ditimpa
            ls.RemoveAll(delegate(StickyLine l) { return l.Todo && l.Done; });
            SaveRaw(Join(ls));
        }

        // Pilihan warna: nilai setting (huruf kecil) -> nama tampilan.
        public static readonly string[] ColorIds = { "kuning", "hijau", "biru", "merahmuda", "ungu", "kaca" };
        public static readonly string[] ColorNames = { "Kuning", "Hijau", "Biru", "Merah muda", "Ungu", "Kaca" };

        public static void Colors(string id, out Color top, out Color bottom, out Color ink, out Color accent)
        {
            switch (id)
            {
                case "hijau": top = Color.FromArgb(246, 200, 242, 176); bottom = Color.FromArgb(250, 168, 226, 140); ink = Color.FromArgb(30, 52, 24); accent = Color.FromArgb(52, 140, 60); break;
                case "biru": top = Color.FromArgb(246, 190, 222, 255); bottom = Color.FromArgb(250, 150, 198, 250); ink = Color.FromArgb(20, 40, 70); accent = Color.FromArgb(20, 110, 220); break;
                case "merahmuda": top = Color.FromArgb(246, 255, 206, 226); bottom = Color.FromArgb(250, 250, 170, 202); ink = Color.FromArgb(76, 24, 44); accent = Color.FromArgb(220, 50, 110); break;
                case "ungu": top = Color.FromArgb(246, 226, 208, 255); bottom = Color.FromArgb(250, 200, 174, 250); ink = Color.FromArgb(52, 30, 80); accent = Color.FromArgb(130, 70, 220); break;
                case "kaca": top = Color.FromArgb(214, 38, 40, 52); bottom = Color.FromArgb(226, 16, 17, 24); ink = Color.White; accent = Color.FromArgb(255, 159, 10); break;
                default: top = Color.FromArgb(246, 255, 242, 160); bottom = Color.FromArgb(250, 252, 222, 100); ink = Color.FromArgb(64, 52, 14); accent = Color.FromArgb(214, 140, 0); break;
            }
        }
    }

    internal sealed class StickyNoteForm : OverlayForm
    {
        private static StickyNoteForm _f;
        public static bool Enabled { get { return Settings.Get("StickyNote", false); } }
        public static void Start()
        {
            if (_f != null && !_f.IsDisposed) return;
            try { _f = new StickyNoteForm(); _f.Show(); }
            catch (Exception ex) { Log.Write("sticky: " + ex.Message); }
        }
        public static void Stop()
        {
            StickyNoteForm f = _f; _f = null;
            if (f != null && !f.IsDisposed) try { f.Close(); f.Dispose(); } catch { }
        }
        public static void Relocate() { if (_f != null && !_f.IsDisposed) _f.Reposition(); }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string c, string t);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] private static extern IntPtr SetLongPtr64(IntPtr h, int i, IntPtr v);
        [DllImport("user32.dll", EntryPoint = "SetWindowLong")] private static extern int SetLong32(IntPtr h, int i, int v);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] private static extern IntPtr GetLongPtr64(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")] private static extern int GetLong32(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
        [StructLayout(LayoutKind.Sequential)] private struct WINDOWPOS { public IntPtr hwnd, after; public int x, y, cx, cy; public uint flags; }

        private const float Pad = 26f, W = 344f, MaxH = 420f;
        private RectangleF _card;
        private readonly List<KeyValuePair<RectangleF, int>> _checks = new List<KeyValuePair<RectangleF, int>>();
        private RectangleF _add;
        private DateTime _mtime = DateTime.MinValue;
        private int _tick;
        private bool _down, _drag;
        private Point _downAt, _downLoc;
        private string _testRaw;   // uji snapshot: isi contoh, bukan sticky.txt

        protected override bool Topmost { get { return false; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                IntPtr pm = FindWindow("Progman", null);
                if (pm != IntPtr.Zero) cp.Parent = pm;
                return cp;
            }
        }

        public StickyNoteForm()
        {
            Configure((int)Math.Ceiling((W + Pad * 2) * Ui.S), (int)Math.Ceiling((MaxH + Pad * 2) * Ui.S));
        }

        // Bawaan: kolom kanan atas, tepat di bawah widget kartu desktop bila aktif.
        private Point DefaultPos()
        {
            Rectangle sb = Screen.PrimaryScreen.Bounds;
            int y = sb.Top + Ui.P(28 + 18 - Pad);
            if (DesktopWidgetsForm.Enabled) y += Ui.P(CardWidgets.CardH * 2 + CardWidgets.Gap * 2);
            return new Point(sb.Right - Bw + Ui.P(Pad - 20), y);
        }

        public override void Reposition()
        {
            Point p = DefaultPos();
            int x, y;
            if (int.TryParse(Settings.GetS("StickyX", ""), out x) && int.TryParse(Settings.GetS("StickyY", ""), out y))
            {
                Rectangle vs = SystemInformation.VirtualScreen;
                int cw = Ui.P(W), m = Ui.P(Pad);
                if (x + m + cw > vs.Left + 40 && x + m < vs.Right - 40 && y + m > vs.Top - 20 && y + m < vs.Bottom - 60) p = new Point(x, y);
            }
            Location = p;
            Dirty = true;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            KeepOnDesktop();
        }

        private void KeepOnDesktop()
        {
            IntPtr pm = FindWindow("Progman", null);
            if (pm == IntPtr.Zero || !IsHandleCreated) return;
            IntPtr cur = IntPtr.Size == 8 ? GetLongPtr64(Handle, -8) : new IntPtr(GetLong32(Handle, -8));
            if (cur == pm) return;
            if (IntPtr.Size == 8) SetLongPtr64(Handle, -8, pm); else SetLong32(Handle, -8, pm.ToInt32());
            SetWindowPos(Handle, new IntPtr(1), 0, 0, 0, 0, 0x13);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0046 && m.LParam != IntPtr.Zero)   // WM_WINDOWPOSCHANGING: tetap di bawah jendela lain
            {
                WINDOWPOS wp = (WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(WINDOWPOS));
                if ((wp.flags & 0x0004) == 0) { wp.after = new IntPtr(1); Marshal.StructureToPtr(wp, m.LParam, false); }
            }
            base.WndProc(ref m);
        }

        protected override bool OnFrame()
        {
            if (++_tick % 60 != 0) return false;
            if (_tick % 300 == 0) KeepOnDesktop();
            DateTime mt = DateTime.MinValue;
            try { if (File.Exists(StickyNotes.FilePath)) mt = File.GetLastWriteTimeUtc(StickyNotes.FilePath); } catch { }
            if (mt == _mtime) return false;
            _mtime = mt; return true;   // sticky.txt berubah (juga bila diedit di luar)
        }

        private static Font Fnt(float px, FontStyle st)
        {
            using (Font f = Ui.F(10f, st)) return new Font(f.FontFamily, Math.Max(1f, px), st, GraphicsUnit.Pixel);
        }

        private static Color A(Color c, int a) { return Color.FromArgb(a, c.R, c.G, c.B); }

        protected override void Render()
        {
            G.Clear(Color.Transparent);
            G.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float s = Ui.S;
            string cid = _snapColor ?? Settings.GetS("StickyColor", "kuning");
            Color top, bottom, ink, accent; StickyNotes.Colors(cid, out top, out bottom, out ink, out accent);
            List<StickyLine> ls = StickyNotes.Parse(_testRaw ?? StickyNotes.Raw());
            _checks.Clear();

            float x0 = Pad * s, y0 = Pad * s, cw = W * s;
            float ix = x0 + 18 * s, iw = cw - 36 * s;
            float headH = 44 * s, footH = 34 * s, maxBody = (MaxH - 44 - 34 - 6) * s;
            float fp = 14.5f * s, lineGap = 5 * s, box = 17 * s, tIndent = box + 9 * s;

            using (Font fn = Fnt(fp, FontStyle.Regular))
            using (Font fd = Fnt(fp, FontStyle.Strikeout))
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.Trimming = StringTrimming.EllipsisWord;
                // ukur dulu: tinggi tiap baris (teks dibungkus)
                float[] hs = new float[ls.Count];
                float body = 0; int shown = 0;
                for (int i = 0; i < ls.Count; i++)
                {
                    StickyLine l = ls[i];
                    float h;
                    if (!l.Todo && l.Text.Trim().Length == 0) h = fp * 0.6f;
                    else
                    {
                        float tw = l.Todo ? iw - tIndent : iw;
                        SizeF sz = G.MeasureString(l.Text.Length == 0 ? " " : l.Text, l.Done ? fd : fn, new SizeF(tw, fp * 1.35f * 4), sf);   // maks 4 baris per butir
                        h = Math.Max(l.Todo ? box + 2 * s : fp * 1.3f, sz.Height);
                    }
                    if (body + h > maxBody && i > 0) break;
                    hs[i] = h; body += h + lineGap; shown++;
                }
                bool empty = ls.Count == 0;
                if (empty) body = fp * 2.6f;
                int more = ls.Count - shown;
                float ch = headH + body + footH;
                _card = new RectangleF(x0, y0, cw, ch);
                CardWidgets.Base(G, _card, 22f * s, s, top, bottom, true);

                // kepala: judul + jumlah to-do selesai
                int todo = 0, done = 0;
                foreach (StickyLine l in ls) if (l.Todo) { todo++; if (l.Done) done++; }
                using (Font fh = Fnt(12.5f * s, FontStyle.Bold)) using (SolidBrush hb = new SolidBrush(A(accent, 255)))
                    G.DrawString(L.T("CATATAN"), fh, hb, ix, y0 + 16 * s, StringFormat.GenericTypographic);
                if (todo > 0)
                {
                    string cnt = done + "/" + todo;
                    using (Font fh = Fnt(12.5f * s, FontStyle.Bold)) using (SolidBrush hb = new SolidBrush(A(ink, 150)))
                    {
                        SizeF z = G.MeasureString(cnt, fh, 400, StringFormat.GenericTypographic);
                        G.DrawString(cnt, fh, hb, x0 + cw - 18 * s - z.Width, y0 + 16 * s, StringFormat.GenericTypographic);
                    }
                }

                float y = y0 + headH;
                if (empty)
                {
                    using (SolidBrush pb = new SolidBrush(A(ink, 130)))
                        G.DrawString(L.T("Klik untuk menulis catatan atau to-do."), fn, pb, new RectangleF(ix, y, iw, body), sf);
                }
                for (int i = 0; i < shown; i++)
                {
                    StickyLine l = ls[i];
                    if (l.Todo)
                    {
                        RectangleF b = new RectangleF(ix, y + (fp * 1.3f - box) / 2f, box, box);
                        if (l.Done)
                        {
                            using (SolidBrush ab = new SolidBrush(accent)) G.FillEllipse(ab, b);
                            using (Pen ck = new Pen(Color.White, 2f * s)) { ck.StartCap = ck.EndCap = LineCap.Round; ck.LineJoin = LineJoin.Round; G.DrawLines(ck, new PointF[] { new PointF(b.X + box * 0.27f, b.Y + box * 0.52f), new PointF(b.X + box * 0.44f, b.Y + box * 0.70f), new PointF(b.X + box * 0.75f, b.Y + box * 0.32f) }); }
                        }
                        else using (Pen p = new Pen(A(ink, 150), 1.6f * s)) G.DrawEllipse(p, b);
                        RectangleF hit = new RectangleF(b.X - 6 * s, y - 2 * s, box + 12 * s, hs[i] + 4 * s);
                        _checks.Add(new KeyValuePair<RectangleF, int>(hit, i));
                        using (SolidBrush tb = new SolidBrush(A(ink, l.Done ? 120 : 235)))
                            G.DrawString(l.Text, l.Done ? fd : fn, tb, new RectangleF(ix + tIndent, y, iw - tIndent, hs[i] + 1), sf);
                    }
                    else if (l.Text.Trim().Length > 0)
                        using (SolidBrush tb = new SolidBrush(A(ink, 235))) G.DrawString(l.Text, fn, tb, new RectangleF(ix, y, iw, hs[i] + 1), sf);
                    y += hs[i] + lineGap;
                }

                // kaki: "+ To-do" dan sisa butir yang tidak muat
                float fy = _card.Bottom - footH + 6 * s;
                using (Font ff = Fnt(12.5f * s, FontStyle.Bold)) using (SolidBrush fb = new SolidBrush(A(accent, 255)))
                {
                    string add = "+  " + L.T("To-do baru");
                    SizeF z = G.MeasureString(add, ff, 400, StringFormat.GenericTypographic);
                    G.DrawString(add, ff, fb, ix, fy, StringFormat.GenericTypographic);
                    _add = new RectangleF(ix - 6 * s, fy - 6 * s, z.Width + 12 * s, z.Height + 12 * s);
                }
                if (more > 0)
                    using (Font ff = Fnt(12f * s, FontStyle.Regular)) using (SolidBrush fb = new SolidBrush(A(ink, 140)))
                    {
                        string t = "+" + more + " " + L.T("lainnya");
                        SizeF z = G.MeasureString(t, ff, 400, StringFormat.GenericTypographic);
                        G.DrawString(t, ff, fb, x0 + cw - 18 * s - z.Width, fy, StringFormat.GenericTypographic);
                    }
            }
        }

        // ---------- tetikus: centang, edit, geser ----------
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !_card.Contains(e.Location)) return;
            _down = true; _drag = false; _downAt = Cursor.Position; _downLoc = Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_down) return;
            Point c = Cursor.Position;
            int dx = c.X - _downAt.X, dy = c.Y - _downAt.Y;
            if (!_drag && Math.Abs(dx) + Math.Abs(dy) < Ui.P(6)) return;
            _drag = true;
            Location = new Point(_downLoc.X + dx, _downLoc.Y + dy);
            Pump();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right) { if (_card.Contains(e.Location)) ShowMenu(); return; }
            if (e.Button != MouseButtons.Left || !_down) return;
            _down = false;
            if (_drag)
            {
                _drag = false;
                Settings.SetS("StickyX", Left.ToString()); Settings.SetS("StickyY", Top.ToString());
                return;
            }
            foreach (KeyValuePair<RectangleF, int> kv in _checks)
                if (kv.Key.Contains(e.Location)) { StickyNotes.Toggle(kv.Value); Dirty = true; return; }
            if (_add.Contains(e.Location)) { Edit(true); return; }
            if (_card.Contains(e.Location)) Edit(false);
        }

        private void Edit(bool addTodo)
        {
            using (StickyEditor d = new StickyEditor(StickyNotes.Raw(), addTodo))
                if (d.ShowDialog() == DialogResult.OK) StickyNotes.SaveRaw(d.Value);
            Dirty = true;
        }

        private void ShowMenu()
        {
            ContextMenuStrip m = Menus.Create();
            Menus.Add(m, L.T("Catatan tempel"), null);
            Menus.Sep(m);
            Menus.Add(m, L.T("Edit catatan..."), delegate { BeginInvoke(new MethodInvoker(delegate { Edit(false); })); });
            Menus.Add(m, L.T("Tambah to-do..."), delegate { BeginInvoke(new MethodInvoker(delegate { Edit(true); })); });
            Menus.Add(m, L.T("Hapus to-do yang selesai"), delegate { StickyNotes.ClearDone(); Dirty = true; });
            ToolStripMenuItem sub = Menus.Add(m, L.T("Warna"), null);
            sub.Enabled = true;
            sub.DropDown.Renderer = m.Renderer;
            sub.DropDown.BackColor = m.BackColor;
            string cur = Settings.GetS("StickyColor", "kuning");
            for (int i = 0; i < StickyNotes.ColorIds.Length; i++)
            {
                string id = StickyNotes.ColorIds[i];
                ToolStripMenuItem mi = new ToolStripMenuItem((id == cur ? "✓  " : "     ") + L.T(StickyNotes.ColorNames[i]));
                mi.ForeColor = Color.FromArgb(240, 240, 245);
                mi.Click += delegate { Settings.SetS("StickyColor", id); Dirty = true; };
                sub.DropDownItems.Add(mi);
            }
            Menus.Add(m, L.T("Kembalikan posisi"), delegate { Settings.SetS("StickyX", ""); Settings.SetS("StickyY", ""); Reposition(); });
            Menus.Sep(m);
            Menus.Add(m, L.T("Sembunyikan catatan tempel"), delegate { Settings.Set("StickyNote", false); BeginInvoke(new MethodInvoker(Stop)); });
            Menus.Add(m, L.T("Pengaturan LiquidMac..."), delegate { Program.RequestSettings(); });
            m.Show(Cursor.Position);
        }

        // uji: LM_STICKY=1 pada --snapshot (isi contoh, tidak menyentuh sticky.txt)
        public static void SnapshotTest(string dir)
        {
            string sample = "Belanja sore ini:\r\n[x] Susu & roti\r\n[ ] Kopi bubuk\r\n[ ] Bayar listrik sebelum tanggal 10\r\n\r\nIde video: rangkum rilis LiquidMac minggu ini lalu unggah ke Threads.";
            foreach (string id in StickyNotes.ColorIds)
            {
                _snapColor = id;
                using (StickyNoteForm f = new StickyNoteForm()) { f._testRaw = sample; f.Snapshot(Path.Combine(dir, "sticky-" + id + ".png")); }
            }
            _snapColor = null;
            using (StickyNoteForm f = new StickyNoteForm()) { f._testRaw = ""; f.Snapshot(Path.Combine(dir, "sticky-empty.png")); }
        }
        private static string _snapColor;
    }

    // Penyunting catatan: teks bebas, baris "[ ]" = to-do. Ctrl+Enter / Ctrl+S untuk menyimpan.
    internal sealed class StickyEditor : Form
    {
        private readonly TextBox _t = new TextBox();
        public string Value { get { return _t.Text; } }

        public StickyEditor(string text, bool addTodo)
        {
            Text = L.T("Catatan tempel"); FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(32, 32, 36); ForeColor = Color.White; Font = Ui.F(9.5f, FontStyle.Regular);
            ClientSize = new Size(Ui.P(400), Ui.P(380));
            Label hint = new Label(); hint.AutoSize = false; hint.Location = new Point(Ui.P(16), Ui.P(12)); hint.Size = new Size(Ui.P(368), Ui.P(36));
            hint.ForeColor = Color.FromArgb(170, 170, 178);
            hint.Text = L.T("Tulis bebas. Baris berawalan [ ] menjadi to-do yang bisa dicentang di kartu; [x] = selesai.");
            _t.Multiline = true; _t.AcceptsReturn = true; _t.ScrollBars = ScrollBars.Vertical; _t.WordWrap = true;
            _t.Location = new Point(Ui.P(16), Ui.P(52)); _t.Size = new Size(Ui.P(368), Ui.P(268));
            _t.BackColor = Color.FromArgb(52, 52, 58); _t.ForeColor = Color.White; _t.BorderStyle = BorderStyle.FixedSingle;
            _t.Font = Ui.F(10.5f, FontStyle.Regular);
            _t.Text = (text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            Button todo = ReminderDialog.Btn("+ " + L.T("To-do"), new Point(Ui.P(16), Ui.P(336)), Ui.P(84));
            todo.Click += delegate { InsertTodo(); };
            Button ok = ReminderDialog.Btn(L.T("Simpan"), new Point(Ui.P(216), Ui.P(336)), Ui.P(80));
            ok.BackColor = Color.FromArgb(255, 159, 10); ok.ForeColor = Color.Black; ok.DialogResult = DialogResult.OK;
            Button no = ReminderDialog.Btn(L.T("Batal"), new Point(Ui.P(304), Ui.P(336)), Ui.P(80));
            no.DialogResult = DialogResult.Cancel;
            Controls.Add(hint); Controls.Add(_t); Controls.Add(todo); Controls.Add(ok); Controls.Add(no);
            CancelButton = no;
            _t.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Control && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.S)) { e.SuppressKeyPress = true; DialogResult = DialogResult.OK; }
                else if (e.KeyCode == Keys.Enter && !e.Shift && CurrentLineIsTodo()) { e.SuppressKeyPress = true; _t.SelectedText = "\r\n[ ] "; }   // Enter di butir to-do = to-do baru
            };
            Shown += delegate
            {
                Activate(); _t.Focus();
                if (addTodo) { _t.SelectionStart = _t.TextLength; InsertTodo(); }
                else _t.SelectionStart = _t.TextLength;
                _t.ScrollToCaret();
            };
        }

        private bool CurrentLineIsTodo()
        {
            int ln = _t.GetLineFromCharIndex(_t.SelectionStart);
            if (ln < 0 || ln >= _t.Lines.Length) return false;
            string t = _t.Lines[ln].TrimStart();
            return t.StartsWith("[ ]") || t.StartsWith("[x]") || t.StartsWith("[X]");
        }

        private void InsertTodo()
        {
            int ln = _t.GetLineFromCharIndex(_t.SelectionStart);
            string cur = ln >= 0 && ln < _t.Lines.Length ? _t.Lines[ln] : "";
            if (cur.Trim().Length == 0) _t.SelectedText = "[ ] ";
            else
            {
                int start = _t.GetFirstCharIndexFromLine(ln);
                _t.SelectionStart = start + cur.Length; _t.SelectionLength = 0;
                _t.SelectedText = "\r\n[ ] ";
            }
            _t.Focus(); _t.ScrollToCaret();
        }
    }
}
