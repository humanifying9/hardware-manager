// The window and tray icon, styled after G-Helper: compact, dark, flat buttons.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace HardwareManager
{
    static class Theme
    {
        public static readonly Color Back = Color.FromArgb(28, 28, 28), Card = Color.FromArgb(43, 43, 43),
            Hover = Color.FromArgb(55, 55, 55), Text = Color.FromArgb(240, 240, 240), Dim = Color.FromArgb(160, 160, 160),
            Blue = Color.FromArgb(58, 174, 239), Green = Color.FromArgb(6, 180, 138),
            Orange = Color.FromArgb(240, 165, 0), Red = Color.FromArgb(255, 72, 72);
        public static float Scale = 1;
        public static int S(int v) { return (int)Math.Round(v * Scale); }
        public static Color Of(Level l) { return l == Level.Good ? Green : l == Level.Warn ? Orange : Red; }
        public static readonly Font Normal = new Font("Segoe UI", 9f), Bold = new Font("Segoe UI Semibold", 10f),
            Big = new Font("Segoe UI Semibold", 15f), Small = new Font("Segoe UI", 8f);

        public static void Write(Graphics g, string text, Font f, Color c, Rectangle r, TextFormatFlags flags = TextFormatFlags.Left)
        {
            TextRenderer.DrawText(g, text, f, r, c, flags | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    abstract class Painted : Control
    {
        protected Painted() { DoubleBuffered = true; SetStyle(ControlStyles.ResizeRedraw, true); BackColor = Theme.Back; }
    }

    class VerdictCard : Painted
    {
        public Verdict Verdict;
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Theme.Card)) g.FillRectangle(b, ClientRectangle);
            var color = Verdict == null ? Theme.Dim : Theme.Of(Verdict.Level);
            using (var b = new SolidBrush(color)) g.FillRectangle(b, 0, 0, Theme.S(5), Height);
            int x = Theme.S(16), w = Width - x - Theme.S(8);
            Theme.Write(g, Verdict == null ? "Taking a first look..." : Verdict.Title, Theme.Big, color, new Rectangle(x, Theme.S(8), w, Theme.S(30)));
            if (Verdict != null)
                Theme.Write(g, Verdict.Detail, Theme.Normal, Theme.Text, new Rectangle(x, Theme.S(40), w, Height - Theme.S(44)), TextFormatFlags.WordBreak);
        }
    }

    // One number with a little history graph.
    class Meter : Painted
    {
        public string Title, Value = "-", Sub = "";
        readonly Queue<float> history = new Queue<float>();
        double current = -1;

        public void Add(double percent, string value, string sub)
        {
            current = percent; Value = value; Sub = sub;
            history.Enqueue((float)Math.Max(0, percent));
            while (history.Count > 45) history.Dequeue();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Theme.Card)) g.FillRectangle(b, ClientRectangle);
            var color = current >= 90 ? Theme.Red : current >= 75 ? Theme.Orange : Theme.Blue;
            if (history.Count > 1)
            {
                var v = history.ToArray();
                float bottom = Height - 1, top = Height * 0.55f, step = Width / 44f, x0 = Width - (v.Length - 1) * step;
                var pts = v.Select((p, i) => new PointF(x0 + i * step, bottom - (bottom - top) * p / 100f)).ToArray();
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var fill = new SolidBrush(Color.FromArgb(40, color)))
                    g.FillPolygon(fill, new[] { new PointF(x0, Height) }.Concat(pts).Concat(new[] { new PointF(Width, Height) }).ToArray());
                using (var pen = new Pen(color, Theme.Scale * 1.5f)) g.DrawLines(pen, pts);
            }
            int m = Theme.S(10);
            Theme.Write(g, Title, Theme.Normal, Theme.Dim, new Rectangle(m, Theme.S(6), Width - 2 * m, Theme.S(18)));
            Theme.Write(g, Value, Theme.Big, color == Theme.Blue ? Theme.Text : color, new Rectangle(m, Theme.S(6), Width - 2 * m, Theme.S(30)), TextFormatFlags.Right);
            Theme.Write(g, Sub, Theme.Small, Theme.Dim, new Rectangle(m, Theme.S(27), Width - 2 * m, Theme.S(16)));
        }
    }

    class FlatBtn : Button
    {
        public FlatBtn(string text)
        {
            Text = text; FlatStyle = FlatStyle.Flat; BackColor = Theme.Card; ForeColor = Theme.Text; Font = Theme.Normal;
            FlatAppearance.BorderSize = Theme.S(2); FlatAppearance.BorderColor = Theme.Card;
            FlatAppearance.MouseOverBackColor = Theme.Hover; Cursor = Cursors.Hand; TabStop = false;
        }
        public void Highlight(bool on) { FlatAppearance.BorderColor = on ? Theme.Blue : Theme.Card; }
    }

    // The list of apps. Drawn by hand so it stays dark and doesn't flicker.
    class AppList : Painted
    {
        public int SortBy;      // 0 memory, 1 processor, 2 disk
        public string Selected;
        public HashSet<string> Calmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public event Action SelectionChanged;
        List<AppInfo> rows = new List<AppInfo>();
        int scroll;

        int RowH { get { return Theme.S(27); } }
        int Visible_ { get { return Math.Max(1, Height / RowH); } }

        public void Show(Sample s)
        {
            Func<AppInfo, double> key = SortBy == 1 ? (Func<AppInfo, double>)(a => a.Cpu) : SortBy == 2 ? (Func<AppInfo, double>)(a => a.DiskPerSec) : (Func<AppInfo, double>)(a => (double)a.Memory);
            rows = s.Apps.OrderByDescending(key).ThenByDescending(a => a.Memory).Take(40).ToList();
            ClampScroll();
            Invalidate();
        }

        public AppInfo SelectedApp { get { return rows.FirstOrDefault(a => a.Key == Selected); } }
        void ClampScroll() { scroll = Math.Max(0, Math.Min(scroll, rows.Count - Visible_)); }
        protected override void OnMouseEnter(EventArgs e) { Focus(); base.OnMouseEnter(e); }
        protected override void OnMouseWheel(MouseEventArgs e) { scroll -= Math.Sign(e.Delta) * 3; ClampScroll(); Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            int i = scroll + e.Y / RowH;
            Selected = i < rows.Count ? rows[i].Key : null;
            Invalidate();
            if (SelectionChanged != null) SelectionChanged();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Theme.Card)) g.FillRectangle(b, ClientRectangle);
            int col = Theme.S(72), right = Width - Theme.S(8);
            for (int i = scroll; i < rows.Count && i < scroll + Visible_; i++)
            {
                var a = rows[i];
                int y = (i - scroll) * RowH;
                if (a.Key == Selected)
                {
                    using (var b = new SolidBrush(Theme.Hover)) g.FillRectangle(b, 0, y, Width, RowH);
                    using (var b = new SolidBrush(Theme.Blue)) g.FillRectangle(b, 0, y, Theme.S(3), RowH);
                }
                string name = Names.Of(a) + (a.Pids.Count > 1 ? "  (" + a.Pids.Count + ")" : "") + (Calmed.Contains(a.Key) ? "  - calmed" : "");
                var flags = TextFormatFlags.VerticalCenter;
                Theme.Write(g, name, Theme.Normal, a.IsWindows ? Theme.Dim : Theme.Text, new Rectangle(Theme.S(10), y, right - 3 * col - Theme.S(14), RowH), flags);
                var r = flags | TextFormatFlags.Right;
                Theme.Write(g, a.Cpu.ToString("0.0") + "%", Theme.Normal, SortBy == 1 ? Theme.Blue : Theme.Dim, new Rectangle(right - 3 * col, y, col, RowH), r);
                Theme.Write(g, Names.Size(a.Memory), Theme.Normal, SortBy == 0 ? Theme.Blue : Theme.Dim, new Rectangle(right - 2 * col, y, col, RowH), r);
                Theme.Write(g, Names.Rate(a.DiskPerSec), Theme.Normal, SortBy == 2 ? Theme.Blue : Theme.Dim, new Rectangle(right - col, y, col, RowH), r);
            }
        }
    }

    class MainForm : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        [StructLayout(LayoutKind.Sequential)] struct Throttle { public uint Version, ControlMask, StateMask; }
        [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr h, int cls, ref Throttle info, int size);

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        readonly Sampler sampler = new Sampler();
        readonly Journal journal = new Journal();
        readonly Timer timer = new Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly Icon[] icons = new Icon[3];
        readonly VerdictCard card = new VerdictCard();
        readonly Meter cpu = new Meter { Title = "Processor" }, mem = new Meter { Title = "Memory" },
                       disk = new Meter { Title = "Disk busy" }, gpu = new Meter { Title = "Graphics" };
        readonly AppList list = new AppList();
        readonly FlatBtn[] sorts = { new FlatBtn("Memory"), new FlatBtn("Processor"), new FlatBtn("Disk") };
        readonly FlatBtn calm = new FlatBtn("Calm down"), close = new FlatBtn("Close"), kill = new FlatBtn("Force quit"), folder = new FlatBtn("Find file");
        readonly Label note = new Label();
        readonly Dictionary<int, ProcessPriorityClass> oldPriority = new Dictionary<int, ProcessPriorityClass>();
        Sample last;
        bool quitting, startHidden;

        public MainForm(bool hidden)
        {
            startHidden = hidden;
            using (var g = CreateGraphics()) Theme.Scale = g.DpiX / 96f;
            Text = "Hardware Manager";
            Font = Theme.Normal; BackColor = Theme.Back; ForeColor = Theme.Text;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(Theme.S(460), Theme.S(664));
            for (int i = 0; i < 3; i++) icons[i] = MakeIcon(Theme.Of((Level)i));
            Icon = icons[0];

            Add(card, 12, 12, 436, 100);
            Add(cpu, 12, 120, 214, 76); Add(mem, 234, 120, 214, 76);
            Add(disk, 12, 204, 214, 76); Add(gpu, 234, 204, 214, 76);

            Add(Caption("Apps  (biggest first)", Theme.Bold, Theme.Text), 10, 292, 150, 26);
            for (int i = 0; i < 3; i++)
            {
                int n = i;
                Add(sorts[i], 190 + i * 87, 288, 84, 30);
                sorts[i].Click += delegate { SetSort(n); };
            }
            Add(Caption("Processor", Theme.Small, Theme.Dim, true), 224, 322, 72, 16);
            Add(Caption("Memory", Theme.Small, Theme.Dim, true), 296, 322, 72, 16);
            Add(Caption("Disk/net", Theme.Small, Theme.Dim, true), 368, 322, 72, 16);
            Add(list, 12, 340, 436, 189);

            var actions = new[] { calm, close, kill, folder };
            for (int i = 0; i < actions.Length; i++) Add(actions[i], 12 + i * 110, 536, 106, 34);
            calm.Click += delegate { ToggleCalm(); };
            close.Click += delegate { CloseApp(); };
            kill.Click += delegate { KillApp(); };
            folder.Click += delegate { FindFile(); };
            list.SelectionChanged += UpdateButtons;

            note.ForeColor = Theme.Dim; note.Font = Theme.Small; note.AutoEllipsis = true;
            Add(note, 12, 574, 436, 18);

            var history = new FlatBtn("Past slowdowns"); Add(history, 12, 594, 143, 32);
            history.Click += delegate { ShowHistory(); };
            var startup = new FlatBtn("Startup apps"); Add(startup, 159, 594, 142, 32);
            startup.Click += delegate { Open("ms-settings:startupapps"); };
            var storage = new FlatBtn("Free up space"); Add(storage, 305, 594, 143, 32);
            storage.Click += delegate { Open("ms-settings:storagesense"); };

            var auto = new CheckBox { Text = "Start with Windows", ForeColor = Theme.Dim, Checked = StartsWithWindows() };
            Add(auto, 14, 632, 180, 24);
            auto.CheckedChanged += delegate { SetStartWithWindows(auto.Checked); };
            var quit = new FlatBtn("Quit"); Add(quit, 368, 630, 80, 28);
            quit.Click += delegate { quitting = true; Close(); };

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, delegate { ShowWindow(); });
            menu.Items.Add("It's lagging now - save it", null, delegate { Mark(); });
            menu.Items.Add("Quit", null, delegate { quitting = true; Close(); });
            tray.ContextMenuStrip = menu;
            tray.Icon = icons[0]; tray.Text = "Hardware Manager"; tray.Visible = true;
            tray.MouseClick += delegate(object o, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (Visible) Hide(); else ShowWindow();
            };

            SetSort(0);
            UpdateButtons();
            timer.Tick += delegate { Tick(); };
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden) { startHidden = false; if (!IsHandleCreated) CreateHandle(); value = false; OnStarted(); }
            base.SetVisibleCore(value);
        }

        bool started;
        void OnStarted()
        {
            if (started) return;
            started = true;
            Tick();
            timer.Start();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int on = 1;
            DwmSetWindowAttribute(Handle, 20, ref on, 4);          // dark title bar
            RegisterHotKey(Handle, 1, 0x1 | 0x2, (uint)Keys.L);    // Ctrl+Alt+L
        }

        protected override void OnShown(EventArgs e) { base.OnShown(e); Place(); OnStarted(); }

        void Place()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Right - Width - Theme.S(8), Math.Max(area.Top, area.Bottom - Height - Theme.S(8)));
        }

        void ShowWindow() { Show(); Place(); WindowState = FormWindowState.Normal; Activate(); Tick(); }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            timer.Interval = Visible ? 2000 : 5000;    // look less often while hidden
            if (!Visible) { Gpu.Release(); GC.Collect(); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            timer.Stop(); tray.Visible = false; tray.Dispose(); Gpu.Release();
            base.OnFormClosing(e);
            Application.ExitThread();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) Mark();                      // hotkey
            else if (m.Msg == Program.ShowMessage) ShowWindow();
            base.WndProc(ref m);
        }

        void Add(Control c, int x, int y, int w, int h)
        {
            c.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(h));
            Controls.Add(c);
        }

        static Label Caption(string text, Font f, Color c, bool right = false)
        {
            return new Label { Text = text, Font = f, ForeColor = c, TextAlign = right ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft };
        }

        void SetSort(int n)
        {
            list.SortBy = n;
            for (int i = 0; i < 3; i++) sorts[i].Highlight(i == n);
            if (last != null) list.Show(last);
        }

        void Tick()
        {
            var s = sampler.Take(Visible);
            bool first = last == null;
            last = s;
            var v = Doctor.Check(s);
            if (!first) journal.Watch(s, v);

            tray.Icon = icons[(int)v.Level];
            string tip = string.Format("Hardware Manager: {0}\nCPU {1:0}%  Memory {2:0}%", v.Title, s.Cpu, s.MemPercent);
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (!Visible) return;

            card.Verdict = v; card.Invalidate();
            cpu.Add(s.Cpu, s.Cpu.ToString("0") + "%", s.CpuSpeed < 0 ? "" : "speed " + s.CpuSpeed.ToString("0") + "%");
            mem.Add(s.MemPercent, s.MemPercent.ToString("0") + "%", s.MemUsedGB.ToString("0.0") + " of " + s.MemTotalGB.ToString("0") + " GB");
            disk.Add(s.Disk, s.Disk < 0 ? "-" : s.Disk.ToString("0") + "%", s.DiskFreeGB.ToString("0") + " GB free");
            gpu.Add(s.Gpu, s.Gpu < 0 ? "-" : s.Gpu + "%", s.OnBattery ? "resting (on battery)" : s.GpuTemp < 0 ? "NVIDIA" : s.GpuTemp + " °C");
            list.Show(s);
            UpdateButtons();
        }

        void Mark()
        {
            var s = sampler.Take(false);
            // A reading taken right after another is too short to be meaningful, so wait a moment.
            var wait = new Timer { Interval = 1000 };
            wait.Tick += delegate
            {
                wait.Stop(); wait.Dispose();
                var now = sampler.Take(false);
                var v = Doctor.Check(now);
                journal.Save(now, "You marked a lag (" + (v.Level == Level.Good ? "nothing obviously maxed out" : v.Title) + ")");
                tray.ShowBalloonTip(3000, "Hardware Manager", "Saved. See Past slowdowns.", ToolTipIcon.Info);
            };
            wait.Start();
        }

        void UpdateButtons()
        {
            var a = list.SelectedApp;
            bool ok = a != null && !a.IsWindows && !a.Pids.Contains(Process.GetCurrentProcess().Id);
            calm.Enabled = close.Enabled = kill.Enabled = ok;
            folder.Enabled = a != null;
            calm.Text = a != null && list.Calmed.Contains(a.Key) ? "Speed back up" : "Calm down";
            note.Text = a == null ? "Click an app to act on it. Grey ones belong to Windows."
                      : !ok ? Names.Of(a) + " is part of Windows, so it's left alone."
                      : "Calm down = lower priority. Close = ask nicely. Force quit = unsaved work is lost.";
        }

        // Re-checks the name because Windows reuses process numbers.
        static IEnumerable<Process> Processes(AppInfo a)
        {
            foreach (var id in a.Pids)
            {
                Process p = null;
                try { p = Process.GetProcessById(id); if (!p.ProcessName.Equals(a.Key, StringComparison.OrdinalIgnoreCase)) p = null; }
                catch { p = null; }
                if (p != null) yield return p;
            }
        }

        void ToggleCalm()
        {
            var a = list.SelectedApp;
            if (a == null) return;
            bool slow = !list.Calmed.Contains(a.Key);
            int done = 0;
            foreach (var p in Processes(a))
            {
                try
                {
                    if (slow) { oldPriority[p.Id] = p.PriorityClass; p.PriorityClass = ProcessPriorityClass.Idle; }
                    else
                    {
                        ProcessPriorityClass was;
                        p.PriorityClass = oldPriority.TryGetValue(p.Id, out was) ? was : ProcessPriorityClass.Normal;
                        oldPriority.Remove(p.Id);
                    }
                    var t = new Throttle { Version = 1, ControlMask = slow ? 1u : 0u, StateMask = slow ? 1u : 0u };   // efficiency mode
                    SetProcessInformation(p.Handle, 4, ref t, Marshal.SizeOf(t));
                    done++;
                }
                catch { }
            }
            if (done > 0) { if (slow) list.Calmed.Add(a.Key); else list.Calmed.Remove(a.Key); }
            list.Invalidate(); UpdateButtons();
            if (done == 0) note.Text = "Windows wouldn't allow that for this app.";
        }

        void CloseApp()
        {
            var a = list.SelectedApp;
            if (a == null) return;
            int asked = 0;
            foreach (var p in Processes(a)) { try { if (p.CloseMainWindow()) asked++; } catch { } }
            note.Text = asked > 0 ? "Asked " + Names.Of(a) + " to close." : "It has no window to close. Use Force quit if you need to.";
        }

        void KillApp()
        {
            var a = list.SelectedApp;
            if (a == null) return;
            var answer = MessageBox.Show(this, "Force quit " + Names.Of(a) + "?\n\nAnything unsaved in it will be lost.",
                "Hardware Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;
            int failed = 0;
            foreach (var p in Processes(a)) { try { p.Kill(); } catch { failed++; } }
            list.Calmed.Remove(a.Key);
            note.Text = failed == 0 ? Names.Of(a) + " was closed." : failed + " part(s) wouldn't close.";
        }

        void FindFile()
        {
            var a = list.SelectedApp;
            if (a == null) return;
            foreach (var p in Processes(a))
            {
                try { Process.Start("explorer.exe", "/select,\"" + p.MainModule.FileName + "\""); return; }
                catch { }
            }
            note.Text = "Windows doesn't let this one show its file.";
        }

        static void Open(string what) { try { Process.Start(what); } catch { } }

        void ShowHistory()
        {
            string text = "";
            try
            {
                if (File.Exists(journal.Path))
                {
                    // newest first
                    var blocks = File.ReadAllText(journal.Path).Split(new[] { "\r\n\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                    text = string.Join("\r\n\r\n", blocks.Reverse().ToArray());
                }
            }
            catch (IOException ex) { text = ex.Message; }
            if (text == "") text = "Nothing caught yet.\r\n\r\nLeave Hardware Manager running in the tray. It saves a note when something maxes out, or when you press Ctrl+Alt+L.";

            var f = new Form { Text = "Past slowdowns", ClientSize = new Size(Theme.S(560), Theme.S(420)), StartPosition = FormStartPosition.CenterScreen, BackColor = Theme.Back, Icon = Icon };
            var box = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                                    BackColor = Theme.Back, ForeColor = Theme.Text, Font = Theme.Normal, Text = text };
            box.Select(0, 0);
            f.Controls.Add(box);
            int on = 1;
            DwmSetWindowAttribute(f.Handle, 20, ref on, 4);
            f.Show();
        }

        static bool StartsWithWindows()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("HardwareManager") != null;
        }

        static void SetStartWithWindows(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("HardwareManager", "\"" + Application.ExecutablePath + "\" --tray");
                else k.DeleteValue("HardwareManager", false);
            }
        }

        static Icon MakeIcon(Color c)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                    using (var p = new Pen(Color.White, 3))
                        g.DrawLines(p, new[] { new Point(5, 17), new Point(11, 17), new Point(14, 9), new Point(19, 24), new Point(22, 17), new Point(27, 17) });
                }
                IntPtr h = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return icon;
            }
        }

        // For testing: take a few readings, save a picture of the window, and exit.
        public void Snapshot(string file)
        {
            Location = new Point(-3000, -3000);
            Show();
            var until = DateTime.Now.AddSeconds(9);
            while (DateTime.Now < until) { Application.DoEvents(); Thread.Sleep(50); Location = new Point(-3000, -3000); }
            using (var bmp = new Bitmap(Width, Height))
            {
                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            }
            quitting = true; Close();
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string s);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        public static readonly int ShowMessage = RegisterWindowMessage("HardwareManager.Show");

        [STAThread]
        static void Main(string[] args)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length == 2 && args[0] == "--snapshot") { new MainForm(false).Snapshot(args[1]); return; }

            bool first;
            using (var one = new Mutex(true, "HardwareManager.SingleInstance", out first))
            {
                if (!first) { PostMessage(new IntPtr(0xffff), ShowMessage, IntPtr.Zero, IntPtr.Zero); return; }
                var form = new MainForm(args.Contains("--tray"));
                form.Show();
                Application.Run();
            }
        }
    }
}
