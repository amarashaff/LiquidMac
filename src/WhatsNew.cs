using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace LiquidMac
{
    // ============================================================
    //  POPUP "YANG BARU": fitur & perbaikan setelah pembaruan
    // ============================================================
    internal static class WhatsNew
    {
        public const string Url = "https://github.com/amarashaff/LiquidMac/releases";
        public sealed class Item
        {
            public string Ver, IdT, IdD, EnT, EnD; public bool Fix;
            public Item(string ver, bool fix, string idT, string idD, string enT, string enD) { Ver = ver; Fix = fix; IdT = idT; IdD = idD; EnT = enT; EnD = enD; }
            public string Title { get { return L.En ? EnT : IdT; } }
            public string Desc { get { return L.En ? EnD : IdD; } }
        }

        // Tambahkan baris baru di ATAS pada setiap rilis yang terasa oleh pengguna (fix = true untuk perbaikan bug).
        // Rilis tanpa baris di sini tidak memunculkan popup.
        private static readonly Item[] Notes = {
            new Item("1.7.80", true, "Data foto tetap ada", "Timpa di Foto kini mempertahankan tanggal, lokasi, dan data kamera.",
                "Photo details are kept", "Overwriting in Photos now keeps the date, location, and camera details."),
            new Item("1.7.80", true, "Jendela admin bisa ditutup lagi", "Task Manager dan aplikasi admin lain memakai tombol aslinya.",
                "Admin windows close again", "Task Manager and other admin apps now use their own buttons."),
            new Item("1.7.79", true, "Tetap ringan berhari-hari", "Jendela yang sudah ditutup tidak lagi menyisakan beban di latar belakang.",
                "Stays light for days", "Closed windows no longer leave work running in the background."),
            new Item("1.7.79", true, "Finder lebih aman", "Delete dua kali di tampilan kolom tidak lagi membuang folder yang sedang dibuka, dan hasil pencarian tidak pindah tanpa sengaja.",
                "Safer Finder", "Pressing Delete twice in column view no longer removes the open folder, and search results don't move by accident."),
            new Item("1.7.79", true, "Bilah menu untuk Finder", "Menu File, Edit, dan Window kini bekerja pada jendela Finder, bukan pada aplikasi sebelumnya.",
                "Menu bar works with Finder", "The File, Edit, and Window menus now act on the Finder window, not the previous app."),
            new Item("1.7.79", true, "Pin Dock aplikasi Store", "Ikon tetap ada setelah aplikasinya diperbarui.",
                "Dock pins for Store apps", "Icons stay in place after the app updates."),
            new Item("1.7.79", true, "Kata sandi Wi-Fi yang salah", "Kini ditanyakan lagi, tidak tersimpan diam-diam.",
                "Wrong Wi-Fi password", "You're asked again instead of it being saved silently."),
            new Item("1.7.77", false, "Urutan per folder di Finder", "Tiap folder mengingat urutannya sendiri.",
                "Per-folder sorting in Finder", "Each folder remembers its own sort order."),
            new Item("1.7.77", true, "Urutan Tanggal Diubah", "Folder yang isinya baru berubah kini naik ke atas, termasuk perubahan di subfolder.",
                "Sort by Date Modified", "Folders with recent changes now rise to the top, including changes in subfolders."),
            new Item("1.7.76", false, "Tab di Finder", "Ctrl+T untuk tab baru, Ctrl+Tab untuk berpindah, Ctrl+W untuk menutup.",
                "Finder tabs", "Ctrl+T opens a tab, Ctrl+Tab switches, Ctrl+W closes."),
            new Item("1.7.76", false, "Urutan lebih lengkap", "Nama, Tanggal Diubah, Tanggal Dibuat, Ukuran, dan Jenis, lewat tombol di bilah alat.",
                "More sort options", "Name, Date Modified, Date Created, Size, and Kind, from the toolbar button."),
            new Item("1.7.76", true, "Pencarian Finder", "Kini mencari sampai ke semua subfolder dan tidak lagi melewatkan berkas karena beda tanda pisah.",
                "Finder search", "Now looks in every subfolder and no longer misses files because of different separators."),
            new Item("1.7.76", true, "Cahaya notch", "Pulih sendiri bila sempat gagal digambar.",
                "Notch glow", "Recovers by itself if it fails to draw."),
        };
        private const int MaxItems = 8;
        private const string Before = "1.7.75";   // versi terakhir sebelum popup ini ada

        private static Version V(string s) { try { return new Version(s); } catch { return new Version(0, 0); } }

        public static List<Item> Since(string seen)
        {
            List<Item> l = new List<Item>();
            foreach (Item i in Notes) if (V(i.Ver) > V(seen) && V(i.Ver) <= V(Program.Version) && l.Count < MaxItems) l.Add(i);
            return l;
        }

        private static bool _fresh;
        // Dipanggil sebelum Settings.Load: tanpa settings.ini berarti pemasangan baru, tidak ada "pembaruan" untuk diceritakan.
        public static void Init() { try { _fresh = !File.Exists(Path.Combine(Log.Dir, "settings.ini")); } catch { } }
        public static void Start() { if (_fresh) Settings.SetS("WhatsNewSeen", Program.Version); }

        // Yang perlu ditampilkan sekarang. Paling sering sekali sehari; rilis di antaranya digabung ke popup berikutnya.
        public static List<Item> Due(DateTime now)
        {
            List<Item> none = new List<Item>();
            if (Settings.Get("DonateNagOff", false)) return none;   // laptop pengembang
            long at;
            if (long.TryParse(Settings.GetS("WhatsNewAt", ""), out at) && at <= now.Ticks && now.Ticks - at < TimeSpan.TicksPerDay) return none;
            return Since(Settings.GetS("WhatsNewSeen", Before));
        }

        public static void MarkSeen() { Settings.SetS("WhatsNewSeen", Program.Version); Settings.SetS("WhatsNewAt", DateTime.Now.Ticks.ToString()); }

        // uji: LM_WHATSNEW=1 -> whatsnew.png + whatsnew.txt
        public static void Test(string dir)
        {
            StringBuilder log = new StringBuilder();
            Action<string, DateTime> due = delegate (string w, DateTime t) { log.AppendLine(w + ": " + Due(t).Count); };
            Settings.SetTemp("DonateNagOff", "0"); Settings.SetTemp("WhatsNewAt", ""); Settings.SetTemp("WhatsNewSeen", Before);
            due("dari 1.7.75", DateTime.Now);
            Settings.SetTemp("WhatsNewSeen", "1.7.76"); due("dari 1.7.76", DateTime.Now);
            Settings.SetTemp("WhatsNewAt", DateTime.Now.Ticks.ToString()); due("sudah tampil hari ini", DateTime.Now); due("besok", DateTime.Now.AddHours(25));
            MarkSeen(); due("sesudah dilihat", DateTime.Now.AddHours(25));
            Settings.SetTemp("WhatsNewSeen", Before); Settings.SetTemp("WhatsNewAt", ""); Settings.SetTemp("DonateNagOff", "1"); due("laptop pengembang", DateTime.Now);
            WhatsNewForm f = new WhatsNewForm();
            for (int i = 0; i < 3; i++) log.AppendLine("tutup lewat " + new string[] { "X", "tombol", "Esc" }[i] + ": " + (f.TestClose(i) ? "ya" : "TIDAK"));
            f.SnapshotTo(Path.Combine(dir, "whatsnew.png")); f.Dispose();
            File.WriteAllText(Path.Combine(dir, "whatsnew.txt"), log.ToString(), Encoding.UTF8);
        }
    }

    internal sealed class WhatsNewForm : GlassPopup
    {
        private readonly Font _title = Ui.F(17f, FontStyle.Bold), _b = Ui.F(10.5f, FontStyle.Bold), _t = Ui.F(9.5f, FontStyle.Regular), _s = Ui.F(9f, FontStyle.Regular), _sec = Ui.F(8.5f, FontStyle.Bold);
        private readonly Font _xf = Glyphs.Font(Ui.Pf(10));
        private List<WhatsNew.Item> _items = WhatsNew.Since("0");
        private RectangleF _close, _ok, _link;
        private int _hover;   // 0 tidak ada, 1 tutup, 2 mengerti, 3 catatan rilis
        private static int W { get { return Ui.P(460); } }

        public WhatsNewForm()
        {
            Text = "LiquidMac";
            KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.Enter) Hide(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }   // jangan merebut ketikan pengguna

        public void Popup(List<WhatsNew.Item> items)
        {
            _items = items;
            Rectangle s = Screen.PrimaryScreen.WorkingArea; int h = Math.Min(s.Height, Measure());
            Open(new Rectangle(s.Left + (s.Width - W) / 2, s.Top + (s.Height - h) / 2, W, h));
        }

        private void Open(Rectangle r)
        {
            if (Back != null) Back.Dispose();
            Back = Backdrop.Capture(r, 0.6f);
            _hover = 0; Bounds = r; Show(); Round(true); Invalidate();
        }

        private int Measure()
        {
            using (Bitmap b = new Bitmap(1, 1)) using (Graphics g = Graphics.FromImage(b)) return (int)Math.Ceiling(PaintAll(g, 0));
        }

        protected override void OnPaint(PaintEventArgs e) { PaintAll(e.Graphics, Height); }

        // H = 0: hanya mengukur. Mengembalikan tinggi yang dibutuhkan.
        private float PaintAll(Graphics g, int H)
        {
            Hq(g);
            float pad = Ui.Pf(28), y = Ui.Pf(26);
            using (SolidBrush white = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
            using (SolidBrush soft = new SolidBrush(Color.FromArgb(190, 228, 230, 240)))
            using (StringFormat c = new StringFormat())
            {
                c.Alignment = c.LineAlignment = StringAlignment.Center;
                g.DrawString(L.T("Yang Baru di LiquidMac"), _title, white, pad - Ui.Pf(3), y);
                y += _title.GetHeight(g) + Ui.Pf(2);
                g.DrawString(L.T("Diperbarui ke versi ") + Program.Version, _s, soft, pad, y);
                y += _s.GetHeight(g) + Ui.Pf(18);
                _close = new RectangleF(W - Ui.Pf(46), Ui.Pf(20), Ui.Pf(26), Ui.Pf(26));
                using (SolidBrush xb = new SolidBrush(Color.FromArgb(_hover == 1 ? 90 : 45, 255, 255, 255))) g.FillEllipse(xb, _close);
                Glyphs.Draw(g, "\uE711", _xf, white, _close);
                y = Group(g, false, L.T("Fitur baru"), Color.FromArgb(10, 132, 255), pad, y, white, soft);
                y = Group(g, true, L.T("Perbaikan bug"), Color.FromArgb(48, 209, 88), pad, y, white, soft);
                y += Ui.Pf(8);
                float bh = Ui.Pf(38), by = H > 0 ? H - Ui.Pf(58) - bh : y;
                _ok = new RectangleF(pad, by, W - 2 * pad, bh);
                using (GraphicsPath p = Glass.Round(_ok, bh / 2f)) using (SolidBrush b = new SolidBrush(_hover == 2 ? Color.FromArgb(50, 152, 255) : Color.FromArgb(10, 132, 255))) g.FillPath(b, p);
                g.DrawString(L.T("Mengerti"), _b, white, _ok, c);
                _link = new RectangleF(W / 2f - Ui.Pf(120), _ok.Bottom + Ui.Pf(12), Ui.Pf(240), Ui.Pf(26));
                using (SolidBrush b = new SolidBrush(Color.FromArgb(_hover == 3 ? 245 : 165, 228, 230, 240))) g.DrawString(L.T("Lihat catatan rilis lengkap"), _s, b, _link, c);
                return y + bh + Ui.Pf(58);
            }
        }

        private float Group(Graphics g, bool fix, string head, Color col, float pad, float y, Brush white, Brush soft)
        {
            List<WhatsNew.Item> l = _items.FindAll(delegate (WhatsNew.Item i) { return i.Fix == fix; });
            if (l.Count == 0) return y;
            using (SolidBrush b = new SolidBrush(col))
            {
                g.DrawString(head, _sec, b, pad, y); y += _sec.GetHeight(g) + Ui.Pf(8);
                float tx = pad + Ui.Pf(18), tw = W - pad - tx;
                foreach (WhatsNew.Item i in l)
                {
                    float d = Ui.Pf(7); g.FillEllipse(b, pad + Ui.Pf(2), y + (_b.GetHeight(g) - d) / 2f + Ui.Pf(1), d, d);
                    g.DrawString(i.Title, _b, white, tx, y); y += _b.GetHeight(g) + Ui.Pf(1);
                    SizeF s = g.MeasureString(i.Desc, _t, (int)tw);
                    g.DrawString(i.Desc, _t, soft, new RectangleF(tx, y, tw, s.Height + 2)); y += s.Height + Ui.Pf(9);
                }
            }
            return y + Ui.Pf(6);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = _close.Contains(e.Location) ? 1 : _ok.Contains(e.Location) ? 2 : _link.Contains(e.Location) ? 3 : 0;
            if (h != _hover) { _hover = h; Cursor = h > 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (_hover != 0) { _hover = 0; Invalidate(); } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (_close.Contains(e.Location) || _ok.Contains(e.Location)) Hide();
            else if (_link.Contains(e.Location)) { Shell.Run(WhatsNew.Url, null); Hide(); }
        }

        public bool TestClose(int how)
        {
            Open(new Rectangle(-6000, 100, W, Measure())); PaintNow();
            bool shown = Visible; RectangleF r = how == 0 ? _close : _ok;
            if (how == 2) OnKeyDown(new KeyEventArgs(Keys.Escape));
            else OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, (int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2), 0));
            return shown && !Visible;
        }
        private void PaintNow() { using (Bitmap b = new Bitmap(Width, Height)) using (Graphics g = Graphics.FromImage(b)) PaintAll(g, Height); }

        public void SnapshotTo(string path)
        {
            int h = Measure();
            using (Bitmap b = new Bitmap(W, h))
            {
                using (Graphics g = Graphics.FromImage(b)) { g.Clear(Color.FromArgb(34, 34, 42)); PaintAll(g, h); }
                b.Save(path, ImageFormat.Png);
            }
        }
    }
}
